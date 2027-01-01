namespace OpenRemote.Core.Config;

public static class AppInfo
{
    public const string Name = "OpenRemote";
    public const string Version = "0.0.3";
    public const string Tagline = "Free, open local network (Wi-Fi / LAN) PC remote control";
    public const string License = "MIT License";
    public const string GitHubRepoUrl = "https://github.com/yeasir19/OpenRemote";
    public const string GitHubReleasesUrl = "https://github.com/yeasir19/OpenRemote/releases";
    public const string GitHubIssuesUrl = "https://github.com/yeasir19/OpenRemote/issues";
    public const string SponsorUrl = "https://buy.polar.sh/polar_cl_vkP6pbY4of6mlt0KkdBwbD54l95a2UcpZsmp921e52Q";
}

public sealed class AppConfig
{
    public const int CurrentConfigVersion = 2;
    public const int DefaultHttpPort = 9710;
    public const int DefaultDiscoveryPort = 9711;

    public int ConfigVersion { get; set; } = CurrentConfigVersion;
    public string ServerName { get; set; } = Environment.MachineName;
    public int HttpPort { get; set; } = DefaultHttpPort;
    public int DiscoveryPort { get; set; } = DefaultDiscoveryPort;
    public bool EnableDiscovery { get; set; } = true;
    public bool AutoStart { get; set; } = false;
    public bool StartMinimized { get; set; } = false;
    public bool EnableHttps { get; set; } = false;

    // Persisted desktop log filter preferences (default Time range = "all")
    public string LogLevelFilter { get; set; } = "Info";
    public string LogTimeRange { get; set; } = "all";
    public string SkippedUpdateVersion { get; set; } = string.Empty;

    // Persisted desktop window bounds (0 = default centered size)
    public double WindowWidth { get; set; } = 0;
    public double WindowHeight { get; set; } = 0;
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public bool WindowMaximized { get; set; } = false;

    /// <summary>
    /// Security mode: "none" (open on LAN), "pin" (single shared PIN/password), or "users" (per-user credentials).
    /// </summary>
    public string SecurityMode { get; set; } = "none";
    public string? PinHash { get; set; }
    public List<UserCredential> Users { get; set; } = new();

    public double TouchpadSensitivity { get; set; } = 1.35;
    public double ScrollSensitivity { get; set; } = 1.0;
    public bool InvertScroll { get; set; } = false;

    public List<string> DisabledRemotes { get; set; } = new();
    public string CustomRemotesDirectory { get; set; } = string.Empty;
    public List<PinnedApp> PinnedApps { get; set; } = DefaultPinnedApps();

    public static List<PinnedApp> DefaultPinnedApps() => new()
    {
        new PinnedApp { Id = "explorer", Name = "File Explorer", Command = "explorer.exe", Arguments = "" },
        new PinnedApp { Id = "notepad", Name = "Notepad", Command = "notepad.exe", Arguments = "" },
        new PinnedApp { Id = "calc", Name = "Calculator", Command = "calc.exe", Arguments = "" },
        new PinnedApp { Id = "taskmgr", Name = "Task Manager", Command = "taskmgr.exe", Arguments = "" },
        new PinnedApp { Id = "cmd", Name = "Terminal", Command = "cmd.exe", Arguments = "" }
    };
}

public sealed class UserCredential
{
    public string Username { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
}

public sealed class PinnedApp
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Command { get; set; } = string.Empty;
    public string Arguments { get; set; } = string.Empty;
}
