using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MessageLink.App.Services.Backup;
using MessageLink.Server.Backup;
using MessageLink.Protocol;

internal static partial class ServerBackupChecks
{
    private static async Task DestinationChecksAsync(string root)
    {
        var made = await MakeServerAsync(root, "destinations");
        var messenger = new Messenger();
        var service = new ServerBackupService(made.Paths, made.Protector, null, messenger, "9.9.9", _ => { });
        Check(service.ChooseFolder("relative") == "not_full");
        Check(service.ChooseFolder(made.Paths.Data) == "internal" && service.ChooseFolder(Path.Combine(made.Paths.Keys, "sub")) == "internal");
        if (!OperatingSystem.IsWindows())
        {
            var missing = Path.Combine(root, "not-mounted");
            Check(service.ChooseFolder(missing) == "missing" && !Directory.Exists(missing), "a missing Linux mount path was created inside the container");
            var alias = Path.Combine(root, "data-alias");
            Directory.CreateSymbolicLink(alias, made.Paths.Data);
            try { Check(service.ChooseFolder(alias) == "internal", "a symlink bypassed the server data restriction"); }
            finally { Directory.Delete(alias); }
        }
        var sentinel = Path.Combine(made.Folder, ".messages-write-check");
        File.WriteAllText(sentinel, "SYNTHETIC existing file");
        Check(service.ChooseFolder(made.Folder) == "chosen" && File.ReadAllText(sentinel) == "SYNTHETIC existing file");
        await service.SetPasswordAsync(Password);
        service.SetEnabled(false);
        var restarted = new ServerBackupService(made.Paths, made.Protector, "ignored-startup-path", messenger, "9.9.9", _ => { });
        Check(restarted.Folder == made.Folder && !restarted.Settings.Enabled && restarted.HasPassword, "destination, password and schedule must survive restart");
        restarted.SetEnabled(true);
        Check((await restarted.BackUpNowAsync()).Succeeded && await restarted.CheckNowAsync() == "ok");
        var good = restarted.Settings.LastSuccess;
        var nameBefore = restarted.Settings.LastName;
        Check(restarted.ChooseFolder(made.Folder) == "chosen" && restarted.Settings.LastSuccess == good && restarted.Settings.LastName == nameBefore,
            "reselecting the same local destination erased its history");
        messenger.Connected = false;
        Check(await restarted.BackUpNowAsync() is { Succeeded: false, Failure: "messenger", Bytes: > 0 } && restarted.Settings.LastSuccess == good,
            "a partial backup claimed complete success");
        Check(restarted.Status().State == ServerBackupStates.Failing && File.Exists(Path.Combine(made.Folder, restarted.Settings.LastName!)));
        Check(ServerRestore.Preview(Path.Combine(made.Folder, restarted.Settings.LastName!), Password).MessengerLeftOut == "not_connected");
        Console.WriteLine("PASS Local destination survives restart, preserves existing files, writes encrypted backups and reports missing Messenger history honestly");

        var valid = new BackupDestination("smb", Server: "127.0.0.1", Share: "fixture", Subfolder: "backups", User: "nobody", Domain: "", Password: "fixture-only");
        Check(BackupDestination.ValidSmb(valid));
        foreach (var path in new[] { "..", "a\\..\\b", "\\root", "a\\", "a:b", "a\0b", "a.\\b", "a?b" })
            Check(!BackupDestination.ValidSmb(valid with { Subfolder = path }), "unsafe SMB path accepted");
        foreach (var host in new[] { "smb://server", "user@server", "server/share", "server:445" }) Check(!BackupDestination.ValidSmb(valid with { Server = host }));
        var protectedFile = Path.Combine(made.Paths.Backup, "destination.protected");
        File.WriteAllText(protectedFile, "damaged");
        var damaged = new ServerBackupService(made.Paths, made.Protector, made.Folder, null, "9.9.9", _ => { });
        Check(damaged.Folder is null && damaged.DestinationUnreadable, "unreadable destination fell back to a different disk");
        Console.WriteLine("PASS Invalid SMB paths are refused and a damaged destination never falls back to another disk");

        var broken = NewServer(root, "destination-save-failure", out var brokenProtector);
        Directory.CreateDirectory(broken.BackupSettings); // Deliberately prevents the settings rename.
        var saving = new ServerBackupService(broken, brokenProtector, null, null, "9.9.9", _ => { });
        Check(saving.ChooseFolder(made.Folder) == "chosen_settings" && saving.Status().Failure == "settings");
        Check(new ServerBackupService(broken, brokenProtector, null, null, "9.9.9", _ => { }).Folder == made.Folder);
        await saving.SetPasswordAsync(Password);
        var passwordAt = saving.Settings.PasswordSetAt;
        Check(saving.HasPassword && saving.Status().Failure == "settings");
        Check(new ServerBackupService(broken, brokenProtector, null, null, "9.9.9", _ => { }).Settings.PasswordSetAt == passwordAt);
        Check(!(await saving.BackUpNowAsync()).Succeeded && saving.Status().LastGood is null, "unsaved result claimed success");
        Directory.Delete(broken.BackupSettings);
        Check((await saving.BackUpNowAsync()).Succeeded && await saving.CheckNowAsync() == "ok", "the saved password did not encrypt the next backup");
        Console.WriteLine("PASS Failed settings persistence is reported and never claims a completed backup");

        var crash = NewServer(root, "destination-crash", out var crashProtector);
        var oldFolder = Path.Combine(root, "old-destination");
        var newFolder = Path.Combine(root, "new-destination");
        Directory.CreateDirectory(oldFolder); Directory.CreateDirectory(newFolder);
        var changing = new ServerBackupService(crash, crashProtector, oldFolder, null, "9.9.9", _ => { });
        await changing.SetPasswordAsync(Password);
        Check((await changing.BackUpNowAsync()).Succeeded);
        var oldSettings = File.ReadAllBytes(crash.BackupSettings);
        File.Delete(crash.BackupSettings); Directory.CreateDirectory(crash.BackupSettings);
        Check(changing.ChooseFolder(newFolder) == "chosen_settings");
        Directory.Delete(crash.BackupSettings); File.WriteAllBytes(crash.BackupSettings, oldSettings);
        var afterCrash = new ServerBackupService(crash, crashProtector, oldFolder, null, "9.9.9", _ => { });
        Check(afterCrash.Folder == newFolder && afterCrash.Settings.LastSuccess is null && afterCrash.Settings.LastName is null);
        Console.WriteLine("PASS A changed destination with interrupted settings persistence cannot inherit the old location's good backup after restart");
        await ShareLocationAsync(root);
        await OwnDiskAsync(root);
        await OwnDiskUnwritableAsync(root);
        await ShareLeftoversAsync(root);
        await RefusedAndUnsavedAsync(root);
    }

