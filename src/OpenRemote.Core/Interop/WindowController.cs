using System.Diagnostics;
using System.Text;
using static OpenRemote.Core.Interop.Win32Native;

namespace OpenRemote.Core.Interop;

public sealed record DesktopWindowInfo(long Handle, string Title, uint ProcessId, string ProcessName, bool IsForeground);

/// <summary>
/// Enumerates and controls visible top-level desktop windows.
/// </summary>
public sealed class WindowController
{
    public IReadOnlyList<DesktopWindowInfo> ListWindows()
    {
        var fg = GetForegroundWindow();
        var list = new List<DesktopWindowInfo>();
        var procNames = new Dictionary<uint, string>();

        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            int len = GetWindowTextLengthW(hWnd);
            if (len <= 0) return true;

            var sb = new StringBuilder(len + 1);
            GetWindowTextW(hWnd, sb, sb.Capacity);
            var title = sb.ToString().Trim();
            if (string.IsNullOrEmpty(title) || title == "Program Manager") return true;

            GetWindowThreadProcessId(hWnd, out uint pid);
            if (!procNames.TryGetValue(pid, out var pname))
            {
                try
                {
                    using var p = Process.GetProcessById((int)pid);
                    pname = p.ProcessName;
                }
                catch
                {
                    pname = "unknown";
                }
                procNames[pid] = pname;
            }

            list.Add(new DesktopWindowInfo(hWnd.ToInt64(), title, pid, pname, hWnd == fg));
            return true;
        }, IntPtr.Zero);

        return list;
    }

    public string GetForegroundWindowTitle()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return string.Empty;
        int len = GetWindowTextLengthW(fg);
        if (len <= 0) return string.Empty;
        var sb = new StringBuilder(len + 1);
        GetWindowTextW(fg, sb, sb.Capacity);
        return sb.ToString();
    }

    public bool FocusWindow(long handle)
    {
        var hWnd = new IntPtr(handle);
        if (IsIconic(hWnd)) ShowWindow(hWnd, SW_RESTORE);
        else ShowWindow(hWnd, SW_SHOW);

        var fg = GetForegroundWindow();
        uint curThread = GetCurrentThreadId();
        uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;

        if (fgThread != 0 && fgThread != curThread)
        {
            AttachThreadInput(curThread, fgThread, true);
            bool ok = SetForegroundWindow(hWnd);
            AttachThreadInput(curThread, fgThread, false);
            return ok;
        }
        return SetForegroundWindow(hWnd);
    }

    public bool MinimizeWindow(long handle) => ShowWindow(new IntPtr(handle), SW_MINIMIZE);
    public bool MaximizeWindow(long handle) => ShowWindow(new IntPtr(handle), SW_MAXIMIZE);
    public bool CloseWindow(long handle) => PostMessageW(new IntPtr(handle), WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
}
