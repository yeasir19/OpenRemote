using System.IO;
using System.Text.Json;

namespace OpenRemote.Core.Config;

public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _configPath;
    private readonly object _gate = new();
    private AppConfig _current;

    public event Action<AppConfig>? ConfigChanged;

    public ConfigStore(string? configPath = null)
    {
        var baseDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "OpenRemote");
        _configPath = configPath ?? Path.Combine(baseDir, "config.json");
        _current = LoadInternal();
    }

    public string ConfigPath => _configPath;
    public string DataDirectory => Path.GetDirectoryName(_configPath)!;
    public string? LastLoadWarning { get; private set; }

    public AppConfig Current
    {
        get { lock (_gate) return _current; }
    }

    private AppConfig LoadInternal()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                var json = File.ReadAllText(_configPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts);
                if (cfg != null)
                {
                    int fileVersion = ReadFileConfigVersion(json);
                    bool migrated = MigrateLegacyPorts(cfg, fileVersion);
                    Normalize(cfg);
                    if (migrated) SaveInternal(cfg);
                    return cfg;
                }
                BackupCorruptFile("Config JSON deserialized to null.");
            }
        }
        catch (Exception ex)
        {
            BackupCorruptFile($"Config file could not be read: {ex.Message}");
        }

        var defaults = new AppConfig();
        Normalize(defaults);
        SaveInternal(defaults);
        return defaults;
    }

    private void BackupCorruptFile(string reason)
    {
        try
        {
            if (!File.Exists(_configPath)) return;
            var dir = Path.GetDirectoryName(_configPath)!;
            var backupName = $"config.corrupt.{DateTime.Now:yyyyMMdd_HHmmss}.json";
            var backupPath = Path.Combine(dir, backupName);
            File.Copy(_configPath, backupPath, overwrite: true);
            LastLoadWarning = $"{reason} Backed up original file to {backupName} and loaded defaults.";
        }
        catch
        {
            LastLoadWarning = $"{reason} Loaded defaults (backup could not be created).";
        }
    }

    private static int ReadFileConfigVersion(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return 1;
        if ((doc.RootElement.TryGetProperty("configVersion", out var v) ||
             doc.RootElement.TryGetProperty("ConfigVersion", out v)) &&
            v.TryGetInt32(out var ver))
        {
            return ver;
        }
        return 1;
    }

    private static bool MigrateLegacyPorts(AppConfig cfg, int fileVersion)
    {
        if (fileVersion >= AppConfig.CurrentConfigVersion) return false;
        // Move away from Unified Remote's default ports (9510/9511) on upgrade from v1
        if (cfg.HttpPort == 9510) cfg.HttpPort = AppConfig.DefaultHttpPort;
        if (cfg.DiscoveryPort == 9511) cfg.DiscoveryPort = AppConfig.DefaultDiscoveryPort;
        cfg.ConfigVersion = AppConfig.CurrentConfigVersion;
        return true;
    }

    private void Normalize(AppConfig cfg)
    {
        cfg.ConfigVersion = AppConfig.CurrentConfigVersion;
        cfg.HttpPort = Math.Clamp(cfg.HttpPort, 1024, 65535);
        cfg.DiscoveryPort = Math.Clamp(cfg.DiscoveryPort, 1024, 65535);
        cfg.TouchpadSensitivity = Math.Clamp(cfg.TouchpadSensitivity, 0.2, 5.0);
        cfg.ScrollSensitivity = Math.Clamp(cfg.ScrollSensitivity, 0.2, 5.0);
        if (string.IsNullOrWhiteSpace(cfg.ServerName))
            cfg.ServerName = Environment.MachineName;
        if (string.IsNullOrWhiteSpace(cfg.CustomRemotesDirectory))
            cfg.CustomRemotesDirectory = Path.Combine(DataDirectory, "Remotes");
        cfg.SecurityMode = cfg.SecurityMode?.ToLowerInvariant() switch
        {
            "pin" => "pin",
            "users" => "users",
            _ => "none"
        };
        cfg.DisabledRemotes ??= new List<string>();
        cfg.Users ??= new List<UserCredential>();
        cfg.PinnedApps ??= AppConfig.DefaultPinnedApps();
    }

    private void SaveInternal(AppConfig cfg)
    {
        var dir = Path.GetDirectoryName(_configPath)!;
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(cfg.CustomRemotesDirectory);
        var tmp = _configPath + ".tmp";
        var json = JsonSerializer.Serialize(cfg, JsonOpts);
        File.WriteAllText(tmp, json);
        File.Move(tmp, _configPath, overwrite: true);
    }

    public void Update(Action<AppConfig> mutate)
    {
        AppConfig snapshot;
        lock (_gate)
        {
            mutate(_current);
            Normalize(_current);
            SaveInternal(_current);
            snapshot = _current;
        }
        ConfigChanged?.Invoke(snapshot);
    }
}
