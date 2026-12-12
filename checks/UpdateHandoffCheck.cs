using DeskLink;
using System.Diagnostics;
using System.Security.Cryptography;

internal static partial class Checks
{
    // Run a previous updater in isolation, including the original 1.7.x helper.
    // No real task, profile, autostart registry entry or public download is needed.
    private static async Task<int> Handoff(string workspace, string root, string oldApp, bool outage)
    {
        if (Directory.Exists(root)) throw new IOException("Use a fresh test directory.");
        if (Mutex.TryOpenExisting(@"Local\FRPDeskLink.UI." + BootProfile.User.Value, out var mutex))
        {
            mutex.Dispose();
            throw new IOException("An existing UI is running.");
        }
        Directory.CreateDirectory(root);
        var profile = new BootProfile(Path.Combine(root, "local", "FRPDeskLink"));
        profile.Prepare();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        int port = Free();
        var state = LocalState.Create();
        using var identity = new Transport(state.Identity);
        profile.Store.Save(state with
        {
            Server = new ServerOptions("127.0.0.1", port, token),
            Settings = new Settings("local-test", 29747),
            Registry = new Registry(identity.Id, DateTime.UtcNow.Ticks, 1, [new Device(identity.Id, "local-test", 29747)], [], true)
        });
        profile.Enable(true);
        string settings = Path.Combine(root, "frps.toml");
        File.WriteAllText(settings, $"bindAddr=\"127.0.0.1\"\nbindPort={port}\nauth.token=\"{token}\"\n");
        var id = Guid.NewGuid();
        var package = new UpdatePackage(root, id);
        var original = Path.Combine(oldApp, UpdatePackage.Client);
        bool legacy = Directory.Exists(Path.Combine(oldApp, "许可证"));
        string sourceNotices = legacy ? "许可证" : "licenses";
        if (legacy && UpdateFeed.Current != new Version(1, 7, 2))
            throw new InvalidOperationException("Use the 1.7.2 bridge before testing a newer release.");
        if (Directory.Exists(Path.Combine(oldApp, sourceNotices)))
        {
            Directory.CreateDirectory(Path.Combine(root, sourceNotices));
            foreach (string name in new[] { "frp.txt", "desktop.txt", "dotnet.txt", "dotnet-third-party.txt" })
                File.Copy(Path.Combine(oldApp, sourceNotices, name), Path.Combine(root, sourceNotices, name));
        }
        File.Copy(original, package.Installed);
        File.Copy(Path.Combine(workspace, "frp", "frpc.exe"), Path.Combine(root, "frpc.exe"));
        package.Create();
        File.Copy(original, package.Helper);
        string archive = legacy ? "FRPDeskLink-1.7.2-win-x64.zip" : UpdateRelease.ArchiveName(UpdateFeed.Current);
        File.Copy(Path.Combine(workspace, "dist", archive), package.Archive);
        string hash = Blob(File.OpenRead(package.Archive));

        Process Launch(string exe, bool pipe, params string[] args)
        {
            var start = new ProcessStartInfo(exe)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)!,
                RedirectStandardInput = pipe, RedirectStandardOutput = true, RedirectStandardError = !pipe
            };
            start.Environment["LOCALAPPDATA"] = Path.Combine(root, "local");
            start.Environment["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Path.Combine(root, "extract");
            start.Environment["HTTPS_PROXY"] = "http://127.0.0.1:1";
            foreach (var arg in args) start.ArgumentList.Add(arg);
            var proc = Process.Start(start)!;
            if (!pipe) { proc.BeginOutputReadLine(); proc.BeginErrorReadLine(); }
            return proc;
        }
        static void Stop(Process p)
        {
            if (!p.HasExited) { p.Kill(); p.WaitForExit(8000); }
        }
        using var server = Launch(Path.Combine(workspace, "frp", "frps.exe"), false, "-c", settings);
        using var parent = Launch(package.Installed, false, "--tray");
        Process? helper = null;
        try
        {
            bool Running()
            {
                try { using var held = profile.Lock(); return false; }
                catch (IOException) { return true; }
            }
            await Wait("isolated old desktop holds boot profile", Running);
            helper = Launch(package.Helper, true, "--apply-update", parent.Id.ToString(), UpdateFeed.Current.ToString(), hash);
            async Task<string?> Reply() => await helper.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(25));
            Must(await Reply() == "ready", "real helper verifies signed archive before requesting exit");
            await helper.StandardInput.WriteLineAsync("prepare-boot");
            Must(await Reply() == "staged" && !parent.HasExited && Running(), "boot payload prepared while old desktop still running");
            if (outage) Stop(server);
            await helper.StandardInput.WriteLineAsync("install-online");
            helper.StandardInput.Close();
            Stop(parent);
            if (!helper.WaitForExit(110000)) throw new TimeoutException("helper did not finish");
            Must(helper.ExitCode == (outage ? 4 : 0), "helper exits with expected status " + helper.ExitCode);
            await Wait("new or restored desktop acknowledges startup", () => Running() && !Directory.Exists(package.Stage));
            Must(FileVersionInfo.GetVersionInfo(package.Installed).FileVersion == FileVersionInfo.GetVersionInfo(
                outage ? original : Path.Combine(workspace, "dist", $"FRPDeskLink-{UpdateFeed.Current}-win-x64", UpdatePackage.Client)).FileVersion &&
                File.Exists(new BootDelivery(profile).Current) != outage,
                outage ? "outage restores desktop and previous boot state without user input" : "online update activates desktop and boot payload without further approval");
            if (legacy)
            {
                string expected = Path.Combine(root, outage ? "许可证" : "licenses");
                Must(Directory.GetFiles(expected).Length == 4 && !Directory.Exists(Path.Combine(root, outage ? "licenses" : "许可证")),
                    outage ? "rollback keeps the complete old license directory" : "old helper upgrade removes the legacy license directory");
            }
            return 0;
        }
        finally
        {
            if (helper != null) { Stop(helper); helper.Dispose(); }
            Stop(parent);
            foreach (var p in Process.GetProcessesByName("FRPDeskLink"))
            {
                using (p)
                {
                    if (!p.HasExited && string.Equals(p.MainModule?.FileName, package.Installed, StringComparison.OrdinalIgnoreCase)) Stop(p);
                }
            }
            Stop(server);
        }
    }
}
