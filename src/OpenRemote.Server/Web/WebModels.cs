using System.Net.WebSockets;
using System.Text.Json;
using OpenRemote.Core.Config;

namespace OpenRemote.Server.Web;

public sealed record ConnectedClientInfo(
    string Id,
    string DeviceId,
    string RemoteIp,
    string DeviceLabel,
    DateTimeOffset ConnectedAt,
    DateTimeOffset LastActiveAt);

public sealed record ManagedDeviceInfo(
    string DeviceId,
    string DeviceLabel,
    string Username,
    string RemoteIp,
    bool IsOnline,
    bool IsPaired,
    DateTimeOffset ConnectedAt,
    DateTimeOffset LastActiveAt,
    DateTimeOffset? ExpiresAt);

internal static class WebJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };
}

internal sealed class ClientConn
{
    public string Id { get; init; } = string.Empty;
    public string DeviceId { get; init; } = string.Empty;
    public string RemoteIp { get; init; } = string.Empty;
    public string DeviceLabel { get; init; } = string.Empty;
    public DateTimeOffset ConnectedAt { get; init; }
    public DateTimeOffset LastActiveAt { get; set; }
    public WebSocket Socket { get; init; } = null!;
    public SemaphoreSlim SendLock { get; } = new(1, 1);
    private int _disposed;

    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void DisposeLock()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try { SendLock.Dispose(); } catch { }
        }
    }
}

internal sealed record LoginRequest(
    string? Username,
    string? Secret,
    string? DeviceLabel = null,
    bool? RememberDevice = null);

internal sealed record RenameDeviceRequest(string? DeviceLabel);
internal sealed record SaveCustomRemoteRequest(string? FileName, string? Json);

internal sealed class ConfigPatchRequest
{
    public string? ServerName { get; set; }
    public int? HttpPort { get; set; }
    public int? DiscoveryPort { get; set; }
    public bool? EnableDiscovery { get; set; }
    public bool? AutoStart { get; set; }
    public bool? StartMinimized { get; set; }
    public bool? EnableHttps { get; set; }
    public string? SecurityMode { get; set; }
    public string? NewPin { get; set; }
    public List<UserPatch>? Users { get; set; }
    public double? TouchpadSensitivity { get; set; }
    public double? ScrollSensitivity { get; set; }
    public bool? InvertScroll { get; set; }
    public List<string>? DisabledRemotes { get; set; }
    public List<PinnedApp>? PinnedApps { get; set; }
}

internal sealed class UserPatch
{
    public string Username { get; set; } = string.Empty;
    public string? Password { get; set; }
}
