using System.Diagnostics;
using System.Text;
using System.Text.Json;
using OpenRemote.Core.Config;
using OpenRemote.Core.Interop;
using OpenRemote.Core.Logging;

namespace OpenRemote.Core.Remotes;

/// <summary>
/// Routes remote actions from HTTP/WebSocket clients to Windows input, audio, window, power, and custom handlers.
/// </summary>
public sealed class ActionRouter
{
    private readonly ConfigStore _config;
    private readonly RemoteRegistry _registry;
    private readonly InputController _input;
    private readonly AudioController _audio;
    private readonly WindowController _windows;
    private readonly PowerController _power;
    private readonly ClipboardBridge _clipboard;
    private readonly SystemMonitor _monitor;
    private readonly LogRingBuffer _log;
    private readonly InstalledAppsService _installedApps;
    private readonly MediaInfoHelper _mediaInfo;

    public ActionRouter(
        ConfigStore config,
        RemoteRegistry registry,
        InputController input,
        AudioController audio,
        WindowController windows,
        PowerController power,
        ClipboardBridge clipboard,
        SystemMonitor monitor,
        LogRingBuffer log,
        InstalledAppsService? installedApps = null)
    {
        _config = config;
        _registry = registry;
        _input = input;
        _audio = audio;
        _windows = windows;
        _power = power;
        _clipboard = clipboard;
        _monitor = monitor;
        _log = log;
        _installedApps = installedApps ?? new InstalledAppsService();
        _mediaInfo = new MediaInfoHelper(windows);
    }

