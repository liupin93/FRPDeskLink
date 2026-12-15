using System.Diagnostics;
using System.IO.Compression;
using System.Security.Principal;

namespace DeskLink;

// The desktop prepares the payload without elevation. Only the scheduled host
// writes worker slots. It verifies the signed inventory again in its own directory.
internal sealed class ComponentBoot(string profile)
{
    internal const string Host = "BootHost3.exe", Workers = "Components", Inbox = "components.zip";
    private readonly string current = Path.Combine(profile, Inbox);
    private string Next => current + ".next";
    private string Backup => current + ".bak";
    private bool replaced, activated;

    internal void Prepare(string source, InstalledRelease release)
    {
        ComponentFiles.Regular(profile);
        if (!File.Exists(Path.Combine(profile, "enabled")) || !File.Exists(Path.Combine(profile, "device.dat")))
            throw new InvalidDataException();
        File.Delete(Next);
        using var stream = new FileStream(Next, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
            foreach (var name in release.Files.Keys.Append(InstalledRelease.Receipt))
                zip.CreateEntryFromFile(ComponentFiles.SafePath(source, name), name, CompressionLevel.NoCompression);
        stream.Flush(true);
    }

    internal void Activate()
    {
        ComponentFiles.Regular(profile);
        ComponentFiles.Regular(Next);
        replaced = File.Exists(current);
        if (replaced) File.Replace(Next, current, Backup);
        else File.Move(Next, current);
        activated = true;
    }

    internal void Restore()
    {
        if (!activated) return;
        if (replaced) File.Move(Backup, current, true);
        else File.Delete(current);
        activated = false;
    }

    internal void Clean()
    {
        try { File.Delete(Next); if (activated) File.Delete(Backup); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static void Seed(string source, string workers, InstalledRelease release)
    {
        var target = Path.Combine(workers, "A");
        Directory.CreateDirectory(target);
        foreach (var name in release.Files.Keys.Append(InstalledRelease.Receipt)) ComponentFiles.Copy(source, target, name);
        var actual = InstalledRelease.Read(target);
        if (actual.Version != release.Version) throw new InvalidDataException();
        actual.Verify(target);
    }

    private static InstalledRelease? Inspect(string slot)
    {
        try
        {
            ComponentFiles.Regular(slot);
            var release = InstalledRelease.Read(slot);
            release.Verify(slot);
            return release;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    internal async Task<bool> Start(string workers, Func<string, Task<bool>> launch)
    {
        ComponentFiles.Regular(workers);
        var slots = new[] { Path.Combine(workers, "A"), Path.Combine(workers, "B") }
            .Select(path => (path, release: Inspect(path))).OrderByDescending(slot => slot.release?.Version).ToArray();
        string staging = Path.Combine(workers, "pending");
        try
        {
            if (File.Exists(current))
            {
                ComponentFiles.Regular(current);
                using var input = File.OpenRead(current);
                if (input.Length is <= 0 or > 536870912) throw new InvalidDataException();
                using var zip = new ZipArchive(input, ZipArchiveMode.Read, true);
                var item = zip.GetEntry(InstalledRelease.Receipt);
                if (item == null || item.Length is <= 0 or > SignedJson.Limit) throw new InvalidDataException();
                byte[] bytes = new byte[item.Length];
                using (var reader = item.Open()) reader.ReadExactly(bytes);
                var next = InstalledRelease.Parse(bytes);
                if (slots[0].release is not { } active || next.Version > active.Version)
                {
                    if (slots[0].release is { } old)
                    {
                        ReleaseIndex.CheckDependency(old.Runtime, next.Runtime);
                        ReleaseIndex.CheckDependency(old.Frpc, next.Frpc);
                    }
                    ComponentFiles.Discard(staging);
                    Directory.CreateDirectory(staging);
                    input.Position = 0;
                    ComponentFiles.Unpack(input, staging, "full");
                    next.Verify(staging);
                    string slot = slots[1].path;
                    ComponentFiles.Discard(slot);
                    ComponentFiles.MoveDirectory(staging, slot);
                    next.Verify(slot);
                    if (await launch(slot)) return true;
                    ComponentFiles.Discard(slot);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception) { }
        foreach (var slot in slots)
            if (slot.release != null && Inspect(slot.path) != null && await launch(slot.path)) return true;
        return false;
    }

    internal static async Task<int> Run(string sid)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User?.IsWellKnown(WellKnownSidType.LocalServiceSid) != true || !new SecurityIdentifier(sid).IsAccountSid()) return 2;
        string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FRPDeskLink-" + sid);
        if (!string.Equals(Environment.ProcessPath, Path.Combine(home, Host), StringComparison.OrdinalIgnoreCase)) return 2;
        var folder = Microsoft.Win32.Registry.GetValue(
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\" + sid, "ProfileImagePath", null) as string;
        if (string.IsNullOrEmpty(folder) || !Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\")) return 2;
        var profile = Path.Combine(folder, "AppData", "Local", "FRPDeskLink", "FRPDeskLink.Boot");
        if (!File.Exists(Path.Combine(profile, "enabled"))) return 2;
        Process? worker = null;
        async Task<bool> Launch(string slot)
        {
            var start = new ProcessStartInfo(Path.Combine(slot, InstalledRelease.Client))
            {
                WorkingDirectory = slot, UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true,
                ArgumentList = { "--boot-worker", sid }
            };
            using var file = File.OpenRead(start.FileName);
            var child = Process.Start(start) ?? throw new IOException();
            try
            {
                if (await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(40)) != "ready") return false;
                worker = child;
                return true;
            }
            catch (TimeoutException) { return false; }
            finally
            {
                if (worker == null)
                {
                    using (child)
                    {
                        if (!child.HasExited) child.Kill();
                        await child.WaitForExitAsync();
                    }
                }
            }
        }
        if (!await new ComponentBoot(profile).Start(Path.Combine(home, Workers), Launch))
        {
            // Migration can be cancelled after the task was upgraded. Keep the approved v2 host usable.
            string legacy = Path.Combine(home, "BootHost.exe");
            if (!File.Exists(legacy)) return 3;
            worker = Process.Start(new ProcessStartInfo(legacy) { WorkingDirectory = home, UseShellExecute = false,
                CreateNoWindow = true, ArgumentList = { "--background", sid } });
        }
        using (worker) await worker!.WaitForExitAsync();
        return 0;
    }
}