    // A share in use, through the same location seam a real file server's SMB is behind: a backup published there under
    // its own tag, counted, read back, listed and copied out for a restore; a refused saved sign-in pauses backups
    // until Test proves it again, and a share that stops answering holds the next try for 30 seconds. The SMB adapter
    // itself is the fixture's (--smb-fixture).
    private static async Task ShareLocationAsync(string root)
    {
        var made = await MakeServerAsync(root, "share-location");
        var share = new MemoryShare();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var service = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", _ => { }, clock) { FileServer = share };
        await service.SetPasswordAsync(Password);
        Check(await service.ChooseSmbAsync("nas", "backups", "Message Link", "me", "", "share secret", default) == "chosen" && service.SavedShare is { Server: "nas" });
        var first = await service.BackUpNowAsync();
        Check(first.Succeeded && share.Files.Keys.Count(name => name.EndsWith(BackupFile.Extension, StringComparison.Ordinal)) == 1 && service.Status().Kept == 1, "a backup to the share");
        Check(await service.CheckNowAsync() == "ok", "the share's backup didn't read back");
        var listed = await service.ListRestoreAsync(default);
        var prepared = await service.PrepareRestoreAsync(listed.Single().Name, default);
        Check(File.ReadAllBytes(prepared).AsSpan().SequenceEqual(share.Files[listed.Single().Name]), "the restore's copy differs from the share's backup");
        service.DiscardPrepared(Path.GetFileName(prepared));

        // The share's backup held by another program: in use, as a local folder says it, and checked again shortly; the
        // share answered, so the next try is not held off. One its host keeps online only is said so from the listing,
        // never downloaded.
        var latest = listed.Single().Name;
        share.Held = latest;
        var heldSignIns = share.SignIns;
        Check(await service.CheckNowAsync() == "busy" && service.Status().Check == "busy", "a share's backup another program holds was not said as in use");
        share.Held = null;
        Check(await service.CheckNowAsync() == "ok" && share.SignIns == heldSignIns + 2, "a share's backup in use held off the next check");
        share.OnlineOnly = latest;
        var downloads = share.Downloads;
        Check(await service.CheckNowAsync() == "online_only" && share.Downloads == downloads, "a share's backup kept online only was downloaded, or not said as online only");
        share.OnlineOnly = null;
        // The SMB listing: a file a cloud service manages is a reparse point, and is listed whether it is online only or
        // downloaded, not dropped (the check would read an older backup in its place); a link and a folder are still
        // never listed.
        const uint cloudFile = 0x9000701A, symbolicLink = 0xA000000C;
        SMBLibrary.FileFullDirectoryInformation Entry(SMBLibrary.FileAttributes attributes, uint tag = 0) =>
            new() { FileName = latest, FileAttributes = attributes, EaSize = tag, EndOfFile = 10, LastWriteTime = DateTime.UtcNow };
        Check(SmbBackupDestination.Listed(Entry(SMBLibrary.FileAttributes.ReparsePoint | (SMBLibrary.FileAttributes)0x400000, cloudFile)) is { OnlineOnly: true }
            && SmbBackupDestination.Listed(Entry(SMBLibrary.FileAttributes.ReparsePoint, cloudFile)) is { OnlineOnly: false }
            && SmbBackupDestination.Listed(Entry(SMBLibrary.FileAttributes.Offline)) is { OnlineOnly: true } && SmbBackupDestination.Listed(Entry(SMBLibrary.FileAttributes.Archive)) is { OnlineOnly: false }
            && SmbBackupDestination.Listed(Entry(SMBLibrary.FileAttributes.ReparsePoint, symbolicLink)) is null && SmbBackupDestination.Listed(Entry(SMBLibrary.FileAttributes.Directory | SMBLibrary.FileAttributes.Offline)) is null,
            "the share's listing dropped a cloud service's file, or listed a link or a folder");

        // The saved sign-in refused: the backup fails and backups pause, never signing in again by themselves; Test
        // with the share's password back resumes them.
        share.Password = "changed";
        Check(await service.BackUpNowAsync() is { Succeeded: false, Failure: "auth" } && (await service.RunAsync()).Refusal == "auth", "a refused sign-in didn't pause backups");
        var signIns = share.SignIns;
        Check(await service.CheckNowAsync() is not "ok" && share.SignIns == signIns, "a paused share was signed in to again");
        share.Password = "share secret";
        clock.Now += TimeSpan.FromSeconds(31);
        Check(await service.TestDestinationAsync(default) == "ok" && (await service.BackUpNowAsync()).Succeeded && service.Status().Kept == 2, "Test didn't resume the share's backups");

        // A saved share that only ever let the server in as a guest: said as that, and paused like a refused password.
        clock.Now += TimeSpan.FromSeconds(1);
        share.Unproven = true;
        Check(await service.BackUpNowAsync() is { Succeeded: false, Failure: "unproven" } && (await service.RunAsync()).Refusal == "unproven" && service.Status() is { Failure: "unproven", Next: null }
            && ServerBackupStanding.Failure("unproven").Contains("account set up on the file server", StringComparison.Ordinal), "a guest share didn't pause backups, or didn't say why");
        signIns = share.SignIns;
        Check(await service.CheckNowAsync() == "unavailable" && service.Status().Failure == "unproven" && share.SignIns == signIns, "a paused guest share was signed in to again");
        share.Unproven = false;
        clock.Now += TimeSpan.FromSeconds(31);
        Check(await service.TestDestinationAsync(default) == "ok" && service.Status().Failure is null, "Test didn't resume a share that now has the account");

        // A share that stops answering: the backup fails and the next one within 30 seconds is not tried against it.
        share.Answering = false;
        Check(await service.BackUpNowAsync() is { Succeeded: false, Failure: "unavailable" });
        share.Answering = true;
        signIns = share.SignIns;
        Check(await service.BackUpNowAsync() is { Succeeded: false } && share.SignIns == signIns, "a share that didn't answer was tried again at once");
        clock.Now += TimeSpan.FromSeconds(31);
        Check((await service.BackUpNowAsync()).Succeeded, "the share's hold didn't end");

        // A Restore list begun on the share and refused after a local folder was chosen meanwhile: the refusal was the
        // old location's, so the folder's backups are not paused by it.
        var local = Directory.CreateDirectory(Path.Combine(root, "share-location-local")).FullName;
        share.Password = "changed";
        share.OnOpen = () => { share.OnOpen = null; Check(service.ChooseFolder(local) == "chosen", "the folder wasn't chosen while the list ran"); };
        Check(await Throws(() => service.ListRestoreAsync(default)), "the refused list didn't fail");
        Check(service.Folder == local && (await service.RunAsync()).Started && await service.IdleAsync(TimeSpan.FromSeconds(4)) && service.Settings.LastFailure is null,
            "a share's refusal paused the folder chosen after it");
        Console.WriteLine("PASS A share's backup is published, counted, read back and copied out for a restore; a refused sign-in pauses backups until Test, and one that stops answering holds the next try");
    }

