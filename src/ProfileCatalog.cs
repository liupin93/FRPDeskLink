using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace DeskLink;

internal sealed record ProfileSummary(Guid Id, string Alias, string DeviceId, ServerOptions Server, Settings Settings,
    bool Owner, int Registered, bool DefaultAlias = false)
{
    internal string DisplayAlias => DefaultAlias ? Ui.L("DefaultServer") : Alias;
}

internal sealed record ServerProfile(Guid Id, string Alias, LocalState State, byte[] LogKey, string DeviceId, bool DefaultAlias = false)
{
    // A boot worker can migrate the catalog before the user's language is known.
    internal const string DefaultZh = "默认服务器", DefaultEn = "Default server";
    internal bool MatchesAlias(string value) => string.Equals(Alias, value, StringComparison.OrdinalIgnoreCase) ||
        DefaultAlias && string.Equals(DefaultEn, value, StringComparison.OrdinalIgnoreCase);
    internal ServerProfile Rename(string alias) => alias == Alias ? this : this with { Alias = alias, DefaultAlias = false };

    internal static string CertificateId(LocalState state)
    {
        using var cert = X509CertificateLoader.LoadPkcs12(state.Identity, null, X509KeyStorageFlags.EphemeralKeySet);
        if (!cert.HasPrivateKey) throw new InvalidDataException("原设备证书缺少私钥，未转换。");
        return Values.Id(cert);
    }

    internal static ServerProfile Create(string alias, LocalState state) =>
        new(Guid.NewGuid(), alias, state, RandomNumberGenerator.GetBytes(32), CertificateId(state));

    internal ProfileSummary Summary => new(Id, Alias, DeviceId, State.Server! with { Token = "" }, State.Settings,
        State.Registry.Owner == DeviceId, State.Registry.List.Count(device => device.Port > 0), DefaultAlias);

    internal Snapshot Cached()
    {
        var roster = State.Registry;
        var me = roster.Find(DeviceId) ?? new Device(DeviceId, State.Settings.Name, 0);
        var rows = new[] { me }.Concat(roster.List.Where(x => x.Id != DeviceId)).Select(d =>
            new DeviceRow(d.Id, d.Name, d.Id == DeviceId, d.Id == roster.Owner, d.Port,
                State.Mappings.GetValueOrDefault(d.Id) is > 0 and var port ? port : State.Restricted(d.Id) ? 0 : d.Port,
                "状态未知", "发布状态未知", "", false, PortUpdateStatus.None)
                { OutsideRange = State.Restricted(d.Id) && State.Mappings.GetValueOrDefault(d.Id) == 0 }).ToArray();
        var removed = (roster.Removed ?? []).Select(id => new RemovedDevice(id, State.RemovedNames?.GetValueOrDefault(id))).ToArray();
        return new(DeviceId, State.Settings, Summary.Server, "已停用", "已停用", Summary.Owner,
            roster.Blocked(DeviceId), rows, removed, roster.Owner);
    }
}

internal sealed record ProfileCatalog(ServerProfile[] Profiles, Guid ActiveId, int Retention = 30, int FormatVersion = 2)
{
    public FrpcSelection Frpc { get; init; } = new();
    internal ServerProfile? Find(Guid id) => Profiles.FirstOrDefault(p => p.Id == id);
    internal ProfileCatalog Put(ServerProfile p) => this with
    {
        Profiles = Find(p.Id) == null ? [.. Profiles, p] : Profiles.Select(x => x.Id == p.Id ? p : x).ToArray()
    };
    internal void Validate()
    {
        if (FormatVersion != 2 || Profiles == null || Retention is < 1 or > 99 ||
            Profiles.Any(p => p == null || p.Id == Guid.Empty || string.IsNullOrWhiteSpace(p.Alias) ||
                p.State?.Server == null || p.State.Registry == null || p.State.Mappings == null || p.State.Settings == null ||
                p.State.FormatVersion != LocalState.CurrentFormat || p.LogKey?.Length != 32 || p.DeviceId != ServerProfile.CertificateId(p.State)) ||
            Profiles.DistinctBy(p => p.DeviceId).Count() != Profiles.Length ||
            Profiles.DistinctBy(p => p.Id).Count() != Profiles.Length || (ActiveId != Guid.Empty && Find(ActiveId) == null))
            throw new InvalidDataException("设备数据不完整，已保留原文件。");
        foreach (var profile in Profiles)
        {
            profile.State.Server!.Validate();
            var roster = profile.State.Registry;
            Values.Name(profile.State.Settings.Name);
            if (roster.List.Any(x => string.IsNullOrWhiteSpace(x.Id) || x.Port is < 0 or > 65535) ||
                roster.List.DistinctBy(x => x.Id).Count() != roster.List.Length || profile.State.Mappings.Values.Any(p => p is < 0 or > 65535))
                throw new InvalidDataException("原设备名单或端口记录无效，未转换。");
            Values.Port(profile.State.Settings.Start);
            Values.Port(profile.State.Settings.Target);
        }
    }
}

