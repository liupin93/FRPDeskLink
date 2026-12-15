namespace DeskLink;

internal enum ConnectionTone { Idle, Connecting, Ready, Warning, Failed }

// The active card, tray icon, panel and tooltip must agree on one snapshot.
internal sealed record ConnectionStatus(ConnectionTone Tone, string Label, string Detail = "")
{
    public string CardColor => Tone switch
    {
        ConnectionTone.Ready => "#137247",
        ConnectionTone.Connecting => "#1766CB",
        ConnectionTone.Warning => "#AC570A",
        ConnectionTone.Failed => "#BA3333",
        _ => "#64748B"
    };

    internal static ConnectionStatus From(Snapshot view)
    {
        if (view.Network == "后台连接中断")
            return new(ConnectionTone.Failed, Ui.Message(view.Network), Ui.Message(view.Directory));
        if (view.Recovery is { } issue)
        {
            string detail = issue.Deferred ? Ui.L("EventRecoveryDeferred") :
                issue.Kind == PortProblem.Exhausted ? Ui.L("EventInternalExhausted") :
                Ui.L(issue.Kind == PortProblem.Admin ? "EventAdminConflict" : "EventVisitorConflict");
            if (issue.Port != 0) detail += " · " + (issue.Occupant == null ? issue.Port.ToString() : Ui.L("OccupiedBy", issue.Port, issue.Occupant));
            return new(ConnectionTone.Warning, Ui.L("Recovering"), detail);
        }
        if (view.Network is "等待服务器设置" or "FRP 登录或注册中")
            return new(ConnectionTone.Connecting, Ui.L("Connecting"));
        if (view.Server == null)
            return view.Profiles.Length == 0
                ? new(ConnectionTone.Idle, Ui.L("NoServers"), Ui.L("TrayAddServer"))
                : new(ConnectionTone.Idle, Ui.Message("未启用服务器"), Ui.L("GoServers"));
        if (view.Removed)
            return new(ConnectionTone.Warning, Ui.Message("已移除"), view.Directory == Agent.Replaced ? Ui.Message(Agent.Replaced) : Ui.L("AwaitAllow"));
        if (view.Network != "FRP 已连接")
            return view.Network switch
            {
                "FRP 认证失败，请核对服务器令牌" => new(ConnectionTone.Failed, Ui.L("TrayAuth"), Ui.L("TrayCheckToken")),
                "FRP 服务器不可达，请核对地址、端口和网络" => new(ConnectionTone.Failed, Ui.L("TrayUnreachable"), Ui.L("TrayCheckServer")),
                _ => new(ConnectionTone.Failed, Ui.L("Disconnected"), Ui.Message(view.Network))
            };

        if (view.Directory == Agent.RejoinRequested)
            return new(ConnectionTone.Warning, Ui.L("TrayReview"), Ui.Message(view.Directory));
        if (view.Directory == DesktopPorts.Exhausted || view.Directory == DesktopPorts.Start)
            return new(ConnectionTone.Warning, Ui.L(view.Directory == DesktopPorts.Start ? "OldControllerPort" : "EventDesktopExhausted"),
                Ui.Message(view.Directory));
        if (view.Owner && view.Directory.StartsWith("主控登记入口未就绪", StringComparison.Ordinal))
            return new(ConnectionTone.Failed, Ui.L("ControllerFailed"), Ui.Message(view.Directory));
        bool waiting = view.Directory is "主控暂不可达，等待主控上线" or "等待主控上线";
        if (view.WaitingForRegistration && (view.Directory == "等待连接" || waiting))
            return new(ConnectionTone.Warning, Ui.L("WaitingOwner"), Ui.L("TrayRegister"));
        if (waiting)
            return new(ConnectionTone.Warning, Ui.L("TrayControllerLost"), Ui.L("TrayRetry"));
        if (view.Directory == "等待连接") return new(ConnectionTone.Connecting, Ui.L("Connecting"));
        if (view.Directory is not ("设备名单已同步" or "本机是主控"))
            return new(ConnectionTone.Warning, Ui.L("TraySync"), Ui.Message(view.Directory));
        if (view.Settings.Publish && view.Devices is [{ Desktop: "发布失败" }, ..])
            return new(ConnectionTone.Warning, Ui.L("TrayShareFailed"), Ui.L("TrayCheckSharing"));
        if (view.Devices.FirstOrDefault(d => d.PortConflict) is { } entry)
            return new(ConnectionTone.Warning, Ui.L(entry.OutsideRange ? "OldControllerPort" : "LocalConflict"), entry.Explanation);
        if (DesktopPorts.Legacy(view.Settings.Start))
            return new(ConnectionTone.Warning, Ui.L("OldControllerPort"), Ui.L("LegacyStart"));
        if (view.Devices.Any(d => DesktopPorts.Legacy(d.Port) || DesktopPorts.Legacy(d.LocalPort)))
            return new(ConnectionTone.Warning, Ui.L("OldControllerPort"), Ui.L("LegacyPort"));
        return new(ConnectionTone.Ready, Ui.L("Connected"));
    }
}
