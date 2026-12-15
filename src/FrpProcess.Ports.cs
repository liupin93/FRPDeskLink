using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;

namespace DeskLink;

internal sealed partial class FrpProcess
{
    private readonly ConcurrentDictionary<int, Process> bindErrors = new();
    private static readonly HttpRequestOptionsKey<FrpProcess> Owner = new("frpc");
    private int failures, reloadFailures;
    private long retryAt;
    private volatile PortRecovery? recovery;
    internal PortRecovery? Recovery => recovery;
    internal Func<bool>? IsBusy { private get; set; }
    internal Action<PortRecovery?>? OnRecovery { private get; set; }

    // Test the race after verification and before the child reads the configuration.
    internal Action<int, IReadOnlyDictionary<string, int>>? BeforeApply { private get; set; }

    private int Pid
    {
        get
        {
            var child = process;
            try { return child is { HasExited: false } ? child.Id : -1; }
            catch (InvalidOperationException) { return -1; }
        }
    }

    private bool Owns(int port) => Pid is > 0 and var pid && TcpOwners.Read()?.GetValueOrDefault(port) == pid;

    private static async ValueTask<Stream> ConnectAdmin(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        if (!context.InitialRequestMessage.Options.TryGetValue(Owner, out var owner)) throw new IOException();
        var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            int port = context.DnsEndPoint.Port;
            await client.ConnectAsync(IPAddress.Loopback, port, ct);
            // Recheck after connect, before HttpClient sends the Authorization header.
            if (!owner.Owns(port)) throw new IOException();
            return new NetworkStream(client, ownsSocket: true);
        }
        catch { client.Dispose(); throw; }
    }

    private void RecordBindFailure(object sender, string line)
    {
        // Match local listen failures only. A failed dial or server-side proxy
        // registration (even on the same port number) cannot trigger a rebind.
        const string loopback = "listen tcp 127.0.0.1:";
        int start = line.IndexOf(loopback, StringComparison.OrdinalIgnoreCase);
        if (start < 0 || sender is not Process child) return;
        var suffix = line.AsSpan(start + loopback.Length);
        int colon = suffix.IndexOf(": bind:", StringComparison.OrdinalIgnoreCase);
        if (colon > 0 && int.TryParse(suffix[..colon], out int port) && port is > 0 and <= 65535)
            bindErrors[port] = child;
    }

    private bool Conflict(int port, PortProblem kind, Dictionary<int,int>? owners)
    {
        int owner = owners?.GetValueOrDefault(port) ?? 0;
        bool failed = bindErrors.TryRemove(port, out var child) && child == process;
        if (owner > 0 && owner == Pid) return false;
        if (owner <= 0 && !failed && recovery?.Port != port) return false;
        Recover(new(kind, port, owner > 0 ? TcpOwners.Name(port, owner) : null,
            recovery is { Deferred: true } pending && pending.Port == port));
        return true;
    }

    private Dictionary<string,int> PlanVisitors(HashSet<string> wanted, HashSet<int> reserved, Dictionary<int,int>? owners)
    {
        var result = new Dictionary<string,int>();
        var old = visitors;
        var blocked = new HashSet<int>(reserved);
        reserved.UnionWith(old.Values);
        if (owners != null) reserved.UnionWith(owners.Keys);
        reserved.Add(admin);
        foreach (string name in wanted.Order())
        {
            int port = old.GetValueOrDefault(name);
            if (port == 0 || blocked.Contains(port) || Conflict(port, PortProblem.Visitor, owners))
                port = DesktopPorts.Visitor(reserved);
            result.Add(name, port);
        }
        return result;
    }

    private void CheckVisitors(Dictionary<int,int>? owners)
    {
        if (owners == null) return;
        bool ready = true;
        int pid = Pid;
        foreach (int port in visitors.Values)
        {
            if (Conflict(port, PortProblem.Visitor, owners)) { Backoff(); return; }
            if (owners.GetValueOrDefault(port) != pid) ready = false;
        }
        if (ready && pid > 0 && owners.GetValueOrDefault(admin) == pid) ClearRecovery();
    }

    private bool Busy()
    {
        if (IsBusy?.Invoke() != true) return false;
        if (recovery != null) Recover(recovery with { Deferred = true });
        return true;
    }

    private void Backoff()
    {
        retryAt = Environment.TickCount64 + (250 << failures);
        failures = Math.Min(5, failures + 1);
    }

    private void Recover(PortRecovery problem)
    {
        if (problem == recovery) return;
        recovery = problem;
        OnRecovery?.Invoke(problem);
    }

    private void ClearRecovery()
    {
        retryAt = 0;
        failures = reloadFailures = 0;
        if (recovery == null) return;
        recovery = null;
        OnRecovery?.Invoke(null);
    }
}
