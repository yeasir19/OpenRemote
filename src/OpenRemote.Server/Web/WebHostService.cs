using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using OpenRemote.Core.Config;
using OpenRemote.Core.Interop;
using OpenRemote.Core.Logging;
using OpenRemote.Core.Network;
using OpenRemote.Core.Remotes;
using OpenRemote.Core.Security;
using OpenRemote.Server.Web.Endpoints;

namespace OpenRemote.Server.Web;

/// <summary>
/// Embedded Kestrel HTTP + WebSocket server hosting the Mobile Touch Client (/client),
/// Web Manager (/web), REST API (/api/*), and low-latency WebSocket (/ws).
/// </summary>
public sealed class WebHostService : IAsyncDisposable
{
    private readonly ConfigStore _config;
    private readonly AuthService _auth;
    private readonly RemoteRegistry _registry;
    private readonly AudioController _audio;
    private readonly SystemMonitor _monitor;
    private readonly DiscoveryService _discovery;
    private readonly LogRingBuffer _log;
    private readonly ActionRouter _router;
    private readonly WebSocketHandler _wsHandler;

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _qrCache = new(StringComparer.Ordinal);

    private WebApplication? _app;
    private CancellationTokenSource? _telemetryCts;
    private Task? _telemetryTask;

    private FirewallStatus _cachedFirewall = new(false, FirewallHelper.TcpRuleName, "Checking...");
    private int _cachedFirewallPort;
    private DateTimeOffset _cachedFirewallAt = DateTimeOffset.MinValue;
    private int _firewallRefreshing;

    public event Action? StateChanged;
    public bool IsRunning { get; private set; }
    public string? LastError { get; private set; }
    public int BoundPort { get; private set; }

    public WebHostService(
        ConfigStore config,
        AuthService auth,
        RemoteRegistry registry,
        ActionRouter router,
        AudioController audio,
        SystemMonitor monitor,
        DiscoveryService discovery,
        LogRingBuffer log)
    {
        _config = config;
        _auth = auth;
        _registry = registry;
        _router = router;
        _audio = audio;
        _monitor = monitor;
        _discovery = discovery;
        _log = log;
        _wsHandler = new WebSocketHandler(config, router, audio, monitor, log, () => StateChanged?.Invoke());
        _auth.SessionsRevoked += OnSessionsRevoked;
        _auth.DeviceRevoked += OnDeviceRevoked;
    }

    private void OnSessionsRevoked() =>
        _ = _wsHandler.CloseAllAsync((WebSocketCloseStatus)4001, "Security configuration updated");

    private void OnDeviceRevoked(string deviceId) =>
        _ = _wsHandler.CloseDeviceAsync(deviceId, (WebSocketCloseStatus)4001, "Device access revoked");

    public IReadOnlyList<ConnectedClientInfo> GetConnectedClients() =>
        _wsHandler.GetConnectedClients();

    public IReadOnlyList<ManagedDeviceInfo> GetManagedDevices()
    {
        var live = _wsHandler.GetConnectedClients();
        var liveByDevice = live
            .GroupBy(c => c.DeviceId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.LastActiveAt).First(), StringComparer.OrdinalIgnoreCase);