    // The server's own disk, not the share, stops a copy: refused before the first byte or part way as others fill the
    // disk, nothing left behind, said as what it is, and the share is used again at once.
    private static async Task OwnDiskAsync(string root)
    {
        const long spare = 256L << 20;
        const int size = 20 << 20;
        var made = await MakeServerAsync(root, "share-own-disk");
        var share = new MemoryShare();
        long? room = long.MaxValue;
        var service = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", _ => { }, new ManualClock(DateTimeOffset.UtcNow))
        {
            FileServer = share,
            FreeSpace = _ => room - Interlocked.Read(ref share.Copied),
        };
        await service.SetPasswordAsync(Password);
        Check(await service.ChooseSmbAsync("nas", "backups", "", "me", "", "share secret", default) == "chosen" && (await service.BackUpNowAsync()).Succeeded);
        var latest = share.Files.Keys.Single();
        const string large = "large" + BackupFile.Extension;
        share.Files[large] = new byte[size];
        async Task<string> Copied(string name)
        {
            try { service.DiscardPrepared(Path.GetFileName(await service.PrepareRestoreAsync(name, default))); return "ok"; }
            catch (BackupDestinationException e) { return e.Code; }
        }
        bool Clean() => Directory.GetFiles(Path.Combine(made.Paths.Restore, "downloads")).Length == 0 && Directory.GetDirectories(made.Paths.Backup, "transfer-*").Length == 0;

        foreach (var (left, code) in new[] { (spare, "local_space"), ((long?)null, "local_disk") })
        {
            room = left;
            share.Copied = 0;
            var (signIns, downloads) = (share.SignIns, share.Downloads);
            Check(await Copied(latest) == code && await service.CheckNowAsync() == code && await service.CheckNowAsync() == code && Clean(), $"a copy without room wasn't refused as {code}");
            Check(share.Downloads == downloads && share.SignIns == signIns + 3, $"a refusal as {code} asked for the file, or held off the share");
            Check(service.Status() is { Check: var check, CheckedAt: { } at } && check == code && service.Settings.NextVerifyDue(at) == at + BackupSettings.VerifyRetry
                && MessageLink.Server.Network.ServerPage.CheckWords(code) == "The latest backup wasn't checked. " + ServerBackupStanding.Failure(code), $"{code} wasn't kept and said as itself");
        }
        Check(ServerBackupStanding.Failure("local_disk") is var words && !words.Contains("full", StringComparison.Ordinal) && words != ServerBackupStanding.Failure("other"), "unknown room is said as a full disk");
        room = long.MaxValue;
        share.Copied = 0;
        Check(await service.CheckNowAsync() == "ok" && await Copied(large) == "ok", "the check or a restore stayed refused once there was room");

        // Something else fills the disk while the copy runs.
        share.Copied = 0;
        room = spare + size;
        share.OnCopied = () => { if (share.Copied > size / 2) room = spare; };
        Check(await Copied(large) == "local_space" && share.Copied < size && Clean(), "a copy went on after the disk filled up");
        share.OnCopied = null;

        // Two at once, each of which fits alone: both are past the first look before either has written anything.
        share.Copied = 0;
        room = spare + size * 3 / 2;
        using (var both = new Barrier(2))
        {
            share.OnDownload = () => both.SignalAndWait(TimeSpan.FromSeconds(4));
            var outcomes = await Task.WhenAll(Copied(large), Copied(large));
            Check(outcomes.Contains("local_space") && share.Copied <= size * 3 / 2 + (2 << 20) && Clean(), "two copies together used the room kept free: " + string.Join(", ", outcomes));
        }
        Console.WriteLine("PASS A copy from a share stops before the server's own disk runs low, alone or beside another, is said as that disk's and never holds off the share");
    }

