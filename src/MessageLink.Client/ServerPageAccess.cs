using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.Client;

/// <summary>How a request to join is approved, as the joining device says it (<see cref="ServerPageAccess.WhileJoining"/>).</summary>
/// <param name="Page">The server's page at its requests to join, for the person to open; null when this device's browser may not reach it.</param>
/// <param name="Note">What to expect of the page, or where else to open it; null for a server on this machine.</param>
public sealed record JoinApproval(Uri? Page, string? Note)
{
    /// <summary>Whether the page may open with nobody asking for it: only for a server on this machine, where nothing on the network can answer for it.</summary>
    public bool OpensItself => Page is { IsLoopback: true };
}

/// <summary>The page of a server this device has pinned (<see cref="ServerPageAccess.SavedAsync"/>).</summary>
/// <param name="Page">The page to open; null when it may not be opened.</param>
/// <param name="Instead">What to say when it may not: what happened and what to do; null otherwise.</param>
public sealed record PinnedPage(Uri? Page, string? Instead);

/// <summary>
/// The page of a server, as a client opens or links it. The page asks for the server password, and a browser warns about the server's own certificate the first time
/// whoever answers, so a page at an address nobody has checked could be another computer's, collecting the password. The page of a server this device has pinned is
/// therefore given only once that certificate answers at the page's address (<see cref="SavedAsync"/>). While joining there is no pin to check: a person who typed the
/// address would type the same one into a browser, so the page there is linked for them to open, and opens by itself only on this machine
/// (<see cref="JoinApproval.OpensItself"/>). An address nobody typed is linked only on this machine.
/// </summary>
public static class ServerPageAccess
{
    /// <summary>The way in that needs no such browser: the line carries the server's fingerprint, so the device joins that server or none.</summary>
    public const string FirstDevice = "For your first device, use the join line from the server's page: Add a device, then PC. It carries the server's fingerprint.";

    /// <summary>How long the page's address has to answer the check before it counts as not answering.</summary>
    private static readonly TimeSpan CheckWait = TimeSpan.FromSeconds(5);

    /// <summary>Said in place of a pinned server's page when another certificate answers: a server set up again or restored with a new one has a way on, and nobody is sent to
    /// whoever else may be answering.</summary>
    public const string CertificateChanged = "The server's page wasn't opened because its certificate changed: forget this server and join it again only if the new fingerprint matches the one on the server, as Help (F1) shows.";

    /// <summary>Said when the address didn't answer, which says nothing about the certificate, or isn't the server's from here.</summary>
    public const string NotReached = "The server's page wasn't opened because this PC can't reach the server at its address. Open it from the server's network, or check that the server is running.";

    /// <summary>
    /// The page of a server this device has pinned, at <paramref name="section"/> when given. The pin is this device's own check of its connection. The browser knows nothing
    /// of it and checks the certificate separately, so the page is given only once the pinned certificate has just answered at the page's own address, by a TLS handshake that
    /// sends nothing after it. The connection's state alone can't tell: it moves on from a refusal when a later try fails otherwise or the app starts again, and it may be
    /// connected by another route. While it still says refused, the page stays shut.
    /// </summary>
    /// <param name="direct">The way straight to <paramref name="socket"/>, as a browser goes.</param>
    /// <param name="connection">Reads where this device's connection to that server at that address stands now; null when it has none.</param>
    public static async Task<PinnedPage> SavedAsync(Uri socket, byte[] pin, ServerRoute direct, Func<ServerConnectionState?> connection, string? section = null, TimeSpan? wait = null)
    {
        if (connection() is { Refusal: ServerRefusal.Certificate }) return new(null, CertificateChanged);
        var answer = await ServerDialer.AskAsync(direct, socket.IdnHost, pin, wait ?? CheckWait, CancellationToken.None).ConfigureAwait(false);
        // Read again: a refusal that came while the address was being checked keeps the page shut too.
        var state = connection();
        if (state is { Refusal: ServerRefusal.Certificate }) return new(null, CertificateChanged);
        return answer switch
        {
            ProbeAnswer.Pinned => new(PageAt(socket, section), null),
            // Connected to the server by another route, its certificate hasn't changed: away from home, its address there is another device's.
            ProbeAnswer.OtherCertificate when state is not { IsConnected: true } => new(null, CertificateChanged),
            _ => new(null, NotReached),
        };
    }

    /// <summary>What to do with the code a device asking to join shows, which follows it.</summary>
    public const string Approve = "On the server's page, choose Review and enter this code";

    /// <summary>
    /// What a device asking the server at <paramref name="socket"/> to let it in says while it waits. No page for a Tailscale address: Message Link reaches it through
    /// its own Tailscale, which the browser can't use.
    /// </summary>
    /// <param name="typed">The person gave this address, rather than being offered one the device found.</param>
    public static JoinApproval WhileJoining(Uri socket, bool typed)
    {
        if (TailnetAddresses.IsTailnetHost(socket.Host))
            return new(null, "Open the server's page on a device on your home network or one connected through the Tailscale app.");
        if (!typed && !socket.IsLoopback) return new(null, "Open that page in a browser where you've already signed in to it.");
        return new(PageAt(socket, "join"), socket.IsLoopback ? null : "Your browser may warn about the certificate the first time because your server creates its own.");
    }

    private static Uri PageAt(Uri socket, string? section) =>
        new UriBuilder("https", socket.Host, socket.Port) { Query = section is null ? "" : "section=" + Uri.EscapeDataString(section) }.Uri;
}
