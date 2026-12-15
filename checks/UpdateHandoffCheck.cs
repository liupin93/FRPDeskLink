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
        var original = Path.Combine(oldApp, UpdatePackage.Client);
        bool installed = File.Exists(Path.Combine(oldApp, InstalledRelease.Receipt));
        bool split = installed || FileVersionInfo.GetVersionInfo(original).FileVersion == "1.7.5.0";
        if (!split && Mutex.TryOpenExisting(@"Local\FRPDeskLink.UI." + BootProfile.User.Value, out var mutex))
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
        var package = new LegacyPackage(root, id);
        var targetVersion = split ? UpdateFeed.Current : BridgeVersion;
        bool legacy = Directory.Exists(Path.Combine(oldApp, "许可证"));
        string sourceNotices = legacy ? "许可证" : "licenses";
        if (legacy && UpdateFeed.Current != new Version(1, 7, 2))
            throw new InvalidOperationException("Use the 1.7.2 bridge before testing a newer release.");
        if (installed)
        {
            var previous = InstalledRelease.Read(oldApp);
            previous.Verify(oldApp);
            foreach (string file in previous.Files.Keys.Append(InstalledRelease.Receipt))
            {
                string dest = Path.Combine(root, file);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(Path.Combine(oldApp, file), dest);
            }
        }
        else if (Directory.Exists(Path.Combine(oldApp, sourceNotices)))
        {
            Directory.CreateDirectory(Path.Combine(root, sourceNotices));
            foreach (string name in new[] { "frp.txt", "desktop.txt", "dotnet.txt", "dotnet-third-party.txt" })
                File.Copy(Path.Combine(oldApp, sourceNotices, name), Path.Combine(root, sourceNotices, name));
        }
        if (!installed)
        {
            File.Copy(original, package.Installed);
            File.Copy(Path.Combine(workspace, "frp", "frpc.exe"), Path.Combine(root, "frpc.exe"));
        }
        package.Create();
        string executable, hash;
        if (split)
        {
            using var web = new System.Net.Http.HttpClient(new ComponentServer(Dist(workspace)));
            var feed = new UpdateFeed(web);
            var baseline = installed ? InstalledRelease.Read(oldApp).Version : BridgeVersion;
            var target = await feed.LatestComponents(baseline, CancellationToken.None) ?? throw new InvalidOperationException();
            await feed.PrepareComponents(target, root, package.Stage, baseline, new Status(), CancellationToken.None, root, false);
            executable = Path.Combine(package.Stage, "Maintenance.exe");
            File.Copy(Path.Combine(package.Stage, "new", InstalledRelease.Tool), executable);
            hash = target.Index!.InstallHash;
        }
        else
        {
            executable = package.Helper;
            File.Copy(original, executable);
            File.Copy(Path.Combine(Dist(workspace), UpdateRelease.ArchiveName(targetVersion)), package.Archive);
            hash = Blob(File.OpenRead(package.Archive));
        }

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
        using var neighbour = await Neighbour.Start(workspace, root, new("127.0.0.1", port, token));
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
            helper = Launch(executable, true, "--apply-update", parent.Id.ToString(), split ? id.ToString("N") : targetVersion.ToString(), hash);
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
            Must(FileVersionInfo.GetVersionInfo(package.Installed).FileVersion == (outage ?
                FileVersionInfo.GetVersionInfo(original).FileVersion : targetVersion + ".0") &&
                File.Exists(Path.Combine(profile.Root, split ? ComponentBoot.Inbox : BootDelivery.FileName)) != outage,
                outage ? "outage restores desktop and previous boot state without user input" : "online update activates desktop and boot payload without further approval");
            if (installed)
            {
                // The old 1.9.x desktop already migrated the fixture before
                // handing off. Check the actual format without migrating it here.
                bool oldFormat = outage && InstalledRelease.Read(oldApp).Version < new Version(1, 9, 0);
                var current = oldFormat ? profile.Store.Load() :
                    (profile.Store.ReadCatalog() ?? throw new InvalidDataException("missing restored catalog")).Profiles.Single().State;
                Must(current.Registry.Owner == identity.Id && current.Registry.Find(identity.Id)?.Port == 29747 &&
                    current.Server?.Token == token && !File.Exists(Path.Combine(profile.Root, "device.dat.pending")),
                    "boot data format, identity, port and authentication intact");
            }
            if (legacy)
            {
                string expected = Path.Combine(root, outage ? "许可证" : "licenses");
                Must(Directory.GetFiles(expected).Length == 4 && !Directory.Exists(Path.Combine(root, outage ? "licenses" : "许可证")),
                    outage ? "rollback keeps the complete old license directory" : "old helper upgrade removes the legacy license directory");
            }
            if (outage) Must(!neighbour.Client.HasExited, "unrelated frpc survives outage rollback");
            else await neighbour.Verify();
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
