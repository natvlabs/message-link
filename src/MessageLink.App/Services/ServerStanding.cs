using MessageLink.App.Services.Move;
using MessageLink.App.Services.Tailnet;
using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.App.Services;

/// <summary>
/// How this PC stands with its Message Link Server: the view Settings → Server is built from, whether this PC reaches the server and over which route and
/// path, the address last pasted, the Tailscale card, the "reach your server from anywhere" offer and the sign-in page Tailscale asks for. The window draws
/// what this reports and forwards clicks here; what it reads and does outside itself goes through an <see cref="IServerPlace"/>: this PC's
/// (<see cref="LiveServerPlace"/>) or, in Debug builds, the preview's sample data (<see cref="PreviewServerPlace"/>).
/// </summary>
internal sealed class ServerStanding(IServerPlace place, Action<string> log) : IDisposable
{
    private PastedServer? pasted;
    private int askingPath;
    private Uri? openedSignIn;
    private bool following;

    /// <summary>Not offered to a copy that is the client of a server on this PC (MESSAGELINK_PROTOCOL=local): that is a developer's arrangement with nothing to set here.</summary>
    public static bool Offered(ProtocolChoice mode) => mode.OwnServer || mode is not { Mode: HostingMode.Local, Remote: false };

    public bool IsOffered => Offered(place.Mode);

    /// <summary>What the last reading of the server said (none in the preview), for the Tailscale card and the Anywhere offer.</summary>
    public RemoteSettings? Settings { get; private set; }

    /// <summary>Direct or relayed, while the connection goes through Tailscale; null until the node has said.</summary>
    public string? Path { get; private set; }

    /// <summary>Where this PC's connection to the server it uses stands; null when it isn't a client of a server elsewhere.</summary>
    public ServerConnectionState? Connection => place.Connection;

    /// <summary>The route the connection to the server went over (home, the Tailscale app, this PC's node); null when there is none.</summary>
    public string? Route => place.Route;

    /// <summary>Raised from whatever thread saw this PC's Tailscale node or the finder change, once <see cref="Follow"/> has been called.</summary>
    public event Action? TailnetMoved;

    /// <summary>The screen's view, read now: the marker, and the server the environment or Settings names.</summary>
    public async Task<ServerView> ReadAsync()
    {
        var reading = await place.ReadAsync();
        Settings = reading.Settings;
        return reading.View;
    }

    /// <summary>A link pasted into the address (or the address typed over it): where it says the server answers on Tailscale, and as whom.</summary>
    public void Pasted(PastedServer? value)
    {
        pasted = value;
        if (value?.TailscaleUser is { } user) place.ServerAccount = user;
    }

    /// <summary>Where a pasted link said the server answers on Tailscale, while the address is still the pasted one.</summary>
    public TailnetRoute? PastedRoute(string address) =>
        pasted is { Tailnet: { } route } link && string.Equals(address.Trim(), link.Address, StringComparison.OrdinalIgnoreCase) ? route : null;

    /// <summary>Whether the screen shows the Tailscale card: never for a server the environment names or in sample data; the preview draws it signed out.</summary>
    public bool TailnetOffered(ServerView view) => !view.FromEnvironment && view.Page != ServerPage.OwnServer
        && place.TailnetAllowed;

    /// <summary>The Tailscale card as it stands now.</summary>
    public TailnetCard TailnetCardNow()
    {
        var saved = Settings is { Problem: null };
        if (place.Node is not { } node) return TailnetCard.Off(saved);
        var connection = TailnetCard.ConnectionWords(Connection is { IsConnected: true }, Route, Path);
        return new TailnetCard(node.Phase, node.Status, saved, place.Finding, place.FoundName, place.ServerAccount ?? pasted?.TailscaleUser, connection, node.Unreadable);
    }

    /// <summary>The state line under the card of a server elsewhere.</summary>
    public string RowWords(ServerConnectionState state) => TailnetCard.RowWords(state, Route, Path, place.Node?.Phase ?? TailnetPhase.Off, place.Finding);

    /// <summary>
    /// "Reach your server from anywhere" under the card of a server elsewhere (<paramref name="remote"/>, the card showing), until Tailscale is set up or the row is
    /// hidden; never while the saved server can't be read.
    /// </summary>
    public bool AnywhereOffered(bool remote, bool cardShown) => remote && cardShown && Settings is not { Problem: not null }
        && TailnetCard.AnywhereOffered(place.AnywhereHidden, place.TailnetAllowed, place.Node?.Phase, place.HasTailnetIdentity, Route);

