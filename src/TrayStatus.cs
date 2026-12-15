using System.Globalization;
using System.Windows.Media;

namespace DeskLink;

internal sealed record TrayStatus(string ServerName, string Name, string Role, ConnectionStatus Connection,
    string Count, string Assistance, string Usage)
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
    public string Label => Connection.Label;
    public string Detail => Connection.Detail;
    public SolidColorBrush Accent => Connection.Tone switch
    {
        ConnectionTone.Ready => Ready,
        ConnectionTone.Connecting => Progress,
        ConnectionTone.Warning => Attention,
        ConnectionTone.Failed => Failed,
        _ => Idle
    };

    // NotifyIcon allows 127 UTF-16 units. Share space between the two names,
    // keeping complete text elements, the role, the status and the peer count.
    private static string Fit(string value, int budget)
    {
        if (budget <= 0) return "";
        if (value.Length <= budget) return value;
        int end = StringInfo.ParseCombiningCharacters(value).LastOrDefault(i => i < budget);
        return value[..end] + "…";
    }

    public string Sharing { get; init; } = "";
    internal string HoverText()
    {
        string title = $"FRPDeskLink · {Label}" + (Assistance.Length > 0 ? " · " + Ui.L("TrayHelping") : "") + "\n";
        string server = ServerName.Length == 0 ? "" : Ui.L("Server") + "  ";
        string summary = Count.Length == 0 ? Detail : $"{Ui.L("OtherOnline")}  {Count}";
        string footer = $" · {Role}" + (Usage.Length == 0 ? "" : "\n" + Usage) + (summary.Length == 0 ? "" : "\n" + summary);
        if (Sharing.Length > 0 && title.Length + server.Length + footer.Length + Sharing.Length <= 110)
            title = title.TrimEnd() + " · " + Sharing + "\n";
        int room = 127 - title.Length - footer.Length - server.Length - (server.Length == 0 ? 0 : 1);
        string alias = Fit(ServerName, Math.Max(room / 2, room - Name.Length));
        string name = Fit(Name, room - alias.Length);
        string text = title + (server.Length == 0 ? "" : server + alias + "\n") + name + footer;
        return Fit(text, 127);
    }

    internal static TrayStatus From(Snapshot view, ConnectionStatus? connection = null)
    {
        bool synced = view.Directory is "设备名单已同步" or "本机是主控";
        int peers = view.Devices.Count(d => !d.Self && d.Live);
        bool known = view.Network == "FRP 已连接" && !view.Removed && !view.WaitingForRegistration &&
            (peers > 0 || synced && !view.Devices.Any(d => !d.Self && d.Status == "状态未知"));
        string count = view.Server == null ? "" : known ? Ui.L("Count", peers) : Ui.L("Unknown");
        string role = Ui.L(view.Server == null ? "ThisPc" : view.Owner ? "Controller" : "TrayClient");
        string assistance = view.Assisting.Length == 0 ? "" :
            Ui.L("Assisting", string.Join(Ui.English ? ", " : "、", view.Assisting));
        string usage = view.Server == null || view.Removed ? "" : view.Devices.FirstOrDefault(d => d.Self)?.UsageText ?? "";
        var self = view.Server == null || view.Removed ? null : view.Devices.FirstOrDefault(d => d.Self && d.Live);
        return new(view.Alias, view.Settings.Name, role, connection ?? ConnectionStatus.From(view), count, assistance, usage)
        {
            Sharing = self?.Desktop is "已发布" or "未开启共享" or "发布失败" ? Ui.Message(self.Desktop) : ""
        };
    }
}
