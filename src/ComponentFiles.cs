using System.IO.Compression;
using System.Security.Cryptography;

namespace DeskLink;

internal static class ComponentFiles
{
    internal static void Regular(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
    }

    internal static string SafePath(string root, string name)
    {
        Regular(root);
        string path = root;
        foreach (var part in name.Split('/'))
        {
            path = Path.Combine(path, part);
            if (Path.Exists(path)) Regular(path);
        }
        return path;
    }

    internal static byte[] ReadSmall(string path)
    {
        Regular(path);
        using var input = File.OpenRead(path);
        if (input.Length is <= 0 or > SignedJson.Limit) throw new InvalidDataException();
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    internal static bool Matches(string root, string name, string hash)
    {
        var file = SafePath(root, name);
        if (!File.Exists(file)) return false;
        using var input = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(input)) == hash;
    }

    // Refuse to swap out a private runtime tree containing unmanaged files or links.
    internal static void CheckTree(string path, string prefix, Dictionary<string,string> files)
    {
        Regular(path);
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            Regular(entry);
            var name = prefix + Path.GetFileName(entry);
            if (Directory.Exists(entry))
            {
                if (!files.Keys.Any(x => x.StartsWith(name + "/", StringComparison.Ordinal))) throw new InvalidDataException();
                CheckTree(entry, name + "/", files);
            }
            else if (!files.ContainsKey(name)) throw new InvalidDataException();
        }
    }

    internal static void Copy(string from, string to, string name)
    {
        var target = SafePath(to, name);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.Copy(SafePath(from, name), target);
    }

    internal static InstalledRelease Unpack(Stream archive, string destination, string kind,
        InstalledRelease? installed = null, string? installHash = null)
    {
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read, true);
        if (zip.Entries.Count is < 1 or > 1025) throw new InvalidDataException();
        if (kind is "client" or "full")
        {
            var receipt = zip.GetEntry(InstalledRelease.Receipt);
            if (receipt == null || receipt.Length is <= 0 or > SignedJson.Limit) throw new InvalidDataException();
            var bytes = new byte[receipt.Length];
            using (var stream = receipt.Open()) stream.ReadExactly(bytes);
            if (installHash != null && Convert.ToHexString(SHA256.HashData(bytes)) != installHash) throw new InvalidDataException();
            installed = InstalledRelease.Parse(bytes);
        }
        if (installed == null) throw new InvalidDataException();
        var expected = installed.Files.Keys.Append(InstalledRelease.Receipt)
            .Where(x => kind == "full" || InstalledRelease.Kind(x) == kind).ToHashSet(StringComparer.Ordinal);
        long remaining = 512L << 20;
        foreach (var entry in zip.Entries)
        {
            string name = entry.FullName;
            if (!expected.Remove(name) || entry.Length is <= 0 or > 268435456 || (remaining -= entry.Length) < 0 ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000) throw new InvalidDataException();
            var target = SafePath(destination, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using var input = entry.Open();
            using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
            if (output.Length != entry.Length) throw new InvalidDataException();
        }
        if (expected.Count != 0) throw new InvalidDataException();
        return installed;
    }

    // Only for private, freshly allocated staging directories. Never follow directory links.
    internal static void Discard(string path)
    {
        if (!Directory.Exists(path)) return;
        Regular(path);
        foreach (var entry in Directory.EnumerateFileSystemEntries(path))
        {
            Regular(entry);
            if (Directory.Exists(entry)) Discard(entry);
            else File.Delete(entry);
        }
        Directory.Delete(path);
    }

    internal static void CleanStage(string root, Guid id)
    {
        try { Discard(Path.Combine(root, $".FRPDeskLink-update-{id:N}")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
    }

    // A newly unpacked runtime or worker directory can briefly be locked on
    // Windows. Recheck the source on every attempt and never replace a target.
    internal static void MoveDirectory(string source, string destination)
    {
        for (int attempt = 0; ; attempt++)
        {
            Regular(source);
            try { Directory.Move(source, destination); return; }
            catch (Exception e) when (attempt < 8 && e is IOException or UnauthorizedAccessException &&
                (e.HResult & 0xffff) is 5 or 32 or 33 && Directory.Exists(source) && !Path.Exists(destination))
            {
                Thread.Sleep(250);
            }
        }
    }
}

// All moves stay on the installation volume. Keep backups until the new process
// confirms that it started and, when required, that it has reconnected.
internal sealed class ComponentInstall(string root, string stage, InstalledRelease target)
{
    private readonly List<(string Path, string? Backup, bool Tree)> changes = [];
    private string New => Path.Combine(stage, "new");
    private string Old => Path.Combine(stage, "old");

    internal void Preflight()
    {
        target.Verify(New);
        var receipt = Path.Combine(root, InstalledRelease.Receipt);
        var current = File.Exists(receipt) ? InstalledRelease.Read(root) : null;
        if (current != null)
        {
            if (current.Version > target.Version) throw new InvalidDataException();
            ReleaseIndex.CheckDependency(current.Runtime, target.Runtime);
            ReleaseIndex.CheckDependency(current.Frpc, target.Frpc);
        }
        var runtime = Path.Combine(root, "dotnet");
        if (Directory.Exists(runtime))
            ComponentFiles.CheckTree(runtime, "dotnet/", current?.Files ?? target.Files);
        foreach (var name in InstalledRelease.Required.Append(InstalledRelease.Receipt))
        {
            string path = ComponentFiles.SafePath(root, name);
            if (Directory.Exists(path) || File.Exists(path) && File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
                throw new IOException();
        }
    }

    internal void Install()
    {
        Preflight();
        Directory.CreateDirectory(Old);
        string runtime = Path.Combine(root, "dotnet");
        if (!target.Intact(root, "runtime") || !Directory.Exists(runtime))
        {
            string? backup = Directory.Exists(runtime) ? Path.Combine(Old, "dotnet") : null;
            if (backup != null) ComponentFiles.MoveDirectory(runtime, backup);
            changes.Add((runtime, backup, true));
            ComponentFiles.MoveDirectory(Path.Combine(New, "dotnet"), runtime);
        }
        foreach (var name in InstalledRelease.Required.Append(InstalledRelease.Receipt))
        {
            if (name != InstalledRelease.Receipt && ComponentFiles.Matches(root, name, target.Files[name])) continue;
            var source = ComponentFiles.SafePath(New, name);
            var path = ComponentFiles.SafePath(root, name);
            if (name == InstalledRelease.Receipt && File.Exists(path) &&
                ComponentFiles.ReadSmall(path).AsSpan().SequenceEqual(ComponentFiles.ReadSmall(source))) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string? backup = File.Exists(path) ? Path.Combine(Old, name) : null;
            if (backup != null) Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            for (int attempt = 0; ; ++attempt)
            {
                try
                {
                    if (backup != null) File.Replace(source, path, backup);
                    else File.Move(source, path);
                    break;
                }
                catch (IOException e) when (attempt < 6 && (e.HResult & 0xffff) is 32 or 33 && !File.Exists(backup))
                { Thread.Sleep(250); }
            }
            changes.Add((path, backup, false));
        }
        InstalledRelease.Read(root).Verify(root);
    }

    internal void Restore()
    {
        List<Exception> errors = [];
        foreach (var (path, backup, tree) in changes.AsEnumerable().Reverse())
        {
            try
            {
                if (tree)
                {
                    if (Directory.Exists(path)) ComponentFiles.MoveDirectory(path, Path.Combine(New, "dotnet"));
                    if (backup != null) ComponentFiles.MoveDirectory(backup, path);
                }
                else if (backup != null) File.Move(backup, path, true);
                else File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { errors.Add(e); }
        }
        if (errors.Count > 0) throw new AggregateException(errors);
    }
}
