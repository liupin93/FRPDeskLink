using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Navigation;
using System.Windows.Threading;

namespace DeskLink;

public partial class AboutView : UserControl
{
    private readonly DispatcherTimer feedbackTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly Action<string> copy;
    private readonly Action<Uri> open;

    public AboutView() : this(Clipboard.SetText, uri =>
        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true })?.Dispose()) { }

    internal AboutView(Action<string> copy, Action<Uri> open)
    {
        this.copy = copy;
        this.open = open;
        InitializeComponent();
        VersionLabel.Text = $"v{UpdateFeed.Current}";
        if (UpdateInstall.Portable && UpdateFeed.Current >= new Version(1, 8, 0))
        {
            var release = InstalledRelease.Read(AppContext.BaseDirectory);
            VersionLabel.ToolTip = $".NET Desktop {release.Runtime.Version}\nfrpc {release.Frpc.Version}";
        }
        SetProjectLink(GitHubLink, "github.com/" + UpdateFeed.GitHub);
        SetProjectLink(GiteeLink, "gitee.com/" + UpdateFeed.Gitee);
        feedbackTimer.Tick += (_, _) => HideFeedback();
        IsVisibleChanged += (_, _) => { if (!IsVisible) HideFeedback(); };
    }

    private static void SetProjectLink(Hyperlink link, string address)
    {
        link.NavigateUri = new Uri("https://" + address);
        link.Inlines.Add(address + "  ↗");
    }

    private void OpenLink(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if (e.Uri != GitHubLink.NavigateUri && e.Uri != GiteeLink.NavigateUri && e.Uri != LicenseLink.NavigateUri) return;
        try { open(e.Uri); }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or System.Security.SecurityException)
        {
            ShowFeedback(Ui.L("BrowserFailed"));
        }
    }

    private void CopyEmailClick(object sender, RoutedEventArgs e)
    {
        try { copy(EmailAddress.Text); ShowFeedback(Ui.L("EmailCopied")); }
        catch (ExternalException error) { ShowFeedback(Ui.Error(error)); }
    }

    private void ShowFeedback(string message)
    {
        feedbackTimer.Stop();
        FeedbackText.Text = message;
        Feedback.Visibility = Visibility.Visible;
        feedbackTimer.Start();
    }

    private void HideFeedback()
    {
        feedbackTimer.Stop();
        Feedback.Visibility = Visibility.Collapsed;
    }
}
