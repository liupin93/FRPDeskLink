using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using DeskLink;

internal static partial class Checks
{
    internal sealed class ComponentServer(string dist, bool offline = false) : HttpMessageHandler
    {
        internal readonly List<(string File, string Host, long? ProbeEnd)> Requests = [];
        internal bool OnlyClient(string file)
        {
            var packages = Requests.Where(x => x.File != "latest.json").ToArray();
            return packages.Length == 3 && packages.All(x => x.File == file) &&
                packages.Take(2).All(x => x.ProbeEnd == 32767) &&
                packages.Take(2).Select(x => x.Host).ToHashSet().SetEquals(["raw.githubusercontent.com", "gitee.com"]) &&
                packages[2].ProbeEnd == null && packages[2].Host != "api.github.com";
        }
        internal bool Tamper, FailRuntime;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            string name = uri.AbsolutePath.Split("/dist/").Last();
            if (name.Contains("..") || Path.IsPathRooted(name)) throw new InvalidOperationException();
            lock (Requests) Requests.Add((name, uri.Host, request.Headers.Range?.Ranges.Single().To));
            if (offline || FailRuntime && name.StartsWith("runtime/"))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            var path = Path.Combine(dist, name);
            if (name == "latest.json")
            {
                byte[] bytes = File.ReadAllBytes(path);
                if (Tamper) bytes[^8] ^= 1;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
            }
            var range = request.Headers.Range?.Ranges.SingleOrDefault();
            long offset = range?.From ?? 0;
            var input = File.OpenRead(path);
            long total = input.Length;
            input.Position = offset;
            HttpContent content;
            if (range?.To is long end)
            {
                using (input)
                {
                    byte[] sample = new byte[Math.Min(end + 1, total)];
                    input.ReadExactly(sample);
                    content = new ByteArrayContent(sample);
                }
            }
            else content = new StreamContent(input);
            if (range != null) content.Headers.ContentRange = new ContentRangeHeaderValue(offset, Math.Min(total-1, range.To ?? total-1), total);
            return Task.FromResult(new HttpResponseMessage(range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent) { Content = content });
        }
    }

    private static async Task<int> CheckComponents(string workspace, string root)
    {
        string dist = Dist(workspace);
        Directory.CreateDirectory(root);
        var web = new ComponentServer(dist);
        using var http = new HttpClient(web);
        var feed = new UpdateFeed(http);
        var ct = CancellationToken.None;
        var target = await feed.LatestComponents(BridgeVersion, ct) ?? throw new Exception("missing signed catalog");
        var index = target.Index!;
        Must(index.Version == UpdateFeed.Current && await feed.LatestComponents(index.Version, ct) == null &&
            web.Requests.Count == 4 && web.Requests.All(x => x.File == "latest.json" && x.Host != "api.github.com"),
            "same version checks only direct signed catalogs and never calls the API");
        web.Tamper = true;
        try { await feed.LatestComponents(BridgeVersion, ct); throw new Exception("unsigned catalog accepted"); }
        catch (HttpRequestException) { Must(true, "altered catalog rejected"); }
        web.Tamper = false;
        foreach (var part in index.Packages)
        {
            string archive = Path.Combine(dist, part.File);
            using var input = File.OpenRead(archive);
            part.Verify(input);
            UpdateFeed.VerifyBlob(input, part.Blob, ct);
            Must(true, $"{part.Kind} size, SHA256 and Git blob");
        }

        var bridge = Path.Combine(root, "FRPDeskLink-1.7.5-win-x64");
        ZipFile.ExtractToDirectory(Path.Combine(dist, UpdateRelease.ArchiveName(BridgeVersion)), root);
        string stage = Path.Combine(root, "stage");
        var status = new Status();
        web.FailRuntime = true;
        try { await feed.PrepareComponents(target, bridge, stage, BridgeVersion, status, ct, root, false); throw new Exception("missing runtime accepted"); }
        catch (DownloadFailed) { Must(File.Exists(Path.Combine(root, "update.ready.client")), "requester retains verified client after runtime failure"); }
        ComponentFiles.Discard(stage);
        web.Requests.Clear();
        web.FailRuntime = false;
        await feed.PrepareComponents(target, bridge, stage, BridgeVersion, status, ct, root, false);
        Must(web.Requests.All(x => x.File == index.Runtime.File) && web.Requests.Count > 0, "migration reuses pinned frpc and completed client, retries only runtime");
        string next = Path.Combine(stage, "new");
        var release = InstalledRelease.Read(next);
        release.Verify(next);
        string fullStage = Path.Combine(root, "full");
        await feed.PrepareComponents(target, bridge, fullStage, BridgeVersion, status, ct, root, true);
        var full = Path.Combine(fullStage, "new");
        var all = Directory.GetFiles(full, "*", SearchOption.AllDirectories);
        Must(all.Length == release.Files.Count + 1 && all.All(x => ComponentFiles.Matches(next,
            Path.GetRelativePath(full, x).Replace('\\', '/'), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(x))))),
            $"full and split layouts match for all {all.Length} files");

        // Exercise the first split release, the last single-profile client and recent releases.
        foreach (string version in new[] { "1.8.0", "1.8.1", "1.9.0", "1.9.1", "1.9.2", "1.9.3" })
        {
            string original = Path.Combine(dist, "full", $"FRPDeskLink-v{version}-full-win-x64.zip");
            if (index.Version <= Version.Parse(version) || !File.Exists(original)) continue;
            string installed = Path.Combine(root, "original-" + version), patch = Path.Combine(root, "patch-" + version);
            ZipFile.ExtractToDirectory(original, installed);
            var previous = InstalledRelease.Read(installed);
            previous.Verify(installed);
            web.Requests.Clear();
            await feed.PrepareComponents(target, installed, patch, previous.Version, status, ct, root, false);
            if (previous.Runtime == release.Runtime && previous.Frpc == release.Frpc)
                Must(web.OnlyClient(index.Client.File), $"{previous.Version} to {release.Version} probes both direct sources and transfers only the client ZIP");
            var installer = new ComponentInstall(installed, patch, release);
            installer.Install();
            release.Verify(installed);
            installer.Restore();
            previous.Verify(installed);
            Must(InstalledRelease.Read(installed).Version == previous.Version, "signed split upgrade rolls back to the original release");
        }

        var older = release with { Version = new Version(1,7,6) };
        var oldDotnet = older.Runtime with { Version = new Version(10,0,0) };
        var oldFrpc = older.Frpc with { Version = new Version(0,67,0) };
        void Plan(InstalledRelease source, params string[] kinds) =>
            Must(index.Plan(source, full).Select(x => x.Kind).SequenceEqual(kinds), "planned: " + string.Join(",", kinds));
        Plan(release);
        Plan(older, "client");
        Plan(older with { Runtime = oldDotnet }, "client", "runtime");
        Plan(older with { Frpc = oldFrpc }, "client", "frpc");
        Plan(older with { Runtime = oldDotnet, Frpc = oldFrpc }, "client", "runtime", "frpc");
        foreach (var invalid in new[] { older.Runtime with { Version = new Version(10,0,999) }, older.Runtime with { Size = 42 } })
        {
            try { index.Plan(older with { Runtime = invalid }, full); throw new Exception("component downgrade accepted"); }
            catch (InvalidDataException) { Must(true, "downgrade or changed bytes under the same version rejected"); }
        }
        web.Requests.Clear();
        foreach (var item in index.Plan(older, full))
            await feed.Download(target.For(item), Path.Combine(root, "daily.zip"), status, ct);
        Must(web.OnlyClient(index.Client.File), "daily update probes the client twice, transfers it once and skips runtime, frpc, full and API");
        string broken = Path.Combine(full, "frpc.exe");
        File.WriteAllText(broken, "bad");
        Plan(older, "client", "frpc");
        File.Copy(Path.Combine(next, "frpc.exe"), broken, true);
        var dll = release.Files.Keys.First(x => x.EndsWith("hostfxr.dll"));
        File.Delete(Path.Combine(full, dll));
        Plan(older, "client", "runtime");
        var repair = new ComponentInstall(full, stage, release);
        static async Task WithOpenFile(string path, Action apply)
        {
            using var held = File.OpenRead(path);
            var releaseLock = Task.Run(async () => { await Task.Delay(400); held.Dispose(); });
            try { apply(); }
            finally { await releaseLock; }
        }
        await WithOpenFile(Path.Combine(full, release.Files.Keys.First(x => x.EndsWith("coreclr.dll"))), repair.Install);
        release.Verify(full);
        await WithOpenFile(Path.Combine(full, dll), repair.Restore);
        Must(!File.Exists(Path.Combine(full, dll)), "runtime repair and rollback tolerate transient file locks and restore prior tree");

        var boot = new BootProfile(Path.Combine(root, "profile"));
        boot.Prepare();
        boot.Store.Save(LocalState.Create());
        boot.Enable(true);
        var workers = Directory.CreateDirectory(Path.Combine(root, "slots")).FullName;
        string locked = Directory.CreateDirectory(Path.Combine(root, "locked-slot")).FullName;
        string ready = Path.Combine(root, "ready-slot");
        File.WriteAllText(Path.Combine(locked, "worker.txt"), "test");
        await WithOpenFile(Path.Combine(locked, "worker.txt"), () => ComponentFiles.MoveDirectory(locked, ready));
        Must(File.ReadAllText(Path.Combine(ready, "worker.txt")) == "test", "worker activation retries transient file locks");
        var delivery = new ComponentBoot(boot.Root);
        delivery.Prepare(next, release);
        delivery.Activate();
        delivery.Clean();
        async Task<bool> Launch(string folder)
        {
            using var child = Process.Start(new ProcessStartInfo(Path.Combine(folder, InstalledRelease.Client), "--version")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                Environment = { ["DOTNET_ROOT"] = Path.Combine(root, "absent") }
            })!;
            string? line = await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(12));
            await child.WaitForExitAsync();
            return child.ExitCode == 0 && line == $"FRPDeskLink {release.Version}.0";
        }
        Must(await delivery.Start(workers, Launch), "protected boot slot loads the app-relative runtime");
        File.WriteAllText(Path.Combine(boot.Root, ComponentBoot.Inbox), "corrupt");
        Must(await delivery.Start(workers, Launch), "bad inbox preserves verified startup");
        boot.Clear();
        var copy = File.ReadAllBytes(Path.Combine(next, InstalledRelease.Receipt));
        copy[20] ^= 1;
        try { InstalledRelease.Parse(copy); throw new Exception("modified receipt accepted"); }
        catch (InvalidDataException) { Must(true, "modified installed manifest rejected"); }
        return 0;
    }
}
