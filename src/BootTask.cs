using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace DeskLink;

internal interface IBootTask
{
    Task Change(bool enable);
}

// Task Scheduler 2.0 is built into Windows 10 and later. No service or Windows
// logon password is involved. The elevated helper never handles device secrets.
internal sealed class BootTask : IBootTask
{
    private const int LogonServiceAccount = 5;
    private const string Legacy = "FRPDeskLink.Boot.v1";
    private const string Source = "FRPDeskLink.Boot.v2";
    private const string Split = "FRPDeskLink.Boot.v3";
    private const string Host = "BootHost.exe";
    internal const string FrpcSha256 = "3C1E9A6F9EABBE41D3A515819E3E4B5FD8CA340A84971C017479E9E25B75845D";
    internal static string Name(SecurityIdentifier sid) => "FRPDeskLink - " + sid.Value;
    internal static string DirectoryFor(SecurityIdentifier sid) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FRPDeskLink-" + sid.Value);
    internal static string UserDirectory(SecurityIdentifier sid)
    {
        var value = Microsoft.Win32.Registry.GetValue(
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid.Value, "ProfileImagePath", null) as string;
        if (string.IsNullOrWhiteSpace(value) || !Path.IsPathFullyQualified(value) || value.StartsWith(@"\\"))
            throw new IOException("未找到本机 Windows 用户目录。");
        return Path.Combine(value, "AppData", "Local", "FRPDeskLink");
    }

