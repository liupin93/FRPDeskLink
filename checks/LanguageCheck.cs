using DeskLink;
using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

internal static partial class Checks
{
    private static void CheckLanguages(string workspace, string directory)
    {
        Directory.CreateDirectory(directory);
        bool English(string code, LanguageChoice choice = LanguageChoice.System) =>
            Ui.IsEnglish(choice, CultureInfo.GetCultureInfo(code));
        Ui.Load(directory);
        Must(Ui.Choice == LanguageChoice.System && !English("zh-CN") && !English("zh-TW") && !English("zh-HK") &&
            English("en-GB") && English("ja-JP"), "Windows display language and non-Chinese fallback");
        Must(English("zh-CN", LanguageChoice.English) && !English("en-US", LanguageChoice.Chinese), "manual setting overrides Windows");
        foreach (var choice in new[] { LanguageChoice.English, LanguageChoice.Chinese })
        {
            Ui.Save(directory, choice);
            Ui.Use(LanguageChoice.System);
            Ui.Load(directory);
            Must(Ui.Choice == choice && Ui.English == (choice == LanguageChoice.English), "restore preference " + choice);
        }
        Ui.Save(directory, LanguageChoice.System);
        Must(!File.Exists(Path.Combine(directory, Ui.PreferenceFile)), "restore system language");
        File.WriteAllText(Path.Combine(directory, Ui.PreferenceFile), "unknown");
        Ui.Load(directory);
        Must(Ui.Choice == LanguageChoice.System, "invalid preference falls back to Windows");
        Ui.Save(directory, LanguageChoice.English);
        Must(Ui.Message("端口 7001 已由 工作站 使用，原端口仍然有效。").Contains("工作站 already uses port 7001") &&
            Ui.Message("对端 RDP 未监听，请检查远程桌面设置和实际 RDP 端口。").StartsWith("RDP is not listening") &&
            Ui.Message("新服务器未通过登录验证。FRP 认证失败，请核对服务器令牌。原设置已保留。").Contains("FRP authentication failed"),
            "localized protocol messages preserve names and ports");
        CheckTranslations(workspace);
        CheckErrorLanguages(directory);
        CheckTrayMessages();
        foreach (var language in new[] { LanguageChoice.English, LanguageChoice.Chinese })
        {
            Ui.Use(language);
            var row = new DeviceRow("A","A",true,true,7001,7001,"在线","已发布","",true,PortUpdateStatus.None)
                { Recovering = true, Usage = DesktopUsage.Outgoing };
            var status = new Snapshot("A",new("A"),new("localhost",7000,"test"),"FRP 已连接","本机是主控",true,false,[row],[],"A")
                { Recovery = new(PortProblem.Visitor, 6550, "other.exe") };
            var tray = TrayStatus.From(status);
            Must(tray.HoverText().Contains(Ui.L("Recovering")) && tray.Detail.Contains("other.exe") &&
                row.Connection.Contains(Ui.L("DesktopOutgoing")) && row.Connection.Contains(Ui.L("Recovering")) &&
                Ui.Message(DesktopPorts.Range).Contains("7001") && Ui.Message(DesktopPorts.Range).Contains("7999"),
                "internal conflict, desktop activity and bilingual tray " + language);
        }
        Storage.ClearProfile(directory, () => { });
        Must(!Directory.Exists(directory), "profile cleanup clears preference");
        Ui.Use(LanguageChoice.Chinese);
    }

