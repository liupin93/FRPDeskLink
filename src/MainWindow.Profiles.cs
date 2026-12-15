using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace DeskLink;

public partial class MainWindow
{
    private Guid editingId, probing;
    private Snapshot? managed;
    private bool Managing => ServerOverlay.Visibility == Visibility.Visible;
    private sealed record Card(Guid Id, string Alias, string Host, string Transport, string Local, string Total,
        ConnectionStatus Status, string Toggle, string Fill, string Stroke);

    private void ServersClick(object sender, RoutedEventArgs e) => Navigate(ServersPage);

    private async void EmptyDevicesClick(object sender, RoutedEventArgs e)
    {
        Navigate(ServersPage);
        if (data.Profiles.Length == 0) await OpenManager(Guid.Empty);
    }

    private void CardsResized(object sender, SizeChangedEventArgs e)
    {
        int columns = e.NewSize.Width >= 690 ? 2 : 1;
        Cards.Tag = columns;
        AddCard.Width = Math.Max(0, e.NewSize.Width / columns - 10);
    }

    private void RefreshCards(ConnectionStatus active)
    {
        var disabled = new ConnectionStatus(ConnectionTone.Idle, Ui.L("Disabled"));
        var cards = data.Profiles.Select(profile =>
        {
            bool on = profile.Id == data.ActiveId;
            var s = profile.Server;
            string role = Ui.L(profile.Owner ? "Controller" : "TrayClient");
            string total = on && !data.Removed && !data.WaitingForRegistration && data.Network == "FRP 已连接" && !data.Devices.Any(d => d.Status == "状态未知")
                ? Ui.L("OnlineTotal", data.Devices.Count(x => x.Live && x.Port > 0), profile.Registered)
                : Ui.L("RegisteredTotal", profile.Registered);
            return new Card(profile.Id, profile.DisplayAlias, s.Host,
                $"{s.Protocol.ToUpperInvariant()}  ·  {s.Port}  ·  " + (s.Tls ? "TLS" : Ui.L("NoTls")),
                Ui.L("ThisPc") + "   " + profile.Settings.Name + "  ·  " + role, total, on ? active : disabled,
                Ui.L(on ? "Deactivate" : "Activate"), on ? "#EBF4FF" : "White", on ? "#609DE4" : "#D7E0EB");
        }).ToArray();
        if (Cards.ItemsSource is not Card[] old || !old.SequenceEqual(cards)) Cards.ItemsSource = cards;
    }

    private async Task<Response> Send(Command cmd)
    {
        var result = await Task.Run(() => agent.Execute(cmd));
        Check(result);
        return result;
    }

    private async void AddClick(object sender, RoutedEventArgs e) => await OpenManager(Guid.Empty);
    private async void ManageClick(object sender, RoutedEventArgs e) => await OpenManager(((Card)((Button)sender).DataContext).Id);
    private async void OpenActiveClick(object sender, RoutedEventArgs e) => await OpenManager(data.ActiveId, true);

    private Task OpenManager(Guid id, bool devices = false) => Run(async () =>
    {
        var profile = data.Profiles.FirstOrDefault(x => x.Id == id);
        bool active = profile != null && id == data.ActiveId;
        var view = profile == null ? new Snapshot("", new(Environment.MachineName), null, "", "", false, false, [], [], "") :
            active ? data : (await Send(new("cached", ProfileId: id))).Cached!;
        editingId = id;
        ServerName.Text = profile?.DisplayAlias ?? "";
        DialogTitle.Text = profile == null ? Ui.L("AddServer") : profile.DisplayAlias + "  ·  " + Ui.L("ManageServer");
        DialogNote.Text = "";
        baseline = profile?.Server;
        LoadServer(baseline);
        MachineName.Text = view.Settings.Name;
        IdentityText.Text = profile?.DeviceId ?? Ui.L("AfterSave");
        StartPort.Text = view.Settings.Start.ToString();
        StartHint.Text = Ui.L(DesktopPorts.Legacy(view.Settings.Start) ? "LegacyStart" : "StartHint");
        Target.Text = view.Settings.Target.ToString();
        Publish.IsChecked = view.Settings.Publish;
        MakeOwner.IsChecked = false;
        DeleteServer.Visibility = profile == null ? Visibility.Collapsed : Visibility.Visible;
        DeleteServer.IsEnabled = !active;
        AdminTab.IsEnabled = profile != null;
        ManagerTabs.SelectedIndex = devices ? 2 : 0;
        ServerOverlay.Visibility = Visibility.Visible;
        UpdateSettingsText();
        RefreshManaged(view, true);
        if (devices && Devices.SelectedItem is DeviceRow row)
            ManagedDevices.SelectedItem = ManagedDevices.Items.OfType<DeviceRow>().FirstOrDefault(d => d.Id == row.Id);
        _ = Dispatcher.InvokeAsync(() => { if (devices) ManagedDevices.Focus(); else ServerName.Focus(); });
    });

