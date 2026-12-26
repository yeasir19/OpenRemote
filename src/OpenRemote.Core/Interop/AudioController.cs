using System.Runtime.InteropServices;

namespace OpenRemote.Core.Interop;

/// <summary>
/// Controls Windows master audio volume and mute state via cached Core Audio COM (IAudioEndpointVolume).
/// </summary>
public sealed class AudioController
{
    private const int eRender = 0;
    private const int eMultimedia = 1;
    private const uint CLSCTX_ALL = 23;

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject { }

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int NotImpl1();
        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppDevice);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr pNotify);
        int UnregisterControlChangeNotify(IntPtr pNotify);
        int GetChannelCount(out int pnChannelCount);
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        int GetMasterVolumeLevel(out float pfLevelDB);
        int GetMasterVolumeLevelScalar(out float pfLevel);
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        int GetMute(out bool pbMute);
    }

    public sealed record AudioState(int VolumePercent, bool Muted, bool Available);

    private readonly object _gate = new();
    private IAudioEndpointVolume? _cachedEndpoint;
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;
    private static readonly TimeSpan EndpointTtl = TimeSpan.FromSeconds(15);

    public AudioState GetState() => WithEndpoint(ep =>
    {
        ep.GetMasterVolumeLevelScalar(out float level);
        ep.GetMute(out bool muted);
        return new AudioState((int)Math.Round(Math.Clamp(level, 0f, 1f) * 100f), muted, true);
    });

    public AudioState SetVolume(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        return WithEndpoint(ep =>
        {
            var ctx = Guid.Empty;
            ep.SetMasterVolumeLevelScalar(percent / 100f, ref ctx);
            ep.GetMute(out bool muted);
            return new AudioState(percent, muted, true);
        });
    }

    public AudioState SetMute(bool muted) => WithEndpoint(ep =>
    {
        var ctx = Guid.Empty;
        ep.SetMute(muted, ref ctx);
        ep.GetMasterVolumeLevelScalar(out float level);
        return new AudioState((int)Math.Round(Math.Clamp(level, 0f, 1f) * 100f), muted, true);
    });

    public AudioState ToggleMute()
    {
        var current = GetState();
        return current.Available ? SetMute(!current.Muted) : current;
    }

    private AudioState WithEndpoint(Func<IAudioEndpointVolume, AudioState> op)
    {
        lock (_gate)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    var ep = GetOrCreateEndpointUnsafe();
                    if (ep == null) return new AudioState(0, false, false);
                    return op(ep);
                }
                catch
                {
                    ReleaseCachedUnsafe();
                }
            }
            return new AudioState(0, false, false);
        }
    }

    private IAudioEndpointVolume? GetOrCreateEndpointUnsafe()
    {
        if (_cachedEndpoint != null && DateTimeOffset.UtcNow - _cachedAt < EndpointTtl)
            return _cachedEndpoint;

        ReleaseCachedUnsafe();
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out var device) != 0 || device == null)
                return null;
            try
            {
                var iid = typeof(IAudioEndpointVolume).GUID;
                if (device.Activate(ref iid, CLSCTX_ALL, IntPtr.Zero, out var obj) != 0)
                    return null;
                _cachedEndpoint = obj as IAudioEndpointVolume;
                _cachedAt = DateTimeOffset.UtcNow;
                return _cachedEndpoint;
            }
            finally
            {
                Marshal.ReleaseComObject(device);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(enumerator);
        }
    }

    private void ReleaseCachedUnsafe()
    {
        if (_cachedEndpoint != null)
        {
            try { Marshal.ReleaseComObject(_cachedEndpoint); } catch { }
            _cachedEndpoint = null;
        }
        _cachedAt = DateTimeOffset.MinValue;
    }
}