internal sealed partial class Storage
{
    private string DeviceFile => Path.Combine(root, "device.dat");
    private bool pending;

    internal void RefreshArchive(ProfileCatalog catalog)
    {
        SaveCatalog(catalog);
        SaveCatalog(catalog);
    }
    internal ProfileCatalog? ReadCatalog()
    {
        if (File.Exists(DeviceFile))
        {
            // A signed-in tray may be reading the boot worker's last atomic save.
            using var file = new FileStream(DeviceFile, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            byte[] encrypted = new byte[file.Length];
            file.ReadExactly(encrypted);
            byte[] bytes = ProtectedData.Unprotect(encrypted, null, Scope);
            try
            {
                using var json = JsonDocument.Parse(bytes);
                if (json.RootElement.TryGetProperty("FormatVersion", out var version) && version.GetInt32() == 2)
                {
                    var result = JsonSerializer.Deserialize<ProfileCatalog>(bytes) ?? throw new InvalidDataException();
                    result.Validate();
                    return result;
                }
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        return null;
    }
    internal ProfileCatalog LoadCatalog(bool deferUpgrade = false)
    {
        if (ReadCatalog() is { } current) return current;
        // Load performs the pre-1.8 upgrades first. Its input remains readable by
        // the previous client until the update helper has accepted startup.
        var old = Load();
        ServerProfile[] profiles = old.Server == null ? [] :
            [ServerProfile.Create(ServerProfile.DefaultZh, old) with { DefaultAlias = true }];
        var catalog = new ProfileCatalog(profiles, profiles.FirstOrDefault()?.Id ?? Guid.Empty);
        catalog.Validate();
        pending = deferUpgrade;
        SaveCatalog(catalog);
        return catalog;
    }

    // A failed replace must never signal success to the program installer.
    // Keep the previous encrypted bytes until the acknowledgement was sent.
    internal void CommitUpgrade(Action acknowledge)
    {
        if (!pending) { acknowledge(); return; }
        File.Delete(DeviceFile + ".pending.bak");
        File.Replace(DeviceFile + ".pending", DeviceFile, DeviceFile + ".bak");
        try { acknowledge(); }
        catch
        {
            File.Replace(DeviceFile + ".bak", DeviceFile, null);
            throw;
        }
        pending = false;
    }
    internal void DiscardUpgrade()
    {
        if (!pending) return;
        File.Delete(DeviceFile + ".pending");
        File.Delete(DeviceFile + ".pending.bak");
        pending = false;
    }
    internal void SaveCatalog(ProfileCatalog catalog)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(catalog);
        try
        {
            Write(DeviceFile + (pending ? ".pending" : ""), ProtectedData.Protect(bytes, null, Scope), candidate =>
            {
                var check = ProtectedData.Unprotect(File.ReadAllBytes(candidate), null, Scope);
                try
                {
                    if (!bytes.AsSpan().SequenceEqual(check) || JsonSerializer.Deserialize<ProfileCatalog>(check) == null)
                        throw new InvalidDataException("设备数据转换校验失败，已保留原文件。");
                }
                finally { CryptographicOperations.ZeroMemory(check); }
            });
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
