using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using OpenRemote.Core.Config;
using OpenRemote.Core.Interop;
using OpenRemote.Core.Logging;
using OpenRemote.Core.Remotes;
using OpenRemote.Core.Security;

namespace OpenRemote.Server.Web;

/// <summary>
/// Manages WebSocket client connections, bounded message framing, low-latency input/action frames,
/// safe JSON broadcasting, and targeted single-device disconnection.
/// </summary>
internal sealed class WebSocketHandler
{
    public const int MaxMessageBytes = 256 * 1024; // 256 KB guard against memory exhaustion

    private readonly ConfigStore _config;
    private readonly ActionRouter _router;
    private readonly AudioController _audio;
    private readonly SystemMonitor _monitor;
    private readonly LogRingBuffer _log;
    private readonly Action _onClientsChanged;
    private readonly ConcurrentDictionary<string, ClientConn> _clients = new();

    public WebSocketHandler(
        ConfigStore config,
        ActionRouter router,
        AudioController audio,
        SystemMonitor monitor,
        LogRingBuffer log,
        Action onClientsChanged)
    {
        _config = config;
        _router = router;
        _audio = audio;
        _monitor = monitor;
        _log = log;
        _onClientsChanged = onClientsChanged;
    }

    public bool HasClients => !_clients.IsEmpty;

    public IReadOnlyList<ConnectedClientInfo> GetConnectedClients() =>
        _clients.Values
            .Select(c => new ConnectedClientInfo(c.Id, c.DeviceId, c.RemoteIp, c.DeviceLabel, c.ConnectedAt, c.LastActiveAt))
            .OrderByDescending(c => c.LastActiveAt)
            .ToList();

