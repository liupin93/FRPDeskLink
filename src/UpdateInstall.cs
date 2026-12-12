using System.Diagnostics;
using System.Windows;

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
    internal static async Task Prepare(UpdateFeed feed, UpdateRelease release, Func<bool> boot,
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
            await feed.Download(release, package.Archive, progress, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Copy(package.Installed, package.Helper);
            helper = Start(package.Helper, true, "--apply-update", Environment.ProcessId.ToString(),
                release.Version.ToString(), release.Blob);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(90));
            if (await helper.StandardOutput.ReadLineAsync().WaitAsync(timeout.Token).ConfigureAwait(false) != "ready")
                throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            await helper.StandardInput.WriteLineAsync(boot() ? "install-boot" : "install").ConfigureAwait(false);
            handedOff = true;
        }
        finally
        {
            if (helper != null)
            {
                helper.StandardInput.Dispose();
                if (!handedOff && !helper.HasExited)
                {
                    try { await helper.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
                    catch (TimeoutException) { StopUnresponsiveChild(helper); }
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
        bool boot;
        try
        {
            using var parent = Process.GetProcessById(pid);
            if (!string.Equals(parent.MainModule?.FileName, package.Installed, StringComparison.OrdinalIgnoreCase)) return 2;
            package.Extract(version, blob, CancellationToken.None);
            Console.WriteLine("ready");
            Console.Out.Flush();
            string? command = Console.ReadLine();
            if (command is not ("install" or "install-boot")) return 2;
            boot = command == "install-boot";
            if (!parent.WaitForExit(90000)) throw new TimeoutException();
        }
        catch (Exception) { return 3; }

        bool workerChanged = false;
        try
        {
            package.Install();
            if (boot)
            {
                BootTask.Refresh(package.Installed).GetAwaiter().GetResult();
                workerChanged = true;
            }
            Launch(package, id, "updated");
            return 0;
        }
        catch (Exception)
        {
            try
            {
                package.Restore();
                if (workerChanged) BootTask.Refresh(package.Installed).GetAwaiter().GetResult();
                Launch(package, id, "restored");
            }
            catch (Exception)
            {
                MessageBox.Show(Ui.L("UpdateRecovery", package.Stage), "FRPDeskLink",
                    MessageBoxButton.OK, MessageBoxImage.Error);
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
