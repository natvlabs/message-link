using System.IO.Compression;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.Backup;
using MessageLink.Protocol;
using MessageLink.Server.Backup;
using MessageLink.Storage;

// Saved photos as large as the store keeps them, through a backup, its check and a restore. Invented pictures only.
internal static partial class ServerBackupChecks
{
    private const int Mebibyte = 1 << 20;
    // What a server up to 0.1.538 reads of one page.
    private const long EarlierMaxPage = 32L * Mebibyte;
    // How it reads and writes a page.
    private static readonly JsonSerializerOptions EarlierJson = new(JsonSerializerDefaults.Web);

    // Bytes that differ from one photo to the next and compress at once.
    private static byte[] Photo(int bytes, byte seed)
    {
        var photo = new byte[bytes];
        for (var i = 0; i < photo.Length; i += 997) photo[i] = (byte)(i / 997 + seed);
        photo[^1] = seed;
        return photo;
    }

    private static async Task<(ServerBackupPaths Paths, FileKeyStateProtector Protector, string Folder)> PhotoServerAsync(string root, string name, params byte[][] photos)
    {
        var paths = NewServer(root, name, out var protector);
        var store = new SavedPhotoStore(paths.Photos, protector);
        for (var i = 0; i < photos.Length; i++)
            Check((await store.KeepAsync($"ref-{i}", $"photo-{i}", "messenger:chat-1", photos[i])).Kept, $"photo {i} was not kept");
        return (paths, protector, Directory.CreateDirectory(Path.Combine(root, name, "backups")).FullName);
    }

    private static async Task RestoredPhotosAsync(string root, string name, string folder, string file, byte[][] photos)
    {
        var (paths, protector, outcome, _) = await RestoreOntoAsync(root, name, folder, file, Password);
        Check(outcome?.Outcome == RestoreOutcomes.Restored, "the restore ended " + outcome?.Outcome);
        var store = new SavedPhotoStore(paths.Photos, protector);
        for (var i = 0; i < photos.Length; i++)
            Check((await store.ReadAsync($"photo-{i}"))?.AsSpan().SequenceEqual(photos[i]) == true, $"photo {i} did not come back whole");
    }

    // Each page of saved photos in a backup, as text and as a server up to 0.1.538 reads one.
    private static List<(byte[] Text, List<BackupPhoto> Rows)> PhotoPages(string file)
    {
        using var stream = File.OpenRead(file);
        using var reader = BackupFile.Open(stream, Password);
        using var zip = new ZipArchive(reader, ZipArchiveMode.Read);
        var pages = new List<(byte[], List<BackupPhoto>)>();
        foreach (var entry in zip.Entries.Where(entry => entry.FullName.StartsWith(ServerBackupArchive.Parts.Photos + "/", StringComparison.Ordinal)))
        {
            var text = new byte[entry.Length];
            using var page = entry.Open();
            page.ReadExactly(text);
            pages.Add((text, JsonSerializer.Deserialize<List<BackupPhoto>>(text, EarlierJson)!));
        }
        return pages;
    }

    // A backup's photos put in the pages a server up to 0.1.538 wrote: a page ended only after the row that took it past
    // PageBytes, however large. How long the longest is.
    private static long AsEarlierWritten(string source, string target)
    {
        var pages = new List<byte[]>();
        var rows = new List<BackupPhoto>();
        void Flush()
        {
            if (rows.Count > 0) pages.Add(JsonSerializer.SerializeToUtf8Bytes(rows, EarlierJson));
            rows.Clear();
        }
        foreach (var photo in PhotoPages(source).SelectMany(page => page.Rows))
        {
            rows.Add(photo);
            if (rows.Sum(row => row.Bytes.Length + 64L) >= ServerBackupArchive.PageBytes) Flush();
        }
        Flush();
        using var input = File.OpenRead(source);
        using var reader = BackupFile.Open(input, Password);
        using var contents = ServerBackupContents.Open(reader);
        using var from = new ZipArchive(reader, ZipArchiveMode.Read, leaveOpen: true);
        using var output = File.Create(target);
        using var sealedPayload = BackupFile.Create(output, Password);
        using (var to = new ZipArchive(sealedPayload, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var entry in from.Entries.Where(entry => entry.FullName != ServerBackupArchive.ManifestEntry && !entry.FullName.StartsWith(ServerBackupArchive.Parts.Photos + "/", StringComparison.Ordinal)))
            {
                using var kept = entry.Open();
                using var copy = to.CreateEntry(entry.FullName).Open();
                kept.CopyTo(copy);
            }
            for (var number = 0; number < pages.Count; number++) ServerBackupArchive.Put(to, ServerBackupArchive.PageEntry(ServerBackupArchive.Parts.Photos, number), pages[number]);
            var manifest = contents.Manifest with { Pages = new(contents.Manifest.Pages) { [ServerBackupArchive.Parts.Photos] = pages.Count } };
            ServerBackupArchive.Put(to, ServerBackupArchive.ManifestEntry, JsonSerializer.SerializeToUtf8Bytes(manifest, EarlierJson));
        }
        sealedPayload.Complete();
        return pages.Max(page => page.LongLength);
    }

