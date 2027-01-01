using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace VMNotify;

internal partial class TrayMenu : System.Windows.Controls.ContextMenu
{
    internal TrayMenu() => InitializeComponent();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hwnd);

    protected override void OnOpened(RoutedEventArgs e)
    {
        base.OnOpened(e);
        // The tray can be the only visible UI. Give the popup keyboard focus and outside-click dismissal.
        if (PresentationSource.FromVisual(this) is HwndSource source) SetForegroundWindow(source.Handle);
        Focus();
    }
}

public partial class MainWindow
{
    private readonly TrayMenu trayMenu = new();
    private bool NeedsConnectionSetup => string.IsNullOrWhiteSpace(saved.Host) || string.IsNullOrWhiteSpace(saved.User);

    private void InitializeTrayMenu()
    {
        trayMenu.Resources.MergedDictionaries.Add(Resources);
        trayMenu.OpenItem.Click += (_, _) => ShowWindow();
        trayMenu.ConnectItem.Click += async (_, _) => await Connect(fromTray: true);
        trayMenu.DisconnectItem.Click += DisconnectClicked;
        trayMenu.ExitItem.Click += async (_, _) => { quitting = true; await Stop(); Close(); };
        tray.MouseUp += (_, e) => {
            if (e.Button != System.Windows.Forms.MouseButtons.Right || quitting) return;
            RefreshTrayMenu();
            trayMenu.IsOpen = true;
        };
        tray.MouseDoubleClick += (_, e) => { if (e.Button == System.Windows.Forms.MouseButtons.Left) ShowWindow(); };
        Closed += (_, _) => trayMenu.IsOpen = false;
    }

    private void RefreshTrayMenu()
    {
        // The receiver stays active between retries, even when SSH is temporarily down.
        bool active = !running.IsCompleted;
        trayMenu.DisconnectItem.IsEnabled = !busy && !quitting && active;
        string? blocked = null;
        if (!active && !NeedsConnectionSetup && saved.ScheduleEnabled) {
            try {
                if (ScheduledWindow(DateTime.Now) == null) blocked = "当前不在定时连接时段内";
            } catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) {
                blocked = ex.Message;
            }
        }
        trayMenu.ConnectItem.IsEnabled = !busy && !quitting && !active && blocked == null;
        trayMenu.ConnectItem.ToolTip = NeedsConnectionSetup ? "请先填写虚拟机配置" : blocked;
    }

    private void PreviewTrayMenu(string directory, bool light)
    {
        var original = saved;
        try {
            saved = saved with { Host = "192.0.2.10", User = "desktop-user" };
            var session = new TaskCompletionSource();
            foreach (bool active in new[] { false, true }) {
                running = active ? session.Task : Task.CompletedTask;
                RefreshTrayMenu();
                if (trayMenu.ConnectItem.IsEnabled == active || trayMenu.DisconnectItem.IsEnabled != active)
                    throw new InvalidOperationException("Incorrect tray connection actions");
                trayMenu.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
                trayMenu.Arrange(new Rect(trayMenu.DesiredSize));
                trayMenu.UpdateLayout();
                var bitmap = new RenderTargetBitmap((int)Math.Ceiling(trayMenu.ActualWidth), (int)Math.Ceiling(trayMenu.ActualHeight),
                    96, 96, System.Windows.Media.PixelFormats.Pbgra32);
                bitmap.Render(trayMenu);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                using var output = File.Create(Path.Combine(directory, $"tray-menu-{(active ? "active" : "idle")}-{(light ? "light" : "dark")}.png"));
                encoder.Save(output);
            }
            cancellation = new();
            cancellation.Token.Register(() => session.SetResult());
            trayMenu.DisconnectItem.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
            if (!session.Task.IsCompleted || cancellation != null) throw new InvalidOperationException("Tray disconnect did not stop the receiver");
        } finally { saved = original; running = Task.CompletedTask; }
    }

    private void PreviewConnectionTray(string directory) {
        var before = receiver.Status;
        var beforeState = receiver.ConnectionState;
        try {
            foreach (var state in Enum.GetValues<ConnectionState>()) {
                receiver.SetStatus("托盘状态预览", state);
                for (int i = 0; i < 100; i++) RefreshStatus();
                if (!ReferenceEquals(tray.Icon, connectionTrayIcons[state]))
                    throw new InvalidOperationException("Tray did not follow connection state: " + state);
                using var bitmap = tray.Icon!.ToBitmap();
                bitmap.Save(Path.Combine(directory, "connection-tray-" + state + ".png"), ImageFormat.Png);
            }
        } finally { receiver.SetStatus(before, beforeState); RefreshStatus(); }
    }
}
