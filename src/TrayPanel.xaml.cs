using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;
using ScreenPoint = System.Drawing.Point;

namespace DeskLink;

public partial class TrayPanel : Window
{
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(ScreenPoint point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    private static readonly SolidColorBrush Green = new(Color.FromRgb(109, 239, 82));
    private static readonly SolidColorBrush Amber = new(Color.FromRgb(248, 194, 105));
    private static readonly SolidColorBrush Grey = new(Color.FromRgb(185, 194, 208));
    private bool exiting;

    internal TrayPanel()
    {
        InitializeComponent();
        Deactivated += (_, _) => Hide();
        Closing += (_, e) => { if (!exiting) { e.Cancel = true; Hide(); } };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { Hide(); e.Handled = true; } };
    }

    internal void CloseForExit() { exiting = true; Close(); }

    internal void UpdateStatus(Snapshot status, int online, bool unknown)
    {
        var (label, brush) = status switch
        {
            { Removed: true } => (Ui.Message("已移除"), Amber),
            { Server: null } => (Ui.Message("待设置"), Grey),
            { WaitingForRegistration: true, Network: "FRP 已连接" } => (Ui.L("TrayWait"), Amber),
            { Network: "FRP 已连接" } => (Ui.L("Connected"), Green),
            { Network: "FRP 登录或注册中" } => (Ui.L("Connecting"), Amber),
            _ => (Ui.L("Disconnected"), Amber)
        };
        HostName.Text = Ui.L("TrayComputer", status.Settings.Name);
        HostName.ToolTip = HostName.Text;
        Connection.Text = label;
        Connection.ToolTip = Ui.Message(status.Network);
        Connection.Foreground = Lamp.Fill = brush;
        OnlineCount.Text = unknown ? Ui.L("Unknown") : Ui.L("Count", online);
    }

    internal void ShowAt(ScreenPoint anchor)
    {
        var handle = new WindowInteropHelper(this).EnsureHandle();
        var work = Forms.Screen.FromPoint(anchor).WorkingArea;
        double scale = GetDpiForMonitor(MonitorFromPoint(anchor, 2), 0, out uint dpi, out _) == 0 ? dpi / 96d : 1;
        int w = (int)Math.Ceiling(Width * scale), h = (int)Math.Ceiling(Height * scale);
        int x = Math.Clamp(anchor.X - w / 2, work.Left, Math.Max(work.Left, work.Right - w));
        bool above = anchor.Y - work.Top >= h || anchor.Y - work.Top > work.Bottom - anchor.Y;
        int y = Math.Clamp(above ? anchor.Y - h : anchor.Y, work.Top, Math.Max(work.Top, work.Bottom - h));
        Upper.Height = new GridLength(above ? 294 : 42);
        Lower.Height = new GridLength(above ? 42 : 294);
        Grid.SetRow(Card, above ? 0 : 1);
        Grid.SetRow(TailHost, above ? 1 : 0);
        TailHost.RenderTransformOrigin = new Point(.5, .5);
        TailHost.RenderTransform = above ? Transform.Identity : new ScaleTransform(1, -1);
        Canvas.SetLeft(Tail, Math.Clamp((anchor.X - x) / scale - Frame.Margin.Left - 15, 14, Width - 76));
        // Screen work areas and notification coordinates are physical pixels, including on secondary monitors.
        SetWindowPos(handle, new IntPtr(-1), x, y, w, h, 0x0010);
        if (!IsVisible) Show();
        SetWindowPos(handle, new IntPtr(-1), x, y, w, h, 0x0010);
        SetForegroundWindow(handle);
        Activate();
    }
}
