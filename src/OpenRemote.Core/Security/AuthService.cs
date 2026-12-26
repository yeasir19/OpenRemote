using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenRemote.Core.Config;

namespace OpenRemote.Core.Security;

public sealed record AuthSession(
    string Token,
    string DeviceId,
    string DeviceLabel,
    string Username,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt);

public sealed record TrustedDeviceInfo(
    string DeviceId,
    string DeviceLabel,
    string Username,
    string RemoteIp,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastUsedAt,
    DateTimeOffset ExpiresAt);

/// <summary>
/// Handles PBKDF2-SHA256 password/PIN hashing, IP rate limiting, and persistent
/// SHA-256-hashed trusted device sessions so paired phones stay connected across restarts.
/// </summary>
public sealed class AuthService
{
    private const int SaltSize = 16;
    private const int KeySize = 32;
    private const int Iterations = 100_000;
    private const int MaxActiveSessions = 128;
    private const int MaxFailedAttempts = 5;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan LockoutDuration = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan DefaultRememberDuration = TimeSpan.FromDays(180);
    private static readonly TimeSpan ShortSessionDuration = TimeSpan.FromHours(24);
    private static readonly TimeSpan PersistTouchInterval = TimeSpan.FromMinutes(2);

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private sealed class LoginAttemptState
    {
        public int FailedCount;
        public DateTimeOffset WindowStart;
        public DateTimeOffset LockedUntil;
    }

    private sealed class StoredSession
    {
        public string TokenHash { get; set; } = string.Empty;
        public string DeviceId { get; set; } = string.Empty;
        public string DeviceLabel { get; set; } = "Device";
        public string Username { get; set; } = string.Empty;
        public string RemoteIp { get; set; } = string.Empty;
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset LastUsedAt { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
    }

    private readonly string? _sessionsPath;
    private readonly object _persistLock = new();
    private readonly ConcurrentDictionary<string, StoredSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LoginAttemptState> _loginAttempts = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastTouchSave = DateTimeOffset.MinValue;

    public event Action? SessionsRevoked;
    public event Action<string>? DeviceRevoked;

    public AuthService(string? sessionsPath = null)
    {
        _sessionsPath = sessionsPath;
        LoadSessions();
    }

