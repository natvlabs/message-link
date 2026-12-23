namespace MessageLink.Server.Network;

/// <summary>
/// What one step of the page takes beyond the sign-in: the server password every time, unless it was typed a moment
/// ago, or none with the reason the sign-in is enough. Every path that takes a form declares one for each step it does
/// (<c>ServerPage.Routes.cs</c>), and there is no other way to make one, so a step can't be added without the choice.
/// </summary>
internal sealed class PasswordRule
{
    internal enum When
    {
        /// <summary>Always, past any grace and inside the first setup too.</summary>
        EveryTime,
        /// <summary>Always, except that the password chosen in the first setup stands for the steps setup leads through,
        /// until setup is finished or left.</summary>
        EveryTimeAfterSetup,
        /// <summary>Unless this sign-in typed it a moment ago.</summary>
        UnlessRecent,
        Never,
    }

    private PasswordRule(When asked, string word) => (Asked, Word) = (asked, word);

    public When Asked { get; }

    /// <summary>The step's word in the log; for a step that never asks, why the sign-in is enough.</summary>
    public string Word { get; }

    public static PasswordRule EveryTime(string step) => new(When.EveryTime, step);
    public static PasswordRule EveryTimeAfterSetup(string step) => new(When.EveryTimeAfterSetup, step);
    public static PasswordRule UnlessRecent(string step) => new(When.UnlessRecent, step);
    public static PasswordRule None(string why) => new(When.Never, why.Length > 0 ? why : throw new ArgumentException("A step without the password says why.", nameof(why)));
}

/// <summary>What a password sent for a step came to: the right one, a wrong one, one sent too soon after another to be
/// looked at, or none where it must be typed (a form drawn without the field, sent once the moment ran out), which is
/// asked for and isn't a wrong try.</summary>
internal enum PasswordTry { Right, Wrong, Paced, Missing }

/// <summary>
/// When a signed-in browser must type the server password again before a step (a phone code, a removal, an account
/// sign-in, the backup's password), and for how long typing it counts. One answer both draws a step's form (with its
/// field, or with none) and checks what that form sends, so the two cannot disagree.
/// </summary>
/// <para>
/// The session cookie is host-bound, not port-bound, so another service on the server's host can be sent it, and a
/// copied cookie alone must not hand over the server: a step that would says so by its <see cref="PasswordRule"/>. Not
/// asked again: a session that typed the password a moment ago (<see cref="Grace"/>, or while it is still in the first
/// setup) for the rules that allow it, and on the Windows server (<see cref="DesktopTrust"/>) a signed-in browser on
/// this PC, the PC's own user, whose session only the code from Message Link or the password could have made. A form is
/// decided once (<see cref="Decide"/>), and only a password typed and checked there starts a grace or gives a pass,
/// never a step let through without one. In memory only, so a restart asks again.
/// </para>
internal sealed class PasswordAgain(TimeProvider time) : IDisposable
{
    /// <summary>The most sessions remembered as having typed the password a moment ago.</summary>
    public const int MaxSessions = 1024;

    /// <summary>A step's form let through, made by <see cref="Decide"/> alone.</summary>
    public abstract class Approval
    {
        private protected Approval(string? session, bool typed) => (Session, Typed) = (session, typed);
        internal string? Session { get; }
        /// <summary>The password was typed on that form and is right; false for a step that didn't need it.</summary>
        public bool Typed { get; }
    }

    private sealed class Approved(string? session, bool typed) : Approval(session, typed);

    private readonly object gate = new();
    // Sessions that typed the password, and until when it stands for them.
    private readonly Dictionary<string, DateTimeOffset> typed = new(StringComparer.Ordinal);
    // The session that chose the password in the first setup, and until when setup's own steps take it as typed.
    private (string Session, DateTimeOffset Until)? setup;
    // Choices made over several pages whose password was typed on one of them (Pass). From when it was typed, not from
    // its last use: a page that looks again by itself would make a sliding one last for ever.
    private readonly PageGrants<string> passes = new(time, new GrantRules(TimeSpan.FromMinutes(10), Capacity: 64));

