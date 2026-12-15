namespace DeskLink;

internal sealed partial class ProfileManager
{
    private FileStream? pinned;
    private bool rolledBack;
    private (Guid Id, Guid Profile, FrpcFile? Target, FrpcSelection Old, ServerOptions? Server, long At)? componentProof;

    private void PrepareComponent()
    {
        var selected = components.ResolveSelection(catalog.Frpc, out rolledBack);
        if (selected.Checking)
        {
            selected = Fallback(selected);
            rolledBack = true;
        }
        if (selected.Custom != null) pinned = components.Pin(selected.Custom);
        if (selected != catalog.Frpc) Save(catalog with { Frpc = selected });
        if (rolledBack && catalog.Find(catalog.ActiveId) is { } profile)
            logs.Record(profile, EventCode.ComponentRestored, Severity.Warn);
    }

    private FrpcSelection Fallback(FrpcSelection trial) =>
        new(components.Available(trial.Previous) ? trial.Previous : null, RejectedBundle: components.Bundle.Hash);

    // Commit only after health checks. During an ordinary live replacement the
    // old selection remains durable until the replacement is fully operational.
    private void CommitComponent(FrpcSelection selection, bool restored)
    {
        FileStream? next = selection.Custom == null ? null : components.Pin(selection.Custom);
        lock (sync)
        {
            try { Save(catalog with { Frpc = selection }); }
            catch { next?.Dispose(); throw; }
            pinned?.Dispose();
            pinned = next;
            proof = null;
            componentProof = null;
            rolledBack = restored;
        }
    }

    private async Task<Response> ProbeSelected(ServerOptions server, CancellationToken cancel)
    {
        var current = catalog.Frpc;
        Response result;
        try { result = await FrpProcess.Probe(directory, Binary, server, cancel); }
        catch (Exception) when (current.FirstConnection && !cancel.IsCancellationRequested)
        { result = new(false, "FRP 组件验证失败。"); }
        if (result.Ok || !current.FirstConnection || active != null || cancel.IsCancellationRequested) return result;
        // A network outage or bad server credentials must not invalidate a tested client.
        var fallback = Fallback(current);
        using var file = components.Pin(fallback.Custom);
        var old = await FrpProcess.Probe(directory, components.Resolve(fallback.Custom), server, cancel);
        if (old.Ok && !cancel.IsCancellationRequested)
        {
            CommitComponent(fallback, true);
            return old;
        }
        return result;
    }

    private async Task<Agent> StartVerified(ServerProfile profile, string path, bool component)
    {
        var next = CreateAgent(profile, path);
        try { await next.VerifyStartup(component); return next; }
        catch { await next.DisposeAsync(); throw; }
    }

    private async Task<Agent> VerifiedAgent(ServerProfile profile)
    {
        var trial = catalog.Frpc;
        if (!trial.FirstConnection || profile.State.Registry.Blocked(profile.DeviceId))
            return await StartVerified(profile, Binary, false);
        lock (sync) Save(catalog with { Frpc = trial with { Checking = true } });
        Agent? candidate = null;
        try
        {
            candidate = await StartVerified(profile, Binary, true);
            CommitComponent(trial with { FirstConnection = false }, false);
            logs.Record(profile, EventCode.ComponentChanged);
            return candidate;
        }
        catch
        {
            if (candidate != null) await candidate.DisposeAsync();
            var fallback = Fallback(trial);
            using var file = components.Pin(fallback.Custom);
            Agent old;
            try { old = await StartVerified(profile, components.Resolve(fallback.Custom), true); }
            catch
            {
                lock (sync) Save(catalog with { Frpc = trial });
                throw;
            }
            try { CommitComponent(fallback, true); }
            catch { await old.DisposeAsync(); throw; }
            logs.Record(profile, EventCode.ComponentRestored, Severity.Warn);
            return old;
        }
    }

    private async Task StartTrial(ServerProfile profile)
    {
        try
        {
            Agent next;
            try { next = await VerifiedAgent(profile); }
            catch
            {
                logs.Record(profile, EventCode.ComponentRejected, Severity.Warn);
                // Offline at boot: retry with the last known-good component.
                var previous = Fallback(catalog.Frpc);
                CommitComponent(previous with { RejectedBundle = null }, true);
                logs.Record(profile, EventCode.ComponentRestored, Severity.Warn);
                next = CreateAgent(profile);
            }
            lock (sync) { active = next; changing = false; }
            next.Start();
        }
        finally { lock (sync) changing = false; commands.Release(); }
    }

    private async Task<Response> ProbeComponent(ProfileCatalog current, Command cmd)
    {
        componentProof = null;
        var target = cmd.Component;
        var selected = current.Frpc.Custom ?? components.Bundle;
        if (cmd.ProbeId == Guid.Empty || cmd.ExpectedActive != current.ActiveId ||
            (target == null ? current.Frpc.Custom == null : target.Version <= selected.Version))
            return new(false, "FRP 组件版本无效，请重新选择。");
        using var file = components.Pin(target);
        var path = components.Resolve(target);
        if (await FrpImport.ReadVersion(path) != (target ?? components.Bundle).Version)
            return new(false, "FRP 组件版本无效，请重新选择。");
        var profile = current.Find(current.ActiveId);
        var server = profile?.State.Server;
        if (server != null)
        {
            var result = await FrpProcess.Probe(directory, path, server, CancellationToken.None);
            if (!result.Ok)
            {
                logs.Record(profile!, EventCode.ComponentRejected, Severity.Warn);
                return result;
            }
        }
        componentProof = (cmd.ProbeId, current.ActiveId, target, current.Frpc, server, Environment.TickCount64);
        return new();
    }

    private async Task<Response> ApplyComponent(ProfileCatalog current, Command cmd)
    {
        var profile = current.Find(current.ActiveId);
        if (componentProof is not { } p || cmd.ExpectedActive != current.ActiveId || p.Profile != current.ActiveId ||
            p.Id != cmd.ProbeId || p.Target != cmd.Component || p.Old != current.Frpc ||
            p.Server != profile?.State.Server || Environment.TickCount64 - p.At > 120000)
            return new(false, "请重新测试服务器连接。");
        componentProof = null;
        using var file = components.Pin(cmd.Component);
        Confirm(cmd);
        bool pending = profile == null || profile.State.Registry.Blocked(profile.DeviceId);
        var choice = new FrpcSelection(cmd.Component, current.Frpc.Custom, pending);
        if (profile == null)
        {
            CommitComponent(choice, false);
            return new();
        }

        // The old agent may have saved a newer roster while the dialog was open.
        var old = active!;
        Agent? candidate = null;
        try
        {
            await old.DisposeAsync();
            lock (sync)
            {
                changing = true;
                profile = catalog.Find(current.ActiveId)!;
            }
            candidate = await StartVerified(profile, components.Resolve(cmd.Component), true);
            CommitComponent(choice, false);
        }
        catch
        {
            if (candidate != null) await candidate.DisposeAsync();
            lock (sync)
            {
                active = CreateAgent(profile);
                rolledBack = true;
                changing = false;
            }
            active.Start();
            logs.Record(profile, EventCode.ComponentRestored, Severity.Warn);
            return new(false, "FRP 组件启动失败，已恢复原版本。");
        }
        lock (sync) { active = candidate; changing = false; }
        candidate.Start();
        logs.Record(profile, EventCode.ComponentChanged);
        return new();
    }
}
