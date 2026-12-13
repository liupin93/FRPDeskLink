using System.Globalization;
using System.Windows.Media;

namespace DeskLink;

// The tray icon, hover text and flyout all describe the same snapshot.
internal sealed record TrayStatus(string Name, string Role, string Label, string Detail,
    string Count, SolidColorBrush Accent, string Assistance)
{
    private static readonly SolidColorBrush Ready = ColorBrush(101, 220, 155);
    private static readonly SolidColorBrush Progress = ColorBrush(122, 193, 255);
    private static readonly SolidColorBrush Attention = ColorBrush(255, 196, 101);
    private static readonly SolidColorBrush Failed = ColorBrush(255, 135, 134);
    private static readonly SolidColorBrush Idle = ColorBrush(181, 191, 207);

    private static SolidColorBrush ColorBrush(byte red, byte green, byte blue)
    {
        var brush = new SolidColorBrush(Color.FromRgb(red, green, blue));
        brush.Freeze();
        return brush;
    }

    public string Identity => $"{Name} · {Role}";

    internal string HoverText()
    {
        string title = $"FRPDeskLink · {Label}\n";
        string summary = $" · {Role}\n{Ui.L("OtherOnline")}  {Count}";
        // Keep the role and status visible within NotifyIcon's 127 UTF-16 units.
        int room = 127 - title.Length - summary.Length;
        if (Name.Length <= room) return title + Name + summary;
        int end = StringInfo.ParseCombiningCharacters(Name).LastOrDefault(i => i < room);
        return title + Name[..end] + "…" + summary;
    }

    internal static TrayStatus From(Snapshot view)
    {
        bool connected = view.Network == "FRP 已连接";
        bool synced = view.Directory is "设备名单已同步" or "本机是主控";
        int peers = view.Devices.Count(d => !d.Self && d.Live);
        bool known = connected && !view.Removed && !view.WaitingForRegistration &&
            (peers > 0 || synced && !view.Devices.Any(d => !d.Self && d.Status == "状态未知"));
        string count = known ? Ui.L("Count", peers) : Ui.L("Unknown");
        string role = Ui.L(view.Server == null ? "ThisPc" : view.Owner ? "Controller" : "TrayClient");
        string assistance = view.Assisting.Length == 0 ? "" :
            Ui.L("Assisting", string.Join(Ui.English ? ", " : "、", view.Assisting));
        TrayStatus Status(SolidColorBrush color, string label, string detail = "") =>
            new(view.Settings.Name, role, label, detail, count, color, assistance);

        if (view.Removed)
            return Status(Attention, Ui.Message("已移除"), view.Directory == Agent.Replaced ? Ui.Message(Agent.Replaced) : Ui.L("AwaitAllow"));
        if (view.Server == null) return Status(Idle, Ui.Message("待设置"), Ui.L("Configure"));
        if (!connected)
            return view.Network switch
            {
                "等待服务器设置" or "FRP 登录或注册中" => Status(Progress, Ui.L("Connecting")),
                "FRP 认证失败，请核对服务器令牌" => Status(Failed, Ui.L("TrayAuth"), Ui.L("TrayCheckToken")),
                "FRP 服务器不可达，请核对地址、端口和网络" => Status(Failed, Ui.L("TrayUnreachable"), Ui.L("TrayCheckServer")),
                "后台连接中断" => Status(Failed, Ui.Message(view.Network), Ui.Message(view.Directory)),
                _ => Status(Failed, Ui.L("Disconnected"), Ui.Message(view.Network))
            };

        if (view.Directory == Agent.RejoinRequested)
            return Status(Attention, Ui.L("TrayReview"), Ui.Message(view.Directory));
        bool waitingForController = view.Directory is "主控暂不可达，等待主控上线" or "等待主控上线";
        if (view.WaitingForRegistration && (view.Directory == "等待连接" || waitingForController))
            return Status(Attention, Ui.L("TrayWait"), Ui.L("TrayRegister"));
        if (waitingForController)
            return Status(Attention, Ui.L("TrayControllerLost"), Ui.L("TrayRetry"));
        if (view.Directory == "等待连接") return Status(Progress, Ui.L("Connecting"));
        if (!synced) return Status(Attention, Ui.L("TraySync"), Ui.Message(view.Directory));
        if (view.Settings.Publish && view.Devices[0].Desktop == "未发布")
            return Status(Attention, Ui.L("TrayShareFailed"), Ui.L("TrayCheckSharing"));
        return Status(Ready, Ui.L("Connected"));
    }
}
