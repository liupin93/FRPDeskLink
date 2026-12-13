using System.Net;
using System.Net.Http;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;

namespace DeskLink;

internal sealed class DownloadFailed(Dictionary<Mirror, Exception> failures) : HttpRequestException
{
    internal IReadOnlyDictionary<Mirror, Exception> Failures => failures;
}

internal sealed class UpdateStream(UpdateHeader info, Stream content, Action close) : IDisposable
{
    internal UpdateHeader Info => info;
    internal Stream Content => content;
    public void Dispose() => close();
    internal async Task CopyTo(Stream output, Action<int>? percent, CancellationToken token)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        var buffer = new byte[81920];
        long total = Info.Offset;
        long? length = Info.Size;
        int last = -2;
        while (true)
        {
            int current = length.HasValue ? (int)(total * 100 / length.Value) : -1;
            if (current != last) percent?.Invoke(last = current);
            if (total == length) break;
            idle.CancelAfter(TimeSpan.FromSeconds(30));
            int read;
            try { read = await Content.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length - total ?? buffer.Length)), idle.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { throw new HttpRequestException(null, e); }
            if (read == 0)
            {
                if (length != null) throw new HttpRequestException();
                break;
            }
            total += read;
            if (total > UpdateFeed.MaxArchive) throw new InvalidDataException();
            await output.WriteAsync(buffer.AsMemory(0, read), idle.Token).ConfigureAwait(false);
        }
    }
}

internal sealed partial class UpdateFeed
{
    internal const string ResumeFile = "update.partial";

    internal static DeviceRow[] Helpers(IAgent agent)
    {
        var view = agent.View();
        if (view.Removed || view.WaitingForRegistration || view.Network != "FRP 已连接") return [];
        return view.Devices.Where(d => !d.Self && d.Live && d.CanAssist).OrderByDescending(d => d.IsOwner).ToArray();
    }

    private sealed record Candidate(DeviceRow Device, UpdateHeader Info, TimeSpan Time);
    private sealed record Source(Mirror Mirror, string? Name, UpdateFetcher Open, Exception? Rejection = null);

    // Only small catalog lookups run concurrently. Never start speculative ZIPs.
    private static async IAsyncEnumerable<Candidate> HelpersBySpeed(IAgent agent, [EnumeratorCancellation] CancellationToken token, bool split = false)
    {
        async Task<Candidate?> Measure(DeviceRow device)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            var clock = Stopwatch.StartNew();
            try
            {
                using var reply = await agent.FetchUpdate(device.Id, new(Kind: split ? "catalog" : null), limit.Token).ConfigureAwait(false);
                return new(device, reply.Info, clock.Elapsed);
            }
            catch (Exception e) when (UpdateWire.Unavailable(e))
            {
                token.ThrowIfCancellationRequested();
                return null;
            }
        }

