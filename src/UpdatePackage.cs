using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;

namespace DeskLink;

// Keep the same allowlist as build.ps1. Never resolve an archive-provided path on disk.
internal sealed class UpdatePackage(string root, Guid id)
{
    internal const string Client = "FRPDeskLink.exe";
    private const string Notices = "licenses", LegacyNotices = "许可证";
    private const int NoticeLimit = 4 * 1024 * 1024;
    private static readonly string[] NoticeNames = ["frp.txt", "desktop.txt", "dotnet.txt", "dotnet-third-party.txt"];
    private static readonly string[] Files = [
        "LICENSE", .. NoticeNames.Select(name => Notices + "/" + name), "frpc.exe", Client
    ];
    internal static string Folder(Guid id) => $".FRPDeskLink-update-{id:N}";
    internal string Stage { get; } = Path.Combine(root, Folder(id));
    internal string Archive => Path.Combine(Stage, "release.zip");
    internal string Helper => Path.Combine(Stage, Client);
    internal string Installed => Path.Combine(root, Client);
    private string NewFile(string name) => Path.Combine(Stage, "new", name);
    private string OldFile(string name) => Path.Combine(Stage, "old", name);
    private readonly Dictionary<string, byte[]> digests = new();
    private readonly List<string> changed = new();
    private ReleaseProof? proof;
    private bool createdNotices;

    private static void CheckPath(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
    }

    internal void Create()
    {
        CheckPath(root);
        if (Directory.Exists(Stage)) throw new IOException();
        BootProfile.ProtectDirectory(Stage, shared: false);
    }

