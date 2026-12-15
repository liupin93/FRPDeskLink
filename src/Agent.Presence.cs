namespace DeskLink;

internal sealed partial class Agent
{
    private const int ContactWindowMs = 12_000;
    private readonly long started = Environment.TickCount64;
    private long? lastSync;
    private readonly Dictionary<string, PeerActivity> activity = new();
    private readonly HashSet<CancellationTokenSource> desktopRelays = [];

    // An authenticated incoming call proves contact, but only a direct status
    // reply reports sharing, port acknowledgement and update helper support.
    private sealed class PeerActivity
    {
        internal long? Contact, Reported;
        internal bool Offline, CanAssist, Recovering;
        internal SharingState Sharing;
        internal DesktopUsage Usage;
        internal long PortRevision;
    }

    private static bool Recent(long? when, long now) => when.HasValue && now - when.Value < ContactWindowMs;

    // All activity and session bookkeeping is protected by gate.
    private PeerActivity Activity(string id)
    {
        if (!activity.TryGetValue(id, out var peer)) activity[id] = peer = new();
        return peer;
    }

    private void Contact(string id, Response? report = null)
    {
        var peer = Activity(id);
        peer.Offline = false;
        peer.Contact = Environment.TickCount64;
        pendingRejoins.Remove(id);
        if (report == null) return;
        peer.Reported = peer.Contact;
        peer.Sharing = report.ReportedSharing;
        peer.Usage = report.Usage & DesktopUsage.Both;
        peer.PortRevision = report.AppliedPortRevision;
        peer.CanAssist = report.CanAssist;
        peer.Recovering = report.Recovering;
    }

    private void Goodbye(string id)
    {
        // Invalidate any probe still in flight for this incarnation.
        activity[id] = new() { Offline = true };
        if (id == state.Registry.Owner && directory == "设备名单已同步")
        {
            lastSync = null;
            directory = "主控暂不可达，等待主控上线";
        }
    }

    private void DesktopConnected(string id, CancellationTokenSource session)
    {
        lock (gate)
        {
            session.Token.ThrowIfCancellationRequested();
            desktopRelays.Add(session);
            Record(inboundSessions.Contains(session) ? EventCode.DesktopIn : EventCode.DesktopOut, peer: id);
            Contact(id);
        }
    }

    // Express each row from that device's perspective. An observer receives only
    // aggregate directions. A peer already sees its own links, so omit them from
    // its report to avoid echoing a closed session back on the next heartbeat.
    private DesktopUsage DesktopState(string id, string? omitPeer = null)
    {
        bool self = id == Id;
        var all = self ? desktopRelays : sessions.GetValueOrDefault(id);
        if (all == null) return DesktopUsage.None;
        var omitted = omitPeer == null ? null : sessions.GetValueOrDefault(omitPeer);
        var result = DesktopUsage.None;
        foreach (var session in all)
        {
            if (session.IsCancellationRequested || !desktopRelays.Contains(session) || omitted?.Contains(session) == true) continue;
            bool localHosts = inboundSessions.Contains(session);
            result |= self == localHosts ? DesktopUsage.Incoming : DesktopUsage.Outgoing;
            if (result == DesktopUsage.Both) break;
        }
        return result;
    }

    // Neither a slow registrar nor a stalled probe should hold up healthy peers.
    // Queue at most one probe per member and bound concurrent TLS connections.
    private async Task MonitorPeers()
    {
        using var slots = new SemaphoreSlim(8);
        var pending = new Dictionary<string, Task>();
        var ct = stopping.Token;
        try
        {
            while (Volatile.Read(ref disposed) == 0)
            {
                foreach (var (id, task) in pending)
                    if (task.IsCompleted) pending.Remove(id);
                var s = Current;
                if (s.Server != null && frp.Online && !s.Registry.Blocked(Id))
                    foreach (var peer in s.Registry.List)
                        if (peer.Id != Id && !pending.ContainsKey(peer.Id))
                            pending[peer.Id] = Probe(peer.Id);
                await Task.Delay(950, ct);
            }
        }
        finally { await Task.WhenAll(pending.Values); }

        async Task Probe(string id)
        {
            await slots.WaitAsync(ct);
            try
            {
                PeerActivity before;
                lock (gate)
                {
                    if (Volatile.Read(ref disposed) != 0 || state.Registry.Blocked(Id) ||
                        state.Registry.Find(id) == null || !frp.Online) return;
                    before = Activity(id);
                }
                var reply = await Peer(FrpProcess.Node(id), id, "presence", null, ct);
                lock (gate)
                    if (reply.Ok && activity.GetValueOrDefault(id) == before) Contact(id, reply);
            }
            catch (Exception) { /* A probe failure or shutdown never invalidates other evidence. */ }
            finally { slots.Release(); }
        }
    }
}