        var result = new List<ManagedDeviceInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in _auth.GetTrustedDevices())
        {
            seen.Add(d.DeviceId);
            bool online = liveByDevice.TryGetValue(d.DeviceId, out var conn);
            result.Add(new ManagedDeviceInfo(
                d.DeviceId,
                d.DeviceLabel,
                d.Username,
                online ? conn!.RemoteIp : d.RemoteIp,
                online,
                IsPaired: true,
                online ? conn!.ConnectedAt : d.CreatedAt,
                online ? conn!.LastActiveAt : d.LastUsedAt,
                d.ExpiresAt));
        }

        foreach (var conn in live)
        {
            if (seen.Contains(conn.DeviceId)) continue;
            result.Add(new ManagedDeviceInfo(
                conn.DeviceId,
                conn.DeviceLabel,
                "guest",
                conn.RemoteIp,
                IsOnline: true,
                IsPaired: false,
                conn.ConnectedAt,
                conn.LastActiveAt,
                ExpiresAt: null));
        }

        return result
            .OrderByDescending(d => d.IsOnline)
            .ThenByDescending(d => d.LastActiveAt)
            .ToList();
    }

    public async Task StartAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);

            var cfg = _config.Current;
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ContentRootPath = AppContext.BaseDirectory
            });
            builder.Logging.ClearProviders();
            var scheme = cfg.EnableHttps ? "https" : "http";
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.ListenAnyIP(cfg.HttpPort, listenOpts =>
                {
                    if (cfg.EnableHttps)
                    {
                        var cert = TlsCertHelper.GetOrCreateSelfSignedCert(_config.DataDirectory);
                        listenOpts.UseHttps(cert);
                    }
                });
            });

            var app = builder.Build();
            app.UseWebSockets(new WebSocketOptions
            {
                KeepAliveInterval = TimeSpan.FromSeconds(20)
            });

            MapRoutes(app);

            await app.StartAsync().ConfigureAwait(false);
            _app = app;
            BoundPort = cfg.HttpPort;
            IsRunning = true;
            LastError = null;

            _discovery.Start();
            TriggerFirewallRefresh(cfg.HttpPort);
            _telemetryCts = new CancellationTokenSource();
            _telemetryTask = Task.Run(() => TelemetryLoopAsync(_telemetryCts.Token));

            _log.Info("HTTP", $"OpenRemote server listening on {scheme}://0.0.0.0:{cfg.HttpPort}");
            StateChanged?.Invoke();
        }
        catch (Exception ex)
        {
            IsRunning = false;
            LastError = ex.Message;
            _log.Error("HTTP", $"Server failed to start: {ex.Message}");
            StateChanged?.Invoke();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopInternalAsync().ConfigureAwait(false);
            StateChanged?.Invoke();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task RestartAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await StartAsync().ConfigureAwait(false);
    }

    private async Task StopInternalAsync()
    {
        IsRunning = false;
        _discovery.Stop();

        try { _telemetryCts?.Cancel(); } catch { }
        if (_telemetryTask != null)
        {
            try { await _telemetryTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            _telemetryTask = null;
        }
        _telemetryCts?.Dispose();
        _telemetryCts = null;

        await _wsHandler.CloseAllAsync(WebSocketCloseStatus.NormalClosure, "Server stopping").ConfigureAwait(false);
        _wsHandler.Clear();

        if (_app != null)
        {
            try
            {
                await _app.StopAsync(CancellationToken.None).ConfigureAwait(false);
                await _app.DisposeAsync().ConfigureAwait(false);
            }
            catch { }
            _app = null;
        }
    }

    private void MapRoutes(WebApplication app)
    {
        var wwwroot = Path.Combine(AppContext.BaseDirectory, "Web", "wwwroot");
        var assetsDir = Path.Combine(AppContext.BaseDirectory, "Assets");

        app.MapGet("/", () => Results.Redirect("/client"));
        MapAsset(app, "/logo.png", Path.Combine(assetsDir, "logo.png"), "image/png");
        MapAsset(app, "/favicon.ico", Path.Combine(assetsDir, "app.ico"), "image/x-icon");

        ServeStaticFolder(app, "/client", Path.Combine(wwwroot, "client"));

        ClientEndpoints.Map(app, _config, _auth, _registry, _router, _audio, _monitor, _log, GetCachedQrSvg, () => StateChanged?.Invoke());

        app.Map("/ws", async (HttpContext ctx) =>
        {
            if (!ctx.WebSockets.IsWebSocketRequest)
            {
                ctx.Response.StatusCode = 400;
                return;
            }
            if (!WebSecurity.IsSameOriginOrNonBrowser(ctx))
            {
                ctx.Response.StatusCode = 403;
                return;
            }

            var cfg = _config.Current;
            var session = _auth.TryGetSessionByToken(cfg, WebSecurity.ExtractToken(ctx));
            if (_auth.RequiresAuth(cfg) && session == null)
            {
                ctx.Response.StatusCode = 401;
                return;
            }

            using var ws = await ctx.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            await _wsHandler.HandleAsync(ctx, ws, session, _telemetryCts?.Token ?? CancellationToken.None).ConfigureAwait(false);
        });

        SystemEndpoints.Map(
            app, this, _config, _auth, _registry, _audio, _monitor, _discovery, _log,
            GetFirewallStatus, GetCachedQrSvg, () => StateChanged?.Invoke());
    }

    private static void MapAsset(WebApplication app, string route, string filePath, string contentType) =>
        app.MapGet(route, () => File.Exists(filePath) ? Results.File(filePath, contentType) : Results.NotFound());

    private void ServeStaticFolder(WebApplication app, string prefix, string physicalPath)
    {
        if (!Directory.Exists(physicalPath)) Directory.CreateDirectory(physicalPath);
        var fp = new PhysicalFileProvider(physicalPath);

        app.MapGet(prefix + "/{**rest}", async (HttpContext ctx, string? rest) =>
        {
            if (string.Equals(ctx.Request.Path.Value, prefix, StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.Redirect(prefix + "/");
                return;
            }

            var rel = string.IsNullOrWhiteSpace(rest) ? "index.html" : rest.TrimStart('/');
            var info = fp.GetFileInfo(rel);
            if (!info.Exists || info.IsDirectory)
            {
                info = fp.GetFileInfo("index.html");
                rel = "index.html";
            }
            if (!info.Exists || info.PhysicalPath == null)
            {
                ctx.Response.StatusCode = 404;
                return;
            }

            ctx.Response.ContentType = GetContentType(rel);
            ctx.Response.Headers.CacheControl = "no-cache";
            await ctx.Response.SendFileAsync(info).ConfigureAwait(false);
        });
    }

    private async Task TelemetryLoopAsync(CancellationToken ct)
    {
        string lastClipHash = string.Empty;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(2000, ct).ConfigureAwait(false);
                if (!_wsHandler.HasClients) continue;

                var nowPlaying = _router.Execute(new ActionRequest("openremote.media", "media.nowplaying")).Data;
                await _wsHandler.BroadcastJsonAsync(new
                {
                    type = "telemetry",
                    audio = _audio.GetState(),
                    nowPlaying,
                    telemetry = _monitor.Sample()
                }).ConfigureAwait(false);

                // Detect PC clipboard changes and notify clients with a compact preview
                var clipRes = _router.Execute(new ActionRequest("openremote.clipboard", "clipboard.get"));
                if (clipRes.Ok && clipRes.Data != null)
                {
                    var textProp = clipRes.Data.GetType().GetProperty("text");
                    var text = textProp?.GetValue(clipRes.Data) as string ?? string.Empty;
                    var hash = text.Length == 0
                        ? string.Empty
                        : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
                    if (hash != lastClipHash)
                    {
                        bool hadPrev = lastClipHash.Length > 0;
                        lastClipHash = hash;
                        if (hadPrev && text.Length > 0)
                        {
                            var preview = text.Length > 60 ? text[..60] + "…" : text;
                            await _wsHandler.BroadcastJsonAsync(new
                            {
                                type = "clipboard_changed",
                                preview,
                                length = text.Length
                            }).ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Ignore transient broadcast failures
            }
        }
    }

    private string GetCachedQrSvg(string url)
    {
        if (_qrCache.Count > 16) _qrCache.Clear();
        return _qrCache.GetOrAdd(url, static u => QrSvgGenerator.ToSvg(u));
    }

    private FirewallStatus GetFirewallStatus(int port)
    {
        if (_cachedFirewallPort != port || DateTimeOffset.UtcNow - _cachedFirewallAt > TimeSpan.FromSeconds(15))
            TriggerFirewallRefresh(port);
        return _cachedFirewall;
    }

    private void TriggerFirewallRefresh(int port)
    {
        if (Interlocked.CompareExchange(ref _firewallRefreshing, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                _cachedFirewall = FirewallHelper.CheckStatus(port);
                _cachedFirewallPort = port;
                _cachedFirewallAt = DateTimeOffset.UtcNow;
            }
            catch
            {
                // Ignore transient netsh query errors
            }
            finally
            {
                Volatile.Write(ref _firewallRefreshing, 0);
            }
        });
    }

    private static string GetContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" => "application/javascript; charset=utf-8",
        ".webmanifest" => "application/manifest+json; charset=utf-8",
        ".json" => "application/json; charset=utf-8",
        ".svg" => "image/svg+xml",
        ".png" => "image/png",
        ".ico" => "image/x-icon",
        _ => "application/octet-stream"
    };

    public async ValueTask DisposeAsync()
    {
        _auth.SessionsRevoked -= OnSessionsRevoked;
        _auth.DeviceRevoked -= OnDeviceRevoked;
        await StopAsync().ConfigureAwait(false);
    }
}
