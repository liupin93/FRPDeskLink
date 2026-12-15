using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Text.Json;
namespace DeskLink;

internal interface IAgent : IAsyncDisposable
{
    string Id { get; }
    Snapshot View();
    Task<Response> Execute(Command command);
    Task<UpdateStream> FetchUpdate(string id, UpdateQuery request, CancellationToken token);
}

internal sealed partial class Agent : IAgent
{
    private readonly object gate = new();
    private readonly Action<LocalState> persist;
    private readonly FileStream? lease;
    private readonly Action<EventCode, Severity, string?, int>? report;
    private LocalState state;
    private readonly Transport transport;
    private readonly FrpProcess frp;
    private readonly Endpoint control, desktop;
    private readonly IPAddress mappingAddress;
    private readonly CancellationTokenSource stopping = new();
    private readonly SemaphoreSlim admin = new(1);
    private readonly SemaphoreSlim updating = new(1);
    private readonly Dictionary<string, DesktopMapping> mappings = new();
    private readonly Dictionary<string, string> portErrors = new();
    private readonly Dictionary<string, string?> occupants = new();
    private readonly Dictionary<string, HashSet<CancellationTokenSource>> sessions = new();
    private readonly HashSet<CancellationTokenSource> inboundSessions = [];
    private string directory = "等待连接";
    private Task? worker;
    private int disposed;
    public string Id => transport.Id;
    private LocalState Current { get { lock (gate) return state; } }
    internal Agent(string root, string exe, IPAddress? mappingAddress = null, UpdateFetcher? fetcher = null,
        LocalState? initial = null, Action<LocalState>? save = null, Action<EventCode, Severity, string?, int>? log = null)
    {
        fetchUpdate = fetcher ?? UpdateFeed.Default.FetchForPeer;
        this.mappingAddress = mappingAddress ?? IPAddress.Loopback;
        report = log;
        Directory.CreateDirectory(root);
        try
        {
            if (initial == null)
            {
                lease = new FileStream(Path.Combine(root, "device.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var store = new Storage(root);
                state = store.Load();
                persist = next => store.Save(next);
                Storage.RemoveLegacyRuntime(root);
            }
            else
            {
                state = initial;
                persist = save ?? throw new ArgumentNullException(nameof(save));
            }
            transport = new(state.Identity);
            frp = new(root, exe);
            frp.OnRecovery = problem => Record(problem switch
            {
                null => EventCode.InternalRestored,
                { Deferred: true } => EventCode.RecoveryDeferred,
                { Kind: PortProblem.Admin } => EventCode.AdminConflict,
                { Kind: PortProblem.Visitor } => EventCode.VisitorConflict,
                _ => EventCode.InternalExhausted
            }, problem == null ? Severity.Info : Severity.Warn, value: problem?.Port ?? 0);
            frp.IsBusy = () =>
            {
                lock (gate) return desktopRelays.Any(s => !s.IsCancellationRequested) || helping.Count != 0;
            };
            if (state.Server != null && state.Registry.Find(Id) == null) directory = "等待主控上线";
            control = new(0, c => Receive(c, false)); desktop = new(0, c => Receive(c, true));
            if (initial == null) Start();
        }
        catch { lease?.Dispose(); throw; }
    }

    internal void Start() => worker = Task.WhenAll(Task.Run(Loop), Task.Run(MonitorPeers));

    // Before committing a switch, check the actual node and controller endpoints.
    // Do not contact the directory until the new catalog is durable.
    internal bool ClientRunning => frp.Running;
    internal async Task VerifyStartup(bool component = false)
    {
        using var deadline = new CancellationTokenSource(10_000);
        long? healthy = null;
        try
        {
            while (true)
            {
                await frp.Update(state, Id, control.Port, desktop.Port, deadline.Token);
                if (frp.Recovery != null) { healthy = null; await Task.Delay(250, deadline.Token); continue; }
                if (state.Registry.Blocked(Id)) return;
                if (frp.Online && (state.Registry.Owner != Id || frp.DirectoryActive) &&
                    (!state.Settings.Publish || state.Registry.Find(Id) == null || frp.Published))
                {
                    healthy ??= Environment.TickCount64;
                    if (!component || Environment.TickCount64 - healthy >= 2000) return;
                }
                else healthy = null;
                if (component && frp.UnexpectedExit) throw new InvalidDataException("FRP 组件启动失败，已恢复原版本。");
                await Task.Delay(250, deadline.Token);
            }
        }
        catch (OperationCanceledException)
        {
            if (frp.Recovery?.Kind == PortProblem.Exhausted)
                throw new InvalidDataException(DesktopPorts.InternalExhausted);
            throw new InvalidDataException(frp.Online && state.Registry.Owner == Id && !frp.DirectoryActive
                ? "主控登记入口不可用，请检查是否已有主控在线。" : "服务器启动失败，已恢复之前的选择。");
        }
    }
    private void Record(EventCode code, Severity level = Severity.Info, string? peer = null, int value = 0) =>
        report?.Invoke(code, level, peer, value);
    private void Save(LocalState next) { persist(next); state = next; }
    private async Task Loop()
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                await updating.WaitAsync(stopping.Token);
                try { await frp.Update(Current, Id, control.Port, desktop.Port, stopping.Token); } finally { updating.Release(); }
                var s = Current;
                if (Volatile.Read(ref disposed) == 0 && s.Server != null && (frp.Online || s.Registry.Blocked(Id)))
                    await Synchronize(s);
                lock (gate) RefreshMappings();
                if (report != null) RecordChanges(View());
            }
            catch (Exception e)
            {
                // A closing socket can report a reset instead of cancellation. Let DisposeAsync release the profile.
                if (stopping.IsCancellationRequested) break;
                Record(EventCode.ConnectionError, Severity.Error);
                lock (gate) directory = e is InvalidDataException ? e.Message : "名单暂不可用，保留上次设备";
            }
            try { await Task.Delay(Current.Registry.Blocked(Id) ? 4000 : 950, stopping.Token); } catch (OperationCanceledException) { break; }
        }
    }
    private async Task Synchronize(LocalState s)
    {
        string owner = s.Registry.Owner;
        if (owner == Id)
        {
            lock (gate) directory = frp.DirectoryActive ? "本机是主控" : "主控登记入口未就绪，请检查是否已有主控在线";
            return;
        }
        bool bootstrap = owner.Length == 0;
        PeerActivity? prior;
        lock (gate) prior = activity.GetValueOrDefault(owner);
        var info = new Announcement(s.Settings.Name, s.Settings.Start, s.Registry.Find(Id)?.Port ?? 0, "sync", Reserved(s));
        try
        {
            var endpoint = bootstrap ? FrpProcess.DirectoryName : FrpProcess.Node(owner);
            // An enrolled, inactive profile may have been renamed while disconnected.
            if (s.PendingRename != null && !bootstrap && !s.Registry.Blocked(Id))
            {
                var rename = await Peer(endpoint, owner, "registry", info with { Name = s.PendingRename, Op = "rename" }, stopping.Token);
                lock (gate)
                {
                    if (state.Server != s.Server || state.PendingRename != s.PendingRename) return;
                    if (rename.Ok && rename.Registry != null) ApplyRegistry(rename.Registry);
                    Save(state with { PendingRename = null, Settings = state.Settings with { Name = state.Registry.Find(Id)?.Name ?? state.Settings.Name } });
                    if (!rename.Ok) { directory = rename.Message; Record(EventCode.SyncLost, Severity.Warn); }
                }
                return;
            }
            var reply = await Peer(endpoint, bootstrap ? null : owner, "registry", info, stopping.Token);
            if (!s.Registry.Blocked(Id) && (reply.NeedsTicket || reply.Challenge != null))
                reply = await RecoverRegistration(s, endpoint, info, reply);
            lock (gate)
            {
                if (state.Server != s.Server || state.Registry.Owner != owner || state.Settings.Name != info.Name) return;
                if (reply.Revoked)
                {
                    var roster = state.Registry;
                    string registrar = roster.Owner;
                    if (registrar.Length == 0 && reply.Registrar is { Length: 64 } referral && referral != Id && referral.All(Uri.IsHexDigit)) registrar = referral;
                    if (!roster.Blocked(Id) || registrar != roster.Owner)
                        ApplyRegistry(roster with { Owner = registrar, Removed = (roster.Removed ?? []).Append(Id).Distinct().ToArray() });
                    directory = reply.Message == Replaced ? Replaced : "本机已被移除，等待主控重新允许";
                    return;
                }
                if (!reply.Ok) { directory = reply.Message; return; }
                if (s.Registry.Blocked(Id) && bootstrap)
                {
                    // A rendezvous peer can introduce the registrar, but cannot lift a removal.
                    if (reply.Registry?.Owner is { Length: 64 } referral && referral != Id && referral.All(Uri.IsHexDigit))
                        ApplyRegistry(state.Registry with { Owner = referral });
                    return;
                }
                if (reply.Registry is not { } received || received.Find(received.Owner) == null ||
                    received.Find(Id) == null || received.Blocked(Id)) { directory = "等待主控上线"; return; }
                ApplyRegistry(received);
                // A goodbye received after this request was sent supersedes its liveness evidence.
                if (activity.GetValueOrDefault(owner) is { Offline: true } gone && gone != prior) return;
                Contact(received.Owner);
                lastSync = Environment.TickCount64;
                directory = "设备名单已同步";
            }
        }
        catch (Exception) when (!stopping.IsCancellationRequested)
        {
            lock (gate)
            {
                if (state.Server != s.Server || state.Registry.Owner != owner) return;
                if (directory == "设备名单已同步" && Recent(lastSync, Environment.TickCount64)) return;
                directory = state.Registry.Blocked(Id) ? "等待主控重新允许" :
                    state.Registry.Find(Id) == null ? "等待主控上线" : "主控暂不可达，等待主控上线";
            }
            if (bootstrap && !s.Registry.Blocked(Id)) await FindRegistrar(s);
        }
    }
    private async Task FindRegistrar(LocalState before)
    {
        // An enrolled peer can identify the registrar. Only the registrar can enroll this device.
        Response reply;
        try { reply = await Peer(FrpProcess.ReferralName, null, "referral", null, stopping.Token); }
        catch (Exception) when (!stopping.IsCancellationRequested) { return; }
        if (!reply.Ok || reply.RegistrarName == null || reply.Registrar is not { Length: 64 } owner || owner == Id || !owner.All(Uri.IsHexDigit)) return;
        lock (gate)
        {
            if (state.Server != before.Server || state.Registry.Owner.Length != 0 || state.Registry.Blocked(Id)) return;
            var contact = new Device(owner, Values.Name(reply.RegistrarName), 0);
            ApplyRegistry(new Registry(owner, Devices: [contact]));
            directory = "等待主控上线";
        }
    }
    private async Task<Response> Peer(string name, string? pin, string op, Announcement? info, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop); deadline.CancelAfter(4500);
        using var link = await Open(name, pin, op, info, deadline.Token);
        var response = await Frames.Read<Response>(link.Stream, deadline.Token);
        if (op == "registry")
        {
            var peer = pin ?? Values.Id(link.Stream.RemoteCertificate!);
            if (peer == Id || response.Registry is { } roster && roster.Owner != peer ||
                response.Registrar != null && response.Registrar != peer)
                return new(false, "等待主控上线");
        }
        return response;
    }
    private Task<Link> Open(string name, string? pin, string op, Announcement? info, CancellationToken ct)
    {
        var server = Current.Server ?? throw new InvalidOperationException("请先设置服务器。");
        return transport.Open(frp.Visitor(name), pin, Convert.FromHexString(server.GroupKey), op, info, ct);
    }
    private static int[] Reserved(LocalState s) => (s.Server?.LegacyPorts ?? []).Concat(s.Mappings.Values.Where(x => x > 0)).Append(s.Settings.Target).Distinct().ToArray();
    private async Task Receive(TcpClient client, bool isDesktop)
    {
        var server = Current.Server; if (server == null) return;
        await transport.Serve(client, Convert.FromHexString(server.GroupKey), async (id, call, ssl) =>
        {
            var local = Current;
            if (worker == null || local.Server != server || local.Registry.Blocked(Id)) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token); timeout.CancelAfter(5000);
            if (isDesktop)
            {
                if (call.Operation != "desktop") return;
                await AcceptDesktop(id, ssl, call.Body?.Op == "probe", timeout.Token); return;
            }
            if (call.Operation is UpdateWire.Operation or UpdateWire.Components)
            {
                await AssistUpdate(id, server, ssl, call.Operation);
                return;
            }
            Response result;
            try
            {
                lock (gate)
                {
                    if (Volatile.Read(ref disposed) != 0 || state.Server != server) return;
                    bool allowed = state.Registry.Find(id) != null && !state.Registry.Blocked(id) && !state.Registry.Blocked(Id);
                    if (allowed && call.Operation == "goodbye") Goodbye(id);
                    if (allowed && call.Operation == "presence") Contact(id);
                    result = call.Operation switch
                    {
                        "registry" when call.Body != null => Register(id, call.Body),
                        "referral" when state.Registry.Find(Id) != null && state.Registry.Find(state.Registry.Owner) is { } owner =>
                            new(RegistrarName: owner.Name, Registrar: owner.Id),
                        "presence" when allowed => new(CanAssist: true, Published: state.Settings.Publish && frp.Published,
                            AppliedPortRevision: !state.Restricted(Id) && frp.Online && (!state.Settings.Publish || frp.Published) ? frp.AppliedPortRevision : 0)
                            { Sharing = LocalSharing, Usage = DesktopState(Id, omitPeer: id), Recovering = frp.Recovery != null },
                        "goodbye" when allowed => new(),
                        _ => new(false, "设备未获准连接。")
                    };
                }
            }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException) { result = new(false, e.Message); }
            await Frames.Write(ssl, result, timeout.Token);
        }, stopping.Token);
    }
    private Response Register(string id, Announcement request)
    {
        var roster = state.Registry;
        if (roster.Owner != Id) return new(false, "等待主控上线");
        if (roster.Blocked(id)) return new(false, "此设备已被移除。", Revoked: true, Registrar: roster.Owner);
        if (state.RetiredIds?.Contains(id) == true) return new(false, Replaced, Revoked: true, Registrar: Id);
        if (request.OwnerEpoch > 0 && id != Id) return new(Registry: roster);
        string name = Values.Name(request.Name);
        var existing = roster.Find(id);
        // A returning peer may report an obsolete port. Its existing registrar entry wins.
        if (request.Op == "sync" && existing != null) return SyncRegistered(id, request.Recovery);
        if (existing == null && request.Op != "sync") return new(false, "设备未获准连接。");
        if (existing == null)
            foreach (var pending in pendingRejoins.Where(x => x.Value.Id == id &&
                !string.Equals(roster.Find(x.Key)?.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray())
                pendingRejoins.Remove(pending.Key);
        if (existing == null && state.RemovedNames?.Values.Contains(name, StringComparer.OrdinalIgnoreCase) == true)
            return new(false, "同名设备已被移除，请先在主控解除。");
        var previous = roster.List.FirstOrDefault(x => x.Id != id && string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
        if (previous != null)
            return existing != null || previous.Id == Id ? new(false, DuplicateName)
                : RequestRejoin(previous, id, request.Recovery);
        if (request.Recovery != null) return new(false, RejoinExpired);
        int port = existing?.Port ?? 0;
        if (request.Op == "port")
        {
            if (request.Port != port) port = DesktopPorts.Require(request.Port);
            var other = roster.List.FirstOrDefault(x => x.Id != id && x.Port == port);
            if (other != null) return new(false, $"端口 {port} 已由 {other.Name} 使用，原端口仍然有效。");
        }
        else if (port == 0)
        {
            var used = roster.List.Select(x => x.Port).Concat(request.Reserved ?? []).ToHashSet();
            DesktopPorts.ValidateStart(request.Start);
            port = request.Op == "sync" && DesktopPorts.Allowed(request.Port) && !used.Contains(request.Port)
                ? request.Port : DesktopPorts.Allocate(request.Start, used);
        }
        if (existing == null && roster.List.Length >= 256) return new(false, "登记设备数已达 256 台。");
        long portRevision = existing?.Port == port ? existing.PortRevision : 0;
        var device = new Device(id, name, port, portRevision, existing?.OriginalId);
        if (existing != device)
        {
            roster = roster with { Devices = [.. roster.List.Where(x => x.Id != id), device], Version = roster.Version + 1 }; ApplyRegistry(roster);
        }
        return request.Op == "sync" ? SyncRegistered(id, null) : new(Registry: roster);
    }
    internal static LocalState WithOwner(LocalState next, string id)
    {
        if (next.Registry.Owner == id) return next;
        if (next.Registry.Owner.Length != 0 || next.Registry.Blocked(id))
            throw new InvalidOperationException("此设备已有所属主控，无法新建主控。");
        var me = new Device(id, next.Settings.Name, DesktopPorts.Allocate(next.Settings.Start, Reserved(next)));
        return next with { Registry = new Registry(id, DateTime.UtcNow.Ticks, 1, [me], [], ManuallyCreated: true) };
    }
    private void ApplyRegistry(Registry next, Dictionary<string, string>? removedNames = null, string? retiredId = null)
    {
        var old = state.Registry;
        if (old.Owner == next.Owner && old.Epoch == next.Epoch && old.Version > next.Version) return;
        if (old.Owner == next.Owner && old.Version == next.Version && old.Blocked(Id) == next.Blocked(Id) && old.Epoch == next.Epoch) return;
        var kept = new Dictionary<string, int>();
        var restricted = new List<string>();
        foreach (var device in next.List.Where(d => DesktopPorts.Legacy(d.Port)))
        {
            var prior = old.Find(device.Id) ?? (device.OriginalId == null ? null :
                old.List.FirstOrDefault(d => (d.OriginalId ?? d.Id) == device.OriginalId));
            if (prior == null || prior.Port != device.Port || state.Restricted(prior.Id))
                restricted.Add(device.Id);
        }
        var me = next.Find(Id);
        if (me != null && !next.Blocked(Id))
            foreach (var peer in next.List.Where(x => x.Id != Id && x.Port > 0 && !next.Blocked(x.Id)))
            {
                // A peer may have missed several certificate changes while it was offline.
                var previous = old.Find(peer.Id) ?? (peer.OriginalId == null ? null :
                    old.List.FirstOrDefault(x => (x.OriginalId ?? x.Id) == peer.OriginalId));
                kept[peer.Id] = previous == null ? 0 : state.Mappings.GetValueOrDefault(previous.Id);
            }
        Save(state with
        {
            Registry = next, Mappings = kept, RemovedNames = removedNames ?? state.RemovedNames,
            RestrictedPorts = restricted.Count == 0 ? null : restricted.ToArray(),
            Settings = me != null ? state.Settings with { Name = me.Name } : state.Settings,
            Tickets = state.Tickets?.Where(x => next.Find(x.Key) != null).ToDictionary(),
            RetiredIds = retiredId == null ? state.RetiredIds : [.. state.RetiredIds ?? [], retiredId]
        });
        foreach (var peer in old.List.Where(peer => next.Find(peer.Id) == null || next.Blocked(Id)))
        {
            activity.Remove(peer.Id);
            pendingRejoins.Remove(peer.Id);
            portErrors.Remove(peer.Id);
            occupants.Remove(peer.Id);
        }
        foreach (var peer in sessions.Keys.ToArray()) if (next.Blocked(Id) || next.Blocked(peer) || next.Find(peer) == null) CancelSessions(peer);
        RefreshMappings();
    }
    private void RefreshMappings()
    {
        foreach (var key in mappings.Keys.Except(state.Mappings.Keys).ToArray()) { mappings[key].Dispose(); mappings.Remove(key); portErrors.Remove(key); }
        foreach (var (id, manual) in state.Mappings)
        {
            int port = manual == 0 ? state.Registry.Find(id)?.Port ?? 0 : manual;
            if (manual == 0 && state.Restricted(id))
            {
                occupants.Remove(id);
                if (mappings.Remove(id, out var stale)) stale.Dispose();
                portErrors.Remove(id);
                continue;
            }
            if (port == 0) continue;
            if ((state.Server?.LegacyPorts ?? []).Contains(port) || port == state.Settings.Target)
            {
                occupants.Remove(id);
                if (mappings.Remove(id, out var previous)) previous.Dispose();
                portErrors[id] = $"本地端口 {port} 已由旧入口或桌面服务保留"; continue;
            }
            if (mappings.TryGetValue(id, out var old) && old.Port == port) continue;
            try
            {
                var next = new DesktopMapping(this, id, port);
                old?.Dispose(); mappings[id] = next; portErrors.Remove(id); occupants.Remove(id);
                Record(EventCode.EntryRebuilt, Severity.Debug, id, port);
            }
            catch (SocketException)
            {
                // A previously advertised address must not silently route to the wrong device.
                old?.Dispose(); mappings.Remove(id); portErrors[id] = $"本地端口 {port} 被占用或不可绑定";
                occupants[id] = mappingAddress.Equals(IPAddress.Loopback) ? TcpOwners.Name(port) : null;
            }
        }
    }
    // Keep connection results on the listener that accepted them. Rebinding a port
    // or starting another connection must invalidate delayed results from older attempts.
    private sealed class DesktopMapping : IDisposable
    {
        private readonly Endpoint endpoint;
        internal int Port => endpoint.Port;
        internal long Attempt;
        internal string Failure = "";
        internal DesktopMapping(Agent agent, string id, int port) =>
            endpoint = new(port, c => agent.Forward(id, c, this), agent.mappingAddress);
        public void Dispose() => endpoint.Dispose();
    }
    private CancellationTokenSource Session(string id, bool inbound = false)
    {
        lock (gate)
        {
            if (Volatile.Read(ref disposed) != 0 || state.Registry.Blocked(Id) || state.Registry.Find(id) == null || state.Registry.Blocked(id) || inbound && !state.Settings.Publish)
                throw new InvalidOperationException("此设备未获准访问桌面。");
            var cts = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
            if (!sessions.TryGetValue(id, out var all)) sessions[id] = all = [];
            all.Add(cts);
            if (inbound) inboundSessions.Add(cts);
            return cts;
        }
    }
    private void End(string id, CancellationTokenSource session)
    {
        lock (gate)
        {
            inboundSessions.Remove(session);
            if (desktopRelays.Remove(session)) Record(EventCode.DesktopEnd, peer: id);
            if (sessions.TryGetValue(id, out var set)) { set.Remove(session); if (set.Count == 0) sessions.Remove(id); }
            session.Dispose();
        }
    }
    private void CancelSessions(string id) { if (sessions.TryGetValue(id, out var set)) foreach (var s in set) s.Cancel(); }
    // Standard TPKT/X.224 connection request with TLS and CredSSP negotiation.
    private static readonly byte[] RdpProbe = [3, 0, 0, 19, 14, 0xE0, 0, 0, 0, 0, 0, 1, 0, 8, 0, 3, 0, 0, 0];
    private const int ProbeReplyLength = 7;

    private async Task AcceptDesktop(string id, SslStream ssl, bool probe, CancellationToken deadline)
    {
        CancellationTokenSource session;
        try { session = Session(id, true); } catch (InvalidOperationException e) { await Frames.Write(ssl, new Response(false, e.Message), deadline); return; }
        try
        {
            using var target = new TcpClient(AddressFamily.InterNetwork);
            try { await target.ConnectAsync(IPAddress.Loopback, Current.Settings.Target, deadline); }
            catch (SocketException) { Record(EventCode.RdpUnavailable, Severity.Error, id); await Frames.Write(ssl, new Response(false, "对端 RDP 未监听，请检查远程桌面设置和实际 RDP 端口。"), deadline); return; }
            await Frames.Write(ssl, new Response(), deadline);
            if (probe)
            {
                // A preflight may exchange only the fixed negotiation, never
                // start an unreported relay or appear as a desktop in use.
                using var check = CancellationTokenSource.CreateLinkedTokenSource(deadline, session.Token);
                var request = new byte[RdpProbe.Length];
                await ssl.ReadExactlyAsync(request, check.Token);
                if (!request.AsSpan().SequenceEqual(RdpProbe)) return;
                var rdp = target.GetStream();
                await rdp.WriteAsync(RdpProbe, check.Token);
                var reply = new byte[ProbeReplyLength];
                await rdp.ReadExactlyAsync(reply, check.Token);
                await ssl.WriteAsync(reply, check.Token);
                return;
            }
            DesktopConnected(id, session);
            await Transport.Relay(ssl, target.GetStream(), session.Token);
        }
        finally { End(id, session); }
    }
    private async Task Forward(string id, TcpClient source, DesktopMapping mapping)
    {
        var session = Session(id);
        long attempt;
        lock (gate) attempt = ++mapping.Attempt;
        bool established = false;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(session.Token); limit.CancelAfter(6000);
            using var link = await Open(FrpProcess.Node(id, true), id, "desktop", null, limit.Token);
            var answer = await Frames.Read<Response>(link.Stream, limit.Token);
            if (!answer.Ok) throw new InvalidDataException(answer.Message);
            // A disconnect during relay (including an mstsc reset) isn't a failed handshake.
            DesktopConnected(id, session);
            established = true;
            lock (gate) if (attempt == mapping.Attempt) mapping.Failure = "";
            await Transport.Relay(source.GetStream(), link.Stream, session.Token);
        }
        catch (Exception e) when (!established && !session.IsCancellationRequested)
        {
            Record(e switch
            {
                OperationCanceledException => EventCode.DesktopTimeout,
                System.Security.Authentication.AuthenticationException => EventCode.DesktopAuth,
                InvalidDataException when e.Message.StartsWith("对端 RDP 未监听") => EventCode.RdpUnavailable,
                _ => EventCode.DesktopFailed
            }, Severity.Error, id);
            lock (gate) if (attempt == mapping.Attempt) mapping.Failure = e switch
            {
                InvalidDataException => e.Message,
                OperationCanceledException => "上次连接桌面通道超时，请检查网络后重试。",
                System.Security.Authentication.AuthenticationException => "上次连接未通过身份验证，请检查双方的服务器和认证设置。",
                _ => "上次未能建立桌面通道，请检查对端发布状态或网络。"
            };
        }
        finally { End(id, session); }
    }
    private SharingState LocalSharing => !state.Settings.Publish ? SharingState.Off :
        !frp.Online ? SharingState.Unknown : frp.Published ? SharingState.Shared :
        frp.ShareFailed ? SharingState.Failed : SharingState.Unknown;
    public Snapshot View()
    {
        lock (gate)
        {
            var roster = state.Registry; var me = roster.Find(Id) ?? new Device(Id, state.Settings.Name, 0);
            bool suspended = roster.Blocked(Id);
            long now = Environment.TickCount64;
            var peers = roster.List.Where(x => x.Id != Id && !suspended).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase);
            var rows = new[] { me }.Concat(peers).Select(d =>
            {
                bool self = d.Id == Id;
                var seen = activity.GetValueOrDefault(d.Id);
                var relay = DesktopState(d.Id);
                bool reported = Recent(seen?.Reported, now);
                bool live = self ? !suspended && frp.Online && d.Port != 0 : relay != DesktopUsage.None || Recent(seen?.Contact, now);
                var sharing = !live ? SharingState.Unknown : self ? LocalSharing : reported ? seen!.Sharing :
                    (relay & DesktopUsage.Incoming) != 0 ? SharingState.Shared : SharingState.Unknown;
                var usage = relay | (reported ? seen!.Usage : DesktopUsage.None);
                int local = state.Mappings.GetValueOrDefault(d.Id); if (local == 0) local = d.Port;
                long applied = self ? (!state.Restricted(Id) && frp.Online && (!state.Settings.Publish || frp.Published) ? frp.AppliedPortRevision : 0) : seen?.PortRevision ?? 0;
                var portUpdate = d.PortRevision == 0 ? PortUpdateStatus.None : applied == d.PortRevision ? PortUpdateStatus.Confirmed : PortUpdateStatus.Pending;
                string status = suspended ? "已移除" : live ? "在线" : seen?.Offline == true ? "离线" : "状态未知";
                if (!suspended && d.Port == 0) status = state.Server == null ? "待设置" : self ? "等待登记" : "暂不可达";
                string desktop = sharing switch
                {
                    SharingState.Shared => "已发布", SharingState.Off => "未开启共享",
                    SharingState.Failed => "发布失败", _ => "发布状态未知"
                };
                bool outside = state.Restricted(d.Id) && state.Mappings.GetValueOrDefault(d.Id) == 0;
                return new DeviceRow(d.Id, d.Name, self, d.Id == roster.Owner, d.Port, outside ? 0 : local, status, desktop,
                    portErrors.GetValueOrDefault(d.Id) ?? mappings.GetValueOrDefault(d.Id)?.Failure ?? "", live, portUpdate, PendingRejoin(d.Id))
                    {
                        Usage = live ? usage : DesktopUsage.None, CanAssist = reported && seen!.CanAssist,
                        OutsideRange = outside, Occupant = occupants.GetValueOrDefault(d.Id),
                        Recovering = self ? frp.Recovery != null : reported && seen!.Recovering
                    };
            }).ToArray();
            var removed = roster.Owner == Id ? (roster.Removed ?? []).Select(id => new RemovedDevice(id, state.RemovedNames?.GetValueOrDefault(id))).OrderBy(x => x.DisplayName).ThenBy(x => x.Id).ToArray() : [];
            string sync = directory == "主控暂不可达，等待主控上线" && rows.Any(d => d.IsOwner && d.Live)
                ? "设备名单同步中断，正在重试" : directory;
            return new(Id, state.Settings, state.Server is { } s ? s with { Token = "" } : null, frp.Status, sync, roster.Owner == Id, roster.Blocked(Id), rows, removed, roster.Owner)
            {
                Recovery = frp.Recovery,
                Connections = sessions.SelectMany(p => p.Value.Where(t => desktopRelays.Contains(t) && !t.IsCancellationRequested)
                    .Select(t => (inboundSessions.Contains(t) ? "in" : "out") + "|" + p.Key)).Order().ToArray(),
                Assisting = helping.Count == 0 ? [] : rows.Where(d => helping.GetValueOrDefault(d.Id)).Select(d => d.Name).ToArray()
            };
        }
    }
    public async Task<Response> Execute(Command cmd)
    {
        await admin.WaitAsync(stopping.Token);
        try
        {
            if (cmd.Op == "settings") return await Configure(cmd);
            if (cmd.Op == "port")
            {
                var s = Current;
                if (s.Registry.Find(Id) == null) throw new InvalidDataException("等待登记完成后再修改公布端口。");
                if (s.Registry.Find(Id)?.Port != cmd.Port) DesktopPorts.Require(cmd.Port);
                var request = new Announcement(s.Settings.Name, s.Settings.Start, cmd.Port, "port", Reserved(s));
                Response response;
                if (s.Registry.Owner == Id) { lock (gate) response = Register(Id, request); }
                else response = await Peer(FrpProcess.Node(s.Registry.Owner), s.Registry.Owner, "registry", request, stopping.Token);
                if (response.Ok && response.Registry != null) lock (gate) ApplyRegistry(response.Registry);
                return response with { Registry = null };
            }
            if (cmd.Op is "map" or "assign-port" or "connect")
            {
                await updating.WaitAsync(stopping.Token);
                try
                {
                    var current = Current;
                    if (current.Registry.Find(cmd.Value) is { } device && device.Id != Id &&
                        !current.Registry.Blocked(Id) && !current.Registry.Blocked(device.Id) &&
                        (cmd.Op != "assign-port" || current.Registry.Owner == Id))
                    {
                        int port = cmd.Op == "connect" ? current.Mappings.GetValueOrDefault(cmd.Value) : cmd.Port;
                        if (port == 0) port = device.Port;
                        if (DesktopPorts.Allowed(port) && frp.UsesVisitor(port))
                            await frp.Update(current, Id, control.Port, desktop.Port, stopping.Token, port);
                    }
                    lock (gate) return ChangeEntry(cmd);
                }
                finally { updating.Release(); }
            }
            lock (gate)
            {
                if (cmd.Op == "replace") return ApproveRejoin(cmd);
                if (cmd.Op == "remove")
                {
                    if (state.Registry.Owner != Id || cmd.Value == Id) throw new InvalidOperationException("只有主控可以移除其他设备。");
                    var device = state.Registry.Find(cmd.Value) ?? throw new InvalidDataException("设备不存在。");
                    var r = state.Registry;
                    var names = new Dictionary<string, string>(state.RemovedNames ?? []) { [device.Id] = device.Name };
                    ApplyRegistry(r with { Devices = r.List.Where(x => x.Id != cmd.Value).ToArray(), Removed = [.. r.Removed ?? [], cmd.Value], Version = r.Version + 1 }, names);
                    return new();
                }
                if (cmd.Op == "readmit")
                {
                    var r = state.Registry;
                    if (r.Owner != Id || cmd.Value == Id) throw new InvalidOperationException("只有主控可以重新允许其他设备。");
                    if (!r.Blocked(cmd.Value)) throw new InvalidDataException("该设备已不在移除名单中。");
                    var names = new Dictionary<string, string>(state.RemovedNames ?? []);
                    names.Remove(cmd.Value);
                    ApplyRegistry(r with { Removed = r.Removed!.Where(x => x != cmd.Value).ToArray(), Version = r.Version + 1 }, names);
                    return new();
                }
            }
            throw new InvalidDataException("未知操作。");
        }
        catch (Exception e) when (!stopping.IsCancellationRequested)
        {
            return new(false, e is InvalidDataException or InvalidOperationException ? e.Message : "操作失败，请确认主控在线后重试。");
        }
        finally { admin.Release(); }
    }
    private Response ChangeEntry(Command cmd)
    {
        var roster = state.Registry;
        bool assign = cmd.Op == "assign-port";
        if (assign && roster.Owner != Id) throw new InvalidOperationException("只有主控可以修改其他设备的对外访问端口。");
        var device = roster.Find(cmd.Value) ?? throw new InvalidDataException("未找到此设备。");
        if (device.Id == Id || roster.Blocked(device.Id) || roster.Blocked(Id)) throw new InvalidDataException("无法为本机或已撤销的设备设置访问入口。");
        int manual = cmd.Op == "connect" ? state.Mappings.GetValueOrDefault(device.Id) : cmd.Port;
        int port = Values.Port(!assign && manual == 0 ? device.Port : manual);
        if (assign && port == device.Port) return new(Port: port);
        if (assign || manual != 0 && state.Mappings.GetValueOrDefault(device.Id) != manual ||
            manual == 0 && state.Restricted(device.Id)) DesktopPorts.Require(port);
        var other = roster.List.FirstOrDefault(x => x.Id != device.Id && x.Port == port);
        if (other != null) throw new InvalidDataException($"端口 {port} 已由 {other.Name} 使用。");
        if ((state.Server?.LegacyPorts ?? []).Contains(port) || port == state.Settings.Target ||
            state.Mappings.Any(x => x.Key != device.Id && (x.Value == 0 ? state.Registry.Find(x.Key)?.Port : x.Value) == port))
            throw new InvalidDataException($"端口 {port} 已由本机其他入口保留。");
        if (assign)
        {
            long revision = checked(roster.Version + 1);
            var updated = device with { Port = port, PortRevision = revision };
            roster = roster with { Version = revision, Devices = roster.List.Select(x => x.Id == device.Id ? updated : x).ToArray() };
            manual = 0;
        }
        mappings.TryGetValue(device.Id, out var old);
        DesktopMapping? next = null;
        try
        {
            if (old?.Port != port) next = new DesktopMapping(this, device.Id, port);
            if (assign || !state.Mappings.TryGetValue(device.Id, out int last) || last != manual)
                Save(state with { Registry = roster, Mappings = new(state.Mappings) { [device.Id] = manual },
                    RestrictedPorts = assign ? state.RestrictedPorts?.Where(id => id != device.Id).ToArray() : state.RestrictedPorts });
            if (next != null) { mappings[device.Id] = next; old?.Dispose(); }
        }
        catch (SocketException)
        {
            next?.Dispose();
            if (mappingAddress.Equals(IPAddress.Loopback) && TcpOwners.Name(port) is { } name)
                throw new InvalidDataException($"本地端口 {port} 已被 {name} 占用，原端口仍有效。");
            throw new InvalidDataException($"本地端口 {port} 已被占用，原端口仍有效。");
        }
        catch { next?.Dispose(); throw; }
        portErrors.Remove(device.Id); occupants.Remove(device.Id);
        return new(Port: port);
    }
    private async Task<Response> Configure(Command cmd)
    {
        var old = Current; var cfg = cmd.Settings ?? throw new InvalidDataException("缺少本机设置。");
        cfg = cfg with { Name = Values.Name(cfg.Name) }; Values.Port(cfg.Target); DesktopPorts.ValidateStart(cfg.Start, old.Settings.Start);
        var server = cmd.Server ?? old.Server ?? throw new InvalidDataException("缺少服务器设置。");
        if (server.Token == "" && old.Server != null) server = server with { Token = old.Server.Token };
        server.Validate();
        bool changed = old.Server == null || JsonSerializer.Serialize(server) != JsonSerializer.Serialize(old.Server);
        bool newGroup = old.Server == null || old.Server.Namespace != server.Namespace || !string.Equals(old.Server.Host, server.Host, StringComparison.OrdinalIgnoreCase) || old.Server.Port != server.Port;
        bool createOwner = cmd.MakeOwner && (newGroup || old.Registry.Owner != Id);
        await updating.WaitAsync(stopping.Token);
        try
        {
            LocalState next;
            lock (gate)
            {
                next = state with { Settings = cfg, Server = server };
                if (newGroup) next = next with { Registry = new(), Mappings = new(), RemovedNames = null, Tickets = null, RetiredIds = null, RestrictedPorts = null };
                if (createOwner) next = WithOwner(next, Id);
            }
            if (changed || createOwner)
            {
                bool ready = false;
                for (int i = 0; i < 10 && !ready; i++)
                {
                    await frp.Update(next, Id, control.Port, desktop.Port, stopping.Token);
                    ready = frp.Recovery == null && frp.Online && (!createOwner || frp.DirectoryActive);
                    if (!ready) await Task.Delay(450, stopping.Token);
                }
                if (!ready)
                {
                    string problem = frp.Recovery?.Kind == PortProblem.Exhausted ? DesktopPorts.InternalExhausted :
                        createOwner && frp.Online ? "主控登记入口不可用，请检查是否已有主控在线。" :
                        "新服务器未通过登录验证。" + frp.Status + "。原设置已保留。";
                    await frp.Update(Current, Id, control.Port, desktop.Port, stopping.Token);
                    return new(false, problem);
                }
            }
            if (!newGroup && cfg.Name != old.Settings.Name && old.Registry.Find(Id) != null)
            {
                var info = new Announcement(cfg.Name, cfg.Start, Op: "rename");
                Response renamed;
                if (old.Registry.Owner == Id) { lock (gate) renamed = Register(Id, info); }
                else renamed = await Peer(FrpProcess.Node(old.Registry.Owner), old.Registry.Owner, "registry", info, stopping.Token);
                if (!renamed.Ok)
                {
                    if (changed) await frp.Update(Current, Id, control.Port, desktop.Port, stopping.Token);
                    return renamed;
                }
                if (renamed.Registry != null) lock (gate) ApplyRegistry(renamed.Registry);
            }
            lock (gate)
            {
                if (createOwner && !newGroup && state.Registry.Owner.Length != 0)
                    throw new InvalidOperationException("已找到所属主控，取消新建主控。");
                Save(newGroup || createOwner ? next : state with { Settings = cfg, Server = server });
                if (newGroup) foreach (var id in sessions.Keys.ToArray()) CancelSessions(id);
                else if (!cfg.Publish && old.Settings.Publish) foreach (var session in inboundSessions) session.Cancel();
                if (newGroup) { activity.Clear(); lastSync = null; portErrors.Clear(); pendingRejoins.Clear(); }
                if (newGroup || createOwner) directory = createOwner ? "本机是主控" : "等待主控上线";
                RefreshMappings();
            }
            return new();
        }
        catch (Exception) when ((changed || createOwner) && !stopping.IsCancellationRequested)
        {
            await frp.Update(Current, Id, control.Port, desktop.Port, stopping.Token);
            throw;
        }
        finally { updating.Release(); }
    }
    public async Task<Response> TestDesktop(string id)
    {
        if (Current.Registry.Blocked(Id)) return new(false, "本机已被移除，等待主控重新允许。");
        DesktopMapping? mapping;
        long attempt;
        lock (gate)
        {
            mapping = mappings.GetValueOrDefault(id);
            attempt = mapping == null ? 0 : ++mapping.Attempt;
        }
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token); deadline.CancelAfter(7000);
            // Older hosts accept the same signed desktop call and ignore its body.
            using var link = await Open(FrpProcess.Node(id, true), id, "desktop", new("", 0, Op: "probe"), deadline.Token);
            var answer = await Frames.Read<Response>(link.Stream, deadline.Token);
            if (!answer.Ok) return answer;
            await link.Stream.WriteAsync(RdpProbe, deadline.Token);
            byte[] header = new byte[ProbeReplyLength]; await link.Stream.ReadExactlyAsync(header, deadline.Token);
            if (header[0] != 3 || header[1] != 0 || header[5] != 0xD0) return new(false, "远端端口已响应，但未确认是 RDP 服务。");
            lock (gate) if (mapping != null && attempt == mapping.Attempt) mapping.Failure = "";
            return new();
        }
        catch (Exception) when (!stopping.IsCancellationRequested)
        {
            return new(false, "无法确认端到端桌面连接。请检查对端是否在线、已发布，以及 Windows 远程桌面是否开启。");
        }
    }
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        using var grace = new CancellationTokenSource(650);
        try
        {
            if (worker != null) await Parallel.ForEachAsync(Current.Registry.List.Where(x => x.Id != Id), new ParallelOptions { CancellationToken = grace.Token, MaxDegreeOfParallelism = 8 }, async (peer, ct) =>
            {
                try { await Peer(FrpProcess.Node(peer.Id), peer.Id, "goodbye", null, ct); } catch (Exception) { }
            });
        }
        catch (OperationCanceledException) { }
        stopping.Cancel(); try { if (worker != null) await worker; } catch (OperationCanceledException) { }
        await admin.WaitAsync();
        lock (gate) { foreach (var s in mappings.Values) s.Dispose(); mappings.Clear(); }
        control.Dispose(); desktop.Dispose(); frp.Dispose(); transport.Dispose(); lease?.Dispose();
    }
}