    private static void CheckTrayMessages()
    {
        DeviceRow local = new("A", "WORK-A", true, true, 7001, 7001, "在线", "未开启共享", "", true, PortUpdateStatus.None);
        Must(new Response().ReportedSharing == SharingState.Unknown &&
            new Response(Published: true).ReportedSharing == SharingState.Shared &&
            new Response { Sharing = SharingState.Failed }.ReportedSharing == SharingState.Failed, "legacy and explicit sharing reports");
        Snapshot view = new("A", new(local.Name), new("localhost", 7000, ""), "FRP 已连接", "本机是主控", true, false, [local], [], "A");
        foreach (var choice in new[] { LanguageChoice.English, LanguageChoice.Chinese })
        {
            Ui.Use(choice);
            var remote = local with { Self = false, Usage = DesktopUsage.Outgoing, Desktop = "发布状态未知" };
            Must(remote.CanAct && remote.Action == Ui.L("Attempt") &&
                remote.Connection == (Ui.English ? "Online · Using remote desktop" : "在线 · 正在远程连接") &&
                (remote with { Usage = DesktopUsage.None }).Connection == Ui.Message("在线") &&
                (remote with { Live = false }).UsageText == "" &&
                !(remote with { Desktop = "未发布" }).CanAct,
                "desktop activity and reverse sharing are independent " + choice);
            var incoming = local with { Usage = DesktopUsage.Incoming, PortUpdate = PortUpdateStatus.Pending };
            var inUse = TrayStatus.From(view with { Devices = [incoming, remote] });
            Must(inUse.Usage == (Ui.English ? "Desktop in use" : "桌面正被使用") &&
                inUse.HoverText().Contains(inUse.Usage) && incoming.Connection.Contains(Ui.L("PortPending")) &&
                incoming.Connection.Contains(inUse.Usage) && !inUse.HoverText().Contains(remote.UsageText),
                "local tray activity and pending port stay visible together " + choice);
            var ready = TrayStatus.From(view);
            var failed = local with { Desktop = "发布失败", Self = false };
            Must(!failed.CanAct && failed.StatusLine == (Ui.English ? "Online · Failed to share" : "在线 · 发布失败") &&
                local.StatusLine == (Ui.English ? "Online · Sharing off" : "在线 · 未开启共享"), "sharing states in both languages");
            var sharing = TrayStatus.From(view with { Settings = new(local.Name, Publish: true), Devices = [failed with { Self = true }] });
            var login = TrayStatus.From(view with { Network = "FRP 认证失败，请核对服务器令牌" });
            var review = TrayStatus.From(view with { Owner = false, Directory = Agent.RejoinRequested, Devices = [local with { Port = 0 }] });
            Must(ready.Label == Ui.L("Connected") && ready.Count == Ui.L("Count", 0) && ready.Detail == "" &&
                sharing.Label == Ui.L("TrayShareFailed") && sharing.Accent != ready.Accent &&
                login.Label == Ui.L("TrayAuth") && login.Detail == Ui.L("TrayCheckToken") && login.Count == Ui.L("Unknown") &&
                review.Label == Ui.L("TrayReview") && review.Detail == Ui.Message(Agent.RejoinRequested),
                "tray distinguishes zero peers, sharing, authentication and review " + choice);
            var lost = TrayStatus.From(view with { Network = "后台连接中断", Directory = "未收到后台响应，请重新打开程序",
                Settings = new(string.Concat(Enumerable.Repeat("💻", 24))) });
            string text = lost.HoverText();
            Must(text.Length <= 127 && text.Contains(lost.Role) && text.Contains(lost.Label) && text.EndsWith(lost.Count) &&
                string.Concat(text.EnumerateRunes()) == text, "long Unicode tray identity preserves status and count " + choice);
            var id = Guid.NewGuid();
            var profile = new ProfileSummary(id, "Lab", local.Id, view.Server!, view.Settings, true, 1);
            var active = view with { Profiles = [profile], ActiveId = id };
            var helper = TrayStatus.From(active with { Assisting = ["OFFICE-B"] });
            Must(helper.HoverText().Contains(Ui.L("TrayHelping")) && !helper.HoverText().Contains("OFFICE-B") &&
                helper.Assistance.Contains("OFFICE-B"), "tray hover indicates assistance without listing peers " + choice);
            var idle = active with { ActiveId = Guid.Empty, Server = null, Devices = [], Network = "已停用" };
            var empty = TrayStatus.From(idle with { Profiles = [] });
            var stopped = TrayStatus.From(idle);
            Must(empty.Label == Ui.L("NoServers") && empty.HoverText().Contains(Ui.L("TrayAddServer")) &&
                stopped.Label == Ui.Message("未启用服务器") && stopped.HoverText().Contains(Ui.L("GoServers")) &&
                stopped.Count == "" && !stopped.HoverText().Contains("Lab") && !empty.HoverText().Contains(Ui.L("OtherOnline")),
                "tray distinguishes first use from all servers disabled " + choice);
            var controller = TrayStatus.From(active with { Directory = "主控登记入口未就绪，请检查是否已有主控在线" });
            var sync = TrayStatus.From(active with { Owner = false, Directory = "设备名单同步中断，正在重试" });
            Must(controller.Connection.Tone == ConnectionTone.Failed && controller.Label == Ui.L("ControllerFailed") &&
                controller.HoverText().Contains(controller.Label) && sync.Connection.Tone == ConnectionTone.Warning &&
                sync.Label == Ui.L("TraySync") && sync.Detail == Ui.Message("设备名单同步中断，正在重试"),
                "controller registration failure differs from interrupted roster sync " + choice);
            var longNames = TrayStatus.From(active with { Profiles = [profile with { Alias = string.Concat(Enumerable.Repeat("🌏", 24)) }],
                Settings = new(lost.Name) });
            string hover = longNames.HoverText();
            Must(hover.Length <= 127 && hover.Contains("🌏") && hover.Contains("💻") &&
                hover.Contains(longNames.Role) && hover.EndsWith(longNames.Count) && string.Concat(hover.EnumerateRunes()) == hover,
                "tray keeps both names and role within the tooltip limit " + choice);
            var activeHover = (longNames with { Usage = Ui.L("DesktopBoth"), Assistance = "PC" }).HoverText();
            Must(activeHover.Length <= 127 && activeHover.Contains(Ui.L("DesktopBoth")) &&
                activeHover.Contains(Ui.L("TrayHelping")) && activeHover.EndsWith(longNames.Count) &&
                string.Concat(activeHover.EnumerateRunes()) == activeHover, "desktop use coexists with update assistance " + choice);
            var custom = active with { Profiles = [profile with { Alias = "默认服务器" }] };
            Must(TrayStatus.From(custom).ServerName == "默认服务器" && Ui.Message(Agent.DuplicateName).Contains(
                Ui.English ? "Servers → Manage → This PC" : "服务器 → 管理 → 本机设置"), "custom aliases and legacy conflict guidance " + choice);
        }
    }

