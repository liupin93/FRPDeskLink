using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using DeskLink;

internal static partial class Checks
{
    // Exercise real signed bytes while controlling the arrival order of HTTP responses.
    private sealed class Routes(string dist) : DelegatingHandler(new ComponentServer(dist))
    {
        internal const string Raw = "raw.githubusercontent.com", Gitee = "gitee.com",
            Redirect = "raw.giteeusercontent.com", Api = "api.github.com";
        internal readonly ConcurrentQueue<(string Host, string File, string? Range)> Calls = new();
        internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage?>>? Intercept;
        internal static HttpResponseMessage RedirectTo(Uri target) =>
            new(HttpStatusCode.Found) { Headers = { Location = target } };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            Calls.Enqueue((uri.Host, uri.AbsolutePath, request.Headers.Range?.ToString()));
            if (uri.Host == Api && (request.Headers.Range?.Ranges.Single().To != null ||
                request.Headers.Accept.SingleOrDefault()?.MediaType != "application/vnd.github.raw+json"))
                throw new Exception("unexpected API probe or non-raw response");
            if (Intercept != null && await Intercept(request, token) is { } result) return result;
            if (uri.Host == Gitee) return RedirectTo(new Uri($"https://{Redirect}{uri.AbsolutePath}?test=a%2Bb"));
            if (uri.Host == Redirect && (uri.Query != "?test=a%2Bb" || request.Headers.Authorization != null ||
                request.Headers.Contains("Cookie"))) throw new Exception("incorrect Gitee handoff");
            if (uri.Host is not (Raw or Redirect or Api)) throw new Exception("unexpected outbound host");
            return await base.SendAsync(request, token);
        }
    }

    private static async Task CheckComponentSources(string workspace, string root)
    {
        var routes = new Routes(Dist(workspace));
        using var client = new HttpClient(routes);
        var feed = new UpdateFeed(client);
        var progress = new Status();
        var ct = CancellationToken.None;
        string file = Path.Combine(root, "transport.zip");
        async Task<UpdateRelease> Discover() => await feed.LatestComponents(BridgeVersion, ct) ??
            throw new Exception("missing signed release");

        // Force both direct requests to overlap. Gitee returns an absolute, signed raw URL.
        TaskCompletionSource both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        routes.Intercept = async (request, token) =>
        {
            if (request.RequestUri!.Host == Routes.Api) throw new Exception("premature API call");
            if (request.RequestUri.Host == Routes.Gitee) both.TrySetResult();
            if (request.RequestUri.Host == Routes.Raw)
            {
                await both.Task.WaitAsync(TimeSpan.FromSeconds(2), token);
                await Task.Delay(100, token);
            }
            return null;
        };
        var release = await Discover();
        Must(release.Mirrors.SequenceEqual([Mirror.GitHub, Mirror.Gitee]) &&
            routes.Calls.Any(x => x.Host == Routes.Redirect && x.File.EndsWith("/latest.json")),
            "parallel catalog checks follow the Gitee handoff without API access");
        routes.Calls.Clear();
        both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await feed.Download(release, file, progress, ct);
        Must(routes.Calls.Count(x => x.Range == "bytes=0-32767") == 3 &&
            routes.Calls.Where(x => x.Range == null).Select(x => x.Host).SequenceEqual([Routes.Gitee, Routes.Redirect]) &&
            progress.Events.Any(x => x.Step == UpdateStep.Downloading && x.Source == Mirror.Gitee && x.Percent == 100),
            "faster Gitee wins the small package, preserving probe range and progress source");
        File.Delete(file);

        routes.Calls.Clear();
        int attempts = 0;
        routes.Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(
            request.Headers.Range == null && request.RequestUri!.Host is Routes.Raw or Routes.Redirect &&
            ++attempts == 1 ? new(HttpStatusCode.ServiceUnavailable) : null);
        await feed.Download(release, file, progress, ct);
        Must(attempts == 2 && !routes.Calls.Any(x => x.Host == Routes.Api),
            "if the fastest direct transfer fails, the other direct source precedes the API");
        File.Delete(file);

        // A catalog and a package can fail independently on the same host.
        routes.Calls.Clear();
        routes.Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(
            request.RequestUri!.Host == Routes.Raw ? new(HttpStatusCode.NotFound) : null);
        var gitee = await Discover();
        Must(gitee.Mirrors.SequenceEqual([Mirror.Gitee]) && !routes.Calls.Any(x => x.Host == Routes.Api),
            "one valid direct catalog suppresses the API");
        routes.Calls.Clear();
        using (var resumed = await feed.FetchForPeer(new(gitee.Blob, 123, "client"), ct))
        {
            Must(resumed.Info.Offset == 123 && routes.Calls.Any(x => x.Host == Routes.Redirect && x.Range == "bytes=123-") &&
                !routes.Calls.Any(x => x.Host == Routes.Api), "Gitee keeps the resume offset when helping a peer");
        }

        routes.Calls.Clear();
        routes.Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(request.RequestUri!.Host switch
        {
            Routes.Raw => new(HttpStatusCode.Forbidden),
            Routes.Redirect => new(HttpStatusCode.OK) { Content = new StringContent("invalid signature") },
            _ => null
        });
        var api = await Discover();
        Must(api.Mirrors.SequenceEqual([Mirror.GitHubApi]) && routes.Calls.Last().Host == Routes.Api &&
            routes.Calls.Count(x => x.Host == Routes.Api) == 1, "API catalog only after both signed direct lookups fail");

        routes.Calls.Clear();
        routes.Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(
            request.Headers.Range == null && request.RequestUri!.Host is Routes.Raw or Routes.Redirect
                ? new(HttpStatusCode.Forbidden) : null);
        await feed.Download(api, file, progress, ct);
        var downloads = routes.Calls.Where(x => x.Range == null && x.Host != Routes.Gitee).Select(x => x.Host).ToArray();
        Must(downloads.Length == 3 && downloads[^1] == Routes.Api && downloads[..2].ToHashSet().SetEquals([Routes.Raw, Routes.Redirect]),
            "API catalog does not bypass direct downloads, API GET only after both transfers fail");
        File.Delete(file);

        foreach (string address in new[] { "http://raw.giteeusercontent.com", "https://raw.giteeusercontent.com.evil.invalid",
            "https://raw.giteeusercontent.com:8443", "https://user@raw.giteeusercontent.com",
            "https://raw.giteeusercontent.com/wrong", "https://gitee.com/login" })
        {
            routes.Calls.Clear();
            routes.Intercept = (request, _) => Task.FromResult(request.RequestUri!.Host == Routes.Gitee
                ? Routes.RedirectTo(new Uri(address + request.RequestUri.AbsolutePath)) : null);
            var raw = await Discover();
            Must(routes.Calls.Count == 2 && raw.Mirrors.SequenceEqual([Mirror.GitHub]), "reject unsafe Gitee redirect " + address);
        }
        routes.Calls.Clear();
        routes.Intercept = (request, _) => Task.FromResult(request.RequestUri!.Host == Routes.Redirect
            ? Routes.RedirectTo(request.RequestUri) : null);
        Must((await Discover()).Mirrors.SequenceEqual([Mirror.GitHub]) && routes.Calls.Count == 3,
            "at most one Gitee redirect");

        routes.Calls.Clear();
        var bridgeName = UpdateRelease.ArchiveName(BridgeVersion);
        var bridge = new FileInfo(Path.Combine(Dist(workspace), bridgeName));
        string blob = Blob(bridge.OpenRead());
        var directory = System.Text.Json.JsonSerializer.Serialize(new[] { new { name = bridgeName, type = "file", sha = blob } });
        routes.Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(request.RequestUri!.Host == Routes.Gitee
            ? new(HttpStatusCode.OK) { Content = new StringContent(directory) } : null);
        using (var catalog = await feed.FetchForPeer(new(), ct))
            Must(catalog.Info.Version == BridgeVersion && catalog.Info.Size == bridge.Length && catalog.Info.Blob == blob &&
                routes.Calls.Count == 1, "a matching Gitee bridge listing needs no GitHub API or ZIP request");

        routes.Calls.Clear();
        using var cancel = new CancellationTokenSource();
        routes.Intercept = async (request, token) =>
        {
            if (request.RequestUri!.Host == Routes.Api) throw new Exception("API after cancellation");
            if (request.RequestUri.Host == Routes.Gitee) cancel.Cancel();
            await Task.Delay(Timeout.Infinite, token);
            return null;
        };
        try { await feed.Download(release, file, progress, cancel.Token); throw new Exception("cancel ignored"); }
        catch (OperationCanceledException) { Must(!File.Exists(file), "cancel during probes does not fall back to API"); }
    }
}
