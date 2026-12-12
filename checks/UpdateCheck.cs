using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeskLink;

internal static partial class Checks
{
    private sealed class TestSources : HttpMessageHandler
    {
        internal byte[] Data = "PK\u0003\u0004synthetic download for transport checks"u8.ToArray();
        internal string GitHubVersion = "1.10.0", GiteeVersion = "1.10.0";
        internal bool Conflict, GiteeLogin, BrokenGitHub, BrokenGitee, SlowGitee, NoMetadata;
        internal readonly List<Mirror> Downloads = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Uri uri = request.RequestUri!;
            bool gitee = uri.Host == "gitee.com";
            if (uri.AbsolutePath.EndsWith("/contents/dist"))
            {
                if (NoMetadata || gitee && GiteeVersion == "") return new(HttpStatusCode.Forbidden);
                var version = gitee ? GiteeVersion : GitHubVersion;
                var sha = gitee && Conflict ? new string('a', 40) : Blob(new MemoryStream(Data));
                string json = JsonSerializer.Serialize(new object[]
                {
                    new { name = $"FRPDeskLink-{version}-win-x64.zip", type = "file", sha, size = gitee ? (int?)null : Data.Length, download_url = "https://invalid.invalid/" },
                    new { name = "FRPDeskLink-1.9.1-win-x64.zip", type = "file", sha },
                    new { name = "FRPDeskLink-90.0.0-linux-x64.zip", type = "file", sha },
                    new { name = "../FRPDeskLink-99.9.9-win-x64.zip", type = "file", sha },
                    new { name = "FRPDeskLink-9.9.9-win-x64.zip", type = "file", sha = "bad" }
                });
                return new(HttpStatusCode.OK) { Content = new StringContent(json) };
            }
            if (!gitee && uri.Host != "raw.githubusercontent.com" || uri.Scheme != "https") throw new Exception("untrusted address");
            if (gitee && GiteeLogin) return new(HttpStatusCode.Forbidden);
            if (request.Headers.Range != null)
            {
                await Task.Delay(gitee == SlowGitee ? 95 : 5, token);
                var bytes = new ByteArrayContent(Data);
                bytes.Headers.ContentRange = new ContentRangeHeaderValue(0, Data.Length - 1, Data.Length);
                return new(HttpStatusCode.PartialContent) { Content = bytes };
            }
            Downloads.Add(gitee ? Mirror.Gitee : Mirror.GitHub);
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

    internal static HttpClient MockUpdates() => new(new TestSources());

    private static async Task<int> CheckUpdates(string workspace, string root, bool live)
    {
        Directory.CreateDirectory(root);
        string download = Path.Combine(root, "package.zip");
        CancellationToken token = CancellationToken.None;
        var progress = new Status();
        if (live)
        {
            var target = await UpdateFeed.Default.Latest(new Version(1, 4, 0), token) ?? throw new Exception("No published release");
            Console.WriteLine($"Public catalog {target.FileName}, {string.Join(", ", target.Mirrors)}");
            await UpdateFeed.Default.Download(target, download, progress, token);
            var source = progress.Events.Last().Source;
            var test = new UpdatePackage(root, Guid.NewGuid());
            test.Create();
            File.Move(download, test.Archive);
            test.Extract(target.Version, target.Blob, token);
            test.Clean();
            Must(!Directory.Exists(test.Stage), $"anonymous download via {source}, blob, archive, app version and frpc verified");
            return 0;
        }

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
        stub.GiteeLogin = false;
        stub.BrokenGitee = true;
        await ExpectDownload(Mirror.Gitee, Mirror.GitHub);
        stub.BrokenGitHub = true;
        try { await feed.Download(release, download, progress, token); throw new Exception("accepted corruption"); }
        catch (HttpRequestException) { Must(!File.Exists(download), "two corrupt downloads leave no partial file"); }
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        try { await feed.Download(release, download, progress, stop.Token); throw new Exception("ignored cancellation"); }
        catch (OperationCanceledException) { Must(!File.Exists(download), "cancelled update leaves no output"); }

        string zip = Path.Combine(workspace, "dist", $"FRPDeskLink-{UpdateFeed.Current}-win-x64.zip");
        string hash = Blob(File.OpenRead(zip));
        var package = new UpdatePackage(root, Guid.NewGuid());
        package.Create();
        File.Copy(zip, package.Archive);
        string unrelated = Path.Combine(root, "custom.txt");
        File.WriteAllText(unrelated, "user");
        File.WriteAllText(package.Installed, "old app");
        File.WriteAllText(Path.Combine(root, "LICENSE"), "old license");
        package.Extract(UpdateFeed.Current, hash, token);
        await CheckSignedUpdate(root, package);
        using (File.Open(package.Installed, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            try { package.Install(); throw new Exception("unexpected lock success"); }
            catch (IOException) { package.Restore(); }
        }
        Must(File.ReadAllText(package.Installed) == "old app" && File.ReadAllText(Path.Combine(root, "LICENSE")) == "old license"
            && !File.Exists(Path.Combine(root, "frpc.exe")), "failed replacement rolls back earlier files");
        package.Clean();
        package = new UpdatePackage(root, Guid.NewGuid());
        package.Create();
        File.Copy(zip, package.Archive);
        package.Extract(UpdateFeed.Current, hash, token);
        using (var transient = File.Open(package.Installed, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var releaseLock = Task.Run(async () => { await Task.Delay(350); transient.Dispose(); });
            package.Install();
            await releaseLock;
        }
        Must(File.Exists(package.Installed) && new FileInfo(package.Installed).Length > 7, "temporary sharing violation clears during install");
        Must(File.Exists(Path.Combine(root, "frpc.exe")) && File.ReadAllText(unrelated) == "user", "install preserves unrelated files");
        package.Restore();
        Must(File.ReadAllText(package.Installed) == "old app", "startup failure restores old app");
        package.Clean();
        package = new UpdatePackage(root, Guid.NewGuid());
        package.Create();
        File.Copy(zip, package.Archive);
        using (var invalid = ZipFile.Open(package.Archive, ZipArchiveMode.Update))
        {
            invalid.Entries[0].Delete();
            invalid.CreateEntry("../escaped");
        }
        try { package.Extract(UpdateFeed.Current, Blob(File.OpenRead(package.Archive)), token); throw new Exception("accepted path traversal"); }
        catch (InvalidDataException) { Must(!File.Exists(Path.Combine(root, "escaped")), "unexpected archive paths rejected"); }
        package.Clean();
        package = new UpdatePackage(root, Guid.NewGuid());
        package.Create();
        File.Copy(zip, package.Archive);
        try { package.Extract(new Version(88, 1, 0), hash, token); throw new Exception("version mismatch"); }
        catch (InvalidDataException) { Must(File.ReadAllText(package.Installed) == "old app", "wrong version rejected before replacement"); }
        package.Clean();
        return 0;
    }
}
