using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Server.Backup;
using MessageLink.Storage;

// An added account's removal that the server's stop cut off after the registry had it: the next start finishes it, and
// leaves every other account's sign-in, and whatever it can't tell, as it was.
internal static class RemovedAccountChecks
{
    private static readonly string[] Services = ["google", "messenger", "instagram"];

    public static async Task RunAsync()
    {
        await CutOffAsync();
        await OthersStayAsync();
        await HeldAsync();
        await UnreadableAsync();
    }

    // The registry says removed, and the process ends before the service's own sign-out has run.
    private static async Task CutOffAsync()
    {
        await using var set = await MultipleAccountChecks.AccountSet.OpenAsync();
        var paths = new ServerBackupPaths(set.Root, Path.Combine(set.Root, "keys"));
        var removals = new List<(ProviderAccounts.Account Account, Task Removal)>();
        var profile = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService);
        try
        {
            foreach (var service in Services)
            {
                var account = await set.Pool.AddAsync(service);
                await SignInAsync(account.Slot, service, set.Protector, profile);
                await account.Lifecycle.WaitAsync();
                removals.Add((account, set.Pool.RemoveAsync(account.Registration.Key)));
                await Until(() => !set.Pool.Available.Contains(account), "the account was not fenced");
            }
            Check(await RestoreAsync(paths, set.Protector) == RestoreOutcomes.InUse, "a restore went on beside a saved sign-in");
            await using (var next = set.NextStart())
            {
                await next.LoadAsync();
                Check(next.Available.Count == 0, "a removed account came back");
            }
            foreach (var (account, _) in removals) Check(Saved(account.Slot).Length == 0, $"{account.Registration.Service}: left {string.Join(" ", Saved(account.Slot))}");
            Check(!Directory.Exists(profile.Path), "the removed Google Messages account's browser profile stayed");
            // Past the sign-ins, the restore looks for its backup, which isn't there.
            Check(await RestoreAsync(paths, set.Protector) == RestoreOutcomes.Missing, "a removed account still holds up a restore");
        }
        finally
        {
            foreach (var (account, removal) in removals) { account.Lifecycle.Release(); await removal; }
            await profile.DeleteAsync();
        }
        Console.WriteLine("PASS A removal cut off after the registry had it is finished at the next start for Google Messages, Messenger and Instagram, and no longer holds up a restore");
    }

    // Beside removed accounts: a live one of each service, the same person's among them, one whose sign-in was saved as
    // the server stopped, and a slot the registry doesn't name. In a removed slot itself, only the sign-in goes.
    private static async Task OthersStayAsync()
    {
        await using var set = await MultipleAccountChecks.AccountSet.OpenAsync();
        var root = Path.Combine(set.Root, "beside");
        ProviderAccountSlot Slot(string key) => new(key, Path.Combine(root, "ProviderAccounts", key));
        ProviderAccounts.Registration Row(string service, bool removed = false, bool pending = false, string person = "101") =>
            new(Guid.NewGuid().ToString("N"), service, ProviderAccounts.Identity(service, person), removed, pending);
        var removed = Services.Select(service => Row(service, removed: true)).ToArray();
        ProviderAccounts.Registration[] kept = [.. Services.Select(service => Row(service)), .. Services.Select(service => Row(service, pending: true, person: "202"))];
        var unnamed = Row("messenger");
        var profiles = new List<GoogleSignInProfile>();
        try
        {
            foreach (var row in removed.Concat(kept).Append(unnamed))
            {
                var profile = GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService);
                profiles.Add(profile);
                await SignInAsync(Slot(row.Key), row.Service, set.Protector, profile);
            }
            // Signed out while its account folder was held, its pointer since unreadable: neither says whose it was.
            var instagram = Slot(removed[2].Key);
            File.WriteAllBytes(instagram.PathFor("Instagram", "active.protected"), [1, 2, 3]);
            Write(instagram.PathFor("Instagram", "accounts", new string('e', 64), "session.protected"));
            string[] others =
            [
                Slot(removed[0].Key).PathFor("archive.db"), Slot(removed[0].Key).PathFor("GoogleMessagesSpike", "profile.protected"),
                Slot(removed[1].Key).PathFor("Messenger", "accounts", "synthetic", "messages.db"), instagram.PathFor("Instagram", InstagramSessionStore.GuardFile),
            ];
            foreach (var file in others) Write(file);
            var before = kept.Append(unnamed).ToDictionary(row => row.Key, row => Saved(Slot(row.Key)));
            Check(before.Values.All(files => files.Length > 0), "nothing saved to keep");
            await RegisterAsync(root, set.Protector, [.. removed, .. kept]);

            await using var next = set.NextStart(root);
            await next.LoadAsync();
            foreach (var row in removed) Check(Saved(Slot(row.Key)).Length == 0, $"{row.Service}: left {string.Join(" ", Saved(Slot(row.Key)))}");
            foreach (var row in kept.Append(unnamed))
                Check(Saved(Slot(row.Key)).SequenceEqual(before[row.Key]), $"{row.Service} pending={row.Pending}: only {string.Join(" ", Saved(Slot(row.Key)))} is left");
            Check(next.Added.Count == kept.Length && next.Added.All(account => account.Kind.SessionSaved(account)), "a kept account is not signed in");
            Check(others.All(File.Exists), "more than a removed account's sign-in went");
            for (var index = 0; index < profiles.Count; index++)
                Check(Directory.Exists(profiles[index].Path) == (index != 0), index == 0 ? "the removed account's browser profile stayed" : "another account's browser profile went");
        }
        finally { foreach (var profile in profiles) await profile.DeleteAsync(); }
        Console.WriteLine("PASS Finishing a removal leaves the live accounts, one saved as the server stopped, a slot the registry doesn't name, and a removed slot's own history and limits");
    }

    // A file another program holds doesn't stop the start, and goes at the next one.
    private static async Task HeldAsync()
    {
        await using var set = await MultipleAccountChecks.AccountSet.OpenAsync();
        var root = Path.Combine(set.Root, "held");
        var rows = Services.Skip(1).Select(service => new ProviderAccounts.Registration(Guid.NewGuid().ToString("N"), service, Removed: true)).ToArray();
        var slots = rows.Select(row => new ProviderAccountSlot(row.Key, Path.Combine(root, "ProviderAccounts", row.Key))).ToArray();
        for (var index = 0; index < rows.Length; index++) await SignInAsync(slots[index], rows[index].Service, set.Protector, null);
        await RegisterAsync(root, set.Protector, rows);
        using (new FileStream(slots[0].PathFor("Messenger", "session.protected"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await using var next = set.NextStart(root);
            await next.LoadAsync();
            Check(Saved(slots[0]).Length > 0 && Saved(slots[1]).Length == 0, "a held file stopped the other account's");
        }
        await using (var next = set.NextStart(root)) await next.LoadAsync();
        Check(Saved(slots[0]).Length == 0, "the file let go of was not deleted at the next start");
        Console.WriteLine("PASS A removed account's file held by another program doesn't stop the start, and goes at the next one");
    }

    // A registry that can't be read names nobody as removed.
    private static async Task UnreadableAsync()
    {
        await using var set = await MultipleAccountChecks.AccountSet.OpenAsync();
        var root = Path.Combine(set.Root, "unreadable");
        var key = Guid.NewGuid().ToString("N");
        var slot = new ProviderAccountSlot(key, Path.Combine(root, "ProviderAccounts", key));
        await SignInAsync(slot, "messenger", set.Protector, null);
        var before = Saved(slot);
        await RegisterAsync(root, set.Protector, [new(key, "messenger", Removed: true), new("not-a-key", "messenger")]);
        foreach (var damage in new Action<string>[] { _ => { }, path => File.WriteAllBytes(path, [1, 2, 3]) })
        {
            damage(Path.Combine(root, "ProviderAccounts", "registry.protected"));
            await using var next = set.NextStart(root);
            var refused = false;
            try { await next.LoadAsync(); }
            catch (Exception failure) when (failure is InvalidDataException or JsonException) { refused = true; }
            Check(refused && Saved(slot).SequenceEqual(before), "a registry that can't be read deleted a sign-in");
        }
        Console.WriteLine("PASS An account registry that can't be read deletes nothing");
    }

    // What a signed-in account of the service has in its slot, all invented.
    private static async Task SignInAsync(ProviderAccountSlot slot, string service, IStateProtector protector, GoogleSignInProfile? profile)
    {
        switch (service)
        {
            case "google":
                Write(slot.PathFor("GoogleMessagesSpike", "session.protected"));
                Write(slot.PathFor("GoogleMessagesSpike", "session.protected.previous"));
                Write(slot.PathFor("GoogleMessages", "sign-in-made"));
                File.WriteAllText(slot.PathFor("GoogleMessages", "browser-profile"), profile!.Id);
                break;
            case "messenger":
                Write(slot.PathFor("Messenger", "session.protected"));
                Write(slot.PathFor("Messenger", "chats.protected"));
                Write(slot.PathFor("Messenger", "push-timing.protected"));
                break;
            default:
                await new InstagramSessionStore(slot.PathFor("Instagram"), protector).SaveSessionAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { accountKey = new string('d', 64) })));
                break;
        }
    }

    private static void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "synthetic");
    }

    private static async Task RegisterAsync(string root, IStateProtector protector, ProviderAccounts.Registration[] rows)
    {
        var path = Path.Combine(root, "ProviderAccounts", "registry.protected");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, await protector.ProtectAsync(JsonSerializer.SerializeToUtf8Bytes(rows)));
    }

    // The files of a sign-in in a slot, by their path there.
    private static string[] Saved(ProviderAccountSlot slot) => !Directory.Exists(slot.Root) ? [] :
        [.. Directory.EnumerateFiles(slot.Root, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(slot.Root, file))
            .Where(file => Path.GetFileName(file) is var name && (name.StartsWith("session.protected", StringComparison.Ordinal) || name is "active.protected" or "chats.protected" or "push-timing.protected" or "browser-profile"))
            .Order(StringComparer.Ordinal)];

    // How a restore chosen now ends at the next start, its backup not there.
    private static async Task<string?> RestoreAsync(ServerBackupPaths paths, IStateProtector protector)
    {
        await ServerRestore.StageAsync(paths, protector, new(1, "missing.msgbackup", "synthetic", [], DateTimeOffset.UtcNow));
        return (await ServerRestore.StartAsync(paths, protector, null, () => false, _ => { }) as RestoreStart.Open)?.Outcome?.Outcome;
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at RemovedAccountChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