    private void RefreshManaged(Snapshot view, bool force)
    {
        bool live = editingId != Guid.Empty && editingId == data.ActiveId;
        bool changed = force || managed == null || managed.Owner != view.Owner || managed.Directory != view.Directory ||
            !managed.Devices.SequenceEqual(view.Devices) || !managed.RemovedDevices.SequenceEqual(view.RemovedDevices);
        managed = view;
        if (!changed) return;
        ShowRole(view);
        AdminHint.Text = live ? Ui.L("RegisteredTotal", view.Devices.Count(x => x.Port != 0)) + "  ·  " + Ui.Message(view.Directory) : Ui.L("InactiveHint");
        EditLocal.Content = Ui.L("PublishedPort") + "   " + (view.Devices.FirstOrDefault()?.Advertised ?? "—") + "   ›";
        EditLocal.IsEnabled = live;
        var previous = selected;
        switching = true;
        ManagedDevices.ItemsSource = view.Devices.Select(d => d with { CanAssign = view.Owner || d.Self }).ToArray();
        selected = ManagedDevices.Items.OfType<DeviceRow>().FirstOrDefault(x => x.Id == previous?.Id) ?? ManagedDevices.Items.OfType<DeviceRow>().FirstOrDefault();
        ManagedDevices.SelectedItem = selected;
        switching = false;
        DeviceTools.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        ManagedDevices.Columns[^1].Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        RemovedSection.Visibility = view.Owner ? Visibility.Visible : Visibility.Collapsed;
        RemovedList.ItemsSource = view.RemovedDevices;
        RemovedAction.Visibility = live ? Visibility.Visible : Visibility.Collapsed;
        RemovedList.Visibility = view.RemovedDevices.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RemovedHelp.Text = view.RemovedDevices.Length == 0 ? Ui.L("NoRemoved") : Ui.L("RemovedHelp", view.RemovedDevices.Length);
        if (!live) return;
        if (previous?.Id != selected?.Id) LocalMappingOnly.IsChecked = false;
        Detail(force || previous?.Id != selected?.Id || previous?.LocalPort != selected?.LocalPort || previous?.Port != selected?.Port);
    }

