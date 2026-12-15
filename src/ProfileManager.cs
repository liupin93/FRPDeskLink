using System.Text.Json;

namespace DeskLink;

// One lease and one catalog writer for the entire installation. An Agent is
// disposable; its callbacks can only update its own activation of a profile.
internal sealed partial class ProfileManager : IAgent
{
    private readonly string directory;
    private readonly FrpcComponents components;
    private string Binary => components.Resolve(catalog.Frpc.Custom);
    private readonly UpdateFetcher? fetcher;
    private readonly FileStream lease;
    private FileStream? bootLease;
    private Storage store;
    private readonly object sync = new();
    private readonly SemaphoreSlim commands = new(1);
    private readonly LogService logs;
    private ProfileCatalog catalog;
    private Agent? active;
    private CancellationTokenSource? testing;
    private Guid testingId;
    private (Guid Id, Guid Profile, ServerOptions Server, long At)? proof;
    private bool disposed, changing;
    public string Id => View().Id;
    internal Agent? Running => Volatile.Read(ref active);

    internal ProfileManager(string root, string exe, BootProfile? shared = null, bool background = false,
        UpdateFetcher? fetcher = null, bool deferUpgrade = false, string? componentRoot = null)
    {
        directory = root;
        components = new(componentRoot ?? root, exe);
        this.fetcher = fetcher;
        Directory.CreateDirectory(root);
        lease = new FileStream(Path.Combine(root, "device.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (shared != null) bootLease = shared.Lock();
            store = shared?.Store ?? new Storage(root, background);
            catalog = store.LoadCatalog(deferUpgrade);
            Storage.RemoveLegacyRuntime(root);
            if (shared != null) { Storage.RemoveLegacyRuntime(shared.Root); shared.UpgradeKey(); }
            var userRoot = background ? Directory.GetParent(root)!.FullName : root;
            if (!background) BootProfile.ProtectDirectory(Path.Combine(userRoot, "Logs"), shared != null);
            logs = new LogService(userRoot, catalog.Retention);
            PrepareComponent();
            if (catalog.Find(catalog.ActiveId) is { } current)
            {
                if (catalog.Frpc.FirstConnection && !current.State.Registry.Blocked(current.DeviceId))
                {
                    commands.Wait();
                    changing = true;
                    _ = Task.Run(() => StartTrial(current));
                }
                else
                {
                    active = CreateAgent(current);
                    active.Start();
                }
                logs.Record(current, EventCode.Enabled);
            }
        }
        catch { pinned?.Dispose(); bootLease?.Dispose(); lease.Dispose(); throw; }
    }

    private Agent CreateAgent(ServerProfile profile, string? exe = null)
    {
        Agent? instance = null;
        instance = new Agent(directory, exe ?? Binary, null, fetcher, profile.State, next =>
        {
            lock (sync)
            {
                if (active != instance || changing || catalog.Find(profile.Id) is not { } item) throw new OperationCanceledException();
                Save(catalog.Put(item with { State = next }));
            }
        }, (code, level, peer, value) => logs.Record(profile, code, level, peer, value));
        return instance;
    }

    private void Save(ProfileCatalog next)
    {
        store.SaveCatalog(next);
        catalog = next;
    }
    internal void CommitUpgrade(Action acknowledge) { lock (sync) store.CommitUpgrade(acknowledge); }
    internal void RefreshUserArchive()
    {
        lock (sync)
        {
            if (bootLease == null) return;
            new Storage(directory).RefreshArchive(catalog);
        }
    }
    internal void ShareProfile(BootProfile boot)
    {
        lock (sync)
        {
            if (bootLease != null) return;
            var held = boot.Lock();
            try
            {
                var shared = boot.Store;
                shared.SaveCatalog(catalog);
                store = shared;
                bootLease = held;
            }
            catch { held.Dispose(); throw; }
        }
    }
    internal void UseUserProfile(string dir)
    {
        lock (sync)
        {
            if (bootLease == null) return;
            var user = new Storage(dir);
            user.SaveCatalog(catalog);
            store = user;
            bootLease.Dispose();
            bootLease = null;
        }
    }

    public Snapshot View()
    {
        ProfileCatalog snapshot;
        Agent? agent;
        bool switching;
        lock (sync) { snapshot = catalog; agent = active; switching = changing; }
        var current = agent?.View() ?? new Snapshot("", new(Environment.MachineName), null,
            "已停用", "未启用服务器", false, false, [], [], "");
        if (switching) current = current with { Network = "FRP 登录或注册中", Connections = [], Assisting = [] };
        return current with
        {
            ActiveId = snapshot.ActiveId, Retention = snapshot.Retention,
            Frpc = new(snapshot.Frpc.Custom ?? components.Bundle, components.Bundle.Version,
                snapshot.Frpc.Custom != null, !switching && agent?.ClientRunning == true, rolledBack, snapshot.Frpc.Previous?.Hash),
            Profiles = snapshot.Profiles.OrderByDescending(p => p.Id == snapshot.ActiveId).Select(p => p.Summary).ToArray(),
            LogRevision = logs.Revision, LogError = logs.Error
        };
    }

    private static string[] Impact(Snapshot snapshot) =>
        [.. snapshot.Connections, .. snapshot.Assisting.Select(x => "help|" + x)];
    internal static string[] Affected(Snapshot snapshot) => Impact(snapshot).Order().ToArray();

    public async Task<Response> Execute(Command cmd)
    {
        if (cmd.Op == "cancel-probe")
        {
            lock (sync) if (testingId == cmd.ProbeId) testing?.Cancel();
            return new();
        }
        await commands.WaitAsync().ConfigureAwait(false);
        try
        {
            ProfileCatalog current;
            lock (sync) current = catalog;
            if (disposed || cmd.ExpectedActive.HasValue && cmd.ExpectedActive != current.ActiveId)
                return new(false, "当前服务器已变化，请重新操作。");
            var item = current.Find(cmd.ProfileId);
            if (cmd.ProfileId != Guid.Empty && item == null) return new(false, "未找到服务器。");
            switch (cmd.Op)
            {
                case "frpc-probe": return await ProbeComponent(current, cmd);
                case "frpc-apply": return await ApplyComponent(current, cmd);
                case "probe": return await Probe(item, cmd);
                case "save-profile": return await Edit(item, cmd);
                case "activate" when item != null:
                    if (item.Id == current.ActiveId) return new();
                    RequireProbe(item.Id, item.State.Server!, cmd.ProbeId);
                    return await Switch(item, cmd);
                case "deactivate" when item != null && item.Id == current.ActiveId:
                    return await Switch(null, cmd);
                case "cached" when item != null: return new() { Cached = item.Cached() };
                case "delete-profile" when item != null:
                    if (current.ActiveId == item.Id) return new(false, "请先停用服务器。");
                    await logs.Clear(item.Id);
                    lock (sync)
                    {
                        Save(catalog with { Profiles = catalog.Profiles.Where(p => p.Id != item.Id).ToArray() });
                        // Rotate the backup too, so it no longer contains a deleted profile.
                        Save(catalog);
                        RefreshUserArchive();
                    }
                    return new();
                case "logs" when item != null && cmd.Logs != null:
                    return new() { LogPage = await logs.Read(item, cmd.Logs) };
                case "clear-logs" when item != null: await logs.Clear(item.Id); return new();
                case "clear-all-logs": await logs.Clear(null); return new();
                case "retention":
                    if (cmd.Port is < 1 or > 99) return new(false, "日志保留天数须为 1 至 99。");
                    lock (sync) Save(catalog with { Retention = cmd.Port });
                    await logs.Retain(cmd.Port);
                    return new();
            }
            if (active == null || item == null || item.Id != current.ActiveId || cmd.Op == "settings")
                return new(false, "当前服务器已变化，请重新操作。");
            if (cmd.Op == "test") return await TestDesktop(cmd.Value);
            var reply = await active.Execute(cmd);
            if (reply.Ok && cmd.Op is "remove" or "readmit" or "replace" or "map")
            {
                var code = cmd.Op switch
                {
                    "remove" => EventCode.Removed, "readmit" => EventCode.Allowed,
                    "replace" => EventCode.Approved, _ => EventCode.PortChanged
                };
                logs.Record(item, code, peer: cmd.Value, value: cmd.Port);
            }
            else if (!reply.Ok && cmd.Op is "port" or "assign-port" or "map")
                logs.Record(item, EventCode.PortConflict, Severity.Error, cmd.Value, cmd.Port);
            return reply;
        }
        catch (Exception e)
        {
            return new(false, e is InvalidDataException or InvalidOperationException ? e.Message : "服务器操作失败，请检查配置和数据目录。");
        }
        finally { commands.Release(); }
    }

    private static ServerOptions Resolve(ServerProfile? item, ServerOptions? value)
    {
        var old = item?.State.Server;
        var server = value ?? old ?? throw new InvalidDataException("缺少服务器设置。");
        if (server.Token == "" && old != null)
        {
            if (server.Host != old.Host || server.Port != old.Port)
                throw new InvalidDataException("地址或端口已变更，请重新输入认证令牌。");
            server = server with { Token = old.Token };
        }
        server.Validate();
        return server;
    }
    internal static bool Same(ServerOptions a, ServerOptions b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);
    private async Task<Response> Probe(ServerProfile? item, Command cmd)
    {
        var server = Resolve(item, cmd.Server);
        var started = System.Diagnostics.Stopwatch.StartNew();
        using var cancel = new CancellationTokenSource();
        lock (sync) { testingId = cmd.ProbeId; testing = cancel; proof = null; }
        if (item != null) logs.Record(item, EventCode.Probing, Severity.Debug);
        try
        {
            var result = await ProbeSelected(server, cancel.Token);
            if (!result.Ok) result = result with { Port = (int)started.ElapsedMilliseconds };
            if (result.Ok) proof = (cmd.ProbeId, cmd.ProfileId, server, Environment.TickCount64);
            var code = result.Ok ? EventCode.Passed : result.Message switch
            {
                "已取消连接测试。" => EventCode.TestCancelled,
                "连接测试超时。" => EventCode.TestTimeout,
                "FRP 认证失败，请核对服务器令牌" => EventCode.TestAuth,
                "TLS 握手失败，请检查证书和协议。" => EventCode.TestTls,
                "FRP 服务器不可达，请核对地址、端口和网络" => EventCode.TestUnreachable,
                _ => EventCode.TestFailed
            };
            if (item != null) logs.Record(item, code, result.Ok || cancel.IsCancellationRequested ? Severity.Info : Severity.Warn, value: result.Port);
            return result;
        }
        finally { lock (sync) testing = null; }
    }
    private void RequireProbe(Guid id, ServerOptions server, Guid probe)
    {
        if (proof is not { } p || p.Id != probe || probe == Guid.Empty || p.Profile != id ||
            Environment.TickCount64 - p.At > 120000 || !Same(server, p.Server))
            throw new InvalidOperationException("请重新测试服务器连接。");
        proof = null;
    }

    private async Task<Response> Edit(ServerProfile? profile, Command cmd)
    {
        string alias = (cmd.Alias ?? "").Trim();
        if (alias.Length is < 1 or > 48 || alias.Any(char.IsControl) ||
            catalog.Profiles.Any(x => x.Id != cmd.ProfileId && x.MatchesAlias(alias)))
            return new(false, "请填写唯一的服务器名称，最多 48 个字符。");
        var server = Resolve(profile, cmd.Server);
        var settings = cmd.Settings ?? throw new InvalidDataException("缺少本机设置。");
        settings = settings with { Name = Values.Name(settings.Name) };
        DesktopPorts.ValidateStart(settings.Start, profile?.State.Settings.Start); Values.Port(settings.Target);
        bool changed = profile == null || !Same(server, profile.State.Server!);
        if (changed) RequireProbe(cmd.ProfileId, server, cmd.ProbeId);
        profile ??= ServerProfile.Create(alias, LocalState.Create());
        var old = profile.State;
        var updated = profile.Rename(alias);
        var next = old with { Settings = settings, Server = server };
        if (old.Server?.Namespace != server.Namespace) next = next with { Tickets = null };
        if (cmd.MakeOwner) next = Agent.WithOwner(next, profile.DeviceId);
        bool running = profile.Id == catalog.ActiveId;
        if (running && !changed && next.Registry.Owner == old.Registry.Owner)
        {
            if (settings != old.Settings)
            {
                if (old.Settings.Publish && (!settings.Publish || settings.Target != old.Settings.Target)) Confirm(cmd);
                var answer = await active!.Execute(cmd with { Op = "settings", Server = server, Settings = settings });
                if (!answer.Ok) return answer;
            }
            lock (sync) Save(catalog.Put(catalog.Find(profile.Id)!.Rename(alias)));
        }
        else
        {
            if (old.Registry.Find(profile.DeviceId) is { } me && settings.Name != me.Name && old.Registry.Owner == profile.DeviceId)
            {
                if (old.Registry.List.Any(x => x.Id != me.Id && string.Equals(x.Name, settings.Name, StringComparison.OrdinalIgnoreCase)))
                    return new(false, Agent.DuplicateName);
                next = next with { Registry = old.Registry with { Version = old.Registry.Version + 1,
                    Devices = old.Registry.List.Select(d => d.Id == me.Id ? d with { Name = settings.Name } : d).ToArray() } };
            }
            if (old.Registry.Find(profile.DeviceId) is { } member && old.Registry.Owner != profile.DeviceId)
                next = next with { PendingRename = settings.Name == member.Name ? null : settings.Name };
            updated = updated with { State = next };
            if (running) return await Switch(updated, cmd, old);
            lock (sync) Save(catalog.Put(updated));
        }
        logs.Record(updated, EventCode.Saved);
        return new() { ProfileId = profile.Id };
    }

    private void Confirm(Command cmd)
    {
        if (active != null && (cmd.ExpectedActive != catalog.ActiveId || !Affected(active.View()).SequenceEqual(cmd.Impact ?? [])))
            throw new InvalidOperationException("当前会话已变化，请重新确认。");
    }
    private async Task<Response> Switch(ServerProfile? target, Command cmd, LocalState? edited = null)
    {
        Confirm(cmd);
        var old = active;
        if (old != null) await old.DisposeAsync();
        ServerProfile? previous;
        lock (sync)
        {
            changing = true;
            previous = catalog.Find(catalog.ActiveId);
        }
        if (previous != null) logs.Record(previous, target == null ? EventCode.Disabled : EventCode.Switching);
        Agent? candidate = null;
        try
        {
            if (target != null)
            {
                // A controller may have accepted a registration while the user was
                // confirming an edit. Never overwrite the newer roster or tickets.
                if (edited != null && previous?.State != edited)
                    throw new InvalidOperationException("当前会话已变化，请重新确认。");
                candidate = await VerifiedAgent(target);
            }
            lock (sync)
            {
                Save((target == null ? catalog : catalog.Put(target)) with { ActiveId = target?.Id ?? Guid.Empty });
                active = candidate;
                changing = false;
            }
            candidate?.Start();
            if (target != null)
            {
                if (edited != null) logs.Record(target, EventCode.Saved);
                logs.Record(target, EventCode.Enabled);
            }
            return new() { ProfileId = target?.Id ?? Guid.Empty };
        }
        catch (Exception error)
        {
            if (candidate != null) await candidate.DisposeAsync();
            if (target != null) logs.Record(target, error.Message.StartsWith("主控登记入口") ? EventCode.OwnerUnavailable : EventCode.Disconnected, Severity.Error);
            lock (sync)
            {
                active = previous == null ? null : CreateAgent(previous);
                changing = false;
            }
            active?.Start();
            if (previous != null) logs.Record(previous, EventCode.Restored, Severity.Warn);
            throw;
        }
    }

    private async Task<Response> TestDesktop(string id)
    {
        var agent = Running;
        if (agent == null) return new(false, "未启用服务器");
        var answer = await agent.TestDesktop(id);
        if (!answer.Ok && catalog.Find(catalog.ActiveId) is { } item && agent == active)
            logs.Record(item, answer.Message switch
            {
                "远端端口已响应，但未确认是 RDP 服务。" => EventCode.NotRdp,
                "对端 RDP 未监听，请检查远程桌面设置和实际 RDP 端口。" => EventCode.RdpUnavailable,
                _ => EventCode.DesktopUnavailable
            }, Severity.Error, id);
        return answer;
    }
    public Task<UpdateStream> FetchUpdate(string id, UpdateQuery request, CancellationToken token) =>
        Running?.FetchUpdate(id, request, token) ?? throw new IOException("未启用服务器");
    public async ValueTask DisposeAsync()
    {
        lock (sync) testing?.Cancel();
        await commands.WaitAsync();
        try
        {
            if (disposed) return;
            disposed = true;
            if (active != null) await active.DisposeAsync();
            if (catalog.Find(catalog.ActiveId) is { } item) logs.Record(item, EventCode.Stopped);
            await logs.DisposeAsync();
            try { store.DiscardUpgrade(); }
            finally { pinned?.Dispose(); bootLease?.Dispose(); lease.Dispose(); }
        }
        finally { commands.Release(); }
    }
}