    // The server's own disk can't make the file or the folder a copy or a new backup is written to: said as that disk's
    // wherever it happens, and the share, which answered, is used again at once.
    private static async Task OwnDiskUnwritableAsync(string root)
    {
        var made = await MakeServerAsync(root, "share-own-disk-unwritable");
        var share = new MemoryShare();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var service = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", _ => { }, clock) { FileServer = share, FreeSpace = _ => long.MaxValue };
        await service.SetPasswordAsync(Password);
        Check(await service.ChooseSmbAsync("nas", "backups", "", "me", "", "share secret", default) == "chosen" && (await service.BackUpNowAsync()).Succeeded);

        // The check's file.
        share.OnOpen = () => { foreach (var folder in Directory.GetDirectories(made.Paths.Backup, "transfer-*")) Directory.Delete(folder); };
        var signIns = share.SignIns;
        Check(await service.CheckNowAsync() == "local_disk" && service.Status().Check == "local_disk", "a check whose file couldn't be made wasn't said as the server's disk");
        share.OnOpen = null;
        Check(await service.CheckNowAsync() == "ok" && share.SignIns == signIns + 2, "a check whose file couldn't be made held off the share");

        // A restore's file.
        var downloads = Path.Combine(made.Paths.Restore, "downloads");
        if (Directory.Exists(downloads)) Directory.Delete(downloads);
        Directory.CreateDirectory(made.Paths.Restore);
        File.WriteAllText(downloads, "in the way");
        string? code = null;
        try { await service.PrepareRestoreAsync(share.Files.Keys.Single(), default); }
        catch (IOException e) { code = (e as BackupDestinationException)?.Code; }
        File.Delete(downloads);
        Check(code == "local_disk", "a restore whose file couldn't be made wasn't said as the server's disk");

        // A new backup's folder.
        var aside = made.Paths.Backup + "-aside";
        share.OnOpen = () => { share.OnOpen = null; Directory.Move(made.Paths.Backup, aside); File.WriteAllText(made.Paths.Backup, "in the way"); };
        signIns = share.SignIns;
        var failed = await service.BackUpNowAsync();
        File.Delete(made.Paths.Backup);
        Directory.Move(aside, made.Paths.Backup);
        Check(failed is { Succeeded: false, Failure: "local_disk" }, "a backup without its folder wasn't said as the server's disk: " + failed.Failure);
        Check((await service.BackUpNowAsync()).Succeeded && share.SignIns == signIns + 3, "a backup the server's disk stopped held off the share");

        // The check's folder, and an archive that fills the disk, at the location itself.
        var blocked = Path.Combine(root, "scratch-in-the-way");
        File.WriteAllText(blocked, "in the way");
        ShareBackupLocation At(string scratch) => new(new BackupDestination("smb", Password: "share secret"), () => share, new FileServerSignIns(clock), scratch, _ => long.MaxValue, clock, () => null, (_, _) => { });
        Check(At(blocked).Check(service.Settings, Password, default).Outcome == BackupCheckOutcome.LocalDisk, "a check whose folder couldn't be made wasn't said as the server's disk");
        string? Written(Exception failure)
        {
            try { At(made.Paths.Backup).Write("ab12", clock.Now, _ => throw BackupFailedException.From(failure, "write"), (_, _) => [], null, default); return null; }
            catch (BackupDestinationException e) { return e.Code; }
            catch (BackupFailedException e) { return e.Reason; }
        }
        // Windows' and Linux's words for a full disk, and Linux's for a used up quota.
        foreach (var full in new[] { unchecked((int)0x80070070), unchecked((int)0x80070027), 28, 122 })
            Check(Written(new IOException("full", full)) == "local_space", $"a full disk ({full:x}) wasn't said as one");
        Check(Written(new UnauthorizedAccessException()) == "local_disk" && Written(new InvalidOperationException()) == "write", "a disk that can't be written wasn't said as one");
        Console.WriteLine("PASS The server's own disk failing to make a copy's or a backup's file or folder is said as that disk's, full or not, and never holds off the share");
    }

    // Thousands of leftovers or old backups on a slow share: removing them has one time limit each, what is left waits
    // for the next backup, and the backup itself is unharmed. A leftover the share refuses to remove is passed over.
    private static async Task ShareLeftoversAsync(string root)
    {
        var made = await MakeServerAsync(root, "share-leftovers");
        var share = new MemoryShare();
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var service = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", _ => { }, clock) { FileServer = share };
        await service.SetPasswordAsync(Password);
        Check(await service.ChooseSmbAsync("nas", "backups", "", "me", "", "share secret", default) == "chosen" && (await service.BackUpNowAsync()).Succeeded);
        var install = service.Settings.Install!;
        string Old(int minute) => BackupFolder.FileName(new DateTime(2026, 1, 1).AddMinutes(minute), install, 1);
        int Leftovers() => share.Files.Keys.Count(name => name.EndsWith(".tmp", StringComparison.Ordinal));
        for (var i = 0; i < 40; i++)
        {
            share.Files[BackupFolder.TemporaryPath(Old(i))] = [];
            share.Files[Old(i)] = [];
        }
        share.Undeletable = share.Files.Keys.First(name => name.EndsWith(".tmp", StringComparison.Ordinal));
        share.OnDelete = () => clock.Now += TimeSpan.FromSeconds(15);
        var began = clock.Now;
        Check(await service.BackUpNowAsync() is { Succeeded: true }, "leftovers failed the backup");
        var kept = service.Status().Kept;
        Check(clock.Now - began <= TimeSpan.FromMinutes(5) && Leftovers() is > 25 and < 40 && kept is > 25 and < 42, $"removing leftovers took {clock.Now - began}");
        // The share answered throughout, so the next backup goes to it at once and takes up the rest.
        var left = Leftovers();
        Check((await service.BackUpNowAsync()).Succeeded && Leftovers() < left && service.Status().Kept < kept, "the next backup didn't go on with what was left");
        share.OnDelete = null;
        Check((await service.BackUpNowAsync()).Succeeded && Leftovers() == 1 && share.Files.ContainsKey(share.Undeletable) && service.Status().Kept <= BackupFolder.Keep + 1, "what was left wasn't removed in the end");
        Console.WriteLine("PASS Sweeping and pruning a share each stop at one time limit without failing the backup, pass over a file it refuses, and go on at the next backup");
    }

