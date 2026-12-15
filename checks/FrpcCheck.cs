using DeskLink;
using System.IO.Compression;

internal static partial class Checks
{
    private static async Task CheckFrpc(string workspace, string root, ServerOptions live)
    {
        string client = Path.Combine(workspace, "frp", "frpc.exe"), server = Path.Combine(workspace, "frp", "frps.exe");
        string dir = Path.Combine(root, "components");
        Directory.CreateDirectory(dir);
        string zip = Path.Combine(root, "pair.zip");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            archive.CreateEntryFromFile(client, "frp_win_amd64/frpc.exe", CompressionLevel.NoCompression);
            archive.CreateEntryFromFile(server, "frp_win_amd64/frps.exe", CompressionLevel.NoCompression);
            archive.CreateEntry("frp_win_amd64/frpc.toml");
        }
        var files = new FrpcComponents(dir, client);
        var bundled = files.Bundle;
        string staged;
        using (var pair = FrpImport.Open(zip, null))
        {
            staged = pair.Client;
            Must(pair.ClientHash == bundled.Hash && await FrpImport.ReadVersion(staged) == bundled.Version,
                "version from client executable in nested ZIP");
            Must(await FrpImport.ReadVersion(Path.Combine(Path.GetDirectoryName(staged)!, "frps.exe")) == bundled.Version,
                "matching server version");
            await pair.TestTunnel();
            Must(!File.Exists(Path.Combine(Path.GetDirectoryName(staged)!, "frpc.toml")), "loopback login, reload and bidirectional STCP without importing config");
        }
        Must(!File.Exists(staged), "temporary test pair removed");
        using (var pair = FrpImport.Open(client, server))
            Must(pair.ClientHash == bundled.Hash, "standalone executable pair");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Update)) archive.CreateEntry("../frpc.exe");
        bool unsafeRejected = false;
        try { using var ignored = FrpImport.Open(zip, null); }
        catch (InvalidDataException) { unsafeRejected = true; }
        Must(unsafeRejected, "reject unsafe archive paths");
        bool mismatch = false;
        try { FrpcComponents.Stage(dir, server, bundled.Hash); }
        catch (InvalidDataException) { mismatch = true; }
        Must(mismatch && !File.Exists(files.Resolve(bundled)), "reject unexpected bytes before installation");
        FrpcComponents.Stage(dir, client, bundled.Hash);
        var lower = bundled with { Version = new(0, 1, 0) };
        var higher = bundled with { Version = new(99, 0, 0) };
        Must(files.ResolveSelection(new(lower), out _) is { Custom: null, FirstConnection: true } &&
            files.ResolveSelection(new(higher), out _).Custom == higher &&
            files.ResolveSelection(new(bundled), out _).Custom == bundled, "only a higher bundle starts a takeover trial");
        var store = new Storage(dir);
        var catalog = store.LoadCatalog();
        // Use the supplied pair for both sides and simulate an older installed
        // baseline in this isolated catalog. Never fetch an untrusted executable.
        store.SaveCatalog(catalog with { Frpc = new(lower, RejectedBundle: bundled.Hash) });
        await using (var offline = new ProfileManager(dir, client))
        {
            var import = new Command("frpc-probe", ExpectedActive: Guid.Empty, ProbeId: Guid.NewGuid(), Component: bundled);
            Must((await offline.Execute(import)).Ok &&
                (await offline.Execute(import with { Op = "frpc-apply" })).Ok &&
                offline.View().Frpc is { Manual: true, Running: false } &&
                store.LoadCatalog().Frpc.FirstConnection, "offline import selects component immediately and remembers first connection");
        }
        var state = LocalState.Create();
        var id = ServerProfile.CertificateId(state);
        var profile = ServerProfile.Create("component", Agent.WithOwner(state with { Server = live, Settings = new("A", 25010, Publish: true) }, id));
        store.SaveCatalog(store.LoadCatalog().Put(profile) with { ActiveId = profile.Id });
        await using (var manager = new ProfileManager(dir, client))
        {
            await Wait("manual client active", () => manager.View().Frpc is { Manual: true, Running: true } &&
                manager.View().Devices[0].Desktop == "已发布");
            Must(!store.LoadCatalog().Frpc.FirstConnection, "first successful real activation commits the import");
            var pid = FrpcPid(manager.Running!);
            Command request = new("frpc-probe", ExpectedActive: profile.Id, ProbeId: Guid.NewGuid());
            Must(!(await manager.Execute(request with { Component = bundled })).Ok &&
                !(await manager.Execute(request with { Component = lower })).Ok &&
                !(await manager.Execute(request with { Component = higher })).Ok,
                "reject same, lower and falsely claimed version");
            Must((await manager.Execute(request)).Ok && pid == FrpcPid(manager.Running!), "preflight keeps live process");
            Must(!(await manager.Execute(request with { Op = "frpc-apply", Impact = ["unexpected"] })).Ok &&
                pid == FrpcPid(manager.Running!), "stale session confirmation leaves original intact");
            Must((await manager.Execute(request)).Ok &&
                (await manager.Execute(request with { Op = "frpc-apply", Impact = [] })).Ok &&
                manager.View().Frpc is { Manual: false, Running: true } && manager.Id == id &&
                manager.View().Devices[0].Desktop == "已发布", "restore bundled version without changing identity");
        }
        catalog = store.LoadCatalog();
        // The candidate has the recorded hash but cannot launch. The old
        // executable must recover the real node and desktop without user input.
        byte[] invalid = "incompatible test component"u8.ToArray();
        var bad = new FrpcFile(higher.Version, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(invalid)));
        File.WriteAllBytes(files.Resolve(bad), invalid);
        store.SaveCatalog(catalog with { Frpc = new(bad, FirstConnection: true) });
        await using (var failed = new ProfileManager(dir, client))
        {
            await Wait("failed activation rolls back to a healthy desktop", () =>
                failed.View().Frpc is { Manual: false, Running: true, RolledBack: true } &&
                failed.View().Devices[0].Desktop == "已发布" && failed.Id == id);
            Must(store.LoadCatalog().Frpc.Custom == null, "rollback is durable");
        }
        store.SaveCatalog(catalog with { ActiveId = Guid.Empty, Frpc = new(bundled, FirstConnection: true, Checking: true) });
        await using (var restart = new ProfileManager(dir, client))
            Must(restart.View().Frpc is { Manual: false, Running: false, RolledBack: true }, "interrupted trial restores previous selection");
        File.WriteAllText(files.Resolve(bundled), "corrupt");
        store.SaveCatalog(catalog with { ActiveId = Guid.Empty, Frpc = new(bundled) });
        await using (var damaged = new ProfileManager(dir, client))
            Must(damaged.View().Frpc is { Manual: false, RolledBack: true }, "corrupt custom binary is never started");
        Storage.ClearProfile(dir, () => { });
        Must(!Directory.Exists(dir), "cleanup removes only managed components");
    }
}