    private void ManagedChanged(object sender, SelectionChangedEventArgs e)
    {
        if (switching || editingId != data.ActiveId) return;
        selected = ManagedDevices.SelectedItem as DeviceRow;
        LocalMappingOnly.IsChecked = false;
        Detail(true);
    }
    private void EditLocalClick(object sender, RoutedEventArgs e)
    {
        ManagerTabs.SelectedIndex = 2;
        ManagedDevices.SelectedIndex = 0;
        EditPort.Focus(); EditPort.SelectAll();
    }
    private async void ManageRow(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: DeviceRow row } || editingId != data.ActiveId) return;
        ManagedDevices.SelectedItem = row;
        if (row.ReplacementId is not { } candidate)
        {
            if (row.PortConflict && data.Owner && !row.Self) LocalMappingOnly.IsChecked = true;
            EditPort.Focus(); EditPort.SelectAll();
            return;
        }
        if (MessageBox.Show(this, Ui.L("RejoinPrompt", row.Name, row.Port, candidate[..12]), Ui.L("RejoinReview"),
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes)
            await Run(async () => await Send(new("replace", row.Id, row.Port, ReplacementId: candidate, ProfileId: editingId)));
    }

    private void CloseProfileClick(object sender, RoutedEventArgs e) => CloseManager();
    private void CloseManager()
    {
        ServerOverlay.Visibility = Visibility.Collapsed;
        Shell.IsEnabled = !busy;
        Token.Clear(); baseline = null;
        managed = null; selected = null; editingId = Guid.Empty;
        RemovedSection.IsExpanded = false; LocalMappingOnly.IsChecked = false;
    }
    private static int Number(TextBox box) => int.TryParse(box.Text, out int n) ? Values.Port(n) : throw new ClientException(ClientError.Integer);
    private ServerOptions ReadServer()
    {
        List<string> scopes = [];
        if (Heart.IsChecked == true) scopes.Add("HeartBeats");
        if (Work.IsChecked == true) scopes.Add("NewWorkConns");
        var previous = baseline?.Scopes;
        return new(Host.Text.Trim(), Number(ServerPort), Token.Password, (string)((ComboBoxItem)Protocol.SelectedItem).Content,
            Tls.IsChecked == true, Sni.Text.Trim(), Mux.IsChecked == true, TlsFirst.IsChecked == true,
            scopes.ToHashSet().SetEquals(previous ?? []) ? previous : scopes.ToArray(), baseline?.LegacyPorts);
    }

    private async Task<Guid> Probe(Guid id, ServerOptions? server = null)
    {
        probing = Guid.NewGuid();
        ProbePanel.Visibility = Visibility.Visible;
        CancelProbe.IsEnabled = true;
        CancelProbe.Focus();
        var timer = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var answer = await Task.Run(() => agent.Execute(new("probe", ProfileId: id, Server: server, ProbeId: probing)));
            ShowNotice(answer.Ok ? Ui.L("Passed", answer.Port) : Ui.Message(answer.Message) + $" ({timer.ElapsedMilliseconds} ms)", !answer.Ok);
            return answer.Ok ? probing : Guid.Empty;
        }
        finally { probing = Guid.Empty; ProbePanel.Visibility = Visibility.Collapsed; }
    }
    private async void CancelProbeClick(object sender, RoutedEventArgs e)
    {
        CancelProbe.IsEnabled = false;
        try { await agent.Execute(new("cancel-probe", ProbeId: probing)); }
        catch (Exception error) { ShowNotice(Ui.Error(error), true); }
    }
    private async void TestDraftClick(object sender, RoutedEventArgs e) => await Run(async () => { await Probe(editingId, ReadServer()); });
    private async void TestCardClick(object sender, RoutedEventArgs e) =>
        await Run(async () => { await Probe(((Card)((Button)sender).DataContext).Id); });

    private bool CanChange()
    {
        if (download == null && installTask == null) return true;
        ShowNotice(Ui.L("UpdateBusy"), true);
        return false;
    }

    private bool ConfirmChange(Snapshot current, string target, bool tested)
    {
        if (current.ActiveId == Guid.Empty) return true;
        string text = current.Alias + "  →  " + target + "\n\n" + (tested ? Ui.L("TargetTested") + "\n" : "") +
            ImpactText(current);
        return MessageBox.Show(this, text, Ui.L("ManageServer"), MessageBoxButton.OKCancel, MessageBoxImage.Warning,
            MessageBoxResult.Cancel) == MessageBoxResult.OK;
    }

    private static string ImpactText(Snapshot current)
    {
        string Peer(string id) => current.Devices.FirstOrDefault(x => x.Id == id)?.Name ?? Ui.L("Unknown");
        var impact = ProfileManager.Affected(current).Select(line =>
        {
            var pair = line.Split('|', 2);
            return pair[0] switch
            {
                "help" => Ui.L("StopHelp", pair[1]),
                "in" => Peer(pair[1]) + " → " + Ui.L("ThisPc"),
                _ => Ui.L("ThisPc") + " → " + Peer(pair[1])
            };
        }).ToArray();
        return Ui.L("Disconnect") + (impact.Length > 0 ? "\n\n• " + string.Join("\n• ", impact) : "");
    }

    private async void ToggleClick(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (!CanChange()) return;
        var card = (Card)((Button)sender).DataContext;
        bool stop = card.Id == data.ActiveId;
        var proof = stop ? Guid.Empty : await Probe(card.Id);
        if (!stop && proof == Guid.Empty) return;
        var current = agent.View();
        if (!ConfirmChange(current, stop ? Ui.L("Disabled") : card.Alias, !stop)) return;
        ShowNotice(Ui.L("Applying"));
        await Send(new(stop ? "deactivate" : "activate", ProfileId: card.Id, ProbeId: proof,
            ExpectedActive: current.ActiveId, Impact: ProfileManager.Affected(current)));
        ShowNotice(Ui.L("Saved"));
    });

    private async void SaveProfileClick(object sender, RoutedEventArgs e) => await Run(async () =>
    {
        if (!CanChange()) return;
        var profile = data.Profiles.FirstOrDefault(x => x.Id == editingId);
        var server = ReadServer();
        if (!int.TryParse(StartPort.Text, out int start)) throw new InvalidDataException(DesktopPorts.Start);
        DesktopPorts.ValidateStart(start, profile?.Settings.Start);
        var cfg = new Settings(Values.Name(MachineName.Text), start, Number(Target), Publish.IsChecked == true);
        bool changed = profile == null || !ProfileManager.Same(server, profile.Server);
        var proof = changed ? await Probe(editingId, server) : Guid.Empty;
        if (changed && proof == Guid.Empty) { ManagerTabs.SelectedIndex = 0; return; }
        var current = agent.View();
        bool owner = MakeOwner.IsChecked == true;
        if (profile != null && editingId == current.ActiveId && (changed || owner || profile.Settings.Publish &&
            (!cfg.Publish || cfg.Target != profile.Settings.Target)) && !ConfirmChange(current, ServerName.Text, changed)) return;
        ShowNotice(Ui.L("Applying"));
        string alias = profile != null && ServerName.Text.Trim() == profile.DisplayAlias ? profile.Alias : ServerName.Text;
        await Send(new("save-profile", ProfileId: editingId, Alias: alias, Server: server, Settings: cfg,
            MakeOwner: owner, ProbeId: proof, ExpectedActive: current.ActiveId, Impact: ProfileManager.Affected(current)));
        CloseManager();
        ShowNotice(Ui.L(profile == null ? "SavedInactive" : "Saved"));
    });

    private async void DeleteClick(object sender, RoutedEventArgs e)
    {
        var profile = data.Profiles.SingleOrDefault(p => p.Id == editingId);
        if (profile == null || profile.Id == data.ActiveId) return;
        if (MessageBox.Show(this, Ui.L("DeletePrompt", profile.DisplayAlias) + (profile.Owner ? "\n" + Ui.L("ClearOwner") : ""),
            Ui.L("DeleteServer"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Run(async () =>
        {
            await Send(new("delete-profile", ProfileId: profile.Id));
            CloseManager();
            await Task.Run(runtime.RefreshUserArchive);
            ShowNotice(Ui.L("Deleted"));
        });
    }
}
