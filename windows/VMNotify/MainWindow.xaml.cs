using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Media.Animation;
using System.Windows.Interop;
using System.Runtime.InteropServices;
using ScrollBar = System.Windows.Controls.Primitives.ScrollBar;
using Microsoft.Win32;
using WpfMessageBox = System.Windows.MessageBox;

namespace VMNotify;

internal sealed class AppChoice : System.ComponentModel.INotifyPropertyChanged
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Detail { get; init; }
    public string RuleSummary { get; init; } = "";
    public bool Enabled { get; set; }
    public bool CanEnable { get; init; } = true;
    public string IgnoreAction { get; init; } = "忽略";
    private TrayImage? preview;
    public SolidColorBrush? IconBackground { get; private set; }
    public ImageSource? TrayIcon { get; private set; }
    public Visibility PlaceholderVisibility => TrayIcon == null ? Visibility.Visible : Visibility.Collapsed;
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    public void UpdateImage(TrayImage? value) {
        if (preview == value) return;
        preview = value; TrayIcon = TrayImages.Create(value); IconBackground = TrayImages.Backdrop(value);
        PropertyChanged?.Invoke(this, new(nameof(TrayIcon)));
        PropertyChanged?.Invoke(this, new(nameof(PlaceholderVisibility)));
        PropertyChanged?.Invoke(this, new(nameof(IconBackground)));
    }
}

public partial class MainWindow : Window
{
    private readonly (System.Windows.Controls.DockPanel View, System.Windows.Controls.RadioButton Tab, System.Windows.Controls.ScrollViewer? Scroll)[] pages;
    private System.Windows.Controls.ScrollViewer? PageScroll => pages[currentPage].Scroll;
    private int currentPage;
    private readonly Receiver receiver = new();
    private readonly System.Windows.Forms.NotifyIcon tray;
    private readonly System.Drawing.Icon trayIcon;
    private readonly ConnectionTrayIcons connectionTrayIcons;
    private DesktopNotifications? desktopNotifications;
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMilliseconds(200);
    private readonly DispatcherTimer timer = new() { Interval = RefreshInterval };
    private readonly DispatcherTimer scrollIdle = new() { Interval = TimeSpan.FromMilliseconds(1000) };
    private ScrollBar? overlayBar;
    private DateTime suppressScrollUntil;
    private HwndSource? windowSource;
    private readonly string settingsFile;
    private readonly bool previewMode;
    private Settings saved = new();
    private HashSet<string> enabled = [];
    private AvailableApp[]? displayed;
    private (long Revision, AvailableApp[] Apps, string? Scope, Settings Config) lastIcons;
    private readonly record struct StatusView(ConnectionState Connection, string Text, string Schedule,
        DateTime? Pause, Settings Config, AvailableApp[] Apps, bool NeedsHost, bool Busy, bool CanRediscover, string? Version);
    private StatusView? lastStatus;
    private AgentEvent[] previewIconEvents = [];
    private CancellationTokenSource? cancellation;
    private Task running = Task.CompletedTask;
    private bool quitting, busy;
    private bool loaded;
    private DateTime? pausedWindow;
    private DateTime scheduleRetryAfter;
    private string scheduleStatus = "";

