using DeskLink;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;

internal static partial class Checks
{
    // A separate frpc owns an actual STCP proxy and visitor on the same test
    // server and token. No third-party installation or configuration is needed.
    private sealed class Neighbour(Process client, TcpListener target, int entry, CancellationTokenSource cancel) : IDisposable
    {
        internal Process Client => client;
        internal static async Task<Neighbour> Start(string workspace, string root, ServerOptions server)
        {
            var target = new TcpListener(IPAddress.Loopback, 0);
            target.Start();
            int port = ((IPEndPoint)target.LocalEndpoint).Port;
            int entry = Free();
            var stop = new CancellationTokenSource();
            _ = Mock(target, 0x68, stop.Token);
            var config = Path.Combine(root, "independent.toml");
            File.WriteAllText(config, $"""
                serverAddr="127.0.0.1"
                serverPort={server.Port}
                auth.token="{server.Token}"
                user="independent"
                loginFailExit=false
                [[proxies]]
                name="other"
                type="stcp"
                secretKey="synthetic"
                localIP="127.0.0.1"
                localPort={port}
                [[visitors]]
                name="other-visitor"
                serverName="other"
                type="stcp"
                secretKey="synthetic"
                bindAddr="127.0.0.1"
                bindPort={entry}
                """);
            var info = new ProcessStartInfo(Path.Combine(workspace, "frp", "frpc.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = root,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            info.ArgumentList.Add("-c"); info.ArgumentList.Add(config);
            var process = Process.Start(info)!;
            process.BeginOutputReadLine(); process.BeginErrorReadLine();
            var instance = new Neighbour(process, target, entry, stop);
            try
            {
                await Wait("independent frpc listening above 7999", () =>
                    !process.HasExited && entry >= 8000 && TcpOwners.Read()?.GetValueOrDefault(entry) == process.Id);
                await instance.Verify();
                return instance;
            }
            catch { instance.Dispose(); throw; }
        }
        internal async Task Verify()
        {
            using var echo = await OpenMapped(entry, 0x68);
            Must(!client.HasExited && TcpOwners.Read()?.GetValueOrDefault(entry) == client.Id, "independent STCP data path and PID intact");
        }
        public void Dispose()
        {
            if (!client.HasExited) { client.Kill(); client.WaitForExit(5000); }
            client.Dispose(); cancel.Cancel(); target.Stop(); cancel.Dispose();
        }
    }

    private static TcpListener Occupy(int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        listener.Start();
        return listener;
    }

    private static async Task CheckCoexist(string workspace, string root, ServerOptions server,
        Func<string,Agent> create, Func<Agent,Task> close, Func<Agent,string,int,bool,bool,Task> configure,
        int portA, int portB)
    {
        Must(new Settings("A").Start == 7001 && DesktopPorts.Allocate(7001, []) == 7001 &&
            DesktopPorts.Allocate(7998, [7998]) == 7999 && DesktopPorts.Allocate(7999, []) == 7999, "7001 through 7999 inclusive");
        foreach (int invalid in new[] { 0, 6999, 7000, 8000, 8001, 65535 })
        {
            try { DesktopPorts.Require(invalid); throw new Exception("accepted invalid port"); }
            catch (InvalidDataException e) when (e.Message == DesktopPorts.Range) { }
        }
        try { DesktopPorts.Allocate(7998, [7998,7999]); throw new Exception("allocation exceeded 7999"); }
        catch (InvalidDataException e) when (e.Message == DesktopPorts.Exhausted) { }
        var reserved = Enumerable.Range(1024, 7000 - 1024).ToHashSet();
        Must(DesktopPorts.Allowed(DesktopPorts.Visitor(reserved)), "exhaustion of lower internal range uses desktop range");
        reserved.UnionWith(Enumerable.Range(7001, 999));
        try { DesktopPorts.Visitor(reserved); throw new Exception("internal allocation exceeded 7999"); }
        catch (InvalidDataException e) when (e.Message == DesktopPorts.InternalExhausted) { }

        await CheckGrandfathering(workspace, root, server);
        await CheckVisitorPriority(workspace, root, server);
        var a = create("A");
        var b = create("B");
        using var active = new CancellationTokenSource(90000);
        var held = new List<TcpListener>();
        try
        {
            using (var other = await Neighbour.Start(workspace, root, server))
            {
                int blocked = 0;
                Frpc(a).BeforeApply = (admin, _) =>
                {
                    if (blocked != 0) return;
                    held.Add(Occupy(blocked = admin));
                };
                await configure(a, "A", portA, true, true);
                Frpc(a).BeforeApply = null;
                using (var config = AppliedConfig(a))
                    Must(blocked != 0 && blocked != config.RootElement.GetProperty("webServer").GetProperty("port").GetInt32() &&
                        !held[0].Pending(), "admin race recovered without contacting the other listener");
                int stolen = 0;
                Frpc(b).BeforeApply = (_, bindings) =>
                {
                    if (stolen == 0 && bindings.Count > 0)
                        held.Add(Occupy(stolen = bindings.Values.First()));
                };
                await configure(b, "B", portB, true, false);
                await Wait("startup visitor race recovers without crossing 7999", () =>
                    stolen is >= 1024 and < 7000 && !Frpc(b).UsesVisitor(stolen) &&
                    a.View().Devices.Length == 2 && b.View().Devices.Length == 2 &&
                    a.View().Devices.All(d => d.Live && d.Desktop == "已发布") &&
                    b.View().Devices.All(d => d.Live && d.Desktop == "已发布"));
                Frpc(b).BeforeApply = null;
                var apid = FrpcPid(a);
                var bpid = FrpcPid(b);
                int fixedPort = a.View().Devices.Single(d => d.Id == b.Id).LocalPort;
                using var session = await OpenMapped(fixedPort, 0x42);
                var c = create("C");
                string visitor = FrpProcess.Node(c.Id, true);
                bool steal = true;
                Frpc(a).BeforeApply = (_, bindings) =>
                {
                    if (Volatile.Read(ref steal) && bindings.TryGetValue(visitor, out int port))
                        lock (held) held.Add(Occupy(port));
                };
                await configure(c, "C", portB, true, false);
                await Wait("only the recovery summary reaches the other client", () =>
                    b.View().Devices.Any(d => d.Id == a.Id && d.Recovering && d.Occupant == null) &&
                    b.View().Recovery == null && a.View().Recovery is { Kind: PortProblem.Visitor });
                Volatile.Write(ref steal, false);
                await Wait("visitor reload and remote recovery notice clear", () => Frpc(a).Visitor(visitor) is > 0 and <= 7999 &&
                    a.View().Recovery == null && b.View().Devices.Any(d => d.Id == a.Id && !d.Recovering));
                Frpc(a).BeforeApply = null;
                var echo = new byte[1];
                await session.GetStream().WriteAsync(new byte[] { 87 }, active.Token);
                await session.GetStream().ReadExactlyAsync(echo, active.Token);
                Must(echo[0] == 87 && apid == FrpcPid(a) && bpid == FrpcPid(b) &&
                    a.View().Devices.Single(d => d.Id == b.Id).LocalPort == fixedPort, "reload preserves desktop, PID and fixed port");
                session.Dispose();
                foreach (int p in new[] { 7000, 8000, 8001 })
                    Must(!(await a.Execute(new("assign-port", b.Id, p))).Ok &&
                        !(await a.Execute(new("map", b.Id, p))).Ok &&
                        !(await b.Execute(new("port", Port:p))).Ok, "reject new out-of-range changes " + p);

                int oldAdmin;
                using (var previous = AppliedConfig(b))
                    oldAdmin = previous.RootElement.GetProperty("webServer").GetProperty("port").GetInt32();
                var update = (SemaphoreSlim)typeof(Agent).GetField("updating", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(b)!;
                await update.WaitAsync(active.Token);
                try
                {
                    using var child = Process.GetProcessById(bpid);
                    child.Kill(); await child.WaitForExitAsync(active.Token);
                    await Wait("other listener takes old admin port before relaunch", () =>
                    {
                        var holder = new TcpListener(IPAddress.Loopback, oldAdmin);
                        try { holder.Start(); held.Add(holder); return true; }
                        catch (SocketException) { holder.Dispose(); return false; }
                    });
                }
                finally { update.Release(); }
                await Wait("restart relinquishes old admin port", () =>
                    Frpc(b).Running && FrpcPid(b) != bpid && b.View().Network == "FRP 已连接" &&
                    b.View().Recovery == null && b.View().Devices[0].Desktop == "已发布");
                await other.Verify();
                await close(c);
            }
            using (var current = await OpenMapped(a.View().Devices.Single(d => d.Id == b.Id).LocalPort, 0x42)) { }
            using var restarted = await Neighbour.Start(workspace, root, server);
            await close(b); await close(a);
            await restarted.Verify();
        }
        finally
        {
            Frpc(a).BeforeApply = null; Frpc(b).BeforeApply = null;
            lock (held) foreach (var socket in held) socket.Stop();
        }
    }

    private static async Task CheckVisitorPriority(string workspace, string root, ServerOptions server)
    {
        var state = LocalState.Create();
        string id = ServerProfile.CertificateId(state), peer = new('a', 64);
        state = state with
        {
            Server = server with { LegacyPorts = Enumerable.Range(1024, 7000 - 1024).ToArray() },
            Registry = new(id, 1, 1, [new(id,"local",7200),new(peer,"remote",7201)], [], true),
            Mappings = new() { [peer] = 0 }
        };
        var log = new List<EventCode>();
        await using var agent = new Agent(root, Path.Combine(workspace,"frp","frpc.exe"),
            initial:state, save:s => state=s, log:(code,_,_,_) => log.Add(code));
        await agent.VerifyStartup();
        var frp = Frpc(agent);
        string name = FrpProcess.Node(peer);
        await Wait("private visitor uses fallback range when lower ports are reserved", () => DesktopPorts.Allowed(frp.Visitor(name)));
        int old = frp.Visitor(name), pid = FrpcPid(agent);
        Must((await agent.Execute(new("map",peer,old))).Ok && FrpcPid(agent) == pid &&
            TcpOwners.Read()?.GetValueOrDefault(old) == Environment.ProcessId && state.Mappings[peer] == old,
            "user mapping takes priority over an internal visitor without process restart");
        await Wait("displaced visitor rebinds elsewhere", () => frp.Visitor(name) > 0 && frp.Visitor(name) != old);
        using var timeout = new CancellationTokenSource(20000);
        int Local(string field) => ((Endpoint)typeof(Agent).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(agent)!).Port;
        int control = Local("control"), desktop = Local("desktop");
        var full = state with { Server = server with { LegacyPorts = Enumerable.Range(1024, 7999 - 1024 + 1).ToArray() } };
        await frp.Update(full, id, control, desktop, timeout.Token);
        Must(frp.Recovery?.Kind == PortProblem.Exhausted && log.Contains(EventCode.InternalExhausted) &&
            FrpcPid(agent) == pid, "internal exhaustion does not evict a healthy child");
        await Task.Delay(350);
        await frp.Update(state, id, control, desktop, timeout.Token);
        Must(frp.Recovery == null && log.Contains(EventCode.InternalRestored) && FrpcPid(agent) == pid,
            "restoring free ports clears recovery state and emits typed log");
        using var previous = AppliedConfig(agent);
        int management = previous.RootElement.GetProperty("webServer").GetProperty("port").GetInt32();
        var collision = state with { Settings = state.Settings with { Target = management } };
        frp.IsBusy = () => true;
        await frp.Update(collision, id, control, desktop, timeout.Token);
        Must(frp.Recovery?.Deferred == true && log.Contains(EventCode.RecoveryDeferred) && FrpcPid(agent) == pid,
            "busy desktop or update assist defers a required restart");
        frp.IsBusy = () => false;
        do
        {
            await frp.Update(collision, id, control, desktop, timeout.Token);
            await Task.Delay(100, timeout.Token);
        } while (frp.Recovery != null || !frp.Online);
        Must(FrpcPid(agent) != pid && state.Mappings[peer] == old, "idle repair changes only the internal admin binding");
    }

    private static async Task CheckGrandfathering(string workspace, string root, ServerOptions server)
    {
        var state = LocalState.Create();
        string id = ServerProfile.CertificateId(state), peer = new('b', 64);
        int inherited = Free(), manual = Free();
        state = state with
        {
            Settings = new("A", 8000), Server = server,
            Registry = new(id, 1, 1, [new(id,"A",8001),new(peer,"B",inherited)], [], true),
            Mappings = new() { [peer] = manual }
        };
        await using var agent = new Agent(root, Path.Combine(workspace,"frp","frpc.exe"), initial:state, save:s => state=s);
        Must((await agent.Execute(new("connect", peer))).Ok && agent.View().Devices[0].Port == 8001 &&
            agent.View().Devices[1].LocalPort == manual, "legacy assignment and manual mapping remain usable");
        Must(!(await agent.Execute(new("port", Port:8002))).Ok && (await agent.Execute(new("port", Port:7005))).Ok &&
            state.Settings.Start == 8000, "legacy high assignment may move to 7005, never 8002");
        Must((await agent.Execute(new("map",peer,0))).Ok, "return to existing legacy assignment");
        int invalid = Free();
        var updated = state.Registry with { Version = state.Registry.Version+1, Devices = [state.Registry.Find(id)!,new(peer,"B",invalid)] };
        typeof(Agent).GetMethod("ApplyRegistry", BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(agent, [updated,null,null]);
        Must(agent.View().Devices[1].OutsideRange && !(await agent.Execute(new("connect", peer))).Ok &&
            state.Restricted(peer), "new high assignment from old controller retained without binding");
        await MustBeClosed("127.0.0.1", invalid);
        var store = new Storage(Directory.CreateDirectory(Path.Combine(root, "grandfathered")).FullName);
        store.Save(state);
        Must(store.Load().Restricted(peer) && (await agent.Execute(new("map", peer, 7998))).Ok,
            "restriction survives restart and a legal manual mapping repairs access");
    }
}