    public ActionResult Execute(ActionRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.Action))
            return new ActionResult(false, "Action is required.");

        var disabled = _config.Current.DisabledRemotes;
        if (!string.IsNullOrWhiteSpace(req.RemoteId) &&
            disabled.Contains(req.RemoteId, StringComparer.OrdinalIgnoreCase))
        {
            return new ActionResult(false, $"Remote '{req.RemoteId}' is disabled.");
        }

        try
        {
            return Dispatch(req);
        }
        catch (Exception ex)
        {
            _log.Error("Router", $"Action '{req.Action}' failed: {ex.Message}");
            return new ActionResult(false, ex.Message);
        }
    }

    private ActionResult Dispatch(ActionRequest req)
    {
        var act = req.Action.Trim().ToLowerInvariant();
        var p = req.Params;

        // Input / Touchpad / Keyboard
        switch (act)
        {
            case "input.move":
            {
                double sens = _config.Current.TouchpadSensitivity;
                double dx = GetDouble(p, "dx") * sens;
                double dy = GetDouble(p, "dy") * sens;
                _input.MoveMouseRelative(dx, dy);
                return new ActionResult(true);
            }
            case "input.click":
                _input.MouseClick(GetString(p, "button", "left"));
                return new ActionResult(true);
            case "input.click_at":
            {
                double nx = GetDouble(p, "x");
                double ny = GetDouble(p, "y");
                int mon = GetInt(p, "monitor", 0);
                string btn = GetString(p, "button", "left");
                _input.ClickAtNormalized(nx, ny, mon, btn);
                return new ActionResult(true);
            }
            case "input.rightclick":
                _input.MouseClick("right");
                return new ActionResult(true);
            case "input.dblclick":
                _input.MouseDoubleClick(GetString(p, "button", "left"));
                return new ActionResult(true);
            case "input.mousedown":
                _input.MouseDown(GetString(p, "button", "left"));
                return new ActionResult(true);
            case "input.mouseup":
                _input.MouseUp(GetString(p, "button", "left"));
                return new ActionResult(true);
            case "input.scroll":
            {
                double sens = _config.Current.ScrollSensitivity;
                int sign = _config.Current.InvertScroll ? -1 : 1;
                int dx = (int)Math.Round(GetDouble(p, "dx") * sens * sign);
                int dy = (int)Math.Round(GetDouble(p, "dy") * sens * sign);
                _input.Scroll(dx, dy);
                return new ActionResult(true);
            }
            case "input.text":
                _input.SendText(GetString(p, "text"));
                return new ActionResult(true);
            case "input.key":
                return _input.KeyPress(GetString(p, "key"))
                    ? new ActionResult(true)
                    : new ActionResult(false, "Invalid or unmapped key.");
            case "input.keydown":
                return _input.KeyDown(GetString(p, "key"))
                    ? new ActionResult(true)
                    : new ActionResult(false, "Invalid or unmapped key.");
            case "input.keyup":
                return _input.KeyUp(GetString(p, "key"))
                    ? new ActionResult(true)
                    : new ActionResult(false, "Invalid or unmapped key.");
            case "input.combo":
            {
                var keys = GetStringArray(p, "keys");
                if (keys.Length == 0 || !_input.KeyCombo(keys))
                    return new ActionResult(false, "No valid keys specified for combo.");
                return new ActionResult(true);
            }

            // Media & Volume
            case "media.state":
                return new ActionResult(true, Data: _audio.GetState());
            case "media.nowplaying":
                return new ActionResult(true, Data: _mediaInfo.GetNowPlaying());
            case "media.volume":
                return new ActionResult(true, Data: _audio.SetVolume(GetInt(p, "value", 50)));
            case "media.volup":
                _input.KeyPress("volume_up");
                return new ActionResult(true, Data: _audio.GetState());
            case "media.voldown":
                _input.KeyPress("volume_down");
                return new ActionResult(true, Data: _audio.GetState());
            case "media.mute":
                return new ActionResult(true, Data: _audio.ToggleMute());
            case "media.playpause":
                _input.KeyPress("media_play_pause");
                return new ActionResult(true);
            case "media.next":
                _input.KeyPress("media_next");
                return new ActionResult(true);
            case "media.prev":
                _input.KeyPress("media_prev");
                return new ActionResult(true);
            case "media.stop":
                _input.KeyPress("media_stop");
                return new ActionResult(true);

            // Browser & Streaming
            case "browser.back":
                _input.KeyCombo("alt", "left");
                return new ActionResult(true);
            case "browser.forward":
                _input.KeyCombo("alt", "right");
                return new ActionResult(true);
            case "browser.refresh":
                _input.KeyPress("f5");
                return new ActionResult(true);
            case "browser.newtab":
                _input.KeyCombo("ctrl", "t");
                return new ActionResult(true);
            case "browser.closetab":
                _input.KeyCombo("ctrl", "w");
                return new ActionResult(true);
            case "browser.nexttab":
                _input.KeyCombo("ctrl", "tab");
                return new ActionResult(true);
            case "browser.prevtab":
                _input.KeyCombo("ctrl", "shift", "tab");
                return new ActionResult(true);
            case "browser.address":
                _input.KeyCombo("ctrl", "l");
                return new ActionResult(true);
            case "browser.fullscreen":
                _input.KeyPress("f");
                return new ActionResult(true);
            case "browser.fullscreen_f11":
                _input.KeyPress("f11");
                return new ActionResult(true);
            case "browser.seekback":
                _input.KeyPress("left");
                return new ActionResult(true);
            case "browser.seekfwd":
                _input.KeyPress("right");
                return new ActionResult(true);
            case "browser.space":
                _input.KeyPress("space");
                return new ActionResult(true);
            case "browser.captions":
                _input.KeyPress("c");
                return new ActionResult(true);

            // Presentation
            case "pres.start":
                _input.KeyPress("f5");
                return new ActionResult(true);
            case "pres.current":
                _input.KeyCombo("shift", "f5");
                return new ActionResult(true);
            case "pres.next":
                _input.KeyPress("right");
                return new ActionResult(true);
            case "pres.prev":
                _input.KeyPress("left");
                return new ActionResult(true);
            case "pres.black":
                _input.KeyPress("b");
                return new ActionResult(true);
            case "pres.end":
                _input.KeyPress("esc");
                return new ActionResult(true);

            // Windows
            case "windows.list":
                return new ActionResult(true, Data: _windows.ListWindows());
            case "windows.focus":
                return new ActionResult(_windows.FocusWindow(GetLong(p, "handle")));
            case "windows.minimize":
                return new ActionResult(_windows.MinimizeWindow(GetLong(p, "handle")));
            case "windows.maximize":
                return new ActionResult(_windows.MaximizeWindow(GetLong(p, "handle")));
            case "windows.close":
                return new ActionResult(_windows.CloseWindow(GetLong(p, "handle")));
            case "windows.alttab":
                _input.KeyCombo("alt", "tab");
                return new ActionResult(true);
            case "windows.desktop":
                _input.KeyCombo("win", "d");
                return new ActionResult(true);
            case "windows.snapleft":
                _input.KeyCombo("win", "left");
                return new ActionResult(true);
            case "windows.snapright":
                _input.KeyCombo("win", "right");
                return new ActionResult(true);

            // Power & Screen
            case "power.lock":
                _log.Info("Power", "LockWorkStation invoked");
                return new ActionResult(_power.LockScreen(), "PC locked.");
            case "power.monitor_off":
                _power.MonitorOff();
                return new ActionResult(true, "Display turned off.");
            case "power.sleep":
                _log.Info("Power", "Sleep invoked");
                return new ActionResult(_power.Sleep(), "Sleep requested.");
            case "power.restart":
                _log.Warn("Power", "Restart scheduled (5s)");
                _power.Restart(5);
                return new ActionResult(true, "Restarting in 5 seconds.");
            case "power.shutdown":
                _log.Warn("Power", "Shutdown scheduled (5s)");
                _power.Shutdown(5);
                return new ActionResult(true, "Shutting down in 5 seconds.");
            case "power.abort":
                _power.AbortShutdown();
                return new ActionResult(true, "Pending shutdown canceled.");
            case "power.taskmgr":
                _input.KeyCombo("ctrl", "shift", "esc");
                return new ActionResult(true);
            case "power.monitors":
                return new ActionResult(true, Data: _power.ListMonitors());
            case "power.screenshot":
            {
                int monitorIndex = GetInt(p, "monitor", 0);
                int maxWidth = GetInt(p, "maxWidth", 1920);
                long quality = Math.Clamp(GetInt(p, "quality", 85), 30, 95);
                var bytes = _power.CaptureScreenJpeg(maxWidth: maxWidth, quality: quality, monitorIndex: monitorIndex);
                return new ActionResult(true, Data: new { mime = "image/jpeg", base64 = Convert.ToBase64String(bytes) });
            }

            // Launcher
            case "launcher.apps":
                return new ActionResult(true, Data: _config.Current.PinnedApps);
            case "launcher.installed":
            {
                bool refresh = string.Equals(GetString(p, "refresh"), "true", StringComparison.OrdinalIgnoreCase);
                return new ActionResult(true, Data: _installedApps.GetApps(refresh));
            }
            case "launcher.run_installed":
            {
                var id = GetString(p, "id");
                var shortcutPath = _installedApps.ResolvePath(id);
                if (string.IsNullOrEmpty(shortcutPath))
                    return new ActionResult(false, "App not found.");
                _power.Launch(shortcutPath);
                var appName = System.IO.Path.GetFileNameWithoutExtension(shortcutPath);
                _log.Info("Launcher", $"Started installed app '{appName}'");
                return new ActionResult(true, $"Opened {appName}");
            }
            case "launcher.run":
            {
                var appId = GetString(p, "appId");
                var app = _config.Current.PinnedApps.FirstOrDefault(a =>
                    string.Equals(a.Id, appId, StringComparison.OrdinalIgnoreCase));
                if (app == null) return new ActionResult(false, "App not found.");
                _power.Launch(app.Command, app.Arguments);
                _log.Info("Launcher", $"Started '{app.Name}'");
                return new ActionResult(true, $"Launched {app.Name}");
            }
            case "launcher.open":
            {
                var target = GetString(p, "target");
                if (string.IsNullOrWhiteSpace(target)) return new ActionResult(false, "Target is required.");
                _power.Launch(target);
                _log.Info("Launcher", $"Opened '{target}'");
                return new ActionResult(true, $"Opened {target}");
            }

            // Clipboard
            case "clipboard.get":
                return new ActionResult(true, Data: new { text = _clipboard.GetText() });
            case "clipboard.set":
            {
                var text = GetString(p, "text");
                _clipboard.SetText(text);
                return new ActionResult(true, "Clipboard updated.");
            }

            // Monitor & Running Apps
            case "monitor.sample":
                return new ActionResult(true, Data: _monitor.Sample());
            case "monitor.specs":
                return new ActionResult(true, Data: _monitor.GetSpecs());
            case "apps.running":
                return new ActionResult(true, Data: _monitor.GetRunningApps());
            case "apps.kill":
            {
                int pid = GetInt(p, "pid", 0);
                var (ok, msg) = _monitor.KillApp(pid);
                if (ok) _log.Info("Apps", msg);
                return new ActionResult(ok, msg);
            }
            case "wol.send":
            {
                var mac = GetString(p, "mac");
                OpenRemote.Core.Network.WakeOnLan.Send(mac);
                return new ActionResult(true, $"Wake packet sent to {mac}");
            }
        }

        // Custom JSON Remote button dispatch: "custom.<buttonId>"
        if (act.StartsWith("custom.", StringComparison.OrdinalIgnoreCase))
        {
            var cr = _registry.GetCustomRemote(req.RemoteId);
            if (cr == null) return new ActionResult(false, $"Custom remote '{req.RemoteId}' not found.");
            var btnId = act["custom.".Length..];
            var btn = cr.Buttons.FirstOrDefault(b => string.Equals(b.Id, btnId, StringComparison.OrdinalIgnoreCase));
            if (btn == null) return new ActionResult(false, $"Button '{btnId}' not found.");
            return ExecuteCustomButton(btn);
        }

        return new ActionResult(false, $"Unknown action '{req.Action}'.");
    }

    private ActionResult ExecuteCustomButton(CustomRemoteButton btn)
    {
        if (string.IsNullOrWhiteSpace(btn.Value))
            return new ActionResult(false, $"Custom button '{btn.Label}' has an empty value.");

        switch (btn.Kind.ToLowerInvariant())
        {
            case "key":
                return _input.KeyPress(btn.Value)
                    ? new ActionResult(true)
                    : new ActionResult(false, $"Unknown key '{btn.Value}'.");
            case "combo":
                var parts = btn.Value.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                return parts.Length > 0 && _input.KeyCombo(parts)
                    ? new ActionResult(true)
                    : new ActionResult(false, $"Invalid key combo '{btn.Value}'.");
            case "text":
                _input.SendText(btn.Value);
                return new ActionResult(true);
            case "launch":
                _power.Launch(btn.Value);
                return new ActionResult(true);
            case "cmd":
                RunShell("cmd.exe", $"/c {btn.Value}");
                return new ActionResult(true, $"Executed cmd: {btn.Label}");
            case "powershell":
                var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(btn.Value));
                RunShell("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}");
                return new ActionResult(true, $"Executed PowerShell: {btn.Label}");
            default:
                return new ActionResult(false, $"Unsupported custom button kind '{btn.Kind}'.");
        }
    }

    private static void RunShell(string exe, string args)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = exe,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    private static string GetString(Dictionary<string, object?>? p, string key, string fallback = "")
    {
        if (p == null || !p.TryGetValue(key, out var val) || val == null) return fallback;
        if (val is JsonElement je) return je.ValueKind == JsonValueKind.String ? je.GetString() ?? fallback : je.ToString();
        return val.ToString() ?? fallback;
    }

    private static double GetDouble(Dictionary<string, object?>? p, string key, double fallback = 0)
    {
        if (p == null || !p.TryGetValue(key, out var val) || val == null) return fallback;
        if (val is JsonElement je && je.ValueKind == JsonValueKind.Number) return je.GetDouble();
        return double.TryParse(val.ToString(), out var d) ? d : fallback;
    }

    private static int GetInt(Dictionary<string, object?>? p, string key, int fallback = 0) =>
        (int)Math.Round(GetDouble(p, key, fallback));

    private static long GetLong(Dictionary<string, object?>? p, string key, long fallback = 0)
    {
        if (p == null || !p.TryGetValue(key, out var val) || val == null) return fallback;
        if (val is JsonElement je && je.ValueKind == JsonValueKind.Number) return je.GetInt64();
        return long.TryParse(val.ToString(), out var l) ? l : fallback;
    }

    private static string[] GetStringArray(Dictionary<string, object?>? p, string key)
    {
        if (p == null || !p.TryGetValue(key, out var val) || val == null) return Array.Empty<string>();
        if (val is JsonElement je && je.ValueKind == JsonValueKind.Array)
            return je.EnumerateArray().Select(e => e.ToString()).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        if (val is IEnumerable<string> arr) return arr.ToArray();
        return new[] { val.ToString() ?? string.Empty }.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
    }
}