        foreach (var batch in Helpers(agent).Chunk(3))
        {
            var matches = await Task.WhenAll(batch.Select(Measure)).ConfigureAwait(false);
            foreach (var match in matches.OfType<Candidate>().OrderByDescending(x => x.Info.Version).ThenBy(x => x.Time))
                yield return match;
        }
    }

    private async IAsyncEnumerable<Source> Sources(UpdateRelease release, [EnumeratorCancellation] CancellationToken token)
    {
        if (group != null)
        {
            await foreach (var match in HelpersBySpeed(group, token, release.Index != null).ConfigureAwait(false))
            {
                if (match.Info.Version == release.Version && (release.Index != null
                    ? match.Info.Catalog != null && match.Info.Catalog.AsSpan().SequenceEqual(release.Index.Bytes)
                    : match.Info.Blob == release.Blob && (match.Info.Size == null || release.Size == null || match.Info.Size == release.Size)))
                    yield return new(Mirror.Peer, match.Device.Name, (q, t) => group.FetchUpdate(match.Device.Id, q, t));
            }
            yield break;
        }
        using var session = http == null ? WindowsClient() : null;
        var client = http ?? session!;
        foreach (var probe in await Order(client, release, token).ConfigureAwait(false))
            yield return new(probe.Source, null, (q, ct) => OpenHttp(client, release, probe.Source, q.Offset, ct), probe.Rejection);
    }

    // Preserve partial bytes only on the requesting PC, keyed by the exact Git blob.
    // Copy into a fresh private staging file; never append to a pre-existing user file.
    private static void RestorePartial(string? path, UpdateRelease release, FileStream output)
    {
        if (path == null || !File.Exists(path)) return;
        try
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return;
            using var input = File.OpenRead(path);
            if (input.Length is <= 40 or > MaxArchive + 40 || input.Length - 40 >= release.Size) return;
            Span<byte> key = stackalloc byte[40];
            input.ReadExactly(key);
            if (Encoding.ASCII.GetString(key) == release.Blob) input.CopyTo(output);
        }
        catch (IOException) { output.SetLength(0); }
        catch (UnauthorizedAccessException) { }
        finally { RemovePartial(path); }
    }

    private static void RemovePartial(string path)
    {
        try { File.Delete(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static void SavePartial(string path, UpdateRelease release, FileStream source)
    {
        if (source.Length <= 0 || source.Length >= release.Size) return;
        try
        {
            using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            output.Write(Encoding.ASCII.GetBytes(release.Blob));
            source.Position = 0;
            source.CopyTo(output);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static async Task<Exception?> TrySource(UpdateRelease release, Source source,
        FileStream output, IProgress<UpdateProgress> progress, CancellationToken token)
    {
        // A broken stream gets one range retry. A full 200 response replaces the prefix.
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            long offset = output.Length;
            progress.Report(new(UpdateStep.Downloading, source.Mirror, Helper: source.Name, Component: release.Part?.Kind));
            try
            {
                using var stream = await source.Open(new(release.Blob, offset, release.Part?.Kind), token).ConfigureAwait(false);
                var info = stream.Info;
                if (info.Version != release.Version || info.Blob != release.Blob ||
                    info.Offset != 0 && info.Offset != offset || release.Size != null && info.Size != release.Size)
                    throw new InvalidDataException();
                output.SetLength(info.Offset);
                output.Position = info.Offset;
                await stream.CopyTo(output, p => progress.Report(new(UpdateStep.Downloading, source.Mirror, p, source.Name, release.Part?.Kind)), token).ConfigureAwait(false);
                progress.Report(new(UpdateStep.Verifying, source.Mirror));
                output.Position = 0;
                VerifyBlob(output, release.Blob, token);
                output.Position = 0;
                release.Part?.Verify(output);
                return null;
            }
            catch (Exception e) when (e is HttpRequestException or InvalidDataException or OperationCanceledException)
            {
                token.ThrowIfCancellationRequested();
                if (e is InvalidDataException or HttpRequestException { StatusCode: HttpStatusCode.RequestedRangeNotSatisfiable })
                {
                    output.SetLength(0);
                    if (offset == 0) return e;
                }
                else if (output.Length <= offset || e is HttpRequestException { StatusCode: not null }) return e;
                if (attempt > 0) return e;
            }
        }
    }

    internal async Task Download(UpdateRelease release, string archive, IProgress<UpdateProgress> progress,
        CancellationToken token, string? directory = null)
    {
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(20));
        var ct = deadline.Token;
        string? partial = directory == null ? null : Path.Combine(directory, ResumeFile + (release.Part == null ? "" : "." + release.Part.Kind));
        progress.Report(new(UpdateStep.Measuring));
        var failures = new Dictionary<Mirror, Exception>();
        var output = new FileStream(archive, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, true);
        bool complete = false;
        try
        {
            await Task.Run(() => RestorePartial(partial, release, output), ct).ConfigureAwait(false);
            await foreach (var source in Sources(release, ct).ConfigureAwait(false))
            {
                var failure = source.Rejection ?? await TrySource(release, source, output, progress, ct).ConfigureAwait(false);
                if (failure == null) { complete = true; return; }
                failures[source.Mirror] = failure;
            }
            throw new DownloadFailed(failures);
        }
        catch (Exception e) when (e is DownloadFailed or OperationCanceledException)
        {
            if (!token.IsCancellationRequested && partial != null) SavePartial(partial, release, output);
            throw;
        }
        finally
        {
            output.Dispose();
            if (!complete) File.Delete(archive);
        }
    }

    // Peer assistance is one hop only. A helper always looks up its own official
    // catalog and never accepts a URL, a filesystem path or a second peer.
    internal async Task<UpdateStream> FetchForPeer(UpdateQuery query, CancellationToken token)
    {
        if (group != null) throw new InvalidOperationException();
        UpdateWire.Validate(query);
        var release = (query.Kind == null
            ? await Latest(new Version(1, 7, 1), token).ConfigureAwait(false)
            : await LatestComponents(new Version(1, 7, 5), token).ConfigureAwait(false)) ?? throw new HttpRequestException();
        if (release.Index is { } index)
        {
            if (query.Kind == "catalog")
                return new(new(release.Version, release.Blob, release.Size, Catalog: index.Bytes), Stream.Null, () => { });
            var part = index.Packages.SingleOrDefault(p => p.Kind == query.Kind && p.Blob == query.Blob);
            if (part == null) throw new InvalidDataException();
            release = release.For(part);
        }
        if (query.Blob == null)
            return new(new(release.Version, release.Blob, release.Size), Stream.Null, () => { });
        if (query.Blob != release.Blob || query.Offset < 0 || query.Offset >= (release.Size ?? MaxArchive))
            throw new InvalidDataException();
        var session = http == null ? WindowsClient() : null;
        var client = http ?? session!;
        try
        {
            foreach (var probe in await Order(client, release, token).ConfigureAwait(false))
            {
                if (probe.Rejection != null) continue;
                try
                {
                    var result = await OpenHttp(client, release, probe.Source, query.Offset, token).ConfigureAwait(false);
                    if (result.Info.Size == null) { result.Dispose(); continue; }
                    return new(result.Info, result.Content, () => { result.Dispose(); session?.Dispose(); });
                }
                catch (Exception e) when (e is HttpRequestException or InvalidDataException or IOException or OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                }
            }
            throw new HttpRequestException();
        }
        catch { session?.Dispose(); throw; }
    }

}