    private static async Task LargePhotosAsync(string root)
    {
        // The largest photo the store keeps, after one that leaves its page open.
        byte[][] largest = [Photo(4 * Mebibyte - 1000, 1), Photo(50 * Mebibyte, 2), Photo(2000, 3)];
        var (paths, protector, folder) = await PhotoServerAsync(root, "photo-largest", largest);
        var service = new ServerBackupService(paths, protector, folder, null, "9.9.9", _ => { });
        await service.SetPasswordAsync(Password);
        Check((await service.BackUpNowAsync()).Succeeded, "the backup with the largest photo was not written");
        Check(await service.CheckNowAsync() is var read && read == "ok", "the backup with the largest photo read back " + read);
        await RestoredPhotosAsync(root, "photo-largest-target", folder, service.Settings.LastName!, largest);
        Console.WriteLine("PASS A saved photo as large as the store keeps is backed up, read back and restored whole");

        const string earlier = "earlier.msgbackup";
        Check(AsEarlierWritten(Path.Combine(folder, service.Settings.LastName!), Path.Combine(folder, earlier)) > 71L * Mebibyte,
            "the earlier page is not the longest one a server wrote");
        await RestoredPhotosAsync(root, "photo-earlier-target", folder, earlier, largest);
        Console.WriteLine("PASS A backup already written with a page of photos earlier servers refuse is restored whole");
    }

    // A photo known to expire stays out of a backup with its references, though removing it from the store has failed so
    // far. Asked about once a photo: a limit that comes between its bytes and its references leaves both in, as the
    // restored server finds a photo to let go by them.
    private static async Task ExpiringPhotosAsync(string root)
    {
        var (paths, protector, folder) = await PhotoServerAsync(root, "photo-expiring", Photo(2000, 1), Photo(2000, 2), Photo(2000, 3));
        var asked = new HashSet<string>();
        var service = new ServerBackupService(paths, protector, folder, null, "9.9.9", _ => { }) { PhotoExpires = key => key == "photo-1" || key == "photo-2" && !asked.Add(key) };
        await service.SetPasswordAsync(Password);
        Check((await service.BackUpNowAsync()).Succeeded, "the backup without the expiring photo was not written");
        Check(await service.CheckNowAsync() == "ok", "the backup without the expiring photo did not read back");
        using var file = File.OpenRead(Path.Combine(folder, service.Settings.LastName!));
        using var reader = BackupFile.Open(file, Password);
        using var contents = ServerBackupContents.Open(reader);
        var photos = contents.ReadPart<BackupPhoto>(ServerBackupArchive.Parts.Photos).Select(photo => photo.Key).Order().ToArray();
        var references = contents.ReadPart<BackupPhotoRef>(ServerBackupArchive.Parts.PhotoRefs).Select(reference => reference.Photo).Order().ToArray();
        Check(photos.SequenceEqual(["photo-0", "photo-2"]) && references.SequenceEqual(photos) && contents.Manifest.Count(ServerBackupArchive.Parts.Photos) == 2,
            $"the backup holds {string.Join(", ", photos)} and references to {string.Join(", ", references)}");
        Check(await new SavedPhotoStore(paths.Photos, protector).ReadAsync("photo-1") is not null, "the backup changed the store");
        Console.WriteLine("PASS A saved photo known to expire stays out of a backup with its references, and every other photo keeps its own");
    }

    // A row no page can hold fails the backup by name, leaving no file, rather than writing one no server reads.
    private static async Task PhotoTooLargeAsync(string root)
    {
        var (paths, protector, folder) = await PhotoServerAsync(root, "photo-too-large");
        using (var store = SavedPhotoStore.ImportRaw(paths.Photos))
        {
            var photo = Photo(62 * Mebibyte, 1);
            store.Photo("photo-0", await protector.ProtectAsync(photo), photo.Length, 1);
            store.Complete();
        }
        var service = new ServerBackupService(paths, protector, folder, null, "9.9.9", _ => { });
        await service.SetPasswordAsync(Password);
        Check(await service.BackUpNowAsync() is { Succeeded: false, Failure: ServerBackupFailures.TooLarge } && service.Status() is { State: ServerBackupStates.Failing, Failure: ServerBackupFailures.TooLarge },
            "a row no page can hold did not fail the backup as too large");
        Check(Directory.GetFileSystemEntries(folder).Length == 0, "the failed backup left a file");
        Check(ServerBackupStanding.Failure(ServerBackupFailures.TooLarge).Contains("too large", StringComparison.Ordinal), "the reason is not said");
        Console.WriteLine("PASS Something too large for any backup page fails the backup, says so and leaves no file");
    }

    // A photo an earlier server can take by itself never shares a page that server refuses, and every page is the text
    // it would have written.
    private static async Task PhotosForEarlierServersAsync(string root)
    {
        byte[][] photos = [Photo(4 * Mebibyte - 1000, 1), Photo(23 * Mebibyte, 2), Photo(4 * Mebibyte - 1000, 3), Photo(2000, 4)];
        var (paths, protector, folder) = await PhotoServerAsync(root, "photo-shared", photos);
        var service = new ServerBackupService(paths, protector, folder, null, "9.9.9", _ => { });
        await service.SetPasswordAsync(Password);
        Check((await service.BackUpNowAsync()).Succeeded, "the backup of large photos was not written");
        var pages = PhotoPages(Path.Combine(folder, service.Settings.LastName!));
        Check(pages.All(page => page.Text.Length <= EarlierMaxPage), "a page an earlier server refuses: " + string.Join(", ", pages.Select(page => page.Text.Length)));
        Check(pages.SelectMany(page => page.Rows).Select(row => row.Bytes).Zip(photos).All(pair => pair.First.AsSpan().SequenceEqual(pair.Second)), "an earlier server reads other photos");
        Check(pages.All(page => page.Text.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(page.Rows, EarlierJson))), "a page is not the text an earlier server writes");
        await RestoredPhotosAsync(root, "photo-shared-target", folder, service.Settings.LastName!, photos);
        Console.WriteLine("PASS A large photo beside others is written in pages an earlier server reads, as it writes them");
    }
}
