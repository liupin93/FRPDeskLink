using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using DeskLink;

internal static partial class Checks
{
    private static async Task TestUpdateBridge(IAgent worker, Agent peer, string root, CancellationToken token)
    {
        // The headless fixture has no MainWindow timer. Refresh the cached IPC
        // snapshot just as the tray does while the first presence replies arrive.
        var client = (BackgroundClient)worker;
        using (var ready = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            ready.CancelAfter(TimeSpan.FromSeconds(30));
            do
            {
                await client.Poll();
                if (UpdateFeed.Helpers(client).Any(d => d.Id == peer.Id) &&
                    UpdateFeed.Helpers(peer).Any(d => d.Id == client.Id)) break;
                await Task.Delay(300, ready.Token);
            } while (true);
            Must(true, "both agents have a fresh update capability report");
        }
        var upstream = new TestSources();
        using var web = new HttpClient(upstream);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var server = client.ServeUpdates(new UpdateFeed(web).FetchForPeer, stop.Token);
        try
        {
            foreach (var feed in new[] { new UpdateFeed(group: peer), new UpdateFeed(group: worker) })
            {
                var release = await feed.Latest(new Version(1, 7, 2), token) ?? throw new InvalidOperationException("worker catalog");
                string path = Path.Combine(root, "ipc.zip");
                await feed.Download(release, path, new Status(), token);
                Must(File.ReadAllBytes(path).SequenceEqual(upstream.Data), "signed-in tray and worker bridge the public stream");
                File.Delete(path);
            }
            Must(upstream.Downloads.Count == 1, "attached helper uses the signed-in tray for HTTP");
        }
        finally { stop.Cancel(); await server.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); }
    }

    // The public endpoint is simulated. Use the actual signed ZIP and real
    // TLS/STCP sessions so this also exercises framing beyond a single message.
    private sealed class ReleaseServer(string path, Version version, string blob) : HttpMessageHandler
    {
        internal int Transfers, Requests, Delay;
        internal bool Offline, RejectTransfer;
        internal TaskCompletionSource? Paused;
        internal TaskCompletionSource Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Requests);
            if (Offline) return new(HttpStatusCode.Forbidden);
            var url = request.RequestUri!;
            if (url.Host == "gitee.com") return new(HttpStatusCode.Forbidden);
            long length = new FileInfo(path).Length;
            if (url.AbsolutePath.EndsWith("/contents/dist"))
            {
                if (Delay > 0) await Task.Delay(Delay, token);
                var entry = new { name = Path.GetFileName(path), sha = blob, size = length, type = "file" };
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new[] { entry })) };
            }
            if (!url.AbsolutePath.EndsWith(UpdateRelease.ArchiveName(version))) throw new InvalidOperationException("unapproved release");
            var range = request.Headers.Range?.Ranges.Single();
            long offset = range?.From ?? 0;
            if (range?.To is long end)
            {
                byte[] sample = new byte[end + 1];
                using var input = File.OpenRead(path);
                await input.ReadExactlyAsync(sample, token);
                var response = new ByteArrayContent(sample);
                response.Headers.ContentRange = new ContentRangeHeaderValue(0, end, length);
                return new(HttpStatusCode.PartialContent) { Content = response };
            }
            Interlocked.Increment(ref Transfers);
            if (RejectTransfer) return new(HttpStatusCode.Forbidden);
            if (Paused != null)
            {
                Paused.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { Stopped.TrySetResult(); }
            }
            var stream = File.OpenRead(path);
            stream.Position = offset;
            var content = new StreamContent(stream);
            if (offset > 0) content.Headers.ContentRange = new ContentRangeHeaderValue(offset, length - 1, length);
            return new(offset > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK) { Content = content };
        }
    }

    private static async Task CheckUpdateGroup(string workspace, string root,
        Func<Agent, string, int, bool, bool, Task> configure, int portA, int portB)
    {
        var version = BridgeVersion;
        string archive = Path.Combine(Dist(workspace), UpdateRelease.ArchiveName(version));
        string blob = Blob(File.OpenRead(archive));
        var masterSource = new ReleaseServer(archive, version, blob);
        var memberSource = new ReleaseServer(archive, version, blob);
        var components = new ComponentServer(Dist(workspace));
        using var splitWeb = new HttpClient(components);
        var split = new UpdateFeed(splitWeb);
        using var masterWeb = new HttpClient(masterSource);
        using var memberWeb = new HttpClient(memberSource);
        using var offline = new HttpClient(new TestSources { NoMetadata = true, GiteeLogin = true, RawBlocked = true });
        string exe = Path.Combine(workspace, "frp", "frpc.exe");
        var legacy = new UpdateFeed(masterWeb);
        await using var master = new Agent(Path.Combine(root, "A"), exe, fetcher: (q,t) =>
            (q.Kind == null ? legacy : split).FetchForPeer(q,t));
        await using var member = new Agent(Path.Combine(root, "B"), exe, IPAddress.Parse("127.0.0.2"), fetcher: new UpdateFeed(offline).FetchForPeer);
        var memberLegacy = new UpdateFeed(memberWeb);
        await using var helper = new Agent(Path.Combine(root, "C"), exe, IPAddress.Parse("127.0.0.3"), fetcher: (q,t) =>
            (q.Kind == null ? memberLegacy : split).FetchForPeer(q,t));
        await configure(master, "A", portA, false, true);
        await configure(member, "B", portB, false, false);
        await configure(helper, "C", portB, false, false);
        await Wait("both controller and ordinary peer advertise assistance without desktop sharing",
            () => member.View().Devices.Count(r => r.CanAssist) == 2 && helper.View().Devices.Any(r => r.Id == member.Id && r.Live));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(100));
        var ct = limit.Token;
        var current = new Version(1, 7, 2);
        try { await new UpdateFeed(offline).Latest(current, ct); throw new InvalidOperationException("unexpected internet"); }
        catch (HttpRequestException) { Must(masterSource.Requests + memberSource.Requests == 0, "no implicit group traffic after local failure"); }
        memberSource.Delay = 320;
        var fallback = new UpdateFeed(group: member);
        var latest = await fallback.LatestComponents(BridgeVersion, ct) ?? throw new Exception("missing component catalog");
        await fallback.Download(latest, Path.Combine(root, "split.zip"), new Status(), ct);
        Must(components.OnlyClient(latest.Index!.Client.File),
            "v2 peer compares both direct sources and relays only the requested official client package");
        var release = await fallback.Latest(current, ct) ?? throw new InvalidOperationException("peer catalog missing");
        Must(masterSource.Transfers == 0 && release.Blob == blob && release.Version == version, "catalog assistance alone does not fetch ZIP");
        var local = new LegacyPackage(root, Guid.NewGuid());
        local.Create();
        await fallback.Download(release, local.Archive, new Status(), ct);
        local.Extract(release.Version, release.Blob, ct);
        local.Clean();
        Must(masterSource.Transfers == 1 && memberSource.Transfers == 0, "only the faster compatible helper downloads, requester verifies signature, manifest and client");
        memberSource.Delay = 0;
        masterSource.Delay = 320;
        var progress = new Status();
        await fallback.Download(release, Path.Combine(root, "other.zip"), progress, ct);
        Must(memberSource.Transfers == 1 && masterSource.Transfers == 1 && progress.Events.Any(e => e.Helper == "C") &&
            !Directory.EnumerateFiles(Path.Combine(root, "C"), "*.zip").Any() &&
            !Directory.EnumerateFiles(Path.Combine(root, "A"), "*.zip").Any(), "ordinary helper can outrank controller without a shared cache");
        try { using var invalid = await member.FetchUpdate(master.Id, new(new string('a', 40)), ct); throw new InvalidOperationException("wrong blob accepted"); }
        catch (HttpRequestException) { Must(masterSource.Transfers == 1, "unlisted blob denied before transfer"); }
        memberSource.RejectTransfer = true;
        await fallback.Download(release, Path.Combine(root, "fallback.zip"), new Status(), ct);
        Must(memberSource.Transfers > 1 && masterSource.Transfers == 2, "helper transfer failure automatically switches to the next peer");
        memberSource.Offline = true;
        masterSource.Delay = 0;
        masterSource.Paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            string cancelled = Path.Combine(root, "cancelled.zip");
            var download = fallback.Download(release, cancelled, new Status(), cancel.Token);
            await masterSource.Paused.Task.WaitAsync(TimeSpan.FromSeconds(8), ct);
            cancel.Cancel();
            try { await download; throw new InvalidOperationException("cancelled download completed"); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            await masterSource.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
            await Wait("cancelling stops the helper's stalled HTTP request and clears its status",
                () => master.View().Assisting.Length == 0 && !File.Exists(cancelled));
        }
        masterSource.Paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        masterSource.Stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = fallback.Download(release, Path.Combine(root, "revoked.zip"), new Status(), ct);
        await masterSource.Paused.Task.WaitAsync(TimeSpan.FromSeconds(8));
        Must(TrayStatus.From(master.View()).Assistance.Contains("帮 B 下载更新"), "helper shows a passive status without local confirmation");
        Must(master.View().Devices.Concat(member.View().Devices).All(d => d.Usage == DesktopUsage.None),
            "neither side of an update relay reports a desktop session");
        Must((await master.Execute(new("remove", member.Id))).Ok, "controller revokes requesting device");
        await masterSource.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Wait("helper status clears", () => master.View().Assisting.Length == 0);
        try { await pending; throw new InvalidOperationException("removed requester finished"); }
        catch (DownloadFailed) { Must(!File.Exists(Path.Combine(root, "revoked.zip")), "removal aborts in-flight HTTP and relay"); }
    }
}
