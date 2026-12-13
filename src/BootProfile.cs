using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace DeskLink;

// Only the dedicated Boot subdirectory is shared with the scheduled account.
// device.dat in this directory is authoritative until it has been copied back.
internal sealed class BootProfile(string userDirectory)
{
    internal static SecurityIdentifier LocalService { get; } = new(WellKnownSidType.LocalServiceSid, null);
    internal static SecurityIdentifier User { get; } = CurrentUser();
    private static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User!;
    }
    internal string Root { get; } = Path.Combine(userDirectory, "FRPDeskLink.Boot");
    internal Storage Store => new(Root, machine: true);
    private string KeyFile => Path.Combine(Root, "channel.key");
    private string Flag => Path.Combine(Root, "enabled");
    private string StopFile => Path.Combine(Root, "stopped");
    internal bool Exists => File.Exists(Path.Combine(Root, "device.dat"));
    internal bool Enabled => File.Exists(Flag);
    internal bool Stopped => File.Exists(StopFile);
    internal FileStream Lock() => new(Path.Combine(Root, "device.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    internal static void ProtectDirectory(string path, bool shared)
    {
        var dir = Directory.CreateDirectory(path);
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("不支持链接目录作为设备数据目录。");
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        void Allow(SecurityIdentifier sid, FileSystemRights rights) => acl.AddAccessRule(new FileSystemAccessRule(sid, rights,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        Allow(User, FileSystemRights.FullControl);
        Allow(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl);
        if (shared) Allow(LocalService, FileSystemRights.Modify);
        dir.SetAccessControl(acl);
    }
    internal void CheckDirectory()
    {
        if (!Directory.Exists(Root)) return;
        var directory = new DirectoryInfo(Root);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0 ||
            directory.EnumerateFileSystemInfos().Any(item => (item.Attributes & FileAttributes.ReparsePoint) != 0) ||
            (!File.Exists(KeyFile) && (Enabled || Exists)))
            throw new IOException("开机数据目录包含未知文件或链接，已保留原目录。");
    }
    internal void Prepare()
    {
        CheckDirectory();
        if (Directory.Exists(Root) && !File.Exists(KeyFile) && Directory.EnumerateFileSystemEntries(Root).Any())
            throw new IOException("开机数据目录已有其他文件，无法接管。");
        ProtectDirectory(Root, true);
        ProtectDirectory(Path.Combine(userDirectory, "Logs"), true);
        if (!File.Exists(KeyFile))
        {
            var key = RandomNumberGenerator.GetBytes(32);
            try { SaveKey(key, replace: false); }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
    }
    private void SaveKey(byte[] key, bool replace)
    {
        byte[] encrypted = ProtectedData.Protect(key, null, DataProtectionScope.LocalMachine);
        string next = KeyFile + ".next";
        File.Delete(next);
        using (var output = new FileStream(next, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            output.Write(encrypted);
            output.Flush(true);
        }
        File.Move(next, KeyFile, replace);
    }
    // Only the lease owner can migrate this key. A tray attaching to a legacy worker
    // must keep the old channel usable until that worker has actually stopped.
    internal void UpgradeKey()
    {
        byte[] old = File.ReadAllBytes(KeyFile);
        if (old.Length != 32) return;
        try { SaveKey(old, replace: true); }
        finally { CryptographicOperations.ZeroMemory(old); }
    }
    internal byte[] ReadKey()
    {
        var key = File.ReadAllBytes(KeyFile);
        if (key.Length != 32) key = ProtectedData.Unprotect(key, null, DataProtectionScope.LocalMachine);
        if (key.Length != 32) throw new InvalidDataException("开机连接密钥损坏，请重新启用开机自启动。");
        return key;
    }
    internal void Enable(bool enabled)
    {
        if (enabled) File.WriteAllText(Flag, "1");
        else if (Directory.Exists(Root)) File.Delete(Flag);
    }
    internal void SetStopped(bool stopped)
    {
        if (stopped) File.WriteAllText(StopFile, "1");
        else File.Delete(StopFile);
    }
    internal void Restore()
    {
        if (!Exists || Enabled) return;
        using (Lock())
        using (new FileStream(Path.Combine(userDirectory, "device.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            var original = Store.LoadCatalog();
            var user = new Storage(userDirectory);
            user.SaveCatalog(original);
        }
        Clear();
    }
    internal void Clear()
    {
        CheckDirectory();
        if (File.Exists(KeyFile)) Storage.ClearProfile(Root, () => { }, boot: true);
    }
}