    internal void Extract(Version version, string blob, CancellationToken token)
    {
        CheckPath(root);
        CheckPath(Stage);
        CheckPath(Archive);
        string notices = Path.Combine(root, Notices);
        if (File.Exists(notices)) throw new IOException();
        if (Directory.Exists(notices)) CheckPath(notices);
        using var input = File.OpenRead(Archive);
        UpdateFeed.VerifyBlob(input, blob, token);
        var signed = ReleaseProof.VerifyArchive(input, version, token);
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        string prefix = $"FRPDeskLink-{version}-win-x64/";
        if (zip.Entries.Count != Files.Length) throw new InvalidDataException();
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries)
        {
            string path = entry.FullName.Replace('\\', '/');
            if (!path.StartsWith(prefix, StringComparison.Ordinal) ||
                !Files.Contains(path[prefix.Length..]) || !entries.TryAdd(path[prefix.Length..], entry) ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                throw new InvalidDataException();
        }
        foreach (string sub in new[] { "new", "old" })
        {
            string path = Path.Combine(Stage, sub);
            if (Directory.Exists(path)) throw new IOException();
            Directory.CreateDirectory(Path.Combine(path, Notices));
        }
        byte[] buffer = new byte[81920];
        foreach (var name in Files)
        {
            string target = Path.Combine(root, name);
            if (Directory.Exists(target)) throw new IOException();
            if (File.Exists(target))
            {
                CheckPath(target);
                if (File.GetAttributes(target).HasFlag(FileAttributes.ReadOnly)) throw new IOException();
            }
            var entry = entries[name];
            long limit = name.EndsWith(".exe", StringComparison.Ordinal) ? 256L * 1024 * 1024 : NoticeLimit;
            if (entry.Length <= 0 || entry.Length > limit) throw new InvalidDataException();
            using var source = entry.Open();
            using var output = new FileStream(NewFile(name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int n;
            while ((n = source.Read(buffer)) > 0)
            {
                token.ThrowIfCancellationRequested();
                if (output.Position + n > entry.Length) throw new InvalidDataException();
                sha.AppendData(buffer, 0, n);
                output.Write(buffer, 0, n);
            }
            if (output.Length != entry.Length) throw new InvalidDataException();
            digests.Add(name, sha.GetHashAndReset());
        }
        if (Convert.ToHexString(digests["frpc.exe"]) != BootTask.FrpcSha256 ||
            Convert.ToHexString(digests[Client]) != signed.ClientHash) throw new InvalidDataException();
        using var binary = File.OpenRead(NewFile(Client));
        using var image = new PEReader(binary);
        if (image.PEHeaders.CoffHeader.Machine != Machine.Amd64 || image.PEHeaders.IsDll)
            throw new InvalidDataException();
        var info = FileVersionInfo.GetVersionInfo(NewFile(Client));
        if (info.ProductName != "FRPDeskLink" || info.OriginalFilename != "FRPDeskLink.dll" ||
            new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) != version || info.FilePrivatePart != 0)
            throw new InvalidDataException();
        proof = signed;
    }

    internal void PrepareBoot(BootDelivery delivery) =>
        delivery.Prepare(proof ?? throw new InvalidOperationException(), NewFile(Client));

    private static bool Matches(string file, byte[] digest)
    {
        using var input = File.OpenRead(file);
        return SHA256.HashData(input).AsSpan().SequenceEqual(digest);
    }

    // Backups stay on the same volume until the replacement acknowledges startup.
    internal void Install()
    {
        CheckPath(Stage);
        CheckPath(root);
        string notices = Path.Combine(root, Notices);
        createdNotices = !Directory.Exists(notices);
        Directory.CreateDirectory(notices);
        CheckPath(notices);
        foreach (var name in Files)
        {
            var source = NewFile(name);
            var target = Path.Combine(root, name);
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    CheckPath(source);
                    if (!Matches(source, digests[name])) throw new InvalidDataException();
                    if (File.Exists(target))
                    {
                        CheckPath(target);
                        if (Matches(target, digests[name])) break;
                        File.Replace(source, target, OldFile(name));
                    }
                    else File.Move(source, target);
                    changed.Add(name);
                    break;
                }
                // A freshly extracted executable may briefly be open without delete sharing.
                // Revalidate just this file on each retry. A persistent lock still triggers rollback.
                catch (IOException e) when (attempt < 6 && (e.HResult & 0xffff) is 32 or 33 &&
                    File.Exists(source) && !File.Exists(OldFile(name)))
                {
                    Thread.Sleep(Math.Min(1000, 50 << attempt));
                }
            }
        }
        if (!Matches(Installed, digests[Client])) throw new InvalidDataException();
    }

    internal void Restore()
    {
        List<IOException> errors = [];
        foreach (string name in changed.AsEnumerable().Reverse())
        {
            try
            {
                string target = Path.Combine(root, name);
                if (File.Exists(OldFile(name))) File.Move(OldFile(name), target, true);
                else File.Delete(target);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                errors.Add(new IOException(name, e));
            }
        }
        if (errors.Count > 0) throw new AggregateException(errors);
        if (createdNotices) RemoveEmptyDirectory(Path.Combine(root, Notices));
    }

    private static void RemoveEmptyDirectory(string path)
    {
        try
        {
            CheckPath(path);
            if (!Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }

    // A 1.7.0/1.7.1 helper installs the bridge using its original paths. Wait for
    // startup acknowledgement before touching them so that rollback keeps working.
    // A later ordinary launch retries locked files and also handles manual upgrades.
    internal static void MigrateLicenses(string directory)
    {
        string legacy = Path.Combine(directory, LegacyNotices);
        string current = Path.Combine(directory, Notices);
        if (!Directory.Exists(legacy)) return;
        try
        {
            CheckPath(directory);
            CheckPath(legacy);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return; }

        foreach (var name in NoticeNames)
        {
            try
            {
                var source = new FileInfo(Path.Combine(legacy, name));
                if (!source.Exists || (source.Attributes & (FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) != 0 ||
                    source.Length > NoticeLimit) continue;
                Directory.CreateDirectory(current);
                CheckPath(current);
                var target = new FileInfo(Path.Combine(current, name));
                if (!target.Exists)
                {
                    File.Move(source.FullName, target.FullName);
                    continue;
                }
                // A manual extraction can leave both copies. Never overwrite a
                // different file or remove a link, a subfolder or an unrelated file.
                CheckPath(target.FullName);
                if (source.Length != target.Length) continue;
                using var input = source.OpenRead();
                using var existing = target.OpenRead();
                if (!SHA256.HashData(input).AsSpan().SequenceEqual(SHA256.HashData(existing))) continue;
                input.Dispose();
                source.Delete();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        RemoveEmptyDirectory(legacy);
    }

    // Remove only the known working files. Leave unrelated files or links alone.
    internal void Clean()
    {
        try
        {
            if (!Directory.Exists(Stage)) return;
            CheckPath(Stage);
            foreach (var sub in new[] { "new", "old" })
            {
                string folder = Path.Combine(Stage, sub);
                if (!Directory.Exists(folder)) continue;
                CheckPath(folder);
                // The helper that created this stage may still use the old layout.
                foreach (var layout in new[] { Notices, LegacyNotices })
                {
                    string notices = Path.Combine(folder, layout);
                    if (!Directory.Exists(notices)) continue;
                    CheckPath(notices);
                    foreach (var name in NoticeNames) File.Delete(Path.Combine(notices, name));
                    Directory.Delete(notices);
                }
                foreach (var name in new[] { "LICENSE", "frpc.exe", Client }) File.Delete(Path.Combine(folder, name));
                Directory.Delete(folder);
            }
            File.Delete(Archive);
            File.Delete(Helper);
            Directory.Delete(Stage);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }
}
