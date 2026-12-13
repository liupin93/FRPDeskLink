using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
namespace DeskLink;

internal static class Frames
{
    internal static async Task<T> Read<T>(Stream stream, CancellationToken token)
    {
        byte[] header = new byte[4]; await stream.ReadExactlyAsync(header, token);
        int n = BinaryPrimitives.ReadInt32BigEndian(header);
        if (n is < 1 or > 262144) throw new InvalidDataException("消息长度无效。");
        byte[] data = new byte[n]; await stream.ReadExactlyAsync(data, token);
        return JsonSerializer.Deserialize<T>(data) ?? throw new InvalidDataException("消息无效。");
    }
    internal static async Task Write<T>(Stream stream, T value, CancellationToken token)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(value);
        if (data.Length > 262144) throw new InvalidDataException("消息过长。");
        byte[] header = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(header, data.Length);
        await stream.WriteAsync(header, token); await stream.WriteAsync(data, token); await stream.FlushAsync(token);
    }
}
internal sealed class Endpoint : IDisposable
{
    internal const int Capacity = 40;
    private readonly TcpListener listener;
    private readonly CancellationTokenSource stopping = new();
    private readonly SemaphoreSlim slots = new(Capacity, Capacity);
    internal int Port { get; }
    internal Endpoint(int port, Func<TcpClient, Task> handler, IPAddress? address = null)
    {
        if (address != null && !IPAddress.IsLoopback(address)) throw new InvalidDataException("仅允许本机回环入口。");
        listener = new(address ?? IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        _ = Accept(handler);
    }
    private async Task Accept(Func<TcpClient, Task> handler)
    {
        try
        {
            while (true)
            {
                await slots.WaitAsync(stopping.Token);
                TcpClient client = await listener.AcceptTcpClientAsync(stopping.Token);
                _ = Handle(client);
            }
        }
        catch (Exception) when (stopping.IsCancellationRequested) { }
        async Task Handle(TcpClient client)
        {
            try { using (client) await handler(client); } catch (Exception) { } finally { slots.Release(); }
        }
    }
    public void Dispose() { stopping.Cancel(); listener.Stop(); }
}
internal record Greeting(byte[] Nonce, byte[] Mac);
internal record SignedCall(byte[] Certificate, byte[] Signature, byte[] Mac, string Operation, Announcement? Body);
internal sealed class Link(TcpClient socket, SslStream tls) : IDisposable
{
    internal SslStream Stream => tls;
    public void Dispose() { socket.Dispose(); tls.Dispose(); }
}
internal sealed class Transport : IDisposable
{
    private readonly X509Certificate2 cert;
    internal string Id { get; }
    internal Transport(byte[] pfx)
    {
        cert = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);
        Id = Values.Id(cert);
    }
    private static byte[] Mac(byte[] key, byte[] data) => HMACSHA256.HashData(key, data);
    private static byte[] Challenge(byte[] nonce, string target) => [.. nonce, .. Encoding.ASCII.GetBytes(target)];
    private static byte[] Proof(byte[] challenge, string op, Announcement? body) => [.. challenge, .. JsonSerializer.SerializeToUtf8Bytes(new { op, body })];
    internal async Task<Link> Open(int port, string? expected, byte[] key, string op, Announcement? data, CancellationToken ct)
    {
        if (port == 0) throw new IOException("FRP 访问入口正在准备。");
        var client = new TcpClient(AddressFamily.InterNetwork);
        SslStream? ssl = null;
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, ct);
            string remote = "";
            ssl = new SslStream(client.GetStream(), false, (_, cert, _, _) =>
            {
                if (cert == null) return false;
                remote = Values.Id(cert); return expected == null || remote == expected;
            });
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "FRPDeskLink", EnabledSslProtocols = SslProtocols.Tls12 }, ct);
            var hello = await Frames.Read<Greeting>(ssl, ct);
            if (hello.Nonce.Length != 32) throw new AuthenticationException();
            var challenge = Challenge(hello.Nonce, remote);
            if (!CryptographicOperations.FixedTimeEquals(hello.Mac, Mac(key, challenge))) throw new AuthenticationException();
            byte[] proof = Proof(challenge, op, data);
            using var rsa = cert.GetRSAPrivateKey()!;
            var request = new SignedCall(cert.RawData, rsa.SignData(proof, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), Mac(key, proof), op, data);
            await Frames.Write(ssl, request, ct);
            return new(client, ssl);
        }
        catch { client.Dispose(); ssl?.Dispose(); throw; }
    }
    internal async Task Serve(TcpClient client, byte[] key, Func<string, SignedCall, SslStream, Task> process, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop); deadline.CancelAfter(6000);
        using var ssl = new SslStream(client.GetStream(), false);
        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert, EnabledSslProtocols = SslProtocols.Tls12 }, deadline.Token);
        byte[] nonce = RandomNumberGenerator.GetBytes(32), challenge = Challenge(nonce, Id);
        await Frames.Write(ssl, new Greeting(nonce, Mac(key, challenge)), deadline.Token);
        var req = await Frames.Read<SignedCall>(ssl, deadline.Token);
        byte[] proof = Proof(challenge, req.Operation, req.Body);
        if (!CryptographicOperations.FixedTimeEquals(req.Mac, Mac(key, proof))) throw new AuthenticationException();
        using var other = X509CertificateLoader.LoadCertificate(req.Certificate);
        using var rsa = other.GetRSAPublicKey();
        if (rsa == null || !rsa.VerifyData(proof, req.Signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) throw new AuthenticationException();
        await process(Values.Id(other), req, ssl);
    }
    internal static async Task Relay(Stream left, Stream right, CancellationToken stop)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var a = left.CopyToAsync(right, cancel.Token); var b = right.CopyToAsync(left, cancel.Token);
        await Task.WhenAny(a, b); cancel.Cancel();
        try { await Task.WhenAll(a, b); } catch (OperationCanceledException) { }
    }
    public void Dispose() => cert.Dispose();
}

