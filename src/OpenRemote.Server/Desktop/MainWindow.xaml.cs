using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using OpenRemote.Core.Config;
using OpenRemote.Core.Interop;
using OpenRemote.Core.Logging;
using OpenRemote.Core.Network;
using OpenRemote.Core.Security;
using OpenRemote.Server.Services;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;

namespace OpenRemote.Server;

public partial class MainWindow : Window
{
    private sealed record DeviceRow(string DeviceId, string Title, string Subtitle, WpfBrush StatusBrush, Visibility RevokeVisibility);
    private sealed record RemoteCardRow(string Id, string Name, string Description, string BadgeText, WpfBrush BadgeBg, WpfBrush BadgeFg, string ToggleText, Visibility DeleteVisibility);
    private sealed record UserRow(string Username, string Display);
    private sealed record PinnedAppRow(string Id, string Name, string CommandDisplay);

    private static readonly WpfBrush OnlineBrush = CreateFrozenBrush(52, 211, 153);
    private static readonly WpfBrush OfflineBrush = CreateFrozenBrush(119, 130, 161);
    private static readonly WpfBrush RedBrush = CreateFrozenBrush(251, 113, 133);
    private static readonly WpfBrush OnlinePillBg = CreateFrozenBrush(20, 53, 43);
    private static readonly WpfBrush ErrorPillBg = CreateFrozenBrush(52, 25, 37);
    private static readonly WpfBrush WarnPillBg = CreateFrozenBrush(58, 45, 21);
    private static readonly WpfBrush AmberBrush = CreateFrozenBrush(251, 191, 36);

    private readonly App _app;
    private readonly DispatcherTimer _refreshTimer;
    private readonly SystemMonitor _localMonitor = new(new WindowController());
    private readonly GitHubUpdaterService _updater = new();
    private UpdateCheckResult? _pendingUpdate;
    private DispatcherTimer? _updateTimer;
    private bool _isUpdating;
    private int _firewallCheckPort;
    private DateTimeOffset _lastFirewallCheck = DateTimeOffset.MinValue;
    private int _firewallChecking;
    private bool _savingSettings;
    private bool _userStopped;
    private volatile bool _logsDirty = true;
    private bool _eventsAttached;
    private readonly BlurEffect _aboutBlur = new() { Radius = 10, RenderingBias = RenderingBias.Performance };

    private List<UserCredential> _stagedUsers = new();
    private List<PinnedApp> _stagedApps = new();
    private string _primaryMac = string.Empty;
    private DispatcherTimer? _searchDemoTimer;
    private int _demoTermIdx;
    private int _demoCharIdx;
    private bool _demoDeleting;
    private int _demoPauseTicks;
    private static readonly string[] LogDemoTerms =
    [
        "Search 'Server'...",
        "Search 'Auth'...",
        "Search 'Settings'...",
        "Search 'Error'...",
        "Search '192.168'..."
    ];

