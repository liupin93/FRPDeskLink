using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;

namespace DeskLink;

public partial class MainWindow
{
    private readonly UpdateFeed? updateFeed;
    internal Version UpdateBaseline { get; init; } = UpdateFeed.Current;
    private CancellationTokenSource updatesLifetime = new();
    private CancellationTokenSource? download;
    private Task? installTask;
    private UpdateRelease? available;
    private UpdateProgress? updateProgress;
    private bool checking;
    private sealed record UpdateOffer(Func<string> Reason, bool Full, bool ViaGroup);
    private UpdateOffer? pendingOffer;
    private string? updateFeedback;

    private void StartUpdates(bool continueMigration = false)
    {
        if (updateFeed == null) return;
        if (agent is BackgroundClient client) _ = client.ServeUpdates(updateFeed.FetchForPeer, updatesLifetime.Token);
        Dispatcher.BeginInvoke(() => { if (!exiting) _ = MonitorUpdates(continueMigration); });
    }

    private async Task MonitorUpdates(bool continueMigration)
    {
        var token = updatesLifetime.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                bool online = await CheckUpdates(false, token);
                if (continueMigration && online && available != null && !busy && !exiting && download == null)
                    await StartUpdate(updateFeed!, available, false);
                continueMigration = false;
                await Task.Delay(online ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(15), token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task<bool> CheckUpdates(bool manual, CancellationToken token, UpdateFeed? via = null)
    {
        if (checking || download != null || updateFeed == null || !manual && AssistPanel.IsVisible) return true;
        checking = true;
        updateFeedback = null;
        if (manual) ShowNotice("");
        RenderUpdate();
        try
        {
            var release = await (via ?? updateFeed).LatestComponents(UpdateBaseline, token);
            token.ThrowIfCancellationRequested();
            available = release;
            if (manual && release == null) updateFeedback = "UpToDate";
            return true;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
        {
            if (manual && !token.IsCancellationRequested)
            {
                updateFeedback = "UpdateOffline";
                if (via == null) OfferHelp(() => Ui.L("UpdateLookupFailed"));
                else ShowNotice(Ui.L("UpdatePeerFailed"), true);
            }
            return false;
        }
        finally
        {
            checking = false;
            if (!exiting) RenderUpdate();
        }
    }

    internal void OfferHelp(Func<string> message)
    {
        if (UpdateFeed.Helpers(agent).Length > 0) ShowOffer(new(message, false, true));
        else ShowOffer(new(() => message() + " " + Ui.L("AssistMissing"), true, false));
    }

    private void ShowOffer(UpdateOffer offer)
    {
        if (offer.Full && available?.Index == null) { ShowNotice(offer.Reason(), true); return; }
        pendingOffer = offer;
        RenderOffer(offer);
        AssistPanel.Visibility = Visibility.Visible;
        CancelAssist.Focus();
    }

    // Language changes must not dismiss the question or initiate another request.
    private void RenderOffer(UpdateOffer offer)
    {
        Notice.Foreground = Brushes.SaddleBrown;
        Notice.Text = offer.Reason();
        if (offer.Full && available?.Index is { } index)
        {
            AssistPrompt.Text = Ui.L("FullPrompt", index.Version, Math.Ceiling(index.Full.Size / 1048576d));
            AssistDetail.Text = Ui.L(offer.ViaGroup ? "FullGroup" : "FullHint");
            RequestAssist.Content = Ui.L("FullButton");
            return;
        }
        bool check = available == null;
        AssistPrompt.Text = check ? Ui.L("AssistCheck") : Ui.L("AssistUpdate", available!.Version);
        AssistDetail.Text = Ui.L(check ? "AssistCheckHint" : "AssistUpdateHint");
        RequestAssist.Content = Ui.L(check ? "AssistCheckButton" : "AssistUpdateButton");
    }

    private void CancelAssistClick(object sender, RoutedEventArgs e)
    {
        pendingOffer = null;
        AssistPanel.Visibility = Visibility.Collapsed;
        UpdateButton.Focus();
    }

    private async void RequestAssistClick(object sender, RoutedEventArgs e)
    {
        if (exiting || busy || checking || download != null || !AssistPanel.IsVisible) return;
        if (pendingOffer is { Full: true } offer && available != null)
        {
            await StartUpdate(offer.ViaGroup ? new UpdateFeed(group: agent) : updateFeed!, available, offer.ViaGroup, true);
            return;
        }
        if (UpdateFeed.Helpers(agent).Length == 0)
        {
            ShowNotice(Ui.L("AssistMissing"), true);
            return;
        }
        // Consent belongs to this operation only. Retries and scheduled checks stay local.
        var via = new UpdateFeed(group: agent);
        if (available == null) await CheckUpdates(true, updatesLifetime.Token, via);
        else await StartUpdate(via, available, assisted: true);
    }

    private async void UpdateClick(object sender, RoutedEventArgs e)
    {
        if (exiting || busy || checking || updateFeed == null) return;
        if (download != null) { download.Cancel(); return; }
        if (available == null) { await CheckUpdates(true, updatesLifetime.Token); return; }
        await StartUpdate(updateFeed, available, assisted: false);
    }

    private async Task StartUpdate(UpdateFeed feed, UpdateRelease target, bool assisted, bool full = false)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(updatesLifetime.Token);
        download = cancel;
        updateFeedback = null;
        ShowNotice("");
        DevicesPage.IsEnabled = SettingsPage.IsEnabled = false;
        updateProgress = new(UpdateStep.Measuring);
        RenderUpdate();
        var progress = new Progress<UpdateProgress>(value =>
        {
            if (exiting || download != cancel) return;
            updateProgress = value;
            RenderUpdate();
        });
        try
        {
            if (!assisted && !full)
            {
                // Refresh stale mirror choices, but never silently install a different version.
                UpdateRelease? fresh;
                try { fresh = await feed.LatestComponents(UpdateBaseline, cancel.Token); }
                catch (HttpRequestException) { fresh = target; }
                cancel.Token.ThrowIfCancellationRequested();
                if (fresh != null && fresh.Version >= target.Version)
                {
                    available = fresh;
                    if (target.Version != fresh.Version || target.Blob != fresh.Blob || target.Index?.InstallHash != fresh.Index?.InstallHash)
                    {
                        ShowNotice(Ui.L("UpdateChanged"));
                        return;
                    }
                    target = fresh;
                }
            }
            installTask = UpdateInstall.Prepare(feed, target, runtime, progress, cancel.Token, full);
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
            if (full && error is DownloadFailed or OperationCanceledException)
                ShowNotice(Ui.L("UpdateFailed"), true);
            else if (assisted && error is DownloadFailed or OperationCanceledException)
                ShowOffer(new(() => Ui.L("UpdatePeerFailed"), true, true));
            else if (error is DownloadFailed failed)
                OfferHelp(() => string.Join(" · ", failed.Failures.Select(f =>
                    $"{SourceName(f.Key)}  {FailureText(f.Value)}")));
            else if (error is OperationCanceledException && updateProgress?.Step is UpdateStep.Measuring or UpdateStep.Downloading)
                OfferHelp(() => Ui.L("UpdateTimeout"));
            else ShowNotice(error switch
            {
                UnauthorizedAccessException => Ui.L("UpdateReadOnly"),
                InvalidDataException => Ui.L("UpdateRejected"),
                IOException => Ui.Error(error),
                _ => Ui.L("UpdateFailed")
            }, error: true);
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

    private static string SourceName(Mirror source) => source switch
    {
        Mirror.Peer => Ui.L("AssistSource"),
        Mirror.GitHubApi => "GitHub API",
        _ => source.ToString()
    };

    private static string FailureText(Exception error) => error switch
    {
        InvalidDataException => Ui.L("UpdateInvalid"),
        OperationCanceledException => Ui.L("UpdateTimeout"),
        HttpRequestException { StatusCode: HttpStatusCode.ProxyAuthenticationRequired } or
            HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError } => Ui.L("UpdateProxy"),
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized } => Ui.L("UpdateLogin"),
        HttpRequestException { StatusCode: { } code } => $"HTTP {(int)code}",
        _ => Ui.L("UpdateNetwork")
    };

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
        try
        {
            if (agent is ProfileManager local) local.CommitUpgrade(UpdateInstall.Acknowledge);
            else UpdateInstall.Acknowledge();
        }
        catch (Exception)
        {
            await Exit(updating: true);
            return;
        }
        if (agent is ProfileManager manager && runtime.Autostart)
        {
            try { await Task.Run(manager.RefreshUserArchive); }
            catch (Exception error) { ShowNotice(Ui.Error(error), true); }
        }
        Shell.IsEnabled = true;
        await UpdateInstall.CleanAfterUpdate(id);
        if (!exiting) StartUpdates(!restored && UpdateFeed.Current == new Version(1, 7, 5));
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
        UpdateButton.ToolTip = updateProgress?.Helper is { } helper ? Ui.L("AssistedBy", helper) :
            Ui.L(updateProgress != null ? "CancelDownload" : highlight ? "UpdateWarning" : "CheckUpdate");
        UpdateTitle.Text = updateProgress == null
            ? highlight ? Ui.L("NewVersion", available!.Version) : "v" + UpdateFeed.Current
            : updateProgress is { Step: UpdateStep.Downloading, Component: { } part } ?
                Ui.L(part switch { "runtime" => "DownloadRuntime", "frpc" => "DownloadFrpc", "full" => "DownloadFull", _ => "DownloadApp" })
                : Ui.L(updateProgress.Step.ToString());
        UpdateCaption.Text = updateProgress switch
        {
            { Step: UpdateStep.Downloading, Source: { } source, Percent: var p } => p < 0 ? SourceName(source) : $"{SourceName(source)} · {p}%",
            { Step: UpdateStep.Installing } => "",
            not null => Ui.L("CancelDownload"),
            _ => Ui.L(checking ? "CheckingUpdate" : updateFeedback ?? action)
        };
    }
}
