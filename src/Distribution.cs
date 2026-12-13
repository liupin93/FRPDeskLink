using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeskLink;

internal sealed record Component(string Kind, Version Version, string File, long Size, string Sha256, string Blob)
{
    internal static Component Read(JsonElement root, string kind)
    {
        var item = root.GetProperty(kind);
        Version v = SignedJson.VersionOf(item);
        string path = kind switch
        {
            "client" => $"client/FRPDeskLink-v{v}-win-x64.zip",
            "runtime" when v.Major == 10 && v.Minor == 0 => $"runtime/dotnet-desktop-{v}-win-x64.zip",
            "frpc" => $"frp/frpc-{v}-win-x64.zip",
            "full" => $"full/FRPDeskLink-v{v}-full-win-x64.zip",
            _ => throw new InvalidDataException()
        };
        long size = item.GetProperty("size").GetInt64();
        if (size is <= 0 or > 268435456 || item.GetProperty("file").GetString() != path) throw new InvalidDataException();
        return new(kind, v, path, size, SignedJson.Hex(item, "sha256", 64), SignedJson.Hex(item, "blob", 40).ToLowerInvariant());
    }

    internal void Verify(Stream data)
    {
        if (data.Length != Size || Convert.ToHexString(SHA256.HashData(data)) != Sha256)
            throw new InvalidDataException();
        data.Position = 0;
    }
}

// Sign the exact UTF-8 bytes before appending the last member. Do not reserialize JSON
// (escaping and property ordering differ between the release tooling and .NET).
internal static class SignedJson
{
    internal const int Limit = 256 * 1024;
    internal static string Hex(JsonElement e, string name, int length)
    {
        var s = e.GetProperty(name).GetString();
        if (s == null || s.Length != length || !s.All(Uri.IsHexDigit)) throw new InvalidDataException();
        return s.ToUpperInvariant();
    }
    internal static Version VersionOf(JsonElement e)
    {
        string? s = e.GetProperty("version").GetString();
        if (!Version.TryParse(s, out var v) || v.Build < 0 || v.Revision != -1 || s != v.ToString() ||
            v.Major > 65535 || v.Minor > 65535 || v.Build > 65535) throw new InvalidDataException();
        return v;
    }

    internal static T Parse<T>(byte[] bytes, string type, Func<JsonElement,T> parse)
    {
        try
        {
            ReadOnlySpan<byte> marker = ",\"signature\":\""u8;
            int i = bytes.Length - 90 - marker.Length;
            if (i <= 1 || bytes.Length > Limit || !bytes.AsSpan(i).StartsWith(marker) || !bytes.AsSpan().EndsWith("\"}"u8))
                throw new InvalidDataException();
            var signature = Convert.FromBase64String(Encoding.ASCII.GetString(bytes, bytes.Length - 90, 88));
            using var reader = new StreamReader(typeof(SignedJson).Assembly.GetManifestResourceStream("ReleasePublicKey")!);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(reader.ReadToEnd()), out _);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData("FRPDeskLink/v2\n"u8);
            hash.AppendData(bytes, 0, i);
            hash.AppendData("}"u8);
            if (!key.VerifyHash(hash.GetHashAndReset(), signature)) throw new InvalidDataException();
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            if (root.GetProperty("platform").GetString() != "win-x64" || root.GetProperty("type").GetString() != type)
                throw new InvalidDataException();
            return parse(root);
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or
            KeyNotFoundException or CryptographicException or OverflowException) { throw new InvalidDataException(null, e); }
    }
}

