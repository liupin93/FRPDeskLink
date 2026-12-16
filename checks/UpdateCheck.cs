using System.IO.Compression;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeskLink;

internal static partial class Checks
{
    internal static readonly Version BridgeVersion = new(1, 7, 5);
    internal static string Dist(string workspace) =>
        Environment.GetEnvironmentVariable("FRPDESKLINK_TEST_DIST") ?? Path.Combine(workspace, "dist");

    // Keep legacy migration fixtures out of the live update feed. Both mirrors
    // contain this last release before the three-version retention policy.
    private static string TestArchive(string workspace, string root, string relative)
    {
        string current = Path.Combine(Dist(workspace), relative);
        if (File.Exists(current)) return current;

        const string snapshot = "b37bba4a103af70cac776dc43b9446347d6f36cf";
        string archive = Path.Combine(root, "history", relative);
        if (File.Exists(archive)) return archive;
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = workspace, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true,
            ArgumentList = { "cat-file", "blob", $"{snapshot}:dist/{relative}" }
        };
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        using var git = Process.Start(start) ?? throw new IOException("Cannot start Git for upgrade fixtures.");
        string temp = archive + ".partial";
        try
        {
            using (var output = File.Create(temp)) git.StandardOutput.BaseStream.CopyTo(output);
            git.WaitForExit();
            if (git.ExitCode != 0)
                throw new IOException($"Missing upgrade fixture {relative}. Use a full Git clone containing {snapshot}.");
            File.Move(temp, archive);
            return archive;
        }
        finally { File.Delete(temp); }
    }

    private sealed class TestSources : HttpMessageHandler
    {
        internal byte[] Data = "PK\u0003\u0004synthetic download for transport checks"u8.ToArray();
        internal string GitHubVersion = "1.10.0", GiteeVersion = "1.10.0";
        internal bool Conflict, GiteeLogin, BrokenGitHub, BrokenGitee, SlowGitee, NoMetadata, RawBlocked, ProbeTimeout;
        internal int Interrupt;
        internal bool IgnoreRange;
        internal readonly List<long> Offsets = [];
        internal readonly List<Mirror> Downloads = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Uri uri = request.RequestUri!;
            bool gitee = uri.Host == "gitee.com";
            bool api = uri.Host == "api.github.com";
            if (uri.AbsolutePath.EndsWith("/contents/dist"))
            {
                if (NoMetadata || gitee && GiteeVersion == "") return new(HttpStatusCode.Forbidden);
                var version = gitee ? GiteeVersion : GitHubVersion;
                var sha = gitee && Conflict ? new string('a', 40) : Blob(new MemoryStream(Data));
                string json = JsonSerializer.Serialize(new object[]
                {
                    new { name = $"FRPDeskLink-v{version}-win-x64.zip", type = "file", sha, size = gitee ? (int?)null : Data.Length, download_url = "https://invalid.invalid/" },
                    new { name = "FRPDeskLink-v1.9.1-win-x64.zip", type = "file", sha },
                    new { name = "FRPDeskLink-99.0.0-win-x64.zip", type = "file", sha },
                    new { name = "FRPDeskLink-90.0.0-linux-x64.zip", type = "file", sha },
                    new { name = "../FRPDeskLink-v99.9.9-win-x64.zip", type = "file", sha },
                    new { name = "FRPDeskLink-v9.9.9-win-x64.zip", type = "file", sha = "bad" }
                });
                return new(HttpStatusCode.OK) { Content = new StringContent(json) };
            }
            if (api && (request.Headers.Accept.Single().MediaType != "application/vnd.github.raw+json" ||
                !uri.PathAndQuery.EndsWith("?ref=main"))) throw new Exception("unexpected API request");
            if (!api && !gitee && uri.Host != "raw.githubusercontent.com" || uri.Scheme != "https") throw new Exception("untrusted address");
            if (!uri.AbsolutePath.EndsWith("/dist/FRPDeskLink-v1.10.0-win-x64.zip", StringComparison.Ordinal))
                throw new Exception("incorrect update archive name");
            if (gitee && GiteeLogin) return new(HttpStatusCode.Forbidden);
            if (RawBlocked && !api && !gitee) return new(HttpStatusCode.NotFound);
            var range = request.Headers.Range?.Ranges.Single();
            if (range?.To != null)
            {
                if (ProbeTimeout) throw new TaskCanceledException();
                await Task.Delay(api ? 155 : gitee == SlowGitee ? 95 : 5, token);
                var bytes = new ByteArrayContent(Data);
                bytes.Headers.ContentRange = new ContentRangeHeaderValue(0, Data.Length - 1, Data.Length);
                return new(HttpStatusCode.PartialContent) { Content = bytes };
            }
            Downloads.Add(gitee ? Mirror.Gitee : api ? Mirror.GitHubApi : Mirror.GitHub);
            Offsets.Add(range?.From ?? 0);
            if (Interrupt > 0)
            {
                Interrupt--;
                var shortBody = new StreamContent(new MemoryStream(Data, 0, 12));
                shortBody.Headers.ContentLength = Data.Length;
                return new(HttpStatusCode.OK) { Content = shortBody };
            }
            if (range?.From is long offset && !IgnoreRange)
            {
                var body = new ByteArrayContent(Data[(int)offset..]);
                body.Headers.ContentRange = new ContentRangeHeaderValue(offset, Data.Length - 1, Data.Length);
                return new(HttpStatusCode.PartialContent) { Content = body };
            }
            byte[] data = Data.ToArray();
            if (gitee ? BrokenGitee : BrokenGitHub) data[^1] ^= 1;
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
        }
    }

    private sealed class Status : IProgress<UpdateProgress>
    {
        internal readonly List<UpdateProgress> Events = [];
        public void Report(UpdateProgress value) => Events.Add(value);
    }

    private static string Blob(Stream file)
    {
        using (file)
        using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1))
        {
            sha.AppendData(Encoding.ASCII.GetBytes($"blob {file.Length}\0"));
            byte[] buffer = new byte[81920];
            int count;
            while ((count = file.Read(buffer)) > 0) sha.AppendData(buffer, 0, count);
            return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        }
    }

    internal static HttpClient MockUpdates(bool offline = false) => new(new TestSources { NoMetadata = offline });

    private static async Task<int> CheckUpdates(string workspace, string root, string mode)
    {
        Directory.CreateDirectory(root);
        string download = Path.Combine(root, "package.zip");
        CancellationToken token = CancellationToken.None;
        var progress = new Status();
        if (mode == "update-live")
        {
            var target = await UpdateFeed.Default.LatestComponents(BridgeVersion, token) ?? throw new Exception("No signed catalog");
            Console.WriteLine($"Public catalog {target.FileName}, {string.Join(", ", target.Mirrors)}");
            await UpdateFeed.Default.PrepareComponents(target, root, Path.Combine(root, "online"), BridgeVersion,
                progress, token, root, false);
            Must(progress.Events.Any(s => s.Step == UpdateStep.Verifying), "public component packages verified");
            return 0;
        }

        await CheckComponentSources(workspace, root);
        var stub = new TestSources();
        using var client = new HttpClient(stub);
        var feed = new UpdateFeed(client);
        Version current = new(1, 9, 9);
        async Task<UpdateRelease> Discover() => await feed.Latest(current, token) ?? throw new Exception("no update");
        var release = await Discover();
        Must(release.Version == new Version(1, 10, 0) && release.Mirrors.Length == 2, "numeric versions, canonical package name and two matching mirrors");
        Must(await feed.Latest(release.Version, token) == null, "no same version or rollback prompt");
        stub.Conflict = true;
        Must((await Discover()).Mirrors.SequenceEqual([Mirror.GitHub]), "same-version blob conflict uses upstream only");
        stub.Conflict = false;
        stub.GiteeVersion = "1.11.0";
        Must((await Discover()).Mirrors.SequenceEqual([Mirror.Gitee]), "newest version wins over stale catalog");
        stub.GiteeVersion = "";
        Must((await Discover()).Mirrors.SequenceEqual([Mirror.GitHub]), "one offline source does not block checking");
        stub.NoMetadata = true;
        try { await Discover(); throw new Exception("offline not detected"); } catch (HttpRequestException) { }
        stub.NoMetadata = false;
        stub.GiteeVersion = stub.GitHubVersion;
        async Task ExpectDownload(params Mirror[] mirrors)
        {
            stub.Downloads.Clear();
            await feed.Download(release, download, progress, token);
            Must(stub.Downloads.SequenceEqual(mirrors) && File.ReadAllBytes(download).SequenceEqual(stub.Data),
                $"download order: {string.Join(" -> ", mirrors)}");
            File.Delete(download);
        }
        await ExpectDownload(Mirror.Gitee);
        stub.SlowGitee = true;
        await ExpectDownload(Mirror.GitHub);
        stub.SlowGitee = false;
        stub.GiteeLogin = true;
        await ExpectDownload(Mirror.GitHub);
        stub.RawBlocked = true;
        await ExpectDownload(Mirror.GitHubApi);
        stub.ProbeTimeout = true;
        await ExpectDownload(Mirror.GitHubApi);
        stub.Offsets.Clear();
        stub.Interrupt = 1;
        await ExpectDownload(Mirror.GitHubApi, Mirror.GitHubApi);
        Must(stub.Offsets.SequenceEqual([0L, 12L]), "resume after an interrupted transfer");
        stub.Interrupt = 1;
        stub.IgnoreRange = true;
        await ExpectDownload(Mirror.GitHubApi, Mirror.GitHubApi);
        stub.IgnoreRange = false;
        stub.Interrupt = 2;
        try { await feed.Download(release, download, progress, token, root); throw new Exception("missing interruption"); }
        catch (DownloadFailed) { Must(File.Exists(Path.Combine(root, UpdateFeed.ResumeFile)), "partial kept on requester for retry"); }
        stub.Offsets.Clear();
        await feed.Download(release, download, progress, token, root);
        Must(stub.Offsets.SequenceEqual([12L]) && !File.Exists(Path.Combine(root, UpdateFeed.ResumeFile)), "retry restores the matching prefix");
        File.Delete(download);
        stub.RawBlocked = stub.ProbeTimeout = false;
        stub.GiteeLogin = false;
        stub.BrokenGitee = true;
        await ExpectDownload(Mirror.Gitee, Mirror.GitHub);
        stub.BrokenGitHub = true;
        try { await feed.Download(release, download, progress, token); throw new Exception("accepted corruption"); }
        catch (HttpRequestException) { Must(!File.Exists(download), "corrupt downloads leave no partial file"); }
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        try { await feed.Download(release, download, progress, stop.Token); throw new Exception("ignored cancellation"); }
        catch (OperationCanceledException) { Must(!File.Exists(download), "cancelled update leaves no output"); }

        if (mode == "update-network") return 0;
        CheckLicenseMigration(Path.Combine(root, "notices"));
        string zip = TestArchive(workspace, root, UpdateRelease.ArchiveName(BridgeVersion));
        CheckLegacyBridge(TestArchive(workspace, root, "FRPDeskLink-1.7.2-win-x64.zip"),
            TestArchive(workspace, root, "FRPDeskLink-v1.7.2-win-x64.zip"));
        string hash = Blob(File.OpenRead(zip));
        var package = new LegacyPackage(root, Guid.NewGuid());
        package.Create();
        File.Copy(zip, package.Archive);
        string unrelated = Path.Combine(root, "custom.txt");
        File.WriteAllText(unrelated, "user");
        File.WriteAllText(package.Installed, "old app");
        File.WriteAllText(Path.Combine(root, "LICENSE"), "old license");
        package.Extract(BridgeVersion, hash, token);
        await CheckSignedUpdate(root, package);
        using (File.Open(package.Installed, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try { package.Install(); throw new Exception("unexpected lock success"); }
            catch (IOException) { package.Restore(); }
        }
        Must(File.ReadAllText(package.Installed) == "old app" && File.ReadAllText(Path.Combine(root, "LICENSE")) == "old license"
            && !File.Exists(Path.Combine(root, "frpc.exe")) && !Directory.Exists(Path.Combine(root, "licenses")),
            "failed replacement rolls back earlier files and the license directory");
        package.Clean();
        package = new LegacyPackage(root, Guid.NewGuid());
        package.Create();
        File.Copy(zip, package.Archive);
        package.Extract(BridgeVersion, hash, token);
        using (var transient = File.Open(package.Installed, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var releaseLock = Task.Run(async () => { await Task.Delay(350); transient.Dispose(); });
            package.Install();
            await releaseLock;
        }
        Must(File.Exists(package.Installed) && new FileInfo(package.Installed).Length > 7, "temporary sharing violation clears during install");
        Must(File.Exists(Path.Combine(root, "frpc.exe")) && File.ReadAllText(unrelated) == "user", "install preserves unrelated files");
        Must(Directory.GetFiles(Path.Combine(root, "licenses")).Length == 4 && !Directory.Exists(Path.Combine(root, "许可证")),
            "new updater installs only English license paths");
        package.Restore();
        Must(File.ReadAllText(package.Installed) == "old app", "startup failure restores old app");
        package.Clean();
        package = new LegacyPackage(root, Guid.NewGuid());
        package.Create();
        File.Copy(zip, package.Archive);
        using (var invalid = ZipFile.Open(package.Archive, ZipArchiveMode.Update))
        {
            invalid.Entries[0].Delete();
            invalid.CreateEntry("../escaped");
        }
        try { package.Extract(BridgeVersion, Blob(File.OpenRead(package.Archive)), token); throw new Exception("accepted path traversal"); }
        catch (InvalidDataException) { Must(!File.Exists(Path.Combine(root, "escaped")), "unexpected archive paths rejected"); }
        package.Clean();
        package = new LegacyPackage(root, Guid.NewGuid());
        package.Create();
        File.Copy(zip, package.Archive);
        try { package.Extract(new Version(88, 1, 0), hash, token); throw new Exception("version mismatch"); }
        catch (InvalidDataException) { Must(File.ReadAllText(package.Installed) == "old app", "wrong version rejected before replacement"); }
        package.Clean();
        return 0;
    }

    private static void CheckLegacyBridge(string bridge, string release)
    {
        using var input = File.OpenRead(bridge);
        ReleaseProof.VerifyArchive(input, new Version(1, 7, 2), CancellationToken.None);
        using var old = new ZipArchive(input, ZipArchiveMode.Read);
        using var current = ZipFile.OpenRead(release);
        static byte[] Digest(ZipArchiveEntry entry)
        {
            using var stream = entry.Open();
            return SHA256.HashData(stream);
        }
        Must(old.Entries.Count == 7 && current.Entries.Count == 7 && current.Entries.All(entry =>
            old.GetEntry(entry.FullName.Replace("/licenses/", "/许可证/")) is { } legacy &&
            Digest(entry).SequenceEqual(Digest(legacy))), "signed bridge and release have the same seven file contents");
    }

    private static void CheckLicenseMigration(string root)
    {
        var old = Directory.CreateDirectory(Path.Combine(root, "许可证")).FullName;
        string current = Path.Combine(root, "licenses");
        string[] names = ["frp.txt", "desktop.txt", "dotnet.txt", "dotnet-third-party.txt"];
        foreach (var name in names) File.WriteAllText(Path.Combine(old, name), name);
        UpdatePackage.MigrateLicenses(root);
        Must(!Directory.Exists(old) && names.All(name => File.ReadAllText(Path.Combine(current, name)) == name),
            "move all license files and delete the unused directory");

        Directory.CreateDirectory(old);
        foreach (var name in names) File.WriteAllText(Path.Combine(old, name), name);
        using (File.Open(Path.Combine(old, names[0]), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            UpdatePackage.MigrateLicenses(root);
            Must(Directory.GetFiles(old).Length == 1, "locked legacy notice retained while identical duplicates are removed");
        }
        UpdatePackage.MigrateLicenses(root);
        UpdatePackage.MigrateLicenses(root);
        Must(!Directory.Exists(old), "next startup retries cleanup after a manual upgrade");

        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "frp.txt"), "changed");
        File.WriteAllText(Path.Combine(old, "custom.txt"), "user");
        Directory.CreateDirectory(Path.Combine(old, "extra"));
        UpdatePackage.MigrateLicenses(root);
        Must(File.ReadAllText(Path.Combine(old, "frp.txt")) == "changed" && File.ReadAllText(Path.Combine(current, "frp.txt")) == "frp.txt" &&
            File.ReadAllText(Path.Combine(old, "custom.txt")) == "user" && Directory.Exists(Path.Combine(old, "extra")),
            "conflicting files, user files and nested folders are preserved");
    }
}
