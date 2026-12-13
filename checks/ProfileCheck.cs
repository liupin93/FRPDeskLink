using DeskLink;
using System.Diagnostics;
using System.Net;
using System.Text;

internal static partial class Checks
{
    private static async Task CheckProfiles(string workspace, string root, ServerOptions initial, Agent peer, int rdp)
    {
        string path = Path.Combine(root, "local"), binary = Path.Combine(workspace, "frp", "frpc.exe");
        var store = new Storage(path);
        var first = store.Load();
        var id = ServerProfile.CertificateId(first);
        first = Agent.WithOwner(first with { Server = initial, Settings = new("A", 25010), Mappings = new() { ["custom"] = 25006 } }, id);
        store.Save(first);
        await CheckHistory(root, first);
        var original = File.ReadAllBytes(Path.Combine(path, "device.dat"));
        store.LoadCatalog(true);
        store.DiscardUpgrade();
        Must(File.ReadAllBytes(Path.Combine(path, "device.dat")).SequenceEqual(original), "discarded upgrade preserves 1.8 profile");
        store.LoadCatalog(true);
        try { store.CommitUpgrade(() => throw new IOException()); throw new Exception("failed acknowledgement accepted"); }
        catch (IOException) { store.DiscardUpgrade(); }
        Must(File.ReadAllBytes(Path.Combine(path, "device.dat")).SequenceEqual(original), "failed acknowledgement restores old encrypted bytes");
        var servers = new List<Process>();
        ServerOptions Start()
        {
            var cfg = new ServerOptions("127.0.0.1", Free(), Guid.NewGuid().ToString("N"));
            string file = Path.Combine(root, cfg.Port + ".toml");
            File.WriteAllText(file, $"bindAddr=\"127.0.0.1\"\nbindPort={cfg.Port}\nauth.token=\"{cfg.Token}\"\n");
            var info = new ProcessStartInfo(Path.Combine(workspace, "frp", "frps.exe"))
            {
                WorkingDirectory = root, CreateNoWindow = true, UseShellExecute = false, ArgumentList = { "-c", file },
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            var proc = Process.Start(info)!;
            servers.Add(proc);
            proc.BeginOutputReadLine(); proc.BeginErrorReadLine();
            return cfg;
        }
        try
        {
            var second = Start(); var third = Start();
            await using (var manager = new ProfileManager(path, binary))
            {
                async Task<Response> Run(Command cmd)
                {
                    var r = await manager.Execute(cmd);
                    if (!r.Ok) throw new Exception(cmd.Op + " " + r.Message);
                    return r;
                }
                async Task<Guid> Test(Guid selected, ServerOptions? cfg = null)
                {
                    var proof = Guid.NewGuid();
                    await Run(new("probe", ProfileId: selected, Server: cfg, ProbeId: proof));
                    return proof;
                }
                async Task<Guid> Add(string alias, ServerOptions cfg, int start, bool owner)
                {
                    var probe = await Test(Guid.Empty, cfg);
                    return (await Run(new("save-profile", Alias: alias, Server: cfg, Settings: new(alias, start),
                        MakeOwner: owner, ProbeId: probe))).ProfileId;
                }
                async Task Switch(Guid selected) => await Run(new("activate", ProfileId: selected, ProbeId: await Test(selected),
                    ExpectedActive: manager.View().ActiveId, Impact: ProfileManager.Affected(manager.View())));
                var a = manager.View().ActiveId;
                Must(a != Guid.Empty && manager.Id == id && manager.View().Owner && manager.View().Profiles.Single().Alias == "默认服务器" &&
                    store.LoadCatalog().Find(a)!.State.Mappings["custom"] == 25006, "migrates old active profile");
                Ui.Use(LanguageChoice.English);
                Must(manager.View().Alias == "Default server" && TrayStatus.From(manager.View()).ServerName == "Default server" &&
                    store.LoadCatalog().Find(a)!.MatchesAlias("DEFAULT SERVER"), "migrated alias follows the tray language");
                Ui.Use(LanguageChoice.Chinese);
                await Wait("active server online", () => manager.Running!.View().Network == "FRP 已连接");
                var configured = await peer.Execute(new("settings", Settings: new("B", 25010, rdp, true), Server: initial));
                Must(configured.Ok, "configure mock desktop");
                await Wait("peer ready", () => manager.View().Devices.Any(x => x.Id == peer.Id && x.Live && x.Desktop == "已发布"));
                Guid b, c;
                using (var client = await OpenMapped(manager.View().Devices.Single(x => x.Id == peer.Id).LocalPort, 0x42))
                {
                    var pid = FrpcPid(manager.Running!);
                    var bad = await manager.Execute(new("probe", Server: third with { Token = "invalid" }, ProbeId: Guid.NewGuid()));
                    Must(!bad.Ok, "rejects bad authentication " + bad.Message);
                    using (var silent = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
                    {
                        silent.Start();
                        var pending = Guid.NewGuid();
                        var test = manager.Execute(new("probe", Server: third with { Port = ((IPEndPoint)silent.LocalEndpoint).Port }, ProbeId: pending));
                        using var tcp = await silent.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
                        await manager.Execute(new("cancel-probe", ProbeId: pending));
                        Must((await test.WaitAsync(TimeSpan.FromSeconds(3))).Message == "已取消连接测试。", "cancel pending login");
                    }
                    b = await Add("Beta", second, 25020, true);
                    c = await Add("Gamma", third, 25030, false);
                    await Run(new("save-profile", Alias: "Alpha", Server: manager.View().Server, Settings: manager.View().Settings, ProfileId: a));
                    Must(!manager.View().Profiles.Single(x => x.Id == a).DefaultAlias && manager.View().Alias == "Alpha",
                        "a custom name replaces the localized default");
                    var stream = client.GetStream(); var buffer = new byte[1];
                    await stream.WriteAsync(new byte[] { 29 });
                    await stream.ReadExactlyAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(3));
                    Must(buffer[0] == 29 && pid == FrpcPid(manager.Running!) && manager.View().Connections.Length != 0,
                        "probes and alias edits preserve active desktop");
                    Must(!(await manager.Execute(new("deactivate", ProfileId: a, ExpectedActive: a))).Ok, "stale impact rejected");
                }
                await Wait("session drained", () => manager.View().Connections.Length == 0);
                await Switch(b);
                Must(manager.View().Devices.Single().Port == 25020 && manager.View().Owner && manager.Id != id, "independent second owner");
                await Switch(c);
                Must(!manager.View().Owner && manager.View().WaitingForRegistration, "controller offline never self-elects");
                await Switch(a);
                Must(manager.View().Devices.Length == 2 && manager.Id == id && manager.View().Profiles.Select(x => x.DeviceId).Distinct().Count() == 3, "rosters isolated");
                await Switch(b);
                await Switch(c);
                await Switch(a);
                Must(store.LoadCatalog().Find(b)!.State.Registry.List.Single().Port == 25020 &&
                    manager.View().Devices.Any(x => x.Id == peer.Id), "repeat A-B-C-A retains independent assignments");
                Must(!(await manager.Execute(new("port", Port: 26002, ProfileId: b))).Ok, "rejects delayed command from B");
                var proof = await Test(b);
                servers[0].Kill(); await servers[0].WaitForExitAsync();
                Must(!(await manager.Execute(new("activate", ProfileId: b, ExpectedActive: a, ProbeId: proof))).Ok &&
                    manager.View().ActiveId == a && store.LoadCatalog().ActiveId == a, "failed activation restores old profile");
                await Wait("old frpc restored", () => manager.View().Network == "FRP 已连接");
                var migrated = Start(); await Task.Delay(350);
                await Run(new("save-profile", Alias: "Alpha", ProfileId: a, ExpectedActive: a, Server: migrated,
                    ProbeId: await Test(a, migrated), Settings: manager.View().Settings));
                Must(manager.Id == id && manager.View().Devices.Length == 2 && manager.View().Devices[0].Port == 25010, "server migration retains owner and ports");
                foreach (int days in new[] { 1, 30, 99, 100, 0 })
                    Must((await manager.Execute(new("retention", Port: days))).Ok == (days is >= 1 and <= 99), "retention " + days);
                async Task<LogEntry[]> History(Guid profile) =>
                    (await Run(new("logs", ProfileId: profile, Logs: new(DateTime.Today.AddDays(-1), DateTime.Today)))).LogPage!.Entries;
                Must((await History(a)).Length > 0 && (await History(c)).Length > 0, "reads inactive history");
                await Run(new("clear-logs", ProfileId: c));
                Must((await History(c)).Length == 0 && (await History(a)).Length > 0, "profile-specific clear");
                Must(Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".lock"))
                    .All(f => !Encoding.UTF8.GetString(File.ReadAllBytes(f)).Contains(migrated.Token)), "secrets absent from data, backups and logs");
                await Run(new("delete-profile", ProfileId: c));
                await Run(new("deactivate", ProfileId: a, ExpectedActive: a));
            }
            await using var restart = new ProfileManager(path, binary);
            Must(restart.Running == null && restart.View().Profiles.Length == 2 && restart.View().Retention == 99, "all disabled persists");
        }
        finally { foreach (var p in servers) { if (!p.HasExited) p.Kill(); p.Dispose(); } }
    }

    private static async Task CheckHistory(string root, LocalState state)
    {
        string path = Path.Combine(root, "history");
        var p = ServerProfile.Create("Sample", state);
        string folder = Path.Combine(path, "Logs", p.Id.ToString("N"));
        Directory.CreateDirectory(folder);
        string FileAt(int age) => Path.Combine(folder, DateTime.Today.AddDays(-age).ToString("yyyy-MM-dd") + ".log");
        foreach (int age in new[] { 1, 29, 30, 98, 99 }) File.WriteAllBytes(FileAt(age), []);
        await using var service = new LogService(path, 99);
        await service.Retain(99);
        Must(!File.Exists(FileAt(99)) && File.Exists(FileAt(98)), "99 days boundary");
        await service.Retain(30);
        Must(!File.Exists(FileAt(30)) && File.Exists(FileAt(29)), "30 days boundary");
        await service.Retain(1);
        Must(!File.Exists(FileAt(1)), "one day keeps only today");
        for (int i = 0; i < 200; i++) service.Record(p, EventCode.PortChanged, value: 7000 + i);
        for (int i = 0; i < 5; i++) service.Record(p, EventCode.SyncRetry, Severity.Warn);
        service.Record(p, EventCode.Synced);
        var query = new LogQuery(DateTime.Today, DateTime.Today);
        var page = await service.Read(p, query);
        var rest = await service.Read(p, page.Next!);
        Must(page.Entries.Length == 160 && rest.Entries.Length == 42 && rest.Next == null &&
            rest.Entries.Last().Value == 7000 && page.Entries[1].Repeats == 5 && page.Entries[0].Code == EventCode.Synced,
            "encrypted paged history and adjacent error count with recovery time");
        var bytes = File.ReadAllBytes(FileAt(0)); bytes[^1] ^= 1; File.WriteAllBytes(FileAt(0), bytes);
        Must((await service.Read(p, query)).Entries[0].Code == EventCode.Unreadable &&
            (await service.Read(p with { LogKey = new byte[32] }, query)).Entries.All(x => x.Code == EventCode.Unreadable),
            "log tamper and wrong key isolated");
        await service.Clear(null);
        Must(!Directory.Exists(folder), "clear all removes log files");
    }
}