    public static string HashSecret(string secret)
    {
        if (string.IsNullOrEmpty(secret)) throw new ArgumentException("Secret cannot be empty.", nameof(secret));
        Span<byte> salt = stackalloc byte[SaltSize];
        RandomNumberGenerator.Fill(salt);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(secret),
            salt,
            Iterations,
            HashAlgorithmName.SHA256,
            KeySize);
        return $"pbkdf2$sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifySecret(string secret, string? encoded)
    {
        if (string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(encoded)) return false;
        var parts = encoded.Split('$');
        if (parts.Length != 5 || parts[0] != "pbkdf2" || parts[1] != "sha256") return false;
        if (!int.TryParse(parts[2], out var iterations) || iterations < 10_000) return false;

        try
        {
            var salt = Convert.FromBase64String(parts[3]);
            var expected = Convert.FromBase64String(parts[4]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(secret),
                salt,
                iterations,
                HashAlgorithmName.SHA256,
                expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch
        {
            return false;
        }
    }

    public static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    public static string NormalizeIp(string? rawIp)
    {
        if (string.IsNullOrWhiteSpace(rawIp)) return "unknown";
        var trimmed = rawIp.Trim();
        if (IPAddress.TryParse(trimmed, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            return ip.ToString();
        }
        return trimmed;
    }

    public bool RequiresAuth(AppConfig config) =>
        config.SecurityMode is "pin" or "users";

    public (AuthSession? Session, bool RateLimited, int RetryAfterSeconds) TryAuthenticateWithRateLimit(
        AppConfig config,
        string clientIp,
        string? username,
        string? secret,
        string? deviceLabel = null,
        bool rememberDevice = true)
    {
        var key = NormalizeIp(clientIp);
        var now = DateTimeOffset.UtcNow;

        if (RequiresAuth(config) && _loginAttempts.TryGetValue(key, out var existing))
        {
            lock (existing)
            {
                if (existing.LockedUntil > now)
                {
                    var retry = Math.Max(1, (int)Math.Ceiling((existing.LockedUntil - now).TotalSeconds));
                    return (null, true, retry);
                }
            }
        }

        var session = TryAuthenticate(config, username, secret, deviceLabel, key, rememberDevice);
        if (session != null)
        {
            _loginAttempts.TryRemove(key, out _);
            return (session, false, 0);
        }

        if (RequiresAuth(config))
        {
            var state = _loginAttempts.GetOrAdd(key, _ => new LoginAttemptState { WindowStart = now });
            lock (state)
            {
                if (now - state.WindowStart > FailureWindow)
                {
                    state.FailedCount = 0;
                    state.WindowStart = now;
                    state.LockedUntil = DateTimeOffset.MinValue;
                }

                state.FailedCount++;
                if (state.FailedCount >= MaxFailedAttempts)
                {
                    state.LockedUntil = now.Add(LockoutDuration);
                    state.FailedCount = 0;
                    state.WindowStart = now;
                    return (null, true, (int)LockoutDuration.TotalSeconds);
                }
            }

            if (_loginAttempts.Count > 256)
                PruneAttemptStates(now);
        }

        return (null, false, 0);
    }

    public AuthSession? TryAuthenticate(
        AppConfig config,
        string? username,
        string? secret,
        string? deviceLabel = null,
        string? remoteIp = null,
        bool rememberDevice = true)
    {
        if (config.SecurityMode == "none")
            return IssueToken("guest", deviceLabel, remoteIp, rememberDevice: false);

        if (config.SecurityMode == "pin")
        {
            if (string.IsNullOrEmpty(config.PinHash)) return null;
            if (!VerifySecret(secret ?? string.Empty, config.PinHash)) return null;
            return IssueToken("pin-user", deviceLabel, remoteIp, rememberDevice);
        }

        if (config.SecurityMode == "users")
        {
            var user = config.Users.FirstOrDefault(u =>
                string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
            if (user == null || !VerifySecret(secret ?? string.Empty, user.PasswordHash))
                return null;
            return IssueToken(user.Username, deviceLabel, remoteIp, rememberDevice);
        }

        return null;
    }

    public AuthSession IssueToken(
        string username,
        string? deviceLabel = null,
        string? remoteIp = null,
        bool rememberDevice = true)
    {
        Span<byte> raw = stackalloc byte[32];
        RandomNumberGenerator.Fill(raw);
        var token = Convert.ToHexString(raw).ToLowerInvariant();
        var tokenHash = HashToken(token);
        var deviceId = tokenHash[..12];
        var label = string.IsNullOrWhiteSpace(deviceLabel) ? "Paired Device" : deviceLabel.Trim();
        if (label.Length > 60) label = label[..60];
        var now = DateTimeOffset.UtcNow;
        var expiresAt = now.Add(rememberDevice ? DefaultRememberDuration : ShortSessionDuration);

        var stored = new StoredSession
        {
            TokenHash = tokenHash,
            DeviceId = deviceId,
            DeviceLabel = label,
            Username = username,
            RemoteIp = NormalizeIp(remoteIp),
            CreatedAt = now,
            LastUsedAt = now,
            ExpiresAt = expiresAt
        };
        _sessions[tokenHash] = stored;
        PruneExpired();
        SaveSessions();
        return new AuthSession(token, deviceId, label, username, now, expiresAt);
    }

    public bool ValidateToken(AppConfig config, string? token) =>
        TryGetSessionByToken(config, token) != null || !RequiresAuth(config);

    public TrustedDeviceInfo? TryGetSessionByToken(AppConfig config, string? token)
    {
        if (!RequiresAuth(config)) return null;
        if (config.SecurityMode == "pin" && string.IsNullOrEmpty(config.PinHash)) return null;
        if (string.IsNullOrWhiteSpace(token)) return null;

        var hash = HashToken(token);
        if (!_sessions.TryGetValue(hash, out var session)) return null;

        var now = DateTimeOffset.UtcNow;
        if (session.ExpiresAt <= now)
        {
            _sessions.TryRemove(hash, out _);
            SaveSessions();
            return null;
        }

        if (now - session.LastUsedAt > PersistTouchInterval)
        {
            session.LastUsedAt = now;
            if (now - _lastTouchSave > PersistTouchInterval)
            {
                _lastTouchSave = now;
                SaveSessions();
            }
        }

        return ToDeviceInfo(session);
    }

    public IReadOnlyList<TrustedDeviceInfo> GetTrustedDevices()
    {
        PruneExpired();
        return _sessions.Values
            .Select(ToDeviceInfo)
            .OrderByDescending(d => d.LastUsedAt)
            .ToList();
    }

    public bool RenameDevice(string deviceId, string newLabel)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(newLabel)) return false;
        var label = newLabel.Trim();
        if (label.Length > 60) label = label[..60];
        var match = _sessions.Values.FirstOrDefault(s =>
            string.Equals(s.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
        if (match == null) return false;
        match.DeviceLabel = label;
        SaveSessions();
        return true;
    }

    public bool RevokeDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        var match = _sessions.FirstOrDefault(kv =>
            string.Equals(kv.Value.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase));
        if (string.IsNullOrEmpty(match.Key)) return false;
        if (_sessions.TryRemove(match.Key, out var removed))
        {
            SaveSessions();
            DeviceRevoked?.Invoke(removed.DeviceId);
            return true;
        }
        return false;
    }

    public bool RevokeToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        var hash = HashToken(token);
        if (_sessions.TryRemove(hash, out var removed))
        {
            SaveSessions();
            DeviceRevoked?.Invoke(removed.DeviceId);
            return true;
        }
        return false;
    }

    public void RevokeAll()
    {
        _sessions.Clear();
        SaveSessions();
        SessionsRevoked?.Invoke();
    }

    private static TrustedDeviceInfo ToDeviceInfo(StoredSession s) =>
        new(s.DeviceId, s.DeviceLabel, s.Username, s.RemoteIp, s.CreatedAt, s.LastUsedAt, s.ExpiresAt);

    private void LoadSessions()
    {
        if (string.IsNullOrWhiteSpace(_sessionsPath) || !File.Exists(_sessionsPath)) return;
        try
        {
            var json = File.ReadAllText(_sessionsPath);
            var list = JsonSerializer.Deserialize<List<StoredSession>>(json, JsonOpts);
            if (list == null) return;
            var now = DateTimeOffset.UtcNow;
            foreach (var s in list)
            {
                if (string.IsNullOrWhiteSpace(s.TokenHash) || s.ExpiresAt <= now) continue;
                _sessions[s.TokenHash] = s;
            }
        }
        catch
        {
            // Ignore corrupt session cache; devices can re-pair cleanly.
        }
    }

    private void SaveSessions()
    {
        if (string.IsNullOrWhiteSpace(_sessionsPath)) return;
        lock (_persistLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_sessionsPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = _sessionsPath + ".tmp";
                var json = JsonSerializer.Serialize(_sessions.Values.OrderByDescending(s => s.LastUsedAt).ToList(), JsonOpts);
                File.WriteAllText(tmp, json);
                File.Move(tmp, _sessionsPath, overwrite: true);
            }
            catch
            {
                // Ignore transient disk write failure
            }
        }
    }

    private void PruneExpired()
    {
        var now = DateTimeOffset.UtcNow;
        bool changed = false;
        foreach (var kv in _sessions)
        {
            if (kv.Value.ExpiresAt <= now && _sessions.TryRemove(kv.Key, out _))
                changed = true;
        }

        if (_sessions.Count > MaxActiveSessions)
        {
            foreach (var old in _sessions.OrderBy(k => k.Value.LastUsedAt).Take(_sessions.Count - MaxActiveSessions))
            {
                if (_sessions.TryRemove(old.Key, out _))
                    changed = true;
            }
        }

        if (changed) SaveSessions();
    }

    private void PruneAttemptStates(DateTimeOffset now)
    {
        foreach (var kv in _loginAttempts)
        {
            lock (kv.Value)
            {
                if (kv.Value.LockedUntil <= now && now - kv.Value.WindowStart > FailureWindow)
                    _loginAttempts.TryRemove(kv.Key, out _);
            }
        }
    }
}
