using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;

namespace DeskLink;

// One request per local connection. Bind both encrypted frames to a fresh
// challenge so stale commands cannot be replayed against a later connection.
internal sealed class AgentChannel(byte[] key)
{
    private static readonly JsonSerializerOptions Options = new() { IgnoreReadOnlyProperties = true };
    internal string Name { get; } = "FRPDeskLink.Agent." + Convert.ToHexString(SHA256.HashData(key));
    private sealed record Packet(byte[] Nonce, byte[] Data, byte[] Tag);

    internal async Task Send<T>(Stream pipe, T value, byte[] challenge, CancellationToken ct)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value, Options);
        var packet = new Packet(RandomNumberGenerator.GetBytes(12), new byte[data.Length], new byte[16]);
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(packet.Nonce, data, packet.Data, packet.Tag, challenge);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
        await Frames.Write(pipe, packet, ct);
    }
    internal async Task<T> Receive<T>(Stream pipe, byte[] challenge, CancellationToken ct)
    {
        var packet = await Frames.Read<Packet>(pipe, ct);
        var data = new byte[packet.Data.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(packet.Nonce, packet.Data, packet.Tag, data, challenge);
            return JsonSerializer.Deserialize<T>(data) ?? throw new InvalidDataException("后台响应无效。");
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}

internal sealed class BackgroundAgent(BootProfile profile, string exe, SecurityIdentifier owner)
{
    private readonly AgentChannel channel = new(profile.ReadKey());

    private readonly PipeSecurity acl = CreateAccess(owner);
    private static PipeSecurity CreateAccess(SecurityIdentifier owner)
    {
        var acl = new PipeSecurity();
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(BootProfile.User, PipeAccessRights.FullControl, AccessControlType.Allow));
        if (owner != BootProfile.User)
            acl.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize |
                PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        return acl;
    }

    internal async Task Run(Action? started = null)
    {
        if (!profile.Enabled || !profile.Exists) throw new InvalidDataException("未启用开机任务或缺少设备数据。");
        using var stop = new CancellationTokenSource();
        await using var agent = new ProfileManager(profile.Root, exe, background: true,
            componentRoot: BootProfile.User == BootProfile.LocalService ? BootTask.DirectoryFor(owner) : null,
            fetcher: (query, ct) => UpdateBridge.FromTray(channel, query, ct));
        profile.UpgradeKey();
        profile.SetStopped(false);
        var pending = new List<Task>();
        try
        {
            while (!stop.IsCancellationRequested)
            {
                pending.RemoveAll(t => t.IsCompleted);
                if (pending.Count >= 12) { await Task.WhenAny(pending); continue; }
                var pipe = NamedPipeServerStreamAcl.Create(channel.Name, PipeDirection.InOut, 16, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 8192, 8192, acl);
                try
                {
                    started?.Invoke();
                    started = null;
                    await pipe.WaitForConnectionAsync(stop.Token);
                }
                catch { pipe.Dispose(); throw; }
                pending.Add(Serve(pipe, agent, stop));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { stop.Cancel(); await Task.WhenAll(pending); }
    }

    private async Task Serve(NamedPipeServerStream pipe, ProfileManager agent, CancellationTokenSource stop)
    {
        using (pipe)
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token))
        {
            bool quit = false;
            try
            {
                timeout.CancelAfter(4000);
                var nonce = RandomNumberGenerator.GetBytes(33);
                nonce[0] = 0;
                await pipe.WriteAsync(nonce, timeout.Token);
                var command = await channel.Receive<Command>(pipe, nonce, timeout.Token);
                if (command is { Op: UpdateWire.Operation, Update: { } query })
                {
                    if (command.ProfileId == Guid.Empty || agent.View().ActiveId != command.ProfileId) return;
                    timeout.CancelAfter(TimeSpan.FromMinutes(20));
                    await UpdateWire.Send(pipe, query, (q, ct) => agent.FetchUpdate(command.Value, q, ct), timeout.Token);
                    return;
                }
                timeout.CancelAfter(30000);
                Response result;
                if (command.Op == "quit")
                {
                    profile.SetStopped(true);
                    quit = true;
                    result = new();
                }
                else if (command.Op == "view") result = new();
                else result = await agent.Execute(command);
                nonce[0] = 1;
                await channel.Send(pipe, result.LogPage != null || result.Cached != null ? result : result with { Snapshot = agent.View() }, nonce, timeout.Token);
                // Wait for the client to consume the reply before closing a Windows pipe.
                _ = await pipe.ReadAsync(new byte[1], timeout.Token);
            }
            catch (Exception e) when (UpdateWire.Unavailable(e) || e is ArgumentException) { }
            finally { if (quit) stop.Cancel(); }
        }
    }
}

internal sealed class BackgroundClient(BootProfile profile) : IAgent
{
    private readonly AgentChannel channel = new(profile.ReadKey());
    private Snapshot? latest;
    private int polling;
    public string Id => View().Id;
    public Snapshot View() => Volatile.Read(ref latest) ?? throw new IOException("开机连接进程尚未响应。");
    internal async Task<Response> Call(Command command, int timeoutMs = 30000)
    {
        using var timer = new CancellationTokenSource(timeoutMs);
        using var pipe = new NamedPipeClientStream(".", channel.Name, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(Math.Min(800, timeoutMs), timer.Token).ConfigureAwait(false);
        byte[] nonce = new byte[33];
        await pipe.ReadExactlyAsync(nonce, timer.Token).ConfigureAwait(false);
        if (nonce[0] != 0) throw new InvalidDataException("后台握手失败。");
        await channel.Send(pipe, command, nonce, timer.Token).ConfigureAwait(false);
        nonce[0] = 1;
        var reply = await channel.Receive<Response>(pipe, nonce, timer.Token).ConfigureAwait(false);
        if (reply.Snapshot != null) Volatile.Write(ref latest, reply.Snapshot);
        return reply;
    }
    internal async Task Poll()
    {
        if (Interlocked.Exchange(ref polling, 1) != 0) return;
        try { await Call(new("view"), 2200); }
        catch (Exception)
        {
            var previous = View();
            Volatile.Write(ref latest, previous with
            {
                Network = "后台连接中断", Directory = "未收到后台响应，请重新打开程序", Assisting = [],
                Frpc = null,
                Devices = previous.Devices.Select(d => d with { Live = false, Status = "状态未知", Desktop = "发布状态未知", Usage = DesktopUsage.None }).ToArray()
            });
        }
        finally { Interlocked.Exchange(ref polling, 0); }
    }

    public Task<Response> Execute(Command command) => Call(command);
    public Task<UpdateStream> FetchUpdate(string id, UpdateQuery request, CancellationToken token) =>
        UpdateBridge.Open(channel, new(UpdateWire.Operation, id, Update: request, ProfileId: View().ActiveId), false, token);
    internal Task ServeUpdates(UpdateFetcher fetcher, CancellationToken token) => UpdateBridge.Listen(channel, fetcher, token);
    public async ValueTask DisposeAsync()
    {
        await Call(new("quit"), 5000);
        for (int i = 0; i < 100; ++i)
        {
            try { using var held = profile.Lock(); return; }
            catch (IOException) { await Task.Delay(100); }
        }
        throw new IOException("等待后台停止超时，设备数据已保留。");
    }
}
