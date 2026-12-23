using System.Net;
using System.Security.Cryptography;
using SMBLibrary;
using SMBLibrary.Client;
using MessageLink.App.Services.Backup;
using FileAttributes = SMBLibrary.FileAttributes;

namespace MessageLink.Server.Backup;

// Kept only inside destination.protected. Never serialize this record into a response or a log.
internal sealed record BackupDestination(string Kind, string? Local = null, string? Server = null, string? Share = null,
    string? Subfolder = null, string? User = null, string? Domain = null, string? Password = null, string? Id = null)
{
    public override string ToString() => "Backup destination (credentials omitted)";
    public string Display => Kind == "smb" ? $@"\\{Server}\{Share}" + (string.IsNullOrEmpty(Subfolder) ? "" : "\\" + Subfolder) : Local!;

    public static bool ValidSmb(BackupDestination value) => ValidSignIn(value) && Segment(value.Share) && ValidSubfolder(value.Subfolder);

    /// <summary>Enough to sign in to a file server and list its shares: the server, a username and a
    /// password.</summary>
    public static bool ValidSignIn(BackupDestination value) => value.Kind == "smb" &&
        value.Server is { Length: > 0 and <= 253 } host && (IPAddress.TryParse(host, out _) ||
            Uri.CheckHostName(host) == UriHostNameType.Dns && host.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-')) &&
        value.User is { Length: > 0 and <= 256 } && value.Domain is { Length: <= 256 } && value.Password is { Length: > 0 and <= 1024 };

    private static bool ValidSubfolder(string? path) => path is { Length: <= 768 } && (path.Length == 0 || path.Split('\\').All(Segment));

    internal static bool Segment(string? text) => text is { Length: > 0 and <= 255 } && text is not ("." or "..") &&
        text[^1] is not ('.' or ' ') && !text.Any(c => char.IsControl(c) || "\\/:*?\"<>|".Contains(c));
}

internal sealed class BackupDestinationException(string code, bool fileRefused = false, bool inUse = false) : IOException("The backup destination operation failed.")
{
    public string Code { get; } = code;

    /// <summary>The share answered, about the one file it was asked to change
    /// (<see cref="SmbBackupDestination.Refusal"/>); never shown, only acted on.</summary>
    public bool FileRefused { get; } = fileRefused;

    /// <summary>The share answered that another program holds the file open or locked: in use, never a share that
    /// stopped answering.</summary>
    public bool InUse { get; } = inUse;
}

// One session per operation, no reconnect or mutation retry. The scheduler owns retry pacing. Only encrypted backup
// files cross this connection; read-back before rename proves the complete ciphertext arrived, including its final tag.
internal sealed class SmbBackupDestination : IShareSession
{
    private readonly SmbSession session;
    private readonly string prefix;

    public SmbBackupDestination(BackupDestination destination, CancellationToken token, int port = 445, SmbLimits? limits = null)
    {
        if (!BackupDestination.ValidSmb(destination)) throw new BackupDestinationException("path");
        prefix = destination.Subfolder!;
        session = SmbSession.Open(destination, destination.Share!, token, port, limits ?? new());
        // The user creates the subfolder on the share: never silently create a misspelled destination.
        try { Close(Open("", AccessMask.GENERIC_READ, directory: true)); }
        catch { Dispose(); throw; }
    }

    /// <summary>
    /// Signs in and lists one place on a file server, for the backup location's browser: its shares when none is named
    /// (not the hidden ones ending in $), else the folders in the share's subfolder, with the backup files there. Reads
    /// only, and keeps nothing.
    /// </summary>
    public static ShareListing Browse(BackupDestination signIn, CancellationToken token, int port = 445)
    {
        if (!BackupDestination.ValidSignIn(signIn) || !string.IsNullOrEmpty(signIn.Share) && !BackupDestination.ValidSmb(signIn))
            throw new BackupDestinationException("path");
        if (!string.IsNullOrEmpty(signIn.Share))
        {
            using var share = new SmbBackupDestination(signIn, token, port);
            return share.Folders();
        }
        using var services = SmbSession.Open(signIn, "IPC$", token, port, new());
        var named = services.Shares().Where(name => !name.EndsWith('$') && BackupDestination.Segment(name)).Order(StringComparer.OrdinalIgnoreCase).Take(BackupFolderBrowser.Most + 1).ToArray();
        return new("ok", named.Take(BackupFolderBrowser.Most).ToArray(), More: named.Length > BackupFolderBrowser.Most);
    }

    /// <summary>Signs in and makes a folder by a plain name in a share's subfolder, which must be there: "made",
    /// "exists" when a folder has the name already, or "file" when a file has it.</summary>
    public static string MakeFolder(BackupDestination place, string name, CancellationToken token, int port = 445)
    {
        if (!BackupDestination.Segment(name)) throw new BackupDestinationException("name");
        using var share = new SmbBackupDestination(place, token, port);
        var path = share.PathOf(name);
        NTStatus Folder(CreateDisposition disposition, out object? handle)
        {
            object? opened = null;
            var status = share.session.Ask(files => files.CreateFile(out opened, out _, path, AccessMask.GENERIC_READ | AccessMask.SYNCHRONIZE, FileAttributes.Directory,
                ShareAccess.Read | ShareAccess.Write, disposition, CreateOptions.FILE_DIRECTORY_FILE | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT, null));
            handle = opened;
            return status;
        }
        var made = Folder(CreateDisposition.FILE_CREATE, out var handle);
        if (made == NTStatus.STATUS_OBJECT_NAME_COLLISION)
        {
            // A folder or a file? Opened as a folder, a file answers that it isn't one.
            var existing = Folder(CreateDisposition.FILE_OPEN, out var found);
            if (existing == NTStatus.STATUS_NOT_A_DIRECTORY) return "file";
            share.session.Check(existing);
            share.Close(found!);
            return "exists";
        }
        share.session.Check(made);
        share.Close(handle!);
        return "made";
    }

    private ShareListing Folders()
    {
        var all = Entries().Where(e => BackupDestination.Segment(e.FileName)).ToArray();
        var folders = all.Where(e => (e.FileAttributes & FileAttributes.Directory) != 0 &&
                (e.FileAttributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) == 0)
            .Select(e => e.FileName).Order(StringComparer.OrdinalIgnoreCase).Take(BackupFolderBrowser.Most + 1).ToArray();
        // As Restore lists a share's backups (List): files by their extension, never a link.
        var backups = all.Where(e => (e.FileAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 &&
            e.FileName.EndsWith(BackupFile.Extension, StringComparison.OrdinalIgnoreCase)).ToArray();
        return new("ok", folders.Take(BackupFolderBrowser.Most).ToArray(), new(backups.Length, backups.Length == 0 ? null : backups.Max(e => new DateTimeOffset(e.LastWriteTime.ToUniversalTime()))),
            folders.Length > BackupFolderBrowser.Most);
    }

    private string PathOf(string name)
    {
        if (name.Length > 0 && !BackupDestination.Segment(name)) throw new BackupDestinationException("path");
        return prefix.Length == 0 ? name : name.Length == 0 ? prefix : prefix + "\\" + name;
    }

    /// <summary>
    /// What a status other than success is thrown as. <see cref="BackupDestinationException.FileRefused"/> marks the
    /// share answering about the one file (refused, not there, held open by another program, already being deleted),
    /// which pruning passes over rather than take as a share that stopped answering;
    /// <see cref="BackupDestinationException.InUse"/> one another program holds open or locked, which a check says as
    /// in use.
    /// </summary>
    internal static BackupDestinationException Refusal(NTStatus status) => new(status switch
    {
        NTStatus.STATUS_LOGON_FAILURE or NTStatus.STATUS_WRONG_PASSWORD or NTStatus.STATUS_ACCOUNT_DISABLED => "auth",
        NTStatus.STATUS_ACCESS_DENIED => "denied",
        NTStatus.STATUS_BAD_NETWORK_NAME => "share",
        // A file where a folder was asked for is a folder that isn't there, not a server that didn't answer (which
        // would hold the next sign-in).
        NTStatus.STATUS_OBJECT_NAME_NOT_FOUND or NTStatus.STATUS_OBJECT_PATH_NOT_FOUND or NTStatus.STATUS_NOT_A_DIRECTORY => "missing",
        NTStatus.STATUS_DISK_FULL => "space",
        _ => "unavailable",
    }, status is NTStatus.STATUS_ACCESS_DENIED or NTStatus.STATUS_OBJECT_NAME_NOT_FOUND or NTStatus.STATUS_OBJECT_PATH_NOT_FOUND
        or NTStatus.STATUS_SHARING_VIOLATION or NTStatus.STATUS_DELETE_PENDING or NTStatus.STATUS_CANNOT_DELETE,
        status is NTStatus.STATUS_SHARING_VIOLATION or NTStatus.STATUS_FILE_LOCK_CONFLICT or NTStatus.STATUS_LOCK_NOT_GRANTED);

    private object Open(string name, AccessMask access, bool create = false, bool directory = false)
    {
        var path = PathOf(name);
        object? handle = null;
        session.Check(session.Ask(files => files.CreateFile(out handle, out _, path, access | AccessMask.SYNCHRONIZE,
            directory ? FileAttributes.Directory : FileAttributes.Normal, ShareAccess.Read,
            create ? CreateDisposition.FILE_CREATE : CreateDisposition.FILE_OPEN,
            (directory ? CreateOptions.FILE_DIRECTORY_FILE : CreateOptions.FILE_NON_DIRECTORY_FILE) | CreateOptions.FILE_SYNCHRONOUS_IO_NONALERT, null)));
        return handle!;
    }

    private void Close(object handle) => session.Check(session.Ask(files => files.CloseFile(handle)));

    private IEnumerable<FileDirectoryInformation> Entries()
    {
        session.Begin();
        var handle = Open("", AccessMask.GENERIC_READ, directory: true);
        try
        {
            List<QueryDirectoryFileInformation>? entries = null;
            var status = session.Ask(files => files.QueryDirectory(out entries, handle, "*", FileInformationClass.FileDirectoryInformation));
            if (status != NTStatus.STATUS_NO_MORE_FILES) session.Check(status);
            return entries?.OfType<FileDirectoryInformation>() ?? [];
        }
        finally { Close(handle); }
    }

    public IReadOnlyList<BackupListing> List() => [.. Entries().Select(Listed).OfType<BackupListing>()];

    /// <summary>
    /// A file in the share's listing, or null for a folder, a name or size no backup has, or a link. A placeholder the share's
    /// host keeps online only can carry the reparse-point flag too (a cloud file is one); it is listed as online only
    /// rather than dropped, or the check would read an older backup in its place.
    /// </summary>
    internal static BackupListing? Listed(FileDirectoryInformation e)
    {
        var onlineOnly = BackupReadBack.IsOnlineOnly((System.IO.FileAttributes)e.FileAttributes);
        if ((e.FileAttributes & FileAttributes.Directory) != 0 || (e.FileAttributes & FileAttributes.ReparsePoint) != 0 && !onlineOnly || !BackupDestination.Segment(e.FileName) || e.EndOfFile < 0)
            return null;
        return new(e.FileName, e.EndOfFile, new DateTimeOffset(e.LastWriteTime.ToUniversalTime()), onlineOnly);
    }

    public void Download(BackupListing file, Stream output)
    {
        session.Begin(file.Bytes);
        if (!Read(file.Name, file.Bytes, output)) throw new BackupDestinationException("unavailable");
    }

    // Whether the file is exactly this long. It is never read past that, whatever the file server says.
    private bool Read(string name, long length, Stream output)
    {
        var handle = Open(name, AccessMask.GENERIC_READ);
        try
        {
            long offset = 0;
            while (true)
            {
                // At the end, one byte more is asked for, which a file of this length doesn't have.
                var most = (int)Math.Clamp(length - offset, 1, session.ReadSize);
                byte[]? bytes = null;
                var status = session.Ask(files => files.ReadFile(out bytes, handle, offset, most));
                if (status == NTStatus.STATUS_END_OF_FILE) return offset == length;
                session.Check(status);
                if (bytes is not { Length: > 0 }) return offset == length;
                if (bytes.Length > most || bytes.Length > length - offset) return false;
                output.Write(bytes);
                offset += bytes.Length;
            }
        }
        finally { Close(handle); }
    }

    private void Upload(string name, Stream input)
    {
        var handle = Open(name, AccessMask.GENERIC_WRITE, create: true);
        try
        {
            var buffer = new byte[session.WriteSize];
            long offset = 0;
            int length;
            while ((length = input.Read(buffer)) > 0)
            {
                var chunk = length == buffer.Length ? buffer : buffer[..length];
                var written = 0;
                session.Check(session.Ask(files => files.WriteFile(out written, handle, offset, chunk)));
                if (written != length) throw new BackupDestinationException("write");
                offset += written;
            }
            session.Check(session.Ask(files => files.FlushFileBuffers(handle)));
        }
        finally { Close(handle); }
    }

    public void Delete(string name)
    {
        session.Begin();
        Set(name, new FileDispositionInformation { DeletePending = true });
    }

    private void Rename(string from, string to) => Set(from, new FileRenameInformationType2 { FileName = PathOf(to), ReplaceIfExists = false });

    private void Set(string name, FileInformation change)
    {
        var handle = Open(name, AccessMask.DELETE);
        try { session.Check(session.Ask(files => files.SetFileInformation(handle, change))); }
        finally { Close(handle); }
    }

    public void Publish(string local, string name)
    {
        var temporary = BackupFolder.TemporaryPath(name);
        try
        {
            using var input = File.OpenRead(local);
            var expected = SHA256.HashData(input);
            input.Position = 0;
            session.Begin(2 * input.Length);
            Upload(temporary, input);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            if (!Read(temporary, input.Length, new WriteStream(hash.AppendData)) || !CryptographicOperations.FixedTimeEquals(expected, hash.GetHashAndReset()))
                throw new BackupDestinationException("write");
            Rename(temporary, name);
        }
        catch
        {
            try { Delete(temporary); } catch { /* A lost connection leaves only our temporary name; a later run sweeps it. */ }
            throw;
        }
    }

    public void Probe()
    {
        var name = ".message-link-check-" + Guid.NewGuid().ToString("N");
        var renamed = name + "-done";
        session.Begin();
        try
        {
            var bytes = RandomNumberGenerator.GetBytes(32);
            using var input = new MemoryStream(bytes);
            Upload(name, input);
            using var output = new MemoryStream();
            if (!Read(name, bytes.Length, output) || !bytes.AsSpan().SequenceEqual(output.ToArray())) throw new BackupDestinationException("write");
            Rename(name, renamed);
            Delete(renamed);
            _ = List();
        }
        catch { try { Delete(name); } catch { } try { Delete(renamed); } catch { } throw; }
    }

    public void Dispose() => session.Dispose();
}

/// <summary>A stream that only takes bytes, and hands them on.</summary>
internal sealed class WriteStream(Action<ReadOnlySpan<byte>> write) : Stream
{
    public override void Write(byte[] buffer, int offset, int count) => write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer) => write(buffer);
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
