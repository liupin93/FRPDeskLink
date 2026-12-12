using DeskLink;

internal static partial class Checks
{
    private static async Task CheckRejoin(string root, Func<string, Agent> create, Func<Agent, Task> close,
        Func<Agent, string, int, bool, bool, Task> configure, int start, int portA, int portB)
    {
        var previous = new string('A', 64);
        var next = new string('B', 64);
        var ticket = RecoveryTicket.Create("group", "owner", previous)!;
        var challenge = new RecoveryChallenge(previous, ticket.SealedKey);
        var proof = RecoveryTicket.Sign("group", "owner", next, challenge);
        Must(ticket.IsValid() && !new RecoveryTicket([1], [2]).IsValid() &&
            ticket.Verify(previous, next, proof) && !ticket.Verify(previous, previous, proof) &&
            RecoveryTicket.Sign("other", "owner", next, challenge) == null &&
            RecoveryTicket.Sign("group", "different", next, challenge) == null,
            "machine recovery proof bound to group, controller and new ID");
        var legacy = new { Name = "B", Start = start, Port = 0, Op = "sync", Reserved = new[] { 3389 }, OwnerEpoch = 0L };
        Must(System.Text.Json.JsonSerializer.Serialize(legacy) == System.Text.Json.JsonSerializer.Serialize(
            new Announcement("B", start, Reserved: [3389])), "old sync signatures stay compatible");

        var a = create("A");
        await configure(a, "A", portA, true, true);
        var b = create("B");
        await configure(b, "B", portB, true, false);
        var c = create("C");
        await configure(c, "C", portB, true, false);
        await Wait("three registered devices", () => a.View().Devices.Count(x => x.Live) == 3 &&
            c.View().Devices.Count(x => x.Live) == 3);
        var original = b.Id;
        var duplicate = create("Other");
        await configure(duplicate, "b", portB, true, false);
        await Wait("live client cannot be replaced", () => duplicate.View().Directory.Contains("同名设备仍在线") &&
            a.View().Devices.Single(x => x.Id == original).ReplacementId == null);
        await close(duplicate);
        int controllerPid = FrpcPid(a), peerPid = FrpcPid(c);
        using var session = await OpenMapped(a.View().Devices.Single(x => x.Id == c.Id).LocalPort, 0x42);
        var controller = new Storage(Path.Combine(root, "A"));
        var peer = new Storage(Path.Combine(root, "C"));
        Must(controller.Load().Tickets?.ContainsKey(original) == true && peer.Load().Tickets == null,
            "only controller stores the sealed recovery ticket");
        int port = start + 24, custom = start + 25;
        await close(b);
        var oldCopy = new Storage(Path.Combine(root, "Other"));
        oldCopy.Save(new Storage(Path.Combine(root, "B")).Load());
        Must((await a.Execute(new("assign-port", original, port))).Ok, "controller changes the offline port");
        await Wait("third peer gets new port", () => c.View().Devices.Any(x => x.Id == original && x.Port == port));
        Must((await c.Execute(new("map", original, custom))).Ok, "third peer sets local override");
        Storage.ClearProfile(Path.Combine(root, "B"), () => { });
        b = create("B");
        await configure(b, "B", portB, true, false);
        Must(b.Id != original, "cleanup creates a new identity");
        await Wait("automatic rejoin replaces exactly one row and keeps latest assignment", () =>
            a.View().Devices.Length == 3 && a.View().Devices.Any(x => x.Id == b.Id && x.Live && x.Port == port &&
                x.PortUpdate == PortUpdateStatus.Confirmed) && b.View().Devices[0].Port == port &&
            c.View().Devices.Any(x => x.Id == b.Id && x.Live && x.Port == port && x.LocalPort == custom),
            () => b.View().Directory);
        await session.GetStream().WriteAsync(new byte[] { 9 });
        byte[] echoed = new byte[1];
        await session.GetStream().ReadExactlyAsync(echoed).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Must(echoed[0] == 9 && controllerPid == FrpcPid(a) && peerPid == FrpcPid(c), "unrelated A-C session and processes survive");
        using (await OpenMapped(port, 0x42)) { }
        using (await OpenMapped(custom, 0x42, "127.0.0.3")) { }
        Must(a.View().RemovedDevices.Length == 0 && controller.Load().RetiredIds!.Contains(original),
            "retired certificate is kept separate from removals");
        await Wait("recovery ticket renewed", () => controller.Load().Tickets?.ContainsKey(b.Id) == true);
        var stale = create("Other");
        await Wait("restored copy of retired identity denied", () => stale.View().Removed &&
            stale.View().Directory == Agent.Replaced && a.View().Devices.All(x => x.Id != original));
        await close(stale);

        // Simulate a 1.6.0 enrollment that never issued a recovery key.
        original = b.Id;
        await close(b);
        await close(a);
        controller.Save(controller.Load() with { Tickets = null });
        Storage.ClearProfile(Path.Combine(root, "B"), () => { });
        a = create("A");
        b = create("B");
        await configure(b, "B", portB, true, false);
        await Wait("legacy enrollment waits for controller review", () =>
            b.View().WaitingForRegistration && b.View().Directory == Agent.RejoinRequested &&
            a.View().Devices.Any(x => x.Id == original && x.ReplacementId == b.Id && !x.Live &&
                x.CanAct && x.Action == "核对身份" && x.Connection == "待确认重新登记"));
        var approve = new Command("replace", original, port, ReplacementId: b.Id);
        Must(!(await c.Execute(approve)).Ok && !(await a.Execute(approve with { ReplacementId = c.Id })).Ok &&
            !(await a.Execute(approve with { Port = port + 1 })).Ok, "reject non-controller, stale ID and stale port");
        Must((await a.Execute(approve)).Ok && !(await a.Execute(approve)).Ok, "approve legacy rejoin exactly once");
        await Wait("legacy rejoin keeps all mappings", () => b.View().Devices[0].Port == port &&
            a.View().Devices.Any(x => x.Id == b.Id && x.Live) &&
            c.View().Devices.Any(x => x.Id == b.Id && x.Live && x.LocalPort == custom));
        Must((await a.Execute(new("remove", b.Id))).Ok, "explicit removal");
        string removed = b.Id;
        await close(b);
        Storage.ClearProfile(Path.Combine(root, "B"), () => { });
        b = create("B");
        await configure(b, "B", portB, true, false);
        await Wait("same-name reset cannot undo explicit removal", () => b.View().Directory.Contains("同名设备已被移除") &&
            a.View().RemovedDevices.Single().Id == removed);
        Must((await a.Execute(new("readmit", removed))).Ok, "controller explicitly allows removed device");
        await Wait("reset client registers after readmission", () => a.View().Devices.Any(x => x.Id == b.Id && x.Live));
    }
}
