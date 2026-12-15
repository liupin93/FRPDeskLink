using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using DeskLink;

internal static partial class Checks
{
    // Hold only the control listener's accept slots. Desktop traffic still goes
    // through the real frpc, frps, mutual authentication and both relay loops.
    private static async Task<SemaphoreSlim> PauseControl(Agent agent)
    {
        const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
        var endpoint = (Endpoint)typeof(Agent).GetField("control", fields)!.GetValue(agent)!;
        var slots = (SemaphoreSlim)typeof(Endpoint).GetField("slots", fields)!.GetValue(endpoint)!;
        using var timeout = new CancellationTokenSource(5000);
        for (int i = 1; i < Endpoint.Capacity; i++) await slots.WaitAsync(timeout.Token);
        var last = slots.WaitAsync(timeout.Token);
        using (var wake = new TcpClient()) await wake.ConnectAsync(IPAddress.Loopback, endpoint.Port, timeout.Token);
        await last;
        return slots;
    }

    private static async Task CheckPresence(Func<string, Agent> create, Func<Agent, Task> close,
        Func<Agent, string, int, bool, bool, Task> configure, int portA, int portB)
    {
        var b = create("B");
        await configure(b, "B", portB, true, true);
        var a = create("A");
        await configure(a, "A", portA, false, false);
        var c = create("C");
        await configure(c, "C", portB, true, false);
        DeviceRow Row(Agent on, Agent peer) => on.View().Devices.Single(x => x.Id == peer.Id);
        await Wait("B controls A and C, only C shares a desktop among the clients", () =>
            new[] { a, b, c }.All(x => x.View().Devices.Count(d => d.Live && (d.Self || d.CanAssist)) == 3) &&
            Row(c, a).Desktop == "未开启共享" && Row(b, a).Desktop == "未开启共享" &&
            Row(a, a).Desktop == "未开启共享" && Row(a, c).Desktop == "已发布");
        int pidA = FrpcPid(a), pidC = FrpcPid(c);
        // Inject a failed desktop endpoint while leaving the real control
        // tunnel and all three presence loops running.
        const BindingFlags member = BindingFlags.NonPublic | BindingFlags.Instance;
        var updating = (SemaphoreSlim)typeof(Agent).GetField("updating", member)!.GetValue(c)!;
        var process = (FrpProcess)typeof(Agent).GetField("frp", member)!.GetValue(c)!;
        await updating.WaitAsync();
        try
        {
            typeof(FrpProcess).GetProperty("Published", member)!.SetValue(process, false);
            await Wait("transient missing publication is unknown", () =>
                new[] { a, b, c }.All(x => Row(x, c).Desktop == "发布状态未知"));
            typeof(FrpProcess).GetProperty("ShareFailed", member)!.SetValue(process, true);
            await Wait("both peers and local tray see the failed publication", () =>
                new[] { a, b, c }.All(x => Row(x, c).Desktop == "发布失败") &&
                !Row(a, c).CanOpen && TrayStatus.From(c.View()).Sharing == "发布失败");
        }
        finally { updating.Release(); }
        await Wait("sharing recovers through direct presence reports", () =>
            new[] { a, b, c }.All(x => Row(x, c).Desktop == "已发布") && Row(a, c).CanOpen);
        bool Shows(Agent observer, DesktopUsage onA, DesktopUsage onB, DesktopUsage onC) =>
            Row(observer, a).Usage == onA && Row(observer, b).Usage == onB && Row(observer, c).Usage == onC;
        bool EveryoneShows(DesktopUsage onA, DesktopUsage onB, DesktopUsage onC) =>
            new[] { a, b, c }.All(x => Shows(x, onA, onB, onC));
        const DesktopUsage outgoing = DesktopUsage.Outgoing, incoming = DesktopUsage.Incoming, idle = DesktopUsage.None;
        using (var toB = await OpenMapped(Row(a, b).LocalPort, 0x42))
        {
            await Wait("A uses B, both participants and observer C see each device's direction",
                () => EveryoneShows(outgoing, incoming, idle));
            Must(c.View().Connections.Length == 0 && TrayStatus.From(c.View()).Usage == "" &&
                TrayStatus.From(a.View()).Usage == "正在远程连接" && TrayStatus.From(b.View()).Usage == "桌面正被使用" &&
                Row(c, a).Desktop == "未开启共享" && !Row(c, a).CanAct,
                "the observer gets no session pairs, local activity, or extra sharing permissions");
            using (var toC = await OpenMapped(Row(b, c).LocalPort, 0x42, "127.0.0.2"))
                await Wait("B can use C while its own desktop is in use",
                    () => EveryoneShows(outgoing, DesktopUsage.Both, incoming));
            await Wait("ending one direction leaves the other visible", () => EveryoneShows(outgoing, incoming, idle));
        }
        await Wait("idle after all sessions close, no stale usage through observers", () => EveryoneShows(idle, idle, idle));
        int entry = Row(a, c).LocalPort;
        using var session = await OpenMapped(entry, 0x42);
        using var second = await OpenMapped(entry, 0x42);
        await Wait("two A to C connections also visible to controller B", () => EveryoneShows(outgoing, idle, incoming));
        var pauseB = await PauseControl(b);
        var pauseA = await PauseControl(a);
        var pauseC = await PauseControl(c);
        bool flicker = false, lostPeer = false;
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(16))
        {
            if (watch.Elapsed.TotalSeconds < 8 && c.View().Directory != "设备名单已同步") flicker = true;
            if (!Row(c, a).Live || !Row(a, c).Live) lostPeer = true;
            await Task.Delay(150);
        }
        second.Dispose();
        var stream = session.GetStream();
        using var limit = new CancellationTokenSource(5000);
        await stream.WriteAsync(new byte[] { 9 }, limit.Token);
        byte[] echoed = new byte[1];
        await stream.ReadExactlyAsync(echoed, limit.Token);
        Must(echoed[0] == 9 && pidA == FrpcPid(a) && pidC == FrpcPid(c), "A to C desktop survives lost control traffic without restarting frpc");
        Console.WriteLine($"C sees A: {Row(c,a).Connection}, B: {Row(c,b).Connection}, sync: {c.View().Directory}, early warning: {flicker}");
        Must(!lostPeer && Shows(a, outgoing, idle, incoming) && Shows(c, outgoing, idle, incoming) &&
            Row(c, a).Connection.Contains("正在远程连接") && Row(a, c).Connection.Contains("桌面正被使用") &&
            Shows(b, idle, idle, idle),
            "direct evidence survives one closing link and lost probes, observer expires stale reports");
        Must(!flicker, "isolated controller sync timeout does not flash a warning");
        await Wait("sustained controller loss is reported, tray counts only the other client", () =>
            !Row(c, b).Live && TrayStatus.From(c.View()) is { Label: "主控暂不可达", Count: "1 台" });
        Must(Row(c, a) is { Desktop: "发布状态未知", CanAssist: false, CanAct: true } &&
            Row(a, c).Desktop == "已发布", "incoming session does not assert reverse sharing or stale helper support");
        session.Dispose();
        await Wait("last desktop closing ends session evidence", () => !Row(c, a).Live && !Row(a, c).Live &&
            EveryoneShows(idle, idle, idle));
        pauseC.Release(Endpoint.Capacity);
        await Wait("authenticated incoming heartbeat alone proves liveness without claiming sharing", () =>
            Row(c, a) is { Live: true, Desktop: "发布状态未知", CanAssist: false, CanAct: true });
        await Wait("a reachable controller with stalled sync is not labelled unavailable", () =>
            Row(c, b).Live && c.View().Directory == "设备名单同步中断，正在重试");
        pauseA.Release(Endpoint.Capacity);
        await Wait("peer sharing info recovers independently of the controller", () =>
            Row(c, a) is { Live: true, Desktop: "未开启共享", CanAssist: true, CanAct: false } &&
            Row(a, c).Desktop == "已发布" && c.View().Directory != "设备名单已同步");
        pauseB.Release(Endpoint.Capacity);
        await Wait("controller sync recovers without re-registration", () =>
            c.View().Directory == "设备名单已同步" && Row(c, b).Live && Row(a, c).LocalPort == entry);
        await close(a);
        await Wait("explicit goodbye takes precedence over recent heartbeats", () => Row(c, a).Status == "离线");
    }
}
