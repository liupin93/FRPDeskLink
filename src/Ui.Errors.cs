using System.ComponentModel;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;

namespace DeskLink;

// Local failures carry a resource key until they reach the display thread.
// Existing agents and peers continue to use their original messages on the wire.
internal enum ClientError
{
    Integer, Reenter, PeerPrivate, DuplicateSetting, InvalidServerPort, TokenFileMissing,
    InvalidConfig, AccessDenied, FileMissing, FileBusy, DiskFull, FileIO, NetworkFailure,
    Timeout, Canceled, ProtectedData, InvalidData, ClipboardBusy
}

internal sealed class ClientException(ClientError code, params object[] arguments) : Exception(code.ToString())
{
    internal ClientError Code { get; } = code;
    internal object[] Arguments { get; } = arguments;
}

internal sealed class AgentReplyException(string message) : Exception(message);

internal sealed partial class Ui
{
    internal static string Error(Exception error)
    {
        if (error is ClientException local) return L(local.Code.ToString(), local.Arguments);
        if (KnownMessage(error.Message) is { } known) return known;
        if (error is AgentReplyException) return L("UnknownMessage");

        // Win32Exception exposes a native code. COM and file APIs wrap it in HRESULT.
        uint hr = (uint)error.HResult;
        int native = error is Win32Exception win ? win.NativeErrorCode :
            (hr & 0xffff0000) == 0x80070000 ? (int)(hr & 0xffff) : 0;
        ClientError? code = error switch
        {
            UnauthorizedAccessException or System.Security.SecurityException => ClientError.AccessDenied,
            FileNotFoundException or DirectoryNotFoundException => ClientError.FileMissing,
            TimeoutException or SocketException { SocketErrorCode: SocketError.TimedOut } => ClientError.Timeout,
            SocketException or System.Net.Http.HttpRequestException => ClientError.NetworkFailure,
            OperationCanceledException => ClientError.Canceled,
            CryptographicException => ClientError.ProtectedData,
            JsonException or InvalidDataException => ClientError.InvalidData,
            _ when hr == 0x800401D0 => ClientError.ClipboardBusy,
            _ when native == 5 => ClientError.AccessDenied,
            _ when native is 2 or 3 => ClientError.FileMissing,
            _ when native is 32 or 33 => ClientError.FileBusy,
            _ when native is 39 or 112 => ClientError.DiskFull,
            _ when native is 121 or 1460 => ClientError.Timeout,
            _ when native == 1223 => ClientError.Canceled,
            IOException => ClientError.FileIO,
            _ => null
        };
        if (code.HasValue) return L(code.Value.ToString());
        return L("UnexpectedError", native != 0 ? native.ToString() : $"0x{hr:X8}");
    }
}
