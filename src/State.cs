global using System;
global using System.Collections.Generic;
global using System.IO;
global using System.Linq;
global using System.Threading;
global using System.Threading.Tasks;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace DeskLink;

internal record ServerOptions(string Host, int Port, string Token, string Protocol = "tcp", bool Tls = true,
    string TlsName = "", bool TcpMux = true, bool DisableCustomTlsFirstByte = true, string[]? Scopes = null, int[]? LegacyPorts = null)
{
    internal string GroupKey => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Token), "FRPDeskLink/STCP/v1"u8.ToArray()));
    internal string Namespace => "fdl-" + Convert.ToHexString(SHA256.HashData(Convert.FromHexString(GroupKey)))[..20].ToLowerInvariant();
    internal void Validate()
    {
        if (Uri.CheckHostName(Host) == UriHostNameType.Unknown || Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(Token) ||
            Token.Contains("{{") || Protocol is not ("tcp" or "kcp" or "quic" or "websocket" or "wss") ||
            Scopes?.Any(x => x is not ("HeartBeats" or "NewWorkConns")) == true)
            throw new InvalidDataException("请检查服务器地址、端口、传输协议和认证令牌。");
    }
}
internal record Device(string Id, string Name, int Port, long PortRevision = 0, string? OriginalId = null);
internal record Registry(string Owner = "", long Epoch = 0, long Version = 0, Device[]? Devices = null, string[]? Removed = null, bool ManuallyCreated = false)
{
    internal Device[] List => Devices ?? [];
    internal bool Blocked(string id) => Removed?.Contains(id) == true;
    internal Device? Find(string id) => Array.Find(List, x => x.Id == id);
}
internal record Settings(string Name, int Start = 7001, int Target = 3389, bool Publish = false);
internal record LocalState(byte[] Identity, Settings Settings, ServerOptions? Server, Registry Registry, Dictionary<string, int> Mappings, Dictionary<string, string>? RemovedNames = null)
{
    internal const int CurrentFormat = 1;
    public int FormatVersion { get; init; }
    public string? PendingRename { get; init; }
    // Only new, out-of-range assignments received from older controllers. Keep
    // the distinction across restarts, separately from grandfathered mappings.
    public string[]? RestrictedPorts { get; init; }
    internal bool Restricted(string id) => RestrictedPorts?.Contains(id) == true;
    // Controller-only state. Never include recovery credentials in the shared registry.
    public Dictionary<string, RecoveryTicket>? Tickets { get; init; }
    public string[]? RetiredIds { get; init; }
    internal static LocalState Create()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=FRPDeskLink", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(20));
        return new(cert.Export(X509ContentType.Pfx), new(Environment.MachineName), null, new(), new()) { FormatVersion = CurrentFormat };
    }
}
internal sealed partial class Storage(string root, bool machine = false)
{
    private DataProtectionScope Scope => machine ? DataProtectionScope.LocalMachine : DataProtectionScope.CurrentUser;
    // Delete only files produced by this app. Keep the main identity until the other data has been cleared.
    private static readonly string[] LegacyRuntimeFiles = ["candidate.json", "managed.json.next", "managed.json.bak", "managed.json"];
    private static readonly string[] ProfileFiles = [.. LegacyRuntimeFiles, .. UpdateFeed.TransferFiles, UpdateFeed.ResumeFile, "device.dat.pending", "device.dat.pending.bak", "device.dat.pending.next", "device.dat.next", "device.dat.bak", "device.dat"];

