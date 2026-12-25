using System.Security.Cryptography;
using MessageLink.App.Services.Backup;
using MessageLink.Protocol;
using MessageLink.Storage;

namespace MessageLink.Server.Backup;

/// <summary>What one backup wrote, before it was put in place: its manifest, the file and its size.</summary>
internal sealed record WrittenArchive(ServerBackupManifest Manifest, string Path, long Bytes);

/// <summary>A backup in place at its location: the name it is kept under, its size, and what pruning did.</summary>
internal sealed record StoredBackup(ServerBackupManifest Manifest, string Name, long Bytes, PruneResult Pruned);

/// <summary>
/// Where the server's backups go, as the backup, its check, the restore, the status and the page's Test use it: a
/// folder the server can open (<see cref="LocalBackupLocation"/>) or a folder on a file server
/// (<see cref="ShareBackupLocation"/>). Everything that differs between the two is here, so the service asks the same
/// of either.
/// </summary>
internal abstract class BackupLocation(BackupDestination saved)
{
    protected static readonly TimeSpan TemporaryAge = TimeSpan.FromHours(1);

    /// <summary>The location as <c>destination.protected</c> keeps it, its share's sign-in included: never put into a
    /// page, an address or a log.</summary>
    public BackupDestination Saved { get; } = saved;

    /// <summary>The local path, or the share's <c>\\server\share\folder</c>.</summary>
    public string Display => Saved.Display;

    /// <summary>Whether a backup is written here first and then copied over (a share), which the progress shows as a
    /// step of its own.</summary>
    public abstract bool Copies { get; }

    /// <summary>How many of this install's backups are kept here, for the status: never waits on a network (a share
    /// answers with what it held at its last look).</summary>
    public abstract int Kept(string install);

    /// <summary>A test file written, read back, renamed and removed, and the folder listed. Throws why not.</summary>
    public abstract Task ProbeAsync(CancellationToken token);

    /// <summary>Why a probe failed, in the words the page's Test says (<c>write</c> only when the file read back
    /// differently).</summary>
    public abstract string ProbeFailure(Exception failure);

    /// <summary>Leftovers of a backup that stopped part way, removed at the schedule's first look: how many.</summary>
    public abstract int SweepAtStart(string install, DateTimeOffset now);

    /// <summary>
    /// A backup: <paramref name="write"/> writes the archive into the folder it is given, and this puts it in place
    /// under a free name and prunes this install's older ones, keeping what <paramref name="keep"/> names. Throws
    /// <see cref="BackupFailedException"/> or <see cref="BackupDestinationException"/>.
    /// </summary>
    public abstract StoredBackup Write(string install, DateTimeOffset now, Func<string, WrittenArchive> write, Func<ServerBackupManifest, string, HashSet<string>> keep,
        ServerBackupProgress? progress, CancellationToken token);

    /// <summary>Reads the newest backup (the one last written when it is still there) back the way a restore would,
    /// restoring nothing.</summary>
    public abstract BackupCheckResult Check(BackupSettings current, string password, CancellationToken token);

    /// <summary>The backup files here, newest first, for Restore to list.</summary>
    public abstract IReadOnlyList<BackupListing> Backups(CancellationToken token);

    /// <summary>Copies one backup file out, for a restore to review and apply from a copy nothing else
    /// changes.</summary>
    public abstract void Download(string name, FileStream output, CancellationToken token);

    /// <summary>A backup here failed: a share holds its next sign-in for 30 seconds.</summary>
    public virtual void Failed() { }

    /// <summary>The location answered (a Test passed), ending that hold.</summary>
    public virtual void Answered() { }
}

/// <summary>A folder the server opens itself. It is never made here: one that is not there is a mapping that went
/// missing.</summary>
internal sealed class LocalBackupLocation(BackupDestination saved) : BackupLocation(saved)
{
    public string Folder => Saved.Local!;
    public override bool Copies => false;

