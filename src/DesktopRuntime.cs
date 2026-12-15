namespace DeskLink;

internal sealed class DesktopRuntime : IAsyncDisposable
{
    internal IAgent Agent { get; }
    internal string DataDirectory { get; }
    internal const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly string startupKey;
    private readonly BootProfile boot;
    private readonly IBootTask? tasks;
    internal static string DefaultDirectory => Path.Combine(LocalAppData(), "FRPDeskLink");
    internal DesktopRuntime(bool attach, bool deferUpgrade = false) : this(DefaultDirectory, Path.Combine(AppContext.BaseDirectory, "frpc.exe"),
        RunKey, new BootTask(), attach, deferUpgrade: deferUpgrade) { }
    private static string LocalAppData()
    {
        string? path = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        return path != null && Path.IsPathFullyQualified(path) ? path : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    }
    internal DesktopRuntime(string root, string frpc, string startupKey, IBootTask? tasks = null, bool attach = false,
        UpdateFetcher? fetcher = null, bool deferUpgrade = false)
    {
        if (!File.Exists(frpc)) throw new FileNotFoundException("请将随包的 frpc.exe 与 FRPDeskLink.exe 放在同一目录。");
        DataDirectory = Path.GetFullPath(root);
        this.startupKey = startupKey;
        this.tasks = tasks;
        BootProfile.ProtectDirectory(DataDirectory, false);
        boot = new(DataDirectory);
        boot.CheckDirectory();
        if (boot.Enabled && !boot.Exists) throw new IOException("开机数据缺失，已保留原设备，请检查本机数据目录。");
        if (boot.Exists)
        {
            BootProfile.ProtectDirectory(Path.Combine(root, "Logs"), true);
            var client = new BackgroundClient(boot);
            for (int i = 0; i < 10; ++i)
            {
                try
                {
                    Task.Run(() => client.Call(new("view"), 2000)).GetAwaiter().GetResult();
                }
                catch (Exception e) when (e is TimeoutException or OperationCanceledException or IOException)
                {
                    // A fast login may race the task before its pipe becomes available.
                    try { using var held = boot.Lock(); }
                    catch (IOException) { continue; }
                    if (attach && boot.Enabled && boot.Stopped) throw new StoppedAtLoginException();
                    if (!attach || !boot.Enabled || i >= 3) break;
                    continue;
                }
                using (new FileStream(Path.Combine(DataDirectory, "device.lock"), FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, FileShare.None))
                    Storage.RemoveLegacyRuntime(DataDirectory);
                Agent = client;
                return;
            }
            if (!boot.Enabled) boot.Restore();
        }
        Agent = new ProfileManager(DataDirectory, frpc, shared: boot.Enabled ? boot : null, fetcher: fetcher, deferUpgrade: deferUpgrade);
        if (boot.Enabled) boot.SetStopped(false);
    }

    private string? LoginAction
    {
        get
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(startupKey);
            return key?.GetValue("FRPDeskLink") as string;
        }
        set
        {
            using var key = value != null ? Microsoft.Win32.Registry.CurrentUser.CreateSubKey(startupKey) :
                Microsoft.Win32.Registry.CurrentUser.OpenSubKey(startupKey, true);
            if (value != null) key!.SetValue("FRPDeskLink", value);
            else key?.DeleteValue("FRPDeskLink", false);
        }
    }
    internal bool Autostart => boot.Enabled;
    internal bool LegacyWorker => Agent is BackgroundClient && (Agent.View() is { Server: not null, Profiles.Length: 0 } || File.Exists(Path.Combine(boot.Root, "managed.json")));
    internal Task PrepareAutostartUpdate(Guid? session = null) =>
        Autostart && tasks is BootTask ? BootTask.EnsureCurrent(session) : Task.CompletedTask;
    internal bool LegacyLogin => !Autostart && LoginAction != null;
    internal string StartupInfo => Autostart
        ? Agent is BackgroundClient ? "开机任务运行中，已接入后台连接。" : "已启用。下次开机起，无需登录即可上线。"
        : LegacyLogin ? "旧版仅在登录后启动。勾选并保存可升级为开机上线。" : "开机后无需登录即可上线。首次启用需管理员确认。";

    internal async Task SetAutostart(bool enable)
    {
        string? previous = LoginAction;
        if (enable == Autostart)
        {
            if (enable)
            {
                await PrepareAutostartUpdate();
                LoginAction = TrayCommand;
            }
            else if (previous != null) LoginAction = null;
            return;
        }
        if (tasks == null) throw new InvalidOperationException("没有可用的计划任务管理器。");
        if (enable)
        {
            bool registered = false;
            try
            {
                boot.Prepare();
                if (Agent is ProfileManager local) local.ShareProfile(boot);
                if (tasks is BootTask && Agent.View().Frpc is { Manual: true } component)
                    await BootTask.AuthorizeComponent(component.Selected.Hash, component.PreviousHash, enable: true);
                else await tasks.Change(true);
                registered = true;
                LoginAction = TrayCommand;
                boot.Enable(true);
            }
            catch
            {
                if (registered) await tasks.Change(false);
                LoginAction = previous;
                if (Agent is ProfileManager local)
                {
                    local.UseUserProfile(DataDirectory);
                    boot.Clear();
                }
                throw;
            }
        }
        else
        {
            await tasks.Change(false);
            boot.Enable(false);
            LoginAction = null;
            // An attached worker keeps its connections until explicit exit. Copy its
            // final state back only after it releases the exclusive profile lock.
            if (Agent is ProfileManager local)
            {
                local.UseUserProfile(DataDirectory);
                boot.Clear();
            }
        }
    }
    private static string TrayCommand => "\"" + Environment.ProcessPath + "\" --tray --attach";
    // During boot mode the worker writes the machine-protected catalog. After
    // deleting a server, rotate any dormant user copy as well, including its backup.
    internal void RefreshUserArchive()
    {
        if (Agent is not BackgroundClient || !boot.Exists) return;
        new Storage(DataDirectory).RefreshArchive(boot.Store.ReadCatalog() ?? throw new InvalidDataException());
    }
    internal async Task ClearDataAndStop()
    {
        await SetAutostart(false);
        await Agent.DisposeAsync();
        boot.Clear();
        Storage.ClearProfile(DataDirectory, () => LoginAction = null);
    }
    public async ValueTask DisposeAsync()
    {
        if (Agent is ProfileManager && boot.Enabled) boot.SetStopped(true);
        await Agent.DisposeAsync();
        if (!boot.Enabled) boot.Restore();
    }
}
internal sealed class StoppedAtLoginException : Exception;

