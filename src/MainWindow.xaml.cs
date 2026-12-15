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
        SetCalendarLanguage();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Escape) return;
            if (probing != Guid.Empty) CancelProbeClick(this, e);
            else if (Managing && !busy) CloseManager();
            else return;
            e.Handled = true;
        };
        LanguagePicker.SelectedIndex = (int)Ui.Choice;
        TrayPanel = new TrayPanel();
        tray = new Forms.NotifyIcon();
        RefreshTray(ConnectionStatus.From(data));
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
        TrayPanel.OpenManagement.Click += (_, _) => { Restore(); Navigate(data.Server == null ? ServersPage : DevicesPage); };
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

    private void RefreshTray(ConnectionStatus connection)
    {
        var status = TrayStatus.From(data, connection);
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
        Navigate(data.Server == null ? ServersPage : DevicesPage);
        if (runtime.LegacyWorker) ShowNotice(Ui.L("LegacyWorker"), true);
        if (!awaitingUpdate) StartUpdates();
        else Shell.IsEnabled = false;
    }
    internal void Restore() { TrayPanel.Hide(); Show(); WindowState = WindowState.Normal; Activate(); }
    private void OnClosing(object? sender, CancelEventArgs e) { if (exiting) return; e.Cancel = true; Hide(); }
    private async Task Exit(bool clearData = false, bool updating = false)
    {
        if (componentBusy) { ShowNotice(Ui.L("FrpBusy")); return; }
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
        ClearOwnerWarning.Visibility = agent.View().Profiles.Any(x => x.Owner) ? Visibility.Visible : Visibility.Collapsed;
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
        var next = agent.View();
        bool changed = force || data.ActiveId != next.ActiveId || !data.Devices.SequenceEqual(next.Devices);
        data = next;
        RefreshComponent(next.Frpc);
        LocalName.Text = data.Settings.Name;
        string prefix = data.Alias.Length == 0 ? "" : data.Alias + " · ";
        var connection = ConnectionStatus.From(data);
        Network.Text = data.Server == null ? connection.Label : prefix + (data.Recovery == null ? Ui.Message(data.Network) : connection.Label);
        Network.ToolTip = connection.Detail.Length == 0 ? null : connection.Detail;
        SyncState.Text = data.Server == null ? connection.Detail : prefix + Ui.Message(data.Directory);
        RefreshTray(connection);
        EmptyDevices.Content = Ui.L(data.Profiles.Length == 0 ? "AddServer" : "GoServers");
        if (changed)
        {
            string? id = (Devices.SelectedItem as DeviceRow)?.Id;
            switching = true;
            Devices.ItemsSource = data.Devices;
            Devices.SelectedItem = data.Devices.FirstOrDefault(r => r.Id == id) ?? data.Devices.FirstOrDefault();
            switching = false;
            EmptyDevices.Visibility = data.Server == null ? Visibility.Visible : Visibility.Collapsed;
            ManageActive.IsEnabled = data.Server != null;
            ShowDevice();
        }
        RefreshCards(connection);
        if (Managing && editingId != Guid.Empty && editingId == data.ActiveId) RefreshManaged(data, force);
        RefreshLogs(force);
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
        if (Managing) return;
        void SelectPage(FrameworkElement content, Button button)
        {
            bool selected = page == content;
            content.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
            button.Background = selected ? System.Windows.Media.Brushes.LightBlue : Brushes.Transparent;
        }
        SelectPage(ServersPage, ServersNav);
        SelectPage(LogsPage, LogsNav);
        SelectPage(DevicesPage, DevicesNav);
        SelectPage(SettingsPage, SettingsNav);
        SelectPage(AboutPage, AboutNav);
        ResetClear();
        if (AssistPanel.Visibility != Visibility.Visible && download == null) ShowNotice("");
        if (page == LogsPage) RefreshLogs(true);
        if (page != SettingsPage || editingSettings) return;
        editingSettings = true;
        Days.Text = data.Retention.ToString();
        LogsPath.Text = Path.Combine(runtime.DataDirectory, "Logs");
        Auto.IsChecked = runtime.Autostart;
        DataPath.Text = runtime.DataDirectory;
        disableLegacy = false;
        UpdateSettingsText();
    }
    private void ShowNotice(string text, bool error = false)
    {
        if (Managing)
        {
            DialogNote.Foreground = error ? Brushes.SaddleBrown : Brushes.DarkGreen;
            DialogNote.Text = text;
            return;
        }
        pendingOffer = null;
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
            if (pendingOffer != null) Notice.Text = Ui.L("LanguageFailed");
            else ShowNotice(Ui.L("LanguageFailed"), error: true);
            return;
        }
        // Do not reload the form, submit a settings command or reconnect the agent.
        SetCalendarLanguage();
        UpdateSettingsText();
        RenderUpdate();
        Refresh(true);
        Devices.Items.Refresh();
        RemovedList.Items.Refresh();
        if (pendingOffer != null) RenderOffer(pendingOffer);
        else ShowNotice(Ui.L("LanguageSaved"));
    }
    private void UpdateSettingsText()
    {
        UpdateAutoHelp();
        TokenHint.Text = editingId != Guid.Empty ? Ui.L("KeepToken") : Ui.L("EnterToken");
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
        Sni.Text = s?.TlsName ?? "";
        Mux.IsChecked = s?.TcpMux ?? true;
        TlsFirst.IsChecked = s?.DisableCustomTlsFirstByte ?? true;
        Heart.IsChecked = s?.Scopes?.Contains("HeartBeats") == true;
        Work.IsChecked = s?.Scopes?.Contains("NewWorkConns") == true;
    }
    private void SettingsClick(object sender, RoutedEventArgs e) => Navigate(SettingsPage);
    private void AboutClick(object sender, RoutedEventArgs e) => Navigate(AboutPage);
    private async void AllowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: RemovedDevice device }) return;
        await Run(async () =>
        {
            await Send(new("readmit", device.Id, ProfileId: editingId));
            Refresh();
            ShowNotice(Ui.L("Allowed", device.DisplayName, device.ShortId));
        });
    }
    private void DevicesClick(object sender, RoutedEventArgs e) => Navigate(DevicesPage);
    private void SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!switching) ShowDevice(); }
    private void ShowDevice()
    {
        var row = Devices.SelectedItem as DeviceRow;
        DetailPanel.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
        if (row == null) return;
        DeviceTitle.Text = row.Name + "  ·  " + row.Connection;
        DeviceTitle.ToolTip = row.Connection;
        DeviceAddress.Text = row.Address + "   " + (row.PortConflict ? row.Explanation : row.AddressHint);
        DeviceAddress.ToolTip = row.Explanation.Length == 0 ? null : row.Explanation;
        Copy.IsEnabled = row.LocalPort > 0 && !row.PortConflict;
        OpenDesktop.IsEnabled = row.CanOpen;
        OpenDesktop.Visibility = row.Self ? Visibility.Collapsed : Visibility.Visible;
        OpenDesktop.DataContext = row;
    }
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
        Remove.Visibility = !selected.Self && data.Owner ? Visibility.Visible : Visibility.Collapsed;
        PortChanged(this, null);
    }
    private void PortChanged(object sender, TextChangedEventArgs? e)
    {
        if (selected == null || PortHint == null || !Managing || editingId != data.ActiveId) return;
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
        if (!int.TryParse(EditPort.Text, out int p) || !DesktopPorts.Allowed(p))
            issue = selected.OutsideRange && EditPort.Text.Length == 0 ? Ui.L("ChangeMapping") :
                DesktopPorts.Legacy(p) && p == (EditingPublishedPort ? selected.Port : selected.LocalPort)
                ? Ui.L("LegacyPort") : Ui.Message(DesktopPorts.Range);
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
        PortHint.Text = issue != "" ? issue : selected.Detail != "" || selected.OutsideRange ? selected.Explanation : selected.Self ?
            Ui.L("SelfAddress", selected.Port, selected.Name) :
            EditingPublishedPort ? publishedHint :
            Ui.L("PeerAddress", selected.Address, selected.Name);
    }
    private async Task Run(Func<Task> action)
    {
        if (busy || exiting) return;
        busy = true;
        ShowNotice("");
        Shell.IsEnabled = false;
        ServerOverlay.IsEnabled = false;
        try { await action(); }
        catch (Exception e) { ShowNotice(Ui.Error(e), error: true); }
        finally
        {
            busy = false;
            Shell.IsEnabled = !Managing;
            ServerOverlay.IsEnabled = true;
            if (!exiting) { Refresh(); if (Managing && editingId == data.ActiveId) Detail(false); }
        }
    }
    private static void Check(Response r) { if (!r.Ok) throw new AgentReplyException(r.Message); }
    private async void ApplyClick(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (!int.TryParse(Days.Text, out int days) || days is < 1 or > 99)
        {
            ShowNotice(Ui.Message("日志保留天数须为 1 至 99。"), true);
            return;
        }
        if (days != data.Retention) await Send(new("retention", Port: days));
        bool enable = Auto.IsChecked == true, changed = enable != runtime.Autostart;
        if (changed || enable || disableLegacy)
        {
            try { await runtime.SetAutostart(enable); }
            catch (Exception error)
            {
                Auto.IsChecked = runtime.Autostart;
                UpdateAutoHelp();
                ShowNotice(Ui.Error(error), error: true);
                return;
            }
        }
        editingSettings = false;
        Navigate(SettingsPage);
        ShowNotice(changed ? enable ? Ui.L("BootEnabled") : Ui.L("BootDisabled") : Ui.L("Saved"));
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
        await Send(new(op, row.Id, port, ProfileId: editingId));
        Refresh(true);
        ShowNotice(op == "assign-port" ? Ui.L("Assigned", row.Name, port) : Ui.L("PortSaved"));
    });
    private async Task<int> Map(DeviceRow row)
    {
        return (await Send(new("connect", row.Id, ProfileId: data.ActiveId))).Port;
    }
    private async void RowAction(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DeviceRow row) return;
        Devices.SelectedItem = row;
        if (row.PortConflict || row.ReplacementId != null) { await OpenManager(data.ActiveId, true); return; }
        if (!row.CanOpen) return;
        await Run(async () =>
        {
            Guid profile = data.ActiveId;
            int port = await Map(row);
            await Send(new("test", row.Id, ProfileId: profile));
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "mstsc.exe")) { UseShellExecute = false };
            info.ArgumentList.Add("/v:127.0.0.1:" + port); Process.Start(info)?.Dispose();
        });
    }
    private async void CopyClick(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (Devices.SelectedItem is not DeviceRow row) return;
        int port = row.Self ? row.Port : await Map(row);
        Clipboard.SetText("127.0.0.1:" + port);
        ShowNotice(Ui.L("Copied"));
    });
    private async void RemoveClick(object sender, RoutedEventArgs e)
    {
        if (selected == null || selected.Self) return; var row = selected;
        if (MessageBox.Show(this, Ui.L("RemovePrompt", row.Name), Ui.L("RemoveTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        await Run(async () => { await Send(new("remove", row.Id, ProfileId: editingId)); Refresh(true); });
    }
}

