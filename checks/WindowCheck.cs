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
        if (devices != settings || settings != about) throw new Exception($"navigation columns differ: {devices} / {settings} / {about}");
        Console.WriteLine($"PASS aligned navigation at {window.ActualWidth}x{window.ActualHeight} icon/label X={devices}");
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
            var window = new MainWindow(runtime, feed) { UpdateBaseline = Checks.BridgeVersion, ShowActivated = false };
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
                        window.UpdateTitle.Text == $"新版本 {UpdateFeed.Current}", "lower-left update link in the main window");
                    async Task Pick(LanguageChoice choice)
                    {
                        window.LanguagePicker.SelectedIndex = (int)choice;
                        await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                        if (Ui.Choice != choice || window.SettingsTitle.Text != Ui.L("Settings") ||
                            window.Devices.Columns[1].Header as string != Ui.L("Status") || window.TrayPanel.Title != Ui.L("TrayTitle"))
                            throw new Exception($"incomplete localization: {window.SettingsTitle.Text} / {window.Devices.Columns[1].Header} / {window.TrayPanel.Title}");
                    }
                    await Pick(LanguageChoice.English);
                    if (window.UpdateTitle.Text != $"New version {UpdateFeed.Current}" || window.UpdateCaption.Text != "Update & restart")
                        throw new Exception("update language did not change");
                    if (runtime.Agent.View().Server != null || window.Apply.Content as string != "Save settings" ||
                        window.TrayPanel.AlertConnection.Text != "Not set up") throw new Exception("English before initial configuration");
                    window.ServerPort.Text = "invalid";
                    Click("Apply");
                    await Until(() => window.Notice.Text == "Enter a whole number for the port.", "English validation in the settings page");
                    await Pick(LanguageChoice.Chinese);
                    Click("Apply");
                    await Until(() => window.Notice.Text == "端口需要填写整数。", "Chinese validation after switching languages");
                    await Pick(LanguageChoice.English);
                    window.ServerPort.Text = "7000";
                    Capture("settings-en");
                    ((TextBox)window.FindName("Host")).Text = "127.0.0.1"; ((TextBox)window.FindName("ServerPort")).Text = port.ToString();
                    ((PasswordBox)window.FindName("Token")).Password = "synthetic-ui-credential";
                    ((TextBox)window.FindName("MachineName")).Text = "WORK-A"; ((TextBox)window.FindName("StartPort")).Text = "17510";
                    Click("AboutNav");
                    await Until(() => window.AboutPage.IsVisible && window.AboutPage.Title.Text == "About" &&
                        window.AboutNav.Background == Brushes.LightBlue && !window.SettingsPage.IsVisible &&
                        !window.DevicesPage.IsVisible && window.UpdateTitle.Text == $"New version {UpdateFeed.Current}",
                        "English About keeps the existing update offer");
                    CheckNavigation(window);
                    Click("SettingsNav");
                    await Until(() => window.SettingsPage.IsVisible && !window.AboutPage.IsVisible, "return from About");
                    if (window.StartPort.Text != "17510" || window.ServerPort.Text != port.ToString() || runtime.Agent.View().Server != null)
                        throw new Exception("About changed settings");
                    await Pick(LanguageChoice.System);
                    await Pick(LanguageChoice.Chinese);
                    if (window.Host.Text != "127.0.0.1" || window.Token.Password != "synthetic-ui-credential" || window.MachineName.Text != "WORK-A")
                        throw new Exception("unsaved configuration lost on language change");
                    Console.WriteLine("PASS About and language changes preserve unsaved settings including the token");
                    if (!window.MakeOwner.IsVisible || window.MakeOwner.IsChecked == true) throw new Exception("initial role must be client");
                    CheckNavigation(window);
                    if (window.Auto.IsChecked != false || !window.AutoHelp.Text.Contains("无需登录")) throw new Exception("boot option default");
                    Capture("settings"); Click("Apply");
                    await Until(() => window.DevicesPage.IsVisible && window.SyncState.Text.Contains("等待主控") && !window.SavePort.IsEnabled &&
                        window.TrayPanel.AlertConnection.Text == "等待主控", "ordinary client waits in list and tray");
                    Capture("waiting");
                    Click("SettingsNav");
                    await Until(() => window.MakeOwner.IsVisible, "manual designation is available on unassigned machine");
                    ((IToggleProvider)new CheckBoxAutomationPeer(window.MakeOwner).GetPattern(PatternInterface.Toggle)).Toggle();
                    window.Target.Text = desktopPort.ToString();
                    window.Publish.IsChecked = true;
                    if (clearData)
                    {
                        ((IToggleProvider)new CheckBoxAutomationPeer(window.Auto).GetPattern(PatternInterface.Toggle)).Toggle();
                        await Until(() => window.Auto.IsChecked == true && window.AutoHelp.Text.Contains("开机任务"), "opt in via boot checkbox");
                        Capture("boot-option");
                    }
                    Click("Apply");
                    await Until(() => runtime.Agent.View().Owner && window.DevicesPage.IsVisible && window.Devices.Items.OfType<DeviceRow>().Any(r => r.Role == "本机 · 主控"), "explicit WPF designation creates the registrar");
                    var configured = await remote.Execute(new("settings", Settings: new("OFFICE-B", 17511, desktopPort, true), Server: new("127.0.0.1", port, "synthetic-ui-credential")));
                    if (!configured.Ok) throw new Exception(configured.Message);
                    await Until(() => window.Devices.Items.OfType<DeviceRow>().Count(x => x.Live && x.Desktop == "已发布") == 2, "two published rows in the real WPF list");
                    CheckNavigation(window);
                    Capture("devices-normal"); window.Width = window.MinWidth; window.Height = window.MinHeight; await Task.Delay(350); Capture("devices-minimum");
                    CheckNavigation(window);
                    int pid = Checks.FrpcPid((Agent)runtime.Agent);
                    Click("SettingsNav");
                    await Until(() => window.SettingsPage.IsVisible, "settings after registration");
                    await Pick(LanguageChoice.English);
                    Capture("settings-minimum-en");
                    Click("DevicesNav");
                    await Until(() => window.DevicesPage.IsVisible && window.Network.Text == "FRP connected" &&
                        window.SyncState.Text == "This PC is the controller" && window.Devices.Items.OfType<DeviceRow>().Any(x =>
                            x.Role == "This PC · Controller" && x.Connection == "Online · Shared"), "live English device list and controller status");
                    window.Devices.SelectedIndex = 1;
                    Capture("devices-en");
                    window.Devices.SelectedIndex = 0;
                    window.EditPort.Text = "17511";
                    if (!window.PortHint.Text.Contains("OFFICE-B already uses port 17511") || window.SavePort.IsEnabled || Checks.FrpcPid((Agent)runtime.Agent) != pid)
                        throw new Exception("language interfered with connection or conflict handling");
                    Click("SettingsNav");
                    await Until(() => window.SettingsPage.IsVisible, "switch back without restarting");
                    await Pick(LanguageChoice.Chinese);
                    Click("DevicesNav");
                    await Until(() => window.DevicesPage.IsVisible && window.Network.Text == "FRP 已连接", "Chinese labels restored");
                    window.Devices.SelectedIndex = 0; window.EditPort.Text = "17511";
                    if (window.SavePort.IsEnabled || !window.PortHint.Text.Contains("OFFICE-B")) throw new Exception("conflict UI");
                    window.EditPort.Text = "17515"; Click("SavePort"); await Until(() => runtime.Agent.View().Devices[0].Port == 17515, "change advertised port in WPF");
                    var peerWindow = new MainWindow(peerRuntime, new UpdateFeed(offline)) { UpdateBaseline = Checks.BridgeVersion, ShowActivated = false, Width = window.MinWidth, Height = window.MinHeight };
                    peerWindow.Show(); peerWindow.Start();
                    await Until(() => window.IsEnabled && peerWindow.Devices.Items.Count == 2, "peer window has the live roster");
                    await Until(() => peerWindow.Devices.Items.OfType<DeviceRow>().Any(x => x.IsOwner && x.Role == "主控" && x.Id == runtime.Agent.Id) &&
                        peerWindow.MakeOwner.Visibility == Visibility.Collapsed, "ordinary client sees owner badge");
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    CheckNavigation(peerWindow);
                    peerWindow.Devices.SelectedIndex = 1;
                    await Until(() => peerWindow.Devices.Items.OfType<DeviceRow>().Count(x => x.Live && x.Desktop == "已发布") == 2 &&
                        peerWindow.PortHint.Text.Contains("127.0.0.1:17515"), "ordinary client displays the published owner address");
                    Capture("client-list", peerWindow);
                    void Press(Button button) => ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
                    await Until(() => peerWindow.UpdateButton.IsEnabled && remote.View().Devices.Any(d => d.CanAssist), "manual update check is ready");
                    int peerPid = Checks.FrpcPid((Agent)remote);
                    Press(peerWindow.AboutNav);
                    await Until(() => peerWindow.AboutPage.IsVisible && peerWindow.AboutPage.Title.Text == "关于" &&
                        peerWindow.AboutPage.VersionLabel.Text == peerWindow.UpdateTitle.Text, "About shows the installed version");
                    Capture("about-minimum", peerWindow);
                    peerWindow.Width = 1020; peerWindow.Height = 670;
                    await Task.Delay(300);
                    var about = peerWindow.AboutPage;
                    if (about.Scroll.ScrollableHeight > 0 || about.Copyright.Text != "© 2026 liu pin")
                        throw new Exception("About page clipped or missing credit");
                    Capture("about", peerWindow);
                    peerWindow.LanguagePicker.SelectedIndex = (int)LanguageChoice.English;
                    await Until(() => about.Title.Text == "About" && peerWindow.Network.Text == "FRP connected", "live About localization");
                    Press(peerWindow.SettingsNav);
                    await Until(() => peerWindow.SettingsPage.IsVisible, "English settings from About");
                    Press(peerWindow.AboutNav);
                    await Until(() => about.IsVisible && peerWindow.Notice.Text == "", "English About from settings");
                    CheckNavigation(peerWindow);
                    Capture("about-en", peerWindow);
                    peerWindow.LanguagePicker.SelectedIndex = (int)LanguageChoice.Chinese;
                    peerWindow.Width = window.MinWidth; peerWindow.Height = window.MinHeight;
                    Press(peerWindow.DevicesNav);
                    await Until(() => peerWindow.DevicesPage.IsVisible && peerWindow.Network.Text == "FRP 已连接" &&
                        Checks.FrpcPid((Agent)remote) == peerPid, "About keeps frpc connected");
                    if (assists != 0 || peerWindow.AssistPanel.IsVisible) throw new Exception("automatic check requested help");
                    Press(peerWindow.UpdateButton);
                    await Until(() => peerWindow.AssistPanel.IsVisible && assists == 0, "failed check offers automatic assistance without contacting a peer");
                    Capture("check-help", peerWindow);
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
                    await Until(() => peerWindow.UpdateTitle.Text == $"新版本 {UpdateFeed.Current}" && assists == 1 &&
                        !peerWindow.AssistPanel.IsVisible, "consent to check fetches only a catalog from the chosen controller");
                    peerWindow.OfferHelp("GitHub  下载超时 · GitHub API  下载超时 · Gitee  要求登录或拒绝访问");
                    Capture("update-help", peerWindow);
                    peerWindow.LanguagePicker.SelectedIndex = (int)LanguageChoice.English;
                    await Until(() => peerWindow.Network.Text == "FRP connected" &&
                        peerWindow.UpdateTitle.Text == Ui.L("NewVersion", UpdateFeed.Current), "peer update page uses English");
                    peerWindow.OfferHelp($"GitHub  {Ui.L("UpdateTimeout")} · GitHub API  {Ui.L("UpdateTimeout")} · Gitee  {Ui.L("UpdateLogin")}");
                    Capture("update-help-en", peerWindow);
                    Press(peerWindow.CancelAssist);
                    await Until(() => !peerWindow.AssistPanel.IsVisible && assists == 1, "download requires separate consent");
                    peerWindow.LanguagePicker.SelectedIndex = (int)LanguageChoice.Chinese;
                    await Until(() => peerWindow.Network.Text == "FRP 已连接", "peer update page restores Chinese");
                    peerWindow.Devices.SelectedIndex = 0;
                    window.Devices.SelectedIndex = 1;
                    if (window.PortLabel.Text != "对外访问端口" || window.LocalMappingOnly.IsChecked == true) throw new Exception("wrong registrar edit mode");
                    window.EditPort.Text = "17515";
                    if (window.SavePort.IsEnabled || !window.PortHint.Text.Contains("WORK-A")) throw new Exception("registrar collision UI");
                    window.EditPort.Text = "17518"; Click("SavePort");
                    await Until(() => peerWindow.Devices.Items.OfType<DeviceRow>().Any(row => row.Self && row.Advertised == "17518"
                        && row.Address == "127.0.0.1:17518") && peerWindow.EditPort.Text == "17518" &&
                        window.PortHint.Text.Contains("已确认使用端口 17518"), "both WPF lists show the target's confirmed assignment");
                    Capture("peer-port-confirmed");
                    ((IToggleProvider)new CheckBoxAutomationPeer(window.LocalMappingOnly).GetPattern(PatternInterface.Toggle)).Toggle();
                    await Until(() => window.PortLabel.Text == "本地映射端口", "registrar can explicitly select local-only mapping");
                    window.EditPort.Text = "17519"; Click("SavePort");
                    await Until(() => window.Devices.Items.OfType<DeviceRow>().Any(row => row.Id == remote.Id && row.LocalPort == 17519 && row.Port == 17518)
                        && peerWindow.EditPort.Text == "17518", "local-only mapping preserves target port");
                    peerWindow.Hide();
                    if (!(await runtime.Agent.Execute(new("remove", remote.Id))).Ok) throw new Exception("fixture removal failed");
                    await Until(() => remote.View().Removed && window.RemovedList.Items.Count == 1, "removed device visible on registrar");
                    secondPeer = new Agent(Path.Combine(root, "second-peer"), frpc, IPAddress.Parse("127.0.0.3"));
                    var second = await secondPeer.Execute(new("settings", Settings: new("OFFICE-C", 17530), Server: new("127.0.0.1", port, "synthetic-ui-credential")));
                    if (!second.Ok) throw new Exception(second.Message);
                    await Until(() => runtime.Agent.View().Devices.Any(x => x.Id == secondPeer.Id), "second peer registered");
                    if (!(await runtime.Agent.Execute(new("remove", secondPeer.Id))).Ok) throw new Exception("second fixture removal failed");
                    await Until(() => window.RemovedList.Items.Count == 2 && secondPeer.View().Removed, "two blocked peers listed");
                    Click("SettingsNav");
                    await Until(() => window.SettingsPage.IsVisible, "open settings");
                    window.UpdateLayout();
                    if (window.Apply.TranslatePoint(new Point(0, window.Apply.ActualHeight), window.SettingsPage).Y > window.SettingsPage.ActualHeight)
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
                        if (!panel.Alert.IsVisible || panel.AlertConnection.Text != Ui.L("TrayControllerLost") ||
                            panel.AlertCount.Text != Ui.L("Unknown") || panel.Reason.Text != Ui.L("TrayRetry"))
                            throw new Exception("registered client lost its controller");
                        Capture(name, panel);
                        panel.UpdateStatus(TrayStatus.From(original));
                        CheckTrayEdge();
                    }
                    CheckTrayEdge();
                    if (panel.ActualHeight > 195 || !tray.Text.Contains("WORK-A · 主控") || !tray.Text.EndsWith("2 台") ||
                        !tray.Text.StartsWith("FRPDeskLink · 已连接"))
                        throw new Exception("compact status and hover text");
                    using (var image = tray.Icon!.ToBitmap())
                    {
                        var dot = image.GetPixel(image.Width * 3 / 4, image.Height * 3 / 4);
                        var accent = ((TrayStatus)panel.DataContext).Accent.Color;
                        if (dot.R != accent.R || dot.G != accent.G || dot.B != accent.B) throw new Exception("tray icon status color");
                    }
                    Capture("tray-online", panel);
                    panel.UpdateStatus(TrayStatus.From(runtime.Agent.View() with { Assisting = ["OFFICE-B"] }));
                    CheckTrayEdge();
                    if (!panel.Assisting.IsVisible || !panel.Assisting.Text.Contains("OFFICE-B")) throw new Exception("tray assistance status");
                    Capture("tray-helping", panel);
                    PreviewControllerLoss("tray-controller-lost");
                    await Pick(LanguageChoice.English);
                    if (panel.Connection.Text != "Connected" || panel.OnlineCount.Text != "2" ||
                        !tray.Text.Contains("WORK-A · Controller") || !tray.Text.Contains("Other PCs online")) throw new Exception("tray localization");
                    Capture("tray-en", panel);
                    PreviewControllerLoss("tray-controller-lost-en");
                    panel.UpdateStatus(TrayStatus.From(runtime.Agent.View() with { Settings = new(new string('W', 48)) }));
                    CheckTrayEdge();
                    Capture("tray-long-name", panel);
                    panel.ShowAt(new System.Drawing.Point(work.Right, work.Top));
                    panel.UpdateStatus(TrayStatus.From(remote.View() with { Directory = Agent.RejoinRequested }));
                    panel.UpdateLayout();
                    var corner = panel.PointToScreen(new Point(panel.ActualWidth, 0));
                    if (Math.Abs(corner.X - work.Right) > 2 || Math.Abs(corner.Y - work.Top) > 2 ||
                        panel.Reason.ActualHeight < 30) throw new Exception("wrapped tray message at top right");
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

