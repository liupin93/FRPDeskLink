using System.Net;
using System.Net.Http;
using System.Diagnostics;
using System.Reflection.PortableExecutable;

namespace DeskLink;

internal sealed partial class UpdateFeed
{
    // The only discovery request made by 1.7.5+ is for the application catalog.
    // No upstream runtime or FRP version checks are performed by installed clients.
    internal async Task<UpdateRelease?> LatestComponents(Version installed, CancellationToken token)
    {
        if (group != null)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            bool reached = false;
            await foreach (var helper in HelpersBySpeed(group, deadline.Token, true).ConfigureAwait(false))
            {
                if (helper.Info.Catalog == null) continue;
                var index = ReleaseIndex.Read(helper.Info.Catalog);
                reached = true;
                if (index.Version > installed) return UpdateRelease.Split(index, [Mirror.GitHub, Mirror.Gitee]);
            }
            return reached ? null : throw new HttpRequestException();
        }
        using var session = http == null ? WindowsClient() : null;
        var client = http ?? session!;
        async Task<ReleaseIndex?> Lookup(Mirror mirror)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                using var response = await GetFile(client, "latest.json", mirror, deadline.Token,
                    completion: HttpCompletionOption.ResponseContentRead).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentLength > 16384) return null;
                var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
                return bytes.Length <= 16384 ? ReleaseIndex.Read(bytes) : null;
            }
            catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
            { token.ThrowIfCancellationRequested(); return null; }
        }
        var results = await Task.WhenAll(DirectSources.Select(Lookup)).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var latest = results.OfType<ReleaseIndex>().OrderByDescending(x => x.Version).FirstOrDefault()
            ?? await Lookup(Mirror.GitHubApi).ConfigureAwait(false) ?? throw new HttpRequestException();
        if (latest.Version <= installed) return null;
        var mirrors = DirectSources.Where((_, i) => results[i] is { } other && latest.Bytes.AsSpan().SequenceEqual(other.Bytes)).ToArray();
        return UpdateRelease.Split(latest, mirrors.Length == 0 ? [Mirror.GitHubApi] : mirrors);
    }

    internal async Task PrepareComponents(UpdateRelease release, string root, string stage, Version current,
        IProgress<UpdateProgress> progress, CancellationToken token, string data, bool full)
    {
        var index = release.Index ?? throw new InvalidDataException();
        if (index.Version <= current || release.Version != index.Version) throw new InvalidDataException();
        var old = current >= new Version(1, 8, 0) ? InstalledRelease.Read(root) : null;
        if (old != null && old.Version != current) throw new InvalidDataException();
        if (old == null && index.Frpc.Version < new Version(0, 68, 1)) throw new InvalidDataException();
        var plan = index.Plan(old, root);
        if (full) plan = [index.Full];
        string next = Path.Combine(stage, "new");
        Directory.CreateDirectory(next);
        InstalledRelease? target = null;
        foreach (var part in plan)
        {
            token.ThrowIfCancellationRequested();
            if (old == null && part.Kind == "frpc" && target != null &&
                target.Frpc.Version == new Version(0, 68, 1) && target.Intact(root, "frpc"))
            {
                foreach (var item in target.Files.Keys.Where(x => InstalledRelease.Kind(x) == "frpc"))
                    ComponentFiles.Copy(root, next, item);
                continue;
            }
            string file = Path.Combine(stage, part.Kind + ".zip");
            // Keep completed downloads only on the requester across a failed
            // transfer. Recheck them before reuse, even if the mirror changed.
            string saved = Path.Combine(data, "update.ready." + part.Kind);
            if (File.Exists(saved))
            {
                if (ComponentFiles.Matches(data, "update.ready." + part.Kind, part.Sha256)) File.Copy(saved, file);
                File.Delete(saved);
            }
            if (!File.Exists(file))
                await Download(release.For(part), file, progress, token, data).ConfigureAwait(false);
            using var input = File.OpenRead(file);
            part.Verify(input);
            target = ComponentFiles.Unpack(input, next, part.Kind, target, index.InstallHash);
            if (target.Version != index.Version || target.Runtime != index.Runtime || target.Frpc != index.Frpc)
                throw new InvalidDataException();
            if (part != plan[^1]) File.Copy(file, saved);
        }
        if (target == null) throw new InvalidDataException();
        foreach (var name in target.Files.Keys)
        {
            token.ThrowIfCancellationRequested();
            if (!full && !plan.Any(p => p.Kind == InstalledRelease.Kind(name))) ComponentFiles.Copy(root, next, name);
        }
        target.Verify(next);
        string app = Path.Combine(next, InstalledRelease.Client);
        using var binary = File.OpenRead(app);
        using var image = new PEReader(binary);
        var info = FileVersionInfo.GetVersionInfo(app);
        if (image.PEHeaders.CoffHeader.Machine != Machine.Amd64 || image.PEHeaders.IsDll ||
            info.ProductName != "FRPDeskLink" || info.OriginalFilename != "FRPDeskLink.dll" ||
            new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) != index.Version || info.FilePrivatePart != 0)
            throw new InvalidDataException();
        ClearTransfers(data);
    }

    internal static readonly string[] TransferFiles = new[] { "client", "runtime", "frpc", "full" }
        .SelectMany(x => new[] { ResumeFile + "." + x, "update.ready." + x }).ToArray();
    internal static void ClearTransfers(string data)
    {
        foreach (var name in TransferFiles)
            try { File.Delete(Path.Combine(data, name)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
