using System.Windows;
using System.IO.Pipes;
using System.Security.Principal;
namespace DeskLink;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args.SequenceEqual(new[] { "--version" })) { Console.WriteLine("FRPDeskLink " + typeof(Program).Assembly.GetName().Version); return 0; }
        Guid? migration = null;
        if (args is ["--approve-frpc" or "--register-boot", var sid, "en" or "zh", var hash, var keep])
        {
            Ui.Use(args[2] == "en" ? LanguageChoice.English : LanguageChoice.Chinese);
            try
            {
                var owner = new SecurityIdentifier(sid);
                if (!owner.IsAccountSid()) return 2;
                BootTask.Configure(owner, true, component: hash, keep: keep == "-" ? null : keep,
                    componentOnly: args[0] == "--approve-frpc");
                return 0;
            }
            catch (OperationCanceledException) { return 5; }
            catch (Exception) { return 4; }
        }
        if (args is ["--refresh-boot", _, ("en" or "zh"), var sessionId] &&
            Guid.TryParseExact(sessionId, "N", out var parsed))
        {
            migration = parsed;
            args = args[..3];
        }
        if (args is [("--register-boot" or "--unregister-boot" or "--refresh-boot"), _, ("en" or "zh")])
        {
            Ui.Use(args[2] == "en" ? LanguageChoice.English : LanguageChoice.Chinese);
            args = args[..2];
        }
        else if (args is not ["--background" or "--boot-worker", _]) Ui.Load(DesktopRuntime.DefaultDirectory);
        Guid update = default;
        bool restored = false, requireOnline = false, checkBoot = false;
        if (args is ["--after-update", string session, ("updated" or "updated-online" or "restored" or "check-boot")] &&
            Guid.TryParseExact(session, "N", out update) && update != Guid.Empty)
        {
            checkBoot = args[2] == "check-boot";
            restored = args[2] == "restored" || checkBoot;
            requireOnline = args[2] == "updated-online";
            args = [];
        }
        if (args is [string operation, string user] && operation is "--background" or "--boot-worker" or "--register-boot" or "--unregister-boot" or "--refresh-boot")
        {
            try
            {
                var owner = new SecurityIdentifier(user);
                if (!owner.IsAccountSid()) return 2;
                if (operation is "--background" or "--boot-worker")
                {
                    if (BootProfile.User != BootProfile.LocalService) return 3;
                    var profile = new BootProfile(BootTask.UserDirectory(owner));
                    profile.CheckDirectory();
                    string installation = BootTask.DirectoryFor(owner);
                    if (operation == "--background")
                        new BootHost(installation, profile, UpdateFeed.Current).Run(owner).GetAwaiter().GetResult();
                    else
                        new BackgroundAgent(profile, Path.Combine(File.Exists(Path.Combine(AppContext.BaseDirectory, InstalledRelease.Receipt))
                            ? AppContext.BaseDirectory : installation, "frpc.exe"), owner).Run(() =>
                        {
                            Console.WriteLine("ready");
                            Console.Out.Flush();
                        }).GetAwaiter().GetResult();
                }
                else BootTask.Configure(owner, operation != "--unregister-boot", operation == "--refresh-boot", migration);
                return 0;
            }
            catch (Exception e)
            {
                if (operation is not ("--background" or "--boot-worker")) MessageBox.Show(Ui.L("SetupFailed") + "\n" + Ui.Error(e), "FRPDeskLink");
                return 4;
            }
        }
        if (args.Any(a => a is not ("--tray" or "--attach"))) return 2;
        bool attach = args.Contains("--attach");
        string name = UiInstanceName();
        using var mutex = new Mutex(true, @"Local\" + name, out bool first);
        if (!first)
        {
            if (attach) return 0;
            try { using var pipe = new NamedPipeClientStream(".", name, PipeDirection.Out); pipe.Connect(500); pipe.WriteByte(1); } catch (IOException) { } catch (TimeoutException) { }
            return 0;
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        MainWindow main;
        if (UpdateInstall.Portable && UpdateFeed.Current >= new Version(1, 8, 0))
        {
            try
            {
                var local = InstalledRelease.Read(AppContext.BaseDirectory);
                if (local.Version != UpdateFeed.Current || !local.Intact(AppContext.BaseDirectory, "frpc"))
                    throw new InvalidDataException();
            }
            catch (Exception)
            {
                if (update == Guid.Empty && !attach) MessageBox.Show(Ui.L("RepairNeeded"), "FRPDeskLink");
                return 1;
            }
        }
        try { main = new MainWindow(new DesktopRuntime(attach, update != Guid.Empty && !restored), UpdateInstall.Portable ? UpdateFeed.Default : null); }
        catch (StoppedAtLoginException) { return 0; }
        catch (Exception) when (update != Guid.Empty) { return 1; }
        catch (Exception e) { MessageBox.Show(Ui.L("StartupFailed") + "\n" + Ui.Error(e), "FRPDeskLink"); return 1; }
        using var shutdown = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!shutdown.IsCancellationRequested)
            {
                using var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                try { await pipe.WaitForConnectionAsync(shutdown.Token); await app.Dispatcher.InvokeAsync(main.Restore); }
                catch (OperationCanceledException) { break; }
            }
        });
        if (!args.Contains("--tray")) main.Show();
        main.Start(update != Guid.Empty);
        if (update != Guid.Empty)
            app.Dispatcher.BeginInvoke(() => _ = main.FinishUpdate(update, restored, requireOnline, checkBoot));
        else if (UpdateInstall.Portable)
            UpdatePackage.MigrateLicenses(AppContext.BaseDirectory);
        app.Run(); shutdown.Cancel(); return 0;
    }

    // A redirected profile has its own device lock. Never forward its activation
    // or update handshake to the interactive user's regular tray.
    internal static string UiInstanceName()
    {
        string name = "FRPDeskLink.UI." + BootProfile.User.Value;
        var profile = Path.GetFullPath(DesktopRuntime.DefaultDirectory);
        var standard = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FRPDeskLink");
        if (string.Equals(profile, standard, StringComparison.OrdinalIgnoreCase)) return name;
        var data = System.Text.Encoding.UTF8.GetBytes(profile.ToUpperInvariant());
        return name + "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
    }
}