    /// <summary>How long the password, once typed, stands for the steps that ask for it again. Zero: every step
    /// asks.</summary>
    public TimeSpan Grace { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>A signed-in browser on this PC needs no password again
    /// (<see cref="NetworkServerOptions.DesktopTrust"/>).</summary>
    public bool DesktopTrust { get; set; }

    /// <summary>Whether <paramref name="session"/> (null: not signed in), from this PC or not, must type the password
    /// for a step with <paramref name="rule"/>.</summary>
    public bool Asks(string? session, bool onThisPc, PasswordRule rule) =>
        rule.Asked != PasswordRule.When.Never && (session is null || !(DesktopTrust && onThisPc || rule.Asked switch
        {
            PasswordRule.When.UnlessRecent => Recently(session) || SettingUp(session),
            PasswordRule.When.EveryTimeAfterSetup => SettingUp(session),
            _ => false,
        }));

    /// <summary>
    /// Decides one step's form, once: let through without the password where it isn't asked for (whatever the field
    /// held: the form drew none), or with <paramref name="presented"/> when <paramref name="check"/> finds it right,
    /// which starts the grace. Null when it may not go on, <paramref name="tried"/> saying why.
    /// </summary>
    public Approval? Decide(string? session, bool onThisPc, PasswordRule rule, string presented, Func<PasswordTry> check, out PasswordTry tried)
    {
        tried = PasswordTry.Right;
        if (!Asks(session, onThisPc, rule)) return new Approved(session, typed: false);
        tried = presented.Length == 0 ? PasswordTry.Missing : check();
        if (tried != PasswordTry.Right) return null;
        if (session is not null) Typed(session);
        return new Approved(session, typed: true);
    }

    /// <summary>The password signed <paramref name="session"/> in: the steps that allow it take it as given for
    /// <see cref="Grace"/> from here, as after a step it was typed for.</summary>
    public void SignedIn(string session) => Typed(session);

    /// <summary>The password chosen by <paramref name="session"/> in the first setup, which takes longer than the grace:
    /// for up to <paramref name="window"/>, until <see cref="SetupOver"/>, it stands for the steps that allow a grace
    /// and for the ones setup leads through.</summary>
    public void Chosen(string session, TimeSpan window)
    {
        var until = time.GetUtcNow() + window;
        lock (gate) setup = (session, until);
        Typed(session);
    }

    /// <summary>Setup finished or left by <paramref name="session"/>: what is left is the grace of the last password it
    /// typed.</summary>
    public void SetupOver(string session)
    {
        lock (gate)
            if (setup?.Session == session) setup = null;
    }

    private void Typed(string session)
    {
        if (Grace <= TimeSpan.Zero) return;
        var now = time.GetUtcNow();
        lock (gate)
        {
            foreach (var ended in typed.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToList()) typed.Remove(ended);
            if (typed.Count >= MaxSessions && !typed.ContainsKey(session)) typed.Remove(typed.MinBy(pair => pair.Value).Key);
            typed[session] = now + Grace;
        }
    }

    /// <summary>
    /// The password typed for one page of <paramref name="choice"/>, a choice made over several: what that choice's
    /// next pages and forms carry so it isn't asked for twice, good for ten minutes or until the choice is made
    /// (<see cref="Spend"/>). A random token for that session alone and never in its cookie, so a copied cookie doesn't
    /// bring it. Null for a step let through without the password.
    /// </summary>
    public string? Pass(string choice, Approval approval) => approval is { Typed: true, Session: { } session } ? passes.Issue(choice, session) : null;

    /// <summary>Whether <paramref name="pass"/> says the password was typed for <paramref name="choice"/> by
    /// <paramref name="session"/>.</summary>
    public bool Passed(string choice, string? session, string? pass) => session is not null && passes.TryPeek(pass, session, out var held) && held == choice;

    /// <summary>The choice <paramref name="pass"/> was given for is made, or given up: another one asks.</summary>
    public void Spend(string pass) => passes.Drop(pass);

    /// <summary>Forgets every pass (the server stopping).</summary>
    public void Dispose() => passes.Dispose();

    private bool Recently(string session)
    {
        var now = time.GetUtcNow();
        lock (gate) return typed.TryGetValue(session, out var until) && now < until;
    }

    private bool SettingUp(string session)
    {
        var now = time.GetUtcNow();
        lock (gate) return setup is { } chosen && chosen.Session == session && now < chosen.Until;
    }
}
