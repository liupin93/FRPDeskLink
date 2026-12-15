using System.Text.RegularExpressions;
namespace DeskLink;

internal sealed partial class Ui
{
    // Older peers and background processes send status and errors in Chinese.
    // Translate only at the display boundary, never the data used for decisions.
    private static readonly Dictionary<string, string> Messages = new(StringComparer.Ordinal)
    {
        ["TLS 握手失败，请检查证书和协议。"] = "TLS handshake failed. Check the certificate and protocol.",
        ["FRP 登录失败，请检查协议和认证设置。"] = "FRP login failed. Check the protocol and authentication settings.",
        ["已取消连接测试。"] = "Connection test cancelled.",
        ["连接测试超时。"] = "Connection test timed out.",
        ["服务器启动失败，已恢复之前的选择。"] = "Startup failed. Your previous server selection has been restored.",
        ["日志保留天数须为 1 至 99。"] = "Keep logs for 1 to 99 days.",
        ["已停用"] = "Disabled",
        ["未启用服务器"] = "No active server",
        ["当前服务器已变化，请重新操作。"] = "The active server changed. Please try again.",
        ["未找到服务器。"] = "Server not found.",
        ["请先停用服务器。"] = "Disable this server first.",
        ["服务器操作失败，请检查配置和数据目录。"] = "Server operation failed. Check your configuration and data folder.",
        ["地址或端口已变更，请重新输入认证令牌。"] = "Address or port changed. Enter the token again.",
        ["请重新测试服务器连接。"] = "Test this connection again.",
        ["请填写唯一的服务器名称，最多 48 个字符。"] = "Enter a unique server name up to 48 characters.",
        ["当前会话已变化，请重新确认。"] = "Active sessions changed. Confirm again.",
        ["等待连接"] = "Waiting for a connection",
        ["等待主控上线"] = "Waiting for controller",
        ["名单暂不可用，保留上次设备"] = "Device list unavailable. Showing saved devices.",
        ["本机是主控"] = "This PC is the controller",
        ["主控登记入口未就绪，请检查是否已有主控在线"] = "Registration is not ready. Check for another controller.",
        ["本机已被移除，等待主控重新允许"] = "Removed. Waiting for approval.",
        ["设备名单已同步"] = "Device list synced",
        ["设备名单同步中断，正在重试"] = "Device list sync interrupted. Retrying.",
        ["等待主控重新允许"] = "Waiting for approval",
        ["主控暂不可达，等待主控上线"] = "Controller unavailable. Waiting to reconnect.",
        ["请先设置服务器。"] = "Configure a server first.",
        ["设备未获准连接。"] = "This device is not authorized to connect.",
        ["此设备已被移除。"] = "This device was removed.",
        ["同名设备仍在线或刚刚连接，请稍候或修改机器名。"] = "A device with this name was recently active. Wait or change the name.",
        ["同名设备已被移除，请先在主控解除。"] = "A device with this name was removed. Allow it on the controller first.",
        [Agent.RejoinRequested] = "Review the device with this name on the controller to confirm registration.",
        [Agent.Replaced] = "This device ID was replaced. Use the newly registered client.",
        ["重新登记请求已变化或过期，请刷新后核对。"] = "The registration request changed or expired. Refresh and check again.",
        ["登记设备数已达 256 台。"] = "The group has reached the limit of 256 devices.",
        ["起始端口以上已没有可用端口。"] = "No ports are available at or above the starting port.",
        [DesktopPorts.Range] = "Desktop access ports must be between 7001 and 7999. STCP access ports from 8000 are reserved for FRPLINK.",
        [DesktopPorts.Start] = "Set the starting port to a value between 7001 and 7999 before assigning new ports.",
        [DesktopPorts.Exhausted] = "No available desktop access ports. Adjust the starting port.",
        [DesktopPorts.InternalExhausted] = "No available internal communication ports.",
        ["此设备未获准访问桌面。"] = "This device is not authorized to access the desktop.",
        ["对端 RDP 未监听，请检查远程桌面设置和实际 RDP 端口。"] = "RDP is not listening on the other PC. Check Remote Desktop and the RDP port on that PC.",
        ["上次连接桌面通道超时，请检查网络后重试。"] = "The last desktop connection timed out. Check your network and try again.",
        ["上次连接未通过身份验证，请检查双方的服务器和认证设置。"] = "Authentication failed. Check the server settings and credentials on both PCs.",
        ["上次未能建立桌面通道，请检查对端发布状态或网络。"] = "Could not open the desktop connection. Check desktop sharing and the network.",
        ["桌面通道未确认，请检查对端发布状态或网络。"] = "Could not verify the desktop connection. Check desktop sharing and the network.",
        ["已移除"] = "Removed",
        ["在线"] = "Online",
        ["离线"] = "Offline",
        ["状态未知"] = "Unknown",
        ["待设置"] = "Not set up",
        ["等待登记"] = "Registering",
        ["暂不可达"] = "Unavailable",
        ["已发布"] = "Shared",
        ["FRP 组件启动失败，已恢复原版本。"] = "FRP startup failed. The previous component was restored.",
        ["FRP 组件验证失败。"] = "FRP component verification failed.",
        ["FRP 组件版本无效，请重新选择。"] = "Invalid FRP component version. Choose another file.",
        ["未开启共享"] = "Sharing off",
        ["发布失败"] = "Failed to share",
        ["未发布"] = "Private",
        ["发布状态未知"] = "Sharing unknown",
        ["等待登记完成后再修改公布端口。"] = "Wait for registration to finish before changing the access port.",
        ["只有主控可以移除其他设备。"] = "Only the controller can remove other devices.",
        ["设备不存在。"] = "This device does not exist.",
        ["只有主控可以重新允许其他设备。"] = "Only the controller can allow removed devices to rejoin.",
        ["该设备已不在移除名单中。"] = "This device is no longer on the removal list.",
        ["只有主控可以修改其他设备的对外访问端口。"] = "Only the controller can change another device's access port.",
        ["未找到此设备。"] = "Device not found.",
        ["无法为本机或已撤销的设备设置访问入口。"] = "You cannot map this PC or a removed device.",
        ["未知操作。"] = "Unknown operation.",
        ["操作失败，请确认主控在线后重试。"] = "Check that the controller is online and try again.",
        ["缺少本机设置。"] = "Local settings are missing.",
        ["缺少服务器设置。"] = "Server settings are missing.",
        ["此设备已有所属主控，无法新建主控。"] = "This PC already has a controller and cannot create another one.",
        ["主控登记入口不可用，请检查是否已有主控在线。"] = "Registration is unavailable. Check whether another controller is online.",
        ["已找到所属主控，取消新建主控。"] = "An existing controller was found. No new controller was created.",
        ["远端端口已响应，但未确认是 RDP 服务。"] = "The remote port responded, but its response did not identify an RDP service.",
        ["无法确认端到端桌面连接。请检查对端是否在线、已发布，以及 Windows 远程桌面是否开启。"] = "Could not verify the desktop connection. Check that the other PC is online, sharing its desktop and running Windows Remote Desktop.",
        ["后台响应无效。"] = "Invalid response from the background process.",
        ["未启用开机任务或缺少设备数据。"] = "The startup task is disabled or device data is missing.",
        ["开机连接进程尚未响应。"] = "The background process has not responded yet.",
        ["后台握手失败。"] = "Could not authenticate the background connection.",
        ["后台连接中断"] = "Background connection lost",
        ["未收到后台响应，请重新打开程序"] = "No response from the background process. Reopen the app.",
        ["等待后台停止超时，设备数据已保留。"] = "The background process did not stop in time. Device data has been preserved.",
        ["不支持链接目录作为设备数据目录。"] = "The device data folder cannot be a link.",
        ["开机数据目录包含未知文件或链接，已保留原目录。"] = "The boot data folder contains unrecognized files or links. Its contents were preserved.",
        ["开机数据目录已有其他文件，无法接管。"] = "The boot data folder already contains other files and cannot be used.",
        ["开机连接密钥损坏，请重新启用开机自启动。"] = "The background connection key is damaged. Enable Start at boot again.",
        ["未找到本机 Windows 用户目录。"] = "Windows user profile not found.",
        ["开机任务需要本机标准用户数据目录，当前目录已重定向。"] = "Start at boot requires the default local data folder. Your folder is redirected.",
        ["无法打开管理员确认。"] = "Could not request administrator approval.",
        ["开机任务设置失败，请检查任务计划程序及管理员权限。"] = "Could not configure startup. Check Task Scheduler and administrator permissions.",
        ["已取消管理员授权，开机设置保持不变。"] = "Administrator approval was canceled. Startup settings are unchanged.",
        ["开机后启动 FRPDeskLink 连接。可在 FRPDeskLink 设置中取消开机自启动。"] = "Connect FRPDeskLink at boot. To turn this off, clear Start at boot in FRPDeskLink settings.",
        ["后台程序目录不能为链接。"] = "The background program folder cannot be a link.",
        ["后台程序目录所有者不正确。"] = "Unexpected owner of the background program folder.",
        ["开机任务不存在，无法更新后台程序。"] = "The boot task is missing. Cannot update the background program.",
        ["开机任务已禁用。"] = "The boot task is disabled.",
        ["开机任务更新失败。"] = "Could not migrate the boot task.",
        ["后台程序文件未通过校验，请使用完整的正式发布包。"] = "The background program failed verification. Use the complete release package.",
        ["需要管理员权限。"] = "Administrator privileges are required.",
        ["已有不属于本程序的同名任务，已保留。"] = "Another task has the same name. It was left unchanged.",
        ["请从正式发布包启用开机任务。"] = "Enable Start at boot from the official release package.",
        ["请将随包的 frpc.exe 与 FRPDeskLink.exe 放在同一目录。"] = "Place the supplied frpc.exe next to FRPDeskLink.exe.",
        ["开机数据缺失，已保留原设备，请检查本机数据目录。"] = "Boot data is missing. Your original device is preserved. Check the local data folder.",
        ["开机任务运行中，已接入后台连接。"] = "The boot task is running. The tray is using the existing connection.",
        ["已启用。下次开机起，无需登录即可上线。"] = "Enabled. This PC will connect before sign-in on the next boot.",
        ["旧版仅在登录后启动。勾选并保存可升级为开机上线。"] = "Legacy startup runs at sign-in. Select Start at boot and save to upgrade.",
        ["开机后无需登录即可上线。首次启用需管理员确认。"] = "Connect before sign-in. First-time setup requires administrator approval.",
        ["没有可用的计划任务管理器。"] = "Task Scheduler is unavailable.",
        ["等待服务器设置"] = "Waiting for server settings",
        ["无法分配内部端口。"] = "Could not allocate an internal port.",
        ["FRP 配置校验失败。"] = "FRP configuration validation failed.",
        ["本机已被移除，等待重新允许"] = "Removed. Waiting for approval.",
        ["FRP 已连接"] = "FRP connected",
        ["FRP 登录或注册中"] = "Connecting to FRP",
        ["FRP 未连接，请检查服务器、认证和网络"] = "FRP disconnected. Check the server, token and network.",
        ["无法启动随包 frpc.exe。"] = "Could not start the supplied frpc.exe.",
        ["FRP 认证失败，请核对服务器令牌"] = "FRP authentication failed. Check your server token.",
        ["FRP 服务器不可达，请核对地址、端口和网络"] = "FRP server unreachable. Check the address, port and network.",
        ["请检查服务器地址、端口、传输协议和认证令牌。"] = "Check the server address, port, transport and token.",
        ["数据路径含有重解析点，请核对目录。"] = "The data path contains a link or junction. Check the folder.",
        ["主配置缺失，已保留现有数据并停止启动，以免生成新设备身份。"] = "The main configuration is missing. Startup stopped to preserve your device identity.",
        ["设备数据版本不兼容，已保留原文件。请使用新版程序打开。"] = "A newer app version is required. The original file has been preserved.",
        ["设备数据不完整，已保留原文件。"] = "Device data is incomplete. The original file has been preserved.",
        ["原设备证书缺少私钥，未转换。"] = "The original device certificate has no private key. Migration was canceled.",
        ["原设备名单或端口记录无效，未转换。"] = "Invalid device list or port records. Migration was canceled.",
        ["设备状态无效"] = "Invalid device data",
        ["设备数据转换校验失败，已保留原文件。"] = "Migration verification failed. The original file has been preserved.",
        ["机器名需要 1–48 个可显示字符。"] = "Use 1–48 characters for the device name, without control characters.",
        ["端口范围为 1–65535。"] = "The port must be between 1 and 65535.",
        ["配置文件超过 1 MB。"] = "The configuration file exceeds 1 MB.",
        ["请使用单行 TOML 配置。"] = "Use single-line TOML entries.",
        ["请选择使用 token 认证的模板。"] = "Select a configuration that uses token authentication.",
        ["令牌来源必须是单个明确的文件。"] = "Specify exactly one token file.",
        ["已取消读取模板引用的令牌文件。"] = "Reading the referenced token file was canceled.",
        ["令牌文件过大。"] = "The token file is too large.",
        ["消息长度无效。"] = "Invalid message length.",
        ["消息无效。"] = "Invalid message.",
        ["消息过长。"] = "The message is too long.",
        ["仅允许本机回环入口。"] = "Only local loopback addresses are allowed.",
        ["FRP 访问入口正在准备。"] = "FRP is preparing the local access point.",
    };

