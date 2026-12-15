using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using DeskLink;

internal sealed class TestBootTask : IBootTask
{
    internal bool Enabled, Reject;
    internal int Changes;
    public Task Change(bool enable)
    {
        if (Reject) throw new InvalidOperationException("synthetic cancellation");
        Enabled = enable; ++Changes;
        return Task.CompletedTask;
    }
}

internal static partial class Checks
{
    private static void CheckUpgrade(string root)
    {
        var storage = new Storage(root);
        var state = storage.Load();
        using var cert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(state.Identity, null);
        string id = Values.Id(cert), member = new('a', 64), removed = new('b', 64);
        state = state with
        {
            Registry = new Registry(id, 987, 9, [new Device(id, "A", 17501), new Device(member, "B", 17502, 9)], [removed], true),
            RemovedNames = new() { [removed] = "C" }, Mappings = new() { [member] = 18181 },
            Server = new("127.0.0.1", 7000, "synthetic"), Settings = new("A", 17501, 3390, true)
        };
        var legacy = JsonSerializer.SerializeToNode(state)!.AsObject();
        legacy.Remove("FormatVersion");
        string path = Path.Combine(root, "device.dat");
        byte[] v0 = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(legacy), null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(path, v0);
        var current = storage.Load();
        byte[] converted = File.ReadAllBytes(path);
        Must(JsonSerializer.Serialize(current) == JsonSerializer.Serialize(state) && !converted.SequenceEqual(v0) &&
            File.ReadAllBytes(path + ".bak").SequenceEqual(v0), "old profile converted before use with identity, owner, credentials, ports and removal list preserved");
        storage.Load();
        Must(converted.SequenceEqual(File.ReadAllBytes(path)), "no second conversion");
        foreach (var invalid in new[] { state with { FormatVersion = 99 }, state with { FormatVersion = 0, Identity = [] } })
        {
            byte[] bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(invalid), null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(path, bytes);
            bool rejected = false;
            try { storage.Load(); } catch (InvalidDataException) { rejected = true; }
            Must(rejected && File.ReadAllBytes(path).SequenceEqual(bytes), "unsupported or damaged identity preserved");
        }
    }

    private static async Task CheckData(TcpClient client, string message)
    {
        var stream = client.GetStream();
        using var timer = new CancellationTokenSource(6000);
        await stream.WriteAsync(new byte[] { 0x68 }, timer.Token);
        byte[] echo = new byte[1];
        await stream.ReadExactlyAsync(echo, timer.Token);
        Must(echo[0] == 0x68, message);
    }

