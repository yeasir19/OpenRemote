using System.Runtime.InteropServices;
using static OpenRemote.Core.Interop.Win32Native;

namespace OpenRemote.Core.Interop;

/// <summary>
/// Translates remote pointer, scroll, key, and text commands into Win32 SendInput calls.
/// </summary>
public sealed class InputController
{
    private double _fracX;
    private double _fracY;
    private readonly object _moveLock = new();

    private static readonly Dictionary<string, ushort> KeyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["backspace"] = 0x08, ["back"] = 0x08,
        ["tab"] = 0x09,
        ["enter"] = 0x0D, ["return"] = 0x0D,
        ["shift"] = 0x10, ["lshift"] = 0xA0, ["rshift"] = 0xA1,
        ["ctrl"] = 0x11, ["control"] = 0x11, ["lctrl"] = 0xA2, ["rctrl"] = 0xA3,
        ["alt"] = 0x12, ["menu"] = 0x12, ["lalt"] = 0xA4, ["ralt"] = 0xA5,
        ["pause"] = 0x13, ["capslock"] = 0x14,
        ["esc"] = 0x1B, ["escape"] = 0x1B,
        ["space"] = 0x20, ["spacebar"] = 0x20, [" "] = 0x20,
        ["pageup"] = 0x21, ["pgup"] = 0x21,
        ["pagedown"] = 0x22, ["pgdn"] = 0x22,
        ["end"] = 0x23, ["home"] = 0x24,
        ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
        ["printscreen"] = 0x2C, ["prtsc"] = 0x2C, ["snapshot"] = 0x2C,
        ["insert"] = 0x2D, ["ins"] = 0x2D,
        ["delete"] = 0x2E, ["del"] = 0x2E,
        ["win"] = 0x5B, ["lwin"] = 0x5B, ["rwin"] = 0x5C, ["apps"] = 0x5D,
        ["f1"] = 0x70, ["f2"] = 0x71, ["f3"] = 0x72, ["f4"] = 0x73,
        ["f5"] = 0x74, ["f6"] = 0x75, ["f7"] = 0x76, ["f8"] = 0x77,
        ["f9"] = 0x78, ["f10"] = 0x79, ["f11"] = 0x7A, ["f12"] = 0x7B,
        ["numlock"] = 0x90, ["scrolllock"] = 0x91,
        ["num0"] = 0x60, ["num1"] = 0x61, ["num2"] = 0x62, ["num3"] = 0x63, ["num4"] = 0x64,
        ["num5"] = 0x65, ["num6"] = 0x66, ["num7"] = 0x67, ["num8"] = 0x68, ["num9"] = 0x69,
        ["multiply"] = 0x6A, ["num*"] = 0x6A,
        ["add"] = 0x6B, ["num+"] = 0x6B,
        ["subtract"] = 0x6D, ["num-"] = 0x6D,
        ["decimal"] = 0x6E, ["num."] = 0x6E,
        ["divide"] = 0x6F, ["num/"] = 0x6F,
        ["browser_back"] = 0xA6, ["browser_forward"] = 0xA7, ["browser_refresh"] = 0xA8,
        ["browser_stop"] = 0xA9, ["browser_search"] = 0xAA, ["browser_favorites"] = 0xAB,
        ["browser_home"] = 0xAC,
        ["volume_mute"] = 0xAD, ["mute"] = 0xAD,
        ["volume_down"] = 0xAE, ["vol_down"] = 0xAE,
        ["volume_up"] = 0xAF, ["vol_up"] = 0xAF,
        ["media_next"] = 0xB0, ["next"] = 0xB0,
        ["media_prev"] = 0xB1, ["prev"] = 0xB1, ["previous"] = 0xB1,
        ["media_stop"] = 0xB2,
        ["media_play_pause"] = 0xB3, ["play_pause"] = 0xB3, ["playpause"] = 0xB3,
        ["plus"] = 0xBB, ["="] = 0xBB, ["comma"] = 0xBC, [","] = 0xBC,
        ["minus"] = 0xBD, ["-"] = 0xBD, ["period"] = 0xBE, ["."] = 0xBE,
        ["slash"] = 0xBF, ["/"] = 0xBF, ["oem_3"] = 0xC0, ["`"] = 0xC0, ["tilde"] = 0xC0, ["backtick"] = 0xC0,
        ["semicolon"] = 0xBA, [";"] = 0xBA,
        ["lbracket"] = 0xDB, ["["] = 0xDB,
        ["backslash"] = 0xDC, ["\\"] = 0xDC,
        ["rbracket"] = 0xDD, ["]"] = 0xDD,
        ["quote"] = 0xDE, ["'"] = 0xDE
    };

    private static readonly HashSet<ushort> ExtendedKeys = new()
    {
        0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28,
        0x2C, 0x2D, 0x2E, 0x5B, 0x5C, 0x5D, 0x6F,
        0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xAB, 0xAC,
        0xAD, 0xAE, 0xAF, 0xB0, 0xB1, 0xB2, 0xB3
    };

    public void MoveMouseRelative(double dx, double dy)
    {
        int ix, iy;
        lock (_moveLock)
        {
            _fracX += dx;
            _fracY += dy;
            ix = (int)Math.Truncate(_fracX);
            iy = (int)Math.Truncate(_fracY);
            _fracX -= ix;
            _fracY -= iy;
        }
        if (ix == 0 && iy == 0) return;

        SendMouseInput(new MOUSEINPUT
        {
            dx = ix,
            dy = iy,
            dwFlags = MOUSEEVENTF_MOVE
        });
    }

    public void ClickAtNormalized(double normX, double normY, int monitorIndex = 0, string button = "left")
    {
        normX = Math.Clamp(normX, 0.0, 1.0);
        normY = Math.Clamp(normY, 0.0, 1.0);

        System.Drawing.Rectangle target;
        if (monitorIndex == -1)
        {
            target = System.Windows.Forms.SystemInformation.VirtualScreen;
        }
        else
        {
            var screens = System.Windows.Forms.Screen.AllScreens;
            target = (monitorIndex >= 0 && monitorIndex < screens.Length)
                ? screens[monitorIndex].Bounds
                : System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
        }

        var vScreen = System.Windows.Forms.SystemInformation.VirtualScreen;
        int screenX = target.Left + (int)Math.Round(normX * Math.Max(1, target.Width - 1));
        int screenY = target.Top + (int)Math.Round(normY * Math.Max(1, target.Height - 1));

        int absX = (int)Math.Round((screenX - vScreen.Left) * 65535.0 / Math.Max(1, vScreen.Width - 1));
        int absY = (int)Math.Round((screenY - vScreen.Top) * 65535.0 / Math.Max(1, vScreen.Height - 1));

        SendMouseInput(new MOUSEINPUT
        {
            dx = absX,
            dy = absY,
            dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK
        });
        MouseClick(button);
    }

    public void MouseDown(string button = "left")
    {
        var flag = button.ToLowerInvariant() switch
        {
            "right" => MOUSEEVENTF_RIGHTDOWN,
            "middle" => MOUSEEVENTF_MIDDLEDOWN,
            _ => MOUSEEVENTF_LEFTDOWN
        };
        SendMouseInput(new MOUSEINPUT { dwFlags = flag });
    }

    public void MouseUp(string button = "left")
    {
        var flag = button.ToLowerInvariant() switch
        {
            "right" => MOUSEEVENTF_RIGHTUP,
            "middle" => MOUSEEVENTF_MIDDLEUP,
            _ => MOUSEEVENTF_LEFTUP
        };
        SendMouseInput(new MOUSEINPUT { dwFlags = flag });
    }

    public void MouseClick(string button = "left")
    {
        var (down, up) = button.ToLowerInvariant() switch
        {
            "right" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            "middle" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP)
        };
        SendBatch(new[]
        {
            MakeMouse(new MOUSEINPUT { dwFlags = down }),
            MakeMouse(new MOUSEINPUT { dwFlags = up })
        });
    }

    public void MouseDoubleClick(string button = "left")
    {
        MouseClick(button);
        MouseClick(button);
    }

    public void Scroll(int deltaX, int deltaY)
    {
        var list = new List<INPUT>(2);
        if (deltaY != 0)
        {
            list.Add(MakeMouse(new MOUSEINPUT
            {
                dwFlags = MOUSEEVENTF_WHEEL,
                mouseData = unchecked((uint)deltaY)
            }));
        }
        if (deltaX != 0)
        {
            list.Add(MakeMouse(new MOUSEINPUT
            {
                dwFlags = MOUSEEVENTF_HWHEEL,
                mouseData = unchecked((uint)deltaX)
            }));
        }
        if (list.Count > 0) SendBatch(list.ToArray());
    }

    public bool KeyPress(string key)
    {
        if (string.Equals(key?.Trim(), "apps", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key?.Trim(), "contextmenu", StringComparison.OrdinalIgnoreCase))
        {
            // Shift+F10 opens the context menu reliably across Explorer, browsers, and Win11 apps
            // where synthesized VK_APPS (0x5D) is often ignored.
            return KeyCombo("shift", "f10");
        }
        if (!TryResolveVirtualKey(key ?? string.Empty, out var vk)) return false;
        var scan = (ushort)MapVirtualKeyW(vk, 0);
        var ext = ExtendedKeys.Contains(vk) ? KEYEVENTF_EXTENDEDKEY : 0u;
        SendBatch(new[]
        {
            MakeKey(vk, scan, ext),
            MakeKey(vk, scan, ext | KEYEVENTF_KEYUP)
        });
        return true;
    }

    public bool KeyDown(string key)
    {
        if (!TryResolveVirtualKey(key, out var vk)) return false;
        var scan = (ushort)MapVirtualKeyW(vk, 0);
        var ext = ExtendedKeys.Contains(vk) ? KEYEVENTF_EXTENDEDKEY : 0u;
        SendBatch(new[] { MakeKey(vk, scan, ext) });
        return true;
    }

    public bool KeyUp(string key)
    {
        if (!TryResolveVirtualKey(key, out var vk)) return false;
        var scan = (ushort)MapVirtualKeyW(vk, 0);
        var ext = ExtendedKeys.Contains(vk) ? KEYEVENTF_EXTENDEDKEY : 0u;
        SendBatch(new[] { MakeKey(vk, scan, ext | KEYEVENTF_KEYUP) });
        return true;
    }

    public bool KeyCombo(params string[] keys)
    {
        var vks = new List<ushort>();
        foreach (var k in keys)
        {
            if (TryResolveVirtualKey(k, out var vk)) vks.Add(vk);
        }
        if (vks.Count == 0) return false;

        var inputs = new List<INPUT>(vks.Count * 2);
        foreach (var vk in vks)
        {
            var scan = (ushort)MapVirtualKeyW(vk, 0);
            var ext = ExtendedKeys.Contains(vk) ? KEYEVENTF_EXTENDEDKEY : 0u;
            inputs.Add(MakeKey(vk, scan, ext));
        }
        for (int i = vks.Count - 1; i >= 0; i--)
        {
            var vk = vks[i];
            var scan = (ushort)MapVirtualKeyW(vk, 0);
            var ext = ExtendedKeys.Contains(vk) ? KEYEVENTF_EXTENDEDKEY : 0u;
            inputs.Add(MakeKey(vk, scan, ext | KEYEVENTF_KEYUP));
        }
        SendBatch(inputs.ToArray());
        return true;
    }

    public void SendText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var inputs = new List<INPUT>(text.Length * 2);
        foreach (var ch in text)
        {
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                inputs.Add(MakeKey(0x0D, 0, 0));
                inputs.Add(MakeKey(0x0D, 0, KEYEVENTF_KEYUP));
                continue;
            }
            inputs.Add(MakeKey(0, ch, KEYEVENTF_UNICODE));
            inputs.Add(MakeKey(0, ch, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
        }
        if (inputs.Count > 0) SendBatch(inputs.ToArray());
    }

    public static bool TryResolveVirtualKey(string key, out ushort vk)
    {
        vk = 0;
        if (string.IsNullOrWhiteSpace(key)) return false;
        var trimmed = key.Trim();
        if (KeyMap.TryGetValue(trimmed, out vk)) return true;

        if (trimmed.Length == 1)
        {
            char c = trimmed[0];
            if (c is >= 'a' and <= 'z') { vk = (ushort)char.ToUpperInvariant(c); return true; }
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') { vk = c; return true; }
            short scan = VkKeyScanW(c);
            if (scan != -1) { vk = (ushort)(scan & 0xFF); return true; }
        }
        return false;
    }

    private static INPUT MakeMouse(MOUSEINPUT mi) => new()
    {
        type = INPUT_MOUSE,
        u = new InputUnion { mi = mi }
    };

    private static INPUT MakeKey(ushort vk, ushort scan, uint flags) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion
        {
            ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags }
        }
    };

    private static void SendMouseInput(MOUSEINPUT mi) => SendBatch(new[] { MakeMouse(mi) });

    private static void SendBatch(INPUT[] inputs)
    {
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }
}