    public MainWindow(App app)
    {
        _app = app;
        InitializeComponent();
        RestoreWindowBounds();

        FooterVersionText.Text = $"Version {AppInfo.Version}";
        CustomJsonBox.Text = """
        {
          "id": "custom.vlc",
          "name": "VLC Quick",
          "category": "Custom",
          "description": "Shortcuts for VLC Media Player",
          "buttons": [
            { "id": "play", "label": "Play / Pause", "kind": "key", "value": "space" },
            { "id": "full", "label": "Fullscreen", "kind": "key", "value": "f" },
            { "id": "back", "label": "Jump Back", "kind": "combo", "value": "ctrl+left" },
            { "id": "fwd", "label": "Jump Forward", "kind": "combo", "value": "ctrl+right" }
          ]
        }
        """;

        TouchSensSlider.ValueChanged += (_, e) =>
            TouchSensLabel.Text = $"{e.NewValue:0.00}×";

        LoadSettingsIntoUi();
        RestoreLogFilterPreferences();
        RefreshRemotesList();
        AttachEvents();
        StartSearchDemoAnimation();
        StartBackgroundUpdateChecks();

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.8) };
        _refreshTimer.Tick += (_, _) =>
        {
            RefreshLiveState();
            FlushLogsIfDirty();
        };
        _refreshTimer.Start();

        RefreshLiveState();
        FlushLogsIfDirty();
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(WpfColor.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private int _lastNavIndex;

    private static void AnimateTabSwitch(UIElement target, int direction, double offsetY, int durationMs)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        if (target.RenderTransform is not TranslateTransform shift)
        {
            shift = new TranslateTransform();
            target.RenderTransform = shift;
        }
        shift.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(direction * offsetY, 0, TimeSpan.FromMilliseconds(durationMs)) { EasingFunction = ease });
        target.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(Math.Max(140, durationMs - 30))) { EasingFunction = ease });
    }

    private void OnNavChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;

        var newIndex = NavOverview.IsChecked == true ? 0
            : NavRemotes.IsChecked == true ? 1
            : NavSettings.IsChecked == true ? 2
            : NavLogs.IsChecked == true ? 3
            : 4;

        TabOverview.Visibility = newIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        TabRemotes.Visibility = newIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        TabSettings.Visibility = newIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
        TabLogs.Visibility = newIndex == 3 ? Visibility.Visible : Visibility.Collapsed;
        TabAbout.Visibility = newIndex == 4 ? Visibility.Visible : Visibility.Collapsed;

        PageTitleText.Text = newIndex switch
        {
            0 => "Overview",
            1 => "Remotes",
            2 => "Settings",
            3 => "Logs",
            _ => "About"
        };

        if (newIndex != _lastNavIndex)
        {
            var direction = newIndex > _lastNavIndex ? 1 : -1;
            _lastNavIndex = newIndex;
            UIElement activeTab = newIndex switch
            {
                0 => TabOverview,
                1 => TabRemotes,
                2 => TabSettings,
                3 => TabLogs,
                _ => TabAbout
            };
            AnimateTabSwitch(activeTab, direction, offsetY: 20, durationMs: 260);
            AnimateTabSwitch(PageTitleText, direction, offsetY: 8, durationMs: 200);
        }

        if (NavRemotes.IsChecked == true) RefreshRemotesList();
        if (NavLogs.IsChecked == true) { _logsDirty = true; FlushLogsIfDirty(); }
        if (NavAbout.IsChecked == true) PopulateAboutInfo();
    }

    private void StartSearchDemoAnimation()
    {
        _searchDemoTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(95) };
        _searchDemoTimer.Tick += (_, _) =>
        {
            if (TabLogs.Visibility != Visibility.Visible || LogFilterBox.IsKeyboardFocused || !string.IsNullOrEmpty(LogFilterBox.Text))
                return;

            if (_demoPauseTicks > 0)
            {
                _demoPauseTicks--;
                return;
            }

            var target = LogDemoTerms[_demoTermIdx];
            if (!_demoDeleting)
            {
                _demoCharIdx++;
                if (_demoCharIdx >= target.Length)
                {
                    _demoCharIdx = target.Length;
                    _demoDeleting = true;
                    _demoPauseTicks = 14;
                }
            }
            else
            {
                _demoCharIdx--;
                if (_demoCharIdx <= 0)
                {
                    _demoCharIdx = 0;
                    _demoDeleting = false;
                    _demoTermIdx = (_demoTermIdx + 1) % LogDemoTerms.Length;
                    _demoPauseTicks = 4;
                }
            }
            LogFilterBox.Tag = target[.._demoCharIdx] + (_demoCharIdx > 0 && !_demoDeleting ? "|" : "");
        };
        _searchDemoTimer.Start();
    }

    private void RestoreLogFilterPreferences()
    {
        var cfg = _app.ConfigStore.Current;
        var savedLevel = string.IsNullOrWhiteSpace(cfg.LogLevelFilter) ? "Info" : cfg.LogLevelFilter;
        var savedRange = string.IsNullOrWhiteSpace(cfg.LogTimeRange) ? "all" : cfg.LogTimeRange;

        foreach (ComboBoxItem item in LogLevelBox.Items)
        {
            if (string.Equals(item.Tag?.ToString(), savedLevel, StringComparison.OrdinalIgnoreCase))
            {
                LogLevelBox.SelectedItem = item;
                break;
            }
        }
        foreach (ComboBoxItem item in LogRangeBox.Items)
        {
            if (string.Equals(item.Tag?.ToString(), savedRange, StringComparison.OrdinalIgnoreCase))
            {
                LogRangeBox.SelectedItem = item;
                break;
            }
        }
    }

    private void RestoreWindowBounds()
    {
        var cfg = _app.ConfigStore.Current;
        if (cfg.WindowWidth >= MinWidth && cfg.WindowHeight >= MinHeight)
        {
            Width = cfg.WindowWidth;
            Height = cfg.WindowHeight;
        }
        if (cfg.WindowLeft.HasValue && cfg.WindowTop.HasValue)
        {
            double vx = SystemParameters.VirtualScreenLeft;
            double vy = SystemParameters.VirtualScreenTop;
            double vw = SystemParameters.VirtualScreenWidth;
            double vh = SystemParameters.VirtualScreenHeight;
            if (cfg.WindowLeft.Value >= vx - 40 && cfg.WindowLeft.Value <= vx + vw - 120 &&
                cfg.WindowTop.Value >= vy - 20 && cfg.WindowTop.Value <= vy + vh - 80)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = cfg.WindowLeft.Value;
                Top = cfg.WindowTop.Value;
            }
        }
        if (cfg.WindowMaximized)
            WindowState = WindowState.Maximized;
    }

    public void SaveWindowBounds()
    {
        try
        {
            bool maximized = WindowState == WindowState.Maximized;
            var bounds = maximized ? RestoreBounds : new Rect(Left, Top, Width, Height);
            if (bounds.Width < MinWidth || bounds.Height < MinHeight) return;

            _app.ConfigStore.Update(cfg =>
            {
                cfg.WindowWidth = Math.Round(bounds.Width);
                cfg.WindowHeight = Math.Round(bounds.Height);
                cfg.WindowLeft = Math.Round(bounds.Left);
                cfg.WindowTop = Math.Round(bounds.Top);
                cfg.WindowMaximized = maximized;
            });
        }
        catch { }
    }

    private void OnConfigChanged(AppConfig _) =>
        Dispatcher.InvokeAsync(() =>
        {
            if (!_savingSettings) LoadSettingsIntoUi();
        });

    private void OnWebStateChanged() => Dispatcher.InvokeAsync(RefreshLiveState);
    private void OnRemotesChanged() => Dispatcher.InvokeAsync(RefreshRemotesList);
    private void OnLogEntryAdded(LogEntry _) => _logsDirty = true;

    private void AttachEvents()
    {
        if (_eventsAttached) return;
        _app.ConfigStore.ConfigChanged += OnConfigChanged;
        _app.WebHost.StateChanged += OnWebStateChanged;
        _app.RemoteRegistry.RemotesChanged += OnRemotesChanged;
        _app.LogBuffer.EntryAdded += OnLogEntryAdded;
        _eventsAttached = true;
    }

    public void DetachEvents()
    {
        SaveWindowBounds();
        if (!_eventsAttached) return;
        _refreshTimer.Stop();
        _searchDemoTimer?.Stop();
        _updateTimer?.Stop();
        _app.ConfigStore.ConfigChanged -= OnConfigChanged;
        _app.WebHost.StateChanged -= OnWebStateChanged;
        _app.RemoteRegistry.RemotesChanged -= OnRemotesChanged;
        _app.LogBuffer.EntryAdded -= OnLogEntryAdded;
        _eventsAttached = false;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        SaveWindowBounds();
        e.Cancel = true;
        Hide();
    }

    private void LoadSettingsIntoUi()
    {
        var cfg = _app.ConfigStore.Current;
        ServerNameBox.Text = cfg.ServerName;
        PortBox.Text = cfg.HttpPort.ToString();
        DiscPortBox.Text = cfg.DiscoveryPort.ToString();
        AutoStartCheck.IsChecked = cfg.AutoStart;
        EnableDiscCheck.IsChecked = cfg.EnableDiscovery;
        InvertScrollCheck.IsChecked = cfg.InvertScroll;
        EnableHttpsCheck.IsChecked = cfg.EnableHttps;
        TouchSensSlider.Value = Math.Clamp(cfg.TouchpadSensitivity, 0.4, 3.5);
        TouchSensLabel.Text = $"{TouchSensSlider.Value:0.00}×";
        SecurityBox.SelectedIndex = cfg.SecurityMode switch
        {
            "pin" => 1,
            "users" => 2,
            _ => 0
        };
        _stagedUsers = cfg.Users.Select(u => new UserCredential { Username = u.Username, PasswordHash = u.PasswordHash }).ToList();
        _stagedApps = cfg.PinnedApps.Select(a => new PinnedApp { Id = a.Id, Name = a.Name, Command = a.Command, Arguments = a.Arguments }).ToList();
        SyncSecurityPanels();
        RenderUsersList();
        RenderPinnedAppsList();
    }

    private void SyncSecurityPanels()
    {
        var tag = (SecurityBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "none";
        PinPanel.Visibility = tag == "pin" ? Visibility.Visible : Visibility.Collapsed;
        UsersPanel.Visibility = tag == "users" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSecurityModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) SyncSecurityPanels();
    }

    private void RenderUsersList()
    {
        UsersList.ItemsSource = _stagedUsers
            .Select(u => new UserRow(u.Username, u.Username))
            .ToList();
    }

    private void RenderPinnedAppsList()
    {
        PinnedAppsList.ItemsSource = _stagedApps
            .Select(a => new PinnedAppRow(a.Id, a.Name, $"{a.Command}{(string.IsNullOrWhiteSpace(a.Arguments) ? "" : " " + a.Arguments)}"))
            .ToList();
    }

    private void RefreshRemotesList()
    {
        var list = _app.RemoteRegistry.GetAll();
        RemotesList.ItemsSource = list.Select(r =>
        {
            bool hasShell = !r.IsBuiltIn && r.Controls.Any(c =>
                c.Params != null && c.Params.TryGetValue("kind", out var k) && k?.ToString() is "cmd" or "powershell");
            var badgeText = hasShell ? "SHELL" : r.Enabled ? (r.IsBuiltIn ? "Built-in" : "Custom") : "Off";
            var badgeBg = hasShell ? ErrorPillBg : r.Enabled ? OnlinePillBg : WarnPillBg;
            var badgeFg = hasShell ? RedBrush : r.Enabled ? OnlineBrush : AmberBrush;
            return new RemoteCardRow(
                r.Id,
                r.Name,
                r.Description,
                badgeText,
                badgeBg,
                badgeFg,
                r.Enabled ? "Disable" : "Enable",
                r.IsBuiltIn ? Visibility.Collapsed : Visibility.Visible);
        }).ToList();
    }

    private string? _lastStatusLabel;
    private bool? _lastStatusRunning;
    private int _statusAnimToken;
    private readonly SolidColorBrush _statusTextBrush = new(WpfColor.FromRgb(52, 211, 153));

    private void RenderStatusChars(string label, bool animateIn)
    {
        StatusCharsPanel.Children.Clear();
        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
        var pullEase = new BackEase { Amplitude = 0.28, EasingMode = EasingMode.EaseOut };

        for (var i = 0; i < label.Length; i++)
        {
            var ch = label[i] == ' ' ? "\u00A0" : label[i].ToString();
            var shift = new TranslateTransform(0, animateIn ? 14 : 0);
            var tb = new TextBlock
            {
                Text = ch,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = _statusTextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = animateIn ? 0 : 1,
                RenderTransform = shift
            };
            StatusCharsPanel.Children.Add(tb);

            if (animateIn)
            {
                var delay = TimeSpan.FromMilliseconds(i * 34);
                shift.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(260)) { BeginTime = delay, EasingFunction = pullEase });
                tb.BeginAnimation(UIElement.OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)) { BeginTime = delay, EasingFunction = easeOut });
            }
        }
    }

    private void UpdateStatusPill(string label, bool isRunning, string? tooltip)
    {
        StatusPill.ToolTip = tooltip;
        if (_lastStatusLabel == label && _lastStatusRunning == isRunning)
            return;

        var firstPaint = _lastStatusLabel is null;
        _lastStatusLabel = label;
        _lastStatusRunning = isRunning;
        var token = ++_statusAnimToken;

        var targetFg = isRunning ? WpfColor.FromRgb(52, 211, 153) : WpfColor.FromRgb(251, 113, 133);
        var targetBg = isRunning ? WpfColor.FromRgb(20, 53, 43) : WpfColor.FromRgb(52, 25, 37);
        var targetBorder = targetFg;

        var pillBg = StatusPill.Background as SolidColorBrush;
        if (pillBg is null || pillBg.IsFrozen) { pillBg = new SolidColorBrush(targetBg); StatusPill.Background = pillBg; }
        var pillBorder = StatusPill.BorderBrush as SolidColorBrush;
        if (pillBorder is null || pillBorder.IsFrozen) { pillBorder = new SolidColorBrush(targetBorder); StatusPill.BorderBrush = pillBorder; }
        var dotFill = StatusDot.Fill as SolidColorBrush;
        if (dotFill is null || dotFill.IsFrozen) { dotFill = new SolidColorBrush(targetFg); StatusDot.Fill = dotFill; }

        if (firstPaint)
        {
            pillBg.Color = targetBg;
            pillBorder.Color = targetBorder;
            dotFill.Color = targetFg;
            _statusTextBrush.Color = targetFg;
            RenderStatusChars(label, animateIn: false);
        }
        else
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var colorDur = TimeSpan.FromMilliseconds(240);
            pillBg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(targetBg, colorDur) { EasingFunction = ease });
            pillBorder.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(targetBorder, colorDur) { EasingFunction = ease });
            dotFill.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(targetFg, colorDur) { EasingFunction = ease });
            _statusTextBrush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(targetFg, colorDur) { EasingFunction = ease });

            var oldCount = StatusCharsPanel.Children.Count;
            if (oldCount == 0)
            {
                RenderStatusChars(label, animateIn: true);
            }
            else
            {
                var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
                for (var i = 0; i < oldCount; i++)
                {
                    if (StatusCharsPanel.Children[i] is not TextBlock oldTb) continue;
                    if (oldTb.RenderTransform is not TranslateTransform oldShift)
                    {
                        oldShift = new TranslateTransform();
                        oldTb.RenderTransform = oldShift;
                    }

                    var delay = TimeSpan.FromMilliseconds(i * 18);
                    oldShift.BeginAnimation(TranslateTransform.YProperty,
                        new DoubleAnimation(0, -12, TimeSpan.FromMilliseconds(110)) { BeginTime = delay, EasingFunction = easeIn });
                    var fadeOut = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(100)) { BeginTime = delay };
                    if (i == oldCount - 1)
                    {
                        fadeOut.Completed += (_, _) =>
                        {
                            if (_statusAnimToken != token) return;
                            RenderStatusChars(label, animateIn: true);
                        };
                    }
                    oldTb.BeginAnimation(UIElement.OpacityProperty, fadeOut);
                }
            }
        }

        if (isRunning)
        {
            var pulse = new DoubleAnimation(1.0, 0.35, TimeSpan.FromMilliseconds(1100))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            StatusDot.BeginAnimation(UIElement.OpacityProperty, pulse);
        }
        else
        {
            StatusDot.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(180)));
        }
    }

    private void RefreshLiveState()
    {
        var cfg = _app.ConfigStore.Current;
        var ips = NetworkHelper.GetLanAddresses();
        var primary = ips.FirstOrDefault();
        var primaryIp = primary?.IpAddress ?? "127.0.0.1";
        var scheme = cfg.EnableHttps ? "https" : "http";
        var clientUrl = $"{scheme}://{primaryIp}:{cfg.HttpPort}/client";

        if (_app.WebHost.IsRunning)
        {
            UpdateStatusPill("Running", true, null);
            if (ToggleServerBtn.IsChecked != true)
                ToggleServerBtn.IsChecked = true;
            ToggleServerBtn.ToolTip = "Stop the Wi-Fi server";
        }
        else
        {
            var stoppedLabel = _userStopped || string.IsNullOrEmpty(_app.WebHost.LastError) ? "Stopped" : "Error";
            UpdateStatusPill(stoppedLabel, false, _app.WebHost.LastError);
            if (ToggleServerBtn.IsChecked != false)
                ToggleServerBtn.IsChecked = false;
            ToggleServerBtn.ToolTip = "Start the Wi-Fi server";
        }

        if (ClientUrlBox.Text != clientUrl)
        {
            ClientUrlBox.Text = clientUrl;
            try
            {
                QrImage.Source = QrSvgGenerator.ToWpfDrawing(clientUrl);
            }
            catch { }
        }

        AdaptersText.Text = ips.Count > 0
            ? "Wi-Fi / LAN: " + string.Join("  |  ", ips.Select(a => $"{a.Name}: {a.IpAddress}"))
            : "No active Wi-Fi or LAN connection.";
        _primaryMac = primary?.MacAddress ?? string.Empty;
        MacText.Text = !string.IsNullOrWhiteSpace(_primaryMac)
            ? $"Wake-on-LAN MAC: {_primaryMac}"
            : string.Empty;
        CopyMacBtn.Visibility = !string.IsNullOrWhiteSpace(_primaryMac) ? Visibility.Visible : Visibility.Collapsed;

        if (_firewallCheckPort != cfg.HttpPort || DateTimeOffset.UtcNow - _lastFirewallCheck > TimeSpan.FromSeconds(16))
            TriggerFirewallCheck(cfg.HttpPort);

        var devices = _app.WebHost.GetManagedDevices();
        int onlineCount = devices.Count(d => d.IsOnline);
        DevicesHeaderText.Text = $"My Devices ({onlineCount} online)";
        DevicesList.ItemsSource = devices.Count > 0
            ? devices.Select(d => new DeviceRow(
                d.DeviceId,
                d.DeviceLabel + (d.IsOnline ? "  •  Online" : "  •  Saved"),
                $"{d.RemoteIp}  •  {d.Username}" + (d.IsPaired && d.ExpiresAt.HasValue ? $"  •  Until {d.ExpiresAt.Value.LocalDateTime:MMM d}" : ""),
                d.IsOnline ? OnlineBrush : OfflineBrush,
                d.IsPaired ? Visibility.Visible : Visibility.Collapsed)).ToList()
            : new List<DeviceRow>
            {
                new("", "No devices yet", "Scan the QR code with your phone.", OfflineBrush, Visibility.Collapsed)
            };

        if (TabOverview.Visibility == Visibility.Visible)
        {
            var t = _localMonitor.Sample();
            SnapshotCpuText.Text = $"{t.CpuPercent}%";
            SnapshotCpuBar.Value = Math.Clamp(t.CpuPercent, 0, 100);
            SnapshotRamText.Text = $"{t.MemoryUsedPercent}% ({(t.MemoryUsedMb / 1024.0):0.0} / {(t.MemoryTotalMb / 1024.0):0.0} GB)";
            SnapshotRamBar.Value = Math.Clamp(t.MemoryUsedPercent, 0, 100);
            SnapshotNetText.Text = $"Network: ↓ {t.NetDownKbps:0} KB/s  •  ↑ {t.NetUpKbps:0} KB/s";
            var up = TimeSpan.FromSeconds(t.UptimeSeconds);
            SnapshotUptimeText.Text = $"Uptime: {(int)up.TotalHours}h {up.Minutes}m  •  {t.ProcessCount} processes";
        }
    }

    private void TriggerFirewallCheck(int httpPort)
    {
        if (Interlocked.CompareExchange(ref _firewallChecking, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                var fw = FirewallHelper.CheckStatus(httpPort);
                _firewallCheckPort = httpPort;
                _lastFirewallCheck = DateTimeOffset.UtcNow;
                Dispatcher.InvokeAsync(() =>
                {
                    FirewallText.Text = fw.Detail;
                    FirewallBtn.Visibility = fw.RulePresent ? Visibility.Collapsed : Visibility.Visible;
                });
            }
            catch { }
            finally
            {
                Volatile.Write(ref _firewallChecking, 0);
            }
        });
    }

    private TimeSpan? GetSelectedLogMaxAge(out string rangeTag)
    {
        rangeTag = (LogRangeBox?.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
        return rangeTag switch
        {
            "12h" => TimeSpan.FromHours(12),
            "1d" => TimeSpan.FromDays(1),
            "15d" => TimeSpan.FromDays(15),
            "30d" => TimeSpan.FromDays(30),
            _ => null
        };
    }

    private void FlushLogsIfDirty()
    {
        if (!_logsDirty || TabLogs.Visibility != Visibility.Visible) return;
        _logsDirty = false;
        var levelTag = (LogLevelBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Info";
        var minLvl = Enum.TryParse<Core.Logging.LogLevel>(levelTag, true, out var parsed)
            ? parsed
            : Core.Logging.LogLevel.Info;
        var filter = LogFilterBox.Text?.Trim();
        var maxAge = GetSelectedLogMaxAge(out _);
        var entries = _app.LogBuffer.Query(1000, minLvl, filter, maxAge);
        LogBox.Text = entries.Count == 0
            ? "No logs found for the selected time range and filter."
            : string.Join(Environment.NewLine, entries.Reverse().Select(e => e.FormattedLine));
        LogBox.ScrollToEnd();
    }

    private void OnLogFilterChanged(object sender, EventArgs e)
    {
        if (!IsLoaded) return;
        if (ReferenceEquals(sender, LogLevelBox) || ReferenceEquals(sender, LogRangeBox))
        {
            var levelTag = (LogLevelBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Info";
            var rangeTag = (LogRangeBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "all";
            _app.ConfigStore.Update(cfg =>
            {
                cfg.LogLevelFilter = levelTag;
                cfg.LogTimeRange = rangeTag;
            });
        }
        _logsDirty = true;
        FlushLogsIfDirty();
    }

    private void OnToggleRemote(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string id }) return;
        _app.ConfigStore.Update(cfg =>
        {
            if (cfg.DisabledRemotes.Contains(id, StringComparer.OrdinalIgnoreCase))
                cfg.DisabledRemotes.RemoveAll(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
            else
                cfg.DisabledRemotes.Add(id);
        });
        RefreshRemotesList();
    }

    private void OnReloadRemotes(object sender, RoutedEventArgs e)
    {
        _app.RemoteRegistry.Reload();
        RefreshRemotesList();
    }

    private void OnSaveCustomRemote(object sender, RoutedEventArgs e)
    {
        try
        {
            _app.RemoteRegistry.SaveCustomRemote(CustomFileNameBox.Text.Trim(), CustomJsonBox.Text);
            _app.LogBuffer.Info("Remotes", $"Saved custom remote {CustomFileNameBox.Text.Trim()}");
            RefreshRemotesList();
            ShowCustomFeedback("Saved & hot-reloaded!", isError: false);
        }
        catch (Exception ex)
        {
            ShowCustomFeedback(ex.Message, isError: true);
        }
    }

    private void OnFormatCustomJson(object sender, RoutedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(CustomJsonBox.Text);
            CustomJsonBox.Text = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
            ShowCustomFeedback("JSON formatted.", isError: false);
        }
        catch (Exception ex)
        {
            ShowCustomFeedback($"Invalid JSON: {ex.Message}", isError: true);
        }
    }

    private void ShowCustomFeedback(string msg, bool isError)
    {
        CustomRemoteFeedbackText.Text = msg;
        CustomRemoteFeedbackText.Foreground = isError ? RedBrush : OnlineBrush;
        CustomRemoteFeedbackText.Visibility = Visibility.Visible;
    }

    private void OnCopyLogs(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(LogBox.Text))
        {
            System.Windows.Clipboard.SetText(LogBox.Text);
            FlashButtonTooltip(CopyLogsBtn, "Copied!", "Copy displayed logs");
        }
    }

    private void OnDownloadLogs(object sender, RoutedEventArgs e)
    {
        var levelTag = (LogLevelBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "Info";
        var minLvl = Enum.TryParse<Core.Logging.LogLevel>(levelTag, true, out var parsed)
            ? parsed
            : Core.Logging.LogLevel.Info;
        var filter = LogFilterBox.Text?.Trim();
        var maxAge = GetSelectedLogMaxAge(out var rangeTag);
        var content = _app.LogBuffer.ExportText(minLvl, filter, maxAge);

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Download OpenRemote Logs",
            Filter = "Log files (*.log)|*.log|Text files (*.txt)|*.txt|All files (*.*)|*.*",
            DefaultExt = ".log",
            FileName = $"OpenRemote-logs-{rangeTag}-{DateTime.Now:yyyyMMdd-HHmm}.log"
        };
        if (dlg.ShowDialog(this) == true)
        {
            File.WriteAllText(dlg.FileName, content);
            FlashButtonTooltip(DownloadLogsBtn, "Downloaded!", "Download logs for the selected time range (12h / 1d / 15d / 30d / All)");
        }
    }

    private void OnDeleteCustomRemote(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string id }) return;
        _app.RemoteRegistry.DeleteCustomRemote(id);
        RefreshRemotesList();
    }

    private void OnAddUser(object sender, RoutedEventArgs e)
    {
        var user = NewUserNameBox.Text.Trim();
        var pass = NewUserPassBox.Password;
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(pass)) return;
        _stagedUsers.RemoveAll(u => string.Equals(u.Username, user, StringComparison.OrdinalIgnoreCase));
        _stagedUsers.Add(new UserCredential { Username = user, PasswordHash = AuthService.HashSecret(pass) });
        NewUserNameBox.Clear();
        NewUserPassBox.Clear();
        RenderUsersList();
    }

    private void OnRemoveUser(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string username }) return;
        _stagedUsers.RemoveAll(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
        RenderUsersList();
    }

    private void OnAddPinnedApp(object sender, RoutedEventArgs e)
    {
        var name = NewAppNameBox.Text.Trim();
        var cmd = NewAppCmdBox.Text.Trim();
        var args = NewAppArgsBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(cmd)) return;
        var id = new string(name.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        if (string.IsNullOrEmpty(id)) id = $"app-{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
        _stagedApps.Add(new PinnedApp { Id = id, Name = name, Command = cmd, Arguments = args });
        NewAppNameBox.Clear();
        NewAppCmdBox.Clear();
        NewAppArgsBox.Clear();
        RenderPinnedAppsList();
    }

    private void OnRemovePinnedApp(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string id }) return;
        _stagedApps.RemoveAll(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
        RenderPinnedAppsList();
    }

    private async void OnToggleServer(object sender, RoutedEventArgs e)
    {
        ToggleServerBtn.IsEnabled = false;
        try
        {
            if (_app.WebHost.IsRunning)
            {
                _userStopped = true;
                await _app.WebHost.StopAsync();
                _app.LogBuffer.Info("Server", "Server stopped.");
            }
            else
            {
                _userStopped = false;
                await _app.WebHost.StartAsync();
            }
            RefreshLiveState();
        }
        finally
        {
            ToggleServerBtn.IsEnabled = true;
        }
    }

    private void OnOverlayCardMouseDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (ExitOverlay.Visibility == Visibility.Visible)
            {
                OnCancelExit(this, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (UpdateOverlay.Visibility == Visibility.Visible && !_isUpdating)
            {
                OnUpdateLater(this, new RoutedEventArgs());
                e.Handled = true;
            }
        }
    }

    private void PopulateAboutInfo()
    {
        var cfg = _app.ConfigStore.Current;
        var allRemotes = _app.RemoteRegistry.GetAll();
        int activeRemotes = allRemotes.Count(r => r.Enabled);
        var devices = _app.WebHost.GetManagedDevices();
        int onlineDevices = devices.Count(d => d.IsOnline);
        var arch = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        bool hasGlobal10 = GitHubUpdaterService.HasGlobalDotNet10Runtimes();

        FooterVersionText.Text = $"Version {AppInfo.Version}";
        AboutVersionBadge.Text = $"v{AppInfo.Version}";
        AboutWhatsNewBadge.Text = $"v{AppInfo.Version}";
        AboutPlatformTag.Text = $"Windows 10 & 11 ({arch})";
        UpdateModeBadgeText.Text = hasGlobal10 ? "Slim Updates" : "Full Updates";
        if (_pendingUpdate is { IsUpdateAvailable: true })
        {
            AboutUpdateText.Text = $"Update {_pendingUpdate.LatestVersion} is available (you have v{AppInfo.Version}).";
            InstallUpdateBtn.Visibility = Visibility.Visible;
        }
        else
        {
            AboutUpdateText.Text = "Check GitHub for a newer version of OpenRemote.";
            InstallUpdateBtn.Visibility = Visibility.Collapsed;
        }

        AboutSysComputer.Text = $"Computer Name: {Environment.MachineName} ({arch} ({(Environment.Is64BitOperatingSystem ? "64-bit" : "32-bit")}))";
        AboutSysServer.Text = $"Server: {(_app.WebHost.IsRunning ? "Running" : "Stopped")} • HTTPS: {(cfg.EnableHttps ? "ON" : "OFF")}";
        AboutSysRemotes.Text = $"Remotes: {activeRemotes} active of {allRemotes.Count}";
        AboutSysUsers.Text = $"User Accounts: {cfg.Users.Count} • Lock Mode: {cfg.SecurityMode}";
        AboutSysDevices.Text = $"Paired Devices: {devices.Count} ({onlineDevices} online)";
        AboutSysRuntime.Text = $"Runtime Mode: {(hasGlobal10 ? "Global .NET 10" : "Self-Contained")} (.NET {Environment.Version})";
    }

    private void StartBackgroundUpdateChecks()
    {
        // Delay first check slightly so startup stays instant, then re-check every 15 minutes (matching OpenSMB).
        var initial = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        initial.Tick += async (_, _) =>
        {
            initial.Stop();
            await CheckForUpdatesInternalAsync(silent: true);
        };
        initial.Start();

        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(15) };
        _updateTimer.Tick += async (_, _) => await CheckForUpdatesInternalAsync(silent: true);
        _updateTimer.Start();
    }

    private async Task CheckForUpdatesInternalAsync(bool silent)
    {
        if (_isUpdating) return;
        if (!silent)
        {
            CheckUpdateBtn.IsEnabled = false;
            InstallUpdateBtn.Visibility = Visibility.Collapsed;
            AboutUpdateText.Text = "Checking GitHub for updates...";
        }

        try
        {
            var result = await _updater.CheckForUpdateAsync(AppInfo.Version);
            if (result.IsUpdateAvailable)
            {
                _pendingUpdate = result;
                var sizeMb = result.InstallerSizeBytes > 0 ? $" ({result.InstallerSizeBytes / (1024d * 1024d):0.0} MB)" : "";
                var kind = result.IsSlimPackage ? "Slim" : "Full";
                AboutUpdateText.Text = $"Update {result.LatestVersion} available — {kind} installer{sizeMb}.";
                InstallUpdateBtn.Visibility = Visibility.Visible;

                if (silent && !string.Equals(_app.ConfigStore.Current.SkippedUpdateVersion, result.LatestVersion, StringComparison.OrdinalIgnoreCase))
                {
                    UpdatePopupTitle.Text = $"Update {result.LatestVersion} Available";
                    UpdatePopupSub.Text = $"You are running v{AppInfo.Version}. Ready to install ({kind}{sizeMb}).";
                    UpdatePopupStatus.Text = "Your settings, paired devices, and custom remotes will be preserved.";
                    MainContentGrid.Effect = _aboutBlur;
                    UpdateOverlay.Visibility = Visibility.Visible;
                }
            }
            else if (!silent)
            {
                AboutUpdateText.Text = $"You are up to date (v{AppInfo.Version}).";
            }
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                AboutUpdateText.Text = ex.Message.Contains("404", StringComparison.Ordinal)
                    ? $"No published GitHub release found yet (you are on v{AppInfo.Version})."
                    : $"Update check failed: {ex.Message}";
            }
        }
        finally
        {
            if (!silent) CheckUpdateBtn.IsEnabled = true;
        }
    }

    private async void OnAboutCheckUpdates(object sender, RoutedEventArgs e) =>
        await CheckForUpdatesInternalAsync(silent: false);

    private async void OnInstallUpdate(object sender, RoutedEventArgs e) =>
        await DownloadAndInstallPendingUpdateAsync(fromPopup: false);

    private async void OnUpdateNow(object sender, RoutedEventArgs e) =>
        await DownloadAndInstallPendingUpdateAsync(fromPopup: true);

    private void OnUpdateLater(object sender, RoutedEventArgs e)
    {
        UpdateOverlay.Visibility = Visibility.Collapsed;
        MainContentGrid.Effect = null;
    }

    private void OnUpdateSkip(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate != null)
        {
            var ver = _pendingUpdate.LatestVersion;
            _app.ConfigStore.Update(cfg => cfg.SkippedUpdateVersion = ver);
        }
        OnUpdateLater(sender, e);
    }

    private async Task DownloadAndInstallPendingUpdateAsync(bool fromPopup)
    {
        if (_isUpdating || _pendingUpdate == null) return;
        if (string.IsNullOrWhiteSpace(_pendingUpdate.InstallerUrl))
        {
            App.OpenUrl(string.IsNullOrWhiteSpace(_pendingUpdate.ReleasePageUrl)
                ? AppInfo.GitHubReleasesUrl
                : _pendingUpdate.ReleasePageUrl);
            return;
        }

        _isUpdating = true;
        var activeBar = fromPopup ? UpdatePopupProgress : UpdateProgressBar;
        var activeText = fromPopup ? UpdatePopupStatus : AboutUpdateText;
        CheckUpdateBtn.IsEnabled = false;
        InstallUpdateBtn.IsEnabled = false;
        UpdateNowBtn.IsEnabled = false;
        UpdateLaterBtn.IsEnabled = false;
        UpdateSkipBtn.IsEnabled = false;
        activeBar.Visibility = Visibility.Visible;
        activeBar.Value = 0;
        activeText.Text = $"Downloading OpenRemote {_pendingUpdate.LatestVersion}...";

        try
        {
            var progress = new Progress<double>(pct =>
            {
                activeBar.Value = pct;
                activeText.Text = $"Downloading OpenRemote {_pendingUpdate.LatestVersion}... {pct:0}%";
            });

            var installerPath = await _updater.DownloadAndVerifyInstallerAsync(_pendingUpdate, progress);
            activeText.Text = "Verified! Launching installer...";
            _app.LogBuffer.Info("Updater", $"Verified installer {_pendingUpdate.InstallerFileName}. Launching silent upgrade...");

            Process.Start(new ProcessStartInfo(installerPath)
            {
                Arguments = "/SILENT /LAUNCH=1",
                UseShellExecute = true
            });

            _app.ExitApplication();
        }
        catch (Exception ex)
        {
            activeText.Text = $"Update failed: {ex.Message}";
            _app.LogBuffer.Warn("Updater", $"Update failed: {ex.Message}");
        }
        finally
        {
            _isUpdating = false;
            activeBar.Visibility = Visibility.Collapsed;
            CheckUpdateBtn.IsEnabled = true;
            InstallUpdateBtn.IsEnabled = true;
            UpdateNowBtn.IsEnabled = true;
            UpdateLaterBtn.IsEnabled = true;
            UpdateSkipBtn.IsEnabled = true;
        }
    }

    private void OnAboutReleaseHistory(object sender, RoutedEventArgs e) => App.OpenUrl(AppInfo.GitHubReleasesUrl);
    private void OnOpenGitHubRepo(object sender, RoutedEventArgs e) => App.OpenUrl(AppInfo.GitHubRepoUrl);
    private void OnOpenGitHubIssues(object sender, RoutedEventArgs e) => App.OpenUrl(AppInfo.GitHubIssuesUrl);
    private void OnOpenSponsor(object sender, RoutedEventArgs e) => App.OpenUrl(AppInfo.SponsorUrl);

    private void OnAboutOpenDataFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = _app.ConfigStore.DataDirectory, UseShellExecute = true });
        }
        catch { }
    }

    private void OnOpenClient(object sender, RoutedEventArgs e)
    {
        var cfg = _app.ConfigStore.Current;
        App.OpenUrl($"{(cfg.EnableHttps ? "https" : "http")}://localhost:{cfg.HttpPort}/client");
    }

    private async void OnRestartServer(object sender, RoutedEventArgs e)
    {
        _userStopped = false;
        await _app.WebHost.RestartAsync();
    }

    private void OnRequestExit(object sender, RoutedEventArgs e)
    {
        MainContentGrid.Effect = _aboutBlur;
        ExitOverlay.Visibility = Visibility.Visible;
    }

    private void OnCancelExit(object sender, RoutedEventArgs e)
    {
        ExitOverlay.Visibility = Visibility.Collapsed;
        MainContentGrid.Effect = null;
    }

    private void OnConfirmExit(object sender, RoutedEventArgs e)
    {
        ExitOverlay.Visibility = Visibility.Collapsed;
        MainContentGrid.Effect = null;
        _app.ExitApplication();
    }

    private void OnCopyUrl(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(ClientUrlBox.Text))
        {
            System.Windows.Clipboard.SetText(ClientUrlBox.Text);
            FlashButtonTooltip(CopyUrlBtn, "Copied!", "Copy Wi-Fi URL");
        }
    }

    private void OnCopyMac(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_primaryMac))
        {
            System.Windows.Clipboard.SetText(_primaryMac);
            FlashButtonTooltip(CopyMacBtn, "Copied!", "Copy MAC address");
        }
    }

    private static void FlashButtonTooltip(System.Windows.Controls.Button btn, string tempTip, string originalTip)
    {
        var origOpacity = btn.Opacity;
        btn.ToolTip = tempTip;
        btn.Opacity = 0.65;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            btn.ToolTip = originalTip;
            btn.Opacity = origOpacity;
        };
        timer.Start();
    }

    private void OnRevokeDevice(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: string deviceId } && !string.IsNullOrWhiteSpace(deviceId))
        {
            _app.AuthService.RevokeDevice(deviceId);
            _app.LogBuffer.Info("Auth", $"Removed device {deviceId}.");
            RefreshLiveState();
        }
    }

    private async void OnFixFirewall(object sender, RoutedEventArgs e)
    {
        var exe = Environment.ProcessPath ?? string.Empty;
        var cfg = _app.ConfigStore.Current;
        FirewallBtn.IsEnabled = false;
        try
        {
            bool ok = await Task.Run(() => FirewallHelper.EnsureRulesElevated(cfg.HttpPort, cfg.DiscoveryPort, exe));
            if (ok)
            {
                _app.LogBuffer.Info("Firewall", $"Added Windows Firewall rules for TCP {cfg.HttpPort} / UDP {cfg.DiscoveryPort}");
                _lastFirewallCheck = DateTimeOffset.MinValue;
                RefreshLiveState();
            }
            else
            {
                FirewallText.Text = "Could not add rule. Run as Administrator and try again.";
            }
        }
        finally
        {
            FirewallBtn.IsEnabled = true;
        }
    }

    private async void OnSaveSettings(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(PortBox.Text.Trim(), out var newPort) || newPort < 1024 || newPort > 65535)
        {
            ShowSettingsFeedback("HTTP Port must be between 1024 and 65535.", isError: true);
            return;
        }
        if (!int.TryParse(DiscPortBox.Text.Trim(), out var newDiscPort) || newDiscPort < 1024 || newDiscPort > 65535)
        {
            ShowSettingsFeedback("Discovery Port must be between 1024 and 65535.", isError: true);
            return;
        }

        var current = _app.ConfigStore.Current;
        string secMode = (SecurityBox.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "none";
        string pin = PinBox.Password;

        if (secMode == "pin" && string.IsNullOrEmpty(pin) && string.IsNullOrEmpty(current.PinHash))
        {
            ShowSettingsFeedback("Enter a PIN first.", isError: true);
            return;
        }
        if (secMode == "users" && _stagedUsers.Count == 0)
        {
            ShowSettingsFeedback("Add at least one user account first.", isError: true);
            return;
        }

        bool enableHttps = EnableHttpsCheck.IsChecked == true;
        bool enableDisc = EnableDiscCheck.IsChecked == true;
        bool needRestart = newPort != current.HttpPort ||
                           newDiscPort != current.DiscoveryPort ||
                           enableDisc != current.EnableDiscovery ||
                           enableHttps != current.EnableHttps;
        bool securityChanged = !string.Equals(secMode, current.SecurityMode, StringComparison.Ordinal) ||
                               !string.IsNullOrEmpty(pin);

        string name = ServerNameBox.Text.Trim();
        bool autoStart = AutoStartCheck.IsChecked == true;
        bool invertScroll = InvertScrollCheck.IsChecked == true;
        double touchSens = TouchSensSlider.Value;

        _savingSettings = true;
        try
        {
            _app.ConfigStore.Update(cfg =>
            {
                if (!string.IsNullOrWhiteSpace(name)) cfg.ServerName = name;
                cfg.HttpPort = newPort;
                cfg.DiscoveryPort = newDiscPort;
                cfg.EnableDiscovery = enableDisc;
                cfg.EnableHttps = enableHttps;
                cfg.AutoStart = autoStart;
                cfg.InvertScroll = invertScroll;
                cfg.TouchpadSensitivity = touchSens;
                cfg.SecurityMode = secMode;
                if (!string.IsNullOrEmpty(pin))
                    cfg.PinHash = AuthService.HashSecret(pin);
                cfg.Users = _stagedUsers.Select(u => new UserCredential { Username = u.Username, PasswordHash = u.PasswordHash }).ToList();
                cfg.PinnedApps = _stagedApps.Select(a => new PinnedApp { Id = a.Id, Name = a.Name, Command = a.Command, Arguments = a.Arguments }).ToList();
            });
        }
        finally
        {
            _savingSettings = false;
        }

        PinBox.Clear();
        if (securityChanged)
            _app.AuthService.RevokeAll();

        _app.LogBuffer.Info("Settings", "Settings saved.");
        ShowSettingsFeedback(needRestart ? "Settings saved. Restarting server..." : "Settings saved.", isError: false);

        if (needRestart && _app.WebHost.IsRunning)
            await _app.WebHost.RestartAsync();
        else
            RefreshLiveState();
    }

    private void ShowSettingsFeedback(string message, bool isError)
    {
        SettingsFeedbackText.Text = message;
        SettingsFeedbackText.Foreground = isError ? RedBrush : OnlineBrush;
        SettingsFeedbackText.Visibility = Visibility.Visible;
    }
}
