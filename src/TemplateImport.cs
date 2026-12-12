using System.Text.Json;
namespace DeskLink;

internal static class TemplateImport
{
    internal static ServerOptions Read(string path, Func<string, bool>? confirmTokenFile = null)
    {
        try { return Parse(path, confirmTokenFile); }
        catch (Exception error) when (error is JsonException or FormatException or ArgumentException)
        {
            throw new ClientException(ClientError.InvalidConfig);
        }
    }

    private static ServerOptions Parse(string path, Func<string, bool>? confirmTokenFile)
    {
        if (new FileInfo(path).Length > 1024 * 1024) throw new InvalidDataException("配置文件超过 1 MB。");
        var kv = new Dictionary<string, string>();
        var ports = new HashSet<int>();
        string section = "";
        foreach (string raw in File.ReadLines(path))
        {
            string line = Uncomment(raw).Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('[')) { section = line.Trim('[', ']', ' '); continue; }
            int eq = line.IndexOf('=');
            if (eq < 1) throw new InvalidDataException("请使用单行 TOML 配置。");
            string key = line[..eq].Trim(), value = line[(eq + 1)..].Trim();
            if (section.Split('.')[0] is "proxies" or "visitors")
            {
                if (section == "visitors" && key == "bindPort" && int.TryParse(value, out int port) && port is > 0 and <= 65535) ports.Add(port);
                continue;
            }
            if (section != "") key = section + "." + key;
            if (key.StartsWith("log.") || key.StartsWith("webServer.") || key is "user" or "clientID" or "loginFailExit") continue;
            if (key is not ("serverAddr" or "serverPort" or "auth.method" or "auth.token" or "auth.additionalScopes" or "auth.tokenSource.type" or "auth.tokenSource.file.path" or
                "transport.protocol" or "transport.tcpMux" or "transport.tls.enable" or "transport.tls.serverName" or "transport.tls.disableCustomTLSFirstByte"))
                throw new InvalidDataException("模板含暂不支持的设置：" + key + "。原文件未修改。");
            if (!kv.TryAdd(key, value)) throw new ClientException(ClientError.DuplicateSetting, key);
        }
        string S(string key, string fallback = "") => kv.TryGetValue(key, out var v) ? (v.StartsWith('\'') && v.EndsWith('\'') ? v[1..^1] : JsonSerializer.Deserialize<string>(v) ?? "") : fallback;
        bool B(string key, bool fallback) => kv.TryGetValue(key, out var v) ? bool.Parse(v) : fallback;
        int serverPort = 7000;
        if (kv.TryGetValue("serverPort", out var p) && (!int.TryParse(p, out serverPort) || serverPort is < 1 or > 65535))
            throw new ClientException(ClientError.InvalidServerPort);
        if (S("auth.method", "token") != "token") throw new InvalidDataException("请选择使用 token 认证的模板。");
        string token = S("auth.token");
        if (kv.ContainsKey("auth.tokenSource.type") || kv.ContainsKey("auth.tokenSource.file.path"))
        {
            if (S("auth.tokenSource.type") != "file" || token != "" || string.IsNullOrWhiteSpace(S("auth.tokenSource.file.path"))) throw new InvalidDataException("令牌来源必须是单个明确的文件。");
            string file = Path.GetFullPath(S("auth.tokenSource.file.path"), Path.GetDirectoryName(Path.GetFullPath(path))!);
            if (confirmTokenFile?.Invoke(file) != true) throw new InvalidDataException("已取消读取模板引用的令牌文件。");
            try
            {
                if (new FileInfo(file).Length > 65536) throw new InvalidDataException("令牌文件过大。");
                token = File.ReadAllText(file).Trim();
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new ClientException(ClientError.TokenFileMissing);
            }
        }
        var result = new ServerOptions(S("serverAddr"), serverPort, token, S("transport.protocol", "tcp"),
            B("transport.tls.enable", true), S("transport.tls.serverName"), B("transport.tcpMux", true), B("transport.tls.disableCustomTLSFirstByte", true),
            kv.TryGetValue("auth.additionalScopes", out var a) ? JsonSerializer.Deserialize<string[]>(a) : [], ports.Order().ToArray());
        result.Validate(); return result;
    }
    private static string Uncomment(string line)
    {
        char quoted = '\0'; bool escaped = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (escaped) { escaped = false; continue; }
            if (quoted == '"' && c == '\\') { escaped = true; continue; }
            if (quoted != '\0') { if (c == quoted) quoted = '\0'; continue; }
            if (c == '#') return line[..i];
            if (c is '"' or '\'') quoted = c;
        }
        return line;
    }
}

