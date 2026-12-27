using MessageLink.App.Services.Move;
using MessageLink.App.Services.Tailnet;
using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.App.Services;

/// <summary>What the window gives this PC's <see cref="LiveServerPlace"/>: the few things only it has, and stand-ins a check can set.</summary>
internal sealed class ServerPlaceHooks
{
    public required Func<IStateProtector> Protector { get; init; }
    /// <summary>The window's client of the server, when this PC is a client of a server elsewhere: where its connection stands; null otherwise.</summary>
    public Func<ServerConnectionState?> ClientConnection { get; init; } = () => null;
    /// <summary>Opens a page in this PC's browser; whether Windows took it.</summary>
    public Func<Uri, Task<bool>> Launch { get; init; } = _ => Task.FromResult(false);
    public Action OpenServerPage { get; init; } = () => { };
    /// <summary>Starts Message Link again; what it is given runs first, once nothing keeps the app from closing.</summary>
    public Func<Action?, Task> Restart { get; init; } = _ => Task.CompletedTask;
    public Action<string> Log { get; init; } = AppLog.Write;
    public string AppVersion { get; init; } = "dev";
    public Func<string> DeviceName { get; init; } = RemoteServer.DeviceName;
    public Func<string> DataRoot { get; init; } = () => AppPaths.DataRoot;
    /// <summary>Whether a sign-in is saved on this PC, which its own server would connect.</summary>
    public Func<bool> SignedInHere { get; init; } = SavedSignIns.Here.Any;
    public Func<string, string?> Variable { get; init; } = Environment.GetEnvironmentVariable;
    public Func<ProtocolChoice> Mode { get; init; } = () => ProtocolMode.Current;
    /// <summary>The routes to a server (<see cref="RemoteServer.DialerFor"/>, through this PC's node too while it runs).</summary>
    public Func<Uri, TailnetRoute?, ServerDialer?>? Dial { get; init; }
}

/// <summary>This PC's own standing with its server: its saved server, its connection, its Tailscale node and its preferences.</summary>
internal class LiveServerPlace(ServerPlaceHooks hooks) : IServerPlace
{
    protected ServerPlaceHooks Hooks => hooks;

    /// <summary>The one place connect, join, change address, pair again and forget find what this PC keeps for its server.</summary>
    public ServerKeys Keys() => ServerKeys.For(hooks.Protector(), Path.Combine(hooks.DataRoot(), "Server"));

    // Every connection made from the screen reaches the server over each of its routes: through this PC's node too, while it runs.
    private ServerDialer? Dial(Uri socket, TailnetRoute? route) =>
        hooks.Dial is { } dial ? dial(socket, route) : RemoteServer.DialerFor(socket, route, PcTailnet.Current, hooks.Log);

    private string Version => hooks.AppVersion;

    public ProtocolChoice Mode => hooks.Mode();

    public virtual async Task<ServerReading> ReadAsync()
    {
        var fromEnvironment = RemoteSettings.NamedByEnvironment(hooks.Variable);
        var saved = fromEnvironment ? null : await Keys().Store.ReadAsync();
        var settings = RemoteSettings.Resolve(hooks.Variable, () => saved);
        var root = hooks.DataRoot();
        return new(ServerSetup.ViewOf(MoveMarker.Read(root), settings, fromEnvironment, MessageLink.Server.LocalPageLink.ReadPort(root), hooks.SignedInHere()), settings);
    }

    public virtual ServerConnectionState? Connection => hooks.ClientConnection();
    public virtual string? Route => RemoteServer.ConnectedRoute;

    public virtual bool TailnetAllowed => PcTailnet.Allowed;
    public virtual NodeReading? Node => PcTailnet.Current is { } node ? new(node.Phase, node.Status, node.Unreadable, route => node.PathAsync(route.Name, route.NodeId)) : null;
    public virtual bool HasTailnetIdentity => TailnetNode.HasIdentity(PcTailnet.StateFolder);
    public TailnetFind Finding => PcTailnet.Finding;
    public string? FoundName => PcTailnet.FoundName;
    public string? ServerAccount { get => PcTailnet.ServerAccount; set => PcTailnet.ServerAccount = value; }
    public bool SignInAsked { get => PcTailnet.SignInAsked; set => PcTailnet.SignInAsked = value; }
    public TailnetRoute? FoundRoute(byte[]? pin) => PcTailnet.Found(pin);
    public virtual event Action? TailnetChanged { add => PcTailnet.Changed += value; remove => PcTailnet.Changed -= value; }

    public virtual bool AnywhereHidden => AppPreferences.AnywhereRowHidden;
    public virtual void HideAnywhere() => AppPreferences.HideAnywhereRow();