    // Backups wait for a refused sign-in even when the server can't save its settings: nothing but a new sign-in, a new
    // location or a Test that works ends the wait, or the schedule would offer the refused one again and again.
    private static async Task RefusedAndUnsavedAsync(string root)
    {
        var made = await MakeServerAsync(root, "share-refused-unsaved");
        var share = new MemoryShare();
        var clock = new ScheduleClock(DateTimeOffset.UtcNow);
        var service = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", _ => { }, clock) { FileServer = share, FirstCheck = TimeSpan.Zero };
        await service.SetPasswordAsync(Password);
        Check(await service.ChooseSmbAsync("nas", "backups", "", "me", "", "share secret", default) == "chosen" && (await service.BackUpNowAsync()).Succeeded);
        async Task Unsaved(Func<Task> work)
        {
            var saved = File.ReadAllBytes(made.Paths.BackupSettings);
            File.Delete(made.Paths.BackupSettings);
            Directory.CreateDirectory(made.Paths.BackupSettings);
            try { await work(); }
            finally { Directory.Delete(made.Paths.BackupSettings); File.WriteAllBytes(made.Paths.BackupSettings, saved); }
        }
        // A minute on each side, past the hold a refused sign-in leaves.
        async Task Refuse(string password)
        {
            clock.Now += TimeSpan.FromMinutes(1);
            share.Password = password;
            Check(await service.BackUpNowAsync() is { Succeeded: false, Failure: "auth" }, "the sign-in wasn't refused");
            clock.Now += TimeSpan.FromMinutes(1);
        }

        // The share's new password, then another location: the old refusal is over, saved or not.
        await Refuse("second secret");
        await Unsaved(async () => Check(await service.ChooseSmbAsync("nas", "backups", "", "me", "", "second secret", default) == "chosen_settings"
            && service.Status() is { Failure: "settings", Next: not null }, "the share's new password didn't end the wait"));
        Check((await service.BackUpNowAsync()).Succeeded && !service.Unsaved, "the share's new password didn't resume backups");
        await Refuse("third secret");
        await Unsaved(async () => Check(await service.ChooseSmbAsync("nas", "elsewhere", "", "me", "", "third secret", default) == "chosen_settings"
            && service.Status() is { Failure: "settings", Next: not null }, "another location didn't end the wait"));
        Check((await service.BackUpNowAsync()).Succeeded, "another location didn't resume backups");

        // Refused during a backup that can't save it either.
        clock.Now += TimeSpan.FromMinutes(1);
        share.Password = "fourth secret";
        await Unsaved(async () => Check(await service.BackUpNowAsync() is { Failure: "auth" } && service.Status() is { Failure: "auth", Next: null } && service.Unsaved, "a refusal that couldn't be saved didn't pause backups"));
        clock.Now += TimeSpan.FromMinutes(1);
        Check(await service.ChooseSmbAsync("nas", "elsewhere", "", "me", "", "fourth secret", default) == "chosen" && (await service.BackUpNowAsync()).Succeeded);

        // Refused and saved, then a check and a new backup password that can't be. Last, as the schedule's end is the
        // service's.
        await Refuse("fifth secret");
        await Unsaved(async () =>
        {
            var signIns = share.SignIns;
            Check(await service.CheckNowAsync() == "unsaved" && service.Unsaved, "a check that couldn't be saved didn't say so");
            Check(service.Status() is { Failure: "auth", Next: null }, "a check that couldn't be saved ended the wait for a refused sign-in");
            await service.SetPasswordAsync(Password + " two");
            Check(service.Status() is { Failure: "auth", Next: null } && service.Unsaved, "a backup password that couldn't be saved ended the wait for the share's sign-in");
            using var stop = new CancellationTokenSource();
            var loop = service.RunScheduleAsync(stop.Token);
            for (var hour = 0; hour < 30; hour++)
            {
                var timer = await Within(clock.PollAsync());
                clock.Now += TimeSpan.FromHours(1);
                timer.Fire();
            }
            await Within(clock.PollAsync());
            stop.Cancel();
            await loop;
            Check(share.SignIns == signIns, $"the schedule offered the refused sign-in {share.SignIns - signIns} times");
        });
        Console.WriteLine("PASS A refused sign-in keeps backups waiting when the server can't save its settings, which is said too, until the share gets a new sign-in or another location is chosen");
    }

    // One share's folder in memory, signed in with one password.
    private sealed class MemoryShare : IFileServer
    {
        public readonly Dictionary<string, byte[]> Files = new(StringComparer.OrdinalIgnoreCase);
        public string Password = "share secret";
        public bool Answering = true, Unproven;
        public int SignIns, Downloads;
        // Bytes copied out, in pieces as a real share gives them.
        public long Copied;
        public Action? OnDownload, OnCopied, OnDelete;
        // A file another program holds open (the share answers with a sharing violation), and one its host keeps online
        // only.
        public string? Held, OnlineOnly, Undeletable;
        public Action? OnOpen;

        public ShareListing Browse(BackupDestination signIn, CancellationToken token) => new("ok", []);
        public string MakeFolder(BackupDestination place, string name, CancellationToken token) => "made";

        public IShareSession Open(BackupDestination share, CancellationToken token)
        {
            SignIns++;
            OnOpen?.Invoke();
            if (!Answering) throw new BackupDestinationException("unavailable");
            if (Unproven) throw new BackupDestinationException("unproven");
            if (share.Password != Password) throw new BackupDestinationException("auth");
            return new Session(this);
        }