    private static async Task<int> CheckBoot(string workspace, string root)
    {
        Directory.CreateDirectory(root);
        var sid = BootProfile.User;
        // TASK_VALIDATE_ONLY checks the XML without registering any task.
        dynamic service = BootTask.Scheduler();
        dynamic definition = BootTask.Definition((object)service, sid, BootTask.DirectoryFor(sid));
        service.GetFolder(@"\").RegisterTaskDefinition("FRPDeskLink-Validation-" + Guid.NewGuid().ToString("N"),
            definition, 1, BootProfile.LocalService.Value, null, 5, null);
        Must(definition.Triggers.Count == 1 && definition.Triggers.Item(1).Type == 8 &&
            definition.Principal.LogonType == 5 && definition.Settings.ExecutionTimeLimit == "PT0S" &&
            !definition.Settings.Hidden && !definition.Settings.DisallowStartIfOnBatteries &&
            !definition.Settings.StopIfGoingOnBatteries && definition.Settings.MultipleInstances == 2 &&
            definition.Actions.Item(1).Path == Path.Combine(BootTask.DirectoryFor(sid), "BootHost.exe") &&
            definition.Actions.Item(1).Arguments == "--background " + sid.Value, "Windows Task Scheduler accepts fixed LocalService boot host in memory");
        dynamic split = BootTask.Definition((object)service, sid, BootTask.DirectoryFor(sid), split: true);
        service.GetFolder(@"\").RegisterTaskDefinition("FRPDeskLink-Validation-" + Guid.NewGuid().ToString("N"),
            split, 1, BootProfile.LocalService.Value, null, 5, null);
        Must(split.RegistrationInfo.Source == "FRPDeskLink.Boot.v3" &&
            split.Triggers.Item(1).Type == 8 && split.Principal.LogonType == 5 &&
            split.Actions.Item(1).Path == Path.Combine(BootTask.DirectoryFor(sid), ComponentBoot.Host) &&
            split.Actions.Item(1).Arguments == "--background " + sid.Value,
            "Windows validates the v3 Native AOT startup host without registering it");
        string startup = @"Software\FRPDeskLink-Checks-" + Guid.NewGuid().ToString("N");
        string data = Path.Combine(root, "owner");
        string exe = Path.Combine(workspace, "frp", "frpc.exe");
        var scheduler = new TestBootTask();
        var boot = new BootProfile(data);
        using var ct = new CancellationTokenSource();
        using var target = new TcpListener(IPAddress.Loopback, 0);
        target.Start();
        _ = Mock(target, 0x41, ct.Token);
        int targetPort = ((IPEndPoint)target.LocalEndpoint).Port;
        var server = new ServerOptions("127.0.0.1", Free(), Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));
        string config = Path.Combine(root, "frps.toml");
        File.WriteAllText(config, $"bindAddr=\"127.0.0.1\"\nbindPort={server.Port}\nauth.token=\"{server.Token}\"\n");
        var start = new ProcessStartInfo(Path.Combine(workspace, "frp", "frps.exe")) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("-c"); start.ArgumentList.Add(config);
        using var frps = Process.Start(start)!;
        frps.BeginOutputReadLine(); frps.BeginErrorReadLine();
        Process? worker = null;
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(startup);
            key.SetValue("FRPDeskLink", "old --tray");
            var desktop = new DesktopRuntime(data, exe, startup, scheduler);
            var settings = new Settings("MASTER", 28421, targetPort, true);
            var probe = Guid.NewGuid();
            Must((await desktop.Agent.Execute(new("probe", Server: server, ProbeId: probe))).Ok, "boot server login");
            var profile = (await desktop.Agent.Execute(new("save-profile", Alias: "Office", Settings: settings, Server: server, MakeOwner: true, ProbeId: probe))).ProfileId;
            Must((await desktop.Agent.Execute(new("probe", ProfileId: profile, ProbeId: probe))).Ok, "test saved boot profile");
            Must(desktop.LegacyLogin && !desktop.Autostart && (await desktop.Agent.Execute(new("activate", ProfileId: profile, ProbeId: probe, ExpectedActive: Guid.Empty))).Ok,
                "legacy login alone does not silently enroll in boot startup");
            string ownerId = desktop.Agent.Id;
            scheduler.Reject = true;
            try { await desktop.SetAutostart(true); throw new Exception("expected rejected launch"); }
            catch (InvalidOperationException e) when (e.Message == "synthetic cancellation") { }
            Must(!boot.Exists && desktop.LegacyLogin && key.GetValue("FRPDeskLink") as string == "old --tray", "cancel restores old profile and login setting");
            scheduler.Reject = false;
            await desktop.SetAutostart(true);
            await desktop.SetAutostart(true);
            Must(boot.Enabled && scheduler.Enabled && scheduler.Changes == 1 && (key.GetValue("FRPDeskLink") as string)!.EndsWith("--tray --attach"), "one task and attach-only login");
            using var clientHttp = MockUpdates();
            await using var peer = new Agent(Path.Combine(root, "member"), exe, IPAddress.Parse("127.0.0.2"),
                fetcher: new UpdateFeed(clientHttp).FetchForPeer);
            Must((await peer.Execute(new("settings", Settings: new("CLIENT", 28422, targetPort, true), Server: server))).Ok, "enroll member after switching data writer");
            bool Online() => peer.View().Devices.Any(x => x.Id == ownerId && x.Live && x.Desktop == "已发布");
            await Wait("roster written after enable", () => Online() && boot.Store.LoadCatalog().Find(profile)!.State.Registry.Find(peer.Id) != null);
            await desktop.DisposeAsync();
            await Wait("normal quit goes offline", () => !Online());
            bool staysStopped = false;
            try { _ = new DesktopRuntime(data, exe, startup, scheduler, attach: true); } catch (StoppedAtLoginException) { staysStopped = true; }
            Must(staysStopped, "login cannot relaunch an explicitly stopped instance");
            var bundle = new FrpcComponents(data, exe).Bundle;
            FrpcComponents.Stage(data, exe, bundle.Hash);
            FrpcComponents.Stage(boot.Root, exe, bundle.Hash);
            boot.Store.SaveCatalog(boot.Store.LoadCatalog() with { Frpc = new(bundle) });
            var originalKey = boot.ReadKey();
            string keyPath = Path.Combine(boot.Root, "channel.key");
            Must(File.ReadAllBytes(keyPath).Length > 32, "IPC key encrypted on first setup");
            File.WriteAllBytes(keyPath, originalKey);
            File.WriteAllText(Path.Combine(boot.Root, "managed.json.bak"), server.Token);
            var processInfo = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root };
            if (string.Equals(Path.GetFileNameWithoutExtension(processInfo.FileName), "dotnet", StringComparison.OrdinalIgnoreCase))
                processInfo.ArgumentList.Add(typeof(Checks).Assembly.Location);
            foreach (string arg in new[] { workspace, data, "worker" }) processInfo.ArgumentList.Add(arg);
            worker = Process.Start(processInfo)!;
            await Wait("separate background process online before any tray", Online);
            Must(File.ReadAllBytes(keyPath).Length > 32 && boot.ReadKey().SequenceEqual(originalKey) &&
                !File.Exists(keyPath + ".bak"), "old IPC key migrated in place without a plaintext backup");
            Must(!Directory.EnumerateFiles(data, "*.json*", SearchOption.AllDirectories).Any() &&
                Directory.EnumerateFiles(data, "device.dat*", SearchOption.AllDirectories)
                    .All(path => !System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains(server.Token)),
                "boot worker keeps credentials encrypted with no JSON on disk");
            int port = peer.View().Devices.Single(x => x.Id == ownerId).LocalPort;
            using var connection = await OpenMapped(port, 0x41, "127.0.0.2");
            File.WriteAllText(Path.Combine(data, "managed.json"), server.Token);
            var first = new DesktopRuntime(data, exe, startup, scheduler, attach: true);
            Must(first.Agent.View().Frpc is { Manual: true, Running: true } reported &&
                reported.Selected == bundle, "tray sees the worker's selected executable and running status");
            Must(!Directory.EnumerateFiles(data, "*.json*", SearchOption.AllDirectories).Any(), "tray attach cleans idle user-profile JSON");
            Must(first.Agent is BackgroundClient && first.Agent.Id == ownerId && first.Agent.View().Owner && first.Agent.View().Server!.Token == "", "tray attaches to existing owner and receives no server secret");
            Must(TrayStatus.From(first.Agent.View()).Usage == Ui.L("DesktopIncoming") &&
                first.Agent.View().Devices.Single(d => d.Id == peer.Id).Usage == DesktopUsage.Outgoing,
                "tray gets both established desktop directions from the pre-login worker");
            var history = await first.Agent.Execute(new("logs", ProfileId: profile, Logs: new(DateTime.Today.AddDays(-1), DateTime.Today)));
            Must(history.LogPage!.Entries.Count(x => x.Code == EventCode.Enabled) >= 2, "tray and background share encrypted history");
            await CheckData(connection, "established session survives tray login");
            await TestUpdateBridge(first.Agent, peer, root, ct.Token);
            await CheckData(connection, "two-way update relay preserves an established desktop session");
            var second = new DesktopRuntime(data, exe, startup, scheduler, attach: true);
            Must(second.Agent is BackgroundClient && (await second.Agent.Execute(new("test", peer.Id, ProfileId: profile))).Ok, "second login uses the same background agent, desktop test via IPC");
            await CheckData(connection, "session survives reconnect to worker");
            Must((await second.Agent.Execute(new("save-profile", ProfileId: profile, Alias: "Office", Settings: settings with { Start = 28481 }, Server: server with { Token = "" }))).Ok, "tray updates live settings via IPC");
            scheduler.Reject = true;
            try { await second.ClearDataAndStop(); throw new Exception("expected canceled removal"); }
            catch (InvalidOperationException e) when (e.Message == "synthetic cancellation") { }
            Must(boot.Enabled && scheduler.Enabled && !worker.HasExited, "declined cleanup leaves worker and data intact");
            scheduler.Reject = false;
            await second.SetAutostart(false);
            Must(!scheduler.Enabled && !boot.Enabled && key.GetValue("FRPDeskLink") == null, "disable removes task and login trigger");
            await CheckData(connection, "disabling startup retains current connection");
            await second.DisposeAsync();
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            var restored = new Storage(data).LoadCatalog().Find(profile)!.State;
            Must(worker.ExitCode == 0 && !boot.Exists && restored.Settings.Start == 28481 && restored.Registry.Owner == ownerId &&
                restored.Registry.Find(peer.Id) != null, "explicit exit stops worker and restores newest user profile");
            return 0;
        }
        finally
        {
            if (worker != null)
            {
                if (!worker.HasExited) { worker.Kill(); await worker.WaitForExitAsync(); }
                worker.Dispose();
            }
            if (!frps.HasExited) { frps.Kill(); await frps.WaitForExitAsync(); }
            ct.Cancel();
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKey(startup, false);
        }
    }
}