    private static readonly (string Pattern, string Replacement)[] Parameterized =
    [
        (@"^端口 (\d+) 已由 (.+) 使用，原端口仍然有效。$", "$2 already uses port $1. The previous port remains active."),
        (@"^端口 (\d+) 已由 (.+) 使用。$", "$2 already uses port $1."),
        (@"^端口 (\d+) 已由本机其他入口保留。$", "Another local mapping reserves port $1."),
        (@"^本地端口 (\d+) 已由旧入口或桌面服务保留$", "Local port $1 is reserved for an existing mapping or RDP."),
        (@"^本地端口 (\d+) 被占用或不可绑定$", "Local port $1 is in use or unavailable."),
        (@"^本地端口 (\d+) 已被占用，原端口仍有效。$", "Local port $1 is in use. The previous port remains active."),
        (@"^本地端口 (\d+) 已被 (.+) 占用，原端口仍有效。$", "Local port $1 is in use by $2. The previous port remains active."),
        (@"^请核对数据目录中的 (.+)，它是链接、目录或只读文件。$", "Check $1 in the data folder. It is a link, folder or read-only file."),
        (@"^模板含暂不支持的设置：(.+)。原文件未修改。$", "Unsupported setting “$1”. The original file was not changed.")
    ];

    internal static string Message(string value) =>
        string.IsNullOrEmpty(value) ? "" : KnownMessage(value) ?? L("UnknownMessage");

    // Only display recognized messages, even when the UI language is Chinese.
    // A peer or worker can send text in another language or raw exception details.
    private static string? KnownMessage(string value)
    {
        if (value == Agent.DuplicateName) return L("DuplicateName");
        if (Messages.TryGetValue(value, out var translated)) return English ? translated : value;
        if (value == "本机已被移除，等待主控重新允许。") return L("RoleRemoved");
        const string prefix = "新服务器未通过登录验证。", suffix = "。原设置已保留。";
        if (value.StartsWith(prefix, StringComparison.Ordinal) && value.EndsWith(suffix, StringComparison.Ordinal))
        {
            if (value.Length <= prefix.Length + suffix.Length) return L("LoginFailed");
            string detail = value[prefix.Length..^suffix.Length];
            if (!Messages.TryGetValue(detail, out var reason)) return L("LoginFailed");
            return English ? "Server login failed. " + reason + " Previous settings kept." : value;
        }
        foreach (var (pattern, replacement) in Parameterized)
        {
            var match = Regex.Match(value, pattern, RegexOptions.CultureInvariant);
            if (match.Success) return English ? match.Result(replacement) : value;
        }
        return null;
    }
}
