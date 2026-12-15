using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Security.Principal;

namespace DeskLink;

internal sealed class FrpCheckException(string message) : Exception(message);
// Extract only two known files to private, fixed names. Nothing runs before consent.
internal sealed class FrpImport : IDisposable
{
    private const long MaxExe = 128L << 20;
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("DeskLink-FRP-");
    internal string Client => Path.Combine(scratch.FullName, "frpc.exe");
    private string Server => Path.Combine(scratch.FullName, "frps.exe");
    internal string ClientHash { get; private set; } = "";
    internal string ServerHash { get; private set; } = "";
    private FileStream? clientLock, serverLock;

    internal static FrpImport Open(string path, string? companion)
    {
        var pair = new FrpImport();
        try
        {
            if (companion == null) pair.Unpack(path);
            else
            {
                Copy(path, pair.Client);
                Copy(companion, pair.Server);
            }
            pair.clientLock = File.OpenRead(pair.Client);
            pair.serverLock = File.OpenRead(pair.Server);
            pair.ClientHash = Inspect(pair.clientLock);
            pair.ServerHash = Inspect(pair.serverLock);
            if (pair.ClientHash == pair.ServerHash) throw new InvalidDataException();
            return pair;
        }
        catch { pair.Dispose(); throw; }
    }

    private static string Inspect(FileStream stream)
    {
        using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
        var headers = pe.PEHeaders;
        if (headers.CoffHeader.Machine != Machine.Amd64 || headers.PEHeader?.Magic != PEMagic.PE32Plus ||
            headers.IsDll || headers.CorHeader != null) throw new InvalidDataException();
        stream.Position = 0;
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void Copy(string path, string target)
    {
        ComponentFiles.Regular(path);
        using var input = File.OpenRead(path);
        if (input.Length is <= 0 or > MaxExe) throw new InvalidDataException();
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        input.CopyTo(output);
    }

    private void Unpack(string path)
    {
        ComponentFiles.Regular(path);
        using var input = File.OpenRead(path);
        if (input.Length is <= 0 or > 268435456) throw new InvalidDataException();
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        if (zip.Entries.Count > 256) throw new InvalidDataException();
        string? prefix = null;
        foreach (var entry in zip.Entries)
        {
            var name = entry.FullName.Replace('\\', '/');
            var parts = name.Split('/');
            if (name.StartsWith('/') || name.Contains(':') || parts.Any(p => p is "." or "..") ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000) throw new InvalidDataException();
            var file = parts[^1].ToLowerInvariant();
            if (file is not ("frpc.exe" or "frps.exe")) continue;
            if (parts.Length > 2 || entry.Length is <= 0 or > MaxExe) throw new InvalidDataException();
            string folder = name[..^file.Length];
            prefix ??= folder;
            if (prefix != folder) throw new InvalidDataException();
            using var data = entry.Open();
            using var output = new FileStream(file == "frpc.exe" ? Client : Server, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            byte[] buffer = new byte[81920];
            int read;
            while ((read = data.Read(buffer)) != 0)
            {
                if (output.Length + read > entry.Length) throw new InvalidDataException();
                output.Write(buffer, 0, read);
            }
            if (output.Length != entry.Length) throw new InvalidDataException();
        }
        if (!File.Exists(Client) || !File.Exists(Server)) throw new InvalidDataException();
    }

    private static Process Launch(ChildJob job, string path, params string[] args)
    {
        var info = new ProcessStartInfo(path)
        {
            UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(path)!,
            CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        var process = Process.Start(info) ?? throw new IOException();
        try { job.Attach(process); return process; }
        catch { if (!process.HasExited) process.Kill(); process.Dispose(); throw; }
    }

    internal static async Task<Version> ReadVersion(string path)
    {
        using var job = new ChildJob();
        using var process = Launch(job, path, "-v");
        using var limit = new CancellationTokenSource(5000);
        _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null, limit.Token);
        char[] chars = new char[80];
        int length = await process.StandardOutput.ReadBlockAsync(chars.AsMemory(), limit.Token);
        await process.WaitForExitAsync(limit.Token);
        string text = new string(chars, 0, length).Trim();
        if (length == chars.Length || process.ExitCode != 0 || !Version.TryParse(text, out var value) ||
            value.Build < 0 || value.Revision >= 0 || value.ToString() != text) throw new InvalidDataException();
        return value;
    }

    internal async Task<FrpcFile> Check(Version selected)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new FrpCheckException(Ui.L("FrpNonAdmin"));
        Version version = await ReadVersion(Client);
        if (version != await ReadVersion(Server)) throw new FrpCheckException(Ui.L("FrpMismatch"));
        if (version <= selected) throw new FrpCheckException(Ui.L("FrpOlder", selected));
        await TestTunnel();
        return new(version, ClientHash);
    }

    internal async Task TestTunnel()
    {
        using var deadline = new CancellationTokenSource(20000);
        var ct = deadline.Token;
        using var job = new ChildJob();
        using var echo = new TcpListener(IPAddress.Loopback, 0);
        echo.Start();
        int target = ((IPEndPoint)echo.LocalEndpoint).Port;
        int port;
        using (var reservation = new TcpListener(IPAddress.Loopback, 0))
        {
            reservation.Start();
            port = ((IPEndPoint)reservation.LocalEndpoint).Port;
        }
        var options = new ServerOptions("127.0.0.1", port, Convert.ToHexString(RandomNumberGenerator.GetBytes(32)));
        // Only this disposable loopback server uses a one-time test nonce.
        // User server settings always go through the frpc configuration pipe.
        using var server = Launch(job, Server, "--bind-addr", options.Host, "--proxy-bind-addr", options.Host,
            "--bind-port", port.ToString(), "--token", options.Token, "--log-level", "error");
        _ = server.StandardOutput.BaseStream.CopyToAsync(Stream.Null, ct);
        _ = server.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
        // Wait for the listener before starting the one-shot login probe.
        while (true)
        {
            if (server.HasExited) throw new InvalidDataException();
            using var ping = new TcpClient();
            try { await ping.ConnectAsync(IPAddress.Loopback, port, ct); break; }
            catch (SocketException) { await Task.Delay(100, ct); }
        }
        var login = await FrpProcess.Probe(scratch.FullName, Client, options, ct);
        if (!login.Ok) throw new FrpCheckException(Ui.L("FrpLocalFailed") + " " + Ui.Message(login.Message));
        using var host = new FrpProcess(scratch.FullName, Client);
        using var visitor = new FrpProcess(scratch.FullName, Client);
        string a = Guid.NewGuid().ToString("N"), b = Guid.NewGuid().ToString("N");
        var roster = new Registry(a, Devices: [new(a, "test-a", 7001), new(b, "test-b", 7002)]);
        var state = new LocalState([], new("test-a"), options, roster, new());
        async Task WaitFor(FrpProcess frp, LocalState s, string id)
        {
            do
            {
                if (server.HasExited) throw new InvalidDataException();
                await frp.Update(s, id, target, target, ct);
                if (frp.Online && (!s.Settings.Publish || frp.Published)) return;
                try { await Task.Delay(200, ct); }
                catch (OperationCanceledException) { throw new FrpCheckException(Ui.L("FrpLocalFailed") + " " + Ui.Message(frp.Status)); }
            } while (true);
        }
        await WaitFor(host, state, a);
        // Exercise the same named-pipe reload and status interface used by the live agent.
        await WaitFor(host, state with { Settings = new("test-a", Publish: true) }, a);
        await WaitFor(visitor, state with { Settings = new("test-b") }, b);
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, visitor.Visitor(FrpProcess.Node(a, true)), ct);
        byte[] request = RandomNumberGenerator.GetBytes(32), response = RandomNumberGenerator.GetBytes(32), buffer = new byte[32];
        await client.GetStream().WriteAsync(request, ct);
        using var endpoint = await echo.AcceptTcpClientAsync(ct);
        await endpoint.GetStream().ReadExactlyAsync(buffer, ct);
        if (!request.SequenceEqual(buffer)) throw new InvalidDataException();
        await endpoint.GetStream().WriteAsync(response, ct);
        await client.GetStream().ReadExactlyAsync(buffer, ct);
        if (!response.SequenceEqual(buffer)) throw new InvalidDataException();
        if (!server.HasExited) server.Kill();
        await server.WaitForExitAsync(ct);
    }

    public void Dispose()
    {
        clientLock?.Dispose();
        serverLock?.Dispose();
        foreach (var path in new[] { Client, Server })
            for (int retry = 0; retry < 10; retry++)
                try { File.Delete(path); break; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(30); }
        try { scratch.Delete(false); } catch (IOException) { }
    }
}
