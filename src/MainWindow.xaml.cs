using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Forms = System.Windows.Forms;
using Brushes = System.Windows.Media.Brushes;
namespace DeskLink;

public partial class MainWindow : Window
{
    private readonly DesktopRuntime runtime;
    private readonly IAgent agent;
    private readonly Forms.NotifyIcon tray;
    private readonly Dictionary<System.Windows.Media.Color, Icon> trayIcons = new();
    internal TrayPanel TrayPanel { get; }
    private readonly DispatcherTimer clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private Snapshot data;
    private DeviceRow? selected;
    private ServerOptions? baseline;
    private bool editingSettings;
    private bool exiting, switching, busy, disableLegacy;
    internal MainWindow(DesktopRuntime runtime, UpdateFeed? updates = null)
    {
        updateFeed = updates;
        this.runtime = runtime; agent = runtime.Agent; data = agent.View();
        InitializeComponent();
        LanguagePicker.SelectedIndex = (int)Ui.Choice;
        TrayPanel = new TrayPanel();
        tray = new Forms.NotifyIcon();
        RefreshTray();
        tray.Visible = true;
        tray.MouseClick += (_, e) =>
        {
            if (!exiting && e.Button is Forms.MouseButtons.Left or Forms.MouseButtons.Right)
            {
                Refresh();
                TrayPanel.ShowAt(Forms.Cursor.Position);
            }
        };
        tray.MouseDoubleClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left && !exiting) Restore(); };
        TrayPanel.OpenManagement.Click += (_, _) => { Restore(); Navigate(DevicesPage); };
        TrayPanel.OpenSettings.Click += (_, _) => { Restore(); Navigate(SettingsPage); };
        TrayPanel.QuitApp.Click += async (_, _) => await Exit();
        clock.Tick += async (_, _) =>
        {
            if (agent is BackgroundClient client) await client.Poll();
            if (!exiting) Refresh();
        };
        Closing += OnClosing; StateChanged += (_, _) => { if (WindowState == WindowState.Minimized) Hide(); };
        Application.Current.SessionEnding += OnSessionEnding;
        Closed += (_, _) =>
        {
            Application.Current.SessionEnding -= OnSessionEnding;
            updatesLifetime.Cancel();
            updatesLifetime.Dispose();
            tray.Dispose();
            foreach (var icon in trayIcons.Values) icon.Dispose();
            TrayPanel.CloseForExit();
        };
    }

    private void OnSessionEnding(object sender, SessionEndingCancelEventArgs e)
    {
        exiting = true;
        updatesLifetime.Cancel();
        clock.Stop();
        tray.Visible = false;
    }

    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);

    private static Icon IconForTray(System.Windows.Media.Color accent)
    {
        using var source = Application.GetResourceStream(new Uri("/FRPDeskLink;component/Assets/tray.ico", UriKind.Relative)).Stream;
        var size = Forms.SystemInformation.SmallIconSize;
        using var icon = new Icon(source, size);
        using var bitmap = new Bitmap(size.Width, size.Height);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.DrawIcon(icon, new Rectangle(System.Drawing.Point.Empty, size));
            graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            int dot = (int)Math.Round(size.Width * .38);
            int x = size.Width - dot - 1, y = size.Height - dot - 1;
            using var edge = new SolidBrush(Color.FromArgb(32, 37, 50));
            using var fill = new SolidBrush(Color.FromArgb(accent.R, accent.G, accent.B));
            graphics.FillEllipse(edge, x - 1, y - 1, dot + 2, dot + 2);
            graphics.FillEllipse(fill, x, y, dot, dot);
        }
        var handle = bitmap.GetHicon();
        try { using var marked = System.Drawing.Icon.FromHandle(handle); return (Icon)marked.Clone(); }
        finally { DestroyIcon(handle); }
    }

    private void RefreshTray()
    {
        var status = TrayStatus.From(data);
        if (TrayPanel.DataContext is TrayStatus previous && previous == status) return;
        var color = status.Accent.Color;
        if (!trayIcons.TryGetValue(color, out var icon)) trayIcons[color] = icon = IconForTray(color);
        tray.Icon = icon;
        tray.Text = status.HoverText();
        Assisting.Text = status.Assistance;
        TrayPanel.UpdateStatus(status);
    }
    internal void Start(bool awaitingUpdate = false)
    {
        Refresh(true); clock.Start();
        Navigate(data.Server == null ? SettingsPage : DevicesPage);
        if (runtime.LegacyWorker) ShowNotice(Ui.L("LegacyWorker"), true);
        if (!awaitingUpdate) StartUpdates();
    }
    internal void Restore() { TrayPanel.Hide(); Show(); WindowState = WindowState.Normal; Activate(); }
    private void OnClosing(object? sender, CancelEventArgs e) { if (exiting) return; e.Cancel = true; Hide(); }
    private async Task Exit(bool clearData = false, bool updating = false)
    {
        if (exiting) return; exiting = true; TrayPanel.Hide(); clock.Stop(); IsEnabled = false;
        updatesLifetime.Cancel();
        if (installTask != null)
        {
            try { await installTask; } catch (Exception) { /* Cancellation or download failure. */ }
        }
        try
        {
            if (clearData) await runtime.ClearDataAndStop();
            else await runtime.DisposeAsync();
        }
        catch (Exception error)
        {
            string action = clearData ? Ui.L("CleanupFailed", runtime.DataDirectory) : Ui.L("ExitFailed");
            if (!updating) MessageBox.Show(this, action + "\n" + Ui.Error(error), "FRPDeskLink", MessageBoxButton.OK, MessageBoxImage.Warning);
            if (clearData && runtime.Autostart)
            {
                exiting = false; IsEnabled = true; clock.Start();
                updatesLifetime.Dispose();
                updatesLifetime = new();
                StartUpdates();
                return;
            }
        }
        tray.Visible = false; Close(); Application.Current.Shutdown();
    }
    private void ResetClear()
    {
        ClearPanel.Visibility = Visibility.Collapsed;
        RequestClear.Visibility = Visibility.Visible;
    }
    private void DataSectionCollapsed(object sender, RoutedEventArgs e) => ResetClear();
    private void RequestClearClick(object sender, RoutedEventArgs e)
    {
        ClearOwnerWarning.Visibility = agent.View().Owner ? Visibility.Visible : Visibility.Collapsed;
        RequestClear.Visibility = Visibility.Collapsed;
        ClearPanel.Visibility = Visibility.Visible;
        CancelClear.Focus();
        ClearPanel.BringIntoView();
    }
    private void CancelClearClick(object sender, RoutedEventArgs e) { ResetClear(); RequestClear.Focus(); }
    private async void ConfirmClearClick(object sender, RoutedEventArgs e) => await Exit(clearData: true);
    private async void QuitClick(object sender, RoutedEventArgs e) => await Exit();
    private void Refresh(bool force = false)
    {
        var next = agent.View(); bool roleChanged = data.Owner != next.Owner;
        bool changed = force || roleChanged || !data.Devices.SequenceEqual(next.Devices) ||
            (next.WaitingForRegistration || next.Removed) && data.Directory != next.Directory;
        if (force || data.Owner != next.Owner || !data.RemovedDevices.SequenceEqual(next.RemovedDevices))
        {
            RemovedSection.Visibility = next.Owner ? Visibility.Visible : Visibility.Collapsed;
            RemovedList.ItemsSource = next.RemovedDevices;
            RemovedList.Visibility = next.RemovedDevices.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            RemovedHelp.Text = next.RemovedDevices.Length == 0 ? Ui.L("NoRemoved") : Ui.L("RemovedHelp", next.RemovedDevices.Length);
        }
        if (changed || data.OwnerId != next.OwnerId || data.Removed != next.Removed) ShowRole(next);
        data = next; LocalName.Text = data.Settings.Name; Network.Text = Ui.Message(data.Network); SyncState.Text = Ui.Message(data.Directory);
        RefreshTray();
        if (changed)
        {
            string? id = selected?.Id; var previous = selected; switching = true;
            Devices.ItemsSource = data.Devices;
            selected = data.Devices.FirstOrDefault(r => r.Id == id) ?? data.Devices.FirstOrDefault(); Devices.SelectedItem = selected; switching = false;
            if (previous?.Id != selected?.Id || roleChanged) LocalMappingOnly.IsChecked = false;
            bool reset = previous?.Id != selected?.Id || previous?.LocalPort != selected?.LocalPort || previous?.Port != selected?.Port || roleChanged;
            Detail(reset || force);
        }
    }
    private void ShowRole(Snapshot view)
    {
        bool canCreate = view.OwnerId.Length == 0 && !view.Removed;
        MakeOwner.Visibility = canCreate ? Visibility.Visible : Visibility.Collapsed;
        if (!canCreate) MakeOwner.IsChecked = false;
        RoleInfo.Margin = new Thickness(0, canCreate ? 5 : 0, 0, 0);
        RoleInfo.Text = canCreate ? Ui.L("RoleNew") :
            view.Owner ? Ui.L("RoleOwner") :
            view.Removed ? Ui.L("RoleRemoved") :
            Ui.L("RoleMember", view.Devices.FirstOrDefault(x => x.IsOwner)?.Name ?? Ui.L("KnownController"));
    }
    private void Navigate(FrameworkElement page)
    {
        void SelectPage(FrameworkElement content, Button button)
        {
            bool selected = page == content;
            content.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            button.Background = selected ? Brushes.LightBlue : Brushes.Transparent;
        }
        SelectPage(DevicesPage, DevicesNav);
        SelectPage(SettingsPage, SettingsNav);
        SelectPage(AboutPage, AboutNav);
        ResetClear();
        if (AssistPanel.Visibility != Visibility.Visible && download == null) ShowNotice("");
        // A round trip through About must not reload the form or lose an imported template.
        if (page == AboutPage) return;
        if (page == DevicesPage)
        {
            editingSettings = false;
            Refresh(true);
            return;
        }
        if (editingSettings) return;
        editingSettings = true;
        MakeOwner.IsChecked = false;
        ShowRole(data);
        baseline = data.Server; LoadServer(baseline); MachineName.Text = data.Settings.Name; IdentityText.Text = data.Id; StartPort.Text = data.Settings.Start.ToString(); Target.Text = data.Settings.Target.ToString();
        Publish.IsChecked = data.Settings.Publish; Auto.IsChecked = runtime.Autostart; DataPath.Text = runtime.DataDirectory;
        disableLegacy = false;
        UpdateSettingsText();
    }
    private void ShowNotice(string text, bool error = false)
    {
        AssistPanel.Visibility = Visibility.Collapsed;
        Notice.Foreground = error ? Brushes.SaddleBrown : Brushes.DarkGreen;
        Notice.Text = text;
    }
    private void LanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LanguagePicker.SelectedIndex < 0 || LanguagePicker.SelectedIndex == (int)Ui.Choice) return;
        try { Ui.Save(runtime.DataDirectory, (LanguageChoice)LanguagePicker.SelectedIndex); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LanguagePicker.SelectedIndex = (int)Ui.Choice;
            ShowNotice(Ui.L("LanguageFailed"), error: true);
            return;
        }
        // Do not reload the form, submit a settings command or reconnect the agent.
        UpdateSettingsText();
        RenderUpdate();
        Refresh(true);
        Devices.Items.Refresh();
        RemovedList.Items.Refresh();
        ShowNotice(Ui.L("LanguageSaved"));
    }
    private void UpdateSettingsText()
    {
        UpdateAutoHelp();
        TokenHint.Text = data.Server != null ? Ui.L("KeepToken") : Ui.L("EnterToken");
        var activePort = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp", "PortNumber", 3389);
        var deny = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Terminal Server", "fDenyTSConnections", null);
        var edition = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion", "EditionID", "") as string;
        RdpInfo.Text = edition?.StartsWith("Core") == true ? Ui.L("HomeEdition") :
            deny is 1 ? Ui.L("RdpDisabled") : Ui.L("RdpPort", activePort);
    }
    private void AutoChanged(object sender, RoutedEventArgs e) => UpdateAutoHelp();
    private void DisableLegacyClick(object sender, RoutedEventArgs e)
    {
        disableLegacy = true;
        UpdateAutoHelp();
    }
    private void UpdateAutoHelp()
    {
        bool enable = Auto.IsChecked == true;
        DisableLegacy.Visibility = !enable && runtime.LegacyLogin && !disableLegacy ? Visibility.Visible : Visibility.Collapsed;
        AutoHelp.Text = enable != runtime.Autostart
            ? enable ? Ui.L("EnableBoot") : Ui.L("DisableBoot")
            : disableLegacy && !enable ? Ui.L("DisableLogin") : Ui.Message(runtime.StartupInfo);
    }
    private void LoadServer(ServerOptions? s)
    {
        Host.Text = s?.Host ?? ""; ServerPort.Text = (s?.Port ?? 7000).ToString(); Token.Password = s?.Token ?? "";
        Tls.IsChecked = s?.Tls ?? true; Protocol.SelectedItem = Protocol.Items.Cast<ComboBoxItem>().First(x => (string)x.Content == (s?.Protocol ?? "tcp"));
    }
    private void SettingsClick(object sender, RoutedEventArgs e) => Navigate(SettingsPage);
    private void AboutClick(object sender, RoutedEventArgs e) => Navigate(AboutPage);
    private async void AllowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RemovedDevice device }) return;
        await Run(async () =>
        {
            Check(await Task.Run(() => agent.Execute(new Command("readmit", device.Id))));
            Refresh();
            ShowNotice(Ui.L("Allowed", device.DisplayName, device.ShortId));
        });
    }
    private void DevicesClick(object sender, RoutedEventArgs e) => Navigate(DevicesPage);
    private void SelectionChanged(object sender, SelectionChangedEventArgs e) { if (switching) return; selected = Devices.SelectedItem as DeviceRow; LocalMappingOnly.IsChecked = false; Detail(true); }
    private bool EditingPublishedPort => selected?.Self == true || (data.Owner && LocalMappingOnly.IsChecked != true);
    private void MappingModeChanged(object sender, RoutedEventArgs e) => Detail(true);
    private void Detail(bool reset)
    {
        if (selected == null || EditPort == null) return;
        LocalMappingOnly.Visibility = data.Owner && !selected.Self ? Visibility.Visible : Visibility.Collapsed;
        DetailTitle.Text = selected.Name + " · " + Ui.L(EditingPublishedPort ? "PublishedPort" : "LocalEntry");
        PortLabel.Text = EditingPublishedPort ? Ui.L("PublishedPort") : Ui.L("LocalPort");
        int currentPort = EditingPublishedPort ? selected.Port : selected.LocalPort;
        if (reset) EditPort.Text = currentPort == 0 ? "" : currentPort.ToString();
        EditPort.IsEnabled = selected.Port > 0 && !data.Removed;
        Copy.Visibility = selected.Self || selected.Port == 0 ? Visibility.Collapsed : Visibility.Visible;
        Remove.Visibility = !selected.Self && data.Owner ? Visibility.Visible : Visibility.Collapsed;
        PortChanged(this, null);
    }
    private void PortChanged(object sender, TextChangedEventArgs? e)
    {
        if (selected == null || PortHint == null) return;
        if (selected.Port == 0 || data.Removed)
        {
            SavePort.IsEnabled = false;
            PortHint.Foreground = Brushes.SlateGray;
            PortHint.Text = data.Server == null ? Ui.L("Configure") :
                data.Directory == Agent.Replaced ? Ui.Message(data.Directory) :
                data.Removed ? Ui.L("AwaitAllow") :
                data.Directory == Agent.RejoinRequested ? Ui.L("RejoinId", data.Id[..12]) :
                data.Directory is "等待连接" or "等待主控上线" ? Ui.L("AwaitPort") : Ui.Message(data.Directory);
            return;
        }
        string issue = "";
        if (!int.TryParse(EditPort.Text, out int p) || p is < 1 or > 65535) issue = Ui.L("Range");
        else if (data.Devices.FirstOrDefault(x => x.Id != selected.Id && (x.Port == p || !selected.Self && !x.Self && x.LocalPort == p)) is { } taken)
            issue = Ui.L("BusyPort", p, taken.Name);
        else if (!selected.Self && (p == data.Settings.Target || (data.Server?.LegacyPorts ?? []).Contains(p))) issue = Ui.L("Reserved");
        SavePort.IsEnabled = issue == "" && selected.Port > 0 && p != (EditingPublishedPort ? selected.Port : selected.LocalPort) && !busy;
        PortHint.Foreground = string.IsNullOrEmpty(issue) && selected.Detail == "" ? Brushes.SlateGray : Brushes.Firebrick;
        string publishedHint = selected.PortUpdate switch
        {
            PortUpdateStatus.Pending => Ui.L("AwaitConfirm"),
            PortUpdateStatus.Confirmed => Ui.L("Confirmed", selected.Port),
            _ => Ui.L("RestartHint")
        };
        PortHint.Text = issue != "" ? issue : selected.Detail != "" ? Ui.Message(selected.Detail) : selected.Self ?
            Ui.L("SelfAddress", selected.Port, selected.Name) :
            EditingPublishedPort ? publishedHint :
            Ui.L("PeerAddress", selected.Address, selected.Name);
    }
    private async Task Run(Func<Task> action)
    {
        if (busy) return; busy = true; ShowNotice(""); IsEnabled = false;
        try { await action(); }
        catch (Exception e) { ShowNotice(Ui.Error(e), error: true); }
        finally { busy = false; IsEnabled = true; Refresh(); Detail(false); }
    }
    private static void Check(Response r) { if (!r.Ok) throw new AgentReplyException(r.Message); }
    private async void ApplyClick(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        int Number(TextBox box) => int.TryParse(box.Text, out int value) ? Values.Port(value) : throw new ClientException(ClientError.Integer);
        var s = (baseline ?? new ServerOptions("", 7000, "")) with
        {
            Host = Host.Text.Trim(),
            Port = Number(ServerPort),
            Token = Token.Password,
            Tls = Tls.IsChecked == true,
            Protocol = (string)((ComboBoxItem)Protocol.SelectedItem).Content
        };
        if (data.Server != null && s.Token == "" && (s.Host != data.Server.Host || s.Port != data.Server.Port)) throw new ClientException(ClientError.Reenter);
        var cfg = new Settings(Values.Name(MachineName.Text), Number(StartPort), Number(Target), Publish.IsChecked == true);
        var cd = new Command("settings", Settings: cfg, Server: s, MakeOwner: MakeOwner.IsChecked == true);
        // Keep the UI responsive while verifying frpc or persisting state.
        Check(await Task.Run(() => agent.Execute(cd)));
        bool enable = Auto.IsChecked == true, changed = enable != runtime.Autostart;
        if (changed || enable || disableLegacy)
        {
            try { await runtime.SetAutostart(enable); }
            catch (Exception error)
            {
                Auto.IsChecked = runtime.Autostart;
                UpdateAutoHelp();
                ShowNotice(Ui.L("SavedConnection", Ui.Error(error)), error: true);
                return;
            }
        }
        Navigate(DevicesPage); ShowNotice(changed ? enable ? Ui.L("BootEnabled") : Ui.L("BootDisabled") : Ui.L("Saved"));
    });
    private void ImportClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "FRP TOML (*.toml)|*.toml", CheckFileExists = true };
            if (dlg.ShowDialog(this) != true) return;
            baseline = TemplateImport.Read(dlg.FileName, file => MessageBox.Show(this, Ui.L("ReadFile", file),
                Ui.L("ImportTitle"), MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes);
            LoadServer(baseline);
            ShowNotice(Ui.L("Imported", baseline.LegacyPorts?.Length ?? 0));
        }
        catch (Exception error) { ShowNotice(Ui.Error(error), error: true); }
    }
    private async void PortClick(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (selected == null || !int.TryParse(EditPort.Text, out int port)) return;
        var row = selected;
        string op = row.Self ? "port" : EditingPublishedPort ? "assign-port" : "map";
        Check(await Task.Run(() => agent.Execute(new Command(op, row.Id, port))));
        Refresh(true);
        ShowNotice(op == "assign-port" ? Ui.L("Assigned", row.Name, port) : Ui.L("PortSaved"));
    });
    private async Task<int> Map(DeviceRow row)
    {
        var r = await Task.Run(() => agent.Execute(new Command("connect", row.Id))); Check(r); return r.Port;
    }
    private async void RowAction(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DeviceRow row) return;
        Devices.SelectedItem = row;
        if (row.ReplacementId is { } candidate)
        {
            if (MessageBox.Show(this, Ui.L("RejoinPrompt", row.Name, row.Port, candidate[..12]), Ui.L("RejoinReview"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            await Run(async () =>
            {
                Check(await Task.Run(() => agent.Execute(new Command("replace", row.Id, row.Port, ReplacementId: candidate))));
                Refresh(true);
            });
            return;
        }
        if (row.Self || row.PortConflict)
        {
            if (row.PortConflict && data.Owner && !row.Self) { LocalMappingOnly.IsChecked = true; Detail(true); }
            EditPort.Focus(); EditPort.SelectAll(); return;
        }
        await Run(async () =>
        {
            if (row.Live && row.Desktop == "未发布") throw new ClientException(ClientError.PeerPrivate);
            int port = await Map(row);
            var test = await Task.Run(() => agent.TestDesktop(row.Id)); Check(test);
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mstsc.exe")) { UseShellExecute = false };
            info.ArgumentList.Add("/v:127.0.0.1:" + port); Process.Start(info)?.Dispose();
        });
    }
    private async void CopyClick(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (selected == null || selected.Self) return;
        int port = await Map(selected); Clipboard.SetText("127.0.0.1:" + port); ShowNotice(Ui.L("Copied"));
    });
    private async void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (selected == null || selected.Self) return; var row = selected;
        if (MessageBox.Show(this, Ui.L("RemovePrompt", row.Name), Ui.L("RemoveTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await Run(async () => { Check(await Task.Run(() => agent.Execute(new Command("remove", row.Id)))); Refresh(true); });
    }
}

