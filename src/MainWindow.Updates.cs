using System.Windows;
using System.Windows.Media;

namespace DeskLink;

public partial class MainWindow
{
    private readonly UpdateFeed? updateFeed;
    private CancellationTokenSource updatesLifetime = new();
    private CancellationTokenSource? download;
    private Task? installTask;
    private UpdateRelease? available;
    private UpdateProgress? updateProgress;
    private bool checking;
    private string? updateFeedback;

    private async Task MonitorUpdates()
    {
        var token = updatesLifetime.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                bool online = await CheckUpdates(false, token);
                await Task.Delay(online ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(15), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task<bool> CheckUpdates(bool manual, CancellationToken token)
    {
        if (checking || download != null || updateFeed == null) return true;
        checking = true;
        updateFeedback = null;
        RenderUpdate();
        try
        {
            var release = await updateFeed.Latest(UpdateFeed.Current, token);
            token.ThrowIfCancellationRequested();
            available = release;
            if (manual && release == null) updateFeedback = "UpToDate";
            return true;
        }
        catch (Exception e) when (e is System.Net.Http.HttpRequestException or OperationCanceledException)
        {
            if (manual && !token.IsCancellationRequested) updateFeedback = "UpdateOffline";
            return false;
        }
        finally
        {
            checking = false;
            if (!exiting) RenderUpdate();
        }
    }

    private async void UpdateClick(object sender, RoutedEventArgs e)
    {
        if (exiting || busy || checking || updateFeed == null) return;
        if (download != null) { download.Cancel(); return; }
        if (available == null) { await CheckUpdates(true, updatesLifetime.Token); return; }
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(updatesLifetime.Token);
        download = cancel;
        updateFeedback = null;
        DevicesPage.IsEnabled = SettingsPage.IsEnabled = false;
        var progress = new Progress<UpdateProgress>(value =>
        {
            if (exiting || download != cancel) return;
            updateProgress = value;
            RenderUpdate();
        });
        try
        {
            installTask = UpdateInstall.Prepare(updateFeed, available, runtime, progress, cancel.Token);
            await installTask;
            if (exiting) return;
            updateProgress = new(UpdateStep.Installing);
            RenderUpdate();
            await Exit(updating: true);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception error)
        {
            updateFeedback = "UpdateRetry";
            ShowNotice(Ui.L(error switch
            {
                UnauthorizedAccessException => "UpdateReadOnly",
                InvalidDataException or System.Net.Http.HttpRequestException { InnerException: InvalidDataException } => "UpdateRejected",
                _ => "UpdateFailed"
            }), error: true);
        }
        finally
        {
            download = null;
            updateProgress = null;
            installTask = null;
            if (!exiting)
            {
                DevicesPage.IsEnabled = SettingsPage.IsEnabled = true;
                RenderUpdate();
            }
        }
    }

    internal async Task FinishUpdate(Guid id, bool restored, bool requireOnline, bool checkBoot)
    {
        if (requireOnline)
        {
            UpdateButton.IsEnabled = false;
            ShowNotice(Ui.L("UpdateConnecting"));
            for (int i = 0; i < 90 && !exiting; ++i)
            {
                var view = agent.View();
                if (view.Network == "FRP 已连接" && (!view.Settings.Publish || view.Devices[0].Port == 0 ||
                    view.Devices[0].Desktop == "已发布")) break;
                await Task.Delay(500);
                if (i == 89)
                {
                    // The waiting helper restores both copies when startup is not acknowledged.
                    await Exit(updating: true);
                    return;
                }
            }
            if (exiting) return;
            UpdateButton.IsEnabled = true;
        }
        ShowNotice(Ui.L(checkBoot ? "UpdateBootFailed" : restored ? "UpdateRestored" : "UpdateComplete", UpdateFeed.Current), restored);
        await UpdateInstall.Acknowledge(id);
    }

    private void RenderUpdate()
    {
        if (updateFeed == null) return;
        bool highlight = available != null;
        UpdateButton.Visibility = Visibility.Visible;
        UpdateButton.IsEnabled = !checking && updateProgress?.Step != UpdateStep.Installing;
        UpdateButton.Background = UpdateButton.BorderBrush = highlight ? (Brush)FindResource("Blue") : Brushes.Transparent;
        UpdateButton.Foreground = highlight ? Brushes.White : LocalName.Foreground;
        UpdateBar.Visibility = updateProgress == null ? Visibility.Collapsed : Visibility.Visible;
        UpdateBar.IsIndeterminate = updateProgress is { Percent: < 0 };
        UpdateBar.Value = Math.Max(0, updateProgress?.Percent ?? 0);
        string action = highlight ? "GetUpdate" : "CheckUpdate";
        UpdateButton.ToolTip = Ui.L(updateProgress != null ? "CancelDownload" : highlight ? "UpdateWarning" : "CheckUpdate");
        UpdateTitle.Text = updateProgress == null
            ? highlight ? Ui.L("NewVersion", available!.Version) : "v" + UpdateFeed.Current
            : Ui.L(updateProgress.Step.ToString());
        UpdateCaption.Text = updateProgress switch
        {
            { Step: UpdateStep.Downloading, Source: { } source, Percent: var p } => p < 0 ? source.ToString() : $"{source} · {p}%",
            { Step: UpdateStep.Installing } => "",
            not null => Ui.L("CancelDownload"),
            _ => Ui.L(checking ? "CheckingUpdate" : updateFeedback ?? action)
        };
    }
}