    private static void CheckTranslations(string workspace)
    {
        static T Resource<T>(string name) => (T)typeof(Ui).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var labels = Resource<Dictionary<string, (string Zh, string En)>>("Labels");
        var messages = Resource<Dictionary<string, string>>("Messages");
        static bool Han(string text) => Regex.IsMatch(text, @"[\u4e00-\u9fff]");
        static string Slots(string text) => string.Join(",", Regex.Matches(text, @"\{\d+\}").Select(m => m.Value).Order());
        foreach (var (key, (zh, en)) in labels)
            if (!Han(zh) || Han(en) || string.IsNullOrWhiteSpace(en) || Slots(zh) != Slots(en))
                throw new Exception("Missing translation or inconsistent placeholders: " + key);
        Must(Enum.GetNames<ClientError>().Concat(Enum.GetNames<UpdateStep>())
            .Concat(Enum.GetNames<Severity>()).Concat(Enum.GetNames<EventCode>().Select(x => "Event" + x)).All(labels.ContainsKey),
            $"{labels.Count} bilingual resources, error codes and update steps");
        Must(messages.All(p => Han(p.Key) && !Han(p.Value) && p.Value.Length > 0 && Ui.Message(p.Key) == p.Value),
            $"{messages.Count} translated agent and legacy messages");

        foreach (string file in Directory.EnumerateFiles(Path.Combine(workspace, "src")))
        {
            if (Path.GetExtension(file) is not (".cs" or ".xaml")) continue;
            string source = File.ReadAllText(file);
            foreach (Match m in Regex.Matches(source, @"(?:\{ui:Tr |Ui\.L\("")(\w+)"))
                if (!labels.ContainsKey(m.Groups[1].Value)) throw new Exception("Missing UI resource: " + m.Value);
            // Flag new literal errors that would silently fall through to the generic message.
            foreach (Match m in Regex.Matches(source, @"(?:new \w+Exception\(|new(?: Response)?\(false, )""([^""\r\n]+)""(?=[,)])"))
                if (Han(m.Groups[1].Value) && Ui.Message(m.Groups[1].Value) == Ui.L("UnknownMessage"))
                    throw new Exception("Untranslated error: " + m.Groups[1].Value);
        }
        string[] dynamicMessages =
        [
            "本地端口 7003 已被 frpc.exe 占用，原端口仍有效。",
            "端口 7003 已由 PC-2 使用，原端口仍然有效。", "端口 7003 已由 PC-2 使用。", "端口 7003 已由本机其他入口保留。",
            "本地端口 7003 已由旧入口或桌面服务保留", "本地端口 7003 被占用或不可绑定", "本地端口 7003 已被占用，原端口仍有效。",
            "请核对数据目录中的 device.dat，它是链接、目录或只读文件。", "模板含暂不支持的设置：unexpected。原文件未修改。"
        ];
        var rules = Resource<(string Pattern, string Replacement)[]>("Parameterized");
        Must(rules.All(rule => dynamicMessages.Any(m => Regex.IsMatch(m, rule.Pattern))) &&
            dynamicMessages.All(m => !Han(Ui.Message(m)) && Ui.Message(m) != Ui.L("UnknownMessage")),
            "all dynamic translation rules have matching examples");
        Ui.Use(LanguageChoice.Chinese);
        Must(messages.Keys.Concat(dynamicMessages).All(m => Ui.Message(m) == m), "preserve original Chinese messages");
    }

