using System.Diagnostics;
using System.Globalization;

namespace DeskLink;

internal static class UpdateInstall
{
#if LOCAL_BUILD
    internal static bool Portable => false;
#else
    internal static bool Portable => string.Equals(Environment.ProcessPath,
        Path.Combine(AppContext.BaseDirectory, UpdatePackage.Client), StringComparison.OrdinalIgnoreCase)
        && !File.Exists(Path.Combine(AppContext.BaseDirectory, "FRPDeskLink.dll"));
#endif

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
        IProgress<UpdateProgress> progress, CancellationToken token, bool full = false)
    {
        if (!Portable || release.Version <= UpdateFeed.Current) throw new InvalidOperationException();
        var id = Guid.NewGuid();
        var package = new UpdatePackage(AppContext.BaseDirectory, id);
        package.Create();
        Process? helper = null;
        bool handedOff = false;
        try
        {
            await Task.Run(() => feed.PrepareComponents(release, AppContext.BaseDirectory, package.Stage, UpdateFeed.Current,
                progress, token, runtime.DataDirectory, full), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            string helperPath = Path.Combine(package.Stage, "Maintenance.exe");
            File.Copy(Path.Combine(package.Stage, "new", InstalledRelease.Tool), helperPath);
            var manifest = InstalledRelease.Read(Path.Combine(package.Stage, "new"));
            if (!ComponentFiles.Matches(package.Stage, "Maintenance.exe", manifest.Files[InstalledRelease.Tool]))
                throw new InvalidDataException();
            helper = Start(helperPath, true, "--apply-update", Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
                id.ToString("N"), release.Index!.InstallHash);
            // Redirected process pipes can block a read. Bound the wait in the caller.
            Task<string?> Reply(int seconds) => helper.StandardOutput.ReadLineAsync(CancellationToken.None)
                .AsTask().WaitAsync(TimeSpan.FromSeconds(seconds), token);
            if (await Reply(90).ConfigureAwait(false) != "ready")
                throw new InvalidDataException();
            token.ThrowIfCancellationRequested();
            if (runtime.Autostart)
            {
                progress.Report(new(UpdateStep.PreparingBoot));
                await runtime.PrepareAutostartUpdate(id).ConfigureAwait(false);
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
            if (!handedOff) ComponentFiles.CleanStage(AppContext.BaseDirectory, id);
            if (token.IsCancellationRequested) UpdateFeed.ClearTransfers(runtime.DataDirectory);
        }
    }

    // Only a child we launched ourselves that failed the startup handshake.
    private static void StopUnresponsiveChild(Process child)
    {
        if (child.WaitForExit(2000)) return;
        child.Kill();
        child.WaitForExit(5000);
    }

    internal static void Acknowledge()
    {
        Console.WriteLine("started");
        Console.Out.Flush();
    }

    internal static async Task CleanAfterUpdate(Guid id)
    {
        UpdatePackage.MigrateLicenses(AppContext.BaseDirectory);
        var package = new UpdatePackage(AppContext.BaseDirectory, id);
        // Windows holds the helper executable open until its process has exited.
        for (int i = 0; i < 40; ++i)
        {
            await Task.Delay(250).ConfigureAwait(false);
            ComponentFiles.CleanStage(AppContext.BaseDirectory, id);
            if (!Directory.Exists(package.Stage)) break;
        }
    }
}
