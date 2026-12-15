using System.Security.Cryptography;

namespace DeskLink;

internal sealed record FrpcFile(Version Version, string Hash);
internal sealed record FrpcSelection(FrpcFile? Custom = null, FrpcFile? Previous = null,
    bool FirstConnection = false, string? RejectedBundle = null, bool Checking = false);
internal sealed record FrpcStatus(FrpcFile Selected, Version Bundled, bool Manual, bool Running, bool RolledBack, string? PreviousHash);

// The signed tree is immutable. Local imports are content-addressed and the
// encrypted catalog is the only commit point for all profiles and the worker.
internal sealed class FrpcComponents
{
    internal const string Folder = "FrpcComponents";
    private readonly string root, bundled;
    internal FrpcFile Bundle { get; }

    internal FrpcComponents(string root, string bundled)
    {
        this.root = root;
        this.bundled = bundled;
        string dir = Path.GetDirectoryName(Path.GetFullPath(bundled))!;
        if (File.Exists(Path.Combine(dir, InstalledRelease.Receipt)))
        {
            var release = InstalledRelease.Read(dir);
            Bundle = new(release.Frpc.Version, release.Files["frpc.exe"]);
        }
        else
        {
            using var file = File.OpenRead(bundled);
            string hash = Convert.ToHexString(SHA256.HashData(file));
            Bundle = new(hash == BootTask.FrpcSha256 ? new Version(0, 68, 1) :
                Task.Run(() => FrpImport.ReadVersion(bundled)).GetAwaiter().GetResult(), hash);
        }
    }

    internal static bool Valid(string? hash) => hash is { Length: 64 } && hash.All(char.IsAsciiHexDigitUpper);
    internal static string PathFor(string root, string hash)
    {
        if (!Valid(hash)) throw new InvalidDataException();
        return ComponentFiles.SafePath(root, Folder + "/" + hash + ".exe");
    }

    internal string Resolve(FrpcFile? custom) => custom == null ? bundled : PathFor(root, custom.Hash);

    internal FileStream Pin(FrpcFile? custom)
    {
        var stream = File.OpenRead(Resolve(custom));
        try
        {
            if (stream.Length is <= 0 or > 134217728 ||
                Convert.ToHexString(SHA256.HashData(stream)) != (custom ?? Bundle).Hash)
                throw new InvalidDataException();
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    internal bool Available(FrpcFile? custom)
    {
        try { using var file = Pin(custom); return true; }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }

    internal static void Stage(string root, string source, string hash)
    {
        string path = PathFor(root, hash);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (ComponentFiles.Matches(root, Folder + "/" + hash + ".exe", hash)) return;
        string temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var input = File.OpenRead(source))
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                if (input.Length is <= 0 or > 134217728) throw new InvalidDataException();
                input.CopyTo(output);
                output.Flush(true);
                output.Position = 0;
                if (Convert.ToHexString(SHA256.HashData(output)) != hash) throw new InvalidDataException();
            }
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }

    // Never recursively remove a user directory or follow links.
    internal static void Clean(string root, params string?[] keep)
    {
        string path = ComponentFiles.SafePath(root, Folder);
        if (!Directory.Exists(path)) return;
        foreach (string file in Directory.EnumerateFiles(path, "*.exe"))
        {
            string hash = Path.GetFileNameWithoutExtension(file);
            if (!Valid(hash) || keep.Contains(hash)) continue;
            ComponentFiles.Regular(file);
            File.Delete(file);
        }
        if (!Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
    }

    internal FrpcSelection ResolveSelection(FrpcSelection selection, out bool restored)
    {
        restored = false;
        if (selection.Custom is not { } custom) return selection;
        if (!Available(custom))
        {
            restored = true;
            return new(Available(selection.Previous) ? selection.Previous : null, RejectedBundle: Bundle.Hash);
        }
        return Bundle.Version > custom.Version && selection.RejectedBundle != Bundle.Hash
            ? new(null, custom, FirstConnection: true) : selection;
    }
}
