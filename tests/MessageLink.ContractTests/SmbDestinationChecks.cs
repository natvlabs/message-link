using System.Diagnostics;
using System.Security.Cryptography;
using MessageLink.App.Services.Backup;
using MessageLink.Server.Backup;
using FileAttributes = SMBLibrary.FileAttributes;
using SignIns = LoopbackFileServer.SignIns;

// The file server a share's backups go to, over real SMB to made-up servers on loopback: the ones that don't ask for
// signing (2.1 and 3.0) work, and one that can't show it knows the password, sends the client elsewhere, or never
// finishes is refused in time. SMB 3.1.1, encryption and Samba's own behavior are the fixture's (--smb-fixture).
internal static class SmbDestinationChecks
{
    private static readonly BackupDestination Saved = new("smb", Server: "127.0.0.1", Share: "backups", Subfolder: "", User: LoopbackFileServer.User, Domain: "",
        Password: LoopbackFileServer.Password);

    public static async Task RunAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messagelink-smb-").FullName;
        try
        {
            foreach (var smb3 in new[] { false, true }) await InTime(() => Works(folder, smb3));
            Console.WriteLine("PASS A file server that doesn't ask for signing takes, lists, reads back and removes a backup, and lists its shares, on SMB 2.1 and 3.0");
            foreach (var smb3 in new[] { false, true }) await InTime(() => CloudFilesAndLinks(smb3));
            Console.WriteLine("PASS A share's listing keeps the files and folders a cloud service manages, downloaded or not, and leaves out links, on SMB 2.1 and 3.0");
            foreach (var smb3 in new[] { false, true })
                foreach (var signIns in new[] { SignIns.Guest, SignIns.Anyone }) await InTime(() => Unconfirmed(signIns, smb3));
            Console.WriteLine("PASS A guest session, and a machine that lets anyone in, are refused before a file or a folder is asked for");
            await InTime(WrongPassword);
            await InTime(Undecryptable);
            await InTime(SentAhead);
            await InTime(SentBack);
            await InTime(StillWorking);
            await InTime(ChangedOnTheWay);
            Console.WriteLine("PASS An answer sent ahead, sent back, changed on the way or never encrypted with the session's key is not taken");
            await InTime(PointsElsewhere);
            Console.WriteLine("PASS A share that points to other servers is refused");
            await InTime(OtherLength);
            await InTime(EndlessListing);
            await InTime(Slow);
            Console.WriteLine("PASS A file of another length, an endless listing and a crawling file server end the operation");
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static void Works(string folder, bool smb3)
    {
        using var server = new LoopbackFileServer(smb3: smb3);
        using (var share = Open(server))
        {
            share.Probe();
            Check(server.Files.Stored.Count == 0, "the probe left a file behind");
            // Longer than one read and no multiple of a cipher block.
            var bytes = RandomNumberGenerator.GetBytes(150_001);
            var local = Path.Combine(folder, "local");
            File.WriteAllBytes(local, bytes);
            share.Publish(local, "one" + BackupFile.Extension);
            var listed = share.List().Single();
            using var copy = new MemoryStream();
            share.Download(listed, copy);
            Check(listed.Bytes == bytes.Length && copy.ToArray().AsSpan().SequenceEqual(bytes), "the backup came back different");
        }
        Check(SmbBackupDestination.Browse(Saved with { Share = "" }, default, server.Port).Names.SequenceEqual(["backups"]), "the shares");
        Check(SmbBackupDestination.Browse(Saved, default, server.Port).Backups is { Count: 1 }, "the backup wasn't found by the browser");
    }

    // A cloud service's files and folders, and links, are all reparse points: only the kind the server lists tells them
    // apart.
    private static void CloudFilesAndLinks(bool smb3)
    {
        const uint cloudFile = 0x9000701A, symbolicLink = 0xA000000C, junction = 0xA0000003;
        const FileAttributes point = FileAttributes.ReparsePoint, folder = FileAttributes.Directory, openedRemotely = (FileAttributes)0x400000;
        using var server = new LoopbackFileServer(smb3: smb3);
        void Store(string name, FileAttributes attributes, uint tag = 0) { server.Files.Stored[name] = new byte[10]; server.Files.Marked[name] = (attributes, tag); }
        Store("plain" + BackupFile.Extension, FileAttributes.Archive);
        Store("downloaded" + BackupFile.Extension, FileAttributes.Archive | point, cloudFile);
        Store("online" + BackupFile.Extension, FileAttributes.Archive | point | openedRemotely, cloudFile);
        Store("link" + BackupFile.Extension, FileAttributes.Archive | point, symbolicLink);
        Store("Plain folder", folder);
        Store("Cloud folder", folder | point, cloudFile);
        Store("Linked folder", folder | point, symbolicLink);
        Store("Junction", folder | point, junction);
        using (var share = Open(server))
            Check(share.List().OrderBy(file => file.Name, StringComparer.Ordinal).Select(file => (file.Name, file.OnlineOnly)).SequenceEqual(
                [("downloaded" + BackupFile.Extension, false), ("online" + BackupFile.Extension, true), ("plain" + BackupFile.Extension, false)]), "the files Restore lists");
        var browsed = SmbBackupDestination.Browse(Saved, default, server.Port);
        Check(browsed.Backups is { Count: 3 }, "the backups the browser counts");
        Check(browsed.Names.SequenceEqual(["Cloud folder", "Plain folder"]), "the folders the browser shows: " + string.Join(", ", browsed.Names));
    }

    private static void Unconfirmed(SignIns signIns, bool smb3)
    {
        using var server = new LoopbackFileServer(signIns, smb3);
        // Command 5 opens a file or a folder.
        var opened = 0;
        server.Answer = message => { if (message[12] >= 5) opened++; return [message]; };
        Check(Code(() => Open(server).Dispose()) == "unproven", $"{signIns} was signed in to");
        Check(Code(() => SmbBackupDestination.Browse(Saved with { Share = "" }, default, server.Port)) == "unproven", $"{signIns} listed its shares");
        Check(Code(() => SmbBackupDestination.MakeFolder(Saved, "new", default, server.Port)) == "unproven" && opened == 0 && server.Files.Changes == 0, $"{signIns} was asked for a file");
    }

    private static void WrongPassword()
    {
        using var server = new LoopbackFileServer();
        Check(Code(() => new SmbBackupDestination(Saved with { Password = "another" }, default, server.Port).Dispose()) == "auth", "a refused password");
    }

    // Only a message made with the session's key reaches the library.
    private static void Undecryptable()
    {
        using var server = new LoopbackFileServer(smb3: true);
        byte[] junk = [0xFD, (byte)'S', (byte)'M', (byte)'B', .. new byte[200]];
        server.Answer = message => message[12] == 3 ? [junk] : [message];
        Check(Code(() => Open(server).Dispose()) == "unproven", "an undecryptable answer");
        server.Answer = message => message[12] == 0 ? [junk] : [message];
        Check(Code(() => Open(server).Dispose()) == "unavailable", "an undecryptable first answer");
    }

    // While signing in, only the answer to the request in flight counts.
    private static void SentAhead()
    {
        using var server = new LoopbackFileServer();
        server.Answer = message =>
        {
            if (message[12] != 1) return [message];
            var ahead = message.ToArray();
            ahead[24]++;
            return [ahead, message];
        };
        Check(Code(() => Open(server).Dispose()) == "unavailable", "an answer sent ahead was taken");
    }

    // A good signature isn't enough: the message has to be an answer.
    private static void SentBack()
    {
        using var server = new LoopbackFileServer();
        server.Answer = message =>
        {
            if (message[12] != 3) return [message];
            message[16] &= 0xFE;
            return [server.Sign(message)];
        };
        Check(Code(() => Open(server).Dispose()) == "unproven", "a message that isn't an answer was taken");
    }

    // "Still working on it" is never signed, so it counts once, for the request in flight. The extra ones here
    // take back permission to send, so a client that counted them could send nothing more.
    private static void StillWorking()
    {
        static byte[] Waiting(byte[] answer, int ahead = 0, ushort credits = ushort.MaxValue)
        {
            byte[] waiting = [.. answer.AsSpan(0, 64), 9, 0, 0, 0, 0, 0, 0, 0, 0];
            waiting.AsSpan(48, 16).Clear();
            BitConverter.TryWriteBytes(waiting.AsSpan(8), 0x103u);
            BitConverter.TryWriteBytes(waiting.AsSpan(14), credits);
            BitConverter.TryWriteBytes(waiting.AsSpan(16), 3u);
            waiting[24] += (byte)ahead;
            return waiting;
        }
        static string Listed(Func<byte[], IEnumerable<byte[]>> answer)
        {
            using var server = new LoopbackFileServer();
            using var share = Open(server);
            server.Answer = answer;
            return Code(() => share.List());
        }
        Check(Listed(message => [Waiting(message, credits: 0), message]) == "ok", "an answer that came after a wait wasn't taken");
        Check(Listed(message => [Waiting(message, credits: 0), .. Enumerable.Repeat(Waiting(message), 20), message]) == "ok", "one request was kept waiting more than once");
        Check(Listed(message => [.. Enumerable.Repeat(Waiting(message, ahead: 100), 20), message]) == "ok", "a wait was taken for a request never made");
    }

    private static void ChangedOnTheWay()
    {
        using var server = new LoopbackFileServer();
        server.Files.Stored["one" + BackupFile.Extension] = new byte[1000];
        using var share = Open(server);
        var listed = share.List().Single();
        // Command 8 reads.
        server.Answer = message => { if (message[12] == 8) message[^1] ^= 1; return [message]; };
        using var copy = new MemoryStream();
        Check(Code(() => share.Download(listed, copy)) == "unavailable" && copy.Length == 0, "a changed answer was taken");
    }

    // Properly signed, so it is the share's kind alone that is refused.
    private static void PointsElsewhere()
    {
        using var server = new LoopbackFileServer();
        server.Answer = message =>
        {
            if (message[12] != 3) return [message];
            message[68] |= 2;
            return [server.Sign(message)];
        };
        Check(Code(() => Open(server).Dispose()) == "dfs", "a share");
        Check(Code(() => SmbBackupDestination.Browse(Saved with { Share = "" }, default, server.Port)) == "dfs", "the share the list is read from");
    }

    private static void OtherLength()
    {
        using var server = new LoopbackFileServer();
        server.Files.Stored["one" + BackupFile.Extension] = new byte[1000];
        using var share = Open(server);
        void Refused(long listed, string what)
        {
            server.Files.ListedSize = listed;
            using var copy = new MemoryStream();
            Check(Code(() => share.Download(share.List().Single(), copy)) == "unavailable" && copy.Length <= listed, what);
        }
        Refused(1001, "a file shorter than listed");
        Refused(999, "a file longer than listed");
        server.Files.Endless = true;
        Refused(100_000, "a file without an end");
        server.Files.ListedSize = -1;
        Check(share.List().Count == 0, "a size no file has was listed");
    }

    private static void EndlessListing()
    {
        using var server = new LoopbackFileServer();
        using var share = new SmbBackupDestination(Saved, default, server.Port, new SmbLimits(Overhead: 100_000));
        server.Files.Padding = 500;
        Check(share.List().Count == 500, "an ordinary listing was cut");
        server.Files.Padding = 5000;
        Check(Code(() => share.List()) == "unavailable", "a listing past the limit was gathered");
    }

    private static void Slow()
    {
        using var server = new LoopbackFileServer();
        server.Files.Stored["one" + BackupFile.Extension] = new byte[1 << 20];
        server.Files.ReadTime = TimeSpan.FromMilliseconds(200);
        // 16 reads at 200 ms each is past the second and a bit this size gets.
        using var share = new SmbBackupDestination(Saved, default, server.Port, new SmbLimits(SettleSeconds: 1, BytesPerSecond: 10 << 20));
        var listed = share.List().Single();
        var watch = Stopwatch.StartNew();
        Check(Code(() => share.Download(listed, Stream.Null)) == "unavailable" && watch.Elapsed < TimeSpan.FromSeconds(2.5), $"a crawling download ran for {watch.Elapsed}");
    }

    private static SmbBackupDestination Open(LoopbackFileServer server) => new(Saved, default, server.Port);

    private static async Task InTime(Action check) => await Task.Run(check).WaitAsync(TimeSpan.FromSeconds(4.5));

    private static string Code(Action action)
    {
        try { action(); return "ok"; }
        catch (BackupDestinationException e) { return e.Code; }
    }

    private static void Check(bool value, string what, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"SMB destination assertion failed at line {line}: {what}");
    }
}