    private static void CheckErrorLanguages(string directory)
    {
        string path = Path.Combine(directory, "errors.toml");
        Exception ImportFailure(string config, bool consent = true)
        {
            File.WriteAllText(path, config);
            try { TemplateImport.Read(path, _ => consent); }
            catch (Exception e) { return e; }
            throw new Exception("Invalid configuration accepted");
        }
        const string tokenFile = "auth.tokenSource.type='file'\nauth.tokenSource.file.path='missing.txt'";
        try
        {
            // Raise once, then display the same errors in both languages.
            var duplicate = ImportFailure("serverPort=1\nserverPort=2");
            var duplicateToken = ImportFailure("auth.token='hidden-value'\n[auth]\ntoken='other-value'");
            var ports = new[] { "0", "65536", "99999999999999999", "abc" }.Select(p => ImportFailure("serverPort=" + p)).ToArray();
            var missing = ImportFailure(tokenFile);
            var canceled = ImportFailure(tokenFile, false);
            var badValue = ImportFailure("auth.token='");
            foreach (var choice in new[] { LanguageChoice.English, LanguageChoice.Chinese })
            {
                Ui.Use(choice);
                Must(Ui.Error(duplicate) == Ui.L("DuplicateSetting", "serverPort") &&
                    Ui.Error(duplicateToken) == Ui.L("DuplicateSetting", "auth.token") &&
                    ports.All(e => Ui.Error(e) == Ui.L("InvalidServerPort")) && Ui.Error(badValue) == Ui.L("InvalidConfig") &&
                    Ui.Error(missing) == Ui.L("TokenFileMissing") && Ui.Error(canceled).Contains(Ui.English ? "canceled" : "已取消"),
                    "import errors, token file consent and no credential values " + choice);
                Must(Ui.Error(new Win32Exception(5)) == Ui.L("AccessDenied") &&
                    Ui.Error(new COMException("raw", unchecked((int)0x80070005))) == Ui.L("AccessDenied") &&
                    Ui.Error(new UnauthorizedAccessException()) == Ui.L("AccessDenied") &&
                    Ui.Error(new IOException("raw", unchecked((int)0x80070020))) == Ui.L("FileBusy") &&
                    Ui.Error(new FileNotFoundException()) == Ui.L("FileMissing") &&
                    Ui.Error(new System.Net.Sockets.SocketException(10061)) == Ui.L("NetworkFailure") &&
                    Ui.Error(new TimeoutException()) == Ui.L("Timeout"), "system errors " + choice);
                var unknown = new Exception("外部错误 / raw credential details");
                Must(Ui.Error(unknown) == Ui.L("UnexpectedError", $"0x{unknown.HResult:X8}") &&
                    Ui.Error(new Win32Exception(9999, "raw")) == Ui.L("UnexpectedError", "9999") &&
                    Ui.Error(new AgentReplyException(unknown.Message)) == Ui.L("UnknownMessage") &&
                    Ui.Error(new AgentReplyException("端口 7003 已由 PC-2 使用。")).Contains("PC-2") &&
                    Ui.Message(unknown.Message) == Ui.L("UnknownMessage") &&
                    Ui.Message("新服务器未通过登录验证。" + unknown.Message + "。原设置已保留。") == Ui.L("LoginFailed") &&
                    Ui.Message("桌面通道未确认，请检查对端发布状态或网络。").Contains(Ui.English ? "verify the desktop" : "桌面通道未确认"),
                    "localized fallback and legacy desktop error " + choice);
            }
        }
        finally { File.Delete(path); }
    }
}
