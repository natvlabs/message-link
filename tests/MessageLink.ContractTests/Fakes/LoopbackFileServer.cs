using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using SMBLibrary;
using SMBLibrary.Authentication.GSSAPI;
using SMBLibrary.Authentication.NTLM;
using SMBLibrary.Server;
using FileAttributes = SMBLibrary.FileAttributes;

/// <summary>
/// A file server on loopback with one share, "backups", held in memory. It speaks SMB 2.1 or 3.0 without asking for
/// signing, as most home file servers do. <see cref="Answer"/> stands between it and the client, for what a machine on
/// the way could change.
/// </summary>
internal sealed class LoopbackFileServer : IDisposable
{
    public const string User = "invented", Password = "an invented share password";

    public enum SignIns
    {
        /// <summary>Knows the account and checks its password.</summary>
        Account,
        /// <summary>Lets anyone in as a guest.</summary>
        Guest,
        /// <summary>Says yes to anyone, and never as a guest, without knowing the password.</summary>
        Anyone,
    }

    private readonly Server server;
    private readonly Accounts accounts;
    private readonly TcpListener door = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    // Each client's connection, and the one made for it to the library's server.
    private readonly List<TcpClient> connections = [];

    public LoopbackFileServer(SignIns signIns = SignIns.Account, bool smb3 = false)
    {
        accounts = new(signIns);
        server = new(new SMBShareCollection { new FileSystemShare("backups", Files) }, new GSSProvider(accounts));
        // The library's server takes a port rather than choosing one.
        var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        server.Start(port, smb3);
        door.Start();
        _ = AcceptAsync(port);
    }

    public MemoryFiles Files { get; } = new();
    public int Port => ((IPEndPoint)door.LocalEndpoint).Port;

    /// <summary>What the client gets for each answer of the server's (an SMB message, without its length), in
    /// order.</summary>
    public Func<byte[], IEnumerable<byte[]>> Answer { get; set; } = message => [message];

    /// <summary>Signs a changed SMB 2.1 answer again, as only a server that knows the password could.</summary>
    public byte[] Sign(byte[] message)
    {
        message.AsSpan(48, 16).Clear();
        HMACSHA256.HashData(accounts.SessionKey, message).AsSpan(0, 16).CopyTo(message.AsSpan(48));
        return message;
    }