    // Only after loading the authoritative encrypted profile and acquiring its lease.
    internal static void RemoveLegacyRuntime(string directory)
    {
        if (File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("数据路径含有重解析点，请核对目录。");
        foreach (var name in LegacyRuntimeFiles)
        {
            string path = Path.Combine(directory, name);
            if (!File.Exists(path)) continue;
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.ReadOnly)) != 0)
                throw new IOException($"请核对数据目录中的 {name}，它是链接、目录或只读文件。");
            File.Delete(path);
        }
    }
    internal static void ClearProfile(string directory, Action disableStartup, bool boot = false)
    {
        var rootDir = new DirectoryInfo(Path.GetFullPath(directory));
        for (var parent = rootDir; parent != null; parent = parent.Parent)
            if (parent.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("数据路径含有重解析点，请核对目录。");
        string[] files = boot ? [.. ProfileFiles, "channel.key.next", "channel.key", "enabled", "stopped",
            ComponentBoot.Inbox, ComponentBoot.Inbox + ".next", ComponentBoot.Inbox + ".bak",
            BootHost.LegacyInbox, BootHost.LegacyInbox + ".next", BootHost.LegacyInbox + ".bak"] :
            [.. ProfileFiles, Ui.PreferenceFile, Ui.PreferenceFile + ".next"];
        foreach (string name in files.Append("device.lock"))
        {
            string file = Path.Combine(rootDir.FullName, name);
            FileAttributes attributes;
            try { attributes = File.GetAttributes(file); } catch (FileNotFoundException) { continue; }
            if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory | FileAttributes.ReadOnly)) != 0)
                throw new IOException($"请核对数据目录中的 {name}，它是链接、目录或只读文件。");
        }
        // Acquire the same exclusive lock as Agent before deleting any state, including across sessions.
        using (new FileStream(Path.Combine(rootDir.FullName, "device.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose))
        {
            if (!boot)
            {
                FrpcComponents.Clean(directory);
                LogService.RemoveAll(directory);
            }
            disableStartup();
            foreach (string name in files) File.Delete(Path.Combine(rootDir.FullName, name));
        }
        if (!rootDir.EnumerateFileSystemInfos().Any()) rootDir.Delete(false);
    }
    internal LocalState Load()
    {
        Directory.CreateDirectory(root);
        string path = Path.Combine(root, "device.dat");
        if (!File.Exists(path))
        {
            if (machine || File.Exists(path + ".bak") || File.Exists(path + ".next"))
                throw new InvalidDataException("主配置缺失，已保留现有数据并停止启动，以免生成新设备身份。");
            var s = LocalState.Create(); Save(s); return s;
        }
        var state = Read(path);
        if (state.FormatVersion is < 0 or > LocalState.CurrentFormat)
            throw new InvalidDataException("设备数据版本不兼容，已保留原文件。请使用新版程序打开。");
        if (state.Identity is not { Length: > 0 } || state.Settings == null || state.Registry == null || state.Mappings == null)
            throw new InvalidDataException("设备数据不完整，已保留原文件。");
        if (state.FormatVersion == LocalState.CurrentFormat) return state;

        using var cert = X509CertificateLoader.LoadPkcs12(state.Identity, null, X509KeyStorageFlags.EphemeralKeySet);
        if (!cert.HasPrivateKey) throw new InvalidDataException("原设备证书缺少私钥，未转换。");
        Values.Port(state.Settings.Start);
        Values.Port(state.Settings.Target);
        state.Server?.Validate();
        var roster = state.Registry;
        if (roster.List.Any(d => string.IsNullOrEmpty(d.Id) || d.Port is < 0 or > 65535) ||
            roster.List.DistinctBy(d => d.Id).Count() != roster.List.Length || state.Mappings.Values.Any(p => p is < 0 or > 65535))
            throw new InvalidDataException("原设备名单或端口记录无效，未转换。");
        // Version 1.2 could automatically create an untouched, single-member roster.
        if (roster.Owner == Values.Id(cert) && !roster.ManuallyCreated && roster.Version == 1 && roster.List.Length == 1 &&
            roster.Find(roster.Owner) != null && roster.Removed is not { Length: > 0 })
            roster = new();
        var migrated = state with { FormatVersion = LocalState.CurrentFormat, Registry = roster };
        Save(migrated, verify: true);
        return Read(path);
    }
    private LocalState Read(string path)
    {
        byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(path), null, Scope);
        try { return JsonSerializer.Deserialize<LocalState>(plain) ?? throw new InvalidDataException("设备状态无效"); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    internal void Save(LocalState state, bool verify = false)
    {
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(state);
        try
        {
            Write(Path.Combine(root, "device.dat"), ProtectedData.Protect(plain, null, Scope), verify ? path =>
            {
                var check = JsonSerializer.SerializeToUtf8Bytes(Read(path));
                try
                {
                    if (!check.AsSpan().SequenceEqual(plain))
                        throw new InvalidDataException("设备数据转换校验失败，已保留原文件。");
                }
                finally { CryptographicOperations.ZeroMemory(check); }
            } : null);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
    internal static void Write(string path, byte[] data, Action<string>? verify = null)
    {
        string temp = path + ".next";
        try
        {
            using (var f = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None)) { f.Write(data); f.Flush(true); }
            verify?.Invoke(temp);
            if (File.Exists(path)) File.Replace(temp, path, path + ".bak"); else File.Move(temp, path);
        }
        finally { File.Delete(temp); }
    }
}
internal record Command(string Op, string Value = "", int Port = 0, Settings? Settings = null, ServerOptions? Server = null, bool MakeOwner = false, string? ReplacementId = null, UpdateQuery? Update = null,
    Guid ProfileId = default, string? Alias = null, Guid? ExpectedActive = null, Guid ProbeId = default, LogQuery? Logs = null, string[]? Impact = null,
    FrpcFile? Component = null);
internal record Announcement(string Name, int Start, int Port = 0, string Op = "sync", int[]? Reserved = null, long OwnerEpoch = 0)
{
    // Older peers reconstruct the signed JSON. Keep ordinary requests byte-for-byte compatible.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RecoveryRequest? Recovery { get; init; }
}
internal record Response(bool Ok = true, string Message = "", Registry? Registry = null, bool Published = false, bool Revoked = false, int Port = 0, Snapshot? Snapshot = null, string? Registrar = null, long AppliedPortRevision = 0, string? RegistrarName = null,
    bool NeedsTicket = false, RecoveryChallenge? Challenge = null, bool CanAssist = false)
{
    public Guid ProfileId { get; init; }
    public LogPage? LogPage { get; init; }
    public Snapshot? Cached { get; init; }
    // Older peers send only Published. A false bit alone does not explain why.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public SharingState Sharing { get; init; }
    internal SharingState ReportedSharing => Published ? SharingState.Shared :
        Sharing is SharingState.Off or SharingState.Failed ? Sharing : SharingState.Unknown;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public DesktopUsage Usage { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Recovering { get; init; }
}
[Flags]
internal enum DesktopUsage { None = 0, Incoming = 1, Outgoing = 2, Both = Incoming | Outgoing }
internal enum SharingState { Unknown, Off, Shared, Failed }
internal enum PortUpdateStatus { None, Pending, Confirmed }
internal record DeviceRow(string Id, string Name, bool Self, bool IsOwner, int Port, int LocalPort, string Status, string Desktop, string Detail, bool Live, PortUpdateStatus PortUpdate, string? ReplacementId = null)
{
    public bool CanAssist { get; init; }
    public DesktopUsage Usage { get; init; }
    public bool Recovering { get; init; }
    public bool OutsideRange { get; init; }
    public string? Occupant { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string Notice => Recovering ? Ui.L("Recovering") : OutsideRange ? Ui.L("OldControllerPort") :
        PortConflict ? Ui.L("LocalConflict") : DesktopPorts.Legacy(Port) || DesktopPorts.Legacy(LocalPort) ? Ui.L("LegacyPort") : "";
    [System.Text.Json.Serialization.JsonIgnore]
    public string Explanation => OutsideRange ? Ui.L("ChangeMapping") : Occupant != null ?
        Ui.L("OccupiedBy", LocalPort, Occupant) : Detail.Length != 0 ? Ui.Message(Detail) : Notice;
    public string Role => (Self, IsOwner) switch
    {
        (true, true) => Ui.L("ThisOwner"),
        (true, false) => Ui.L("ThisPc"),
        (false, true) => Ui.L("Controller"),
        _ => ""
    };
    [System.Text.Json.Serialization.JsonIgnore]
    public string UsageText => !Live ? "" : Usage switch
    {
        DesktopUsage.Incoming => Ui.L("DesktopIncoming"),
        DesktopUsage.Outgoing => Ui.L("DesktopOutgoing"),
        DesktopUsage.Both => Ui.L("DesktopBoth"),
        _ => ""
    };
    [System.Text.Json.Serialization.JsonIgnore]
    public string StatusLine => ReplacementId != null ? Ui.L("RejoinPending") :
        PortUpdate == PortUpdateStatus.Pending ? Ui.Message(Status) + " · " + Ui.L("PortPending") :
        Live && Desktop != "发布状态未知" ? Ui.Message(Status) + " · " + Ui.Message(Desktop) : Ui.Message(Status);
    public string Connection => string.Join(" · ", new[] { StatusLine, UsageText, Notice }.Where(t => t.Length != 0));
    public string Advertised => Port == 0 ? Ui.L("Pending") : Port.ToString();
    public string Address => LocalPort > 0 ? "127.0.0.1:" + LocalPort : "—";
    public bool PortConflict => OutsideRange || Detail.StartsWith("本地端口", StringComparison.Ordinal);
    public string AddressHint => Port == 0 ? "" : Ui.L(Self ? "OtherUsage" : PortConflict ? "LocalConflict" : "LocalUsage");
    public string AdminRole => Role.Length == 0 ? Ui.L("TrayClient") : Role;
    [System.Text.Json.Serialization.JsonIgnore] public bool CanAssign { get; init; }
    public string ManageLabel => Ui.L(ReplacementId != null ? "RejoinReview" : CanAssign ? "Edit" : "EditMapping");
    public bool CanOpen => !Self && !PortConflict && ReplacementId == null && CanAct;
    public bool CanChoose => CanOpen || !Self && (PortConflict || ReplacementId != null);
    public string OpenLabel => Self ? Ui.L("ThisPc") : PortConflict || ReplacementId != null ? Ui.L("CardManage") : Action;
    public bool CanAct => Port > 0 && (Self || PortConflict || !Live || Desktop is "已发布" or "发布状态未知");
    public string Action => Ui.L(ReplacementId != null ? "RejoinReview" : Port == 0 ? "Pending" : Self ? "Edit" : PortConflict ? "Resolve" : !Live || Desktop == "发布状态未知" ? "Attempt" : CanAct ? "Connect" : Desktop == "发布失败" ? "ShareError" : "NotShared");
}
internal record RemovedDevice(string Id, string? Name)
{
    public string DisplayName => Name ?? Ui.L("Legacy");
    public string AllowLabel => Ui.L("Allow") + " " + DisplayName;
    public string ShortId => Id[..Math.Min(12, Id.Length)];
}
internal record Snapshot(string Id, Settings Settings, ServerOptions? Server, string Network, string Directory, bool Owner, bool Removed, DeviceRow[] Devices, RemovedDevice[] RemovedDevices, string OwnerId)
{
    public ProfileSummary[] Profiles { get; init; } = [];
    public FrpcStatus? Frpc { get; init; }
    public PortRecovery? Recovery { get; init; }
    public Guid ActiveId { get; init; }
    public int Retention { get; init; } = 30;
    public string[] Connections { get; init; } = [];
    public long LogRevision { get; init; }
    public bool LogError { get; init; }
    internal string Alias => Profiles.FirstOrDefault(x => x.Id == ActiveId)?.DisplayAlias ?? "";
    public string[] Assisting { get; init; } = [];
    internal bool WaitingForRegistration => Server != null && !Removed && Devices is [{ Port: 0 }, ..];
}
internal static class Values
{
    internal static string Name(string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 48 || name.Any(char.IsControl)) throw new InvalidDataException("机器名需要 1–48 个可显示字符。");
        return name;
    }
    internal static int Port(int port) => port is > 0 and <= 65535 ? port : throw new InvalidDataException("端口范围为 1–65535。");
    internal static string Id(X509Certificate certificate) => certificate.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant();
}

