using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using DeskLink;

internal static partial class Checks
{
    private static async Task Wait(string what, Func<bool> check, Func<string>? details = null)
    {
        for (int i = 0; i < 160; i++) { if (check()) { Console.WriteLine("PASS " + what); return; } await Task.Delay(350); }
        throw new Exception(what + ": " + details?.Invoke());
    }
    private static void Must(bool value, string step) { if (!value) throw new Exception(step); Console.WriteLine("PASS " + step); }
    private static void CheckProfileCleanup(string directory)
    {
        Directory.CreateDirectory(directory);
        var storage = new Storage(directory);
        var identity = storage.Load();
        storage.Save(identity);
        string device = Path.Combine(directory, "device.dat");
        File.WriteAllText(Path.Combine(directory, UpdateFeed.ResumeFile), "partial update");
        string lease = Path.Combine(directory, "device.lock");
        bool startup = true;
        using (var held = new FileStream(lease, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            bool rejected = false;
            try { Storage.ClearProfile(directory, () => startup = false); } catch (IOException) { rejected = true; }
            Must(rejected && startup && File.Exists(device), "active profile lock prevents cleanup");
        }
        File.SetAttributes(device, File.GetAttributes(device) | FileAttributes.ReadOnly);
        try
        {
            bool rejected = false;
            try { Storage.ClearProfile(directory, () => startup = false); } catch (IOException) { rejected = true; }
            Must(rejected && startup && File.Exists(device + ".bak"), "read-only file reported before deletion");
        }
        finally { File.SetAttributes(device, FileAttributes.Normal); }
        Storage.ClearProfile(directory, () => startup = false);
        Must(!Directory.Exists(directory) && !startup, "partial update and empty profile directory removed");
        var fresh = storage.Load();
        Must(fresh.Server == null && !fresh.Identity.SequenceEqual(identity.Identity) && fresh.Registry.List.Length == 0,
            "fresh start has no previous identity or configuration");
    }
    private static int Free()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0); l.Start(); return ((IPEndPoint)l.LocalEndpoint).Port;
    }
    private static FrpProcess Frpc(Agent agent)
    {
        const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        return (FrpProcess)typeof(Agent).GetField("frp", fields)!.GetValue(agent)!;
    }
    private static System.Text.Json.JsonDocument AppliedConfig(Agent agent)
    {
        const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var json = (string?)typeof(FrpProcess).GetField("applied", fields)!.GetValue(Frpc(agent));
        return System.Text.Json.JsonDocument.Parse(json ?? throw new Exception("missing in-memory config"));
    }
    private static async Task CheckPipePrivacy(Agent agent)
    {
        const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var config = (FrpConfigPipe)typeof(FrpProcess).GetField("configPipe", fields)!.GetValue(Frpc(agent))!;
        using var client = new System.IO.Pipes.NamedPipeClientStream(".", Path.GetFileName(config.Path), System.IO.Pipes.PipeDirection.In,
            System.IO.Pipes.PipeOptions.Asynchronous);
        using var limit = new CancellationTokenSource(4000);
        await client.ConnectAsync(limit.Token);
        int count;
        try { count = await client.ReadAsync(new byte[1], limit.Token); }
        catch (IOException) { count = 0; }
        Must(count == 0, "other process under same user cannot read frpc configuration");
    }
    internal static int FrpcPid(Agent agent)
    {
        const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var frp = Frpc(agent);
        return ((Process)typeof(FrpProcess).GetField("process", fields)!.GetValue(frp)!).Id;
    }
    private static bool HasSessions(Agent agent, string id)
    {
        const System.Reflection.BindingFlags fields = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        var gate = typeof(Agent).GetField("gate", fields)!.GetValue(agent)!;
        var sessions = (System.Collections.IDictionary)typeof(Agent).GetField("sessions", fields)!.GetValue(agent)!;
        lock (gate) return sessions.Contains(id);
    }
    private static async Task MustBeClosed(string address, int port)
    {
        using var client = new TcpClient();
        try { await client.ConnectAsync(address, port).WaitAsync(TimeSpan.FromSeconds(3)); }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused) { return; }
        throw new Exception("old entry still listening: " + port);
    }
    private static async Task Mock(TcpListener target, byte marker, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                var c = await target.AcceptTcpClientAsync(ct);
                _ = Task.Run(async () =>
                {
                    using (c) try
                        {
                            var ns = c.GetStream(); byte[] one = new byte[1]; await ns.ReadExactlyAsync(one, ct);
                            if (one[0] == 3)
                            {
                                await ns.ReadExactlyAsync(new byte[18], ct);
                                await ns.WriteAsync(new byte[] { 3, 0, 0, 11, 6, 0xD0, 0, 0, 0, 0, 0 }, ct);
                            }
                            else { await ns.WriteAsync(new[] { marker }, ct); while (await ns.ReadAsync(one, ct) > 0) await ns.WriteAsync(one, ct); }
                        }
                        catch (IOException) { }
                        catch (OperationCanceledException) { }
                });
            }
        }
        catch (OperationCanceledException) { }
    }
    private static async Task<TcpClient> OpenMapped(int port, byte marker, string ip = "127.0.0.1")
    {
        using var limit = new CancellationTokenSource(7000); var c = new TcpClient();
        try
        {
            await c.ConnectAsync(IPAddress.Parse(ip), port, limit.Token); var stream = c.GetStream(); await stream.WriteAsync(new byte[] { 0x51 }, limit.Token);
            byte[] b = new byte[1]; await stream.ReadExactlyAsync(b, limit.Token); if (b[0] != marker) throw new Exception("wrong peer"); return c;
        }
        catch { c.Dispose(); throw; }
    }
    private static async Task<int> Main(string[] args)
    {
        Ui.Use(LanguageChoice.Chinese);
        string workspace = Path.GetFullPath(args[0]); string root = Path.GetFullPath(args[1]);
        if (args.Length == 3 && args[2] == "components") return await CheckComponents(workspace, root);
        if (args.Length == 4 && args[2] is "handoff" or "outage")
            return await Handoff(workspace, root, Path.GetFullPath(args[3]), args[2] == "outage");
        if (args.Length > 2 && args[2] is "update" or "update-live" or "update-network")
            return await CheckUpdates(workspace, root, args[2]);
        if (args.Length > 2 && args[2] == "worker")
        {
            var background = new BackgroundAgent(new BootProfile(root), Path.Combine(workspace, "frp", "frpc.exe"), BootProfile.User);
            await background.Run();
            return 0;
        }
        if (args.Length > 2 && args[2] == "boot") return await CheckBoot(workspace, root);
        if (args.Length > 2 && args[2] is "ui" or "cleanup") return WindowCheck.Run(workspace, root, args[2] == "cleanup");
        Directory.CreateDirectory(root);
        CheckLanguages(workspace, Path.Combine(root, "language"));
        if (args.Length > 2 && args[2] == "language") return 0;
        CheckProfileCleanup(Path.Combine(root, "cleanup-storage"));
        CheckUpgrade(Path.Combine(root, "legacy-storage"));
        var clients = new List<Agent>();
        using var ct = new CancellationTokenSource(); using var aRdp = new TcpListener(IPAddress.Loopback, 0); using var bRdp = new TcpListener(IPAddress.Loopback, 0);
        aRdp.Start(); bRdp.Start();
        _ = Mock(aRdp, 0x41, ct.Token); _ = Mock(bRdp, 0x42, ct.Token);
        int portA = ((IPEndPoint)aRdp.LocalEndpoint).Port, portB = ((IPEndPoint)bRdp.LocalEndpoint).Port;
        int frpPort = Free(); int start = 7430;
        string generated = Path.Combine(root, "frps.toml"), token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        File.WriteAllText(generated, $"bindAddr=\"127.0.0.1\"\nbindPort={frpPort}\nauth.method=\"token\"\nauth.token=\"{token}\"\n");
        var info = new ProcessStartInfo(Path.Combine(workspace, "frp", "frps.exe")) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-c"); info.ArgumentList.Add(generated);
        using var server = Process.Start(info)!; server.BeginOutputReadLine(); server.BeginErrorReadLine();
        Agent New(string name) { var ip = name switch { "A" => "127.0.0.1", "B" => "127.0.0.2", _ => "127.0.0.3" }; var a = new Agent(Path.Combine(root, name), Path.Combine(workspace, "frp", "frpc.exe"), IPAddress.Parse(ip)); clients.Add(a); return a; }
        async Task Close(Agent a) { await a.DisposeAsync(); clients.Remove(a); }
        string template = Path.Combine(root, "import.toml");
        File.WriteAllText(template, $"serverAddr=\"127.0.0.1\"\nserverPort={frpPort}\nauth.method=\"token\"\nauth.token=\"{token}\"\ntransport.tls.enable=true\n[[visitors]]\nbindPort={start}\n");
        byte[] original = File.ReadAllBytes(template); var options = TemplateImport.Read(template);
        var legacy = new List<Process>();
        void Legacy(string name, string entries)
        {
            string config = Path.Combine(root, name + ".toml");
            File.WriteAllText(config, $"serverAddr=\"127.0.0.1\"\nserverPort={frpPort}\nauth.token=\"{token}\"\nuser=\"legacy\"\nloginFailExit=false\n" + entries);
            var run = new ProcessStartInfo(Path.Combine(workspace, "frp", "frpc.exe")) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root, RedirectStandardOutput = true, RedirectStandardError = true };
            run.ArgumentList.Add("-c"); run.ArgumentList.Add(config); var p = Process.Start(run)!; legacy.Add(p); p.BeginOutputReadLine(); p.BeginErrorReadLine();
        }
        async Task Configure(Agent a, string name, int target, bool publish = true, bool makeOwner = false)
        {
            var r = await a.Execute(new("settings", Settings: new(name, start, target, publish), Server: options, MakeOwner: makeOwner));
            Must(r.Ok, "configure " + name + " " + r.Message);
        }
        static string Info(Agent a) { var v = a.View(); return v.Network + "/" + v.Directory + "/" + string.Join(",", v.Devices.Select(x => x.Name + "=" + x.Port + "/" + x.Connection)); }
        try
        {
            if (args.Length > 2 && args[2] == "frpc")
            {
                using var neighbour = await Neighbour.Start(workspace, root, options);
                await CheckFrpc(workspace, root, options);
                await neighbour.Verify();
                return 0;
            }
            if (args.Length > 2 && args[2] == "coexist")
            {
                await CheckCoexist(workspace, root, options, New, Close, Configure, portA, portB);
                return 0;
            }
            if (args.Length > 2 && args[2] == "profiles")
            {
                await CheckProfiles(workspace, root, options, New("B"), portB);
                return 0;
            }
            if (args.Length > 2 && args[2] == "presence")
            {
                await CheckPresence(New, Close, Configure, portA, portB);
                return 0;
            }
            if (args.Length > 2 && args[2] == "update-group")
            {
                await CheckUpdateGroup(workspace, root, Configure, portA, portB);
                return 0;
            }
            if (args.Length > 2 && args[2] == "rejoin")
            {
                await CheckRejoin(root, New, Close, Configure, start, portA, portB);
                return 0;
            }
            Legacy("legacy-publish", $"[[proxies]]\nname=\"legacy-rdp\"\ntype=\"stcp\"\nsecretKey=\"synthetic-legacy\"\nlocalIP=\"127.0.0.1\"\nlocalPort={portB}\n");
            Legacy("legacy-visit", $"[[visitors]]\nname=\"legacy-view\"\nserverName=\"legacy-rdp\"\ntype=\"stcp\"\nsecretKey=\"synthetic-legacy\"\nbindAddr=\"127.0.0.1\"\nbindPort={start}\n");
            var solo = New("solo");
            await Configure(solo, "C", portB);
            await Task.Delay(3200);
            Must(!solo.View().Owner && solo.View().OwnerId == "" && solo.View().WaitingForRegistration &&
                solo.View().Directory.Contains("等待主控") && solo.View().Devices[0].Port == 0, "fresh client alone waits without assigning a port");
            using (var config = AppliedConfig(solo))
            {
                var names = config.RootElement.GetProperty("proxies").EnumerateArray().Select(p => p.GetProperty("name").GetString()).ToArray();
                Must(names.SequenceEqual(new[] { FrpProcess.Node(solo.Id) }), "waiting client publishes neither registrar nor desktop");
            }
            string soloId = solo.Id;
            var directory = Path.Combine(root, "solo");
            string[] oldFiles = ["managed.json", "managed.json.bak", "managed.json.next", "candidate.json"];
            Must(oldFiles.All(name => !File.Exists(Path.Combine(directory, name))), "running client has no plaintext configuration files");
            await CheckPipePrivacy(solo);
            await Close(solo);
            foreach (string name in oldFiles) File.WriteAllText(Path.Combine(directory, name), "{\"auth\":{\"token\":\"" + token + "\"}}");
            File.WriteAllText(Path.Combine(directory, "unrelated.json"), "{}");
            var legacyStore = new Storage(Path.Combine(root, "solo"));
            var legacySolo = legacyStore.Load();
            legacyStore.Save(legacySolo with { FormatVersion = 0, Registry = new Registry(soloId, DateTime.UtcNow.Ticks, 1, [new Device(soloId, "C", start + 1)]) });
            solo = New("solo");
            Must(oldFiles.All(name => !File.Exists(Path.Combine(directory, name))) &&
                File.Exists(Path.Combine(directory, "unrelated.json")) && solo.Id == soloId &&
                Directory.EnumerateFiles(directory, "device.dat*").All(path => !Encoding.UTF8.GetString(File.ReadAllBytes(path)).Contains(token)),
                "migration removes legacy plaintext, preserves identity and unrelated files");
            await Wait("untouched 1.2 single-device roster waits for explicit choice", () => solo.View().Network == "FRP 已连接" &&
                solo.View().OwnerId == "" && solo.View().WaitingForRegistration);
            await Close(solo);
            var a = New("A"); await Configure(a, "A", portA, makeOwner: true);
            await Wait("manual A registration", () => a.View().Owner && a.View().Devices[0].Role == "本机 · 主控" && a.View().Devices[0].Port == start + 1, () => Info(a));
            string originalOwner = a.Id;
            await Close(a); a = New("A");
            await Wait("deliberately created one-device roster survives restart", () => a.View().Owner && a.Id == originalOwner && a.View().Directory == "本机是主控");
            var b = New("B");
            var duplicateOwner = await b.Execute(new("settings", Settings: new("B", start, portB, true), Server: options, MakeOwner: true));
            Must(!duplicateOwner.Ok && !b.View().Owner && b.View().Devices[0].Port == 0, "second manual registrar refused while the first is online");
            await Configure(b, "B", portB);
            await Wait("bidirectional discovery", () => a.View().Devices.Count(x => x.Live && x.Desktop == "已发布") == 2 && b.View().Devices.Count(x => x.Live && x.Desktop == "已发布") == 2, () => Info(a) + " / " + Info(b));
            Must(b.View().Devices.Single(x => x.IsOwner).Role == "主控" && b.View().Devices[0].Role == "本机", "client distinguishes itself and registrar in list");
            await Close(a);
            Must(!(await b.Execute(new("settings", Settings: b.View().Settings, MakeOwner: true))).Ok && !b.View().Owner, "registered B never takes over an offline A");
            var pending = New("pending"); await Configure(pending, "C-waiting", portB, false);
            await Wait("B identifies original A to new C without enrolling it", () => pending.View().OwnerId == originalOwner &&
                pending.View().Devices.Any(x => x.IsOwner && x.Name == "A") && pending.View().WaitingForRegistration &&
                pending.View().Directory.Contains("等待主控") && b.View().Devices.Length == 2, () => Info(pending));
            await Close(pending); pending = New("pending");
            await Wait("pending C remembers A after restart", () => pending.View().OwnerId == originalOwner &&
                pending.View().Network == "FRP 已连接" && pending.View().Devices[0].Port == 0);
            a = New("A");
            await Wait("C automatically registers when A returns", () => pending.View().Devices[0].Port == start + 3 &&
                a.View().Devices.Length == 3 && b.View().Devices.Length == 3, () => Info(a) + " / " + Info(pending));
            await Close(pending); await Close(b); await Close(a);
            pending = New("pending");
            await Wait("enrolled C alone keeps its assigned port and A's identity", () =>
                pending.View().Network == "FRP 已连接" && pending.View().Directory.Contains("等待主控") &&
                pending.View().OwnerId == originalOwner && !pending.View().Owner && pending.View().Devices[0].Port == start + 3);
            Must(TrayStatus.From(pending.View()) is { Label: "主控暂不可达", Count: "未知" },
                "tray distinguishes an isolated registered client from a new registration");
            await Close(pending);
            a = New("A"); b = New("B");
            await Wait("manual registrar and existing member resume", () => a.View().Directory == "本机是主控" &&
                b.View().Devices.Any(x => x.IsOwner && x.Live));
            Must((await a.Execute(new("remove", pending.Id))).Ok && (await a.Execute(new("readmit", pending.Id))).Ok, "release test registration");
            await Wait("original A and B retain their ports", () => b.View().Devices.Length == 2 && a.View().Devices.Count(x => x.Live && x.Desktop == "已发布") == 2 && b.View().Devices[0].Port == start + 2);
            var aLogin = await a.TestDesktop(b.Id); var bLogin = await b.TestDesktop(a.Id); Must(aLogin.Ok && bLogin.Ok, "RDP negotiation across STCP both directions " + aLogin.Message + " " + bLogin.Message);
            DeviceRow OwnerRow() => b.View().Devices.Single(x => x.Id == a.Id);
            int ownerEntry = OwnerRow().LocalPort;
            using (var reset = await OpenMapped(ownerEntry, 0x41, "127.0.0.2"))
                reset.Client.Close(0); // Abort the socket after data reached the client.
            await Wait("client reset closes the established desktop session", () => !HasSessions(b, a.Id));
            string afterReset = OwnerRow().Detail;
            using (var reconnected = await OpenMapped(ownerEntry, 0x41, "127.0.0.2"))
                Must(afterReset == "" && OwnerRow().Detail == "", $"no false alarm after a client reset or direct reconnect [{afterReset}] [{OwnerRow().Detail}]");
            await Configure(a, "A", Free());
            using (var failed = new TcpClient())
            {
                await failed.ConnectAsync("127.0.0.2", ownerEntry);
                await Wait("real target failure is shown on ordinary client", () => OwnerRow().Detail.Contains("RDP 未监听"), () => OwnerRow().Detail);
            }
            await Configure(a, "A", portA);
            using (var recovered = await OpenMapped(ownerEntry, 0x41, "127.0.0.2"))
                Must(OwnerRow().Detail == "", "successful direct connection clears the prior failure without using the button");
            using (var direct = await OpenMapped(a.View().Devices.Single(x => x.Id == b.Id).Port, 0x42)) { }
            Console.WriteLine("PASS direct mstsc address ready before any connect button");
            var ab = await a.Execute(new("connect", b.Id)); var ba = await b.Execute(new("connect", a.Id)); Must(ab.Ok && ba.Ok, "stable visitor bind " + ab.Message + ba.Message);
            using var session = await OpenMapped(ab.Port, 0x42); using var reverse = await OpenMapped(ba.Port, 0x41, "127.0.0.2"); Console.WriteLine("PASS simultaneous B and A target identity");
            using (var legacySession = await OpenMapped(start, 0x42)) { }
            Console.WriteLine("PASS existing independent STCP still reachable");
            var c = New("C"); await Configure(c, "C", portB, false);
            await Wait("third device automatic discovery", () => a.View().Devices.Length == 3 && b.View().Devices.Length == 3 && c.View().Devices.Length == 3, () => Info(c));
            var coll = await a.Execute(new("port", Port: ab.Port)); Must(!coll.Ok && a.View().Devices[0].Port == ba.Port, "advertised collision preserves original");
            var change = await a.Execute(new("port", Port: start + 15)); Must(change.Ok, "publish new port");
            await Wait("changed port reaches peer", () => b.View().Devices.Single(x => x.Id == a.Id).LocalPort == start + 15);
            using (var changed = await OpenMapped(start + 15, 0x41, "127.0.0.2")) { }
            using (var blocker = new TcpListener(IPAddress.Parse("127.0.0.2"), 0))
            {
                blocker.Start(); int occupied = ((IPEndPoint)blocker.LocalEndpoint).Port;
                var map = await b.Execute(new("map", a.Id, occupied)); Must(!map.Ok, "local occupied port rejected");
                using var kept = await OpenMapped(start + 15, 0x41, "127.0.0.2");
            }
            var duplicate = await b.Execute(new("settings", Settings: b.View().Settings with { Name = "A" })); Must(!duplicate.Ok, "duplicate name rejected");
            var renamed = await b.Execute(new("settings", Settings: b.View().Settings with { Name = "B2" })); Must(renamed.Ok, "rename peer");
            await Wait("rename preserves identity and fixed port", () => a.View().Devices.Any(x => x.Name == "B2" && x.LocalPort == ab.Port));
            var bid = b.Id; await Close(b);
            using (var occupied = new TcpListener(IPAddress.Parse("127.0.0.2"),start+15))
            {
                occupied.Start();
                b = New("B");
                await Wait("user process keeps fixed port during restart",()=>b.View().Devices.Any(x=>x.Id==a.Id&&x.LocalPort==start+15&&x.PortConflict),()=>Info(b));
                await Wait("owner is reachable despite occupied local port", () => OwnerRow().Live && OwnerRow().Desktop == "已发布");
                Must((await b.TestDesktop(a.Id)).Ok && OwnerRow().PortConflict, "successful desktop probe preserves the local port conflict");
            }
            await Wait("original port restored after conflict clears",()=>b.View().Devices.Any(x=>x.Id==a.Id&&!x.PortConflict));
            await Wait("persisted id and local binding after restart", () => b.Id == bid && b.View().Devices.Any(x => x.Id == a.Id && x.Live && x.LocalPort == start + 15), () => Info(b));
            using (var persisted = await OpenMapped(start + 15, 0x41, "127.0.0.2")) { }
            var aid = a.Id; await Close(a);
            await Wait("cached peers while registrar offline", () => b.View().Devices.Length == 3 && b.View().Directory.Contains("暂不可"), () => Info(b));
            await Wait("tray keeps the other confirmed peer while the controller is down", () =>
                TrayStatus.From(b.View()) is { Label: "主控暂不可达", Count: "1 台" }, () => Info(b));
            var offline = await c.TestDesktop(b.Id); Must(offline.Ok, "cached peer STCP usable without registrar " + offline.Message);
            a = New("A"); await Wait("registrar recovery", () => a.Id == aid && a.View().Owner && a.View().Network == "FRP 已连接");
            using var active = await OpenMapped(ab.Port, 0x42, "127.0.0.3");
            var removal = await a.Execute(new("remove", c.Id)); Must(removal.Ok, "remove registered machine");
            await Wait("revocation reaches third machine and other peer", () => c.View().Removed && b.View().Devices.All(x => x.Id != c.Id), () => Info(c) + " / " + Info(b));
            Must(TrayStatus.From(c.View()) is { Label: "已移除", Count: "未知" }, "tray reflects client removal");
            var deny = await c.Execute(new("connect", b.Id)); Must(!deny.Ok, "revoked client denied");
            using (var timeout = new CancellationTokenSource(4000))
            {
                try { Must(await active.GetStream().ReadAsync(new byte[1], timeout.Token) == 0, "active revoked session closed"); }
                catch (IOException) { Console.WriteLine("PASS active revoked session reset"); }
            }
            var suspendedId = c.Id;
            int suspendedPort = c.View().Devices.Single(x => x.Self).Port;
            Must(a.View().RemovedDevices.Single().Name == "C", "registrar remembers removed machine name");
            Must(!(await b.Execute(new("readmit", suspendedId))).Ok && !(await c.Execute(new("readmit", suspendedId))).Ok, "only registrar may allow a removed device");
            await Wait("suspended client only contacts the pinned registrar", () =>
            {
                using var json = AppliedConfig(c);
                var config = json.RootElement;
                var visitors = config.GetProperty("visitors");
                return config.GetProperty("proxies").GetArrayLength() == 0 && visitors.GetArrayLength() == 1
                    && visitors[0].GetProperty("serverName").GetString() == FrpProcess.Node(a.Id);
            });
            Must((await a.Execute(new("readmit", suspendedId))).Ok, "allow without resetting client identity");
            await Wait("running client rejoins with the original port", () => !c.View().Removed && c.View().Network == "FRP 已连接" && a.View().Devices.Any(x => x.Id == suspendedId && x.Live && x.Port == suspendedPort)
                && b.View().Devices.Any(x => x.Id == suspendedId), () => Info(c));
            Must((await c.TestDesktop(b.Id)).Ok, "restored desktop access end to end");

            Must((await a.Execute(new("remove", suspendedId))).Ok, "remove again");
            await Wait("second removal persisted", () => c.View().Removed);
            await Close(c); await Close(a);
            // Recreate the 1.0 on-disk format: it saved blocked identities but no name history.
            foreach (string node in new[] { "A", "C" })
            {
                string file = Path.Combine(root, node, "device.dat");
                var plain = ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser);
                var legacyState = System.Text.Json.Nodes.JsonNode.Parse(plain)!.AsObject();
                legacyState.Remove("FormatVersion");
                legacyState.Remove("RemovedNames");
                legacyState["Registry"]!.AsObject().Remove("ManuallyCreated");
                File.WriteAllBytes(file, ProtectedData.Protect(Encoding.UTF8.GetBytes(legacyState.ToJsonString()), null, DataProtectionScope.CurrentUser));
            }
            a = New("A");
            await Wait("legacy registrar loads the blocked ID", () => a.View().Owner && a.View().Network == "FRP 已连接" &&
                a.View().RemovedDevices.Any(x => x.Id == suspendedId && x.Name == null));
            Must((await a.Execute(new("port", Port: suspendedPort))).Ok, "previous port reassigned during removal");
            Must((await a.Execute(new("readmit", suspendedId))).Ok, "legacy removal can be lifted while peer is offline");
            await Close(a); a = New("A"); c = New("C");
            await Wait("persisted readmission survives both restarts and port collision", () => !c.View().Removed && c.Id == suspendedId && c.View().Network == "FRP 已连接" &&
                a.View().Devices.Any(x => x.Id == suspendedId && x.Live && x.Port != suspendedPort) &&
                b.View().Devices.Any(x => x.Id == suspendedId), () => Info(c));
            Must((await c.TestDesktop(b.Id)).Ok, "legacy client's original identity works again");
            int oldPort = b.View().Settings.Target;
            await Configure(b, "B2", Free()); await Task.Delay(800); var missing = await a.TestDesktop(b.Id); Must(!missing.Ok, "unreachable desktop detected");
            await Configure(b, "B2", oldPort);
            var bad = await b.Execute(new("settings", Settings: b.View().Settings, Server: options with { Token = "synthetic-incorrect" }));
            Must(!bad.Ok, "failed server change rolled back");
            await Wait("rollback reconnects", () => b.View().Network == "FRP 已连接" && b.View().Devices.Any(x => x.Id == a.Id && x.Live), () => Info(b));
            Must(File.ReadAllBytes(template).SequenceEqual(original), "import source unchanged");
            await Wait("all peers ready for registrar port edit", () => a.View().Devices.Count(x => x.Live) == 3 && b.View().Network == "FRP 已连接" && c.View().Network == "FRP 已连接");
            int assigned = start + 20, localOverride = start + 21, latest = start + 24;
            int previousPort = b.View().Devices[0].Port;
            int registrarPid = FrpcPid(a), thirdPid = FrpcPid(c);
            using var targetProcess = Process.GetProcessById(FrpcPid(b));
            Must((await a.Execute(new("map", b.Id, localOverride))).Ok, "local override on registrar available before upgrade edit");
            Must(!(await c.Execute(new("assign-port", b.Id, assigned))).Ok, "ordinary peer cannot reassign another device");
            Must(!(await a.Execute(new("assign-port", b.Id, a.View().Devices[0].Port))).Ok, "registrar rejects a conflicting published port");
            using (var occupied = new TcpListener(IPAddress.Loopback, assigned))
            {
                occupied.Start();
                Must(!(await a.Execute(new("assign-port", b.Id, assigned))).Ok, "occupied registrar listener rejects reassignment");
                Must(b.View().Devices[0].Port == previousPort && targetProcess.Id == FrpcPid(b), "rejection keeps target port and process");
                using var kept = await OpenMapped(localOverride, 0x42);
            }
            Must((await a.Execute(new("assign-port", b.Id, assigned))).Ok, "registrar assigns the target's advertised port");
            await Wait("target restarts its own frpc and confirms the new published port", () =>
                b.View().Devices[0].Port == assigned && targetProcess.HasExited &&
                a.View().Devices.Any(x => x.Id == b.Id && x.Port == assigned && x.LocalPort == assigned && x.PortUpdate == PortUpdateStatus.Confirmed) &&
                c.View().Devices.Any(x => x.Id == b.Id && x.LocalPort == assigned), () => Info(a) + " / " + Info(b));
            int restartedPid = FrpcPid(b);
            using (var fromRegistrar = await OpenMapped(assigned, 0x42)) { }
            using (var fromThird = await OpenMapped(assigned, 0x42, "127.0.0.3")) { }
            await MustBeClosed("127.0.0.3", previousPort);
            await MustBeClosed("127.0.0.1", localOverride);
            Must((await a.Execute(new("assign-port", b.Id, assigned))).Ok, "repeat assignment is idempotent");
            await Task.Delay(2300);
            Must(FrpcPid(b) == restartedPid && FrpcPid(a) == registrarPid && FrpcPid(c) == thirdPid, "exactly one target restart; other frpc processes stay up");
            Must((await c.Execute(new("map", b.Id, localOverride))).Ok, "third client chooses its own local override");
            string targetId = b.Id;
            await Close(b);
            Must((await a.Execute(new("assign-port", targetId, start + 23))).Ok &&
                (await a.Execute(new("assign-port", targetId, latest))).Ok, "registrar saves successive changes for offline peer");
            Must(a.View().Devices.Single(x => x.Id == targetId).PortUpdate == PortUpdateStatus.Pending, "offline edit awaits target confirmation");
            await Close(a); a = New("A");
            await Wait("registrar reloads its latest persisted assignment", () => a.View().Owner && a.View().Network == "FRP 已连接" &&
                a.View().Devices.Any(x => x.Id == targetId && x.Port == latest));
            b = New("B");
            await Wait("stale client adopts registrar's latest port even though its cached port is free", () =>
                b.Id == targetId && b.View().Devices[0].Port == latest && b.View().Settings.Target == portB &&
                a.View().Devices.Any(x => x.Id == targetId && x.PortUpdate == PortUpdateStatus.Confirmed) &&
                c.View().Devices.Any(x => x.Id == targetId && x.Port == latest && x.LocalPort == localOverride), () => Info(b));
            using (var current = await OpenMapped(latest, 0x42)) { }
            using (var custom = await OpenMapped(localOverride, 0x42, "127.0.0.3")) { }
            Must((await c.Execute(new("map", targetId, 0))).Ok && c.View().Devices.Single(x => x.Id == targetId).LocalPort == latest,
                "local override can return to following the assigned port");
            await MustBeClosed("127.0.0.1", assigned);
            foreach (var client in clients.ToArray()) await Close(client);
            using (var legacyAfter = await OpenMapped(start, 0x42)) { }
            Console.WriteLine("PASS old STCP survives managed exit");
            return 0;
        }
        finally
        {
            foreach (var a in clients.ToArray()) await Close(a);
            foreach (var p in legacy) { if (!p.HasExited) { p.Kill(); await p.WaitForExitAsync(); } p.Dispose(); }
            ct.Cancel(); if (!server.HasExited) { server.Kill(); await server.WaitForExitAsync(); }
        }
    }
}