    public override int Kept(string install)
    {
        try { return Directory.GetFiles(Folder).Count(file => BackupFolder.IsOwnBackupName(Path.GetFileName(file), install)); }
        // A folder Windows can't list (an embedded NUL) is a status that reads none, never a status that throws.
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return 0; }
    }

    public override Task ProbeAsync(CancellationToken token) => Task.Run(() => Probe(Folder), token);

    internal static void Probe(string folder)
    {
        if (!Directory.Exists(folder)) throw new BackupDestinationException("missing");
        var name = Path.Combine(folder, ".message-link-check-" + Guid.NewGuid().ToString("N"));
        var renamed = name + "-done";
        try
        {
            var bytes = RandomNumberGenerator.GetBytes(32);
            using (var file = new FileStream(name, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { file.Write(bytes); file.Flush(true); }
            if (!bytes.AsSpan().SequenceEqual(File.ReadAllBytes(name))) throw new BackupDestinationException("write");
            File.Move(name, renamed, false);
            File.Delete(renamed);
            _ = Directory.GetFiles(folder);
        }
        finally { if (File.Exists(name)) File.Delete(name); if (File.Exists(renamed)) File.Delete(renamed); }
    }

    // A disk that filled up, or one that failed under the test, says so.
    public override string ProbeFailure(Exception failure) => failure is BackupDestinationException refused ? refused.Code : failure is UnauthorizedAccessException ? "denied"
        : failure is IOException { HResult: unchecked((int)0x80070070) or unchecked((int)0x80070027) } ? "space" : "io";

    public override int SweepAtStart(string install, DateTimeOffset now)
    {
        try { return BackupFolder.SweepTemporary(Folder, install, TemporaryAge, now.UtcDateTime); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return 0; }
    }

    // Under a temporary name beside the final one, then moved into place, as a PC backup is (the archive's writer does
    // both).
    public override StoredBackup Write(string install, DateTimeOffset now, Func<string, WrittenArchive> write, Func<ServerBackupManifest, string, HashSet<string>> keep,
        ServerBackupProgress? progress, CancellationToken token)
    {
        try
        {
            if (!Directory.Exists(Folder)) throw new DirectoryNotFoundException();
            BackupFolder.SweepTemporary(Folder, install, TemporaryAge, now.UtcDateTime);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { throw BackupFailedException.From(e, "folder"); }
        var written = write(Folder);
        var name = Path.GetFileName(written.Path);
        var pruned = new PruneResult([], 0);
        try { pruned = BackupFolder.Prune(Folder, install, keep(written.Manifest, name)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return new(written.Manifest, name, written.Bytes, pruned);
    }

    public override BackupCheckResult Check(BackupSettings current, string password, CancellationToken token) =>
        BackupReadBack.Run(Folder, current.Install!, current.LastName, password, token, current.PasswordSetAt);

    public override IReadOnlyList<BackupListing> Backups(CancellationToken token) => [.. Among(new DirectoryInfo(Folder).EnumerateFiles()).OrderByDescending(f => f.Written)];

    /// <summary>The backups among a folder's files, as Restore lists them and the folder browser counts them: by their
    /// extension, and never a link. A file a cloud service manages (OneDrive) carries a link's attribute whether or not
    /// it is downloaded, so what tells a link is that it names another file.</summary>
    internal static IEnumerable<BackupListing> Among(IEnumerable<FileInfo> files) =>
        files.Where(f => f.Name.EndsWith(BackupFile.Extension, StringComparison.OrdinalIgnoreCase) && !((f.Attributes & FileAttributes.ReparsePoint) != 0 && f.LinkTarget is not null))
            .Select(f => new BackupListing(f.Name, f.Length, new DateTimeOffset(f.LastWriteTimeUtc), BackupReadBack.IsOnlineOnly(f.Attributes)));

    public override void Download(string name, FileStream output, CancellationToken token)
    {
        var source = ServerRestore.PathOf(Folder, name) ?? throw new IOException();
        using var input = File.OpenRead(source);
        input.CopyToAsync(output, token).GetAwaiter().GetResult();
    }
}

/// <summary>
/// A folder on a file server, reached with the sign-in kept with it. One session per operation (the share drops idle
/// ones), and a sign-in the file server refuses, or doesn't confirm, pauses backups (<paramref name="refused"/>, with why)
/// until a Test or a new choice proves it again (<paramref name="paused"/> is why they wait): never a sign-in loop.
/// </summary>
internal sealed class ShareBackupLocation(BackupDestination saved, Func<IFileServer> server, FileServerSignIns signIns, string scratchRoot, Func<string, long?> freeSpace,
    TimeProvider time, Func<string?> paused, Action<BackupLocation, string> refused) : BackupLocation(saved)
{
    // Left free on the server's own disk beside a copy: its conversations are written there too.
    private const long Spare = 256L << 20;
    // How much of a copy is written between looks at the room left.
    private const long Stretch = 1L << 20;
    // All the time one sweep or one prune gets, however many files there are. What is left waits for the next backup.
    private static readonly TimeSpan Tidying = TimeSpan.FromMinutes(2);

    private readonly object gate = new();
    private DateTimeOffset? notBefore;
    private volatile int kept;

    public override bool Copies => true;
    public override int Kept(string install) => kept;

    public override async Task ProbeAsync(CancellationToken token)
    {
        // One sign-in to a file server at a time, held back for 30 seconds after one was refused or not answered,
        // browsed or chosen.
        await signIns.RunAsync(() =>
        {
            using var share = server().Open(Saved, token);
            share.Probe();
            return true;
        }, token).ConfigureAwait(false);
    }

    public override string ProbeFailure(Exception failure) => failure is BackupDestinationException refusal ? refusal.Code : failure is UnauthorizedAccessException ? "denied" : "unavailable";

    // Swept at each backup instead, with the session that reaches the share before anything is written.
    public override int SweepAtStart(string install, DateTimeOffset now) => 0;

    public override StoredBackup Write(string install, DateTimeOffset now, Func<string, WrittenArchive> write, Func<ServerBackupManifest, string, HashSet<string>> keep,
        ServerBackupProgress? progress, CancellationToken token)
    {
        // A session only to reach the share (so an unreachable one fails before the archive is written) and sweep its
        // leftovers. Then the archive is written with no session open, and a new one publishes: the client sends no
        // keep-alives, and a share that drops idle sessions (Windows after 15 minutes) would fail every long backup at
        // its publish.
        using (var first = Open(token))
        {
            var old = first.List().Where(f => BackupFolder.IsOwnTemporaryName(f.Name, install) && now - f.Written > TemporaryAge).ToArray();
            var delete = WhileTimeLasts(first.Delete);
            foreach (var file in old)
                try { delete(file.Name); }
                catch (BackupDestinationException e) when (e.FileRefused) { }
        }
        var scratch = Scratch();
        try
        {
            WrittenArchive written;
            try { written = write(scratch); }
            catch (BackupFailedException e) when (e.Reason is "space" or "folder" or "write" && e.InnerException is IOException or UnauthorizedAccessException)
            {
                throw OwnDisk.Failure(e.InnerException);
            }
            progress?.Enter(ServerBackupSteps.Copying);
            using var share = Open(token);
            var files = share.List();
            var occupied = files.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            string? name = null;
            for (var copy = 1; copy < 1000; copy++)
            {
                var candidate = BackupFolder.FileName(time.GetUtcNow().ToLocalTime().DateTime, install, copy);
                if (!occupied.Contains(candidate) && !occupied.Contains("Messages" + candidate["Message Link".Length..])) { name = candidate; break; }
            }
            if (name is null) throw new IOException();
            share.Publish(written.Path, name);
            var pruned = BackupFolder.Prune(files.Select(f => f.Name).Append(name), install, WhileAnswering(WhileTimeLasts(share.Delete)), keep(written.Manifest, name));
            kept = files.Count(f => BackupFolder.IsOwnBackupName(f.Name, install)) + 1 - pruned.Removed.Count;
            return new(written.Manifest, name, written.Bytes, pruned);
        }
        finally { RemoveScratch(scratch); }
    }

    public override BackupCheckResult Check(BackupSettings current, string password, CancellationToken token)
    {
        string? scratch = null;
        try
        {
            scratch = Scratch();
            using var share = Open(token);
            var files = share.List();
            kept = files.Count(f => BackupFolder.IsOwnBackupName(f.Name, current.Install!));
            var name = files.Any(f => f.Name == current.LastName && BackupFolder.IsOwnBackupName(f.Name, current.Install!)) ? current.LastName :
                BackupFolder.OrderOwnNames(files.Select(f => f.Name), current.Install!).FirstOrDefault();
            if (name is null) return new(BackupCheckOutcome.Missing);
            var entry = files.Single(f => f.Name == name);
            // Known from the listing, as a local folder knows it from its own: downloading it to read it would make the
            // share's host fetch it first.
            if (entry.OnlineOnly) return new(BackupCheckOutcome.OnlineOnly, name);
            var local = Path.Combine(scratch, name);
            try { using var output = OwnDisk.Run(() => File.Create(local)); Copy(share, entry, output); }
            // The share answered that another program holds it: in use, checked again shortly, and no reason to hold
            // off the share.
            catch (BackupDestinationException refused) when (refused.InUse) { return new(BackupCheckOutcome.InUse, name); }
            File.SetLastWriteTimeUtc(local, entry.Written.UtcDateTime);
            return BackupReadBack.Run(scratch, current.Install!, name, password, token, current.PasswordSetAt);
        }
        // The server's own disk stopped it. The share isn't held off for that.
        catch (BackupDestinationException own) when (ServerBackupStanding.OwnDisk(own.Code))
        {
            return new(own.Code == "local_space" ? BackupCheckOutcome.LocalSpace : BackupCheckOutcome.LocalDisk);
        }
        catch (Exception e) when (e is not OperationCanceledException) { Failed(); return new(BackupCheckOutcome.Unavailable); }
        finally { if (scratch is not null) RemoveScratch(scratch); }
    }

    public override IReadOnlyList<BackupListing> Backups(CancellationToken token)
    {
        try
        {
            using var share = Open(token);
            return share.List().Where(f => f.Name.EndsWith(BackupFile.Extension, StringComparison.OrdinalIgnoreCase)).OrderByDescending(f => f.Written).ToArray();
        }
        catch (IOException) { Failed(); throw; }
    }

    public override void Download(string name, FileStream output, CancellationToken token)
    {
        try
        {
            using var share = Open(token);
            Copy(share, share.List().FirstOrDefault(f => f.Name == name) ?? throw new BackupDestinationException("missing", fileRefused: true), output);
        }
        catch (Exception e) when (e is not BackupDestinationException { Code: var code } || !ServerBackupStanding.OwnDisk(code)) { Failed(); throw; }
    }

    // What is still to come of the file has to fit beside the room kept free, before the first byte and again as it is
    // written: another copy, or anything else, may be filling the same disk. A disk that can't say how much room it has
    // is taken to have none.
    private void Copy(IShareSession share, BackupListing file, FileStream output)
    {
        var folder = Path.GetDirectoryName(output.Name)!;
        var left = file.Bytes;
        long looked;
        void Look()
        {
            if (freeSpace(folder) is not { } free) throw new BackupDestinationException("local_disk");
            if (left > free - Spare) throw new BackupDestinationException("local_space");
            looked = left;
        }
        Look();
        share.Download(file, new WriteStream(bytes =>
        {
            if (looked - left >= Stretch) Look();
            try { output.Write(bytes); output.Flush(); }
            catch (IOException e) { throw OwnDisk.Failure(e); }
            left -= bytes.Length;
        }));
    }

    public override void Failed() { lock (gate) notBefore = time.GetUtcNow() + TimeSpan.FromSeconds(30); }
    public override void Answered() { lock (gate) notBefore = null; }

    private IShareSession Open(CancellationToken token)
    {
        if (paused() is { } why) throw new BackupDestinationException(why);
        lock (gate) if (notBefore > time.GetUtcNow()) throw new BackupDestinationException("unavailable");
        try { return server().Open(Saved, token); }
        catch (BackupDestinationException e) when (ServerBackupStanding.SignInRefused(e.Code)) { refused(this, e.Code); throw; }
        catch (IOException) { Failed(); throw; }
    }

    private string Scratch()
    {
        var scratch = Path.Combine(scratchRoot, "transfer-" + Guid.NewGuid().ToString("N"));
        OwnDisk.Run(() => Directory.CreateDirectory(scratch));
        return scratch;
    }

    internal static void RemoveScratch(string scratch)
    {
        // Contains only ciphertext the server created, with no child directories or links.
        try { foreach (var file in Directory.GetFiles(scratch)) File.Delete(file); Directory.Delete(scratch); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // A share's delete that passes over every file asked for once the time is up, as one the share refuses is: the
    // session goes on, and the share still counts as answering.
    private Action<string> WhileTimeLasts(Action<string> delete)
    {
        var began = time.GetTimestamp();
        return name =>
        {
            if (time.GetElapsedTime(began) >= Tidying) throw new BackupDestinationException("later", fileRefused: true);
            delete(name);
        };
    }

    /// <summary>
    /// A share's delete for pruning
    /// (<see cref="BackupFolder.Prune(IEnumerable{string}, string, Action{string}, IEnumerable{string}?, int)"/>): a
    /// file the share refuses or does not have is passed over as a local one is, but once the share stops answering
    /// every name left is passed over without asking it again, so a session that dropped after the publish costs one
    /// timeout and never fails the backup it already holds. The next backup prunes again.
    /// </summary>
    internal static Action<string> WhileAnswering(Action<string> delete)
    {
        var answering = true;
        return name =>
        {
            if (!answering) throw new IOException("The share stopped answering.");
            try { delete(name); }
            catch (BackupDestinationException e) when (e.FileRefused) { throw; }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                answering = false;
                throw new IOException("The share stopped answering.", e);
            }
        };
    }
}

/// <summary>
/// The page's sign-ins to file servers (browse, New folder, a choice of a share, Test): one at a time, the hold read
/// after the one before has finished, so two requests at once can't both get past it; and one that was refused or not
/// answered holds the next for 30 seconds, a local folder never (it signs in to nothing).
/// </summary>
internal sealed class FileServerSignIns(TimeProvider time)
{
    private readonly SemaphoreSlim one = new(1, 1);
    private DateTimeOffset? notBefore;

    /// <summary>Runs one sign-in. Throws <see cref="BackupDestinationException"/> <c>wait</c> during the hold, without
    /// signing in.</summary>
    public async Task<T> RunAsync<T>(Func<T> signIn, CancellationToken token)
    {
        await one.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (Held) throw new BackupDestinationException("wait");
            try { return await Task.Run(signIn, token).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception e)
            {
                if (e is not BackupDestinationException failure || failure.Code == "unavailable" || ServerBackupStanding.SignInRefused(failure.Code)) Hold();
                throw;
            }
        }
        finally { one.Release(); }
    }

    public bool Held => notBefore > time.GetUtcNow();

    /// <summary>Holds the next sign-in for 30 seconds: a file server that refused the sign-in or didn't
    /// answer.</summary>
    public void Hold() => notBefore = time.GetUtcNow() + TimeSpan.FromSeconds(30);
}

/// <summary>Writing on the server's own disk beside a backup location: what fails there is said as that disk's
/// (<see cref="ServerBackupStanding.OwnDisk"/>), never as the location's.</summary>
internal static class OwnDisk
{
    public static T Run<T>(Func<T> work)
    {
        try { return work(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Failure(e); }
    }

    public static BackupDestinationException Failure(Exception e) => new(BackupFailedException.From(e, "write").Reason == "space" ? "local_space" : "local_disk");
}

/// <summary>What the server asks of a file server: its shares or a folder's folders, a new folder, and a session in one
/// share's folder.</summary>
internal interface IFileServer
{
    ShareListing Browse(BackupDestination signIn, CancellationToken token);
    string MakeFolder(BackupDestination place, string name, CancellationToken token);
    IShareSession Open(BackupDestination share, CancellationToken token);
}

/// <summary>One signed-in session in a share's folder. Only encrypted backup files cross it.</summary>
internal interface IShareSession : IDisposable
{
    IReadOnlyList<BackupListing> List();
    /// <summary>Copies out a file as long as it was listed, or throws; never more than that.</summary>
    void Download(BackupListing file, Stream output);
    void Publish(string local, string name);
    void Delete(string name);
    void Probe();
}

/// <summary>The file server over SMB (<see cref="SmbBackupDestination"/>); only the isolated fixture changes the
/// port.</summary>
internal sealed class SmbFileServer(int port = 445) : IFileServer
{
    public ShareListing Browse(BackupDestination signIn, CancellationToken token) => SmbBackupDestination.Browse(signIn, token, port);
    public string MakeFolder(BackupDestination place, string name, CancellationToken token) => SmbBackupDestination.MakeFolder(place, name, token, port);
    public IShareSession Open(BackupDestination share, CancellationToken token) => new SmbBackupDestination(share, token, port);
}
