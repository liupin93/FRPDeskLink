using System.ComponentModel;
using System.Globalization;
using System.Windows.Data;

namespace DeskLink;

internal enum LanguageChoice { System, Chinese, English }

// One binding source for both WPF windows, including columns and data templates.
public sealed class TrExtension : Binding
{
    public TrExtension(string key) : base($"[{key}]")
    {
        Source = Ui.Strings;
        Mode = BindingMode.OneWay;
    }
}

internal sealed partial class Ui : INotifyPropertyChanged
{
    private static readonly CultureInfo WindowsLanguage = CultureInfo.CurrentUICulture;
    internal const string PreferenceFile = "ui-language.txt";
    internal static Ui Strings { get; } = new();
    internal static LanguageChoice Choice { get; private set; }
    internal static bool English { get; private set; }
    public event PropertyChangedEventHandler? PropertyChanged;
    public string this[string key] => L(key);

    internal static void Load(string root)
    {
        string? saved = null;
        try { saved = File.ReadAllText(Path.Combine(root, PreferenceFile)).Trim(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        Use(saved switch { "zh" => LanguageChoice.Chinese, "en" => LanguageChoice.English, _ => LanguageChoice.System });
    }

    internal static void Save(string root, LanguageChoice choice)
    {
        var path = Path.Combine(root, PreferenceFile);
        if (choice == LanguageChoice.System) File.Delete(path);
        else
        {
            string temp = path + ".next";
            try
            {
                File.WriteAllText(temp, choice == LanguageChoice.Chinese ? "zh" : "en");
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        }
        Use(choice);
    }

    internal static bool IsEnglish(LanguageChoice choice, CultureInfo windows) => choice switch
    {
        LanguageChoice.Chinese => false,
        LanguageChoice.English => true,
        _ => windows.TwoLetterISOLanguageName != "zh"
    };
    internal static void Use(LanguageChoice choice)
    {
        Choice = choice;
        English = IsEnglish(choice, WindowsLanguage);
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(English ? "en-US" : "zh-CN");
        Strings.PropertyChanged?.Invoke(Strings, new PropertyChangedEventArgs("Item[]"));
    }
    internal static string L(string key, params object?[] args)
    {
        var pair = Labels[key];
        string text = English ? pair.En : pair.Zh;
        return args.Length == 0 ? text : string.Format(CultureInfo.InvariantCulture, text, args);
    }

    private static readonly Dictionary<string, (string Zh, string En)> Labels = new()
    {
        ["Exit"] = ("退出程序", "Exit"),
        ["Devices"] = ("设备", "Devices"),
        ["Settings"] = ("设置", "Settings"),
        ["About"] = ("关于", "About"),
        ["AppDescription"] = ("基于 FRP 的远程桌面管理工具", "Remote desktop management powered by FRP"),
        ["DeveloperInfo"] = ("开发者信息", "Developer Information"),
        ["Developer"] = ("开发者", "Developer"),
        ["Email"] = ("联系邮箱", "Email"),
        ["CopyEmail"] = ("复制邮箱地址", "Copy email address"),
        ["EmailCopied"] = ("邮箱已复制", "Email copied"),
        ["ProjectLinks"] = ("项目地址", "Project Links"),
        ["OpenSourceLicense"] = ("开源许可", "Open Source License"),
        ["BrowserFailed"] = ("无法打开链接，请检查默认浏览器设置。", "Could not open the link. Check your default browser settings."),
        ["DeviceList"] = ("设备列表", "Devices"),
        ["Computer"] = ("机器名", "Device"),
        ["Status"] = ("连接状态", "Status"),
        ["Port"] = ("访问端口", "Port"),
        ["Address"] = ("连接地址", "Address"),
        ["Action"] = ("操作", "Action"),
        ["Detail"] = ("设备详情", "Device details"),
        ["MapOnly"] = ("仅修改这台电脑的本地映射", "Change the mapping on this PC only"),
        ["PublishedPort"] = ("对外访问端口", "Access port"),
        ["LocalPort"] = ("本地映射端口", "Local port"),
        ["LocalEntry"] = ("本机访问入口", "Local access"),
        ["SavePort"] = ("保存端口", "Save port"),
        ["CopyAddress"] = ("复制地址", "Copy address"),
        ["Remove"] = ("移除设备", "Remove"),
        ["Save"] = ("保存设置", "Save settings"),
        ["Cancel"] = ("取消", "Cancel"),
        ["Import"] = ("导入 FRP 配置", "Import FRP config"),
        ["MakeOwner"] = ("将本机设为主控", "Use this PC as the controller"),
        ["RemovedDevices"] = ("已移除设备", "Removed devices"),
        ["DeviceId"] = ("设备标识", "Device ID"),
        ["Allow"] = ("解除", "Allow"),
        ["LocalData"] = ("本机数据", "Local data"),
        ["UserDirectory"] = ("当前 Windows 用户的数据目录", "Data folder for this Windows user"),
        ["DataPath"] = ("本机数据目录", "Local data folder"),
        ["Clear"] = ("清除本机数据并退出…", "Clear local data and exit…"),
        ["ConfirmClear"] = ("确认清除本机数据并退出？", "Clear local data and exit?"),
        ["ClearInfo"] = ("将移除开机任务和登录启动项，断开连接并删除本机的服务器凭据、设备身份、名单、端口、语言偏好和备份。下次启动需要重新配置。", "This removes both startup entries, disconnects sessions and deletes saved credentials, device identity, device list, ports, language preference and backups. You will need to set up this PC again."),
        ["ClearOwner"] = ("这台电脑是主控。清理会删除它保存的组内登记名单和移除记录，原有设备可能需要重新登记。", "This PC is the controller. Clearing its device list and removal history may require other PCs to register again."),
        ["ClearNow"] = ("确认清除并退出", "Clear and exit"),
        ["Server"] = ("FRP 服务器", "FRP server"),
        ["ServerAddress"] = ("服务器地址", "Server address"),
        ["ServerPort"] = ("服务器端口", "Server port"),
        ["Token"] = ("认证令牌", "Authentication token"),
        ["Discover"] = ("同一服务器及认证设置的客户端会自动发现。", "PCs using the same server and credentials discover each other automatically."),
        ["Protocol"] = ("传输协议", "Transport"),
        ["UseTLS"] = ("使用 TLS 加密", "Use TLS encryption"),
        ["LocalSettings"] = ("本机设置", "This PC"),
        ["UniqueName"] = ("唯一机器名", "Unique device name"),
        ["LocalId"] = ("本机设备标识", "Device ID"),
        ["CopyIdHint"] = ("可选中并复制，用来核对已移除设备", "Copy this ID to identify a removed device."),
        ["StartPort"] = ("起始分配端口", "Starting port"),
        ["StartHint"] = ("用于首次分配。已公布的端口可在设备列表中修改。", "Used for initial assignments. Change an existing port in Devices."),
        ["Auto"] = ("开机自启动", "Start at boot"),
        ["DisableOld"] = ("关闭旧版登录启动", "Turn off legacy sign-in startup"),
        ["Publish"] = ("允许其他设备连接本机桌面", "Share this desktop with the group"),
        ["LocalRdp"] = ("本机 RDP 服务", "Windows Remote Desktop"),
        ["Target"] = ("Windows 桌面实际监听端口", "Windows RDP listening port"),
        ["Reading"] = ("正在读取连接状态", "Checking connection"),
        ["Minimize"] = ("最小化到托盘", "Minimize to tray"),
        ["TrayTitle"] = ("FRPDeskLink 托盘状态", "FRPDeskLink tray status"),
        ["OtherOnline"] = ("其他在线设备", "Other PCs online"),
        ["Manage"] = ("打开管理窗口", "Open FRPDeskLink"),
        ["QuitTray"] = ("退出并断开连接", "Exit and stop connections"),
        ["TrayExit"] = ("退出", "Exit"),
        ["TrayClient"] = ("客户端", "Client"),
        ["TrayControllerLost"] = ("主控暂不可达", "Controller unavailable"),
        ["TrayRetry"] = ("FRP 已连接，正在自动重试。", "FRP connected. Retrying the controller."),
        ["TrayRegister"] = ("FRP 已连接，主控上线后将自动登记。", "FRP connected. Registration will start when the controller is online."),
        ["TraySync"] = ("设备同步异常", "Device sync issue"),
        ["TrayReview"] = ("等待主控核对身份", "Waiting for ID review"),
        ["TrayAuth"] = ("认证失败", "Authentication failed"),
        ["TrayCheckToken"] = ("请在设置中核对服务器令牌。", "Check the server token in Settings."),
        ["TrayUnreachable"] = ("服务器不可达", "Server unreachable"),
        ["TrayCheckServer"] = ("请检查服务器地址、端口和网络。", "Check the server address, port and network."),
        ["TrayShareFailed"] = ("本机桌面未发布", "Desktop not shared"),
        ["TrayCheckSharing"] = ("FRP 已连接，请在管理窗口检查发布状态。", "FRP connected. Check desktop sharing in the main window."),
        ["Follow"] = ("跟随系统", "Use system language"),
        ["LanguageHint"] = ("选择后立即保存，无需连接服务器。", "Saved immediately, even without a server connection."),
        ["LanguageSaved"] = ("显示语言已保存。", "Display language saved."),
        ["LanguageFailed"] = ("无法保存语言设置。", "Could not save the language preference."),
        ["ThisOwner"] = ("本机 · 主控", "This PC · Controller"),
        ["ThisPc"] = ("本机", "This PC"),
        ["Controller"] = ("主控", "Controller"),
        ["PortPending"] = ("端口待确认", "Port pending"),
        ["Pending"] = ("待登记", "Pending"),
        ["OtherUsage"] = ("在对方电脑使用", "Use on other PCs"),
        ["LocalConflict"] = ("本地端口冲突", "Port in use"),
        ["LocalUsage"] = ("在本机使用", "Use on this PC"),
        ["Edit"] = ("修改端口", "Edit port"),
        ["Resolve"] = ("处理冲突", "Resolve"),
        ["Attempt"] = ("尝试连接", "Try again"),
        ["Connect"] = ("远程桌面", "Connect"),
        ["NotShared"] = ("未开放桌面", "Private"),
        ["Legacy"] = ("旧版设备", "Legacy device"),
        ["TrayWait"] = ("等待主控", "Waiting for controller"),
        ["Connected"] = ("已连接", "Connected"),
        ["Connecting"] = ("连接中", "Connecting"),
        ["Disconnected"] = ("未连接", "Offline"),
        ["Unknown"] = ("未知", "Unknown"),
        ["Count"] = ("{0} 台", "{0}"),
        ["CleanupFailed"] = ("清理未完成。请核对数据目录后重试。\n{0}", "Cleanup failed. Check the data folder and try again.\n{0}"),
        ["ExitFailed"] = ("退出时遇到错误。", "Could not exit cleanly."),
        ["NoRemoved"] = ("当前没有已移除的设备。", "No removed devices."),
        ["RemovedHelp"] = ("共 {0} 台。点击行末的「解除」允许该设备重新连接。", "Removed devices ({0}). Select Allow to let a device reconnect."),
        ["RoleNew"] = ("每组只需在一台电脑上勾选。普通客户端留空，保存后会等待主控上线并自动登记。", "Select this on one PC per group. Other PCs wait for the controller and register automatically."),
        ["RoleOwner"] = ("本机是主控，负责设备登记、端口分配和移除管理。", "This PC is the controller. It registers devices, assigns ports and manages removals."),
        ["RoleRemoved"] = ("本机已被移除，等待主控重新允许。", "This PC was removed. Waiting for the controller to allow it again."),
        ["RoleMember"] = ("本机是普通客户端，主控为 {0}。", "This PC is a client managed by {0}."),
        ["KnownController"] = ("已登记的主控", "the registered controller"),
        ["HomeEdition"] = ("Windows 家庭版不提供内置远程桌面主机。", "Windows Home cannot host Remote Desktop sessions."),
        ["RdpDisabled"] = ("Windows 远程桌面当前已关闭。", "Windows Remote Desktop is off."),
        ["RdpPort"] = ("Windows 配置的 RDP 端口为 {0}。", "Windows is configured to use RDP port {0}."),
        ["EnableBoot"] = ("保存后创建 Windows 开机任务，无需登录即可上线。需管理员确认。", "Save to start before sign-in using Task Scheduler. Administrator approval required."),
        ["DisableBoot"] = ("保存后移除开机任务和登录启动项，当前连接保持。", "Save to remove both startup entries. Active connections stay open."),
        ["DisableLogin"] = ("保存后将关闭旧版登录启动。", "Save to turn off startup at sign-in."),
        ["KeepToken"] = ("令牌留空时沿用原值。", "Leave blank to keep the saved token."),
        ["EnterToken"] = ("请使用与主控相同的服务器和认证设置。", "Use the same server and credentials as the controller."),
        ["Allowed"] = ("已解除 {0}（{1}）的移除限制。对方上线后会自动登记。", "{0} ({1}) can rejoin. It will register when online."),
        ["Configure"] = ("请先在设置中填写服务器信息。", "Enter the server details in Settings first."),
        ["AwaitAllow"] = ("等待主控重新允许本机。", "Waiting for the controller to allow this PC again."),
        ["AwaitPort"] = ("主控上线并完成登记后，将显示分配的访问端口。", "The access port will appear after the controller registers this PC."),
        ["RejoinPending"] = ("待确认重新登记", "Review registration"),
        ["RejoinReview"] = ("核对身份", "Review ID"),
        ["RejoinId"] = ("请在主控点击「核对身份」。本机新标识的前 12 位为 {0}。", "Select Review ID on the controller. This PC’s new ID starts with {0}."),
        ["RejoinPrompt"] = ("有设备申请以「{0}」重新登记，并沿用端口 {1}。\n\n请核对对方「设置 → 本机设备标识」的前 12 位是否为 {2}。\n确认后，旧标识将失效。仅在标识一致且你认可这台设备时继续。\n\n确认重新登记吗？", "A device wants to register again as {0} on port {1}.\n\nOn that PC, check that Settings → Device ID starts with {2}.\nApproving retires the old ID. Proceed only if the ID matches and you recognize the device.\n\nApprove registration?"),
        ["Range"] = ("请输入 1–65535 之间的端口。", "Enter a port from 1 to 65535."),
        ["BusyPort"] = ("端口 {0} 已由 {1} 使用，原端口仍有效。", "{1} already uses port {0}. Your previous port is still active."),
        ["Reserved"] = ("此端口已被本机桌面或旧 FRP 入口保留。", "This port is reserved for local RDP or an existing FRP mapping."),
        ["AwaitConfirm"] = ("已保存，等待对方重启 FRP 并确认新端口。", "Saved. Waiting for the other PC to restart FRP and confirm the port."),
        ["Confirmed"] = ("对方已确认使用端口 {0}。再次修改会重启对方的 FRP。", "The other PC confirmed port {0}. Another change will restart its FRP client."),
        ["RestartHint"] = ("保存后，对方将重启 FRP，现有连接会短暂中断。离线设备会在上线后应用。", "Saving restarts FRP on the other PC and briefly interrupts its connections. Offline PCs apply changes when they reconnect."),
        ["SelfAddress"] = ("其他电脑通过 127.0.0.1:{0} 连接 {1}。", "On other PCs, use 127.0.0.1:{0} to connect to {1}."),
        ["PeerAddress"] = ("在这台电脑上使用 {0} 连接 {1}。", "On this PC, use {0} to connect to {1}."),
        ["Integer"] = ("端口需要填写整数。", "Enter a whole number for the port."),
        ["Reenter"] = ("更换服务器地址时请重新填写认证令牌。", "Re-enter the token when changing the server address or port."),
        ["SavedConnection"] = ("连接设置已保存。{0}", "Connection settings saved. {0}"),
        ["BootEnabled"] = ("已启用开机任务，下次开机起无需登录即可上线。", "Boot task enabled. This PC will connect before sign-in on the next boot."),
        ["BootDisabled"] = ("已关闭开机自启动。", "Start at boot turned off."),
        ["Saved"] = ("设置已保存。", "Settings saved."),
        ["ImportTitle"] = ("导入服务器配置", "Import server settings"),
        ["ReadFile"] = ("配置引用了以下令牌文件，是否读取？\n{0}", "Read the token file referenced by this configuration?\n{0}"),
        ["Imported"] = ("已读取服务器设置，保留 {0} 个旧端口。保存后生效。", "Imported server settings. Reserved ports from the file ({0}) will take effect when saved."),
        ["InvalidConfig"] = ("配置字段格式无效。", "Invalid configuration value."),
        ["DuplicateSetting"] = ("配置项 {0} 重复，请只保留一项。", "Duplicate setting “{0}”. Keep only one entry."),
        ["InvalidServerPort"] = ("服务器端口 serverPort 必须是 1–65535 之间的整数。", "Set serverPort to a whole number from 1 to 65535."),
        ["TokenFileMissing"] = ("找不到令牌文件，请检查配置中的文件路径。", "Token file not found. Check the path in the configuration."),
        ["AccessDenied"] = ("访问被拒绝，请检查当前账户的权限。", "Access denied. Check your account permissions."),
        ["FileMissing"] = ("找不到所需的文件或目录，请检查路径。", "Required file or folder not found. Check the path."),
        ["FileBusy"] = ("文件正在使用中，请关闭占用它的程序后重试。", "File in use. Close the program using it and try again."),
        ["DiskFull"] = ("磁盘空间不足，请释放空间后重试。", "Not enough disk space. Free up space and try again."),
        ["FileIO"] = ("无法读写文件，请检查路径和访问权限。", "Could not read or write the file. Check the path and permissions."),
        ["NetworkFailure"] = ("网络连接失败，请检查网络和服务器设置。", "Connection failed. Check the network and server settings."),
        ["Timeout"] = ("操作超时，请稍后重试。", "The operation timed out. Try again later."),
        ["Canceled"] = ("操作已取消。", "Operation canceled."),
        ["ProtectedData"] = ("无法处理受保护的数据，请检查 Windows 账户和设备数据。", "Could not process protected data. Check the Windows account and device data."),
        ["InvalidData"] = ("数据格式无效或内容不完整。", "The data is invalid or incomplete."),
        ["ClipboardBusy"] = ("剪贴板正忙，请稍后重试。", "The clipboard is busy. Try again later."),
        ["UnexpectedError"] = ("操作失败，请重试。错误代码 {0}。", "The operation failed. Try again. Error code {0}."),
        ["UnknownMessage"] = ("无法识别收到的消息，请检查双方的程序版本。", "Unrecognized message. Check the app versions on both PCs."),
        ["LoginFailed"] = ("新服务器登录失败，原设置已保留。", "Server login failed. Previous settings kept."),
        ["Assigned"] = ("已为 {0} 登记新端口 {1}。", "Assigned port {1} to {0}."),
        ["PortSaved"] = ("端口已保存。", "Port saved."),
        ["PeerPrivate"] = ("对方尚未允许连接本机桌面。", "The other PC has not shared its desktop."),
        ["Copied"] = ("连接地址已复制。", "Address copied."),
        ["RemovePrompt"] = ("从所有设备的名单移除 {0}？收到更新的设备会断开连接并释放映射。", "Remove {0} from the group? Each PC will disconnect from this device and release its mappings when it receives the update."),
        ["RemoveTitle"] = ("移除设备", "Remove device"),
        ["SetupFailed"] = ("计划任务设置失败。", "Could not configure the scheduled task."),
        ["StartupFailed"] = ("无法启动客户端。", "Could not start FRPDeskLink."),
        ["CheckUpdate"] = ("检查更新", "Check for updates"),
        ["CheckingUpdate"] = ("正在检查…", "Checking…"),
        ["UpToDate"] = ("已是最新版本", "Up to date"),
        ["UpdateOffline"] = ("检查失败，重试", "Check failed · Retry"),
        ["NewVersion"] = ("新版本 {0}", "New version {0}"),
        ["GetUpdate"] = ("更新并重启", "Update & restart"),
        ["FullPrompt"] = ("分包下载失败，改为下载 {0} 完整包（约 {1} MiB）？", "Download failed. Get the full {0} ZIP (about {1} MiB)?"),
        ["FullHint"] = ("包含主程序、.NET 和 frpc，验签后重启。", "Includes the app, .NET and frpc. Restarts after verification."),
        ["FullGroup"] = ("通过组内设备获取完整包，验签后重启。", "Relay the full ZIP through the group and restart after verification."),
        ["FullButton"] = ("下载完整包", "Get full ZIP"),
        ["DownloadRuntime"] = ("下载 .NET", "Getting .NET"),
        ["DownloadFrpc"] = ("下载 frpc", "Getting frpc"),
        ["DownloadFull"] = ("下载完整包", "Full download"),
        ["DownloadApp"] = ("下载主程序", "Getting app"),
        ["RepairNeeded"] = ("组件文件缺失或损坏。请关闭程序，运行 tools\\Maintenance.exe 修复。", "Missing or damaged files. Close the app and run tools\\Maintenance.exe to repair."),
        ["UpdateWarning"] = ("验签后重启，当前远程连接会中断。旧开机任务仅在首次迁移时需要提前授权。", "Restart after signature verification. Remote sessions disconnect. Legacy boot tasks need one-time approval before restart."),
        ["PreparingBoot"] = ("准备开机更新", "Preparing startup"),
        ["LegacyWorker"] = ("旧后台仍在写入明文配置。请在本机保存开机设置，退出程序后重新打开。", "The old worker still writes a plaintext config. Save startup settings locally, then exit and reopen the app."),
        ["UpdateConnecting"] = ("正在确认 FRP 连接，超时将自动恢复旧版。", "Checking FRP connectivity. A timeout restores the previous version."),
        ["UpdateBootFailed"] = ("已恢复桌面程序 {0}。开机副本恢复失败，请检查开机任务。", "Restored desktop app {0}. Check the startup task because its rollback failed."),
        ["Measuring"] = ("正在测速", "Testing sources"),
        ["Downloading"] = ("正在下载", "Downloading"),
        ["Verifying"] = ("正在校验", "Verifying"),
        ["Installing"] = ("正在重启", "Restarting"),
        ["CancelDownload"] = ("点击取消", "Click to cancel"),
        ["UpdateRetry"] = ("重试更新", "Retry update"),
        ["AssistCheck"] = ("是否请组内设备帮忙检查更新？", "Ask another PC to check for updates?"),
        ["AssistUpdate"] = ("是否请组内设备帮忙下载 {0}？", "Ask another PC to download {0}?"),
        ["AssistCheckHint"] = ("自动选择在线设备查询官方版本信息，不会下载或重启。", "An online PC will check the official release list. No download or restart."),
        ["AssistUpdateHint"] = ("自动选择在线设备转发官方更新包。本机验签后重启，当前远程连接会断开。", "An online PC will relay the official ZIP. This PC verifies it and restarts, disconnecting remote sessions."),
        ["AssistCheckButton"] = ("通过组内检查", "Check via group"),
        ["AssistUpdateButton"] = ("通过组内更新", "Update via group"),
        ["AssistedBy"] = ("正在通过 {0} 下载，点击取消。", "Downloading via {0}. Click to cancel."),
        ["AssistMissing"] = ("暂无可协助的在线设备，分包协助需要双方使用 1.7.5 或更高版本。", "No compatible PC online. Component downloads require 1.7.5 or later on both PCs."),
        ["AssistSource"] = ("组内设备", "Group PC"),
        ["Assisting"] = ("正在帮 {0} 下载更新", "Downloading an update for {0}"),
        ["UpdateChanged"] = ("可用版本已变更，请确认新版本后再更新。", "The available version changed. Review it before updating."),
        ["UpdateLookupFailed"] = ("无法获取发布目录，请检查网络和系统代理。", "Cannot read the release list. Check the network and Windows proxy."),
        ["UpdateLogin"] = ("要求登录或拒绝访问", "Sign-in required or access denied"),
        ["UpdateProxy"] = ("系统代理连接或认证失败", "Windows proxy connection or authentication failed"),
        ["UpdateTimeout"] = ("下载超时", "Download timed out"),
        ["UpdateNetwork"] = ("连接失败，请检查网络和系统代理", "Connection failed. Check the network and Windows proxy"),
        ["UpdateInvalid"] = ("文件不匹配", "Package mismatch"),
        ["UpdatePeerFailed"] = ("组内设备暂时无法获取此更新，请稍后重试。", "The group could not retrieve the update. Try again later."),
        ["UpdateReadOnly"] = ("无法写入程序目录。请将完整发布包解压到有写入权限的目录。", "Extract the full package to a folder where you have write access."),
        ["UpdateRejected"] = ("更新包校验失败，已保留当前版本。", "Package verification failed. Your current version was kept."),
        ["UpdateFailed"] = ("更新下载或准备失败，请检查网络、目录权限和磁盘空间后重试。", "Could not prepare the update. Check the network, folder permissions and free disk space."),
        ["UpdateRestored"] = ("更新未完成，已恢复 {0}。请检查网络连接和文件占用情况。", "Restored {0}. Check the network connection and locked files."),
        ["UpdateComplete"] = ("已更新到 {0}。", "Updated to {0}."),
    };
}