        private sealed class Session(MemoryShare share) : IShareSession
        {
            public IReadOnlyList<BackupListing> List() => [.. share.Files.Select(file => new BackupListing(file.Key, file.Value.Length, DateTimeOffset.UtcNow - (file.Key.EndsWith(".tmp", StringComparison.Ordinal) ? TimeSpan.FromDays(1) : TimeSpan.Zero), file.Key == share.OnlineOnly))];
            public void Download(BackupListing file, Stream output)
            {
                Interlocked.Increment(ref share.Downloads);
                share.OnDownload?.Invoke();
                if (file.Name == share.Held) throw SmbBackupDestination.Refusal(SMBLibrary.NTStatus.STATUS_SHARING_VIOLATION);
                foreach (var piece in (share.Files.TryGetValue(file.Name, out var bytes) ? bytes : throw new BackupDestinationException("missing", true)).Chunk(1 << 16))
                {
                    output.Write(piece);
                    Interlocked.Add(ref share.Copied, piece.Length);
                    share.OnCopied?.Invoke();
                }
            }
            public void Publish(string local, string name) => share.Files.Add(name, File.ReadAllBytes(local));
            public void Delete(string name)
            {
                share.OnDelete?.Invoke();
                if (name == share.Undeletable) throw SmbBackupDestination.Refusal(SMBLibrary.NTStatus.STATUS_SHARING_VIOLATION);
                share.Files.Remove(name);
            }
            public void Probe() { }
            public void Dispose() { }
        }
    }

