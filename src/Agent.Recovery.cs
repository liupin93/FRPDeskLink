namespace DeskLink;

internal sealed partial class Agent
{
    internal const string RejoinRequested = "请在主控的同名设备行核对身份，确认重新登记。";
    internal const string Replaced = "此设备标识已被替换，请使用重新登记后的客户端。";
    private const string RejoinExpired = "重新登记请求已变化或过期，请刷新后核对。";
    private static readonly TimeSpan ActiveWindow = TimeSpan.FromSeconds(12);
    private readonly DateTime started = DateTime.UtcNow;
    private readonly Dictionary<string, DateTime> recentSync = new();
    private readonly Dictionary<string, (string Id, DateTime Seen, DateTime ReviewAfter)> pendingRejoins = new();

    // Only upgraded controllers request this extra signed exchange. Pin it to the
    // same TLS endpoint that answered the ordinary registration request.
    private async Task<Response> RecoverRegistration(LocalState s, string endpoint, Announcement info, Response reply)
    {
        var current = Current;
        if (current.Server != s.Server || current.Settings.Name != info.Name || current.Registry.Owner != s.Registry.Owner)
            return new(false, RejoinExpired);
        string group = s.Server!.Namespace;
        if (!reply.Ok && reply.Challenge is { } challenge && reply.Registrar is { } owner)
        {
            var signature = RecoveryTicket.Sign(group, owner, Id, challenge);
            var proof = new RecoveryRequest(PreviousId: challenge.PreviousId, Signature: signature);
            reply = await Peer(endpoint, owner, "registry", info with { Recovery = proof }, stopping.Token);
        }
        if (reply.Ok && reply.NeedsTicket && reply.Registry is { } roster && roster.Find(Id) != null &&
            RecoveryTicket.Create(group, roster.Owner, Id) is { } ticket)
        {
            var enroll = info with { Recovery = new(Ticket: ticket) };
            return await Peer(endpoint, roster.Owner, "registry", enroll, stopping.Token);
        }
        return reply;
    }

    private Response SyncRegistered(string id, RecoveryRequest? recovery)
    {
        recentSync[id] = DateTime.UtcNow;
        pendingRejoins.Remove(id);
        offline.Remove(id);
        bool needsTicket = state.Tickets?.ContainsKey(id) != true;
        if (needsTicket && recovery?.Ticket is { } ticket && ticket.IsValid())
        {
            Save(state with { Tickets = new(state.Tickets ?? []) { [id] = ticket } });
            needsTicket = false;
        }
        return new(Registry: state.Registry, NeedsTicket: needsTicket);
    }

    private bool InUse(string id)
    {
        var now = DateTime.UtcNow;
        return sessions.ContainsKey(id) || now - presence.GetValueOrDefault(id).Seen < ActiveWindow ||
            !offline.Contains(id) && now - recentSync.GetValueOrDefault(id, started) < ActiveWindow;
    }

    private Response RequestRejoin(Device previous, string id, RecoveryRequest? request)
    {
        if (InUse(previous.Id)) return new(false, "同名设备仍在线或刚刚连接，请稍候或修改机器名。");
        var now = DateTime.UtcNow;
        if (state.Tickets?.GetValueOrDefault(previous.Id) is { } ticket)
        {
            if (request == null)
            {
                // Give the proof exchange time to finish, but permit review if an older client cannot answer.
                var pending = pendingRejoins.GetValueOrDefault(previous.Id);
                var reviewAfter = pending.Id == id ? pending.ReviewAfter : now.AddSeconds(2);
                pendingRejoins[previous.Id] = (id, now, reviewAfter);
                return new(false, RejoinRequested, Registrar: Id, Challenge: new(previous.Id, ticket.SealedKey));
            }
            if (request.PreviousId != previous.Id) return new(false, RejoinExpired);
            if (ticket.Verify(previous.Id, id, request.Signature)) return ReplaceIdentity(previous, id);
        }
        // Old versions did not enroll a key. A matching name alone never grants access.
        pendingRejoins[previous.Id] = (id, now, now);
        return new(false, RejoinRequested);
    }

    private string? PendingRejoin(string previous)
    {
        var roster = state.Registry;
        if (roster.Owner != Id || previous == Id || !pendingRejoins.TryGetValue(previous, out var candidate) ||
            DateTime.UtcNow < candidate.ReviewAfter || DateTime.UtcNow - candidate.Seen > TimeSpan.FromSeconds(30) || InUse(previous) ||
            roster.Find(candidate.Id) != null || roster.Blocked(candidate.Id) || state.RetiredIds?.Contains(candidate.Id) == true)
            return null;
        return candidate.Id;
    }

    private Response ApproveRejoin(Command cmd)
    {
        if (cmd.ReplacementId == null || cmd.ReplacementId != PendingRejoin(cmd.Value) ||
            state.Registry.Find(cmd.Value) is not { } previous || previous.Port != cmd.Port)
            return new(false, RejoinExpired);
        ReplaceIdentity(previous, cmd.ReplacementId);
        return new();
    }

    private Response ReplaceIdentity(Device previous, string id)
    {
        var roster = state.Registry;
        var replacement = previous with { Id = id, OriginalId = previous.OriginalId ?? previous.Id };
        ApplyRegistry(roster with
        {
            Devices = roster.List.Select(x => x.Id == previous.Id ? replacement : x).ToArray(),
            Version = checked(roster.Version + 1)
        }, retiredId: previous.Id);
        return SyncRegistered(id, null);
    }
}
