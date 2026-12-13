using System.IO.Pipes;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace DeskLink;

// The logged-in tray owns the Windows proxy. A pre-login worker owns the FRP
// tunnel. Pass only the public ZIP stream across this boundary, never a path,
// a proxy credential, or an instruction to install anything on the helper.
internal static class UpdateBridge
{
    private const string Suffix = ".UpdateSource";

    internal static async Task<UpdateStream> FromTray(AgentChannel channel, UpdateQuery query, CancellationToken token)
    {
        try { return await Open(channel, new(UpdateWire.Operation, Update: query), true, token).ConfigureAwait(false); }
        catch (TimeoutException)
        {
            // No interactive session yet. The worker can use its own Windows settings.
            return await UpdateFeed.Default.FetchForPeer(query, token).ConfigureAwait(false);
        }
    }

    internal static async Task<UpdateStream> Open(AgentChannel channel, Command command, bool toTray, CancellationToken token)
    {
        var pipe = new NamedPipeClientStream(".", channel.Name + (toTray ? Suffix : ""), PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(105));
            await pipe.ConnectAsync(toTray ? 450 : 1000, timeout.Token).ConfigureAwait(false);
            byte[] nonce = new byte[33];
            await pipe.ReadExactlyAsync(nonce, timeout.Token).ConfigureAwait(false);
            if (nonce[0] != (toTray ? 2 : 0)) throw new InvalidDataException();
            await channel.Send(pipe, command, nonce, timeout.Token).ConfigureAwait(false);
            return await UpdateWire.Receive(pipe, command.Update!, pipe.Dispose, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            pipe.Dispose();
            token.ThrowIfCancellationRequested();
            if (toTray && e is TimeoutException) throw;
            throw new HttpRequestException(null, e);
        }
    }

    internal static async Task Listen(AgentChannel channel, UpdateFetcher fetch, CancellationToken token)
    {
        var acl = new PipeSecurity();
        acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(BootProfile.User, PipeAccessRights.FullControl, AccessControlType.Allow));
        acl.AddAccessRule(new PipeAccessRule(BootProfile.LocalService, PipeAccessRights.ReadWrite |
            PipeAccessRights.Synchronize | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        var active = new List<Task>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                active.RemoveAll(t => t.IsCompleted);
                if (active.Count >= 2) { await Task.WhenAny(active).ConfigureAwait(false); continue; }
                var pipe = NamedPipeServerStreamAcl.Create(channel.Name + Suffix, PipeDirection.InOut, 4,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 8192, 81920, acl);
                try { await pipe.WaitForConnectionAsync(token).ConfigureAwait(false); }
                catch { pipe.Dispose(); throw; }
                active.Add(Serve(pipe));
            }
        }
        catch (Exception e) when (UpdateWire.Unavailable(e)) { }
        finally { await Task.WhenAll(active).ConfigureAwait(false); }

        async Task Serve(NamedPipeServerStream pipe)
        {
            using (pipe)
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                try
                {
                    timeout.CancelAfter(TimeSpan.FromSeconds(4));
                    var nonce = RandomNumberGenerator.GetBytes(33);
                    nonce[0] = 2;
                    await pipe.WriteAsync(nonce, timeout.Token).ConfigureAwait(false);
                    var command = await channel.Receive<Command>(pipe, nonce, timeout.Token).ConfigureAwait(false);
                    if (command is not { Op: UpdateWire.Operation, Update: { } query }) return;
                    timeout.CancelAfter(TimeSpan.FromMinutes(20));
                    await UpdateWire.Send(pipe, query, fetch, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception e) when (UpdateWire.Unavailable(e)) { }
            }
        }
    }
}
