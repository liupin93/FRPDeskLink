using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Forms = System.Windows.Forms;
using ScreenPoint = System.Drawing.Point;

namespace DeskLink;

public partial class TrayPanel : Window
{
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(ScreenPoint point, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint x, out uint y);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    private bool exiting;
    private ScreenPoint anchor;

    internal TrayPanel()
    {
        InitializeComponent();
        Brand.ToolTip = $"FRPDeskLink v{UpdateFeed.Current}";
        Deactivated += (_, _) => Hide();
        Closing += (_, e) => { if (!exiting) { e.Cancel = true; Hide(); } };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { Hide(); e.Handled = true; } };
        SizeChanged += (_, _) => { if (IsVisible) Place(); };
    }

    internal void CloseForExit() { exiting = true; Close(); }

    internal void UpdateStatus(TrayStatus status)
    {
        DataContext = status;
        ServerName.Visibility = status.ServerName.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Peers.Visibility = status.Count.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        DesktopShare.Visibility = status.Sharing.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        DesktopActivity.Visibility = status.Usage.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Assisting.Visibility = status.Assistance.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        bool expanded = status.Detail.Length != 0;
        Reason.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        Grid.SetColumnSpan(StatusLine, expanded ? 2 : 1);
        Grid.SetRow(Peers, expanded ? 2 : 0);
        Grid.SetColumn(Peers, expanded ? 0 : 1);
        Grid.SetColumnSpan(Peers, expanded ? 2 : 1);
        Peers.Margin = expanded ? new Thickness(0, 7, 0, 0) : new Thickness(8, 0, 0, 0);
    }

    // Keep the edge next to the tray fixed when a warning wraps or clears.
    private void Place()
    {
        var work = Forms.Screen.FromPoint(anchor).WorkingArea;
        double scale = GetDpiForMonitor(MonitorFromPoint(anchor, 2), 0, out uint dpi, out _) == 0 ? dpi / 96d : 1;
        int w = (int)Math.Ceiling(Width * scale);
        int h = (int)Math.Ceiling(ActualHeight * scale);
        int x = Math.Clamp(anchor.X - w / 2, work.Left, Math.Max(work.Left, work.Right - w));
        bool above = anchor.Y - work.Top >= h || anchor.Y - work.Top > work.Bottom - anchor.Y;
        int y = Math.Clamp(above ? anchor.Y - h : anchor.Y, work.Top, Math.Max(work.Top, work.Bottom - h));
        // The shell uses physical pixels. Leave the WPF content size and focus alone.
        const uint noSize = 0x0001, noZOrder = 0x0004, noActivate = 0x0010;
        SetWindowPos(new WindowInteropHelper(this).Handle, IntPtr.Zero, x, y, 0, 0, noSize | noZOrder | noActivate);
    }

    internal void ShowAt(ScreenPoint point)
    {
        anchor = point;
        var handle = new WindowInteropHelper(this).EnsureHandle();
        Place();
        if (!IsVisible) Show();
        Place();
        SetForegroundWindow(handle);
        Activate();
    }
}
