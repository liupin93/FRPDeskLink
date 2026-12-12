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
        if (args is [("--register-boot" or "--unregister-boot"), _, ("en" or "zh")])
        {
            Ui.Use(args[2] == "en" ? LanguageChoice.English : LanguageChoice.Chinese);
            args = args[..2];
        }
        else if (args is not ["--background", _]) Ui.Load(DesktopRuntime.DefaultDirectory);
        if (args is [string operation, string user] && operation is "--background" or "--register-boot" or "--unregister-boot")
        {
            try
            {
                var owner = new SecurityIdentifier(user);
                if (!owner.IsAccountSid()) return 2;
                if (operation == "--background")
                {
                    if (BootProfile.User != BootProfile.LocalService) return 3;
                    var profile = new BootProfile(BootTask.UserDirectory(owner));
                    profile.CheckDirectory();
                    var worker = new BackgroundAgent(profile, Path.Combine(AppContext.BaseDirectory, "frpc.exe"), owner);
                    worker.Run().GetAwaiter().GetResult();
                }
                else BootTask.Configure(owner, operation == "--register-boot");
                return 0;
            }
            catch (Exception e)
            {
                if (operation != "--background") MessageBox.Show(Ui.L("SetupFailed") + "\n" + Ui.Message(e.Message), "FRPDeskLink");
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
        try { main = new MainWindow(new DesktopRuntime(attach)); }
        catch (StoppedAtLoginException) { return 0; }
        catch (Exception e) { MessageBox.Show(Ui.L("StartupFailed") + "\n" + Ui.Message(e.Message), "FRPDeskLink"); return 1; }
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
        app.Run(); shutdown.Cancel(); return 0;
    }
}

