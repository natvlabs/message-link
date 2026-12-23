using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using SMBLibrary;
using SMBLibrary.SMB2;

namespace MessageLink.Server.Backup;

/// <summary>
/// The wire between SMBLibrary's client and one file server. The library connects to this line on loopback, never to
/// the file server itself, and nothing depends on the library's own checks of what it is sent. The line passes on only what
/// belongs: one answer for each request while signing in, then only answers made with the key both sides derive from the
/// account's password (<see cref="RequireProof"/>). The two exceptions carry nothing that is relied on: the last answer to
/// the sign-in comes before there is a key, and "still working on it", which is never signed, passes once for the request
/// in flight. It also bounds how long, and how much, the file server may send
/// (<see cref="Allow"/>).
/// </summary>
internal sealed class SmbLine : IDisposable
{
    // The library asks for at most 1 MiB at a time; the rest is room for headers.
    private const int MostInFrame = (1 << 20) + (1 << 16);
    private const ulong Unsolicited = ulong.MaxValue;

    private readonly object gate = new();
    private readonly TcpListener door = new(IPAddress.Loopback, 0);
    private readonly Socket server;
    private readonly CancellationTokenSource over;
    private Socket? library;
    private long allowance;
    private bool closed;

    // The request the library waits on (it sends one at a time), and whether the file server has asked for patience.
    private ulong? asked;
    private bool waited;
    // What the keys are made from: the version chosen, and for 3.1.1 the messages exchanged up to then.
    private SMB2Dialect dialect;
    private byte[] exchanged = new byte[SHA512.HashSizeInBytes];
    private Proof? proof;

    private SmbLine(Socket server, IPAddress address, CancellationToken token)
    {
        this.server = server;
        Address = new NamedLoopback(address.ToString());
        over = CancellationTokenSource.CreateLinkedTokenSource(token);
        door.Start(1);
        Port = ((IPEndPoint)door.LocalEndpoint).Port;
        over.Token.Register(Cut);
        _ = RunAsync();
    }

    /// <summary>Where the library connects. It names the file server's own address in what it asks for.</summary>
    public IPAddress Address { get; }
    public int Port { get; }

    /// <summary>The file server signed in a guest, or no one.</summary>
    public bool Guest { get; private set; }

    /// <summary>Once signed in, an answer came that wasn't made with the session's key, so the line was cut.</summary>
    public bool Unproven { get; private set; }

