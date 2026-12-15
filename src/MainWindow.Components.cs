using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace DeskLink;

public partial class MainWindow
{
    private bool componentBusy;

    private void RefreshComponent(FrpcStatus? status)
    {
        ImportFrp.IsEnabled = status != null && download == null;
        ResetFrp.IsEnabled = status?.Manual == true && download == null;
        FrpSelectedVersion.Text = status?.Selected.Version.ToString() ?? "—";
        FrpBundledVersion.Text = status?.Bundled.ToString() ?? "—";
        string source = status == null ? "" : Ui.L(status.Manual ? "FrpManual" : "FrpBundled");
        FrpOrigin.Text = status == null ? "" : Ui.L("FrpSource", source);
        string health = status == null ? Ui.L("Unknown") : Ui.L(status.Running ? "FrpRunning" : "FrpStopped");
        FrpHealth.Text = (status?.RolledBack == true ? Ui.L("FrpFallback") + " · " : "") + health;
        FrpHealth.Foreground = status?.RolledBack == true ? Brushes.SaddleBrown :
            status?.Running == true ? Brushes.SeaGreen : Brushes.SlateGray;
        AboutPage.ClientLabel.Text = status == null ? health :
            $"{status.Selected.Version} · {source} · {health}";
    }

    private async void ImportFrpClick(object sender, RoutedEventArgs e) => await ChangeComponent(false);
    private async void ResetFrpClick(object sender, RoutedEventArgs e) => await ChangeComponent(true);

    private Task ChangeComponent(bool restore) => Run(async () =>
    {
        var before = agent.View();
        if (download != null || before.Frpc is not { } status || restore && !status.Manual) return;
        if (!restore && agent is BackgroundClient && !runtime.Autostart)
        {
            ShowNotice(Ui.L("FrpWorkerClosing"), true);
            return;
        }
        componentBusy = true;
        try
        {
            FrpcFile? candidate = null;
            if (!restore)
            {
                var input = new OpenFileDialog { Title = Ui.L("FrpImport"), Filter = "FRP ZIP / frpc.exe|*.zip;*.exe" };
                if (input.ShowDialog(this) != true) return;
                string? server = null;
                if (Path.GetExtension(input.FileName).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    var second = new OpenFileDialog
                    {
                        Title = Ui.L("FrpPair"), Filter = "frps.exe|*.exe",
                        InitialDirectory = Path.GetDirectoryName(input.FileName), FileName = "frps.exe"
                    };
                    if (second.ShowDialog(this) != true) return;
                    server = second.FileName;
                }
                FrpImport pair;
                try { pair = await Task.Run(() => FrpImport.Open(input.FileName, server)); }
                catch (Exception) { ShowNotice(Ui.L("FrpInvalid"), true); return; }
                using (pair)
                {
                    if (MessageBox.Show(this, Ui.L("FrpTrust", pair.ClientHash, pair.ServerHash), Ui.L("FrpManage"),
                        MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
                    ShowNotice(Ui.L("FrpLocalTest"));
                    try { candidate = await Task.Run(() => pair.Check(status.Selected.Version)); }
                    catch (FrpCheckException error) { ShowNotice(error.Message, true); return; }
                    catch (Exception) { ShowNotice(Ui.L("FrpLocalFailed"), true); return; }
                    await Task.Run(() => FrpcComponents.Stage(runtime.DataDirectory, pair.Client, candidate.Hash));
                }
                if (runtime.Autostart || agent is BackgroundClient)
                    await BootTask.AuthorizeComponent(candidate.Hash, status.Manual ? status.Selected.Hash : null);
            }

            ShowNotice(Ui.L("FrpLoginTest"));
            var request = new Command("frpc-probe", ExpectedActive: before.ActiveId,
                ProbeId: Guid.NewGuid(), Component: candidate);
            await Send(request);
            var current = agent.View();
            var target = candidate?.Version ?? status.Bundled;
            string text = Ui.L("FrpSwitch", status.Selected.Version, target) + "\n\n" +
                (current.Server == null ? Ui.L("FrpOffline") : current.Alias + "\n" + ImpactText(current));
            if (MessageBox.Show(this, text, Ui.L("FrpManage"), MessageBoxButton.OKCancel,
                MessageBoxImage.Warning, MessageBoxResult.Cancel) != MessageBoxResult.OK)
            {
                ShowNotice("");
                return;
            }
            ShowNotice(Ui.L("FrpBusy"));
            await Send(request with { Op = "frpc-apply", Impact = ProfileManager.Affected(current) });
            ShowNotice(Ui.L("FrpDone", target));
        }
        finally
        {
            componentBusy = false;
            if (agent.View().Frpc is { } after)
                try { FrpcComponents.Clean(runtime.DataDirectory, after.Selected.Hash, after.PreviousHash); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
    });
}
