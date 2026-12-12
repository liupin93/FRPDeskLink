using System.Diagnostics;
using DeskLink;

internal static partial class Checks
{
    private static async Task CheckSignedUpdate(string root, UpdatePackage package)
    {
        using (var file = File.OpenRead(package.Archive))
        {
            var proof = ReleaseProof.VerifyArchive(file, UpdateFeed.Current, CancellationToken.None);
            Must(proof.Version == UpdateFeed.Current, "published ZIP signed by pinned release key");
        }

        var boot = new BootProfile(Path.Combine(root, "profile"));
        boot.Prepare();
        boot.Store.Save(LocalState.Create());
        boot.Enable(true);
        var delivery = new BootDelivery(boot);
        string installation = Path.Combine(root, "protected");
        Directory.CreateDirectory(Path.Combine(installation, BootHost.Cache));
        var host = new BootHost(installation, boot, new Version(1, 6, 1));
        File.WriteAllText(delivery.Current, "previous");
        package.PrepareBoot(delivery);
        Must(File.ReadAllText(delivery.Current) == "previous", "preflight leaves existing boot payload untouched");
        delivery.Activate();
        delivery.Restore();
        Must(File.ReadAllText(delivery.Current) == "previous", "failed update restores previous boot payload");
        package.PrepareBoot(delivery);
        delivery.Activate();
        delivery.Clean();
        static void Flip(string path, long offset)
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.ReadWrite);
            if (offset < 0) offset += file.Length;
            file.Position = offset;
            int b = file.ReadByte();
            file.Position = offset;
            file.WriteByte((byte)(b ^ 1));
        }
        static Task<bool> NoLaunch(string _) => throw new Exception("unverified image reached launch");
        Flip(delivery.Current, ReleaseProof.Size + 100);
        Must(!await host.StartWorker(NoLaunch), "changed executable blocked before launch");
        Flip(delivery.Current, ReleaseProof.Size + 100);
        Flip(delivery.Current, ReleaseProof.Size - 10);
        Must(!await host.StartWorker(NoLaunch), "changed worker signature rejected");
        Flip(delivery.Current, ReleaseProof.Size - 10);
        Must(!await host.StartWorker(_ => Task.FromResult(false)), "worker without startup acknowledgement falls back to fixed host");
        string? active = null;
        async Task<bool> Probe(string path)
        {
            Must(Path.GetDirectoryName(path) == Path.Combine(installation, BootHost.Cache), "boot executable from protected cache only");
            active = path;
            using var process = Process.Start(new ProcessStartInfo(path, "--version")
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true,
                Environment = { ["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(root, "probe") }
            })!;
            var line = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync();
            return process.ExitCode == 0 && line == $"FRPDeskLink {UpdateFeed.Current}.0";
        }
        Must(await host.StartWorker(Probe), "signed boot candidate actually starts and reports its version");
        File.WriteAllText(delivery.Current, "damaged");
        Must(await host.StartWorker(Probe), "corrupted inbox falls back to previous verified worker");
        Flip(active!, 100);
        Must(!await host.StartWorker(NoLaunch), "cached image rechecked on every launch");
        BootHost.Clean(installation);
        boot.Clear();
        Must(!Directory.Exists(boot.Root), "profile cleanup removes signed boot payload and backup");

        foreach (long offset in new long[] { 128, -12 })
        {
            Flip(package.Archive, offset);
            try
            {
                using var input = File.OpenRead(package.Archive);
                ReleaseProof.VerifyArchive(input, UpdateFeed.Current, CancellationToken.None);
                throw new Exception("unexpected signature acceptance");
            }
            catch (InvalidDataException) { Console.WriteLine($"PASS rejected ZIP modification at {offset}"); }
            Flip(package.Archive, offset);
        }
    }
}
