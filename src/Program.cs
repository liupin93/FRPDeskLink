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
        if (args is [("--register-boot" or "--unregister-boot" or "--refresh-boot"), _, ("en" or "zh")])
        {
            Ui.Use(args[2] == "en" ? LanguageChoice.English : LanguageChoice.Chinese);
            args = args[..2];
        }
        else if (args is not ["--background" or "--boot-worker", _]) Ui.Load(DesktopRuntime.DefaultDirectory);
        if (args is ["--apply-update", string parent, string version, string blob])
            return UpdateInstall.Apply(parent, version, blob);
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
                        new BackgroundAgent(profile, Path.Combine(installation, "frpc.exe"), owner).Run(() =>
                        {
                            Console.WriteLine("ready");
                            Console.Out.Flush();
                        }).GetAwaiter().GetResult();
                }
                else BootTask.Configure(owner, operation != "--unregister-boot", operation == "--refresh-boot");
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
        string name = "FRPDeskLink.UI." + BootProfile.User.Value;
        using var mutex = new Mutex(true, @"Local\" + name, out bool first);
        if (!first)
        {
            if (attach) return 0;
            try { using var pipe = new NamedPipeClientStream(".", name, PipeDirection.Out); pipe.Connect(500); pipe.WriteByte(1); } catch (IOException) { } catch (TimeoutException) { }
            return 0;
        }
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        MainWindow main;
        try { main = new MainWindow(new DesktopRuntime(attach), UpdateInstall.Portable ? UpdateFeed.Default : null); }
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
        main.Start();
        if (update != Guid.Empty)
            app.Dispatcher.BeginInvoke(() => _ = main.FinishUpdate(update, restored, requireOnline, checkBoot));
        else if (UpdateInstall.Portable)
            UpdatePackage.MigrateLicenses(AppContext.BaseDirectory);
        app.Run(); shutdown.Cancel(); return 0;
    }
}