    public void HideAnywhere()
    {
        place.HideAnywhere();
        log("server anywhere row hidden");
    }

    /// <summary>
    /// Direct or relayed, asked of the node while the connection goes through Tailscale; at most one question at a time, off the caller's thread. True when the
    /// answer changed <see cref="Path"/>, for the caller to draw.
    /// </summary>
    public async Task<bool> RefreshPathAsync()
    {
        if (Route != RemoteServer.RouteTailnet || place.Node is not { Phase: TailnetPhase.Running } node
            || (place.FoundRoute(Settings?.Fingerprint) ?? Settings?.Tailnet) is not { } route || Interlocked.Exchange(ref askingPath, 1) == 1) return false;
        try
        {
            var path = await Task.Run(() => node.AskPath(route));
            if (path == Path) return false;
            Path = path;
            return true;
        }
        catch (Exception failure) when (failure is TailnetCallException or OperationCanceledException) { return false; }
        finally { Volatile.Write(ref askingPath, 0); }
    }

    /// <summary>Follows this PC's Tailscale node from now on (<see cref="TailnetMoved"/>). True the first time, when the caller should <see cref="Dispose"/> this with its window.</summary>
    public bool Follow()
    {
        if (following) return false;
        following = true;
        place.TailnetChanged += Moved;
        return true;
    }

    private void Moved() => TailnetMoved?.Invoke();

    /// <summary>
    /// The node or the finder changed, on the window's thread: a sign-in that finished clears the request, and the sign-in page asked for opens once, not again for
    /// the same page.
    /// </summary>
    public void NoticeTailnet()
    {
        if (place.Node is not { } node) return;
        if (node.Phase == TailnetPhase.Running) place.SignInAsked = false;
        if (place.SignInAsked && node.Phase == TailnetPhase.NeedsLogin && node.Status?.SignInPage is { } page && page != openedSignIn)
        {
            openedSignIn = page;
            place.OpenTailnetPage(page);
        }
    }

    // ---- What the screen's buttons do ----

    public Task<ConnectResult> ConnectAsync(string address, string fingerprint, string code, CancellationToken cancellationToken) =>
        place.ConnectAsync(address, fingerprint, code, PastedRoute(address), cancellationToken);

    /// <summary>Ask to join: the server's owner approves this PC after matching the code the screen shows, and this PC's person types the finish code the server's owner is given.</summary>
    public Task<JoinResult> JoinAsync(string address, Action<string> showCode, Func<bool, CancellationToken, Task<string?>> finishCode, CancellationToken cancellationToken) =>
        place.JoinAsync(address, showCode, finishCode, PastedRoute(address), cancellationToken);

    public Task<AddressOutcome> ChangeAddressAsync(string typed) => place.ChangeAddressAsync(typed);

    public Task<ConnectResult> PairAgainAsync(string typed, CancellationToken cancellationToken) => place.PairAgainAsync(typed, cancellationToken, ConnectAsync);

    /// <summary>
    /// "Forget", once <paramref name="ask"/> (the screen's question) says yes: Message Link starts again without the server. What this PC holds for it goes only
    /// once nothing keeps the app from closing, so a refused restart leaves everything as it was. False when the person said no.
    /// </summary>
    public async Task<bool> ForgetAsync(Func<Task<bool>> ask)
    {
        if (!await ask()) return false;
        await place.RestartAsync(place.Forget);
        return true;
    }

    /// <summary>The page the request to join <paramref name="address"/> is approved on, where it may be opened (<see cref="ServerSetup.WhileJoining"/>).</summary>
    public void OpenJoinPage(string address)
    {
        if (ServerSetup.WhileJoining(address)?.Page is { } page) place.OpenJoinPage(page);
    }

    public void OpenTailnetPage(Uri page) => place.OpenTailnetPage(page);

    public void OpenServerPage() => place.OpenServerPage();

    /// <summary>The new address is used from the next start: this run's connection was made from the old one, and keeps trying it until then.</summary>
    public void Restart() => _ = place.RestartAsync();

    public void SignIn()
    {
        openedSignIn = null;
        place.SignInTailnet();
    }

    public void UseAnother()
    {
        openedSignIn = null;
        Path = null;
        _ = place.SignOutTailnetAsync(again: true);
    }