    // Never from the sample or the previews: invented conversations join no server, and a pasted real link must not register a device from one.
    public async Task<ConnectResult> ConnectAsync(string address, string fingerprint, string code, TailnetRoute? tailnet, CancellationToken cancellationToken)
    {
        if (hooks.Mode().Mode != HostingMode.Local) { hooks.Log("server connect refused reason=sample"); return new ConnectResult(ConnectOutcome.NotReached); }
        var keys = Keys();
        return await ServerSetup.ConnectAsync(address, fingerprint, code, keys.Store, keys.Token, keys.Binding, Version, hooks.DeviceName(), hooks.Log,
            cancellationToken: cancellationToken, tailnet: tailnet, dial: Dial);
    }

    public virtual async Task<JoinResult> JoinAsync(string address, Action<string> showCode, Func<bool, CancellationToken, Task<string?>> finishCode, TailnetRoute? tailnet,
        CancellationToken cancellationToken)
    {
        if (hooks.Mode().Mode != HostingMode.Local) { hooks.Log("server join refused reason=sample"); return new JoinResult(JoinOutcome.NotReached); }
        var keys = Keys();
        return await ServerSetup.JoinAsync(address, keys.Store, keys.Token, keys.Binding, Version, hooks.DeviceName(), hooks.Log, showCode, finishCode,
            cancellationToken: cancellationToken, tailnet: tailnet, dial: Dial);
    }

    public virtual Task<AddressOutcome> ChangeAddressAsync(string typed)
    {
        var keys = Keys();
        return ServerSetup.ChangeAddressAsync(typed, keys.Store, keys.Token, keys.Binding, hooks.Log, dial: Dial);
    }

    public virtual Task<ConnectResult> PairAgainAsync(string typed, CancellationToken cancellationToken, Func<string, string, string, CancellationToken, Task<ConnectResult>> connect)
    {
        var store = Keys().Store;
        var settings = RemoteSettings.Resolve(hooks.Variable, () => store.Read());
        return connect(ServerAdminWords.Address(settings.Socket) ?? "", ServerAdminWords.Fingerprint(settings.Fingerprint) ?? "", typed, cancellationToken);
    }

    /// <summary>
    /// The server's details go, and a PC that joined it uses its own server from its next start, which opens on the welcome, where a server can be joined
    /// again. That PC's record changes before the details go: having lost only those it would be refused at its next start (ProtocolMode.MovedNoServer), while
    /// details left behind are never read. A development folder that only named a server has no record to change. The copy of the server's rows (Replica)
    /// stays. Refused while a sign-in is saved here, which this PC's own server would start on beside the server that may use that account.
    /// </summary>
    public virtual void Forget()
    {
        if (hooks.SignedInHere()) throw new InvalidOperationException("A sign-in is saved on this PC.");
        var joined = OwnServerSwitch.Joined(MoveMarker.Read(hooks.DataRoot()));
        if (joined)
        {
            OwnServerSwitch.UseOwn(hooks.DataRoot(), DateTimeOffset.UtcNow);
            AppPreferences.MarkWelcomeDue();
        }
        try { Keys().Store.Forget(); }
        catch (Exception failure) when (joined && failure is IOException or UnauthorizedAccessException) { hooks.Log($"server setup details left error={failure.GetType().Name}"); }
        hooks.Log("server setup forgotten");
    }

    public virtual void OpenServerPage() => hooks.OpenServerPage();
    public virtual Task RestartAsync(Action? first = null) => hooks.Restart(first);

    public virtual void OpenJoinPage(Uri page) => _ = LaunchAsync(page, "server page open", "join", "join_refused");
    public virtual void OpenTailnetPage(Uri page) => _ = LaunchAsync(page, "tailnet page open", "opened", "refused");

    private async Task LaunchAsync(Uri page, string what, string opened, string refused)
    {
        try { hooks.Log($"{what} outcome={(await hooks.Launch(page) ? opened : refused)}"); }
        catch (Exception failure) { hooks.Log($"{what} error={failure.GetType().Name}"); }
    }

    public virtual void SignInTailnet() => PcTailnet.SignIn(hooks.Protector(), hooks.Log);
    public virtual Task<bool> ConfirmSignOutAsync(Func<Task<bool>> ask) => ask();
    public virtual Task SignOutTailnetAsync(bool again) => PcTailnet.SignOutAsync(again);
    public virtual void FindAgain() => PcTailnet.FindAgain();
    public virtual Task<IReadOnlyList<TailnetPeer>> PeersAsync(CancellationToken cancellationToken) =>
        PcTailnet.Current?.PeersAsync(cancellationToken) ?? Task.FromException<IReadOnlyList<TailnetPeer>>(new TailnetCallException("not_running"));
}
