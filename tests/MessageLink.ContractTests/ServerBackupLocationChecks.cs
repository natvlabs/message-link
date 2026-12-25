using System.Runtime.InteropServices;
using System.Text.Json;
using MessageLink.Protocol;
using MessageLink.Server.Backup;

// A backup location just chosen, and one whose files a cloud service manages.
internal static partial class ServerBackupChecks
{
    // Two days without a good backup are counted at the location in use: one chosen today isn't said to have failed for
    // two days because the password is older, and one that never works is told in its turn.
    private static async Task NewLocationIsNotStaleAsync(string root)
    {
        var paths = NewServer(root, "new-location", out var protector);
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(root, "new-location", name)).FullName;
        // The password set three days ago, a backup that worked today.
        var clock = new ManualClock(DateTimeOffset.UtcNow.AddDays(-3));
        ServerBackupService Service() => new(paths, protector, Folder("first"), null, "9.9.9", _ => { }, clock);
        var service = Service();
        await service.SetPasswordAsync(Password);
        clock.Now += TimeSpan.FromDays(3);
        Check((await service.BackUpNowAsync()).Succeeded && !service.Status().Stale);
        var before = File.ReadAllBytes(paths.BackupSettings);
        Check(service.ChooseFolder(Folder("second")) == "chosen" && service.Status() is { Stale: false, LastGood: null }, "a location just chosen is said to have had no good backup for two days");
        Check(!Service().Status().Stale, "a start of the server forgot when the location was chosen");
        var after = File.ReadAllBytes(paths.BackupSettings);
        File.WriteAllBytes(paths.BackupSettings, before);
        Check(Service().Status() is { Stale: false, LastGood: null }, "a location whose choice reached only its own file is stale at once");
        File.WriteAllBytes(paths.BackupSettings, after);
        service = Service();
        clock.Now += TimeSpan.FromHours(47);
        Check(!service.Status().Stale);
        clock.Now += TimeSpan.FromHours(2);
        Check(service.Status().Stale, "a location without a good backup for two days is not said");

        // The phones were told of the location before, which never worked either; this one is told too, once.
        paths = NewServer(root, "new-location-told", out protector);
        Directory.CreateDirectory(paths.Backup);
        File.WriteAllText(Path.Combine(paths.Backup, "stale.told"), "none");
        await new ServerBackupService(paths, protector, null, null, "9.9.9", _ => { }, new ManualClock(DateTimeOffset.UtcNow.AddDays(-9))).SetPasswordAsync(Password);
        var settings = JsonSerializer.Deserialize<Dictionary<string, object?>>(File.ReadAllText(paths.BackupSettings))!;
        settings["DestinationChosenAt"] = DateTimeOffset.UtcNow.AddDays(-3);
        File.WriteAllText(paths.BackupSettings, JsonSerializer.Serialize(settings));
        var told = 0;
        service = new ServerBackupService(paths, protector, Path.Combine(root, "new-location-told", "not-mapped"), null, "9.9.9", _ => { })
            { FirstCheck = TimeSpan.Zero, Poll = TimeSpan.FromMilliseconds(50), StaleNotice = _ => Task.FromResult(Interlocked.Increment(ref told) > 0) };
        using var stop = new CancellationTokenSource();
        var schedule = service.RunScheduleAsync(stop.Token);
        await Until(() => Volatile.Read(ref told) != 0, "the second location's stale notice");
        // Fixed: a second notice that should not come has no event to wait for, only time for it to arrive.
        await Task.Delay(200);
        stop.Cancel();
        await schedule;
        Check(told == 1, "the second location's stale notice was told " + told + " times");
        Console.WriteLine("PASS A backup location just chosen has two days of its own to make a good backup, across a restart, and then is told once");
    }

    // OneDrive and other cloud services keep their files as reparse points, downloaded or not, as a link is one: Restore
    // lists them and the folder browser counts them, and neither takes a link.
    private static async Task CloudFilesAsync(string root)
    {
        var paths = NewServer(root, "cloud-files", out var protector);
        var folder = Directory.CreateDirectory(Path.Combine(root, "cloud-files", "backups")).FullName;
        string Backup(string name) { var file = Path.Combine(folder, name + ".msgbackup"); File.WriteAllText(file, "x"); return file; }
        Backup("plain");
        var expected = new List<string> { "plain.msgbackup" };
        if (OperatingSystem.IsWindows())
        {
            SetCloudLikeTag(Backup("downloaded"));
            File.SetAttributes(Backup("online"), FileAttributes.Offline);
            Check((File.GetAttributes(Path.Combine(folder, "downloaded.msgbackup")) & FileAttributes.ReparsePoint) != 0, "the invented cloud file is no reparse point");
            expected.AddRange(["downloaded.msgbackup", "online.msgbackup"]);
        }
        var target = Path.Combine(root, "cloud-files", "elsewhere.msgbackup");
        File.WriteAllText(target, "x");
        // Windows makes a link only for an administrator or in developer mode.
        var linked = true;
        try { File.CreateSymbolicLink(Path.Combine(folder, "link.msgbackup"), target); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { linked = false; }

        var service = new ServerBackupService(paths, protector, folder, null, "9.9.9", _ => { });
        var listed = await service.ListRestoreAsync(default);
        Check(listed.Select(file => file.Name).Order(StringComparer.Ordinal).SequenceEqual(expected.Order(StringComparer.Ordinal)), "Restore lists " + string.Join(", ", listed.Select(file => file.Name)));
        Check(listed.All(file => file.OnlineOnly == (file.Name == "online.msgbackup")), "a file kept online only is not marked, or another is");
        Check(service.BrowseFolders(folder, network: true).Backups?.Count == expected.Count, "the folder browser counts " + service.BrowseFolders(folder, network: true).Backups?.Count);
        Console.WriteLine("PASS Backups a cloud service manages are listed for Restore and counted in the folder browser" + (linked ? ", and a link is not" : " (no link could be made here to leave out)"));
    }

    // Marks a file as a cloud service's filter does, with a tag of nobody's that, like theirs, names no other file.
    private static void SetCloudLikeTag(string path)
    {
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Write);
        // REPARSE_GUID_DATA_BUFFER with no data: the tag, two lengths of zero, then the tag's owner.
        byte[] buffer = [.. BitConverter.GetBytes(0x00004D4Cu), 0, 0, 0, 0, .. Guid.NewGuid().ToByteArray()];
        const uint setReparsePoint = 0x000900A4;
        if (!DeviceIoControl(file, setReparsePoint, buffer, buffer.Length, 0, 0, out _, 0)) throw new System.ComponentModel.Win32Exception();
    }

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeHandle file, uint code, byte[] input, int inputLength, nint output, int outputLength, out int returned, nint overlapped);
}
