using System.IO;
using System.Text.Json;
using OpenRemote.Core.Config;
using OpenRemote.Core.Logging;

namespace OpenRemote.Core.Remotes;

/// <summary>
/// Manages built-in remotes and hot-reloaded custom JSON remotes from disk.
/// </summary>
public sealed class RemoteRegistry : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly ConfigStore _config;
    private readonly LogRingBuffer _log;
    private readonly object _gate = new();
    private readonly Dictionary<string, CustomRemoteFile> _customRemotes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _customFilePaths = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _debounceCts;

    public event Action? RemotesChanged;

    public RemoteRegistry(ConfigStore config, LogRingBuffer log)
    {
        _config = config;
        _log = log;
        Reload();
        StartWatcher();
    }

    public IReadOnlyList<RemoteDefinition> GetAll()
    {
        var disabled = new HashSet<string>(_config.Current.DisabledRemotes, StringComparer.OrdinalIgnoreCase);
        var list = BuiltInRemotes().Select(r => r with { Enabled = !disabled.Contains(r.Id) }).ToList();

        lock (_gate)
        {
            foreach (var cr in _customRemotes.Values.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase))
            {
                var controls = cr.Buttons.Select(b => new RemoteControlDef(
                    b.Id,
                    "button",
                    b.Label,
                    $"custom.{b.Id}",
                    null,
                    b.Color,
                    new Dictionary<string, object?> { ["kind"] = b.Kind, ["value"] = b.Value })).ToList();

                list.Add(new RemoteDefinition(
                    cr.Id,
                    cr.Name,
                    string.IsNullOrWhiteSpace(cr.Category) ? "Custom" : cr.Category,
                    cr.Description,
                    string.IsNullOrWhiteSpace(cr.Icon) ? "sliders" : cr.Icon,
                    IsBuiltIn: false,
                    Enabled: !disabled.Contains(cr.Id),
                    Controls: controls));
            }
        }

        return list;
    }

    public CustomRemoteFile? GetCustomRemote(string id)
    {
        lock (_gate) return _customRemotes.TryGetValue(id, out var cr) ? cr : null;
    }

    public void Reload()
    {
        var dir = _config.Current.CustomRemotesDirectory;
        Directory.CreateDirectory(dir);
        var loaded = new Dictionary<string, CustomRemoteFile>(StringComparer.OrdinalIgnoreCase);
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in Directory.EnumerateFiles(dir, "*.json"))
        {
            try
            {
                var json = File.ReadAllText(file);
                var cr = JsonSerializer.Deserialize<CustomRemoteFile>(json, JsonOpts);
                if (cr == null) continue;
                if (string.IsNullOrWhiteSpace(cr.Id))
                    cr.Id = "custom." + Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                if (string.IsNullOrWhiteSpace(cr.Name))
                    cr.Name = Path.GetFileNameWithoutExtension(file);
                for (int i = 0; i < cr.Buttons.Count; i++)
                {
                    if (string.IsNullOrWhiteSpace(cr.Buttons[i].Id))
                        cr.Buttons[i].Id = $"btn{i + 1}";
                }
                loaded[cr.Id] = cr;
                paths[cr.Id] = file;
            }
            catch (Exception ex)
            {
                _log.Warn("Remotes", $"Failed to parse custom remote {Path.GetFileName(file)}: {ex.Message}");
            }
        }

        lock (_gate)
        {
            _customRemotes.Clear();
            _customFilePaths.Clear();
            foreach (var kv in loaded) _customRemotes[kv.Key] = kv.Value;
            foreach (var kv in paths) _customFilePaths[kv.Key] = kv.Value;
        }
        _log.Info("Remotes", $"Loaded {BuiltInRemotes().Count} built-in and {loaded.Count} custom remotes.");
        RemotesChanged?.Invoke();
    }

    public bool DeleteCustomRemote(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        string? filePath;
        lock (_gate)
        {
            _customFilePaths.TryGetValue(id, out filePath);
        }
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return false;
        File.Delete(filePath);
        Reload();
        return true;
    }

    public string SaveCustomRemote(string fileName, string jsonContent)
    {
        var cr = JsonSerializer.Deserialize<CustomRemoteFile>(jsonContent, JsonOpts)
            ?? throw new InvalidOperationException("Invalid custom remote JSON.");
        var safeName = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(safeName))
            safeName = string.IsNullOrWhiteSpace(cr.Id) ? "custom-remote" : cr.Id.Replace('.', '-');
        foreach (char bad in Path.GetInvalidFileNameChars())
            safeName = safeName.Replace(bad, '_');

        var dir = _config.Current.CustomRemotesDirectory;
        Directory.CreateDirectory(dir);
        var outPath = Path.Combine(dir, safeName + ".json");
        File.WriteAllText(outPath, jsonContent);
        Reload();
        return outPath;
    }

    private void StartWatcher()
    {
        try
        {
            var dir = _config.Current.CustomRemotesDirectory;
            Directory.CreateDirectory(dir);
            _watcher = new FileSystemWatcher(dir, "*.json")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
                EnableRaisingEvents = true
            };
            _watcher.Created += (_, _) => ScheduleReload();
            _watcher.Changed += (_, _) => ScheduleReload();
            _watcher.Deleted += (_, _) => ScheduleReload();
            _watcher.Renamed += (_, _) => ScheduleReload();
        }
        catch (Exception ex)
        {
            _log.Warn("Remotes", $"File watcher unavailable: {ex.Message}");
        }
    }

    private void ScheduleReload()
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            try { _debounceCts?.Cancel(); } catch { }
            _debounceCts?.Dispose();
            _debounceCts = new CancellationTokenSource();
            cts = _debounceCts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(150, cts.Token).ConfigureAwait(false);
                Reload();
            }
            catch (OperationCanceledException)
            {
                // Replaced by newer filesystem event
            }
        });
    }

    public void Dispose()
    {
        lock (_gate)
        {
            try { _debounceCts?.Cancel(); } catch { }
            _debounceCts?.Dispose();
            _debounceCts = null;
        }
        _watcher?.Dispose();
    }

    private static IReadOnlyList<RemoteDefinition> BuiltInRemotes() => new List<RemoteDefinition>
    {
        new("openremote.input", "Basic Input", "Input",
            "Smooth relative touchpad, multi-finger scroll, mouse buttons, and full PC keyboard.",
            "touchpad", true, true, new()
            {
                new("pad", "touchpad", "Touchpad", "input.move"),
                new("left", "button", "Left Click", "input.click"),
                new("right", "button", "Right Click", "input.rightclick"),
                new("text", "text", "Type Text", "input.text")
            }),
        new("openremote.media", "Media & Volume", "Media",
            "Master Windows volume slider, mute toggle, play/pause, next/prev track.",
            "volume", true, true, new()
            {
                new("vol", "slider", "Master Volume", "media.volume"),
                new("mute", "button", "Mute", "media.mute"),
                new("prev", "button", "Previous", "media.prev"),
                new("play", "button", "Play / Pause", "media.playpause"),
                new("next", "button", "Next", "media.next"),
                new("stop", "button", "Stop", "media.stop")
            }),
        new("openremote.browser", "Browser & Streaming", "Media",
            "Control YouTube, Netflix, Chrome, Edge, tabs, seek, captions, and fullscreen.",
            "globe", true, true, new()
            {
                new("back", "button", "Back", "browser.back"),
                new("fwd", "button", "Forward", "browser.forward"),
                new("refresh", "button", "Refresh", "browser.refresh"),
                new("newtab", "button", "New Tab", "browser.newtab"),
                new("closetab", "button", "Close Tab", "browser.closetab"),
                new("nexttab", "button", "Next Tab", "browser.nexttab"),
                new("fullscreen", "button", "Fullscreen", "browser.fullscreen"),
                new("seekback", "button", "-10s", "browser.seekback"),
                new("seekfwd", "button", "+10s", "browser.seekfwd"),
                new("playspace", "button", "Space / Play", "browser.space")
            }),
        new("openremote.presentation", "Presentation", "Productivity",
            "PowerPoint / Slides navigation, start slideshow, black screen, and exit.",
            "slides", true, true, new()
            {
                new("start", "button", "Start (F5)", "pres.start"),
                new("current", "button", "From Current", "pres.current"),
                new("prev", "button", "Previous Slide", "pres.prev"),
                new("next", "button", "Next Slide", "pres.next"),
                new("black", "button", "Black Screen", "pres.black"),
                new("end", "button", "End (Esc)", "pres.end")
            }),
        new("openremote.windows", "Window Switcher", "System",
            "List open desktop windows, switch focus, snap left/right, minimize, maximize, or close.",
            "window", true, true, new()
            {
                new("list", "button", "Refresh Windows", "windows.list"),
                new("alttab", "button", "Alt+Tab", "windows.alttab"),
                new("desktop", "button", "Show Desktop", "windows.desktop"),
                new("snapleft", "button", "Snap Left", "windows.snapleft"),
                new("snapright", "button", "Snap Right", "windows.snapright")
            }),
        new("openremote.power", "Power & Screen", "System",
            "Lock PC, turn off display, sleep, restart, shutdown, task manager, and screen preview.",
            "power", true, true, new()
            {
                new("lock", "button", "Lock PC", "power.lock"),
                new("monitor", "button", "Monitor Off", "power.monitor_off"),
                new("sleep", "button", "Sleep", "power.sleep"),
                new("restart", "button", "Restart (5s)", "power.restart"),
                new("shutdown", "button", "Shutdown (5s)", "power.shutdown"),
                new("abort", "button", "Cancel Shutdown", "power.abort"),
                new("taskmgr", "button", "Task Manager", "power.taskmgr"),
                new("screenshot", "button", "Screen Preview", "power.screenshot")
            }),
        new("openremote.launcher", "App & URL Launcher", "Utilities",
            "Launch pinned Windows apps or open any website URL directly on your PC.",
            "rocket", true, true, new()
            {
                new("open", "text", "Open URL or Path", "launcher.open")
            }),
        new("openremote.clipboard", "Clipboard Sync", "Utilities",
            "Send text from your phone to the PC clipboard or pull PC clipboard text to your phone.",
            "clipboard", true, true, new()
            {
                new("get", "button", "Read PC Clipboard", "clipboard.get"),
                new("set", "text", "Send to PC Clipboard", "clipboard.set")
            }),
        new("openremote.monitor", "System Monitor", "Utilities",
            "Live Windows CPU, RAM, battery, uptime, and active window telemetry.",
            "activity", true, true, new()
            {
                new("sample", "button", "Sample Telemetry", "monitor.sample")
            })
    };
}
