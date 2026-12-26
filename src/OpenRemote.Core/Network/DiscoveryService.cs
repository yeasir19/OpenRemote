using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using OpenRemote.Core.Config;
using OpenRemote.Core.Logging;

namespace OpenRemote.Core.Network;

/// <summary>
/// Responds to UDP LAN auto-discovery probes so OpenRemote clients can find the server automatically.
/// </summary>
public sealed class DiscoveryService : IDisposable
{
    private readonly ConfigStore _config;
    private readonly LogRingBuffer _log;
    private CancellationTokenSource? _cts;
    private UdpClient? _udp;
    private Task? _loopTask;

    public DiscoveryService(ConfigStore config, LogRingBuffer log)
    {
        _config = config;
        _log = log;
    }

    public bool IsRunning { get; private set; }
    public string? LastError { get; private set; }

    public void Start()
    {
        Stop();
        var cfg = _config.Current;
        if (!cfg.EnableDiscovery)
        {
            LastError = null;
            return;
        }

        UdpClient? udp = null;
        try
        {
            _cts = new CancellationTokenSource();
            udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.EnableBroadcast = true;
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, cfg.DiscoveryPort));
            _udp = udp;
            IsRunning = true;
            LastError = null;
            _log.Info("Discovery", $"UDP auto-discovery listening on port {cfg.DiscoveryPort}");
            _loopTask = Task.Run(() => ListenLoopAsync(_udp, _cts.Token));
        }
        catch (Exception ex)
        {
            try { udp?.Close(); udp?.Dispose(); } catch { }
            _udp = null;
            IsRunning = false;
            LastError = ex.Message;
            _log.Warn("Discovery", $"Failed to start UDP discovery on port {cfg.DiscoveryPort}: {ex.Message}");
        }
    }

    private async Task ListenLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                var msg = Encoding.UTF8.GetString(result.Buffer).Trim();
                if (!msg.StartsWith("OPENREMOTE_DISCOVER", StringComparison.OrdinalIgnoreCase))
                    continue;

                var cfg = _config.Current;
                var payload = JsonSerializer.Serialize(new
                {
                    product = "OpenRemote",
                    version = AppInfo.Version,
                    name = cfg.ServerName,
                    httpPort = cfg.HttpPort,
                    ips = NetworkHelper.GetLanAddresses().Select(a => a.IpAddress).ToArray(),
                    authRequired = cfg.SecurityMode != "none"
                });
                var bytes = Encoding.UTF8.GetBytes(payload);
                await udp.SendAsync(bytes, bytes.Length, result.RemoteEndPoint).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.Debug("Discovery", $"Receive error: {ex.Message}");
            }
        }
    }

    public void Stop()
    {
        IsRunning = false;
        try { _cts?.Cancel(); } catch { }
        try { _udp?.Close(); _udp?.Dispose(); } catch { }
        _udp = null;
        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose() => Stop();
}
