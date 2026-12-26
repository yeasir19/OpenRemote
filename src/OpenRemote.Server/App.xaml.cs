using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using Microsoft.Win32;
using OpenRemote.Core.Config;
using OpenRemote.Core.Interop;
using OpenRemote.Core.Ipc;
using OpenRemote.Core.Logging;
using OpenRemote.Core.Network;
using OpenRemote.Core.Remotes;
using OpenRemote.Core.Security;
using OpenRemote.Server.Web;
using Forms = System.Windows.Forms;

namespace OpenRemote.Server;

public partial class App : System.Windows.Application
{
    private const string MutexName = "Global\\OpenRemote.SingleInstance.v1";
    private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "OpenRemote";

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    private Mutex? _instanceMutex;
    private SingleInstanceIpc? _ipc;
    private Forms.NotifyIcon? _trayIcon;
    private MainWindow? _mainWindow;
    private bool _exiting;

    public ConfigStore ConfigStore { get; private set; } = null!;
    public LogRingBuffer LogBuffer { get; private set; } = null!;
    public AuthService AuthService { get; private set; } = null!;
    public RemoteRegistry RemoteRegistry { get; private set; } = null!;
    public ActionRouter ActionRouter { get; private set; } = null!;
    public WebHostService WebHost { get; private set; } = null!;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, ex) =>
        {
            LogBuffer?.Error("UI", $"Unhandled UI error: {ex.Exception.Message}");
            ex.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ex) =>
        {
            if (ex.ExceptionObject is Exception err)
                LogBuffer?.Error("Fatal", err.ToString());
        };

        try
        {
            var args = e.Args ?? Array.Empty<string>();
            if (await HandleRemoteCliArgsAsync(args))
            {
                Shutdown(0);
                return;
            }

            _instanceMutex = new Mutex(true, MutexName, out bool isFirst);
            if (!isFirst)
            {
                await SingleInstanceIpc.TrySendAsync("SHOW");
                Shutdown(0);
                return;
            }

            LogBuffer = new LogRingBuffer(1500);
            ConfigStore = new ConfigStore();
            LogBuffer.EnableFileLogging(Path.Combine(ConfigStore.DataDirectory, "logs"));

            if (!string.IsNullOrEmpty(ConfigStore.LastLoadWarning))
                LogBuffer.Warn("Config", ConfigStore.LastLoadWarning);

            var sessionsPath = Path.Combine(ConfigStore.DataDirectory, "sessions.json");
            AuthService = new AuthService(sessionsPath);
            RemoteRegistry = new RemoteRegistry(ConfigStore, LogBuffer);

            var input = new InputController();
            var audio = new AudioController();
            var windows = new WindowController();
            var power = new PowerController();
            var clipboard = new ClipboardBridge();
            var monitor = new SystemMonitor(windows);
            var discovery = new DiscoveryService(ConfigStore, LogBuffer);

            ActionRouter = new ActionRouter(
                ConfigStore, RemoteRegistry, input, audio, windows, power, clipboard, monitor, LogBuffer);

            WebHost = new WebHostService(
                ConfigStore, AuthService, RemoteRegistry, ActionRouter, audio, monitor, discovery, LogBuffer);

            _ipc = new SingleInstanceIpc(HandleIpcCommandAsync);
            _ipc.Start();

            SetupTrayIcon();
            _mainWindow = new MainWindow(this);

            bool startMin = args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase)) ||
                            ConfigStore.Current.StartMinimized;
            if (!startMin)
                _mainWindow.Show();

            await WebHost.StartAsync();
            SyncAutoStart(ConfigStore.Current.AutoStart);
            ConfigStore.ConfigChanged += OnConfigChanged;
        }
        catch (Exception ex)
        {
            LogBuffer?.Error("Startup", ex.ToString());
            System.Windows.MessageBox.Show(
                $"OpenRemote failed to start:\n{ex.Message}",
                "OpenRemote",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private static void OnConfigChanged(AppConfig cfg) => SyncAutoStart(cfg.AutoStart);

    private static async Task<bool> HandleRemoteCliArgsAsync(string[] args)
    {
        foreach (var arg in args)
        {
            switch (arg.ToLowerInvariant())
            {
                case "--show":
                    await SingleInstanceIpc.TrySendAsync("SHOW");
                    return true;
                case "--stop":
                    await SingleInstanceIpc.TrySendAsync("STOP");
                    return true;
                case "--restart":
                    await SingleInstanceIpc.TrySendAsync("RESTART");
                    return true;
                case "--status":
                {
                    var reply = await SingleInstanceIpc.TrySendAsync("STATUS") ?? "RUNNING=false";
                    WriteCliOutput(reply);
                    return true;
                }
            }
        }
        return false;
    }

    private static void WriteCliOutput(string text)
    {
        try
        {
            AttachConsole(-1);
            Console.WriteLine(text);
        }
        catch
        {
            // Ignore when invoked without an attachable console
        }
    }

    private async Task<string> HandleIpcCommandAsync(string command)
    {
        switch (command.ToUpperInvariant())
        {
            case "SHOW":
                Dispatcher.Invoke(ShowDashboard);
                return "OK";
            case "RESTART":
                await WebHost.RestartAsync();
                return "RESTARTED";
            case "STOP":
                Dispatcher.Invoke(ExitApplication);
                return "STOPPING";
            case "STATUS":
                return $"RUNNING={WebHost.IsRunning};PORT={WebHost.BoundPort};CLIENTS={WebHost.GetConnectedClients().Count};TRUSTED={AuthService.GetTrustedDevices().Count}";
            default:
                return "UNKNOWN";
        }
    }

    private void SetupTrayIcon()
    {
        var icoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        Icon icon = File.Exists(icoPath) ? new Icon(icoPath) : SystemIcons.Application;

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open OpenRemote", null, (_, _) => ShowDashboard());
        var toggleItem = new Forms.ToolStripMenuItem("Stop Server");
        toggleItem.Click += async (_, _) =>
        {
            try
            {
                if (WebHost.IsRunning) await WebHost.StopAsync();
                else await WebHost.StartAsync();
            }
            catch (Exception ex) { LogBuffer?.Error("Tray", ex.Message); }
        };
        menu.Items.Add(toggleItem);
        menu.Items.Add("Open Phone Remote", null, (_, _) =>
        {
            var scheme = ConfigStore.Current.EnableHttps ? "https" : "http";
            OpenUrl($"{scheme}://localhost:{ConfigStore.Current.HttpPort}/client");
        });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Restart Server", null, async (_, _) =>
        {
            try { await WebHost.RestartAsync(); }
            catch (Exception ex) { LogBuffer?.Error("Tray", ex.Message); }
        });
        menu.Items.Add("Exit OpenRemote", null, (_, _) => ExitApplication());
        menu.Opening += (_, _) =>
        {
            toggleItem.Text = WebHost.IsRunning ? "Stop Server" : "Start Server";
        };

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = icon,
            Text = $"OpenRemote v{AppInfo.Version}",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => ShowDashboard();
        WebHost.StateChanged += () =>
        {
            if (_trayIcon == null) return;
            var status = WebHost.IsRunning ? $"Running (:{WebHost.BoundPort})" : "Stopped";
            var text = $"OpenRemote v{AppInfo.Version} • {status}";
            _trayIcon.Text = text.Length > 63 ? text[..63] : text;
        };
    }

    public void ShowDashboard()
    {
        if (_mainWindow == null) return;
        if (!_mainWindow.IsVisible) _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    public static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch { }
    }

    public static void SyncAutoStart(bool enable)
    {
        try
        {
            // Clean up legacy HKCU\Run entry (Windows ignores requireAdministrator apps there)
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: true);
            key?.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
        catch { }

        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;

            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            if (enable)
            {
                psi.ArgumentList.Add("/Create");
                psi.ArgumentList.Add("/TN");
                psi.ArgumentList.Add(RunValueName);
                psi.ArgumentList.Add("/TR");
                psi.ArgumentList.Add($"\"{exe}\" --minimized");
                psi.ArgumentList.Add("/SC");
                psi.ArgumentList.Add("ONLOGON");
                psi.ArgumentList.Add("/RL");
                psi.ArgumentList.Add("HIGHEST");
                psi.ArgumentList.Add("/F");
            }
            else
            {
                psi.ArgumentList.Add("/Delete");
                psi.ArgumentList.Add("/TN");
                psi.ArgumentList.Add(RunValueName);
                psi.ArgumentList.Add("/F");
            }

            using var p = Process.Start(psi);
            p?.WaitForExit(5000);
        }
        catch { }
    }

    public async void ExitApplication()
    {
        if (_exiting) return;
        _exiting = true;
        try
        {
            ConfigStore.ConfigChanged -= OnConfigChanged;
            _mainWindow?.DetachEvents();
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
            _ipc?.Dispose();
            RemoteRegistry?.Dispose();
            if (WebHost != null)
                await WebHost.DisposeAsync();
            _instanceMutex?.ReleaseMutex();
            _instanceMutex?.Dispose();
        }
        catch (Exception ex)
        {
            LogBuffer?.Error("Shutdown", ex.Message);
        }
        Shutdown(0);
    }
}