    public static SmbLine Open(IPAddress address, int port, TimeSpan wait, CancellationToken token)
    {
        var server = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(wait);
            server.ConnectAsync(new IPEndPoint(address, port), limit.Token).AsTask().GetAwaiter().GetResult();
            return new SmbLine(server, address, token);
        }
        catch { server.Dispose(); throw; }
    }

    /// <summary>From now on the file server gets this long and this many bytes; past either, the line is cut.</summary>
    public void Allow(TimeSpan time, long bytes)
    {
        Interlocked.Exchange(ref allowance, bytes);
        over.CancelAfter(time);
    }

    /// <summary>Signed in: from now on nothing passes that wasn't signed or encrypted with this session's key, but for one
    /// unsigned "still working on it" for the request in flight.</summary>
    public void RequireProof(byte[] sessionKey) { lock (gate) proof = new Proof(dialect, sessionKey, exchanged); }

    private async Task RunAsync()
    {
        try
        {
            var accepted = await door.AcceptSocketAsync(over.Token).ConfigureAwait(false);
            door.Stop();
            accepted.NoDelay = true;
            lock (gate)
            {
                library = accepted;
                if (closed) { accepted.Dispose(); return; }
            }
            await Task.WhenAny(PumpAsync(accepted, server, Asked), PumpAsync(server, accepted, Answered)).ConfigureAwait(false);
            // One side closed: the other is told in the ordinary way, so an answer already on its way still arrives.
            Close(abort: false);
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or InvalidOperationException) { Close(abort: true); }
    }

    // Frames are a zero, three bytes of length, then one SMB message.
    private async Task PumpAsync(Socket from, Socket to, Func<byte[], bool?> pass)
    {
        try
        {
            using var source = new NetworkStream(from);
            using var target = new NetworkStream(to);
            var head = new byte[4];
            while (true)
            {
                await source.ReadExactlyAsync(head).ConfigureAwait(false);
                var length = head[1] << 16 | head[2] << 8 | head[3];
                if (head[0] != 0 || length > MostInFrame || from == server && Interlocked.Add(ref allowance, -length) < 0) break;
                var message = new byte[length];
                await source.ReadExactlyAsync(message).ConfigureAwait(false);
                bool? passed;
                lock (gate)
                {
                    passed = pass(message);
                    if (passed is false && proof is not null) Unproven = true;
                }
                if (passed is null) continue;
                if (passed is false) break;
                await target.WriteAsync((byte[])[.. head, .. message]).ConfigureAwait(false);
            }
            Cut();
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
    }

    private bool? Asked(byte[] message)
    {
        // An encrypted request's number can't be read here, nor does it need to be: every answer to it is encrypted.
        var header = SMB2Header.IsValidSMB2Header(message) && message.Length >= SMB2Header.Length ? new SMB2Header(message, 0) : null;
        (asked, waited) = (header?.MessageID, false);
        if (proof is null && header is { Command: SMB2CommandName.Negotiate or SMB2CommandName.SessionSetup }) Exchanged(message);
        return true;
    }

    // Whether the library gets this message: null for one it never asked for, false for one that doesn't belong.
    private bool? Answered(byte[] message)
    {
        var plain = message;
        if (message.Length > SMB2TransformHeader.Length && SMB2TransformHeader.IsTransformHeader(message, 0))
        {
            if (proof?.Decrypt(message) is not { } decrypted) return false;
            plain = decrypted;
        }
        if (plain.Length <= SMB2Header.Length || !SMB2Header.IsValidSMB2Header(plain)) return false;
        var header = new SMB2Header(plain, 0);
        if (header.MessageID == Unsolicited) return null;
        SMB2Command answer;
        // A message the library fails to read can end the process too.
        try { answer = SMB2Command.ReadResponse(plain, 0); }
        catch (Exception) { return false; }
        // Both sides sign with one key, so a good signature alone doesn't make a message an answer.
        if (!header.IsResponse) return false;
        // "Still working on it" is never signed, so it passes once, for the request in flight. The library takes no more
        // from it than permission to send.
        if (plain == message && header.IsAsync && header.Status == NTStatus.STATUS_PENDING && answer is ErrorResponse)
        {
            if (header.MessageID != asked || waited) return null;
            waited = true;
            return true;
        }
        if (proof is null) return Joining(message, header, answer);
        if (plain == message && !proof.Signed(message)) return false;
        if (header.MessageID == asked) asked = null;
        return true;
    }

    // Before there is a key, only the answer to the request in flight passes, and once: the library keeps
    // whatever arrives for a later request.
    private bool Joining(byte[] message, SMB2Header header, SMB2Command answer)
    {
        if (header.MessageID != asked) return false;
        asked = null;
        if (answer is NegotiateResponse chosen)
        {
            dialect = chosen.DialectRevision;
            if (dialect is not (SMB2Dialect.SMB202 or SMB2Dialect.SMB210 or SMB2Dialect.SMB300 or SMB2Dialect.SMB302 or SMB2Dialect.SMB311)) return false;
            // The library signs on 3.1.1, and below it only when the server's answer asks for it; every SMB 2 server
            // answers a signed request signed. 3.1.1 mixes this answer into its keys, so it is never changed there.
            if (dialect != SMB2Dialect.SMB311) message[SMB2Header.Length + 2] |= (byte)SecurityMode.SigningRequired;
            Exchanged(message);
        }
        else if (answer is SessionSetupResponse joined)
        {
            if (header.Status == NTStatus.STATUS_MORE_PROCESSING_REQUIRED) Exchanged(message);
            else Guest = (joined.SessionFlags & (SessionFlags.IsGuest | SessionFlags.IsNull)) != 0;
        }
        return true;
    }

    private void Exchanged(byte[] message) => exchanged = SHA512.HashData([.. exchanged, .. message]);

    private void Cut() => Close(abort: true);

    // Cut: the library is told by a reset, which ends its wait at once rather than when the answer times out.
    private void Close(bool abort)
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
            door.Stop();
            if (abort && library is { } cut)
                try { cut.LingerState = new LingerOption(true, 0); }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
            library?.Dispose();
            server.Dispose();
        }
    }

    public void Dispose()
    {
        Cut();
        over.Dispose();
    }

    /// <summary>The library names the address it connects to as the file server, so loopback goes by the file server's
    /// own.</summary>
    private sealed class NamedLoopback(string name) : IPAddress(Loopback.GetAddressBytes())
    {
        public override string ToString() => name;
    }

    /// <summary>
    /// What only a machine that knows the account's password can make: a session's signatures and encrypted messages
    /// ([MS-SMB2] 3.1.4 and 3.1.5). The library offers AES-128 alone, with CCM for encryption and, from 3.0, CMAC for
    /// signing.
    /// </summary>
    private sealed class Proof
    {
        private const int SignatureAt = SMB2Header.SignatureOffset, SignatureLength = SMB2Header.SignatureLength, NonceLength = 11;
        private readonly byte[] signing;
        private readonly byte[]? decrypting;

        public Proof(SMB2Dialect dialect, byte[] session, byte[] exchanged)
        {
            signing = session;
            if (dialect < SMB2Dialect.SMB300) return;
            byte[] Key(ReadOnlySpan<byte> label, ReadOnlySpan<byte> context) => SP800108HmacCounterKdf.DeriveBytes(session, HashAlgorithmName.SHA256, label, context, 16);
            (signing, decrypting) = dialect == SMB2Dialect.SMB311 ? (Key("SMBSigningKey\0"u8, exchanged), Key("SMBS2CCipherKey\0"u8, exchanged))
                : (Key("SMB2AESCMAC\0"u8, "SmbSign\0"u8), Key("SMB2AESCCM\0"u8, "ServerOut\0"u8));
        }

        public bool Signed(byte[] message)
        {
            var signature = message.AsSpan(SignatureAt, SignatureLength);
            Span<byte> theirs = stackalloc byte[SignatureLength];
            signature.CopyTo(theirs);
            signature.Clear();
            var ours = decrypting is null ? HMACSHA256.HashData(signing, message) : Cmac(message);
            theirs.CopyTo(signature);
            return CryptographicOperations.FixedTimeEquals(theirs, ours.AsSpan(0, SignatureLength));
        }

        /// <summary>The message inside an encrypted one, or null when it wasn't made with this session's key.</summary>
        public byte[]? Decrypt(byte[] message)
        {
            if (decrypting is null) return null;
            var sealedPart = message.AsSpan(SMB2TransformHeader.Length);
            if (new SMB2TransformHeader(message, 0).OriginalMessageSize != sealedPart.Length) return null;
            var plain = new byte[sealedPart.Length];
            // Protocol id (4), signature (16), then the nonce and what follows it, which the signature covers.
            using var aes = new AesCcm(decrypting);
            try { aes.Decrypt(message.AsSpan(20, NonceLength), sealedPart, message.AsSpan(4, SMB2TransformHeader.SignatureLength), plain, message.AsSpan(20, SMB2TransformHeader.Length - 20)); }
            catch (CryptographicException) { return null; }
            return plain;
        }

        // AES-CMAC (RFC 4493), which .NET doesn't have.
        private byte[] Cmac(byte[] message)
        {
            using var aes = Aes.Create();
            aes.Key = signing;
            var zero = new byte[16];
            var mask = Doubled(aes.EncryptEcb(zero, PaddingMode.None));
            var last = (message.Length - 1) / 16 * 16;
            var block = new byte[16];
            message.AsSpan(last).CopyTo(block);
            if (message.Length - last < 16)
            {
                block[message.Length - last] = 0x80;
                mask = Doubled(mask);
            }
            var chained = last == 0 ? zero : aes.EncryptCbc(message.AsSpan(0, last), zero, PaddingMode.None).AsSpan(last - 16).ToArray();
            for (var i = 0; i < 16; i++) block[i] ^= (byte)(mask[i] ^ chained[i]);
            return aes.EncryptEcb(block, PaddingMode.None);
        }

        private static byte[] Doubled(byte[] value)
        {
            var doubled = new byte[16];
            for (var i = 0; i < 16; i++) doubled[i] = (byte)(value[i] << 1 | (i < 15 ? value[i + 1] >> 7 : 0));
            if ((value[0] & 0x80) != 0) doubled[15] ^= 0x87;
            return doubled;
        }
    }
}