    public MainWindow(bool preview = false)
    {
        previewMode = preview;
        if (!preview) Diagnostics.Write("Application started");
        InitializeComponent();
        pages = [
            (OverviewView, OverviewNav, OverviewScroll), (ConnectionView, ConnectionNav, ConnectionScroll),
            (AppsView, AppsNav, AppsScroll), (AboutView, AboutNav, AboutScroll),
            (SettingsView, SettingsNav, SettingsScroll), (RulesView, AppsNav, null)
        ];
        Sidebar.SizeChanged += (_, _) => PositionIndicator(false);
        IsVisibleChanged += PreparePages;
        receiver.AuthorizationHelper = Environment.ProcessPath;
        receiver.ConfirmHost = ConfirmSshHost;
        var build = typeof(MainWindow).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .Cast<System.Reflection.AssemblyInformationalVersionAttribute>().Single().InformationalVersion;
        InitializeAbout(build);
        SystemTheme.Apply(this, SystemTheme.IsLight());
        SourceInitialized += (_, _) => {
            windowSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
            windowSource?.AddHook(WindowMessage);
            SystemTheme.Apply(this, SystemTheme.IsLight());
        };
        if (!preview) SystemTheme.Settings.ColorValuesChanged += ThemeChanged;
        scrollIdle.Tick += (_, _) => {
            if (overlayBar?.IsMouseOver == true || overlayBar?.IsMouseCaptureWithin == true) return;
            scrollIdle.Stop();
            overlayBar?.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(250)));
        };
        settingsFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VMNotify", "settings.json");
        if (!preview) try { iconHistory.Load(IconHistoryPath); } catch (Exception ex) { Diagnostics.Write("Icon history load failed: " + ex.Message); }
        using (var stream = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/VMNotify.ico")).Stream)
        using (var loadedIcon = new System.Drawing.Icon(stream, 32, 32)) trayIcon = (System.Drawing.Icon)loadedIcon.Clone();
        connectionTrayIcons = new(trayIcon);
        tray = new() { Icon = connectionTrayIcons[ConnectionState.Disconnected], Text = "VMNotify", Visible = !preview };
        InitializeTrayMenu();
        if (!preview) {
            try { if (File.Exists(settingsFile)) saved = JsonSerializer.Deserialize<Settings>(File.ReadAllText(settingsFile)) ?? new(); }
            catch (Exception ex) { WpfMessageBox.Show("读取设置失败：" + ex.Message, "VMNotify"); }
        }
        saved = saved with { Host = saved.Host ?? "", User = saved.User ?? "", IdentityFile = saved.IdentityFile ?? "", AgentPath = saved.AgentPath ?? ".local/bin/vmnotify-agent", EnabledApps = saved.EnabledApps ?? [] };
        HostInput.Text = saved.Host; UserInput.Text = saved.User; PortInput.Text = saved.Port.ToString();
        IdentityInput.Text = saved.IdentityFile; AgentInput.Text = saved.AgentPath; AutoConnectInput.IsChecked = saved.AutoConnect;
        ScheduleInput.IsChecked = saved.ScheduleEnabled;
        SilentStartupInput.IsChecked = saved.SilentStartup;
        EveryDayInput.IsChecked = saved.ScheduleDays == ScheduleDays.EveryDay;
        ChinaWorkdaysInput.IsChecked = saved.ScheduleDays == ScheduleDays.ChinaWorkdays;
        ConnectTimeInput.Text = saved.ConnectTime;
        DisconnectTimeInput.Text = saved.DisconnectTime;
        InitializeCalendar();
        saved = saved with { Rules = saved.Rules ?? new(), IgnoredApps = saved.IgnoredApps ?? new() };
        saved = saved with { EnabledApps = saved.EnabledApps.Where(id => !saved.IgnoredApps.ContainsKey(id)).ToArray() };
        try { receiver.SetRules(saved.Rules); }
        catch (ArgumentException ex) { WpfMessageBox.Show("通知规则无效，请重新设置：" + ex.Message, "VMNotify"); saved = saved with { Rules = new() }; }
        enabled = new(saved.EnabledApps); receiver.SetEnabledApps(enabled.ToArray());
        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"))
            StartupInput.IsChecked = string.Equals(key?.GetValue("VMNotify") as string, StartupCommand(), StringComparison.OrdinalIgnoreCase);
        OverviewNav.IsChecked = true; RefreshStatus();
        timer.Tick += async (_, _) => {
            await EvaluateSchedule();
            if (busy || quitting) return;
            RefreshStatus();
            receiver.QueueReminders();
            var icons = (receiver.IconRevision, receiver.AvailableApps, activeIconScope, saved);
            if (icons != lastIcons) {
                lastIcons = icons;
                var snapshot = receiver.SnapshotIcons();
                if (!ReferenceEquals(displayed, icons.AvailableApps)) RenderApps(icons.AvailableApps, snapshot);
                else RefreshTrayImages(snapshot);
                CaptureIconHistory(snapshot);
            }
            if (iconHistory.Revision != savedIconRevision && iconSaveTask.IsCompleted && DateTime.UtcNow >= nextIconSave)
                iconSaveTask = SaveIconHistory();
            if (loaded && !IsVisible && running.IsCompleted && !trayMenu.IsOpen && iconHistory.Revision == savedIconRevision) {
                if (!saved.ScheduleEnabled) timer.Stop();
                else {
                    // The schedule changes on minute boundaries. Also recheck after clock changes/resume.
                    var untilMinute = 60000 - DateTime.Now.TimeOfDay.TotalMilliseconds % 60000;
                    timer.Interval = TimeSpan.FromMilliseconds(Math.Clamp(untilMinute, 200, 5000));
                }
            } else if (timer.Interval != RefreshInterval) timer.Interval = RefreshInterval;
            if (receiver.TryReadNotification(out var ev)) {
                if (receiver.ShouldDisplay(ev)) {
                    var message = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "zh"
                        ? ev.Kind == "reminder" ? $"虚拟机【{saved.Host}】中的【{ev.AppName}】仍符合托盘提醒条件。" : $"虚拟机【{saved.Host}】中的【{ev.AppName}】触发了托盘提醒。"
                        : ev.Kind == "reminder" ? $"Tray attention remains active for [{ev.AppName}] on virtual machine [{saved.Host}]." : $"Tray attention from [{ev.AppName}] on virtual machine [{saved.Host}].";
                    if (ev.Message != null) message = ev.Message;
                    LastNotification.Text = $"{message}  ·  {DateTime.Now:HH:mm}";
                    Diagnostics.Write("Notification dequeued: " + ev.AppId);
                    if (ShowNotification("VMNotify · " + ev.AppName, message)) receiver.MarkDelivered(ev);
                }
            }
        };
        if (!preview) {
            timer.Start();
            IsVisibleChanged += (_, _) => {
                if (IsVisible) ResumeRefresh();
                calendarTimer.IsEnabled = !quitting && (IsVisible || saved.CalendarAutoUpdate);
            };
        }
        Loaded += async (_, _) => await StartBackground();
        Closing += (_, e) => { if (!quitting) { e.Cancel = true; Hide(); } };
        Closed += (_, _) => {
            calendarTimer.Stop(); calendarLifetime.Cancel(); calendarClient.Dispose();
            updateLifetime.Cancel(); updateClient.Dispose();
            timer.Stop(); scrollIdle.Stop(); cancellation?.Cancel(); tray.Dispose(); connectionTrayIcons.Dispose(); trayIcon.Dispose();
            desktopNotifications?.Dispose();
            if (!preview) SystemTheme.Settings.ColorValuesChanged -= ThemeChanged;
            windowSource?.RemoveHook(WindowMessage);
        };
        if (preview) { Opacity = 0; ShowInTaskbar = false; }
        StateChanged += (_, _) => {
            bool maximized = WindowState == WindowState.Maximized;
            MaximizeButton.Content = maximized ? "\uE923" : "\uE922";
            MaximizeButton.ToolTip = maximized ? "还原" : "最大化";
        };
    }

    internal bool StartsInTray => !previewMode && saved.SilentStartup;
    internal async Task StartInTray()
    {
        // Create the native handle for shutdown messages without ever showing the window.
        new WindowInteropHelper(this).EnsureHandle();
        await StartBackground();
    }
    private async Task StartBackground()
    {
        if (loaded) return;
        loaded = true;
        if (previewMode) return;
        if (saved.ScheduleEnabled) await EvaluateSchedule();
        else if (saved.AutoConnect && saved.Host.Length > 0) await Connect();
    }

    private void ResumeRefresh() {
        if (previewMode || quitting) return;
        timer.Interval = RefreshInterval;
        timer.Start();
    }
    private void ShowWindow() { Show(); WindowState = WindowState.Normal; Activate(); }
    private void MinimizeClicked(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void MaximizeClicked(object sender, RoutedEventArgs e) {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void CloseClicked(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    internal void InitializeNotifications()
    {
        try {
            desktopNotifications = new(() => Dispatcher.BeginInvoke(() => { if (!quitting) ShowWindow(); }));
            if (!desktopNotifications.IsRegistered) LastNotification.Text = "Windows 通知注册失败，请查看诊断日志。";
        } catch (Exception ex) {
            Diagnostics.Write("Windows notifications unavailable: " + ex);
            LastNotification.Text = "Windows 通知初始化失败：" + ex.Message;
        }
    }
    private bool ShowNotification(string title, string text)
    {
        if (previewMode) return false;
        string? error = "Windows 通知尚未初始化。";
        if (desktopNotifications != null && desktopNotifications.TryShow(title, text, out error)) return true;
        LastNotification.Text = error;
        return false;
    }
    private void TestClicked(object sender, RoutedEventArgs e) => ShowNotification("VMNotify", "这是一条本机测试通知。虚拟机连接需单独验证。");
    private void BrowseKeyClicked(object sender, RoutedEventArgs e) { var dialog = new Microsoft.Win32.OpenFileDialog { Title = "选择 SSH 私钥", CheckFileExists = true }; if (dialog.ShowDialog(this) == true) IdentityInput.Text = dialog.FileName; }
    private async void ConnectClicked(object sender, RoutedEventArgs e) => await Connect();
    private async void DisconnectClicked(object sender, RoutedEventArgs e) {
        if (busy || quitting) return;
        busy = true;
        try {
            if (saved.ScheduleEnabled) pausedWindow = DailySchedule.Parse(saved.ConnectTime, saved.DisconnectTime).WindowStart(DateTime.Now);
            await Stop();
        } finally { busy = false; }
    }
    private async void QuickConnectClicked(object sender, RoutedEventArgs e) { if (string.IsNullOrWhiteSpace(HostInput.Text)) SelectPage(1); else await Connect(); }

    private void RenderApps(AvailableApp[] apps, ILookup<string, IconObservation>? snapshot = null)
    {
        displayed = apps;
        var filtered = AppCatalog.Filter(apps, saved, AppSearchInput.Text, showingIgnored);
        AppItems.ItemsSource = filtered.Select(a => new AppChoice { Id = a.Id, Name = a.Name, Enabled = !showingIgnored && enabled.Contains(a.Id), Detail = showingIgnored ? "已忽略 · 不接收提醒，恢复后可重新开启" : a.Description,
            CanEnable = !showingIgnored, IgnoreAction = showingIgnored ? "恢复显示" : "忽略",
            RuleSummary = saved.Rules.TryGetValue(a.Id, out var rule) ? $"{rule.Description} · 检测 {rule.SampleMilliseconds / 1000d:0.##} 秒 · 持续 {rule.HoldSeconds} 秒 · "
                + (rule.FlashingNotification ? "闪烁型 · " : "") + (rule.RepeatSeconds == 0 ? "仅提醒一次" : $"每 {rule.RepeatSeconds} 秒提醒") : "闪烁或需要关注 · 检测 0.25 秒 · 每 3 分钟提醒" }).ToArray();
        EmptyApps.Visibility = filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyAppsTitle.Text = AppSearchInput.Text.Trim().Length > 0 ? "没有匹配的应用" : showingIgnored ? "没有已忽略的应用" : "尚未发现可显示的应用";
        EmptyAppsDetail.Text = AppSearchInput.Text.Trim().Length > 0 ? "试试其他应用名称，或清空搜索。" : showingIgnored ? "忽略的应用会显示在这里，可随时恢复。" : "连接虚拟机并重新探测，或在“已忽略的应用”中恢复应用。";
        AppListHeading.Text = $"{(showingIgnored ? "已忽略的应用" : "可转发的应用")}（{filtered.Length}）";
        IgnoredAppsButton.Content = showingIgnored ? "返回应用列表" : $"已忽略的应用（{saved.IgnoredApps.Count}）";
        RefreshTrayImages(snapshot ?? receiver.SnapshotIcons());
        if (IsVisible && AppItems.HasItems && RulesHost.Content == null && !previewMode)
            Dispatcher.InvokeAsync(PrepareRule, DispatcherPriority.ApplicationIdle);
    }
    private void RefreshTrayImages(ILookup<string, IconObservation> snapshot) {
        var inScope = previewMode || activeIconScope == IconHistory.Scope(saved);
        foreach (var app in AppItems.Items.OfType<AppChoice>()) {
            var icons = previewMode ? ReadTrayIcons(app.Id) : snapshot[app.Id];
            var icon = inScope ? icons.Where(i => i.Preview != null).MinBy(i => i.InstanceId, StringComparer.Ordinal) : null;
            app.UpdateImage(icon?.Preview);
        }
    }
    private IconObservation[] ReadTrayIcons(string id) => previewMode && previewIconEvents.Length > 0
        ? previewIconEvents.Where(e => e.AppId == id && e.Icon != null).Select(e => e.Icon!).ToArray()
        : !previewMode && activeIconScope != IconHistory.Scope(saved) ? [] : receiver.GetIcons(id);
    private void AppToggleClicked(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.CheckBox { DataContext: AppChoice app } checkbox) return;
        if (checkbox.IsChecked == true) enabled.Add(app.Id); else enabled.Remove(app.Id);
        receiver.SetEnabledApps(enabled.ToArray()); saved = saved with { EnabledApps = enabled.ToArray() };
        if (!previewMode) try { SaveSettings(); } catch (Exception ex) { WpfMessageBox.Show("保存应用选择失败：" + ex.Message, "VMNotify"); }
        RefreshStatus();
    }
    private void RefreshStatus()
    {
        if (trayMenu.IsOpen) RefreshTrayMenu();
        var connection = receiver.ConnectionState;
        var status = receiver.Status;
        var view = new StatusView(connection, status, scheduleStatus, pausedWindow, saved, receiver.AvailableApps,
            HostInput.Text.Length == 0, busy, receiver.CanRediscover, receiver.AgentVersion);
        if (view == lastStatus) return;
        lastStatus = view;
        RefreshDiscoveryStatus();
        bool connected = connection is ConnectionState.Connected or ConnectionState.Degraded;
        bool retrying = status.Contains("后重试") || status.StartsWith("正在");
        ConnectionLabel.Text = connected ? status.Contains("不可用") ? "已连接 · 监听异常" : "已连接"
            : retrying ? "连接中" : saved.ScheduleEnabled ? scheduleStatus.Contains("配置有误") ? "定时设置有误" : pausedWindow != null && scheduleStatus.Contains("手动断开") ? "本时段已暂停" : "等待定时连接" : status == "未连接" ? "未连接" : "已断开";
        ConnectionDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, connected ? "Accent" : "Muted");
        ConnectionBadge.ToolTip = (saved.Host.Length > 0 ? saved.Host + "\n" : "") + status + (saved.ScheduleEnabled ? "\n" + scheduleStatus : "");
        ScheduleStatusText.Text = scheduleStatus;
        StatusTitle.Text = connected ? "正在接收虚拟机提醒" : status.StartsWith("正在") ? "正在连接虚拟机" : "连接你的虚拟机";
        StatusDetail.Text = status is "未连接" or "已断开" ? saved.ScheduleEnabled ? scheduleStatus : "开始连接后，你选择的应用会在这台电脑上显示提醒。" : status;
        StatusIcon.Text = connected ? "\uE73E" : "\uE8D7";
        var icon = connectionTrayIcons[connection];
        if (!ReferenceEquals(tray.Icon, icon)) tray.Icon = icon;
        tray.Text = "VMNotify · " + (connection switch {
            ConnectionState.Connected => "已连接 · 正在监听",
            ConnectionState.Degraded => "已连接 · 监听异常",
            ConnectionState.Connecting => "正在连接或重连",
            _ => "未连接"
        });
        HostSummary.Text = saved.Host.Length == 0 ? "尚未配置" : saved.Host;
        AppsSummary.Text = view.Apps.Length == 0 ? "连接后发现受支持的应用" : $"{view.Apps.Count(a => enabled.Contains(a.Id))} 个应用已开启转发";
        QuickConnect.Content = view.NeedsHost ? "配置连接" : connected ? "重新连接" : "连接虚拟机";
    }
    private static string StartupCommand() => "\"" + Environment.ProcessPath + "\"";
    private void SaveSettings(Settings? changes = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(settingsFile)!);
        File.WriteAllText(settingsFile + ".tmp", JsonSerializer.Serialize(changes ?? saved, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(settingsFile + ".tmp", settingsFile, overwrite: true);
        if (changes != null) saved = changes;
    }
    private async Task Connect(bool fromTray = false)
    {
        if (busy || quitting || (fromTray && !running.IsCompleted)) return;
        if (fromTray && NeedsConnectionSetup) {
            SelectPage(1);
            ShowWindow();
            return;
        }
        busy = true; SaveConnect.IsEnabled = QuickConnect.IsEnabled = false;
        try {
            var cfg = saved;
            if (!fromTray) {
                if (!int.TryParse(PortInput.Text, out var port)) throw new ArgumentException("SSH 端口必须是数字");
                cfg = saved with { Host = HostInput.Text.Trim(), User = UserInput.Text.Trim(), Port = port,
                    IdentityFile = IdentityInput.Text.Trim(), AgentPath = AgentInput.Text.Trim(), EnabledApps = enabled.ToArray() };
            }
            cfg.Validate(); Receiver.SshPath();
            if (!fromTray) SaveSettings(cfg);
            await Stop(); if (quitting) return;
            pausedWindow = null; scheduleRetryAfter = DateTime.MinValue;
            if (!cfg.ScheduleEnabled) scheduleStatus = "";
            if (!cfg.ScheduleEnabled || ScheduledWindow(DateTime.Now) != null) {
                activeIconScope = IconHistory.Scope(cfg); cancellation = new(); running = receiver.Run(cfg, cancellation.Token);
            } else scheduleStatus = $"等待{ScheduleDaysLabel} {cfg.ConnectTime} 自动连接（本机时间）";
            if (!fromTray) SelectPage(0);
        } catch (Exception ex) { WpfMessageBox.Show(this, ex.Message, "VMNotify", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { busy = false; SaveConnect.IsEnabled = QuickConnect.IsEnabled = true; RefreshStatus(); ResumeRefresh(); }
    }

    private async void SaveGeneralClicked(object sender, RoutedEventArgs e)
    {
        if (busy || previewMode) return;
        busy = true; SaveGeneral.IsEnabled = false;
        try {
            var cfg = saved with { AutoConnect = AutoConnectInput.IsChecked == true, SilentStartup = SilentStartupInput.IsChecked == true,
                ScheduleEnabled = ScheduleInput.IsChecked == true, ScheduleDays = ChinaWorkdaysInput.IsChecked == true ? ScheduleDays.ChinaWorkdays : ScheduleDays.EveryDay,
                ConnectTime = ConnectTimeInput.Text.Trim(), DisconnectTime = DisconnectTimeInput.Text.Trim(),
                CalendarAutoUpdate = CalendarAutoInput.IsChecked == true,
                CalendarUpdateDay = int.TryParse(CalendarDayInput.Text.Trim(), out var calendarDay) ? calendarDay : 0,
                CalendarUpdateTime = CalendarTimeInput.Text.Trim() };
            if (cfg.ScheduleEnabled) _ = DailySchedule.Parse(cfg.ConnectTime, cfg.DisconnectTime);
            CalendarUpdateSchedule.Validate(cfg.CalendarUpdateDay, cfg.CalendarUpdateTime);
            var previous = saved;
            SaveSettings(cfg);
            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run")) {
                if (StartupInput.IsChecked == true) key.SetValue("VMNotify", StartupCommand()); else key.DeleteValue("VMNotify", false);
            }
            if (previous.ScheduleDays != cfg.ScheduleDays || previous.ScheduleEnabled != cfg.ScheduleEnabled || previous.ConnectTime != cfg.ConnectTime || previous.DisconnectTime != cfg.DisconnectTime) {
                pausedWindow = null; scheduleRetryAfter = DateTime.MinValue;
            }
            if (!cfg.ScheduleEnabled) scheduleStatus = "";
            SettingsSaveStatus.Text = "设置已保存。";
        } catch (Exception ex) { WpfMessageBox.Show(this, ex.Message, "VMNotify", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { busy = false; SaveGeneral.IsEnabled = true; }
        if (saved.Host.Length > 0) await EvaluateSchedule();
        RefreshStatus();
        RefreshCalendarStatus();
    }

    private string ScheduleDaysLabel => saved.ScheduleDays == ScheduleDays.ChinaWorkdays ? "中国工作日" : "每天";
    private DateTime? ScheduledWindow(DateTime now) =>
        DailySchedule.Parse(saved.ConnectTime, saved.DisconnectTime).WindowStart(now, saved.ScheduleDays);
    private async Task EvaluateSchedule()
    {
        if (!loaded || previewMode || busy || quitting || !saved.ScheduleEnabled) return;
        if (saved.Host.Length == 0) { scheduleStatus = "请先配置虚拟机连接。"; return; }
        busy = true;
        try {
            var now = DateTime.Now;
            var window = ScheduledWindow(now);
            scheduleStatus = window == null ? $"等待{ScheduleDaysLabel} {saved.ConnectTime} 自动连接（本机时间）"
                : pausedWindow == window ? "本时段已手动断开，下个时段自动连接"
                : $"{ScheduleDaysLabel} {saved.ConnectTime}–{saved.DisconnectTime} 连接（本机时间）";
            if (window == null) { if (cancellation != null) await Stop(); return; }
            if (pausedWindow == window || cancellation != null || now < scheduleRetryAfter) return;
            saved.Validate(); Receiver.SshPath();
            activeIconScope = IconHistory.Scope(saved); cancellation = new(); running = receiver.Run(saved, cancellation.Token);
        } catch (Exception ex) {
            if (cancellation != null) await Stop();
            scheduleStatus = "定时连接配置有误：" + ex.Message;
            scheduleRetryAfter = DateTime.Now.AddMinutes(1);
        } finally { busy = false; }
    }
    private async Task Stop()
    {
        if (!previewMode) CaptureIconHistory(receiver.SnapshotIcons());
        cancellation?.Cancel(); await running; cancellation?.Dispose(); cancellation = null;
        if (!previewMode) { await iconSaveTask; if (iconHistory.Revision != savedIconRevision) await SaveIconHistory(); }
        while (receiver.TryReadNotification(out _)) { }
        RefreshStatus();
    }

    private void ThemeChanged(Windows.UI.ViewManagement.UISettings sender, object args) =>
        Dispatcher.BeginInvoke(() => { if (!quitting) SystemTheme.Apply(this, SystemTheme.IsLight()); });
    private IntPtr WindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // Restart Manager uses session shutdown messages, even without logging off.
        if (msg == 0x0011) { // WM_QUERYENDSESSION: allow shutdown, but not yet exit.
            handled = true;
            return new IntPtr(1);
        }
        if (msg == 0x0016 && wParam != IntPtr.Zero) { // WM_ENDSESSION confirmed.
            quitting = true;
            cancellation?.Cancel();
            Dispatcher.BeginInvoke(async () => { await Stop(); Close(); });
            handled = true;
        }
        if (msg == 0x001A && !previewMode) SystemTheme.Apply(this, SystemTheme.IsLight());
        return IntPtr.Zero;
    }
    private void EnsureScrollbar()
    {
        if (PageScroll == null) return;
        PageScroll.ApplyTemplate();
        overlayBar ??= PageScroll.Template.FindName("PART_VerticalScrollBar", PageScroll) as ScrollBar;
    }
    private void ShowScrollbar()
    {
        EnsureScrollbar();
        if (overlayBar == null || PageScroll == null || PageScroll.ScrollableHeight <= 0) return;
        overlayBar.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(80)));
        scrollIdle.Stop(); scrollIdle.Start();
    }
    private void HideScrollbarImmediately()
    {
        scrollIdle.Stop(); EnsureScrollbar();
        overlayBar?.BeginAnimation(OpacityProperty, null);
        if (overlayBar != null) overlayBar.Opacity = 0;
    }
    private void PageScrolled(object sender, System.Windows.Controls.ScrollChangedEventArgs e)
    {
        if (sender == PageScroll && e.VerticalChange != 0 && DateTime.UtcNow >= suppressScrollUntil) ShowScrollbar();
    }
    private void PageWheel(object sender, System.Windows.Input.MouseWheelEventArgs e) => ShowScrollbar();

    internal async Task ExportPreviews(string directory)
    {
        Directory.CreateDirectory(directory);
        PreviewConnectionTray(directory);
        // Preview data is illustrative, never saved or connected to a real machine.
        HostInput.Text = "192.0.2.10"; UserInput.Text = "desktop-user";
        await PreviewUpdateCleanup(directory);
        AvailableApp[] previewApps = [new("lanxin", "蓝信", true, "status-notifier-flash", "attention-only", true),
            new("auto-preview", "自动发现的应用", true, "status-notifier-auto", "attention-only")];
        var fixture = Path.Combine(directory, "tray-events.jsonl");
        if (File.Exists(fixture) && new FileInfo(fixture).Length <= 8 * 1024 * 1024) {
            var events = new List<AgentEvent>();
            using var input = File.OpenText(fixture);
            await foreach (var line in Protocol.Lines(input, default)) events.Add(AgentEvent.Parse(line));
            foreach (var ev in events.Where(e => e.AppId != null && e.Icon != null)) iconHistory.Record(IconHistory.Scope(saved), ev.AppId!, ev.Icon!);
            previewIconEvents = events.Where(e => e.Icon is { Removed: false }).GroupBy(e => (e.AppId, e.Icon!.InstanceId)).Select(g => g.Last()).ToArray();
            previewApps = events.LastOrDefault(e => e.Apps != null)?.Apps ?? previewApps;
        }
        RenderApps(previewApps);
        StatusTitle.Text = "正在接收虚拟机提醒"; StatusDetail.Text = "已连接。应用提醒会自动转发到这台电脑。";
        StatusIcon.Text = "\uE73E"; HostSummary.Text = "192.0.2.10"; AppsSummary.Text = "1 个应用已开启转发"; QuickConnect.Content = "重新连接";
        ConnectionLabel.Text = "已连接"; ConnectionDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "Accent");
        string[] names = ["overview", "connection", "apps", "about", "settings"];
        void Capture(string name) {
            UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)Root.ActualWidth, (int)Root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(Root);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(Path.Combine(directory, name + ".png")); encoder.Save(output);
        }
        foreach (bool light in new[] { false, true }) {
            SystemTheme.Apply(this, light);
            // Exercise the sidebar event path, including a change before the next layout pass.
            ConnectionNav.IsChecked = true;
            SettingsNav.IsChecked = true;
            OverviewNav.IsChecked = true;
            UpdateLayout();
            if (!OverviewPage.IsVisible || SettingsFooter.IsVisible || ConnectionFooter.IsVisible || transition != null)
                throw new InvalidOperationException("Rapid navigation left stale content or blocked input");
            // Sample the real transition clock without relying on a particular display refresh rate.
            SwitchPage(1, true);
            UpdateLayout();
            transition!.SeekAlignedToLastTick(this, TimeSpan.FromMilliseconds(50), TimeSeekOrigin.BeginTime);
            var alpha = OverviewView.Opacity;
            if (!OverviewView.IsVisible || !ConnectionFooter.IsVisible || alpha is < .4 or > .6 ||
                OverviewView.IsHitTestVisible || !ConnectionView.IsHitTestVisible)
                throw new InvalidOperationException("Outgoing content must fade while only the incoming page accepts input");
            SwitchPage(0, true);
            if (Math.Abs(OverviewView.Opacity - alpha) > .01)
                throw new InvalidOperationException("Reversing a transition must preserve its opacity");
            SwitchPage(4, true);
            transition!.SkipToFill(this);
            for (int attempt = 0; transition != null && attempt < 50; attempt++) await Task.Delay(10);
            if (transition != null || !SettingsFooter.IsVisible || !SettingsView.IsHitTestVisible ||
                pages.Count(p => p.View.IsVisible) != 1 || SettingsView.Opacity != 1)
                throw new InvalidOperationException("Interrupted transition did not settle on the last selection");
            SelectPage(0);
            PreviewTrayMenu(directory, light);
            await PreviewSshHost(directory, light);
            await PreviewRules(directory, light);
            UpdateLayout();
            if (((SolidColorBrush)OverviewNav.Foreground).Color != ((SolidColorBrush)Resources["MainText"]).Color
                || ((SolidColorBrush)AutoConnectInput.Foreground).Color != ((SolidColorBrush)Resources["MainText"]).Color)
                throw new InvalidOperationException("Control text did not follow theme");
            for (int i = 0; i < names.Length; i++) {
                SelectPage(i); UpdateLayout(); await Task.Delay(150); HideScrollbarImmediately();
                var (view, tab, scroll) = pages[i];
                var center = tab.TranslatePoint(new System.Windows.Point(0, tab.ActualHeight / 2), Sidebar).Y;
                if (!view.IsVisible || !scroll!.IsVisible || tab.IsChecked != true || ((System.Windows.Controls.TextBlock)view.Children[0]).Text != (string)tab.Content ||
                    SettingsFooter.IsVisible != (view == SettingsView) || ConnectionFooter.IsVisible != (view == ConnectionView) ||
                    Math.Abs(IndicatorOffset.Y + NavIndicator.Height / 2 - center) > 1 || transition != null)
                    throw new InvalidOperationException("Navigation state mismatch: " + names[i]);
                Capture(names[i] + (light ? "-light" : "-dark"));
                if (i == 2) {
                    Width = 900; UpdateLayout();
                    if (AppListHeading.TranslatePoint(new System.Windows.Point(AppListHeading.ActualWidth, 0), Root).X > RediscoverButton.TranslatePoint(new System.Windows.Point(), Root).X
                        || AppSearchInput.ActualWidth < 150
                        || IgnoredAppsButton.TranslatePoint(new System.Windows.Point(IgnoredAppsButton.ActualWidth, 0), Root).X > AppsPage.TranslatePoint(new System.Windows.Point(AppsPage.ActualWidth, 0), Root).X + 1)
                        throw new InvalidOperationException("Application discovery/search actions must fit at minimum width");
                    Capture("apps-900" + (light ? "-light" : "-dark"));
                    if (previewIconEvents.Length > 0) {
                        AppSearchInput.Text = "aTrust"; UpdateLayout();
                        if (AppItems.Items.OfType<AppChoice>().Single().TrayIcon == null) throw new InvalidOperationException("Live aTrust fixture must show its real tray image");
                        Capture("apps-atrust" + (light ? "-light" : "-dark")); AppSearchInput.Clear();
                    }
                    var catalogSettings = saved;
                    var catalogApps = displayed ?? [];
                    saved = AppCatalog.ToggleIgnored(saved, "preview-atrust", "aTrustTray2");
                    showingIgnored = true; AppSearchInput.Text = "ATRUST"; RenderApps(catalogApps); UpdateLayout();
                    if (AppItems.Items.Count != 1) throw new InvalidOperationException("Ignored apps search must include disconnected apps");
                    Capture("apps-ignored-900" + (light ? "-light" : "-dark"));
                    saved = catalogSettings; showingIgnored = false; AppSearchInput.Clear(); RenderApps(catalogApps);
                    Width = 1024; UpdateLayout();
                }
                if (i == 3) {
                    foreach (var previewWidth in new[] { 1024d, 900d }) {
                        Width = previewWidth; UpdateLayout();
                        UpdateLayout(); await Task.Delay(150);
                        double Right(FrameworkElement element) => element.TranslatePoint(new System.Windows.Point(element.ActualWidth, 0), Root).X;
                        if (Right(DownloadUpdateButton) > Right(AboutPage)
                            || CheckUpdateButton.TranslatePoint(new System.Windows.Point(), Root).Y != DownloadUpdateButton.TranslatePoint(new System.Windows.Point(), Root).Y)
                            throw new InvalidOperationException("Update actions must fit on one row at minimum width");
                        if (FindName("DownloadedPackages") != null) throw new InvalidOperationException("Download history must not be shown");
                        Capture($"about-update-{previewWidth}" + (light ? "-light" : "-dark"));
                    }
                    Width = 1024; UpdateLayout();
                }
                if (i == 4) {
                    ScheduleInput.IsChecked = true;
                    ScheduleInput.BringIntoView(); UpdateLayout(); await Task.Delay(150); HideScrollbarImmediately();
                    Capture("schedule" + (light ? "-light" : "-dark"));
                    var beforeCalendarPreview = saved;
                    saved = saved with { CalendarAutoUpdate = true };
                    CalendarAutoInput.IsChecked = true;
                    RefreshCalendarStatus();
                    foreach (var calendarWidth in new[] { 1024d, 900d }) {
                        Width = calendarWidth; UpdateLayout(); SettingsScroll.ScrollToEnd(); UpdateLayout();
                        await Task.Delay(150); HideScrollbarImmediately();
                        double Right(FrameworkElement element) => element.TranslatePoint(new System.Windows.Point(element.ActualWidth, 0), Root).X;
                        if (Right(UpdateCalendarButton) > Right(CalendarCard) - 10 || Right(CalendarTimeInput) > Right(CalendarCard) - 10
                            || CalendarResultText.ActualHeight < 1 || CalendarNextText.TranslatePoint(new System.Windows.Point(0, CalendarNextText.ActualHeight), Root).Y > SettingsFooter.TranslatePoint(new System.Windows.Point(), Root).Y)
                            throw new InvalidOperationException("Calendar actions and status must fit at minimum width and remain reachable above the footer");
                        Capture($"calendar-{calendarWidth}" + (light ? "-light" : "-dark"));
                    }
                    saved = beforeCalendarPreview; CalendarAutoInput.IsChecked = saved.CalendarAutoUpdate;
                    RefreshCalendarStatus(); Width = 1024; UpdateLayout();
                    ScheduleInput.IsChecked = false;
                }
            }
        }
        SystemTheme.Apply(this, false); Height = 620; ConnectionScroll.Height = 240; SelectPage(1); UpdateLayout();
        await Task.Delay(200); HideScrollbarImmediately();
        if (ConnectionScroll.ScrollableHeight <= 0) throw new InvalidOperationException("Scroll test needs overflowing content");
        double width = ConnectionPage.ActualWidth;
        if (overlayBar!.Opacity != 0) throw new InvalidOperationException("Idle scrollbar must be hidden");
        Capture("scroll-idle");
        ConnectionScroll.ScrollToVerticalOffset(80); UpdateLayout(); await Task.Delay(150);
        if (overlayBar.Opacity < .9 || ConnectionScroll.VerticalOffset <= 0) throw new InvalidOperationException("Scrollbar did not appear during scroll");
        if (Math.Abs(ConnectionPage.ActualWidth - width) > .1) throw new InvalidOperationException("Overlay scrollbar shifted layout");
        var barRight = overlayBar.TranslatePoint(new System.Windows.Point(overlayBar.ActualWidth, 0), Root).X;
        var barLeft = overlayBar.TranslatePoint(new System.Windows.Point(), Root).X;
        if (Root.ActualWidth - barRight > 8 || barLeft <= ConnectionPage.TranslatePoint(new System.Windows.Point(ConnectionPage.ActualWidth, 0), Root).X)
            throw new InvalidOperationException("Scrollbar must stay near the window edge and outside page content");
        Capture("scroll-active");
        await Task.Delay(1400);
        if (overlayBar.Opacity > .01) throw new InvalidOperationException("Scrollbar did not fade after scrolling");
        Capture("scroll-faded");
        // Exercise the actual caption button handlers and native chrome hit testing.
        void Click(System.Windows.Controls.Button button) => button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        int HitTest(double x, double y) {
            var point = Root.PointToScreen(new System.Windows.Point(x, y));
            long packed = (ushort)(int)point.X | ((long)(ushort)(int)point.Y << 16);
            return (int)SendMessage(new WindowInteropHelper(this).Handle, 0x0084, IntPtr.Zero, new IntPtr(unchecked((int)packed)));
        }
        if (HitTest(500, 20) != 2) throw new InvalidOperationException("Title bar is not draggable");
        if (HitTest(Root.ActualWidth - 1, 100) != 11) throw new InvalidOperationException("Window edge is not resizable");
        Click(MaximizeButton); await Task.Delay(150);
        if (WindowState != WindowState.Maximized || (string)MaximizeButton.Content != "\uE923") throw new InvalidOperationException("Maximize button failed");
        Click(MaximizeButton); await Task.Delay(150);
        if (WindowState != WindowState.Normal) throw new InvalidOperationException("Restore button failed");
        Click(MinimizeButton); await Task.Delay(150);
        if (WindowState != WindowState.Minimized) throw new InvalidOperationException("Minimize button failed");
        SystemCommands.RestoreWindow(this); await Task.Delay(150);
        Click(CloseButton); await Task.Delay(150);
        if (IsVisible) throw new InvalidOperationException("Close button did not hide window to tray");
        Show();
        File.WriteAllText(Path.Combine(directory, "ui-checks.txt"), "PASS: light/dark palettes, page rendering, calendar actions/status at 1024px and 900px, hidden idle scrollbar, visible while scrolling, fade after idle, no layout shift, caption drag hit test, edge resize hit test, maximize/restore/minimize/close buttons.");
    }
    internal void QuitForPreview() { quitting = true; Close(); }
}
