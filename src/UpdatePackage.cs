using System.Security.Cryptography;

namespace DeskLink;

// The 1.7.x updater and the split updater use the same handoff directory.
internal sealed class UpdatePackage(string root, Guid id)
{
    internal const string Client = "FRPDeskLink.exe";
    private const string Notices = "licenses", LegacyNotices = "许可证";
    private const int NoticeLimit = 4 * 1024 * 1024;
    private static readonly string[] NoticeNames = ["frp.txt", "desktop.txt", "dotnet.txt", "dotnet-third-party.txt"];
    internal static string Folder(Guid id) => $".FRPDeskLink-update-{id:N}";
    internal string Stage { get; } = Path.Combine(root, Folder(id));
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

}
