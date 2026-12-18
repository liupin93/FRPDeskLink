using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DeskLink;
using Forms = System.Windows.Forms;

internal static partial class WindowCheck
{
    private static void CheckNavigation(MainWindow window)
    {
        static IEnumerable<TextBlock> TextBlocks(DependencyObject parent)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); ++i)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is TextBlock block) yield return block;
                else foreach (var nested in TextBlocks(child)) yield return nested;
            }
        }
        static (double IconCenter, double LabelStart) Positions(Button button, string label)
        {
            var text = TextBlocks(button).Single(t => t.Text == label);
            var icon = TextBlocks(button).Single(t => t.FontFamily.Source == "Segoe MDL2 Assets");
            var center = icon.PointToScreen(new Point(icon.ActualWidth / 2, icon.ActualHeight / 2));
            var left = text.PointToScreen(new Point(0, text.ActualHeight / 2));
            if (Math.Abs(center.Y - left.Y) > 1 || left.X <= center.X) throw new Exception("misaligned menu content: " + label);
            return (center.X, left.X);
        }
        window.UpdateLayout();
        var devices = Positions(window.DevicesNav, Ui.L("Devices"));
        var settings = Positions(window.SettingsNav, Ui.L("Settings"));
        var about = Positions(window.AboutNav, Ui.L("About"));
        var servers = Positions(window.ServersNav, Ui.L("Servers"));
        var logs = Positions(window.LogsNav, Ui.L("Logs"));
        if (servers != devices || logs != devices ||
            window.LogsNav.PointToScreen(new Point()).Y >= window.AboutNav.PointToScreen(new Point()).Y)
            throw new Exception($"server and log navigation alignment or order: {servers} / {devices} / {logs}");
        if (devices != settings || settings != about) throw new Exception($"navigation columns differ: {devices} / {settings} / {about}");
        Console.WriteLine($"PASS aligned navigation at {window.ActualWidth}x{window.ActualHeight} icon/label X={devices}");
    }

    private static void CheckLogAlignment(DataGrid grid)
    {
        for (int i = 0; i < grid.Items.Count; i++)
        {
            if (grid.ItemContainerGenerator.ContainerFromIndex(i) is not DataGridRow row) continue;
            var text = grid.Columns[0].GetCellContent(row);
            if (ItemsControl.ContainerFromElement(null, text) is not DataGridCell cell ||
                Math.Abs(cell.TranslatePoint(new Point(), row).X) > 0.5)
                throw new Exception($"Log row {i} has a gutter before the timestamp");
        }
    }

    private static void CheckLogScroll(DataGrid grid)
    {
        if (grid.RowHeaderWidth != 0 || grid.CanUserResizeRows)
            throw new Exception("Recycled log rows can show a row header or resize grip");
        grid.UpdateLayout();
        foreach (int index in new[] { grid.Items.Count - 1, grid.Items.Count / 2, 0, grid.Items.Count - 2 })
        {
            grid.SelectedIndex = index;
            grid.ScrollIntoView(grid.SelectedItem);
            grid.UpdateLayout();
            if (grid.ItemContainerGenerator.ContainerFromIndex(index) is not DataGridRow { IsSelected: true })
                throw new Exception($"Selected log row {index} was not displayed");
            CheckLogAlignment(grid);
        }
        Console.WriteLine($"PASS {Ui.Choice} aligned timestamps after scrolling through {grid.Items.Count} log rows");
    }

    private static void CheckScale(MainWindow window, FrameworkElement content)
    {
        var page = (FrameworkElement)window.Content;
        window.Content = null;
        window.UpdateLayout();
        var surface = new Border { Child = page };
        try
        {
            foreach (double scale in new[] { 1.0, 1.25, 1.5 })
            foreach (var size in new[] { new Size(1004, 630), new Size(784, 500) })
            {
                surface.Width = size.Width; surface.Height = size.Height;
                VisualTreeHelper.SetRootDpi(surface, new DpiScale(scale, scale));
                surface.Measure(size);
                surface.Arrange(new Rect(size));
                surface.UpdateLayout();
                var pos = content.TranslatePoint(new Point(content.ActualWidth, content.ActualHeight), surface);
                if (VisualTreeHelper.GetDpi(content).DpiScaleX != scale || content.ActualWidth < 300 ||
                    pos.X > size.Width + 1 || window.AboutNav.TranslatePoint(new Point(), surface).Y >=
                    window.UpdateButton.TranslatePoint(new Point(), surface).Y)
                    throw new Exception($"DPI {scale} {content.Name} {size} {pos}");
                if (content == window.Cards && (int)window.Cards.Tag != (size.Width > 900 ? 2 : 1))
                    throw new Exception("column count");
                if (content == window.LogGrid) CheckLogAlignment(window.LogGrid);
                var image = new RenderTargetBitmap((int)(size.Width * scale), (int)(size.Height * scale),
                    96 * scale, 96 * scale, PixelFormats.Pbgra32);
                image.Render(surface);
            }
            Console.WriteLine($"PASS {content.Name} normal and minimum layout at 100%, 125% and 150%");
        }
        finally
        {
            VisualTreeHelper.SetRootDpi(surface, VisualTreeHelper.GetDpi(window));
            surface.Child = null;
            window.Content = page;
            window.UpdateLayout();
        }
    }
    private static void CheckTrayScale(Snapshot view)
    {
        var panel = new TrayPanel();
        var content = (FrameworkElement)panel.Content;
        panel.Content = null;
        var surface = new Border { Child = content, Width = panel.Width, UseLayoutRounding = true };
        TextBlock.SetFontFamily(surface, panel.FontFamily);
        TextBlock.SetFontSize(surface, panel.FontSize);
        try
        {
            foreach (double scale in new[] { 1.0, 1.25, 1.5 })
            foreach (var snapshot in new[] { view, view with { Owner = false, Directory = "主控暂不可达，等待主控上线" },
                view with { Devices = view.Devices.Select(d => d.Self ? d with { Usage = DesktopUsage.Both } : d).ToArray() } })
            {
                var status = TrayStatus.From(snapshot);
                content.DataContext = status;
                panel.UpdateStatus(status);
                VisualTreeHelper.SetRootDpi(surface, new DpiScale(scale, scale));
                surface.Measure(new Size(panel.Width, double.PositiveInfinity));
                surface.Arrange(new Rect(surface.DesiredSize));
                surface.UpdateLayout();
                var right = panel.OnlineCount.TranslatePoint(new Point(panel.OnlineCount.ActualWidth, 0), surface).X;
                var shareLeft = panel.DesktopShare.TranslatePoint(new Point(), surface).X;
                var nameRight = panel.ServerName.TranslatePoint(new Point(panel.ServerName.ActualWidth, 0), surface).X;
                if (panel.ServerName.Text != view.Alias || panel.ServerName.ActualWidth < 150 ||
                    panel.DesktopShare.Text != status.Sharing || panel.DesktopShare.ActualHeight > 22 ||
                    panel.ServerName.ActualWidth + panel.DesktopShare.ActualWidth < 245 ||
                    (status.Sharing.Length > 0 && (shareLeft < nameRight || shareLeft + panel.DesktopShare.ActualWidth > panel.Width - 15)) ||
                    panel.DeviceName.ActualWidth < 35 || panel.Role.ActualWidth < 25 ||
                    panel.Connection.ActualHeight > 25 || right > panel.Width - 15 ||
                    panel.DesktopActivity.Visibility != (status.Usage.Length == 0 ? Visibility.Collapsed : Visibility.Visible) ||
                    panel.DesktopActivity.Text != status.Usage || panel.DesktopActivity.ActualHeight > 25 ||
                    panel.Reason.Visibility != (status.Detail.Length == 0 ? Visibility.Collapsed : Visibility.Visible))
                    throw new Exception($"tray layout {scale} {status.Label} {right}");
            }
            Console.WriteLine($"PASS {Ui.Choice} online and unavailable tray at 100%, 125% and 150%");
        }
        finally { panel.CloseForExit(); }
    }

    internal static int Run(string workspace, string root, bool clearData)
    {
        AppContext.SetSwitch("Switch.System.Windows.Media.ShouldRenderEvenWhenNoDisplayDevicesAreAvailable", true);
        Directory.CreateDirectory(root);
        using var testPort = new TcpListener(IPAddress.Loopback, 0); testPort.Start(); int port = ((IPEndPoint)testPort.LocalEndpoint).Port; testPort.Stop();
        using var desktop = new TcpListener(IPAddress.Loopback, 0); desktop.Start();
        int desktopPort = ((IPEndPoint)desktop.LocalEndpoint).Port;
        string path = Path.Combine(root, "server.toml");
        File.WriteAllText(path, $"bindAddr=\"127.0.0.1\"\nbindPort={port}\nauth.token=\"synthetic-ui-credential\"\n");
        var start = new ProcessStartInfo(Path.Combine(workspace, "frp", "frps.exe")) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("-c"); start.ArgumentList.Add(path);
        using var frps = Process.Start(start)!; frps.BeginOutputReadLine(); frps.BeginErrorReadLine();
        Exception? failure = null;
        string testStartupKey = @"Software\FRPDeskLink-Checks-" + Guid.NewGuid().ToString("N");
        var thread = new Thread(() =>
        {
            RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            string frpc = Path.Combine(workspace, "frp", "frpc.exe");
            var scheduler = new TestBootTask();
            using var catalog = new System.Net.Http.HttpClient(new Checks.ComponentServer(Checks.Dist(workspace)));
            using var index = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Checks.Dist(workspace), "latest.json")));
            var offered = Version.Parse(index.RootElement.GetProperty("version").GetString()!);
            using var offline = new System.Net.Http.HttpClient(new Checks.ComponentServer(Checks.Dist(workspace), true));
            var feed = new UpdateFeed(catalog);
            int assists = 0;
            var runtime = new DesktopRuntime(Path.Combine(root, "UI"), frpc, testStartupKey, scheduler, fetcher: (query, ct) =>
            {
                Interlocked.Increment(ref assists);
                return feed.FetchForPeer(query, ct);
            });
            var peerRuntime = new DesktopRuntime(Path.Combine(root, "peer"), frpc, testStartupKey);
            var remote = peerRuntime.Agent;
            Agent? secondPeer = null;
            var window = new MainWindow(runtime, feed) { UpdateBaseline = clearData ? UpdateFeed.Current : Checks.BridgeVersion, ShowActivated = false };
            async Task Until(Func<bool> ok, string step)
            {
                for (int i = 0; i < 150; i++) { if (ok()) { Console.WriteLine("PASS " + step); return; } await Task.Delay(200); }
                throw new Exception(step);
            }
            void Click(string name)
            {
                var button = (Button)window.FindName(name);
                if (!button.IsEnabled) throw new Exception(name + " disabled");
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
            }
            void Release(string id)
            {
                var item = window.RemovedList.Items.OfType<RemovedDevice>().Single(x => x.Id == id);
                window.RemovedList.ScrollIntoView(item);
                window.UpdateLayout();
                var cell = (ContentPresenter)window.RemovedAction.GetCellContent(item);
                var button = (Button)cell.ContentTemplate.FindName("ReleaseDevice", cell);
                if (!button.IsVisible || button.Content as string != "解除") throw new Exception("missing row release button");
                ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
            }
            void Capture(string name, Window? view = null)
            {
                var target = view ?? window;
                target.UpdateLayout(); var dpi = VisualTreeHelper.GetDpi(target);
                var client = target is MainWindow ? (FrameworkElement)target.Content : target;
                var render = new RenderTargetBitmap((int)Math.Round(client.ActualWidth * dpi.DpiScaleX), (int)Math.Round(client.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
                render.Render(target);
                var pixels = new byte[render.PixelWidth * render.PixelHeight * 4];
                render.CopyPixels(pixels, render.PixelWidth * 4, 0);
                if (pixels.All(value => value == 0)) throw new Exception("empty WPF capture: " + name);
                var png = new PngBitmapEncoder(); png.Frames.Add(BitmapFrame.Create(render));
                using var output = File.Create(Path.Combine(root, name + ".png")); png.Save(output);
                Console.WriteLine($"window {name} {target.ActualWidth}x{target.ActualHeight} scale {dpi.DpiScaleX:F2}");
            }
            window.Loaded += async (_, _) =>
            {
                try
                {
                    if (!clearData) await CheckAbout(root);
                    window.Start();
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    await Until(() => window.UpdateButton.IsVisible && window.UpdateButton.IsEnabled &&
                        window.UpdateTitle.Text == (clearData ? $"v{UpdateFeed.Current}" : $"新版本 {offered}"), "lower-left update link in the main window");
                    async Task Pick(LanguageChoice choice)
                    {
                        window.LanguagePicker.SelectedIndex = (int)choice;
                        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                        if (Ui.Choice != choice || window.SettingsTitle.Text != Ui.L("Settings") ||
                            window.Devices.Columns[1].Header as string != Ui.L("Status") || window.TrayPanel.Title != Ui.L("TrayTitle"))
                            throw new Exception($"incomplete localization: {window.SettingsTitle.Text} / {window.Devices.Columns[1].Header} / {window.TrayPanel.Title}");
                    }
                    await Pick(LanguageChoice.English);
                    if (window.UpdateTitle.Text != (clearData ? $"v{UpdateFeed.Current}" : $"New version {offered}") ||
                        window.UpdateCaption.Text != (clearData ? "Check for updates" : "Update & restart"))
                        throw new Exception("update language did not change");
                    if (!window.ServersPage.IsVisible || runtime.Agent.View().Server != null ||
                        window.TrayPanel.Connection.Text != "No servers configured" || window.TrayPanel.Peers.Visibility != Visibility.Collapsed ||
                        window.FromDate.Language.IetfLanguageTag != "en-us" || window.Network.Text != window.TrayPanel.Connection.Text)
                        throw new Exception("initial empty catalog or calendar language");
                    Click("SettingsNav");
                    await Until(() => window.SettingsPage.IsVisible, "open global settings");
                    if (!clearData)
                    {
                        window.OfferHelp(() => Ui.L("UpdateTimeout"));
                        await Pick(LanguageChoice.Chinese);
                        if (!window.AssistPanel.IsVisible || window.AssistDetail.Text != Ui.L("FullHint") ||
                            !window.Notice.Text.Contains(Ui.L("UpdateTimeout")) || assists != 0)
                            throw new Exception("full ZIP offer lost during language switch");
                        await Pick(LanguageChoice.English);
                        if (!window.AssistPanel.IsVisible || window.RequestAssist.Content as string != Ui.L("FullButton") ||
                            !window.Notice.Text.Contains(Ui.L("AssistMissing"))) throw new Exception("missing localized fallback");
                        Click("CancelAssist");
                        await Until(() => !window.AssistPanel.IsVisible && assists == 0, "full ZIP offer follows language and requires consent");
                    }
                    window.Days.Text = "100";
                    Click("Apply");
                    await Until(() => window.Notice.Text.Contains("99"), "retention above 99 rejected");
                    window.Days.Text = "30";
                    if (!clearData) CheckScale(window, window.SettingsPage);
                    Capture("settings-en");
                    Click("AboutNav");
                    await Until(() => window.AboutPage.IsVisible && window.AboutPage.Title.Text == "About" &&
                        window.AboutNav.Background == Brushes.LightBlue && !window.SettingsPage.IsVisible &&
                        !window.DevicesPage.IsVisible && window.UpdateTitle.Text == (clearData ? $"v{UpdateFeed.Current}" : $"New version {offered}"),
                        "English About keeps the existing update offer");
                    CheckNavigation(window);
                    Click("SettingsNav");
                    await Until(() => window.SettingsPage.IsVisible && !window.AboutPage.IsVisible, "return from About");
                    if (window.Days.Text != "30" || runtime.Agent.View().Server != null) throw new Exception("About changed settings");
                    await Pick(LanguageChoice.System); await Pick(LanguageChoice.Chinese);
                    if (window.Auto.IsChecked != false || !window.AutoHelp.Text.Contains("无需登录")) throw new Exception("boot option default");
                    if (clearData)
                    {
                        ((IToggleProvider)new CheckBoxAutomationPeer(window.Auto).GetPattern(PatternInterface.Toggle)).Toggle();
                        await Until(() => window.Auto.IsChecked == true && window.AutoHelp.Text.Contains("开机任务"), "opt in via boot checkbox");
                        Capture("boot-option");
                        Click("Apply");
                        await Until(() => scheduler.Enabled && window.Shell.IsEnabled, "boot checkbox applied");
                    }
                    Click("ServersNav");
                    await Until(() => window.ServersPage.IsVisible, "return to server cards");
                    Click("AddCard");
                    await Until(() => window.ServerOverlay.IsVisible, "open connection dialog");
                    window.ServerPort.Text = "invalid";
                    if (window.Mux.Content as string != "TCP 多路复用" || window.Heart.Content as string != "心跳")
                        throw new Exception("untranslated advanced settings");
                    Click("SaveProfile");
                    await Until(() => window.DialogNote.Text.Contains("整数"), "Chinese port validation");
                    await Pick(LanguageChoice.English);
                    Click("SaveProfile");
                    await Until(() => window.DialogNote.Text.Contains("whole number"), "English port validation");
                    if (window.Mux.Content as string != "TCP multiplexing" || window.Heart.Content as string != "Heartbeats")
                        throw new Exception("advanced settings did not follow language");
                    window.ServerName.Text = "Home";
                    ((TextBox)window.FindName("Host")).Text = "127.0.0.1"; ((TextBox)window.FindName("ServerPort")).Text = port.ToString();
                    ((PasswordBox)window.FindName("Token")).Password = "synthetic-ui-credential";
                    ((TextBox)window.FindName("MachineName")).Text = "WORK-A"; ((TextBox)window.FindName("StartPort")).Text = "7510";
                    await Pick(LanguageChoice.Chinese);
                    Capture("connection");
                    Click("ProbeDraft");
                    await Until(() => window.DialogNote.Text.Contains("认证成功"), "temporary login without registration");
                    window.ManagerTabs.SelectedIndex = 1;
                    await Until(() => window.MakeOwner.IsVisible, "new local profile can designate a controller");
                    if (!window.MakeOwner.IsVisible || window.MakeOwner.IsChecked == true) throw new Exception("initial role must be client");
                    window.Target.Text = desktopPort.ToString();
                    window.Publish.IsChecked = true;
                    window.MakeOwner.IsChecked = true;
                    Capture("local");
                    Click("SaveProfile");
                    await Until(() => window.Cards.Items.Count == 1 && !window.ServerOverlay.IsVisible, "save inactive server");
                    var server = new ServerOptions("127.0.0.1", port, "synthetic-ui-credential");
                    async Task<Guid> AddProfile(IAgent host, string name, Settings cfg)
                    {
                        var token = Guid.NewGuid();
                        await host.Execute(new("probe", Server: server, ProbeId: token));
                        var result = await host.Execute(new("save-profile", Alias: name, Settings: cfg, Server: server, ProbeId: token));
                        if (!result.Ok) throw new Exception(result.Message);
                        return result.ProfileId;
                    }
                    var lab = await AddProfile(runtime.Agent, "Office", new("LAB"));
                    var home = runtime.Agent.View().Profiles.Single(x => x.Alias == "Home").Id;
                    await Until(() => window.Cards.Items.Count == 2, "two independent cards");
                    // Seed more than one encrypted page before activating the test server.
                    if (!clearData)
                    {
                        var profile = new Storage(runtime.DataDirectory).LoadCatalog().Find(home)!;
                        await using var history = new LogService(runtime.DataDirectory, 30);
                        for (int i = 0; i < 180; i++)
                            history.Record(profile, i % 5 == 0 ? EventCode.DesktopFailed : EventCode.PeerOnline,
                                i % 5 == 0 ? Severity.Error : Severity.Info, i.ToString("X8"));
                    }
                    static IEnumerable<Button> Buttons(DependencyObject parent)
                    {
                        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
                        {
                            var child = VisualTreeHelper.GetChild(parent, i);
                            if (child is Button b) yield return b;
                            else foreach (var nested in Buttons(child)) yield return nested;
                        }
                    }
                    window.UpdateLayout();
                    var toggle = Buttons(window.Cards).First(x => x.Content as string == Ui.L("Activate"));
                    toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await Until(() => runtime.Agent.View().ActiveId == home && window.Shell.IsEnabled, "activate after login");
                    Capture("servers");
                    if (!clearData) CheckScale(window, window.Cards);
                    Click("LogsNav");
                    await Until(() => window.LogGrid.Items.Count > (clearData ? 1 : 180) && window.LogsPage.IsVisible, "active server logs");
                    if (!clearData) CheckLogScroll(window.LogGrid);
                    Capture("logs");
                    if (!clearData) CheckScale(window, window.LogGrid);
                    window.LogServer.SelectedIndex = 2;
                    await Until(() => window.LogGrid.Items.Count > 0 && window.LogGrid.Items.Count < 3, "inactive server history");
                    window.Levels.SelectedIndex = 4;
                    if (window.LogGrid.Items.Count != 0) throw new Exception("level filter");
                    window.Levels.SelectedIndex = 0; window.SearchLogs.Text = "unknown-text";
                    if (window.LogGrid.Items.Count != 0) throw new Exception("search filter");
                    window.SearchLogs.Clear();
                    window.Periods.SelectedIndex = 4;
                    window.FromDate.SelectedDate = DateTime.Today.AddDays(1);
                    if (!window.LogCount.Text.Contains("日期")) throw new Exception("date range validation");
                    window.LogServer.SelectedIndex = 0; window.Periods.SelectedIndex = 0;
                    Click("DevicesNav");
                    await Until(() => runtime.Agent.View().Owner && window.DevicesPage.IsVisible && window.Devices.Items.OfType<DeviceRow>().Any(r => r.Role == "本机 · 主控"), "explicit WPF designation creates the registrar");
                    var peerId = await AddProfile(remote, "Home", new("OFFICE-B", 7511, desktopPort, true));
                    var proof = Guid.NewGuid();
                    await remote.Execute(new("probe", ProfileId: peerId, ProbeId: proof));
                    var configured = await remote.Execute(new("activate", ProfileId: peerId, ProbeId: proof, ExpectedActive: Guid.Empty));
                    if (!configured.Ok) throw new Exception(configured.Message);
                    await Until(() => window.Devices.Items.OfType<DeviceRow>().Count(x => x.Live && x.Desktop == "已发布") == 2, "two published rows in the real WPF list");
                    CheckNavigation(window);
                    if (clearData)
                    {
                        window.Devices.SelectedIndex = 1;
                        Capture("devices-zh-CN");
                        await Pick(LanguageChoice.English);
                        Click("DevicesNav");
                        await Until(() => window.Notice.Text == "", "localized daily device view");
                        Capture("devices-english");
                        await Pick(LanguageChoice.Chinese);
                        window.Devices.SelectedIndex = 0;
                    }
                    Capture("devices-normal"); window.Width = window.MinWidth; window.Height = window.MinHeight; await Task.Delay(350); Capture("devices-minimum");
                    CheckNavigation(window);
                    int pid = Checks.FrpcPid(((ProfileManager)runtime.Agent).Running!);
                    Click("SettingsNav");
                    await Until(() => window.SettingsPage.IsVisible, "settings after registration");
                    await Pick(LanguageChoice.English);
                    Capture("settings-minimum-en");
                    Click("ServersNav");
                    await Until(() => window.ServersPage.IsVisible && (int)window.Cards.Tag == 1, "single column at minimum width");
                    Capture("servers-minimum-en");
                    Click("LogsNav");
                    await Until(() => window.LogsPage.IsVisible && window.LogGrid.Items.Count > (clearData ? 1 : 180), "logs in English");
                    if (!clearData) CheckLogScroll(window.LogGrid);
                    Capture("logs-minimum-en");
                    if (!clearData) CheckScale(window, window.LogGrid);
                    Click("DevicesNav");
                    await Until(() => window.DevicesPage.IsVisible && window.Network.Text == "Home · FRP connected" &&
                        window.SyncState.Text == "Home · This PC is the controller" && window.Devices.Items.OfType<DeviceRow>().Any(x =>
                            x.Role == "This PC · Controller" && x.Connection == "Online · Shared"), "live English device list and controller status");
                    window.Devices.SelectedIndex = 1;
                    Capture("devices-en");
                    window.Devices.SelectedIndex = 0;
                    Click("ManageActive");
                    await Until(() => window.AdminTab.IsVisible && window.AdminTab.IsSelected && window.ServerOverlay.IsEnabled, "open device administration");
                    window.EditPort.Text = "8000";
                    if (window.SavePort.IsEnabled || !window.PortHint.Text.Contains("7001") ||
                        !window.PortHint.Text.Contains("FRPLINK")) throw new Exception("English STCP range warning");
                    window.EditPort.Text = "7511";
                    if (!window.PortHint.Text.Contains("OFFICE-B already uses port 7511") || window.SavePort.IsEnabled || Checks.FrpcPid(((ProfileManager)runtime.Agent).Running!) != pid)
                        throw new Exception("language interfered with connection or conflict handling");
                    Capture("admin-en");
                    if (!clearData) CheckScale(window, window.ManagedDevices);
                    Click("CloseProfile");
                    await Until(() => window.Shell.IsEnabled, "return from administration");
                    Click("SettingsNav");
                    await Until(() => window.SettingsPage.IsVisible, "switch back without restarting");
                    await Pick(LanguageChoice.Chinese);
                    Click("DevicesNav");
                    await Until(() => window.DevicesPage.IsVisible && window.Network.Text == "Home · FRP 已连接", "Chinese labels restored");
                    Click("ManageActive");
                    await Until(() => window.AdminTab.IsVisible && window.AdminTab.IsSelected && window.ServerOverlay.IsEnabled, "Chinese device administration");
                    window.Devices.SelectedIndex = 0; window.EditPort.Text = "7511";
                    if (window.SavePort.IsEnabled || !window.PortHint.Text.Contains("OFFICE-B")) throw new Exception("conflict UI");
                    window.EditPort.Text = "7515"; Click("SavePort"); await Until(() => runtime.Agent.View().Devices[0].Port == 7515, "change advertised port in WPF");
                    var peerWindow = new MainWindow(peerRuntime, new UpdateFeed(offline)) { UpdateBaseline = Checks.BridgeVersion, ShowActivated = false, Width = window.MinWidth, Height = window.MinHeight };
                    peerWindow.Show(); peerWindow.Start();
                    await Until(() => window.IsEnabled && peerWindow.Devices.Items.Count == 2, "peer window has the live roster");
                    await Until(() => peerWindow.Devices.Items.OfType<DeviceRow>().Any(x => x.IsOwner && x.Role == "主控" && x.Id == runtime.Agent.Id) &&
                        peerWindow.DevicesPage.IsVisible, "ordinary client sees owner badge");
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    CheckNavigation(peerWindow);
                    peerWindow.Devices.SelectedIndex = 1;
                    await Until(() => peerWindow.Devices.Items.OfType<DeviceRow>().Count(x => x.Live && x.Desktop == "已发布") == 2 &&
                        peerWindow.DeviceAddress.Text.Contains("127.0.0.1:7515"), "ordinary client displays the published owner address");
                    Capture("client-list", peerWindow);
                    using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                    {
                        var check = ((ProfileManager)remote).Running!.TestDesktop(runtime.Agent.Id);
                        using var socket = await desktop.AcceptTcpClientAsync(limit.Token);
                        var stream = socket.GetStream();
                        await stream.ReadExactlyAsync(new byte[19], limit.Token);
                        if (runtime.Agent.View().Connections.Length != 0 || runtime.Agent.View().Devices.Any(d => d.Usage != DesktopUsage.None))
                            throw new Exception("preflight counted as desktop use");
                        await stream.WriteAsync(new byte[] { 3, 0, 0, 11, 6, 0xD0, 0, 0, 0, 0, 0 }, limit.Token);
                        if (!(await check).Ok) throw new Exception("RDP preflight failed");
                        Console.WriteLine("PASS RDP preflight never reports a desktop session");
                    }
                    using (var client = new TcpClient())
                    {
                        await client.ConnectAsync(IPAddress.Loopback, 7515);
                        await Until(() => peerWindow.DeviceTitle.Text.Contains("桌面正被使用") &&
                            peerWindow.TrayPanel.DesktopActivity.Text == "正在远程连接" &&
                            window.TrayPanel.DesktopActivity.Text == "桌面正被使用",
                            "active desktop directions in the device details and both trays");
                        Capture("desktop-usage", peerWindow);
                        CheckScale(peerWindow, peerWindow.Devices);
                    }
                    await Until(() => peerWindow.TrayPanel.DesktopActivity.Visibility == Visibility.Collapsed &&
                        window.TrayPanel.DesktopActivity.Visibility == Visibility.Collapsed &&
                        peerWindow.Devices.Items.OfType<DeviceRow>().All(r => r.UsageText == ""),
                        "desktop use clears on both ends after hangup");
                    void Press(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
                    await Until(() => peerWindow.UpdateButton.IsEnabled && remote.View().Devices.Any(d => d.CanAssist), "manual update check is ready");
                    int peerPid = Checks.FrpcPid(((ProfileManager)remote).Running!);
                    Press(peerWindow.AboutNav);
                    await Until(() => peerWindow.AboutPage.IsVisible && peerWindow.AboutPage.Title.Text == "关于" &&
                        peerWindow.AboutPage.VersionLabel.Text == peerWindow.UpdateTitle.Text &&
                        peerWindow.AboutPage.ClientLabel.Text.Contains(remote.View().Frpc!.Selected.Version.ToString()) &&
                        peerWindow.AboutPage.ClientLabel.Text.Contains("运行中") &&
                        peerWindow.AboutPage.RuntimeLabel.Text == Environment.Version.ToString(3), "About shows the actual runtime and active component");
                    Capture("about-minimum", peerWindow);
                    peerWindow.Width = 1020; peerWindow.Height = 670;
                    await Task.Delay(300);
                    var about = peerWindow.AboutPage;
                    if (about.Scroll.ScrollableHeight > 0 || about.Copyright.Text != "© 2026 liu pin")
                        throw new Exception("About page clipped or missing credit");
                    Capture("about", peerWindow);
                    peerWindow.LanguagePicker.SelectedIndex = (int)LanguageChoice.English;
                    await Until(() => about.Title.Text == "About" && peerWindow.Network.Text == "Home · FRP connected", "live About localization");
                    Press(peerWindow.SettingsNav);
                    await Until(() => peerWindow.SettingsPage.IsVisible && peerWindow.ImportFrp.IsEnabled &&
                        !peerWindow.ResetFrp.IsEnabled && peerWindow.FrpHealth.Text == "Running" &&
                        peerWindow.FrpSelectedVersion.Text == peerWindow.FrpBundledVersion.Text, "English component settings from About");
                    Press(peerWindow.AboutNav);
                    await Until(() => about.IsVisible && peerWindow.Notice.Text == "", "English About from settings");
                    CheckNavigation(peerWindow);
                    Capture("about-en", peerWindow);
                    peerWindow.LanguagePicker.SelectedIndex = (int)LanguageChoice.Chinese;
                    peerWindow.Width = window.MinWidth; peerWindow.Height = window.MinHeight;
                    Press(peerWindow.DevicesNav);
                    await Until(() => peerWindow.DevicesPage.IsVisible && peerWindow.Network.Text == "Home · FRP 已连接" &&
                        Checks.FrpcPid(((ProfileManager)remote).Running!) == peerPid, "About keeps frpc connected");
                    if (assists != 0 || peerWindow.AssistPanel.IsVisible) throw new Exception("automatic check requested help");
                    Press(peerWindow.UpdateButton);
                    await Until(() => peerWindow.AssistPanel.IsVisible && assists == 0, "failed check offers automatic assistance without contacting a peer");
                    Capture("check-help", peerWindow);
                    peerWindow.LanguagePicker.SelectedIndex = (int)LanguageChoice.English;
                    await Until(() => peerWindow.AssistPanel.IsVisible && peerWindow.AssistPrompt.Text == Ui.L("AssistCheck") &&
                        peerWindow.Notice.Text == Ui.L("UpdateLookupFailed") && assists == 0, "pending check follows language without contacting a helper");
                    peerWindow.LanguagePicker.SelectedIndex = (int)LanguageChoice.Chinese;
                    Press(peerWindow.AboutNav);
                    await Until(() => peerWindow.AboutPage.IsVisible && peerWindow.AssistPanel.IsVisible && assists == 0,
                        "navigation preserves the pending group update question");
                    Press(peerWindow.DevicesNav);
                    await Until(() => peerWindow.DevicesPage.IsVisible && peerWindow.AssistPanel.IsVisible, "group prompt survives returning");
                    Press(peerWindow.CancelAssist);
                    await Until(() => !peerWindow.AssistPanel.IsVisible && assists == 0, "declining makes no helper request");
                    Press(peerWindow.UpdateButton);
                    await Until(() => peerWindow.AssistPanel.IsVisible, "retry still starts locally");
                    Press(peerWindow.RequestAssist);
                    await Until(() => peerWindow.UpdateTitle.Text == $"新版本 {offered}" && assists == 1 &&
                        !peerWindow.AssistPanel.IsVisible, "consent to check fetches only a catalog from the chosen controller");
                    peerWindow.OfferHelp(() => $"GitHub  {Ui.L("UpdateTimeout")} · GitHub API  {Ui.L("UpdateTimeout")} · Gitee  {Ui.L("UpdateLogin")}");
                    Capture("update-help", peerWindow);
                    peerWindow.LanguagePicker.SelectedIndex = (int)LanguageChoice.English;
                    await Until(() => peerWindow.Network.Text == "Home · FRP connected" &&
                        peerWindow.UpdateTitle.Text == Ui.L("NewVersion", offered), "peer update page uses English");
                    if (!peerWindow.AssistPanel.IsVisible || !peerWindow.Notice.Text.Contains(Ui.L("UpdateLogin")) ||
                        peerWindow.AssistPrompt.Text != Ui.L("AssistUpdate", offered) ||
                        peerWindow.RequestAssist.Content as string != Ui.L("AssistUpdateButton") || assists != 1)
                        throw new Exception("pending download must be translated without sending a request");
                    Capture("update-help-en", peerWindow);
                    Press(peerWindow.CancelAssist);
                    await Until(() => !peerWindow.AssistPanel.IsVisible && assists == 1, "download requires separate consent");
                    peerWindow.LanguagePicker.SelectedIndex = (int)LanguageChoice.Chinese;
                    await Until(() => peerWindow.Network.Text == "Home · FRP 已连接", "peer update page restores Chinese");
                    peerWindow.Devices.SelectedIndex = 0;
                    window.ManagedDevices.SelectedIndex = 1;
                    if (window.PortLabel.Text != "对外访问端口" || window.LocalMappingOnly.IsChecked == true) throw new Exception("wrong registrar edit mode");
                    window.EditPort.Text = "7515";
                    if (window.SavePort.IsEnabled || !window.PortHint.Text.Contains("WORK-A")) throw new Exception("registrar collision UI");
                    window.EditPort.Text = "7518"; Click("SavePort");
                    await Until(() => peerWindow.Devices.Items.OfType<DeviceRow>().Any(row => row.Self && row.Advertised == "7518"
                        && row.Address == "127.0.0.1:7518") && remote.View().Devices[0].Port == 7518 &&
                        window.PortHint.Text.Contains("已确认使用端口 7518"), "both WPF lists show the target's confirmed assignment");
                    Capture("peer-port-confirmed");
                    ((IToggleProvider)new CheckBoxAutomationPeer(window.LocalMappingOnly).GetPattern(PatternInterface.Toggle)).Toggle();
                    await Until(() => window.PortLabel.Text == "本地映射端口", "registrar can explicitly select local-only mapping");
                    window.EditPort.Text = "7519"; Click("SavePort");
                    await Until(() => window.Devices.Items.OfType<DeviceRow>().Any(row => row.Id == remote.Id && row.LocalPort == 7519 && row.Port == 7518)
                        && remote.View().Devices[0].Port == 7518, "local-only mapping preserves target port");
                    peerWindow.Hide();
                    if (!(await runtime.Agent.Execute(new("remove", remote.Id, ProfileId: home))).Ok) throw new Exception("fixture removal failed");
                    await Until(() => remote.View().Removed && window.RemovedList.Items.Count == 1, "removed device visible on registrar");
                    secondPeer = new Agent(Path.Combine(root, "second-peer"), frpc, IPAddress.Parse("127.0.0.3"));
                    var second = await secondPeer.Execute(new("settings", Settings: new("OFFICE-C", 7530), Server: new("127.0.0.1", port, "synthetic-ui-credential")));
                    if (!second.Ok) throw new Exception(second.Message);
                    await Until(() => runtime.Agent.View().Devices.Any(x => x.Id == secondPeer.Id), "second peer registered");
                    if (!(await runtime.Agent.Execute(new("remove", secondPeer.Id, ProfileId: home))).Ok) throw new Exception("second fixture removal failed");
                    await Until(() => window.RemovedList.Items.Count == 2 && secondPeer.View().Removed, "two blocked peers listed");
                    window.UpdateLayout();
                    if (window.SaveProfile.TranslatePoint(new Point(0, window.SaveProfile.ActualHeight), window.ServerOverlay).Y > window.ServerOverlay.ActualHeight)
                        throw new Exception("save button clipped");
                    window.RemovedSection.IsExpanded = true;
                    window.RemovedList.BringIntoView();
                    await Task.Delay(200); Capture("allow-device");
                    await Pick(LanguageChoice.English);
                    if (!window.RemovedHelp.Text.Contains("Removed devices (2)") || window.RemovedAction.Header as string != "Action")
                        throw new Exception("removed table localization");
                    Capture("allow-device-en");
                    await Pick(LanguageChoice.Chinese);
                    // Invoke a different row than the one selected in the table.
                    window.RemovedList.SelectedItem = window.RemovedList.Items.OfType<RemovedDevice>().Single(x => x.Id == secondPeer.Id);
                    Release(remote.Id);
                    await Until(() => !remote.View().Removed && secondPeer.View().Removed && window.RemovedList.Items.Count == 1 &&
                        ((RemovedDevice)window.RemovedList.Items[0]).Id == secondPeer.Id, "release button applies only to its own row");
                    Release(secondPeer.Id);
                    await Until(() => !secondPeer.View().Removed && window.RemovedList.Items.Count == 0 &&
                        !window.RemovedList.IsVisible && runtime.Agent.View().Devices.Count(x => x.Live) == 3, "remaining row releases independently and shows empty state");
                    Click("CloseProfile");
                    await Until(() => window.Shell.IsEnabled, "leave server management");
                    Click("DevicesNav");
                    var tray = (Forms.NotifyIcon)typeof(MainWindow).GetField("tray", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;
                    var panel = window.TrayPanel;
                    void TrayClick(Forms.MouseButtons button) => typeof(Forms.NotifyIcon).GetMethod("OnMouseClick", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .Invoke(tray, [new Forms.MouseEventArgs(button, 1, 0, 0, 0)]);
                    void PanelButton(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
                    window.WindowState = WindowState.Minimized;
                    await Until(() => !window.IsVisible && tray.Visible && runtime.Agent.View().Network == "FRP 已连接", "minimize keeps FRP and tray alive");
                    TrayClick(Forms.MouseButtons.Right);
                    await Until(() => panel.Summary.IsVisible && panel.Connection.Text == "已连接" && panel.OnlineCount.Text == "2 台", "notification click opens live two-peer status panel");
                    var work = Forms.Screen.PrimaryScreen!.WorkingArea;
                    panel.ShowAt(new System.Drawing.Point(work.Left + work.Width / 2, work.Bottom));
                    void CheckTrayEdge()
                    {
                        panel.UpdateLayout();
                        var edge = panel.PointToScreen(new Point(0, panel.ActualHeight));
                        if (Math.Abs(edge.Y - work.Bottom) > 2 || panel.ActualWidth > 301 || panel.OpenSettings.ActualWidth < 34)
                            throw new Exception($"tray placement or sizing: {edge} work={work} width={panel.ActualWidth}");
                    }
                    void PreviewControllerLoss(string name)
                    {
                        var original = runtime.Agent.View();
                        var client = original with
                        {
                            Settings = new("WORK-B"), Owner = false, Directory = "主控暂不可达，等待主控上线",
                            Devices = original.Devices.Select(d => d with { Live = d.Self }).ToArray()
                        };
                        panel.UpdateStatus(TrayStatus.From(client));
                        CheckTrayEdge();
                        if (!panel.Reason.IsVisible || panel.Connection.Text != Ui.L("TrayControllerLost") ||
                            panel.OnlineCount.Text != Ui.L("Unknown") || panel.Reason.Text != Ui.L("TrayRetry"))
                            throw new Exception("registered client lost its controller");
                        Capture(name, panel);
                        panel.UpdateStatus(TrayStatus.From(original));
                        CheckTrayEdge();
                    }
                    CheckTrayEdge();
                    if (panel.ActualHeight > 195 || panel.ServerName.Text != "Home" || panel.DeviceName.Text != "WORK-A" ||
                        !panel.DesktopShare.IsVisible || !tray.Text.Contains(panel.DesktopShare.Text) ||
                        !tray.Text.Contains("Home\nWORK-A · 主控") || !tray.Text.EndsWith("2 台") ||
                        !tray.Text.StartsWith("FRPDeskLink · 已连接"))
                        throw new Exception("compact status and hover text");
                    using (var image = tray.Icon!.ToBitmap())
                    {
                        var dot = image.GetPixel(image.Width * 3 / 4, image.Height * 3 / 4);
                        var accent = ((TrayStatus)panel.DataContext).Accent.Color;
                        if (dot.R != accent.R || dot.G != accent.G || dot.B != accent.B) throw new Exception("tray icon status color");
                    }
                    Capture("tray-online", panel);
                    CheckTrayScale(runtime.Agent.View());
                    panel.UpdateStatus(TrayStatus.From(runtime.Agent.View() with { Assisting = ["OFFICE-B"] }));
                    CheckTrayEdge();
                    if (!panel.Assisting.IsVisible || !panel.Assisting.Text.Contains("OFFICE-B")) throw new Exception("tray assistance status");
                    Capture("tray-helping", panel);
                    PreviewControllerLoss("tray-controller-lost");
                    await Pick(LanguageChoice.English);
                    if (panel.Connection.Text != "Connected" || panel.OnlineCount.Text != "2" ||
                        !tray.Text.Contains("WORK-A · Controller") || !tray.Text.Contains("Other PCs online")) throw new Exception("tray localization");
                    Capture("tray-en", panel);
                    CheckTrayScale(runtime.Agent.View());
                    PreviewControllerLoss("tray-controller-lost-en");
                    var snapshot = runtime.Agent.View();
                    var longIdentity = snapshot with { Settings = new(new string('W', 48)),
                        Profiles = [snapshot.Profiles.Single(p => p.Id == snapshot.ActiveId) with { Alias = new string('S', 48) }] };
                    panel.UpdateStatus(TrayStatus.From(longIdentity));
                    CheckTrayEdge();
                    if (panel.ServerName.ToolTip as string != longIdentity.Alias || panel.Role.ActualWidth < 60 ||
                        panel.DeviceName.ActualWidth < 120 || panel.OnlineCount.Text != "2")
                        throw new Exception("long server and device names must fit independently");
                    Capture("tray-long-name", panel);
                    var disabled = snapshot with { Server = null, ActiveId = Guid.Empty, Devices = [], Network = "已停用" };
                    panel.UpdateStatus(TrayStatus.From(disabled));
                    CheckTrayEdge();
                    if (panel.ServerName.IsVisible || panel.Peers.IsVisible || panel.Connection.Text != "No active server")
                        throw new Exception("disabled server tray leaks previous identity");
                    Capture("tray-disabled-en", panel);
                    panel.UpdateStatus(TrayStatus.From(disabled with { Profiles = [] }));
                    CheckTrayEdge();
                    if (panel.Connection.Text != "No servers configured" || panel.Reason.Text != Ui.L("TrayAddServer"))
                        throw new Exception("empty tray does not explain how to add a server");
                    Capture("tray-new-en", panel);
                    panel.ShowAt(new System.Drawing.Point(work.Right - 1, work.Top));
                    panel.UpdateStatus(TrayStatus.From(remote.View() with { Network = "FRP 已连接", Directory = Agent.RejoinRequested }));
                    panel.UpdateLayout();
                    var corner = panel.PointToScreen(new Point(panel.ActualWidth, 0));
                    if (Math.Abs(corner.X - work.Right) > 2 || Math.Abs(corner.Y - work.Top) > 2 ||
                        panel.Reason.ActualHeight < 30) throw new Exception($"wrapped tray message at top right: {corner} {work} {panel.Reason.ActualHeight} {panel.Reason.Text}");
                    Capture("tray-review-en", panel);
                    await Pick(LanguageChoice.Chinese);
                    await secondPeer.DisposeAsync();
                    await Until(() => panel.IsVisible && panel.OnlineCount.Text == "1 台", "open tray panel updates its count");
                    PanelButton(panel.OpenManagement); await Until(() => window.IsVisible && !panel.IsVisible && window.DevicesPage.IsVisible, "open management from status panel");
                    window.Close(); if (window.IsVisible) throw new Exception("close to tray");
                    TrayClick(Forms.MouseButtons.Left);
                    await Until(() => panel.IsVisible, "left click opens panel");
                    var escape = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, PresentationSource.FromVisual(panel), 0, System.Windows.Input.Key.Escape)
                        { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
                    panel.RaiseEvent(escape);
                    await Until(() => !panel.IsVisible, "escape dismisses the tray panel");
                    TrayClick(Forms.MouseButtons.Left);
                    panel.Close();
                    await Until(() => !panel.IsVisible, "closing the tray panel keeps the app running");
                    await remote.DisposeAsync();
                    TrayClick(Forms.MouseButtons.Right);
                    if (!clearData) { PanelButton(panel.QuitApp); return; }
                    PanelButton(panel.OpenSettings);
                    await Until(() => window.SettingsPage.IsVisible, "open settings from tray");
                    window.RemovedSection.IsExpanded = false;
                    window.DataSection.IsExpanded = true;
                    if (window.DataPath.Text != runtime.DataDirectory) throw new Exception("wrong data path");
                    using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(testStartupKey))
                        key.SetValue("Unrelated", "preserve");
                    if (!scheduler.Enabled || !runtime.Autostart || window.Auto.IsChecked != true)
                        throw new Exception("boot preference not saved in WPF");
                    var foreign = Directory.CreateDirectory(Path.Combine(runtime.DataDirectory, "user-files"));
                    File.WriteAllText(Path.Combine(foreign.FullName, "keep.txt"), "preserve");
                    foreach (string name in new[] { "candidate.json", "managed.json.next", "device.dat.next" })
                        File.WriteAllText(Path.Combine(runtime.DataDirectory, name), "synthetic");
                    Click("RequestClear");
                    await Until(() => window.ClearPanel.IsVisible && window.ClearOwnerWarning.IsVisible, "confirm identifies registrar data loss");
                    Capture("confirm-cleanup");
                    await Pick(LanguageChoice.English);
                    if (!window.ClearPanel.IsVisible || window.ConfirmClear.Content as string != "Clear and exit" ||
                        !window.ClearOwnerWarning.Text.Contains("controller")) throw new Exception("English cleanup confirmation");
                    Capture("confirm-cleanup-en");
                    await Pick(LanguageChoice.Chinese);
                    Click("CancelClear");
                    await Until(() => !window.ClearPanel.IsVisible && runtime.Autostart && File.Exists(Path.Combine(runtime.DataDirectory, "device.dat"))
                        && runtime.Agent.View().Network == "FRP 已连接", "cancel preserves data and running connection");
                    Click("RequestClear");
                    await Until(() => window.ConfirmClear.IsVisible, "second explicit cleanup confirmation");
                    Click("ConfirmClear");
                }
                catch (Exception e) { failure = e; try { if (secondPeer != null) await secondPeer.DisposeAsync(); await remote.DisposeAsync(); await runtime.DisposeAsync(); } catch { } app.Shutdown(); }
            };
            window.Show(); app.Run();
            if (failure != null) return;
            try
            {
                if (clearData)
                {
                    if (Directory.GetFiles(runtime.DataDirectory).Length != 0 ||
                        File.ReadAllText(Path.Combine(runtime.DataDirectory, "user-files", "keep.txt")) != "preserve")
                        throw new Exception("unexpected files after cleanup");
                    using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(testStartupKey);
                    if (runtime.Autostart || scheduler.Enabled || key?.GetValue("Unrelated") as string != "preserve")
                        throw new Exception("startup registry cleanup failed");
                    Console.WriteLine("PASS cleanup exit removes profile and login entry while preserving user files and other values");
                }
                else
                {
                    using var f = new FileStream(Path.Combine(root, "UI", "device.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    Console.WriteLine("PASS tray exit releases background resources");
                }
            }
            catch (Exception e) { failure = e; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        try { thread.Start(); thread.Join(); if (failure != null) throw failure; return 0; }
        finally
        {
            if (!frps.HasExited) { frps.Kill(); frps.WaitForExit(); }
            if (clearData) Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(testStartupKey, false);
        }
    }
}

