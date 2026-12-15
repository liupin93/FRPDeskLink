using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace DeskLink;

internal enum Severity : byte { Debug, Info, Warn, Error }
// Persisted numeric codes. Append new codes without reordering old ones.
internal enum EventCode : byte
{
    Enabled, Disabled, Saved, Probing, Passed, TestFailed, TestCancelled, Switching, Restored, Connecting, Connected,
    Disconnected, AuthFailed, SyncLost, Synced, PeerOnline, PeerOffline, PeerUnknown, Removed, Allowed, Registered,
    Approved, PortChanged, PortConfirmed, PortConflict, DesktopIn, DesktopOut, DesktopEnd, DesktopFailed,
    Helping, HelpEnd, HelpAborted, Requesting, RequestFailed, Stopped, ProcessExit, SyncRetry, Unreadable, ShareFailed, RdpUnavailable, DesktopTimeout, DesktopAuth, NotRdp, DesktopUnavailable,
    ConnectionError, OwnerUnavailable, TestTimeout, TestAuth, TestTls, TestUnreachable, RejoinPending, EntryRebuilt, ShareReady,
    ComponentChanged, ComponentRestored, ComponentRejected,
    AdminConflict, VisitorConflict, InternalExhausted, RecoveryDeferred, InternalRestored, RestrictedPort, DesktopExhausted
}

internal sealed record LogEntry(DateTimeOffset At, Severity Level, EventCode Code, uint Peer = 0, int Value = 0, int Repeats = 1)
{
    internal string SourceKey => Code switch
    {
        >= EventCode.SyncLost and <= EventCode.PeerUnknown or EventCode.SyncRetry => "SourceSync",
        >= EventCode.Removed and <= EventCode.PortConflict or EventCode.RejoinPending or EventCode.EntryRebuilt => "Devices",
        >= EventCode.DesktopIn and <= EventCode.DesktopFailed or >= EventCode.RdpUnavailable and <= EventCode.DesktopUnavailable or
            EventCode.ShareFailed or EventCode.ShareReady => "SourceDesktop",
        >= EventCode.Helping and <= EventCode.RequestFailed or >= EventCode.ComponentChanged and <= EventCode.ComponentRejected => "SourceUpdate",
        _ => "Server"
    };
}
internal record LogQuery(DateTime From, DateTime To, long Offset = -1);
internal record LogPage(LogEntry[] Entries, LogQuery? Next);

// The record format accepts only typed event codes and numbers, never console
// output, credentials, hostnames, user-supplied names or exception text.
internal sealed class LogService : IAsyncDisposable
{
    private const int Size = 52;
    private readonly string root;
    private readonly Channel<Action> queue = Channel.CreateUnbounded<Action>(new() { SingleReader = true });
    private readonly Task writer;
    private readonly Timer timer;
    private long revision;
    private int days;
    private DateTime cleaned;
    private readonly Dictionary<Guid, (LogEntry Last, long End)> repeated = new();
    internal long Revision => Interlocked.Read(ref revision);
    internal bool Error { get; private set; }

