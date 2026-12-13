using System.Diagnostics;
using System.Security.Principal;

namespace DeskLink;

// The scheduled program remains fixed and runs under LocalService. Its only
// executable inputs are the two protected slots, never paths from the user.
internal sealed class BootHost(string installation, BootProfile profile, Version baseline)
{
    internal const string Cache = "Workers";
    internal const string LegacyInbox = "startup.bin";
    private readonly string directory = Path.Combine(installation, Cache);
    private readonly string inbox = Path.Combine(profile.Root, LegacyInbox);
    private string Active => Path.Combine(directory, "active");
    private string Slot(byte index) => Path.Combine(directory, index == 0 ? "A.exe" : "B.exe");
    private sealed record Entry(byte Index, ReleaseProof Proof);

    private static bool Recoverable(Exception e) => e is IOException or UnauthorizedAccessException or
        InvalidDataException or System.Security.Cryptography.CryptographicException or System.ComponentModel.Win32Exception;

    private static void Check(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
    }

    private Entry? Previous()
    {
        if (!File.Exists(Active)) return null;
        Check(Active);
        using var file = File.OpenRead(Active);
        int slot = file.ReadByte();
        if (file.Length != ReleaseProof.Size + 1 || slot is not (0 or 1)) throw new InvalidDataException();
        var proof = ReleaseProof.Read(file);
        return proof.Version > baseline ? new((byte)slot, proof) : null;
    }

    private Entry? Stage(Entry? old)
    {
        if (!File.Exists(inbox)) return null;
        Check(inbox);
        using var input = File.OpenRead(inbox);
        if (input.Length is <= ReleaseProof.Size or > UpdateFeed.MaxArchive) throw new InvalidDataException();
        var proof = ReleaseProof.Read(input);
        if (proof.Version <= (old?.Proof.Version ?? baseline)) return null;
        byte index = old?.Index == 0 ? (byte)1 : (byte)0;
        string target = Slot(index);
        File.Delete(target);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
        output.Flush(true);
        return new(index, proof);
    }

    private async Task<bool> StartVerified(Entry entry, Func<string, Task<bool>> start)
    {
        var path = Slot(entry.Index);
        Check(path);
        // Deny replacement between verification and the worker's startup acknowledgement.
        using var image = File.OpenRead(path);
        entry.Proof.VerifyClient(image);
        return await start(path);
    }

    internal async Task<bool> StartWorker(Func<string, Task<bool>> start)
    {
        Entry? old = null;
        try
        {
            Check(directory);
            old = Previous();
            if (Stage(old) is { } next && await StartVerified(next, start))
            {
                try { Storage.Write(Active, [next.Index, .. next.Proof.Receipt]); }
                catch (Exception e) when (Recoverable(e)) { /* Keep the live worker and retry next boot. */ }
                return true;
            }
        }
        catch (Exception e) when (Recoverable(e)) { }
        try { return old != null && await StartVerified(old, start); }
        catch (Exception e) when (Recoverable(e)) { return false; }
    }

    internal async Task Run(SecurityIdentifier owner)
    {
        if (!profile.Enabled || !profile.Exists) throw new InvalidDataException();
        Process? worker = null;
        async Task<bool> Start(string path)
        {
            var info = new ProcessStartInfo(path)
            {
                WorkingDirectory = directory, UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardOutput = true
            };
            info.ArgumentList.Add("--boot-worker");
            info.ArgumentList.Add(owner.Value);
            var child = Process.Start(info) ?? throw new IOException();
            try
            {
                if (await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(40)) != "ready")
                    return false;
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
        if (await StartWorker(Start))
        {
            using (worker) await worker!.WaitForExitAsync();
        }
        else
        {
            // First boot, invalid candidate or failed startup: retain the originally approved version.
            await new BackgroundAgent(profile, Path.Combine(installation, "frpc.exe"), owner).Run();
        }
    }

    internal static void Clean(string installation)
    {
        var path = Path.Combine(installation, Cache);
        if (!Directory.Exists(path) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) return;
        foreach (var file in new[] { "A.exe", "B.exe", "active", "active.next", "active.bak" })
            try { File.Delete(Path.Combine(path, file)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (!Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
    }
}
