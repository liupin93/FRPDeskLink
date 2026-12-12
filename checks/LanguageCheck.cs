using DeskLink;
using System.Globalization;

internal static partial class Checks
{
    private static void CheckLanguages(string directory)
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
        Storage.ClearProfile(directory, () => { });
        Must(!Directory.Exists(directory), "profile cleanup clears preference");
        Ui.Use(LanguageChoice.Chinese);
    }
}
