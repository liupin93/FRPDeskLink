using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace DeskLink;

// Only user-facing desktop entries and STCP visitor bindings share this limit.
// Persisted ports, serverPort, local RDP and the private admin API remain TCP ports.
internal static class DesktopPorts
{
    internal const int Min = 7001, Max = 7999;
    internal const string Range = "桌面访问端口范围为 7001～7999。8000 及以上 STCP 访问端口已保留给 FRPLINK。";
    internal const string Exhausted = "可分配的桌面访问端口不足，请调整起始分配端口。";
    internal const string Start = "起始分配端口必须在 7001～7999 之间，请修改后再分配。";
    internal const string InternalExhausted = "内部通信端口不足。";
    internal static bool Allowed(int port) => port is >= Min and <= Max;
    internal static bool Legacy(int port) => port != 0 && !Allowed(port);
    internal static int Require(int port) => Allowed(port) ? port : throw new InvalidDataException(Range);
    internal static void ValidateStart(int start, int? previous = null)
    {
        if (!Allowed(start) && start != previous) throw new InvalidDataException(Start);
    }

    internal static int Allocate(int start, IEnumerable<int> used)
    {
        ValidateStart(start);
        var taken = used as HashSet<int> ?? used.ToHashSet();
        for (int port = start; port <= Max; port++) if (!taken.Contains(port)) return port;
        throw new InvalidDataException(Exhausted);
    }

    internal static int Visitor(HashSet<int> reserved)
    {
        // Rotate the first candidate to avoid lockstep starts by multiple clients.
        foreach (var (first, end) in new[] { (1024, 7000), (Min, Max + 1) })
        {
            int offset = Random.Shared.Next(end - first);
            for (int i = 0; i < end - first; i++)
            {
                int port = first + (offset + i) % (end - first);
                if (!reserved.Add(port)) continue;
                try
                {
                    using var probe = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
                    probe.Start();
                    return port;
                }
                catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied) { }
            }
        }
        throw new InvalidDataException(InternalExhausted);
    }
}

internal enum PortProblem { Admin, Visitor, Exhausted }
internal sealed record PortRecovery(PortProblem Kind, int Port, string? Occupant = null, bool Deferred = false);

// Query IPv4 listeners once for a whole set of visitors. An unavailable table or
// ambiguous row never identifies an owner and is not evidence of a conflict.
internal static class TcpOwners
{
    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order,
        int family, int tableClass, uint reserved);

    internal static Dictionary<int,int>? Read()
    {
        const int AF_INET = 2, TCP_TABLE_OWNER_PID_LISTENER = 3;
        int size = 0;
        for (int retry = 0; retry < 4; retry++)
        {
            var buffer = size == 0 ? IntPtr.Zero : Marshal.AllocHGlobal(size);
            try
            {
                uint result = GetExtendedTcpTable(buffer, ref size, false, AF_INET, TCP_TABLE_OWNER_PID_LISTENER, 0);
                if (result == 122) continue; // ERROR_INSUFFICIENT_BUFFER
                if (result != 0 || size < 4 || buffer == IntPtr.Zero) return null;
                var owners = new Dictionary<int,int>();
                int count = Marshal.ReadInt32(buffer);
                // MIB_TCPROW_OWNER_PID contains six DWORDs, ports in network order.
                if (count < 0 || count > (size - 4) / 24) return null;
                for (int i = 0; i < count; i++)
                {
                    var row = buffer + 4 + i * 24;
                    int addr = Marshal.ReadInt32(row, 4);
                    if (addr != 0 && addr != 0x0100007f) continue;
                    int port = (ushort)IPAddress.NetworkToHostOrder(Marshal.ReadInt16(row, 8));
                    int pid = Marshal.ReadInt32(row, 20);
                    if (!owners.TryAdd(port, pid) && owners[port] != pid) owners[port] = 0;
                }
                return owners;
            }
            finally { if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer); }
        }
        return null;
    }

    internal static string? Name(int port, int pid = 0)
    {
        if (pid == 0) pid = Read()?.GetValueOrDefault(port) ?? 0;
        if (pid <= 0) return null;
        try
        {
            using var owner = Process.GetProcessById(pid);
            string name = owner.ProcessName;
            if (owner.HasExited || Read()?.GetValueOrDefault(port) != pid || name.Length is 0 or > 100 || name.Any(char.IsControl))
                return null;
            return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { return null; }
    }
}