    /// <summary>"Sign out", once <paramref name="ask"/> (the screen's question) says yes.</summary>
    public async Task SignOutAsync(Func<Task<bool>> ask)
    {
        try
        {
            if (!await place.ConfirmSignOutAsync(ask)) return;
            Path = null;
            await place.SignOutTailnetAsync(again: false);
        }
        catch (Exception failure) { log($"tailnet sign out error={failure.GetType().Name}"); }
    }

    public void FindAgain() => place.FindAgain();

    /// <summary>How often, and how long apart, a server is looked for by its name: the list of devices fills in a moment after the sign-in.</summary>
    internal const int Looks = 5;
    internal static TimeSpan LookPause { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The server called <paramref name="name"/> on this PC's Tailscale network, before one is joined; null when there is none.</summary>
    public async Task<TailnetServer?> FindServerAsync(string name, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        TailnetServer? found = null;
        for (var look = 1; look <= Looks && found is not { Online: true }; look++)
        {
            if (look > 1) await Task.Delay(LookPause, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            try { found = TailnetFinder.Named(await place.PeersAsync(cancellationToken), name); }
            catch (TailnetCallException) { }
        }
        log($"tailnet server lookup outcome={(found is null ? "none" : found.Online ? "found" : "offline")}");
        return found;
    }

    public void Dispose()
    {
        if (following) place.TailnetChanged -= Moved;
    }
}

/// <summary>What this PC's Tailscale node is doing, read at once, and how to ask it the path to a route.</summary>
internal sealed record NodeReading(TailnetPhase Phase, TailnetStatus? Status, bool Unreadable, Func<TailnetRoute, Task<string>> AskPath);

/// <summary>What reading the server gave: the screen's view, and the settings it was built from (none in the preview).</summary>
internal sealed record ServerReading(ServerView View, RemoteSettings? Settings);

/// <summary>Where this PC keeps what it holds for its server, under its data root's Server folder: the saved server, this PC's key there and the certificate it was paired with.</summary>
internal sealed record ServerKeys(SavedServerStore Store, ClientToken Token, ServerBinding Binding)
{
    public static ServerKeys For(IStateProtector protector, string folder) =>
        new(new SavedServerStore(folder, protector), new ClientToken(folder, protector, RemoteServer.TokenFile), new ServerBinding(System.IO.Path.Combine(folder, RemoteServer.ServerFile), protector));
}

/// <summary>What <see cref="ServerStanding"/> reads and does outside itself.</summary>
internal interface IServerPlace
{
    ProtocolChoice Mode { get; }
    Task<ServerReading> ReadAsync();
    ServerConnectionState? Connection { get; }
    string? Route { get; }

    bool TailnetAllowed { get; }
    NodeReading? Node { get; }
    bool HasTailnetIdentity { get; }
    TailnetFind Finding { get; }
    string? FoundName { get; }
    string? ServerAccount { get; set; }
    bool SignInAsked { get; set; }
    TailnetRoute? FoundRoute(byte[]? pin);
    event Action? TailnetChanged;

    bool AnywhereHidden { get; }
    void HideAnywhere();

    Task<ConnectResult> ConnectAsync(string address, string fingerprint, string code, TailnetRoute? tailnet, CancellationToken cancellationToken);
    Task<JoinResult> JoinAsync(string address, Action<string> showCode, Func<bool, CancellationToken, Task<string?>> finishCode, TailnetRoute? tailnet,
        CancellationToken cancellationToken);
    Task<AddressOutcome> ChangeAddressAsync(string typed);
    Task<ConnectResult> PairAgainAsync(string typed, CancellationToken cancellationToken, Func<string, string, string, CancellationToken, Task<ConnectResult>> connect);
    void Forget();

    void OpenServerPage();
    /// <summary>Starts Message Link again, unless something keeps it from closing; <paramref name="first"/> runs once nothing does.</summary>
    Task RestartAsync(Action? first = null);
    void OpenJoinPage(Uri page);
    void OpenTailnetPage(Uri page);
    void SignInTailnet();
    Task<bool> ConfirmSignOutAsync(Func<Task<bool>> ask);
    Task SignOutTailnetAsync(bool again);
    void FindAgain();
    /// <summary>The other devices on this PC's Tailscale network.</summary>
    Task<IReadOnlyList<TailnetPeer>> PeersAsync(CancellationToken cancellationToken);
}
