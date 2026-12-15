using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
namespace DeskLink;

internal sealed partial class FrpProcess(string root, string binary) : IDisposable
{
    internal const string DirectoryName = "directory-v1";
    internal const string ReferralName = "registrar-hint-v1";
    internal static string Node(string id, bool desktop = false) => (desktop ? "desktop-" : "node-") + id;
    private volatile Dictionary<string, int> visitors = new();
    private readonly string adminPassword = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    private readonly HttpClient http = new(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, ConnectCallback = ConnectAdmin
    }) { Timeout = TimeSpan.FromSeconds(2) };
    private readonly ChildJob children = new();
    private int admin;
    private string? common, applied;
    private long portRevision;
    internal long AppliedPortRevision => Interlocked.Read(ref portRevision);
    private Process? process;
    private FrpConfigPipe? configPipe;
    private volatile string loginDetail = "";
    internal bool DirectoryActive { get; private set; }
    internal bool Published { get; private set; }
    internal bool ShareFailed { get; private set; }
    private long? missingDesktopSince;
    internal bool Running
    {
        get { try { return process is { HasExited: false }; } catch (InvalidOperationException) { return false; } }
    }
    internal bool UnexpectedExit { get; private set; }
    internal bool Online { get; private set; }
    internal string Status { get; private set; } = "等待服务器设置";
    internal int Visitor(string name)
    {
        int port = visitors.GetValueOrDefault(name);
        return port != 0 && Owns(port) ? port : 0;
    }
    internal bool UsesVisitor(int port) => visitors.ContainsValue(port);
    private static int Free(HashSet<int> reserved)
    {
        for (int i = 0; i < 128; i++)
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            if (reserved.Add(port)) return port;
        }
        throw new InvalidDataException(DesktopPorts.InternalExhausted);
    }
    private string Configuration(ServerOptions server, string id, List<object> proxies, List<object> access, bool probe = false)
    {
        var config = new
        {
            serverAddr = server.Host,
            serverPort = server.Port,
            user = server.Namespace,
            clientID = id,
            loginFailExit = probe,
            auth = new { method = "token", token = server.Token, additionalScopes = server.Scopes ?? [] },
            transport = new
            {
                protocol = server.Protocol,
                tcpMux = server.TcpMux,
                tls = new { enable = server.Tls, serverName = server.TlsName, disableCustomTLSFirstByte = server.DisableCustomTlsFirstByte }
            },
            log = new { to = "console", level = probe ? "info" : "warn" },
            webServer = probe ? null : new { addr = "127.0.0.1", port = admin, user = "desklink", password = adminPassword },
            proxies,
            visitors = access
        };
        return JsonSerializer.Serialize(config, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
    }

    // A disposable login without a proxy, visitor or admin port. Never persist or
    // forward raw output: it can contain endpoints and credentials.
    internal static async Task<Response> Probe(string directory, string exe, ServerOptions server, CancellationToken cancel)
    {
        server.Validate();
        var clock = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var frp = new FrpProcess(directory, exe);
        using var pipe = new FrpConfigPipe(frp.Configuration(server, Guid.NewGuid().ToString("N"), [], [], true));
        var outcome = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Inspect(object sender, DataReceivedEventArgs e)
        {
            string line = e.Data ?? "";
            bool Has(string part) => line.Contains(part, StringComparison.OrdinalIgnoreCase);
            if (Has("login to server success")) outcome.TrySetResult(new(Port: (int)clock.ElapsedMilliseconds));
            else if (Has("token in login") || Has("authentication failed") || Has("invalid token"))
                outcome.TrySetResult(new(false, "FRP 认证失败，请核对服务器令牌"));
            else if (Has("tls:") || Has("x509:")) outcome.TrySetResult(new(false, "TLS 握手失败，请检查证书和协议。"));
            else if (Has("dial tcp") || Has("no such host") || Has("connection refused"))
                outcome.TrySetResult(new(false, "FRP 服务器不可达，请核对地址、端口和网络"));
        }
        try
        {
            using var process = pipe.Start(path => frp.Start(["-c", path], inspect: Inspect));
            var exit = process.WaitForExitAsync();
            try
            {
                if (await Task.WhenAny(outcome.Task, exit).WaitAsync(deadline.Token) == exit) await exit;
                return outcome.Task.IsCompletedSuccessfully ? outcome.Task.Result : new(false, "FRP 登录失败，请检查协议和认证设置。");
            }
            finally
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await exit.WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
        catch (OperationCanceledException)
        {
            return new(false, cancel.IsCancellationRequested ? "已取消连接测试。" : "连接测试超时。");
        }
    }

    internal async Task Update(LocalState state, string id, int control, int desktop, CancellationToken ct, int yieldPort = 0)
    {
        UnexpectedExit = process is { HasExited: true };
        if (state.Server == null) { Stop(); ClearRecovery(); Status = "等待服务器设置"; return; }
        if (Recovery != null && Environment.TickCount64 < retryAt && yieldPort == 0 &&
            (Running || Recovery.Kind == PortProblem.Exhausted)) return;
        try { await Apply(state, id, control, desktop, yieldPort, ct); }
        catch (InvalidDataException e) when (e.Message == DesktopPorts.InternalExhausted)
        {
            Recover(new(PortProblem.Exhausted, 0));
            Backoff();
        }
    }

    private async Task Apply(LocalState state, string id, int control, int desktop, int yieldPort, CancellationToken ct)
    {
        long assignedRevision = state.Registry.Find(id)?.PortRevision ?? 0;
        bool restartForPort = !state.Restricted(id) && assignedRevision > 0 && assignedRevision != AppliedPortRevision;
        bool suspended = state.Registry.Blocked(id);
        ServerOptions server = state.Server!;
        byte[] key = Convert.FromHexString(server.GroupKey);
        string Secret(string name) => Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(name)));
        var reserved = state.Registry.List.Select(x => x.Port).Concat(state.Mappings.Values).Concat(server.LegacyPorts ?? [])
            .Append(state.Settings.Target).Append(control).Append(desktop).Append(yieldPort).ToHashSet();
        List<object> proxies = [], access = [];
        void Proxy(string name, int port) => proxies.Add(new { name, type = "stcp", secretKey = Secret(name), localIP = "127.0.0.1", localPort = port });
        if (!suspended)
        {
            Proxy(Node(id), control);
            // Only the designated registrar can publish the enrollment entry.
            if (state.Registry.Owner == id) Proxy(DirectoryName, control);
            else if (state.Registry.Find(id) != null) Proxy(ReferralName, control);
            if (state.Settings.Publish && state.Registry.Find(id) != null) Proxy(Node(id, true), desktop);
        }
        HashSet<string> wanted = suspended
            ? [state.Registry.Owner.Length == 0 ? DirectoryName : Node(state.Registry.Owner)]
            : state.Registry.List.Where(x => x.Id != id).SelectMany(x => new[] { Node(x.Id), Node(x.Id, true) }).ToHashSet();
        if (!suspended && state.Registry.Owner.Length == 0)
        {
            wanted.Add(DirectoryName);
            wanted.Add(ReferralName);
        }
        else if (state.Registry.Owner.Length != 0 && state.Registry.Owner != id)
            wanted.Add(Node(state.Registry.Owner));
        var owners = TcpOwners.Read();
        int previousAdmin = admin;
        bool replaceAdmin = admin != 0 && Conflict(admin, PortProblem.Admin, owners);
        if (replaceAdmin) UnexpectedExit = false; // a bind race is not a failed component trial
        if (admin != 0 && reserved.Contains(admin) && !replaceAdmin)
        {
            Recover(new(PortProblem.Admin, admin));
            replaceAdmin = true;
        }
        if (replaceAdmin && Running && Busy()) return;
        var next = PlanVisitors(wanted, reserved, owners);
        foreach (var (name, port) in next)
            access.Add(new { name = "v-" + name, type = "stcp", serverName = name, secretKey = Secret(name), bindAddr = "127.0.0.1", bindPort = port });
        if (admin == 0 || replaceAdmin) admin = Free(reserved);
        string json = Configuration(server, id, proxies, access), serverKey = JsonSerializer.Serialize(server);
        bool repairRestart = replaceAdmin || reloadFailures >= 3;
        bool reload = false;
        try
        {
            bool changed = repairRestart || restartForPort || applied != json || !Running;
            if (changed)
            {
                using (var candidate = new FrpConfigPipe(json))
                using (var verify = candidate.Start(path => Start(["verify", "-c", path])))
                using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    limit.CancelAfter(7000);
                    try { await verify.WaitForExitAsync(limit.Token); }
                    catch (OperationCanceledException) { if (!verify.HasExited) verify.Kill(); throw; }
                    if (verify.ExitCode != 0) throw new InvalidDataException("FRP 配置校验失败。");
                }
                if (repairRestart && Running && Busy())
                {
                    admin = previousAdmin;
                    if (replaceAdmin || restartForPort || common != serverKey) return;
                    repairRestart = false; // retry only the affected visitor while sessions are live
                }
                BeforeApply?.Invoke(admin, next);
                if (repairRestart || restartForPort || common != serverKey || !Running)
                {
                    Stop();
                    reloadFailures = 0;
                    loginDetail = "";
                    configPipe = new(json);
                    process = configPipe.Start(path => Start(["-c", path], true));
                }
                else
                {
                    reload = true;
                    configPipe!.Set(json);
                    try
                    {
                        using var response = await Api("reload?strictConfig=true", ct);
                        response.EnsureSuccessStatusCode();
                    }
                    catch { configPipe.Set(applied!); throw; }
                }
                visitors = next;
                applied = json; common = serverKey;
                missingDesktopSince = null;
                Interlocked.Exchange(ref portRevision, assignedRevision);
            }
            var currentOwners = changed ? TcpOwners.Read() : owners;
            if (Conflict(admin, PortProblem.Admin, currentOwners)) { Backoff(); return; }
            if (currentOwners?.GetValueOrDefault(admin) != Pid)
            {
                if (!Running) Online = Published = ShareFailed = DirectoryActive = false;
                if (!Online) Status = loginDetail.Length != 0 ? loginDetail : "FRP 登录或注册中";
                return;
            }
            using var result = await Api("status", ct); result.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await result.Content.ReadAsStringAsync(ct));
            var live = new HashSet<string>();
            foreach (var family in doc.RootElement.EnumerateObject())
                foreach (var proxy in family.Value.EnumerateArray())
                    if (proxy.GetProperty("status").GetString() == "running") live.Add(proxy.GetProperty("name").GetString() ?? "");
            bool Has(string name) => live.Contains(name) || live.Contains(server.Namespace + "." + name);
            Online = Has(Node(id)); DirectoryActive = Has(DirectoryName); Published = Has(Node(id, true));
            // A missing proxy during initial registration or reload is not yet a failure.
            if (!Online || Published || !state.Settings.Publish || state.Registry.Find(id) == null)
                missingDesktopSince = null;
            else missingDesktopSince ??= Environment.TickCount64;
            ShareFailed = missingDesktopSince is long since && Environment.TickCount64 - since >= 5000;
            Status = suspended ? "本机已被移除，等待重新允许" : Online ? "FRP 已连接" : loginDetail != "" ? loginDetail : "FRP 登录或注册中";
            CheckVisitors(changed ? TcpOwners.Read() : currentOwners);
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            if (replaceAdmin && process is { HasExited: false } && applied != json) admin = previousAdmin;
            if (Conflict(admin, PortProblem.Admin, TcpOwners.Read())) { Backoff(); return; }
            if (Running && Recovery != null && reload && applied != json)
            {
                if (Recovery.Kind == PortProblem.Visitor) reloadFailures++;
                Backoff();
                return;
            }
            missingDesktopSince = null;
            Online = Published = DirectoryActive = ShareFailed = false;
            Status = e is InvalidDataException ? e.Message : loginDetail != "" ? loginDetail : "FRP 未连接，请检查服务器、认证和网络";
        }
    }
    private async Task<HttpResponseMessage> Api(string path, CancellationToken ct)
    {
        if (!Owns(admin)) throw new IOException();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{admin}/api/{path}");
        request.Options.Set(Owner, this);
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes("desklink:" + adminPassword)));
        return await http.SendAsync(request, ct);
    }
    private Process Start(string[] args, bool readStatus = false, DataReceivedEventHandler? inspect = null)
    {
        var info = new ProcessStartInfo(binary) { WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string a in args) info.ArgumentList.Add(a);
        var p = Process.Start(info) ?? throw new IOException("无法启动随包 frpc.exe。");
        try
        {
            children.Attach(p);
            if (inspect != null) { p.OutputDataReceived += inspect; p.ErrorDataReceived += inspect; }
            if (readStatus) { p.OutputDataReceived += ReadStatus; p.ErrorDataReceived += ReadStatus; }
            p.BeginOutputReadLine(); p.BeginErrorReadLine(); return p;
        }
        catch { try { p.Kill(); } catch (InvalidOperationException) { } p.Dispose(); throw; }
    }
    private void ReadStatus(object sender, DataReceivedEventArgs args)
    {
        if (process != null && sender != process) return;
        string line = args.Data ?? "";
        RecordBindFailure(sender, line);
        if (line.Contains("token in login", StringComparison.OrdinalIgnoreCase) || line.Contains("authentication failed", StringComparison.OrdinalIgnoreCase))
            loginDetail = "FRP 认证失败，请核对服务器令牌";
        else if (line.Contains("dial tcp", StringComparison.OrdinalIgnoreCase) || line.Contains("no such host", StringComparison.OrdinalIgnoreCase))
            loginDetail = "FRP 服务器不可达，请核对地址、端口和网络";
    }
    private void Stop()
    {
        if (process != null) { try { if (!process.HasExited) { process.Kill(); process.WaitForExit(2500); } } catch (InvalidOperationException) { } process.Dispose(); process = null; }
        configPipe?.Dispose(); configPipe = null;
        bindErrors.Clear();
        visitors = new();
        applied = common = null; missingDesktopSince = null; Online = Published = DirectoryActive = ShareFailed = false;
    }
    public void Dispose() { Stop(); children.Dispose(); http.Dispose(); }
}
internal sealed class ChildJob : IDisposable
{
    [DllImport("kernel32", SetLastError = true)] private static extern SafeFileHandle CreateJobObject(IntPtr sa, string? name);
    [DllImport("kernel32", SetLastError = true)] private static extern bool SetInformationJobObject(SafeFileHandle h, int c, ref Limits limits, uint size);
    [DllImport("kernel32", SetLastError = true)] private static extern bool AssignProcessToJobObject(SafeFileHandle h, IntPtr p);
    [StructLayout(LayoutKind.Sequential)]
    private struct Limits
    {
        public long ProcessTime, JobTime; public uint Flags; public UIntPtr Min, Max; public uint Count; public UIntPtr Affinity; public uint Priority, Scheduling;
        public ulong Reads, Writes, Other, ReadBytes, WriteBytes, OtherBytes; public UIntPtr Mem, JobMem, Peak, PeakJob;
    }
    private readonly SafeFileHandle handle = CreateJobObject(IntPtr.Zero, null);
    internal ChildJob() { var info = new Limits { Flags = 0x2000 }; if (!SetInformationJobObject(handle, 9, ref info, (uint)Marshal.SizeOf<Limits>())) throw new System.ComponentModel.Win32Exception(); }
    internal void Attach(Process p) { if (!AssignProcessToJobObject(handle, p.Handle)) throw new System.ComponentModel.Win32Exception(); }
    public void Dispose() => handle.Dispose();
}

