using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskLink;

internal enum Mirror { GitHub, Gitee, GitHubApi, Peer }
internal record UpdateRelease(Version Version, string Blob, long? Size, Mirror[] Mirrors, ReleaseIndex? Index = null, Component? Part = null)
{
    // Older updaters require Chinese paths and must stop at the 1.7.2 bridge.
    internal const string Prefix = "FRPDeskLink-v";
    internal const string Suffix = "-win-x64.zip";
    internal static string ArchiveName(Version version) => $"{Prefix}{version}{Suffix}";
    internal string FileName => Part?.File ?? ArchiveName(Version);
    internal UpdateRelease For(Component part) => this with { Blob = part.Blob, Size = part.Size, Part = part };
    internal static UpdateRelease Split(ReleaseIndex index, Mirror[] sources) =>
        new(index.Version, index.Client.Blob, index.Client.Size, sources, index, index.Client);
}

internal enum UpdateStep { Measuring, Downloading, Verifying, PreparingBoot, Installing }
internal record UpdateProgress(UpdateStep Step, Mirror? Source = null, int Percent = -1, string? Helper = null, string? Component = null);

internal sealed partial class UpdateFeed(HttpClient? http = null, IAgent? group = null)
{
    private static readonly Mirror[] DirectSources = [Mirror.GitHub, Mirror.Gitee];
    internal const long MaxArchive = 256L * 1024 * 1024;
    internal const string GitHub = "liupin93/FRPDeskLink";
    internal const string Gitee = "liup666/FRPDeskLink";
    // A fresh WinHTTP session sees the current user's Windows proxy, including PAC
    // and bypass rules, even when the tray started before the proxy was enabled.
    private static HttpClient WindowsClient() => new(new WinHttpHandler
    {
        WindowsProxyUsePolicy = WindowsProxyUsePolicy.UseWinInetProxy,
        CookieUsePolicy = CookieUsePolicy.IgnoreCookies,
        AutomaticRedirection = false, AutomaticDecompression = DecompressionMethods.None,
        ReceiveHeadersTimeout = TimeSpan.FromSeconds(25), ReceiveDataTimeout = TimeSpan.FromSeconds(25)
    }) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 1024 * 1024 };
    internal static UpdateFeed Default { get; } = new();
    internal static Version Current { get; } = new(typeof(UpdateFeed).Assembly.GetName().Version!.ToString(3));

    private sealed record Item([property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("type")] string? Type, [property: JsonPropertyName("sha")] string? Sha,
        [property: JsonPropertyName("size")] long? Size);

    private static HttpRequestMessage Request(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("FRPDeskLink");
        return request;
    }

    private static async Task<UpdateRelease[]?> List(HttpClient client, Mirror mirror, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var request = Request(mirror == Mirror.GitHub
                ? $"https://api.github.com/repos/{GitHub}/contents/dist?ref=main"
                : $"https://gitee.com/api/v5/repos/{Gitee}/contents/dist?ref=main");
            using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.OK) return null;
            var items = JsonSerializer.Deserialize<Item[]>(await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false));
            if (items is null) return null;
            var releases = new List<UpdateRelease>();
            const string prefix = UpdateRelease.Prefix, suffix = UpdateRelease.Suffix;
            foreach (var file in items)
            {
                if (file is not { Type: "file", Name: { } name, Sha: { Length: 40 } sha } ||
                    !sha.All(Uri.IsHexDigit) || file.Size is <= 0 or > MaxArchive ||
                    !name.StartsWith(prefix, StringComparison.Ordinal) || !name.EndsWith(suffix, StringComparison.Ordinal) ||
                    name.Length <= prefix.Length + suffix.Length ||
                    !Version.TryParse(name[prefix.Length..^suffix.Length], out var v) ||
                    v.Build < 0 || v.Revision != -1 || Math.Max(v.Major, Math.Max(v.Minor, v.Build)) > 65535) continue;
                var candidate = new UpdateRelease(v, sha.ToLowerInvariant(), file.Size, [mirror]);
                if (name == candidate.FileName) releases.Add(candidate);
            }
            return releases.ToArray();
        }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return null;
        }
    }

    internal async Task<UpdateRelease?> Latest(Version installed, CancellationToken token)
    {
        if (group != null)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            bool reached = false;
            await foreach (var candidate in HelpersBySpeed(group, timeout.Token).ConfigureAwait(false))
            {
                reached = true;
                var info = candidate.Info;
                // Permission to look up a version never authorizes a download via that PC.
                if (info.Version > installed)
                    return new(info.Version, info.Blob, info.Size, [Mirror.GitHub, Mirror.Gitee]);
            }
            return reached ? null : throw new HttpRequestException();
        }
        using var session = http == null ? WindowsClient() : null;
        var client = http ?? session!;
        // Only pre-split peers still need a directory listing. The last bridge
        // is immutable. A matching Gitee entry needs no GitHub API lookup.
        var gitee = await List(client, Mirror.Gitee, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        const long bridgeSize = 76_599_062;
        var bridgeVersion = new Version(1, 7, 5);
        if (gitee?.FirstOrDefault(x => x.Version == bridgeVersion &&
            x.Blob == "17b0fa49bc46e56bc486761e6e76558d22d063f3" && x.Size is null or bridgeSize) is { } bridge)
            return bridge.Version > installed ? bridge with { Size = bridgeSize } : null;
        var lists = new[] { await List(client, Mirror.GitHub, token).ConfigureAwait(false), gitee };
        token.ThrowIfCancellationRequested();
        if (lists.All(list => list is null)) throw new HttpRequestException();
        // Stable ordering keeps the upstream GitHub blob authoritative in a tie.
        var newer = lists.SelectMany(x => x ?? []).Where(x => x.Version > installed)
            .OrderByDescending(x => x.Version).ToArray();
        if (newer.Length == 0) return null;
        var head = newer[0];
        var matching = newer.Where(x => x.Version == head.Version && x.Blob == head.Blob &&
            (head.Size == null || x.Size == null || x.Size == head.Size));
        return head with { Mirrors = matching.SelectMany(x => x.Mirrors).Distinct().ToArray() };
    }

    // The URL always comes from a validated release path. Only Gitee can hand
    // off one GET to its raw host, for the exact same repository and file.
    private static async Task<HttpResponseMessage> GetFile(HttpClient client, string file, Mirror source,
        CancellationToken token, RangeHeaderValue? range = null, HttpCompletionOption completion = HttpCompletionOption.ResponseHeadersRead)
    {
        using var request = Request(source switch
        {
            Mirror.GitHub => $"https://raw.githubusercontent.com/{GitHub}/main/dist/{file}",
            Mirror.GitHubApi => $"https://api.github.com/repos/{GitHub}/contents/dist/{file}?ref=main",
            Mirror.Gitee => $"https://gitee.com/{Gitee}/raw/main/dist/{file}",
            _ => throw new InvalidOperationException()
        });
        if (source == Mirror.GitHubApi) request.Headers.Accept.ParseAdd("application/vnd.github.raw+json");
        request.Headers.Range = range;
        var response = await client.SendAsync(request, completion, token).ConfigureAwait(false);
        if (source != Mirror.Gitee || response.StatusCode is not (HttpStatusCode.MovedPermanently or
            HttpStatusCode.Found or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
            return response;

        Uri target;
        using (response)
        {
            if (response.Headers.Location is not { IsAbsoluteUri: true } location ||
                location.Scheme != Uri.UriSchemeHttps || !location.IsDefaultPort ||
                !string.Equals(location.Host, "raw.giteeusercontent.com", StringComparison.OrdinalIgnoreCase) ||
                location.UserInfo.Length != 0 || location.Fragment.Length != 0 ||
                location.AbsolutePath != request.RequestUri!.AbsolutePath)
                throw new HttpRequestException(null, null, response.StatusCode);
            target = location;
        }
        // Use a new request. Keep the signed query and byte range, but never
        // forward cookies, authorization or any subsequent redirect.
        using var redirected = Request(target.AbsoluteUri);
        redirected.Headers.Range = range;
        return await client.SendAsync(redirected, completion, token).ConfigureAwait(false);
    }

    private static void CheckResponse(HttpResponseMessage response)
    {
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
            throw new HttpRequestException(null, null, response.StatusCode);
        if (response.Content.Headers.ContentType?.MediaType is "text/html" or "application/json")
            throw new HttpRequestException(null, null, HttpStatusCode.Forbidden);
    }

    private sealed record ProbeResult(Mirror Source, TimeSpan? Time, Exception? Rejection = null);

    private static async Task<ProbeResult> Probe(HttpClient client, UpdateRelease release, Mirror source, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            int sampleSize = release.Size <= 4 * 1024 * 1024 ? 32 * 1024 : 256 * 1024;
            var elapsed = Stopwatch.StartNew();
            using var response = await GetFile(client, release.FileName, source, timeout.Token,
                new RangeHeaderValue(0, sampleSize - 1)).ConfigureAwait(false);
            CheckResponse(response);
            var headers = response.Content.Headers;
            bool partial = response.StatusCode == HttpStatusCode.PartialContent;
            if (partial && headers.ContentRange?.From != 0) return new(source, null);
            var length = partial ? headers.ContentRange?.Length : headers.ContentLength;
            if (length is <= 0 or > MaxArchive || length != null && release.Size != null && length != release.Size)
                return new(source, null, new InvalidDataException());
            var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var sample = new byte[(int)Math.Min(sampleSize, length ?? release.Size ?? sampleSize)];
            await stream.ReadExactlyAsync(sample, timeout.Token).ConfigureAwait(false);
            return sample.AsSpan().StartsWith("PK\u0003\u0004"u8)
                ? new(source, elapsed.Elapsed) : new(source, null, new InvalidDataException());
        }
        catch (HttpRequestException e) when (e.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized
            or HttpStatusCode.ProxyAuthenticationRequired or HttpStatusCode.NotFound or >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest)
        {
            return new(source, null, e);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            // Range requests can be blocked independently of ordinary GETs.
            return new(source, null);
        }
    }

    private static async Task<ProbeResult[]> Order(HttpClient client, UpdateRelease release, CancellationToken token)
    {
        // A catalog lookup can fail independently of the ZIP. Probe both raw
        // URLs for each required component. The API is a lazy last attempt,
        // never a speed probe, including when a peer is doing the transfer.
        var probes = await Task.WhenAll(DirectSources.Select(s => Probe(client, release, s, token))).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return [.. probes.OrderBy(p => p.Time ?? TimeSpan.MaxValue), new(Mirror.GitHubApi, null)];
    }

    private static async Task<UpdateStream> OpenHttp(HttpClient client, UpdateRelease release, Mirror source, long offset, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        var response = await GetFile(client, release.FileName, source, timeout.Token,
            offset > 0 ? new RangeHeaderValue(offset, null) : null).ConfigureAwait(false);
        try
        {
            CheckResponse(response);
            var headers = response.Content.Headers;
            bool partial = response.StatusCode == HttpStatusCode.PartialContent;
            var range = headers.ContentRange;
            long? length = partial ? range?.Length : headers.ContentLength ?? release.Size;
            if (partial && (offset == 0 || range?.Unit != "bytes" || range.From != offset ||
                length == null || range.To != length - 1 || headers.ContentLength is long n && n != length - offset))
                throw new InvalidDataException();
            if (length is <= 0 or > MaxArchive || release.Size != null && release.Size != length) throw new InvalidDataException();
            var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            return new(new(release.Version, release.Blob, length, partial ? offset : 0), stream, response.Dispose);
        }
        catch { response.Dispose(); throw; }
    }

    // Git's contents APIs identify a file by SHA-1("blob <byte count>\0" + content).
    internal static void VerifyBlob(Stream file, string expected, CancellationToken token)
    {
        if (file.Length is <= 0 or > MaxArchive) throw new InvalidDataException();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes(FormattableString.Invariant($"blob {file.Length}\0")));
        byte[] buffer = new byte[81920];
        int count;
        while ((count = file.Read(buffer)) != 0)
        {
            token.ThrowIfCancellationRequested();
            hash.AppendData(buffer, 0, count);
        }
        if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
    }
}
