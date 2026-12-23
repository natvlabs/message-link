using System.Net;
using System.Net.Sockets;
using SMBLibrary;
using SMBLibrary.Client;
using SMBLibrary.Client.Authentication;
using SMBLibrary.Services;

namespace MessageLink.Server.Backup;

/// <summary>How long and how much a file server may take. A transfer has to average half a megabit a second and end
/// within a day, and a folder's listing has to fit in memory. Only checks change these.</summary>
internal sealed record SmbLimits(int AnswerMilliseconds = 5000, double SettleSeconds = 120, long BytesPerSecond = 64 * 1024, long Overhead = 16 << 20)
{
    public TimeSpan Time(long bytes) => TimeSpan.FromSeconds(SettleSeconds + Math.Min((double)bytes / BytesPerSecond, TimeSpan.SecondsPerDay));
    /// <summary>What answering takes on the wire: the file, a listing's worth beside it, and room for headers.</summary>
    public long Bytes(long bytes) => bytes > long.MaxValue / 2 ? long.MaxValue : bytes + bytes / 4 + Overhead;
}

/// <summary>
/// One share of one file server, signed in to. It exists only once the file server has confirmed the account (never a
/// guest) and answered its first request after that, for the share, with proof that it knows the password, and only for a
/// share the file server holds itself. Every request for a file goes through <see cref="Ask"/>.
/// </summary>
internal sealed class SmbSession : IDisposable
{
    private sealed class Client(int answerMilliseconds) : SMB2Client(answerMilliseconds, true, false)
    {
        public bool Open(IPAddress address, int port) => Connect(address, SMBTransportType.DirectTCPTransport, port);
    }

    private static readonly TimeSpan ConnectWait = TimeSpan.FromSeconds(8);

    private readonly SmbLine line;
    private readonly Client client;
    private readonly SmbLimits limits;
    private readonly CancellationToken token;
    private readonly string host;
    private readonly SMB2FileStore store;

    private SmbSession(SmbLine line, string host, BackupDestination signIn, string share, SmbLimits limits, CancellationToken token)
    {
        (this.line, this.host, this.limits, this.token) = (line, host, limits, token);
        client = new(limits.AnswerMilliseconds);
        try
        {
            Begin();
            if (!client.Open(line.Address, line.Port)) throw new BackupDestinationException("unavailable");
            var account = new NTLMAuthenticationClient(signIn.Domain!, signIn.User!, signIn.Password!, "cifs/" + host, AuthenticationMethod.NTLMv2);
            var login = client.Login(account);
            // A refused sign-in, however the server words it: some answer a wrong password with access denied, which
            // would otherwise skip the 30-second hold.
            Check(login is NTStatus.STATUS_ACCESS_DENIED or NTStatus.STATUS_ACCOUNT_RESTRICTION or NTStatus.STATUS_PASSWORD_EXPIRED or NTStatus.STATUS_ACCOUNT_LOCKED_OUT
                or NTStatus.STATUS_PASSWORD_MUST_CHANGE or NTStatus.STATUS_INVALID_LOGON_HOURS ? NTStatus.STATUS_LOGON_FAILURE : login);
            if (line.Guest) throw new BackupDestinationException("unproven");
            line.RequireProof(account.GetSessionKey());
            // The first request the file server has to answer with proof.
            var tree = client.TreeConnect(share, out var status);
            if (line.Unproven) throw new BackupDestinationException("unproven");
            Check(status);
            // The library follows a DFS root's referrals to other servers, with this sign-in.
            store = tree as SMB2FileStore ?? throw new BackupDestinationException("dfs");
        }
        catch (Exception e)
        {
            Dispose();
            token.ThrowIfCancellationRequested();
            if (e is BackupDestinationException) throw;
            throw new BackupDestinationException("unavailable");
        }
    }

    public static SmbSession Open(BackupDestination signIn, string share, CancellationToken token, int port, SmbLimits limits)
    {
        try
        {
            var addresses = Dns.GetHostAddressesAsync(signIn.Server!, token).WaitAsync(ConnectWait, token).GetAwaiter().GetResult();
            var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.First();
            return new(SmbLine.Open(address, port, ConnectWait, token), address.ToString(), signIn, share, limits, token);
        }
        catch (Exception e) when (e is not BackupDestinationException)
        {
            token.ThrowIfCancellationRequested();
            throw new BackupDestinationException("unavailable");
        }
    }

    /// <summary>The shares the file server offers; for a session on its IPC$.</summary>
    public IReadOnlyList<string> Shares()
    {
        List<string>? shares = null;
        Check(Ask(files => { shares = ServerServiceHelper.ListShares(files, host, ShareType.DiskDrive, out var status); return status; }));
        return shares ?? [];
    }

    public int ReadSize => (int)Math.Clamp(client.MaxReadSize, 1, 65536);
    public int WriteSize => (int)Math.Clamp(client.MaxWriteSize, 1, 65536);

    /// <summary>Starts one operation that moves <paramref name="bytes"/>: it has the time and room that takes, and past
    /// either the session ends.</summary>
    public void Begin(long bytes = 0) => line.Allow(limits.Time(bytes), limits.Bytes(bytes));

    /// <summary>One request. Whatever goes wrong with the connection is a file server that didn't answer.</summary>
    public NTStatus Ask(Func<SMB2FileStore, NTStatus> request)
    {
        token.ThrowIfCancellationRequested();
        var status = NTStatus.STATUS_INVALID_SMB;
        // The library throws a plain Exception among others when the connection is gone or an answer makes no sense.
        try { status = request(store); }
        catch (Exception) { }
        token.ThrowIfCancellationRequested();
        return status;
    }

    public void Check(NTStatus status)
    {
        token.ThrowIfCancellationRequested();
        if (status != NTStatus.STATUS_SUCCESS) throw SmbBackupDestination.Refusal(status);
    }

    public void Dispose()
    {
        // Do not wait for a network logoff during shutdown; closing the socket ends the session.
        try { client.Disconnect(); } catch (Exception) { }
        line.Dispose();
    }
}
