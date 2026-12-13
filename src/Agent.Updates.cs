using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;

namespace DeskLink;

internal record UpdateQuery(string? Blob = null, long Offset = 0, string? Kind = null);
internal record UpdateHeader(Version Version, string Blob, long? Size, long Offset = 0, byte[]? Catalog = null);
internal delegate Task<UpdateStream> UpdateFetcher(UpdateQuery request, CancellationToken token);

internal static class UpdateWire
{
    internal const string Operation = "update-v1", Components = "update-v2";
    internal static string Method(UpdateQuery query) => query.Kind == null ? Operation : Components;

    internal static void Validate(UpdateQuery request)
    {
        if (request.Kind != null && (request.Blob == null ? request.Kind != "catalog" :
            request.Kind is not ("client" or "runtime" or "frpc" or "full"))) throw new InvalidDataException();
        if (request.Blob == null ? request.Offset != 0 : request.Blob.Length != 40 ||
            !request.Blob.All(Uri.IsHexDigit) || request.Offset is < 0 or >= UpdateFeed.MaxArchive)
            throw new InvalidDataException();
    }

    internal static async Task<UpdateStream> Receive(Stream link, UpdateQuery request, Action close, CancellationToken token)
    {
        var reply = await Frames.Read<UpdateHeader>(link, token).ConfigureAwait(false);
        if (reply.Version is not { Major: <= 65535, Minor: <= 65535, Build: >= 0 and <= 65535, Revision: -1 }
            || reply.Blob is not { Length: 40 } || !reply.Blob.All(Uri.IsHexDigit)
            || reply.Size is <= 0 or > UpdateFeed.MaxArchive || reply.Offset != 0 && reply.Offset != request.Offset
            || request.Blob != null && (reply.Blob != request.Blob || reply.Size == null || reply.Size <= reply.Offset))
            throw new InvalidDataException();
        if (request.Kind == "catalog")
        {
            if (reply.Catalog is not { Length: > 0 and <= 16384 } data) throw new InvalidDataException();
            var index = ReleaseIndex.Read(data);
            if (index.Version != reply.Version || index.Client.Blob != reply.Blob || index.Client.Size != reply.Size)
                throw new InvalidDataException();
        }
        return new(reply, request.Blob == null ? Stream.Null : link, close);
    }

    internal static async Task Send(Stream link, UpdateQuery request, UpdateFetcher fetch, CancellationToken token)
    {
        Validate(request);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(20));
        // No further input is expected. Watch for a caller closing the stream even
        // while the HTTP server is stalled, and propagate cancellation across IPC.
        var disconnect = WatchDisconnect(link, deadline);
        try
        {
            using var opened = await fetch(request, deadline.Token).ConfigureAwait(false);
            await Frames.Write(link, opened.Info, deadline.Token).ConfigureAwait(false);
            if (request.Blob != null)
                await opened.CopyTo(link, null, deadline.Token).ConfigureAwait(false);
            if (link is System.IO.Pipes.PipeStream)
                await disconnect.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        }
        finally
        {
            deadline.Cancel();
            await disconnect.ConfigureAwait(false);
        }
    }

    private static async Task WatchDisconnect(Stream link, CancellationTokenSource lifetime)
    {
        try { await link.ReadAsync(new byte[1], lifetime.Token).ConfigureAwait(false); }
        catch (Exception e) when (Unavailable(e)) { }
        lifetime.Cancel();
    }

    internal static bool Unavailable(Exception e) => e is HttpRequestException or IOException or SocketException
        or AuthenticationException or CryptographicException or InvalidDataException or InvalidOperationException
        or OperationCanceledException or JsonException or TimeoutException or UnauthorizedAccessException;
}

internal sealed partial class Agent
{
    private readonly UpdateFetcher fetchUpdate;
    private readonly Dictionary<string, bool> helping = [];

    private async Task AssistUpdate(string id, ServerOptions server, Stream link, string method)
    {
        CancellationTokenSource session;
        lock (gate)
        {
            if (state.Server != server || id == Id || state.Registry.Find(Id)?.Port is not > 0 ||
                state.Registry.Find(id)?.Port is not > 0 || helping.Count >= 2 || helping.ContainsKey(id)) return;
            session = Session(id);
            helping.Add(id, false);
        }
        bool transferring = false, completed = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var request = await Frames.Read<UpdateQuery>(link, timeout.Token).ConfigureAwait(false);
            if (UpdateWire.Method(request) != method) return;
            if (request.Blob != null)
            {
                lock (gate) helping[id] = true;
                transferring = true;
                Record(EventCode.Helping, peer: id);
            }
            await UpdateWire.Send(link, request, fetchUpdate, session.Token).ConfigureAwait(false);
            completed = true;
        }
        finally
        {
            if (transferring) Record(completed ? EventCode.HelpEnd : EventCode.HelpAborted, completed ? Severity.Info : Severity.Warn, id);
            lock (gate) helping.Remove(id);
            End(id, session);
        }
    }

    public async Task<UpdateStream> FetchUpdate(string id, UpdateQuery request, CancellationToken token)
    {
        UpdateWire.Validate(request);
        if (request.Blob != null) Record(EventCode.Requesting, peer: id);
        CancellationTokenSource session;
        lock (gate)
        {
            if (id == Id || state.Registry.Find(Id)?.Port is not > 0 || state.Registry.Find(id)?.Port is not > 0 ||
                state.Registry.Blocked(Id) || state.Registry.Blocked(id)) throw new HttpRequestException();
            session = Session(id);
        }
        Link? link = null;
        CancellationTokenRegistration revoked = default;
        void Close()
        {
            revoked.Dispose();
            try { link?.Dispose(); }
            finally { End(id, session); }
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, session.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            link = await Open(FrpProcess.Node(id), id, UpdateWire.Method(request), null, timeout.Token).ConfigureAwait(false);
            revoked = session.Token.Register(link.Dispose);
            await Frames.Write(link.Stream, request, timeout.Token).ConfigureAwait(false);
            timeout.CancelAfter(TimeSpan.FromSeconds(100));
            return await UpdateWire.Receive(link.Stream, request, Close, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (UpdateWire.Unavailable(e))
        {
            if (request.Blob != null) Record(EventCode.RequestFailed, Severity.Warn, id);
            Close();
            token.ThrowIfCancellationRequested();
            throw new HttpRequestException(null, e);
        }
    }
}
