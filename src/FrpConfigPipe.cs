using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace DeskLink;

// frpc reads the config more than once (format detection, parse and hot reload).
// Give only the specific child the in-memory JSON. Never pass credentials as arguments.
internal sealed class FrpConfigPipe(string json) : IDisposable
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle handle, out uint processId);

    private readonly string name = "FRPDeskLink.Config." + Guid.NewGuid().ToString("N") + ".json";
    private readonly CancellationTokenSource stop = new();
    private NamedPipeServerStream? first;
    private string current = json;
    internal string Path => @"\\.\pipe\" + name;
    internal void Set(string config) => Volatile.Write(ref current, config);

    private NamedPipeServerStream Listen() => new(name, PipeDirection.Out, 2, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, 0, 65536);

    internal Process Start(Func<string, Process> launch)
    {
        first = Listen();
        var child = launch(Path);
        var server = first;
        first = null;
        var token = stop.Token;
        _ = Task.Run(() => Serve(server, child, token));
        return child;
    }

    private async Task Serve(NamedPipeServerStream server, Process child, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await server.WaitForConnectionAsync(token);
                // Bind the next instance before returning EOF to the previous read.
                using var connected = server;
                server = Listen();
                if (!GetNamedPipeClientProcessId(connected.SafePipeHandle, out uint pid) ||
                    pid != child.Id || child.HasExited) continue;
                byte[] bytes = Encoding.UTF8.GetBytes(Volatile.Read(ref current));
                try
                {
                    await connected.WriteAsync(bytes, token);
                    connected.WaitForPipeDrain();
                }
                catch (IOException) { /* The child closed this read. */ }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or IOException or InvalidOperationException or UnauthorizedAccessException) { }
        finally { server.Dispose(); }
    }

    public void Dispose()
    {
        first?.Dispose();
        stop.Cancel();
        stop.Dispose();
        Set("");
    }
}
