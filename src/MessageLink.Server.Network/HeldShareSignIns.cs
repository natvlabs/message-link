using MessageLink.Server.Backup;

namespace MessageLink.Server.Network;

/// <summary>
/// A file server's sign-in, typed once on the backup location's Connect (or taken from the share in use), held in
/// memory for the browser that typed it, under a random id, for ten minutes from its last use: the lists' links carry
/// the id, never the sign-in. A refused one keeps only its server and username, to type the password again; one ten
/// minutes unused goes even if its browser never comes back, so a password isn't kept for as long as the server runs
/// (the page's grant store, <see cref="PageGrants{T}"/>, which also compares ids and sessions in fixed time). It also
/// remembers whether the page's own password was typed for this choice, so the choice asks for it once.
/// </summary>
internal sealed class HeldShareSignIns(TimeProvider time)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>An id's length, as its links carry it.</summary>
    public const int IdLength = PageGrants<Held>.TokenLength;

    // A few at once, each its own browser's or tab's, so connecting on the phone doesn't end a list open on the PC;
    // past that the oldest goes.
    private const int Most = 8;

    // Refused: the file server refused it (or couldn't be reached to list), so its password is gone and it only fills
    // in Connect again. A request already past its lookup keeps the copy it took until it finishes; the service's
    // one-at-a-time hold still paces what it can do with it.
    internal sealed record Held(BackupDestination SignIn, bool Refused, bool Confirmed);

    private readonly PageGrants<Held> held = new(time, new GrantRules(Lifetime, Most, Sliding: true));

    /// <summary>Holds a sign-in for the browser of <paramref name="session"/>, its share and folder left out; the id
    /// its links carry. <paramref name="confirmed"/>: the page's password was typed for it.</summary>
    public string Hold(BackupDestination signIn, string? session, bool confirmed) =>
        held.Issue(new(signIn with { Share = "", Subfolder = "", Id = null }, Refused: false, confirmed), session);

    /// <summary>The sign-in held for the browser that typed it, its ten minutes starting again; another browser with
    /// the id has nothing, nor has a refused one.</summary>
    public BackupDestination? Use(string id, string? session) =>
        session is not null && held.TryUse(id, session, out var sign) && !sign.Refused ? sign.SignIn : null;

    /// <summary>What Connect fills in again after a refusal: the server, username and domain, never the password. A
    /// look only: its ten minutes run on as they were.</summary>
    public BackupDestination? Prefill(string id, string? session) =>
        session is not null && held.TryPeek(id, session, out var sign) ? sign.SignIn with { Password = null } : null;

    /// <summary>Whether the page's password was typed for this choice, in the browser of
    /// <paramref name="session"/>.</summary>
    public bool Confirmed(string id, string? session) => session is not null && held.TryPeek(id, session, out var sign) && sign.Confirmed;

    /// <summary>
    /// A refused sign-in's form sent again as <paramref name="typed"/>, which takes its place: the refused one is
    /// forgotten. Whether the page's password typed for it stands: only for the same account on the same server.
    /// </summary>
    public bool Retry(string id, string? session, BackupDestination typed)
    {
        if (session is null || !held.TryPeek(id, session, out var sign) || !sign.Refused) return false;
        held.Drop(id);
        static bool Same(string? one, string? other) => string.Equals(one ?? "", other ?? "", StringComparison.OrdinalIgnoreCase);
        return sign.Confirmed && Same(sign.SignIn.Server, typed.Server) && Same(sign.SignIn.User, typed.User) && Same(sign.SignIn.Domain, typed.Domain);
    }

    /// <summary>The page's password was typed for it now.</summary>
    public void Confirm(string id) => held.Change(id, sign => sign with { Confirmed = true });

    /// <summary>The file server refused it: its password goes, its server and username stay to fill in
    /// Connect.</summary>
    public void Refuse(string id) => held.Change(id, sign => sign with { SignIn = sign.SignIn with { Password = null }, Refused = true });

    /// <summary>Done with: a share chosen with it.</summary>
    public void Drop(string id) => held.Drop(id);

    /// <summary>Forgets every sign-in (the server stopping).</summary>
    public void Dispose() => held.Dispose();
}
