using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeskLink;

internal enum Mirror { GitHub, Gitee }
internal record UpdateRelease(Version Version, string Blob, long? Size, Mirror[] Mirrors)
{
    // Older updaters require Chinese paths and must stop at the 1.7.2 bridge.
    internal const string Prefix = "FRPDeskLink-v";
    internal const string Suffix = "-win-x64.zip";
    internal static string ArchiveName(Version version) => $"{Prefix}{version}{Suffix}";
    internal string FileName => ArchiveName(Version);
}

internal enum UpdateStep { Measuring, Downloading, Verifying, PreparingBoot, Installing }
internal record UpdateProgress(UpdateStep Step, Mirror? Source = null, int Percent = -1);

internal sealed class UpdateFeed(HttpClient http)
{
    private const int Sample = 256 * 1024;
    internal const long MaxArchive = 256L * 1024 * 1024;
    private const string GitHub = "liupin93/FRPDeskLink";
    private const string Gitee = "liup666/FRPDeskLink";
    private static readonly HttpClient Public = new(new HttpClientHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false
    }) { Timeout = Timeout.InfiniteTimeSpan, MaxResponseContentBufferSize = 1024 * 1024 };
    internal static UpdateFeed Default { get; } = new(Public);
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

    private async Task<UpdateRelease[]?> List(Mirror mirror, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            using var request = Request(mirror == Mirror.GitHub
                ? $"https://api.github.com/repos/{GitHub}/contents/dist?ref=main"
                : $"https://gitee.com/api/v5/repos/{Gitee}/contents/dist?ref=main");
            using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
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
        var lists = await Task.WhenAll(List(Mirror.GitHub, token), List(Mirror.Gitee, token)).ConfigureAwait(false);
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

    // Construct only known HTTPS paths. Never follow a repository-supplied download URL.
    private static string Address(UpdateRelease release, Mirror mirror) => mirror == Mirror.GitHub
        ? $"https://raw.githubusercontent.com/{GitHub}/main/dist/{release.FileName}"
        : $"https://gitee.com/{Gitee}/raw/main/dist/{release.FileName}";

    private async Task<(Mirror Source, TimeSpan? Time)> Probe(UpdateRelease release, Mirror mirror, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var request = Request(Address(release, mirror));
            request.Headers.Range = new RangeHeaderValue(0, Sample - 1);
            var elapsed = Stopwatch.StartNew();
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            var headers = response.Content.Headers;
            bool partial = response.StatusCode == HttpStatusCode.PartialContent;
            if (partial ? headers.ContentRange?.From != 0 : response.StatusCode != HttpStatusCode.OK)
                return (mirror, null);
            var length = partial ? headers.ContentRange?.Length : headers.ContentLength;
            if (length is <= 0 or > MaxArchive || length != null && release.Size != null && length != release.Size)
                return (mirror, null);
            var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var sample = new byte[(int)Math.Min(Sample, length ?? release.Size ?? Sample)];
            await stream.ReadExactlyAsync(sample, timeout.Token).ConfigureAwait(false);
            return (mirror, sample.AsSpan().StartsWith("PK\u0003\u0004"u8) ? elapsed.Elapsed : null);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            return (mirror, null);
        }
    }

    internal async Task Download(UpdateRelease release, string archive, IProgress<UpdateProgress> progress, CancellationToken token)
    {
        progress.Report(new(UpdateStep.Measuring));
        var probes = await Task.WhenAll(release.Mirrors.Select(m => Probe(release, m, token))).ConfigureAwait(false);
        var usable = probes.Where(x => x.Time.HasValue).OrderBy(x => x.Time).ToArray();
        Exception? failure = null;
        foreach (var probe in usable)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                await Transfer(release, probe.Source, archive, progress, token).ConfigureAwait(false);
                return;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                failure = e;
            }
        }
        throw new HttpRequestException("Download failed.", failure);
    }

    private async Task Transfer(UpdateRelease release, Mirror mirror, string archive, IProgress<UpdateProgress> progress, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        progress.Report(new(UpdateStep.Downloading, mirror, 0));
        using var request = Request(Address(release, mirror));
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException();
        var length = response.Content.Headers.ContentLength ?? release.Size;
        if (length is <= 0 or > MaxArchive || release.Size != null && release.Size != length) throw new InvalidDataException();
        var input = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var buffer = new byte[81920];
        long total = 0;
        int previous = 0;
        var started = Stopwatch.StartNew();
        using var output = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        try
        {
            while (true)
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                var count = await input.ReadAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (count == 0) break;
                total += count;
                if (total > (length ?? MaxArchive) || started.Elapsed > TimeSpan.FromMinutes(20)) throw new InvalidDataException();
                await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token).ConfigureAwait(false);
                int percent = length.HasValue ? (int)(total * 100 / length.Value) : -1;
                if (percent != previous) progress.Report(new(UpdateStep.Downloading, mirror, previous = percent));
            }
            if (length.HasValue && length != total) throw new InvalidDataException();
            output.Dispose();
            progress.Report(new(UpdateStep.Verifying, mirror));
            using var file = File.OpenRead(archive);
            VerifyBlob(file, release.Blob, token);
        }
        catch
        {
            output.Dispose();
            File.Delete(archive);
            throw;
        }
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