    public async Task HandleAsync(HttpContext ctx, WebSocket ws, TrustedDeviceInfo? session, CancellationToken shutdownToken)
    {
        var id = Guid.NewGuid().ToString("N")[..10];
        var ip = AuthService.NormalizeIp(ctx.Connection.RemoteIpAddress?.ToString());
        var label = !string.IsNullOrWhiteSpace(session?.DeviceLabel)
            ? session.DeviceLabel
            : ParseDeviceLabel(ctx.Request.Headers.UserAgent.ToString());
        var conn = new ClientConn
        {
            Id = id,
            DeviceId = session?.DeviceId ?? $"guest-{id}",
            RemoteIp = ip,
            DeviceLabel = label,
            ConnectedAt = DateTimeOffset.Now,
            LastActiveAt = DateTimeOffset.Now,
            Socket = ws
        };
        _clients[id] = conn;
        _log.Info("WS", $"Client connected: {label} ({ip})");
        _onClientsChanged();

        await SendJsonAsync(conn, new
        {
            type = "hello",
            serverName = _config.Current.ServerName,
            deviceId = conn.DeviceId,
            deviceLabel = conn.DeviceLabel,
            audio = _audio.GetState(),
            telemetry = _monitor.Sample()
        }).ConfigureAwait(false);

        var buffer = new byte[16 * 1024];
        try
        {
            while (ws.State == WebSocketState.Open && !shutdownToken.IsCancellationRequested)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), shutdownToken).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Bye", CancellationToken.None).ConfigureAwait(false);
                        return;
                    }
                    if (ms.Length + result.Count > MaxMessageBytes)
                    {
                        _log.Warn("WS", $"Rejected oversized message from {label} ({ip})");
                        await ws.CloseAsync(WebSocketCloseStatus.MessageTooBig, "Message exceeds 256 KB limit", CancellationToken.None).ConfigureAwait(false);
                        return;
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text) continue;
                conn.LastActiveAt = DateTimeOffset.Now;
                var json = Encoding.UTF8.GetString(ms.ToArray());
                await ProcessMessageAsync(conn, json).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal server shutdown
        }
        catch (WebSocketException)
        {
            // Normal client disconnect
        }
        catch (Exception ex)
        {
            _log.Debug("WS", $"Client {id} error: {ex.Message}");
        }
        finally
        {
            _clients.TryRemove(id, out _);
            conn.DisposeLock();
            _log.Info("WS", $"Client disconnected: {label} ({ip})");
            _onClientsChanged();
        }
    }

    public async Task BroadcastJsonAsync(object payload)
    {
        if (_clients.IsEmpty) return;
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, WebJson.Options));
        foreach (var conn in _clients.Values)
        {
            if (conn.Socket.State == WebSocketState.Open)
                await SendBytesAsync(conn, bytes).ConfigureAwait(false);
        }
    }

    public async Task CloseDeviceAsync(string deviceId, WebSocketCloseStatus status, string reason)
    {
        var targets = _clients.Values
            .Where(c => string.Equals(c.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        foreach (var conn in targets)
            await CloseConnAsync(conn, status, reason).ConfigureAwait(false);
    }

    public async Task CloseAllAsync(WebSocketCloseStatus status, string reason)
    {
        foreach (var conn in _clients.Values.ToArray())
            await CloseConnAsync(conn, status, reason).ConfigureAwait(false);
    }

    private static async Task CloseConnAsync(ClientConn conn, WebSocketCloseStatus status, string reason)
    {
        try
        {
            if (conn.Socket.State == WebSocketState.Open || conn.Socket.State == WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await conn.Socket.CloseAsync(status, reason, cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            try { conn.Socket.Abort(); } catch { }
        }
    }

    public void Clear()
    {
        foreach (var conn in _clients.Values)
            conn.DisposeLock();
        _clients.Clear();
    }

    private async Task ProcessMessageAsync(ClientConn conn, string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeEl)) return;
            var type = typeEl.GetString()?.ToLowerInvariant() ?? string.Empty;

            switch (type)
            {
                case "move":
                case "scroll":
                {
                    var p = new Dictionary<string, object?>
                    {
                        ["dx"] = root.TryGetProperty("dx", out var dx) ? dx.GetDouble() : 0,
                        ["dy"] = root.TryGetProperty("dy", out var dy) ? dy.GetDouble() : 0
                    };
                    _router.Execute(new ActionRequest("openremote.input", type == "move" ? "input.move" : "input.scroll", p));
                    break;
                }
                case "click":
                case "dblclick":
                case "mousedown":
                case "mouseup":
                {
                    var btn = root.TryGetProperty("button", out var b) ? b.GetString() : "left";
                    _router.Execute(new ActionRequest("openremote.input", "input." + type, new() { ["button"] = btn }));
                    break;
                }
                case "text":
                {
                    var txt = root.TryGetProperty("text", out var t) ? t.GetString() : string.Empty;
                    _router.Execute(new ActionRequest("openremote.input", "input.text", new() { ["text"] = txt }));
                    break;
                }
                case "key":
                case "keydown":
                case "keyup":
                {
                    var key = root.TryGetProperty("key", out var k) ? k.GetString() : string.Empty;
                    _router.Execute(new ActionRequest("openremote.input", "input." + type, new() { ["key"] = key }));
                    break;
                }
                case "combo":
                {
                    if (root.TryGetProperty("keys", out var ks))
                        _router.Execute(new ActionRequest("openremote.input", "input.combo", new() { ["keys"] = ks }));
                    break;
                }
                case "action":
                {
                    var reqId = root.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                    var remoteId = root.TryGetProperty("remoteId", out var rEl) ? rEl.GetString() ?? "" : "";
                    var action = root.TryGetProperty("action", out var aEl) ? aEl.GetString() ?? "" : "";
                    Dictionary<string, object?>? prms = null;
                    if (root.TryGetProperty("params", out var pEl) && pEl.ValueKind == JsonValueKind.Object)
                        prms = JsonSerializer.Deserialize<Dictionary<string, object?>>(pEl.GetRawText(), WebJson.Options);

                    var res = _router.Execute(new ActionRequest(remoteId, action, prms));
                    await SendJsonAsync(conn, new
                    {
                        type = "ack",
                        id = reqId,
                        remoteId,
                        action,
                        ok = res.Ok,
                        message = res.Message,
                        data = res.Data
                    }).ConfigureAwait(false);
                    break;
                }
                case "ping":
                    await SendJsonAsync(conn, new { type = "pong" }).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex)
        {
            _log.Debug("WS", $"Bad frame from {conn.Id}: {ex.Message}");
        }
    }

    private static Task SendJsonAsync(ClientConn conn, object payload) =>
        SendBytesAsync(conn, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, WebJson.Options)));

    private static async Task SendBytesAsync(ClientConn conn, byte[] bytes)
    {
        if (conn.IsDisposed) return;
        try
        {
            await conn.SendLock.WaitAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        try
        {
            if (conn.Socket.State == WebSocketState.Open)
                await conn.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // Ignore closed socket
        }
        finally
        {
            try { if (!conn.IsDisposed) conn.SendLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public static string ParseDeviceLabel(string ua)
    {
        if (string.IsNullOrWhiteSpace(ua)) return "Web Client";
        if (ua.Contains("iPhone", StringComparison.OrdinalIgnoreCase)) return "iPhone";
        if (ua.Contains("iPad", StringComparison.OrdinalIgnoreCase)) return "iPad";
        if (ua.Contains("Android", StringComparison.OrdinalIgnoreCase)) return "Android Device";
        if (ua.Contains("Windows", StringComparison.OrdinalIgnoreCase)) return "Windows Browser";
        if (ua.Contains("Macintosh", StringComparison.OrdinalIgnoreCase)) return "Mac Browser";
        return "Web Browser";
    }
}