    // Explicit opt-in: real SMB3 against tools/smb-fixture.sh on loopback, never a real file server's address or share.
    public static async Task<int> RunSmbFixtureAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "message-link-smb-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var destination = new BackupDestination("smb", Server: "127.0.0.1", Share: "fixture", Subfolder: "backups", User: "nobody", Domain: "", Password: "fixture-only");
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var token = limit.Token;
        var madeNames = new List<string>();
        try
        {
            await DestinationChecksAsync(root);
            using (var smb = new SmbBackupDestination(destination, token, 14459)) smb.Probe();
            Console.WriteLine("PASS SMB3 fixture authenticated, listed, wrote, flushed, read, renamed and deleted a probe");
            var shares = SmbBackupDestination.Browse(destination with { Share = "", Subfolder = "" }, token, 14459).Names;
            Check(shares.Contains("fixture") && shares.Contains("readonly") && !shares.Any(share => share.EndsWith('$')), "shares: " + string.Join(", ", shares));
            Check(SmbBackupDestination.Browse(destination with { Subfolder = "" }, token, 14459).Names.Contains("backups"));
            // New folder on a share: made once, then said to be there; a name with a separator never reaches the share;
            // a read-only share refuses. The fixture is disposable, so the folder is left in it.
            var newFolder = "new-" + Guid.NewGuid().ToString("N")[..8];
            Check(SmbBackupDestination.MakeFolder(destination, newFolder, token, 14459) == "made" && SmbBackupDestination.MakeFolder(destination, newFolder, token, 14459) == "exists");
            Check(SmbBackupDestination.Browse(destination, token, 14459).Names.Contains(newFolder) && SmbBackupDestination.Browse(destination with { Subfolder = "backups\\" + newFolder }, token, 14459) is { Names.Count: 0 });
            try { SmbBackupDestination.MakeFolder(destination, "a\\b", token, 14459); throw new Exception("SMB fixture made a folder by a path"); }
            catch (BackupDestinationException e) { Check(e.Code == "name"); }
            try { SmbBackupDestination.MakeFolder(destination with { Share = "readonly", Subfolder = "" }, newFolder, token, 14459); throw new Exception("SMB fixture made a folder on a read-only share"); }
            catch (BackupDestinationException e) { Check(e.Code == "denied", "read-only share: " + e.Code); }
            // A file with the name is said, not taken for a folder; browsing it as one is a folder that isn't there,
            // not a server that didn't answer.
            var plainFile = "plain-" + newFolder;
            File.WriteAllBytes(Path.Combine(root, "file-sentinel"), [1]);
            using (var smb = new SmbBackupDestination(destination, token, 14459)) smb.Publish(Path.Combine(root, "file-sentinel"), plainFile);
            madeNames.Add(plainFile);
            Check(SmbBackupDestination.MakeFolder(destination, plainFile, token, 14459) == "file", "a new folder over a file");
            try { SmbBackupDestination.Browse(destination with { Subfolder = "backups\\" + plainFile }, token, 14459); throw new Exception("SMB fixture listed a file as a folder"); }
            catch (BackupDestinationException e) { Check(e.Code == "missing", "a file browsed as a folder: " + e.Code); }
            Console.WriteLine("PASS SMB fixture makes a new folder once, by a plain name only, not over a file, and not on a read-only share");
            try { SmbBackupDestination.Browse(destination with { Share = "", Subfolder = "", Password = "wrong-fixture-password" }, token, 14459); throw new Exception("SMB fixture listed shares with a wrong password"); }
            catch (BackupDestinationException e) { Check(e.Code == "auth"); }
            try { SmbBackupDestination.Browse(destination with { Subfolder = "absent" }, token, 14459); throw new Exception("SMB fixture listed an absent folder"); }
            catch (BackupDestinationException e) { Check(e.Code == "missing"); }
            Console.WriteLine("PASS SMB fixture lists its shares and a share's folders, and refuses a wrong password and an absent folder");
            foreach (var (bad, reason) in new[] { (destination with { Password = "wrong-fixture-password" }, "auth"),
                (destination with { Share = "absent" }, "share"), (destination with { Subfolder = "absent" }, "missing") })
            {
                try { using var unused = new SmbBackupDestination(bad, token, 14459); throw new Exception("SMB fixture accepted an invalid destination"); }
                catch (BackupDestinationException e) { Check(e.Code == reason); }
            }
            using (var denied = new SmbBackupDestination(destination with { Share = "readonly", Subfolder = "" }, token, 14459))
            {
                try { denied.Probe(); throw new Exception("SMB fixture wrote a read-only share"); }
                catch (BackupDestinationException e) { Check(e.Code == "denied"); }
            }
            Console.WriteLine("PASS SMB fixture rejects bad authentication, absent share/folder and read-only permissions");
            var made = await MakeServerAsync(root, "source");
            var lines = new List<string>();
            var service = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", lines.Add) { FileServer = new SmbFileServer(14459) };
            Check(await service.ChooseSmbAsync("127.0.0.1", "fixture", "backups", "nobody", "", "fixture-only", token) == "chosen");
            var sealedConfig = File.ReadAllBytes(Path.Combine(made.Paths.Backup, "destination.protected"));
            Check(!Encoding.UTF8.GetString(sealedConfig).Contains("fixture-only", StringComparison.Ordinal));
            await service.SetPasswordAsync(Password);
            Check((await service.BackUpNowAsync()).Succeeded);
            var name = service.Settings.LastName!;
            madeNames.Add(name);
            Check(await service.CheckNowAsync() == "ok");
            // Backups found here: the share's browser counts the backup just written, and dates it.
            var found = SmbBackupDestination.Browse(destination, token, 14459).Backups;
            Check(found is { Count: >= 1, Newest: not null }, "backups found on the share: " + found?.Count);
            var lastGood = service.Settings.LastSuccess;
            Check(await service.ChooseSmbAsync("127.0.0.1", "fixture", "backups", "nobody", "", "fixture-only", token) == "chosen" &&
                service.Settings.LastSuccess == lastGood && service.Settings.LastName == name, "refreshing SMB credentials erased backup history");
            var restarted = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", lines.Add) { FileServer = new SmbFileServer(14459) };
            Check((restarted.SavedShare is not null) && restarted.Status().LastGood == service.Status().LastGood && await restarted.CheckNowAsync() == "ok");
            Check(!lines.Any(l => l.Contains("fixture-only", StringComparison.Ordinal) || l.Contains("nobody", StringComparison.Ordinal)));
            Console.WriteLine("PASS Encrypted SMB backup reads back after restart and credentials remain protected and absent from logs");

            var target = NewServer(root, "restore", out var protector);
            var restore = new ServerBackupService(target, protector, null, null, "9.9.9", _ => { }) { FileServer = new SmbFileServer(14459) };
            Check(await restore.ChooseSmbAsync("127.0.0.1", "fixture", "backups", "nobody", "", "fixture-only", token) == "chosen");
            var prepared = await restore.PrepareRestoreAsync(name, token);
            Check(ServerRestore.Preview(prepared, Password, token) is { Messages: 2, MessengerPages: 3 });
            await restore.StageRestoreAsync(new(1, name, Password, [], DateTimeOffset.UtcNow, Path.GetFileName(prepared)));
            var outcome = Opened(await ServerRestore.StartAsync(target, protector, null, () => false, _ => { }, cancellationToken: token));
            Check(outcome is { Outcome: RestoreOutcomes.Restored, Messages: 2, MessengerPages: 3, Devices: 2, Held: 3 });
            // Also run the existing exhaustive per-store integrity checks over the ciphertext fetched from SMB.
            File.Copy(prepared, Path.Combine(made.Folder, name));
            await RoundTripAsync(root, made, new(name, service));
            Console.WriteLine("PASS SMB download restores into scratch with new keys, full history/identity integrity and scheduled sends held");

            using (var smb = new SmbBackupDestination(destination, token, 14459))
            {
                var local = Path.Combine(root, "sentinel");
                File.WriteAllBytes(local, [1, 2, 3]);
                var other = BackupFolder.FileName(DateTime.Now.AddDays(-30), "zzzz");
                var ordinary = "fixture-" + Guid.NewGuid().ToString("N") + ".txt";
                foreach (var file in new[] { other, ordinary }) { smb.Publish(local, file); madeNames.Add(file); }
                for (var i = 0; i < 6; i++)
                {
                    var old = BackupFolder.FileName(DateTime.Now.AddDays(-20 + i), service.Settings.Install!);
                    smb.Publish(local, old); madeNames.Add(old);
                }
                Check((await service.BackUpNowAsync()).Succeeded);
                madeNames.Add(service.Settings.LastName!);
                var names = smb.List().Select(f => f.Name).ToHashSet();
                Check(names.Contains(other) && names.Contains(ordinary) && names.Count(f => BackupFolder.IsOwnBackupName(f, service.Settings.Install!)) == BackupFolder.Keep);
            }
            Console.WriteLine("PASS SMB retention keeps five owned backups and preserves other installs and unrelated files");

            // Test: the share in use passes a new choice's check with its saved sign-in.
            Check(await restarted.TestDestinationAsync(token) == "ok", "the share in use failed its test");
            Check(await restarted.ChooseSmbAsync("127.0.0.1", "fixture", "backups", "nobody", "", "wrong-fixture-password", token) == "auth");
            Check(await restarted.ChooseSmbAsync("127.0.0.1", "fixture", "backups", "nobody", "", "fixture-only", token) == "wait");
            Check((restarted.SavedShare is not null) && await restarted.CheckNowAsync() == "ok", "failed choice damaged previous credentials");
            Console.WriteLine("PASS Failed share sign-in preserves the working destination and subsequent attempts are paced");
            var savedPath = Path.Combine(made.Paths.Backup, "destination.protected");
            var credentials = JsonSerializer.Deserialize<BackupDestination>(await made.Protector.UnprotectAsync(File.ReadAllBytes(savedPath)))!;
            await File.WriteAllBytesAsync(savedPath, await made.Protector.ProtectAsync(JsonSerializer.SerializeToUtf8Bytes(credentials with { Password = "wrong-fixture-password" })));
            var blocked = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", _ => { }) { FileServer = new SmbFileServer(14459) };
            // Test with the refused saved sign-in says so and pauses backups as a refused backup would; the next Test
            // within 30 seconds waits.
            Check(await blocked.TestDestinationAsync(token) == "auth" && blocked.Status().Failure == "auth" && await blocked.TestDestinationAsync(token) == "wait", "a refused share's test");
            Check(await blocked.CheckNowAsync() == "unavailable" && !blocked.Settings.UnreadableIsLatest && blocked.Status().Failure == "auth" && blocked.Status().Next is null);
            var blockedAgain = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", _ => { }) { FileServer = new SmbFileServer(14459) };
            Check(await blockedAgain.RunAsync() is { Started: false, Refusal: "auth" } && await blockedAgain.BackUpNowAsync() is { Succeeded: false, Failure: "auth" });
            var beforeCorrection = blockedAgain.Settings.LastSuccess;
            Check(await blockedAgain.ChooseSmbAsync("127.0.0.1", "fixture", "backups", "nobody", "", "fixture-only", token) == "chosen" &&
                blockedAgain.Settings.LastSuccess == beforeCorrection && blockedAgain.Settings.LastFailure is null && await blockedAgain.CheckNowAsync() == "ok");
            Console.WriteLine("PASS An authentication refusal pauses backups across restart; correcting the same share preserves history and resumes access");
            await SmbScheduleAsync(made, service, madeNames);
            await MultipleAccountSmbAsync(root, destination, madeNames, token);
            await InterruptedSmbAsync(destination, root, token);
            Console.WriteLine("SMB FIXTURE PASSED (real Samba, synthetic data only)");
            return 0;
        }
        catch (Exception failure) { Console.WriteLine("SMB FIXTURE FAILED type=" + failure.GetType().Name + " at=" + failure.StackTrace); return 1; }
        finally
        {
            try
            {
                using var smb = new SmbBackupDestination(destination, CancellationToken.None, 14459);
                foreach (var name in madeNames.Distinct()) try { smb.Delete(name); } catch (IOException) { }
            }
            catch (IOException) { }
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            // A scratch root created by this test, with no junctions.
            if (!Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories).Any(p => (File.GetAttributes(p) & FileAttributes.ReparsePoint) != 0))
                Directory.Delete(root, true);
            await HarnessIsolation.RemoveAsync();
        }
    }

    private static async Task SmbScheduleAsync(Made made, ServerBackupService service, List<string> names)
    {
        var now = DateTimeOffset.UtcNow.AddHours(25);
        var scheduled = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", _ => { }, new ManualClock(now) { Timers = ClockTimers.Real })
        { FileServer = new SmbFileServer(14459), FirstCheck = TimeSpan.Zero, Poll = TimeSpan.FromMilliseconds(20) };
        using (var stop = new CancellationTokenSource())
        {
            var loop = scheduled.RunScheduleAsync(stop.Token);
            await Until(() => scheduled.Settings.LastSuccess == now, "the scheduled backup succeeding");
            stop.Cancel(); await loop;
        }
        Check(scheduled.Settings.LastSuccess == now && scheduled.Settings.NextDue(now, true) == now.AddHours(24));
        names.Add(scheduled.Settings.LastName!);
        var failures = new List<string>();
        now = now.AddHours(25);
        var unavailable = new ServerBackupService(made.Paths, made.Protector, null, new Messenger(), "9.9.9", failures.Add, new ManualClock(now) { Timers = ClockTimers.Real })
        { FileServer = new SmbFileServer(1), FirstCheck = TimeSpan.Zero, Poll = TimeSpan.FromMilliseconds(20) };
        using (var stop = new CancellationTokenSource())
        {
            var loop = unavailable.RunScheduleAsync(stop.Token);
            await Until(() => unavailable.Settings.LastFailureAt == now, "the unavailable endpoint failing");
            // Fixed: a second failure that should not be recorded has no event to wait for, only time for it to happen.
            await Task.Delay(120);
            stop.Cancel(); await loop;
        }
        Check(unavailable.Settings.LastFailureAt == now && unavailable.Settings.LastSuccess == scheduled.Settings.LastSuccess &&
            unavailable.Settings.NextDue(now, true) == now.AddHours(1) && failures.Count(l => l.StartsWith("server backup failed", StringComparison.Ordinal)) == 1);
        Console.WriteLine("PASS SMB schedule writes when due, persists success, and an unavailable endpoint fails once then waits an hour");
    }

    private static async Task InterruptedSmbAsync(BackupDestination destination, string root, CancellationToken token)
    {
        using var proxy = new SmbDropProxy();
        using var smb = new SmbBackupDestination(destination, token, proxy.Port);
        var local = Path.Combine(root, "large-ciphertext");
        File.WriteAllBytes(local, RandomNumberGenerator.GetBytes(2 << 20));
        var name = BackupFolder.FileName(DateTime.Now, BackupFolder.NewInstallTag());
        proxy.DropAfterBytes = 100_000;
        Check(await Throws(() => Task.Run(() => smb.Publish(local, name))), "interrupted transfer reported success");
        using var inspect = new SmbBackupDestination(destination, token, 14459);
        var files = inspect.List();
        Check(!files.Any(f => f.Name == name), "interrupted upload published a finished file");
        foreach (var file in files.Where(f => f.Name.StartsWith(name + ".", StringComparison.Ordinal))) inspect.Delete(file.Name);
        Console.WriteLine("PASS A real SMB connection dropped mid-upload leaves no finished backup and reports failure");
    }
}

internal sealed class SmbDropProxy : IDisposable
{
    private readonly System.Net.Sockets.TcpListener listener = new(System.Net.IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Task pump;
    public int DropAfterBytes = int.MaxValue;
    public int Port => ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
    public SmbDropProxy()
    {
        listener.Start();
        pump = Task.Run(async () =>
        {
            try
            {
                using var source = await listener.AcceptTcpClientAsync(stop.Token);
                using var target = new System.Net.Sockets.TcpClient();
                await target.ConnectAsync("127.0.0.1", 14459, stop.Token);
                var reverse = target.GetStream().CopyToAsync(source.GetStream(), stop.Token);
                var buffer = new byte[16384];
                while (await source.GetStream().ReadAsync(buffer, stop.Token) is > 0 and var count)
                {
                    if (Interlocked.Add(ref DropAfterBytes, -count) <= 0) break;
                    await target.GetStream().WriteAsync(buffer.AsMemory(0, count), stop.Token);
                }
                source.Close(); target.Close();
                try { await reverse; } catch (IOException) { }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or System.Net.Sockets.SocketException) { }
        });
    }
    public void Dispose() { stop.Cancel(); listener.Stop(); pump.GetAwaiter().GetResult(); stop.Dispose(); }
}