    internal LogService(string directory, int retention)
    {
        root = Path.Combine(directory, "Logs");
        days = retention;
        writer = Task.Run(WriteLoop);
        timer = new Timer(_ => queue.Writer.TryWrite(() =>
        {
            if (cleaned != DateTime.Today) Prune();
        }), null, TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }
    private async Task WriteLoop()
    {
        await foreach (var action in queue.Reader.ReadAllAsync())
        {
            try { action(); }
            catch (Exception) { Error = true; }
        }
    }
    private Task Order(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.Writer.TryWrite(() =>
        {
            try { action(); completion.SetResult(); }
            catch (Exception e) { Error = true; completion.SetException(e); }
        })) completion.SetException(new ObjectDisposedException(nameof(LogService)));
        return completion.Task;
    }
    private static void Regular(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("数据路径含有重解析点，请核对目录。");
    }
    private static string FileName(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log";
    private string Folder(Guid id) => Path.Combine(root, id.ToString("N"));
    private static void Remove(string folder, Guid? which, DateTime before)
    {
        if (!Directory.Exists(folder)) return;
        Regular(folder);
        foreach (var dir in Directory.EnumerateDirectories(folder))
        {
            if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out var id) || which.HasValue && id != which) continue;
            Regular(dir);
            foreach (var file in Directory.EnumerateFiles(dir, "*.log"))
            {
                if (!DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) || day >= before) continue;
                Regular(file);
                File.Delete(file);
            }
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
    }
    internal static void RemoveAll(string directory)
    {
        string path = Path.Combine(directory, "Logs");
        Remove(path, null, DateTime.MaxValue);
        if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
    }
    private void Prune()
    {
        Remove(root, null, DateTime.Today.AddDays(1 - days));
        cleaned = DateTime.Today;
        Interlocked.Increment(ref revision);
    }
    internal Task Retain(int value)
    {
        if (value is < 1 or > 99) throw new InvalidDataException("日志保留天数须为 1 至 99。");
        return Order(() => { days = value; cleaned = default; Prune(); });
    }
    internal Task Clear(Guid? id) => Order(() =>
    {
        Remove(root, id, DateTime.MaxValue);
        if (id.HasValue) repeated.Remove(id.Value); else repeated.Clear();
        Interlocked.Increment(ref revision);
    });

    internal void Record(ServerProfile p, EventCode code, Severity level = Severity.Info, string? peer = null, int value = 0)
    {
        uint shortId = peer is { Length: >= 8 } && uint.TryParse(peer.AsSpan(0,8), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint prefix) ? prefix : 0;
        var row = new LogEntry(DateTimeOffset.Now, level, code, shortId, value);
        queue.Writer.TryWrite(() => Append(p, row));
    }

    private void Append(ServerProfile profile, LogEntry row)
    {
        if (row.At.Date < DateTime.Today.AddDays(1 - days)) return;
        if (cleaned != DateTime.Today) Prune();
        string dir = Folder(profile.Id);
        Regular(root);
        Directory.CreateDirectory(dir);
        Regular(dir);
        string file = Path.Combine(dir, FileName(row.At.Date));
        if (File.Exists(file)) Regular(file);
        using var stream = new FileStream(file, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read);
        long position = stream.Length - stream.Length % Size;
        // Only coalesce adjacent identical failures. Keep the first failure time
        // and use a new nonce for every replacement, including repeated errors.
        if (row.Level >= Severity.Warn && repeated.TryGetValue(profile.Id, out var prior) &&
            prior.End == position && prior.Last.At.Date == row.At.Date &&
            prior.Last.Code == row.Code && prior.Last.Level == row.Level && prior.Last.Peer == row.Peer && prior.Last.Value == row.Value)
        {
            position -= Size;
            row = prior.Last with { Repeats = prior.Last.Repeats + 1 };
        }
        Span<byte> payload = stackalloc byte[24];
        BinaryPrimitives.WriteInt64LittleEndian(payload, row.At.ToUnixTimeMilliseconds());
        payload[8] = (byte)row.Level; payload[9] = (byte)row.Code;
        BinaryPrimitives.WriteInt16LittleEndian(payload[10..], (short)row.At.Offset.TotalMinutes);
        BinaryPrimitives.WriteUInt32LittleEndian(payload[12..], row.Peer);
        BinaryPrimitives.WriteInt32LittleEndian(payload[16..], row.Value);
        BinaryPrimitives.WriteInt32LittleEndian(payload[20..], row.Repeats);
        Span<byte> packet = stackalloc byte[Size];
        RandomNumberGenerator.Fill(packet[..12]);
        using var aes = new AesGcm(profile.LogKey, 16);
        aes.Encrypt(packet[..12], payload, packet[28..], packet[12..28], profile.Id.ToByteArray());
        stream.Position = position;
        stream.Write(packet);
        if (row.Level >= Severity.Warn) repeated[profile.Id] = (row, position + Size);
        else repeated.Remove(profile.Id);
        Interlocked.Increment(ref revision);
    }

    internal async Task<LogPage> Read(ServerProfile p, LogQuery query)
    {
        LogPage? result = null;
        await Order(() => result = ReadPage(p, query));
        return result!;
    }
    private LogPage ReadPage(ServerProfile p, LogQuery query)
    {
        DateTime first = DateTime.Today.AddDays(1 - days);
        if (query.From.Date > first) first = query.From.Date;
        DateTime day = query.To.Date > DateTime.Today ? DateTime.Today : query.To.Date;
        string dir = Folder(p.Id);
        if (!Directory.Exists(dir)) return new([], null);
        Regular(root); Regular(dir);
        using var aes = new AesGcm(p.LogKey, 16);
        List<LogEntry> entries = [];
        Span<byte> packet = stackalloc byte[Size], payload = stackalloc byte[24];
        long offset = query.Offset;
        var aad = p.Id.ToByteArray();
        for (; day >= first; day = day.AddDays(-1), offset = -1)
        {
            string path = Path.Combine(dir, FileName(day));
            if (!File.Exists(path)) continue;
            Regular(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long end = offset < 0 ? file.Length : Math.Min(file.Length, offset);
            for (long n = end / Size; n > 0; n--)
            {
                if (entries.Count == 160) return new(entries.ToArray(), new(first, day, n * Size));
                file.Position = (n - 1) * Size;
                file.ReadExactly(packet);
                try
                {
                    aes.Decrypt(packet[..12], packet[28..], packet[12..28], payload, aad);
                    var time = DateTimeOffset.FromUnixTimeMilliseconds(BinaryPrimitives.ReadInt64LittleEndian(payload))
                        .ToOffset(TimeSpan.FromMinutes(BinaryPrimitives.ReadInt16LittleEndian(payload[10..])));
                    if (time.Date != day) throw new CryptographicException();
                    entries.Add(new(time, (Severity)payload[8], (EventCode)payload[9],
                        BinaryPrimitives.ReadUInt32LittleEndian(payload[12..]), BinaryPrimitives.ReadInt32LittleEndian(payload[16..]),
                        BinaryPrimitives.ReadInt32LittleEndian(payload[20..])));
                }
                catch (CryptographicException) { entries.Add(new(new DateTimeOffset(day), Severity.Warn, EventCode.Unreadable)); }
            }
        }
        return new(entries.ToArray(), null);
    }
    public async ValueTask DisposeAsync()
    {
        await timer.DisposeAsync();
        queue.Writer.TryComplete();
        await writer;
    }
}
