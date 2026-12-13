using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DeskLink;

internal static partial class Program
{
    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int Message(nint owner, string message, string title, uint style);
    [LibraryImport("kernel32.dll")]
    private static partial ushort GetUserDefaultUILanguage();

    private static string Data => Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ??
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FRPDeskLink");
    private static bool Chinese
    {
        get
        {
            try
            {
                var language = File.ReadAllText(Path.Combine(Data, "ui-language.txt")).Trim();
                if (language is "en" or "zh") return language == "zh";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return (GetUserDefaultUILanguage() & 1023) == 4;
        }
    }
    private static int Prompt(string zh, string en, uint style = 0) => Message(0, Chinese ? zh : en, "FRPDeskLink", style);

    private static async Task<int> Main(string[] args)
    {
        try
        {
            if (args is ["--background", var sid]) return await ComponentBoot.Run(sid);
            if (args is ["--apply-update", var pid, var session, var digest] && int.TryParse(pid, out int parent) &&
                Guid.TryParseExact(session, "N", out var id)) return Apply(parent, id, digest);
            if (args.Length == 0) return await Repair();
            return 2;
        }
        catch (Exception)
        {
            if (args.Length == 0) Prompt("无法修复，请从项目主页下载完整包。", "Repair failed. Download the full ZIP from the project page.", 16);
            return 3;
        }
    }

    private static void Reply(string text) { Console.WriteLine(text); Console.Out.Flush(); }

    private static int Apply(int pid, Guid id, string digest)
    {
        var stage = new DirectoryInfo(AppContext.BaseDirectory);
        if (stage.Parent == null || stage.Name != $".FRPDeskLink-update-{id:N}") return 2;
        string root = stage.Parent.FullName;
        string app = Path.Combine(root, InstalledRelease.Client);
        string next = Path.Combine(stage.FullName, "new");
        using var parent = Process.GetProcessById(pid);
        if (!string.Equals(parent.MainModule?.FileName, app, StringComparison.OrdinalIgnoreCase)) return 2;
        var release = InstalledRelease.Read(next);
        var prior = FileVersionInfo.GetVersionInfo(app);
        if (release.Version <= new Version(prior.FileMajorPart, prior.FileMinorPart, prior.FileBuildPart) ||
            !ComponentFiles.Matches(next, InstalledRelease.Receipt, digest) ||
            !ComponentFiles.Matches(stage.FullName, "Maintenance.exe", release.Files[InstalledRelease.Tool])) return 2;
        var transaction = new ComponentInstall(root, stage.FullName, release);
        transaction.Preflight();
        ComponentBoot? boot = null;
        try
        {
            Reply("ready");
            var input = Console.ReadLine();
            if (input == "prepare-boot")
            {
                boot = new(Path.Combine(Data, "FRPDeskLink.Boot"));
                boot.Prepare(next, release);
                Reply("staged");
                input = Console.ReadLine();
            }
            if (input is not ("install" or "install-online") || !parent.WaitForExit(90000)) return 3;
            try
            {
                transaction.Install();
                boot?.Activate();
                Launch(input == "install-online" ? "updated-online" : "updated");
                return 0;
            }
            catch
            {
                bool restored = true;
                try { boot?.Restore(); } catch (Exception) { restored = false; }
                try { transaction.Restore(); Launch(restored ? "restored" : "check-boot"); }
                catch (Exception)
                {
                    File.WriteAllText(Path.Combine(stage.FullName, "recovery.txt"),
                        "Update failed. Keep the old folder for recovery. 更新失败，请保留 old 目录用于恢复。");
                }
                return 4;
            }
        }
        finally { boot?.Clean(); }

        void Launch(string status)
        {
            using var child = Process.Start(new ProcessStartInfo(app)
            {
                WorkingDirectory = root, UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true,
                ArgumentList = { "--after-update", id.ToString("N"), status }
            }) ?? throw new IOException();
            try
            {
                if (child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(90)).GetAwaiter().GetResult() != "started")
                    throw new IOException();
            }
            catch
            {
                if (!child.WaitForExit(2000)) { child.Kill(); child.WaitForExit(5000); }
                throw;
            }
        }
    }