internal sealed record ReleaseIndex(Version Version, Component Client, Component Runtime, Component Frpc, Component Full,
    string InstallHash, byte[] Bytes)
{
    internal static ReleaseIndex Read(byte[] bytes) => SignedJson.Parse(bytes, "catalog", root =>
    {
        var v = SignedJson.VersionOf(root);
        var client = Component.Read(root, "client");
        var full = Component.Read(root, "full");
        if (v < new Version(1, 8, 0) || v != client.Version || v != full.Version) throw new InvalidDataException();
        return new ReleaseIndex(v, client, Component.Read(root, "runtime"), Component.Read(root, "frpc"), full,
            SignedJson.Hex(root, "installHash", 64), bytes);
    });

    internal IEnumerable<Component> Packages => [Client, Runtime, Frpc, Full];

    internal Component[] Plan(InstalledRelease? old, string root)
    {
        if (old != null)
        {
            if (Version <= old.Version) return [];
            CheckDependency(old.Runtime, Runtime);
            CheckDependency(old.Frpc, Frpc);
        }
        var plan = new List<Component> { Client };
        if (old?.Runtime != Runtime || !old.Intact(root, "runtime")) plan.Add(Runtime);
        if (old?.Frpc != Frpc || !old.Intact(root, "frpc")) plan.Add(Frpc);
        return plan.ToArray();
    }

    internal static void CheckDependency(Component current, Component next)
    {
        if (current.Version > next.Version || current.Version == next.Version && current != next)
            throw new InvalidDataException();
    }
}

internal sealed record InstalledRelease(Version Version, Component Runtime, Component Frpc, Dictionary<string,string> Files)
{
    internal const string Receipt = "release.json";
    internal const string Client = "FRPDeskLink.exe";
    internal const string Tool = "tools/Maintenance.exe";
    internal static readonly string[] Required = [Client, Tool, "frpc.exe", "LICENSE", "licenses/frp.txt",
        "licenses/desktop.txt", "licenses/dotnet.txt", "licenses/dotnet-third-party.txt"];

    internal static string Kind(string name) => name switch
    {
        "frpc.exe" or "licenses/frp.txt" => "frpc",
        "licenses/desktop.txt" or "licenses/dotnet.txt" or "licenses/dotnet-third-party.txt" => "runtime",
        _ when name.StartsWith("dotnet/", StringComparison.Ordinal) => "runtime",
        _ => "client"
    };

    internal static InstalledRelease Read(string root) => Parse(ComponentFiles.ReadSmall(Path.Combine(root, Receipt)));
    internal static InstalledRelease Parse(byte[] bytes) => SignedJson.Parse(bytes, "installed", root =>
    {
        var files = new Dictionary<string,string>(StringComparer.Ordinal);
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var runtime = Component.Read(root, "runtime");
        foreach (var file in root.GetProperty("files").EnumerateObject())
        {
            var name = file.Name;
            if ((!Required.Contains(name) && !name.StartsWith("dotnet/", StringComparison.Ordinal)) ||
                name.Split('/').Any(p => p is "" or "." or ".." || p.EndsWith('.') ||
                    p.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '-'))) ||
                !unique.Add(name) || files.Count >= 1024) throw new InvalidDataException();
            files.Add(name, SignedJson.Hex(root.GetProperty("files"), name, 64));
        }
        var v = runtime.Version;
        if (!Required.All(files.ContainsKey) || !files.ContainsKey($"dotnet/host/fxr/{v}/hostfxr.dll") ||
            !files.ContainsKey($"dotnet/shared/Microsoft.NETCore.App/{v}/coreclr.dll") ||
            !files.ContainsKey($"dotnet/shared/Microsoft.WindowsDesktop.App/{v}/PresentationFramework.dll"))
            throw new InvalidDataException();
        return new InstalledRelease(SignedJson.VersionOf(root), runtime, Component.Read(root, "frpc"), files);
    });

    internal bool Intact(string root, string kind) =>
        Files.Where(pair => Kind(pair.Key) == kind).All(pair => ComponentFiles.Matches(root, pair.Key, pair.Value));

    internal void Verify(string root)
    {
        foreach (var pair in Files)
            if (!ComponentFiles.Matches(root, pair.Key, pair.Value)) throw new InvalidDataException(pair.Key);
        ComponentFiles.CheckTree(Path.Combine(root, "dotnet"), "dotnet/", Files);
    }
}
