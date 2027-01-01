using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.IO;
using System.Windows.Forms;
using static OpenRemote.Core.Interop.Win32Native;

namespace OpenRemote.Core.Interop;

public sealed record MonitorInfo(int Index, string Name, bool IsPrimary, int Width, int Height);

/// <summary>
/// System power actions, validated process/URL launching, and multi-monitor screenshot capture.
/// </summary>
public sealed class PowerController
{
    private static readonly ImageCodecInfo JpegCodec =
        ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    private static readonly HashSet<string> BlockedSchemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "ms-msdt", "search-ms", "ms-cxh", "ms-appinstaller", "file"
    };

    public bool LockScreen() => LockWorkStation();

    public void MonitorOff() =>
        PostMessageW(HWND_BROADCAST, WM_SYSCOMMAND, new IntPtr(SC_MONITORPOWER), new IntPtr(2));

    public bool Sleep() => SetSuspendState(hibernate: false, forceCritical: false, disableWakeEvent: false);

    public bool Hibernate() => SetSuspendState(hibernate: true, forceCritical: false, disableWakeEvent: false);

    public void Shutdown(int delaySeconds = 5) =>
        RunShutdown($"/s /t {Math.Clamp(delaySeconds, 0, 3600)}");

    public void Restart(int delaySeconds = 5) =>
        RunShutdown($"/r /t {Math.Clamp(delaySeconds, 0, 3600)}");

    public void AbortShutdown() => RunShutdown("/a");

    public void SignOut() => ExitWindowsEx(0, 0);

    public IReadOnlyList<MonitorInfo> ListMonitors()
    {
        var screens = Screen.AllScreens;
        var list = new List<MonitorInfo>(screens.Length);
        for (int i = 0; i < screens.Length; i++)
        {
            var s = screens[i];
            list.Add(new MonitorInfo(i, s.DeviceName, s.Primary, s.Bounds.Width, s.Bounds.Height));
        }
        return list;
    }

    public void Launch(string fileNameOrUrl, string? arguments = null)
    {
        if (string.IsNullOrWhiteSpace(fileNameOrUrl))
            throw new ArgumentException("Launch target cannot be empty.", nameof(fileNameOrUrl));

        var trimmed = fileNameOrUrl.Trim();
        if (trimmed.Any(char.IsControl))
            throw new ArgumentException("Launch target contains invalid control characters.", nameof(fileNameOrUrl));

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            !uri.IsFile &&
            BlockedSchemes.Contains(uri.Scheme))
        {
            throw new ArgumentException($"URI scheme '{uri.Scheme}' is blocked for security.", nameof(fileNameOrUrl));
        }

        var psi = new ProcessStartInfo
        {
            FileName = trimmed,
            Arguments = arguments ?? string.Empty,
            UseShellExecute = true
        };
        Process.Start(psi);
    }

    public byte[] CaptureScreenJpeg(int maxWidth = 1920, long quality = 85L, int monitorIndex = 0)
    {
        Rectangle bounds;
        if (monitorIndex == -1)
        {
            bounds = SystemInformation.VirtualScreen;
        }
        else
        {
            var screens = Screen.AllScreens;
            bounds = (monitorIndex >= 0 && monitorIndex < screens.Length)
                ? screens[monitorIndex].Bounds
                : Screen.PrimaryScreen?.Bounds ?? new Rectangle(0, 0, 1920, 1080);
        }

        if (bounds.Width < 1 || bounds.Height < 1)
            bounds = new Rectangle(0, 0, 1920, 1080);

        using var full = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(full))
        {
            g.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size);
            DrawCursorOverlay(g, bounds);
        }

        Bitmap target = full;
        Bitmap? resized = null;
        if (maxWidth > 0 && bounds.Width > maxWidth)
        {
            int newH = Math.Max(1, (int)Math.Round(bounds.Height * (maxWidth / (double)bounds.Width)));
            resized = new Bitmap(maxWidth, newH, PixelFormat.Format24bppRgb);
            using var rg = Graphics.FromImage(resized);
            rg.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            rg.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
            rg.DrawImage(full, 0, 0, maxWidth, newH);
            target = resized;
        }

        try
        {
            using var ms = new MemoryStream();
            using var ep = new EncoderParameters(1);
            ep.Param[0] = new EncoderParameter(Encoder.Quality, Math.Clamp(quality, 30L, 95L));
            target.Save(ms, JpegCodec, ep);
            return ms.ToArray();
        }
        finally
        {
            resized?.Dispose();
        }
    }

    private static void DrawCursorOverlay(Graphics g, Rectangle bounds)
    {
        try
        {
            var ci = new Win32Native.CURSORINFO { cbSize = Marshal.SizeOf<Win32Native.CURSORINFO>() };
            if (!Win32Native.GetCursorInfo(ref ci) ||
                (ci.flags & Win32Native.CURSOR_SHOWING) == 0 ||
                ci.hCursor == IntPtr.Zero)
            {
                return;
            }

            int hotX = 0;
            int hotY = 0;
            if (Win32Native.GetIconInfo(ci.hCursor, out var iconInfo))
            {
                try
                {
                    hotX = iconInfo.xHotspot;
                    hotY = iconInfo.yHotspot;
                }
                finally
                {
                    if (iconInfo.hbmMask != IntPtr.Zero) Win32Native.DeleteObject(iconInfo.hbmMask);
                    if (iconInfo.hbmColor != IntPtr.Zero) Win32Native.DeleteObject(iconInfo.hbmColor);
                }
            }

            int cx = ci.ptScreenPos.X - bounds.X - hotX;
            int cy = ci.ptScreenPos.Y - bounds.Y - hotY;
            if (cx < -64 || cy < -64 || cx > bounds.Width + 64 || cy > bounds.Height + 64)
                return;

            IntPtr hdc = g.GetHdc();
            try
            {
                Win32Native.DrawIconEx(hdc, cx, cy, ci.hCursor, 0, 0, 0, IntPtr.Zero, Win32Native.DI_NORMAL);
            }
            finally
            {
                g.ReleaseHdc(hdc);
            }
        }
        catch
        {
            // Ignore cursor draw errors on locked/headless desktops so screen capture still succeeds
        }
    }

    private static void RunShutdown(string args)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "shutdown.exe",
            Arguments = args,
            CreateNoWindow = true,
            UseShellExecute = false
        });
    }
}