    public Task Change(bool enable) => Request(enable ? "--register-boot" : "--unregister-boot", Environment.ProcessPath!);
    // Only a legacy task needs consent. This runs in the original UI before handoff.
    internal static async Task EnsureCurrent(Guid? session = null)
    {
        var owner = BootProfile.User;
        bool Current()
        {
            dynamic root = Scheduler().GetFolder(@"\");
            dynamic task = root.GetTask(Name(owner));
            string source = Validate(task, owner, DirectoryFor(owner));
            if (!task.Enabled) throw new IOException("开机任务已禁用。");
            return source == Split || source == Source && session == null && UpdateFeed.Current < new Version(1, 8, 0);
        }
        if (await Task.Run(Current)) return;
        await Request("--refresh-boot", Environment.ProcessPath!, session);
        if (!await Task.Run(Current)) throw new IOException("开机任务更新失败。");
    }

    private static string Validate(dynamic existing, SecurityIdentifier owner, string folder)
    {
        dynamic definition = existing.Definition;
        string source = definition.RegistrationInfo.Source;
        if (source is not (Source or Legacy or Split) || definition.Actions.Count != 1 ||
            definition.Actions.Item(1).Arguments != "--background " + owner.Value ||
            !string.Equals((string)definition.Actions.Item(1).Path,
                Path.Combine(folder, source == Split ? ComponentBoot.Host : source == Source ? Host : UpdatePackage.Client), StringComparison.OrdinalIgnoreCase))
            throw new IOException("已有不属于本程序的同名任务，已保留。");
        return source;
    }

    internal static Task AuthorizeComponent(string hash, string? keep = null, bool enable = false)
    {
        if (!FrpcComponents.Valid(hash) || keep != null && !FrpcComponents.Valid(keep)) throw new InvalidDataException();
        return Request(enable ? "--register-boot" : "--approve-frpc", Environment.ProcessPath!,
            component: hash + " " + (keep ?? "-"));
    }
    private static async Task Request(string action, string executable, Guid? session = null, string? component = null)
    {
        var owner = BootProfile.User;
        if (action != "--unregister-boot" && !string.Equals(UserDirectory(owner), DesktopRuntime.DefaultDirectory, StringComparison.OrdinalIgnoreCase))
            throw new IOException("开机任务需要本机标准用户数据目录，当前目录已重定向。");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(executable)!,
            Arguments = action + " " + owner.Value + (Ui.English ? " en" : " zh") +
                (session == null ? "" : " " + session.Value.ToString("N")) + (component == null ? "" : " " + component)
        };
        try
        {
            using var process = Process.Start(start) ?? throw new IOException("无法打开管理员确认。");
            await process.WaitForExitAsync();
            if (process.ExitCode == 5) throw new InvalidOperationException("已取消管理员授权，开机设置保持不变。");
            if (process.ExitCode != 0) throw new IOException("开机任务设置失败，请检查任务计划程序及管理员权限。");
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            throw new InvalidOperationException("已取消管理员授权，开机设置保持不变。");
        }
    }
    internal static dynamic Scheduler()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        service.Connect();
        return service;
    }
    internal static object Definition(object scheduler, SecurityIdentifier owner, string folder, bool split = false)
    {
        dynamic task = ((dynamic)scheduler).NewTask(0);
        task.RegistrationInfo.Source = split ? Split : Source;
        task.RegistrationInfo.Author = "FRPDeskLink";
        task.RegistrationInfo.Description = Ui.Message("开机后启动 FRPDeskLink 连接。可在 FRPDeskLink 设置中取消开机自启动。");
        task.Principal.UserId = BootProfile.LocalService.Value;
        task.Principal.LogonType = LogonServiceAccount;
        task.Principal.RunLevel = 0;
        var settings = task.Settings;
        settings.Enabled = true;
        settings.Hidden = false;
        settings.AllowDemandStart = true;
        settings.ExecutionTimeLimit = "PT0S";
        settings.MultipleInstances = 2; // TASK_INSTANCES_IGNORE_NEW
        settings.DisallowStartIfOnBatteries = false;
        settings.StopIfGoingOnBatteries = false;
        settings.RunOnlyIfNetworkAvailable = false; // Agent retries when networking becomes available.
        task.Triggers.Create(8).Enabled = true; // TASK_TRIGGER_BOOT
        var action = task.Actions.Create(0);
        action.Path = Path.Combine(folder, split ? ComponentBoot.Host : Host);
        action.WorkingDirectory = folder;
        action.Arguments = "--background " + owner.Value;
        return task;
    }
    private static void SecureFolder(string path, bool workerCache = false)
    {
        var dir = new DirectoryInfo(path);
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(true, false);
        foreach (var type in new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.LocalSystemSid, WellKnownSidType.LocalServiceSid })
        {
            var access = type != WellKnownSidType.LocalServiceSid ? FileSystemRights.FullControl :
                workerCache ? FileSystemRights.Modify : FileSystemRights.ReadAndExecute;
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(type, null), access,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        }
        if (!dir.Exists) dir.Create(security);
        dir.Refresh();
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("后台程序目录不能为链接。");
        var owner = (SecurityIdentifier)dir.GetAccessControl().GetOwner(typeof(SecurityIdentifier))!;
        if (!owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) && !owner.IsWellKnown(WellKnownSidType.LocalSystemSid)
            && owner != BootProfile.User) throw new IOException("后台程序目录所有者不正确。");
        dir.SetAccessControl(security);
    }
    private static void InstallFile(string source, string target, string? expected = null)
    {
        static string Hash(string path)
        {
            using var file = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(file));
        }
        expected ??= Hash(source);
        if (File.Exists(target) && Hash(target) == expected) return;
        string temp = target + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.Copy(source, temp);
            if (Hash(temp) != expected) throw new InvalidDataException("后台程序文件未通过校验，请使用完整的正式发布包。");
            File.Move(temp, target, true);
        }
        finally { File.Delete(temp); }
    }
    internal static void Configure(SecurityIdentifier owner, bool enable, bool refresh = false, Guid? session = null,
        string? component = null, string? keep = null, bool componentOnly = false)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("需要管理员权限。");
        string name = Name(owner), path = DirectoryFor(owner);
        dynamic service = Scheduler();
        dynamic root = service.GetFolder(@"\");
        dynamic? existing = null;
        try { existing = root.GetTask(name); }
        catch (COMException e) when ((uint)e.HResult == 0x80070002) { }
        catch (FileNotFoundException) { }
        if (existing is not null) Validate(existing, owner, path);
        if (componentOnly && (component == null || existing == null)) throw new InvalidDataException();
        if (refresh && existing == null) throw new IOException("开机任务不存在，无法更新后台程序。");
        if (!enable)
        {
            if (existing is null) return;
            root.DeleteTask(name, 0);
            if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
            {
                // A running session can still be using these two application files.
                BootHost.Clean(path);
                try { FrpcComponents.Clean(path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                try { ComponentFiles.Discard(Path.Combine(path, ComponentBoot.Workers)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                foreach (var file in new[] { Host, ComponentBoot.Host, UpdatePackage.Client, "frpc.exe" })
                    try { File.Delete(Path.Combine(path, file)); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                if (!Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
            }
            return;
        }
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "FRPDeskLink.dll")))
            throw new InvalidOperationException("请从正式发布包启用开机任务。");
        bool split = session != null || UpdateFeed.Current >= new Version(1, 8, 0);
        string source = session == null ? AppContext.BaseDirectory :
            Path.Combine(AppContext.BaseDirectory, UpdatePackage.Folder(session.Value), "new");
        var release = split ? InstalledRelease.Read(source) : null;
        if (release != null)
        {
            if (session != null ? release.Version <= UpdateFeed.Current : release.Version != UpdateFeed.Current)
                throw new InvalidDataException();
            release.Verify(source);
        }
        // Consent is for a specific hash. The elevated process only copies files.
        if (component != null)
        {
            if (release == null || !FrpcComponents.Valid(component) || keep != null && !FrpcComponents.Valid(keep))
                throw new InvalidDataException();
            var sourceFile = FrpcComponents.PathFor(UserDirectory(owner), component);
            string? recovery = !componentOnly && keep != null && keep != component
                ? FrpcComponents.PathFor(UserDirectory(owner), keep) : null;
            if (!File.Exists(recovery)) recovery = null;
            string fingerprints = recovery == null ? component : component + "\n\n" + Ui.L("FrpRecoveryHash", keep);
            if (System.Windows.MessageBox.Show(Ui.L("FrpBootConsent", fingerprints), "FRPDeskLink",
                System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.Cancel) != System.Windows.MessageBoxResult.OK) throw new OperationCanceledException();
            SecureFolder(path);
            SecureFolder(Path.Combine(path, FrpcComponents.Folder));
            FrpcComponents.Stage(path, sourceFile, component);
            if (recovery != null) FrpcComponents.Stage(path, recovery, keep!);
            try { FrpcComponents.Clean(path, component, keep); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            if (componentOnly) return;
        }
        var definition = Definition((object)service, owner, path, split);
        string acl = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GRGX;;;" + owner.Value + ")";
        bool newFolder = !Directory.Exists(path);
        SecureFolder(path);
        try
        {
            if (release != null)
            {
                string workers = Path.Combine(path, ComponentBoot.Workers);
                SecureFolder(workers, workerCache: true);
                InstallFile(Path.Combine(source, InstalledRelease.Tool), Path.Combine(path, ComponentBoot.Host),
                    release.Files[InstalledRelease.Tool]);
                if (session == null && !Directory.Exists(Path.Combine(workers, "A")))
                    ComponentBoot.Seed(source, workers, release);
            }
            else
            {
                SecureFolder(Path.Combine(path, BootHost.Cache), workerCache: true);
                InstallFile(Path.Combine(AppContext.BaseDirectory, "frpc.exe"), Path.Combine(path, "frpc.exe"), FrpcSha256);
                InstallFile(Environment.ProcessPath!, Path.Combine(path, Host));
            }
            root.RegisterTaskDefinition(name, definition, existing is null ? 2 : 4, BootProfile.LocalService.Value, null, LogonServiceAccount, acl);
            try { File.Delete(Path.Combine(path, UpdatePackage.Client)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Legacy worker still active. */ }
        }
        catch
        {
            if (newFolder)
            {
                File.Delete(Path.Combine(path, ComponentBoot.Host));
                ComponentFiles.Discard(Path.Combine(path, ComponentBoot.Workers));
                File.Delete(Path.Combine(path, Host));
                File.Delete(Path.Combine(path, "frpc.exe"));
                BootHost.Clean(path);
                Directory.Delete(path);
            }
            throw;
        }
    }
}
