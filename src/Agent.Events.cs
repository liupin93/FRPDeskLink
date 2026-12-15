namespace DeskLink;

internal sealed partial class Agent
{
    private Snapshot? previous;
    private void RecordChanges(Snapshot view)
    {
        var old = previous;
        previous = view;
        if (view.Directory == DesktopPorts.Exhausted && old?.Directory != view.Directory)
            Record(EventCode.DesktopExhausted, Severity.Warn);
        if (frp.UnexpectedExit) Record(EventCode.ProcessExit, Severity.Error);
        if (old?.Network != view.Network)
        {
            var (code, level) = view.Network switch
            {
                "FRP 已连接" => (EventCode.Connected, Severity.Info),
                "FRP 登录或注册中" => (EventCode.Connecting, Severity.Debug),
                "FRP 认证失败，请核对服务器令牌" => (EventCode.AuthFailed, Severity.Error),
                _ => (EventCode.Disconnected, Severity.Warn)
            };
            Record(code, level);
        }
        if (old?.Network == view.Network && view.Network is "FRP 认证失败，请核对服务器令牌" or "FRP 服务器不可达，请核对地址、端口和网络")
        {
            bool auth = view.Network.StartsWith("FRP 认证");
            Record(auth ? EventCode.AuthFailed : EventCode.Disconnected, auth ? Severity.Error : Severity.Warn);
        }
        if (view.Settings.Publish && view.Network == "FRP 已连接" && view.Devices[0].Port > 0 &&
            view.Devices[0].Desktop is "已发布" or "发布失败" &&
            (old?.Settings.Publish != true || old.Devices[0].Desktop != view.Devices[0].Desktop))
        {
            bool ready = view.Devices[0].Desktop == "已发布";
            Record(ready ? EventCode.ShareReady : EventCode.ShareFailed, ready ? Severity.Info : Severity.Error);
        }
        if (old?.Directory != view.Directory || view.Network == "FRP 已连接" && view.Directory is "主控暂不可达，等待主控上线" or "设备名单同步中断，正在重试")
        {
            if (view.Directory is "设备名单已同步" or "本机是主控") Record(EventCode.Synced);
            else if (view.Directory == "设备名单同步中断，正在重试") Record(EventCode.SyncRetry, Severity.Warn);
            else if (view.Directory != "等待连接") Record(EventCode.SyncLost, Severity.Warn);
        }
        var before = old?.Devices.ToDictionary(x => x.Id);
        foreach (var row in view.Devices)
        {
            var prior = before?.GetValueOrDefault(row.Id);
            if (row.ReplacementId != null && row.ReplacementId != prior?.ReplacementId)
                Record(EventCode.RejoinPending, peer: row.Id);
            if (prior == null && old != null) Record(EventCode.Registered, peer: row.Id, value: row.Port);
            if (!row.Self && prior?.Status != row.Status)
                Record(row.Live ? EventCode.PeerOnline : row.Status == "离线" ? EventCode.PeerOffline : EventCode.PeerUnknown,
                    row.Status == "状态未知" ? Severity.Warn : Severity.Info, row.Id);
            if (prior != null && prior.Port != row.Port) Record(EventCode.PortChanged, peer: row.Id, value: row.Port);
            if (row.PortUpdate == PortUpdateStatus.Confirmed && prior?.PortUpdate != row.PortUpdate)
                Record(EventCode.PortConfirmed, peer: row.Id, value: row.Port);
            if (row.OutsideRange && prior?.OutsideRange != true)
                Record(EventCode.RestrictedPort, Severity.Warn, row.Id, row.Port);
            else if (!row.OutsideRange && row.PortConflict && prior?.Detail != row.Detail)
                Record(EventCode.PortConflict, Severity.Error, row.Id, row.LocalPort);
        }
    }
}
