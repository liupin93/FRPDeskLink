using System.Diagnostics;
using System.Globalization;

namespace DeskLink;

internal static class UpdateInstall
{
    internal static bool Portable => string.Equals(Environment.ProcessPath,
        Path.Combine(AppContext.BaseDirectory, UpdatePackage.Client), StringComparison.OrdinalIgnoreCase)
        && !File.Exists(Path.Combine(AppContext.BaseDirectory, "FRPDeskLink.dll"));

    private static Process Start(string exe, bool input, params string[] args)
    {
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = Path.GetDirectoryName(exe)!, UseShellExecute = false,
            RedirectStandardInput = input, RedirectStandardOutput = true, CreateNoWindow = true
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new IOException();
    }

    // The running version checks the package in a second process. The UI and FRP
    // stay live until the helper has finished extracting and signals readiness.
    internal static async Task Prepare(UpdateFeed feed, UpdateRelease release, DesktopRuntime runtime,
        IProgress<UpdateProgress> progress, CancellationToken token)
    {
        if (!Portable || release.Version <= UpdateFeed.Current) throw new InvalidOperationException();
        var id = Guid.NewGuid();
        var package = new UpdatePackage(AppContext.BaseDirectory, id);
        package.Create();
        Process? helper = null;
        bool handedOff = false;
        try
        {
            await feed.Download(release, package.Archive, progress, token, runtime.DataDirectory).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Copy(package.Installed, package.Helper);
            helper = Start(package.Helper, true, "--apply-update", Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
                release.Version.ToString(), release.Blob);
            // Redirected process pipes can block a read. Bound the wait in the caller.
            Task<string?> Reply(int seconds) => helper.StandardOutput.ReadLineAsync(CancellationToken.None)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(seconds), token);
            if (await Reply(90).ConfigureAwait(false) != "ready")
                throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            if (runtime.Autostart)
            {
                progress.Report(new(UpdateStep.PreparingBoot));
                await runtime.PrepareAutostartUpdate().ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                await helper.StandardInput.WriteLineAsync("prepare-boot").ConfigureAwait(false);
                if (await Reply(60).ConfigureAwait(false) != "staged")
                    throw new IOException();
            }
            token.ThrowIfCancellationRequested();
            var before = runtime.Agent.View();
            bool online = !before.Removed && before.Network == "FRP 已连接";
            await helper.StandardInput.WriteLineAsync(online ? "install-online" : "install").ConfigureAwait(false);
            handedOff = true;
        }
        finally
        {
            if (helper != null)
            {
                helper.StandardInput.Dispose();
                if (!handedOff && !helper.HasExited)
                {
                    // Even on cancellation, wait for the child to release the staging files.
                    using var teardown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    try { await helper.WaitForExitAsync(teardown.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { StopUnresponsiveChild(helper); }
                }
                helper.Dispose();
            }
            if (!handedOff) package.Clean();
        }
    }

    // This entry point accepts no paths or URLs. It only operates on the parent
    // installation, and only after its exact process has consented and exited.
    internal static int Apply(string parentId, string requested, string blob)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        if (!Portable || dir.Parent is null || !int.TryParse(parentId, out int pid) ||
            !Version.TryParse(requested, out var version) || version <= UpdateFeed.Current ||
            !Guid.TryParseExact(dir.Name.Split('-').Last(), "N", out var id) || dir.Name != UpdatePackage.Folder(id))
            return 2;
        var package = new UpdatePackage(dir.Parent.FullName, id);
        BootDelivery? boot = null;
        bool online;
        try
        {
            using var parent = Process.GetProcessById(pid);
            if (!string.Equals(parent.MainModule?.FileName, package.Installed, StringComparison.OrdinalIgnoreCase)) return 2;
            package.Extract(version, blob, CancellationToken.None);
            Console.WriteLine("ready");
            Console.Out.Flush();
            string? command = Console.ReadLine();
            if (command == "prepare-boot")
            {
                boot = new(new BootProfile(DesktopRuntime.DefaultDirectory));
                package.PrepareBoot(boot);
                Console.WriteLine("staged");
                Console.Out.Flush();
                command = Console.ReadLine();
            }
            if (command is not ("install" or "install-online")) throw new InvalidDataException();
            online = command == "install-online";
            if (!parent.WaitForExit(90000)) throw new TimeoutException();
        }
        catch (Exception) { boot?.Clean(); return 3; }

        try
        {
            package.Install();
            boot?.Activate();
            Launch(package, id, online ? "updated-online" : "updated");
            boot?.Clean();
            return 0;
        }
        catch (Exception)
        {
            // Restore the desktop even if a separate boot profile is no longer writable.
            bool bootRestored = true;
            try { boot?.Restore(); boot?.Clean(); }
            catch (Exception) { bootRestored = false; }
            try
            {
                package.Restore();
                Launch(package, id, bootRestored ? "restored" : "check-boot");
            }
            catch (Exception)
            {
                // No modal dialogs on a disconnected desktop. Keep backups for recovery.
                try { File.WriteAllText(Path.Combine(package.Stage, "recovery.txt"), Ui.L("UpdateRecovery", package.Stage)); }
                catch (Exception) { }
            }
            return 4;
        }
    }

    private static void Launch(UpdatePackage package, Guid id, string result)
    {
        using var app = Start(package.Installed, false, "--after-update", id.ToString("N"), result);
        try
        {
            var reply = app.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(90)).GetAwaiter().GetResult();
            if (reply != "started") throw new IOException();
        }
        catch
        {
            StopUnresponsiveChild(app);
            throw;
        }
    }

    // Only a child we launched ourselves that failed the startup handshake.
    private static void StopUnresponsiveChild(Process child)
    {
        if (child.WaitForExit(2000)) return;
        child.Kill();
        child.WaitForExit(5000);
    }

    internal static async Task Acknowledge(Guid id)
    {
        Console.WriteLine("started");
        Console.Out.Flush();
        UpdatePackage.MigrateLicenses(AppContext.BaseDirectory);
        var package = new UpdatePackage(AppContext.BaseDirectory, id);
        // Windows holds the helper executable open until its process has exited.
        for (int i = 0; i < 40; ++i)
        {
            await Task.Delay(250).ConfigureAwait(false);
            package.Clean();
            if (!Directory.Exists(package.Stage)) break;
        }
    }
}
