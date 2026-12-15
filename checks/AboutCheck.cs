using DeskLink;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

internal static partial class WindowCheck
{
    // Use actual WPF layout at each DPI without changing the user's display, clipboard or browser.
    private static async Task CheckAbout(string root)
    {
        var initial = Ui.Choice;
        string? copied = null;
        var opened = new List<string>();
        bool fail = false;
        var view = new AboutView(text =>
        {
            if (fail) throw new System.Runtime.InteropServices.COMException("busy", unchecked((int)0x800401D0));
            copied = text;
        }, uri =>
        {
            if (fail) throw new System.ComponentModel.Win32Exception();
            opened.Add(uri.AbsoluteUri);
        });

        void Render(double scale, int width, int height, string name)
        {
            var size = new Size(width, height);
            var surface = new Border { Background = Brushes.WhiteSmoke, Child = view };
            // Materialize the scroll viewer's template before changing the visual tree DPI.
            surface.Measure(size);
            surface.Arrange(new Rect(size));
            surface.UpdateLayout();
            VisualTreeHelper.SetRootDpi(surface, new DpiScale(scale, scale));
            surface.Measure(size);
            surface.Arrange(new Rect(size));
            surface.UpdateLayout();
            var scroll = view.Scroll;
            if (VisualTreeHelper.GetDpi(view.Title).DpiScaleX != scale || scroll.ScrollableWidth != 0 ||
                (height <= 350) != (scroll.ScrollableHeight > 0))
                throw new InvalidOperationException($"About {scale} {size}: root {VisualTreeHelper.GetDpi(view).DpiScaleX}, title {VisualTreeHelper.GetDpi(view.Title).DpiScaleX}, scroll {scroll.ScrollableWidth}x{scroll.ScrollableHeight}");
            var image = new RenderTargetBitmap((int)(width * scale), (int)(height * scale),
                96 * scale, 96 * scale, PixelFormats.Pbgra32);
            image.Render(surface);
            surface.Child = null;
            var png = new PngBitmapEncoder();
            png.Frames.Add(BitmapFrame.Create(image));
            using var file = File.Create(Path.Combine(root, $"about-{name}-{scale * 100:0}.png"));
            png.Save(file);
        }

        foreach (var language in new[] { LanguageChoice.English, LanguageChoice.Chinese })
        {
            Ui.Use(language);
            view.ClientLabel.Text = "0.68.1 · " + Ui.L("FrpManual") + " · " + Ui.L("FrpStopped");
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            foreach (double scale in new[] { 1d, 1.25, 1.5 })
            {
                Render(scale, 860, 590, language.ToString());
                Render(scale, 640, 468, language + "-min");
                Render(scale, 640, 340, language + "-prompt");
                if (view.Title.Text != Ui.L("About") || view.VersionLabel.Text != $"v{UpdateFeed.Current}" ||
                    view.Copyright.Text != "© 2026 liu pin" || view.DeveloperName.Text != "liu pin")
                    throw new InvalidOperationException("Invalid About metadata");
            }
            Console.WriteLine($"PASS About {language} normal, minimum and reduced viewport at 100%, 125% and 150%");
            view.CopyEmail.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (copied != "lp1060724715@163.com" || view.Feedback.Visibility != Visibility.Visible ||
                view.FeedbackText.Text != Ui.L("EmailCopied")) throw new InvalidOperationException("Copy email");
            copied = null;
            await Task.Delay(2250);
            if (view.Feedback.Visibility != Visibility.Collapsed) throw new InvalidOperationException("Copy feedback stayed visible");
        }
        foreach (var link in new[] { view.GitHubLink, view.GiteeLink, view.LicenseLink })
            ((IInvokeProvider)new HyperlinkAutomationPeer(link).GetPattern(PatternInterface.Invoke)).Invoke();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (!opened.SequenceEqual(["https://github.com/liupin93/FRPDeskLink", "https://gitee.com/liup666/FRPDeskLink",
            "https://www.apache.org/licenses/LICENSE-2.0"])) throw new InvalidOperationException("Incorrect About links");
        fail = true;
        view.CopyEmail.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (view.FeedbackText.Text != Ui.L("ClipboardBusy")) throw new InvalidOperationException("Clipboard busy message");
        ((IInvokeProvider)new HyperlinkAutomationPeer(view.LicenseLink).GetPattern(PatternInterface.Invoke)).Invoke();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (view.FeedbackText.Text != Ui.L("BrowserFailed")) throw new InvalidOperationException("Browser failure message");
        Ui.Use(initial);
        Console.WriteLine("PASS email copy, temporary localized feedback, all three HTTPS targets and system action errors");
    }
}