    private async Task AcceptAsync(int port)
    {
        try
        {
            while (true)
            {
                var client = await door.AcceptTcpClientAsync(stop.Token);
                var target = new TcpClient();
                lock (connections)
                {
                    connections.AddRange([client, target]);
                    // Accepted as Dispose ended: there is nobody after it to close these.
                    if (stop.IsCancellationRequested) { client.Dispose(); target.Dispose(); return; }
                }
                await target.ConnectAsync(IPAddress.Loopback, port, stop.Token);
                _ = PumpAsync(client, target, client, message => [message]);
                _ = PumpAsync(target, client, client, message => Answer(message));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    // Whichever side ends, only the client's end is closed here: the other waits for Dispose.
    private async Task PumpAsync(TcpClient from, TcpClient to, TcpClient client, Func<byte[], IEnumerable<byte[]>> pass)
    {
        try
        {
            var head = new byte[4];
            while (true)
            {
                await from.GetStream().ReadExactlyAsync(head, stop.Token);
                var message = new byte[head[1] << 16 | head[2] << 8 | head[3]];
                await from.GetStream().ReadExactlyAsync(message, stop.Token);
                foreach (var passed in pass(message))
                    await to.GetStream().WriteAsync((byte[])[0, (byte)(passed.Length >> 16), (byte)(passed.Length >> 8), (byte)passed.Length, .. passed], stop.Token);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) { }
        finally { client.Dispose(); }
    }

    // The library's server copies its list of connections without its lock when it stops, and one that closes meanwhile
    // leaves a null in the copy, which it then trips over. So none is closed before it has stopped.
    public void Dispose()
    {
        door.Stop();
        server.Stop();
        stop.Cancel();
        lock (connections) foreach (var connection in connections) connection.Dispose();
    }

    private sealed class Server(SMBShareCollection shares, GSSProvider signIns) : SMBServer(shares, signIns)
    {
        public void Start(int port, bool smb3) => Start(IPAddress.Loopback, SMBTransportType.DirectTCPTransport, port, false, true, smb3, null);
    }

    private sealed class Accounts(SignIns signIns)
        : IndependentNTLMAuthenticationProvider(user => signIns == SignIns.Guest ? user == "Guest" ? "" : null : user == User ? Password : null)
    {
        public byte[] SessionKey { get; private set; } = [];

        public override NTStatus Authenticate(object context, byte[] message)
        {
            var status = base.Authenticate(context, message);
            return signIns == SignIns.Anyone ? NTStatus.STATUS_SUCCESS : status;
        }

        public override object GetContextAttribute(object context, GSSAttributeName name)
        {
            if (name != GSSAttributeName.SessionKey) return base.GetContextAttribute(context, name);
            // A machine that doesn't know the password can only make a key up.
            return SessionKey = signIns == SignIns.Anyone ? RandomNumberGenerator.GetBytes(16) : (byte[])base.GetContextAttribute(context, name);
        }
    }

    /// <summary>The share's files, and the ways a file server can misbehave about them.</summary>
    public sealed class MemoryFiles : INTFileStore
    {
        private sealed record Handle(string Path);

        public readonly Dictionary<string, byte[]> Stored = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Reads never reach an end.</summary>
        public bool Endless { get; set; }
        /// <summary>The size listed for every file instead of its own.</summary>
        public long? ListedSize { get; set; }
        /// <summary>How long each read takes.</summary>
        public TimeSpan ReadTime { get; set; }
        /// <summary>The attributes a stored name is listed with, if not a plain file's, and what kind of reparse point it
        /// is.</summary>
        public Dictionary<string, (FileAttributes Attributes, uint Tag)> Marked { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>How many made-up files the listing holds besides the stored ones.</summary>
        public int Padding { get; set; }
        public int Changes { get; set; }

        public NTStatus CreateFile(out object handle, out FileStatus fileStatus, string path, AccessMask desiredAccess, FileAttributes fileAttributes, ShareAccess shareAccess,
            CreateDisposition createDisposition, CreateOptions createOptions, SecurityContext securityContext)
        {
            path = path.Trim('\\');
            fileStatus = FileStatus.FILE_OPENED;
            handle = new Handle(path);
            if (path.Length == 0) return NTStatus.STATUS_SUCCESS;
            if (createDisposition == CreateDisposition.FILE_CREATE)
            {
                Changes++;
                return Stored.TryAdd(path, []) ? NTStatus.STATUS_SUCCESS : NTStatus.STATUS_OBJECT_NAME_COLLISION;
            }
            return Stored.ContainsKey(path) ? NTStatus.STATUS_SUCCESS : NTStatus.STATUS_OBJECT_NAME_NOT_FOUND;
        }

        public NTStatus CloseFile(object handle) => NTStatus.STATUS_SUCCESS;

        public NTStatus ReadFile(out byte[] data, object handle, long offset, int maxCount)
        {
            if (ReadTime > TimeSpan.Zero) Thread.Sleep(ReadTime);
            var stored = Stored[((Handle)handle).Path];
            data = Endless ? new byte[maxCount] : offset >= stored.Length ? null! : stored.AsSpan((int)offset, (int)Math.Min(maxCount, stored.Length - offset)).ToArray();
            return data is null ? NTStatus.STATUS_END_OF_FILE : NTStatus.STATUS_SUCCESS;
        }

        public NTStatus WriteFile(out int numberOfBytesWritten, object handle, long offset, byte[] data)
        {
            Changes++;
            var path = ((Handle)handle).Path;
            Stored[path] = [.. Stored[path].AsSpan(0, (int)offset), .. data];
            numberOfBytesWritten = data.Length;
            return NTStatus.STATUS_SUCCESS;
        }

        public NTStatus QueryDirectory(out List<QueryDirectoryFileInformation> result, object handle, string fileName, FileInformationClass informationClass)
        {
            var now = DateTime.UtcNow;
            // Only the full listing has room for a reparse point's kind, where another file's extended attributes' size
            // goes (none here).
            QueryDirectoryFileInformation Entry(string name, long size, (FileAttributes Attributes, uint Tag) mark) => informationClass == FileInformationClass.FileFullDirectoryInformation
                ? new FileFullDirectoryInformation { FileName = name, EndOfFile = size, FileAttributes = mark.Attributes, EaSize = mark.Tag, LastWriteTime = now, CreationTime = now, LastAccessTime = now, ChangeTime = now }
                : new FileDirectoryInformation { FileName = name, EndOfFile = size, FileAttributes = mark.Attributes, LastWriteTime = now, CreationTime = now, LastAccessTime = now, ChangeTime = now };
            if (informationClass is not (FileInformationClass.FileDirectoryInformation or FileInformationClass.FileFullDirectoryInformation))
            {
                result = null!;
                return NTStatus.STATUS_NOT_SUPPORTED;
            }
            result = [Entry(".", 0, (FileAttributes.Directory, 0)),
                .. Stored.Select(file => Entry(file.Key, ListedSize ?? file.Value.Length, Marked.GetValueOrDefault(file.Key, (FileAttributes.Normal, 0u)))),
                .. Enumerable.Range(0, Padding).Select(i => Entry($"padding {i}", 1, (FileAttributes.Normal, 0)))];
            return NTStatus.STATUS_SUCCESS;
        }

        public NTStatus SetFileInformation(object handle, FileInformation information)
        {
            Changes++;
            var path = ((Handle)handle).Path;
            if (information is FileRenameInformationType2 renamed) Stored[renamed.FileName.Trim('\\')] = Stored[path];
            Stored.Remove(path);
            return NTStatus.STATUS_SUCCESS;
        }

        // The library's server asks for this one after each open.
        public NTStatus GetFileInformation(out FileInformation result, object handle, FileInformationClass informationClass)
        {
            result = new FileNetworkOpenInformation { FileAttributes = ((Handle)handle).Path.Length == 0 ? FileAttributes.Directory : FileAttributes.Normal };
            return NTStatus.STATUS_SUCCESS;
        }

        public NTStatus FlushFileBuffers(object handle) => NTStatus.STATUS_SUCCESS;
        public NTStatus LockFile(object handle, long byteOffset, long length, bool exclusiveLock) => NTStatus.STATUS_NOT_SUPPORTED;
        public NTStatus UnlockFile(object handle, long byteOffset, long length) => NTStatus.STATUS_NOT_SUPPORTED;
        public NTStatus SetFileSystemInformation(FileSystemInformation information) => NTStatus.STATUS_NOT_SUPPORTED;
        public NTStatus SetSecurityInformation(object handle, SecurityInformation securityInformation, SecurityDescriptor securityDescriptor) => NTStatus.STATUS_NOT_SUPPORTED;
        public NTStatus Cancel(object ioRequest) => NTStatus.STATUS_NOT_SUPPORTED;

        public NTStatus GetFileSystemInformation(out FileSystemInformation result, FileSystemInformationClass informationClass)
        {
            result = null!;
            return NTStatus.STATUS_NOT_SUPPORTED;
        }

        public NTStatus GetSecurityInformation(out SecurityDescriptor result, object handle, SecurityInformation securityInformation)
        {
            result = null!;
            return NTStatus.STATUS_NOT_SUPPORTED;
        }

        public NTStatus NotifyChange(out object ioRequest, object handle, NotifyChangeFilter completionFilter, bool watchTree, int outputBufferSize,
            OnNotifyChangeCompleted onNotifyChangeCompleted, object context)
        {
            ioRequest = null!;
            return NTStatus.STATUS_NOT_SUPPORTED;
        }

        public NTStatus DeviceIOControl(object handle, uint ctlCode, byte[] input, out byte[] output, int maxOutputLength)
        {
            output = null!;
            return NTStatus.STATUS_NOT_SUPPORTED;
        }
    }
}