    // Standalone repair is deliberately pinned to the installed receipt. It cannot
    // discover or install an independently released runtime or frpc.
    private static async Task<int> Repair()
    {
        var tools = new DirectoryInfo(AppContext.BaseDirectory);
        if (tools.Name != "tools" || tools.Parent == null) return 2;
        string root = tools.Parent.FullName;
        var release = InstalledRelease.Read(root);
        if (!release.Intact(root, "client")) throw new InvalidDataException();
        var missing = new[] { release.Runtime, release.Frpc }.Where(c => !release.Intact(root, c.Kind)).ToArray();
        if (missing.Length == 0)
        {
            Prompt("运行库和 frpc 文件已通过校验。", "The runtime and frpc passed verification.");
            return 0;
        }
        string names = string.Join(", ", missing.Select(x => $"{x.Kind} {x.Version}"));
        if (Prompt($"关闭程序后，是否重新下载并修复 {names}？", $"Close the app first. Download and repair {names}?", 36) != 6) return 0;
        Guid id = Guid.NewGuid();
        var stage = Path.Combine(root, $".FRPDeskLink-update-{id:N}");
        string next = Path.Combine(stage, "new");
        bool keep = false;
        try
        {
            Directory.CreateDirectory(next);
            foreach (var name in release.Files.Keys.Append(InstalledRelease.Receipt))
                if (!missing.Any(c => c.Kind == InstalledRelease.Kind(name))) ComponentFiles.Copy(root, next, name);
            using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
            { Timeout = TimeSpan.FromMinutes(10), MaxResponseContentBufferSize = 268435456 };
            foreach (var part in missing)
            {
                using var data = await Fetch(client, part);
                ComponentFiles.Unpack(data, next, part.Kind, release);
            }
            var transaction = new ComponentInstall(root, stage, release);
            try { transaction.Install(); }
            catch
            {
                keep = true;
                transaction.Restore();
                keep = false;
                throw;
            }
            Prompt("修复完成，请重新启动 FRPDeskLink。", "Repair complete. Restart FRPDeskLink.");
            return 0;
        }
        catch (Exception)
        {
            if (Prompt("修复失败，是否打开项目主页下载完整包？", "Repair failed. Open the project page to download the full ZIP?", 36) == 6)
                Process.Start(new ProcessStartInfo("https://github.com/liupin93/FRPDeskLink") { UseShellExecute = true });
            return 3;
        }
        finally { if (!keep) ComponentFiles.CleanStage(root, id); }
    }

    private static async Task<MemoryStream> Fetch(HttpClient http, Component part)
    {
        foreach (string prefix in new[] { "https://raw.githubusercontent.com/liupin93/FRPDeskLink/main/dist/",
            "https://gitee.com/liup666/FRPDeskLink/raw/main/dist/", "https://api.github.com/repos/liupin93/FRPDeskLink/contents/dist/" })
        {
            try
            {
                bool api = prefix.StartsWith("https://api.", StringComparison.Ordinal);
                using var request = new HttpRequestMessage(HttpMethod.Get, prefix + part.File + (api ? "?ref=main" : ""));
                request.Headers.UserAgent.ParseAdd("FRPDeskLink");
                if (api) request.Headers.Accept.ParseAdd("application/vnd.github.raw+json");
                using var response = await http.SendAsync(request);
                response.EnsureSuccessStatusCode();
                var data = new MemoryStream(await response.Content.ReadAsByteArrayAsync());
                part.Verify(data);
                return data;
            }
            catch (Exception e) when (e is InvalidDataException or HttpRequestException or TaskCanceledException) { }
        }
        throw new IOException();
    }
}
