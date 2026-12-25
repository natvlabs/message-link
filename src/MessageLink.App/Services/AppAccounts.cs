using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Server.Backup;

namespace MessageLink.App.Services;

/// <summary>
/// Which accounts this app has, as they stand at this moment: the one answer behind what the window opens on, the welcome, the setup
/// pages, the empty list, Settings' first line, search, New chat, the list's filter and the notification options. Made each time it is
/// asked, never kept. No WinUI types, so the contract harness links this file.
/// </summary>
/// <remarks>
/// <para>The server's state says which accounts exist. This PC's own files (<paramref name="Saved"/>) answer only until its first state, and only on a PC that
/// runs its own server, whose sign-ins they are. On a PC that uses a server elsewhere nothing here knows before that state, which a server out of reach never
/// sends: "not known yet" (null) is an answer of its own, never "none".</para>
/// <para><paramref name="Listed"/> is the server's <c>accounts.list</c>: the first Google Messages account and every added account. The first Messenger, the
/// first Instagram, each Google Voice number and each Hermes profile are not in it; they come from their own states. A caller says which of them all it wants
/// by the list it asks for.</para>
/// </remarks>
/// <param name="Hermes">None from a server that does not run it.</param>
/// <param name="Server">The server's word for each account; null in a run without one (the native probes' synthetic services).</param>
/// <param name="Saved">What is signed in on this PC; null on a PC that uses a server elsewhere.</param>
internal sealed record AppAccounts(IReadOnlyList<ChatAccount> Listed, MessengerAccountState Messenger, InstagramAccountState Instagram,
    IReadOnlyList<GoogleVoiceAccountState> Voice, HermesAccountState Hermes, IProviderConnectionState? Server, SavedSignIns? Saved)
{
    /// <summary>Any account is connected. A Hermes profile counts once it is set up: it has no sign-in to wait for, and its conversation is there.</summary>
    public bool AnyConnected => Listed.Count > 0 || Messenger.Connected || Instagram.Connected || Voice.Any(account => account.Connected) || Hermes.Agents.Count > 0;

    /// <summary>Any account is set up, connected at this moment or not; null while that is not known yet.</summary>
    public bool? AnySetUp => AnyConnected ? true : ServerSays(_ => true) ?? Saved?.Any();

    /// <summary>
    /// The launch shows the conversation list without waiting for Google Messages, and keeps it when Google Messages can't connect. On a PC with its own
    /// server that takes another service, since with Google Messages alone Settings, where it is fixed, comes up instead. On a PC that uses a server elsewhere
    /// it takes only a server that hasn't said it has no account at all.
    /// </summary>
    public bool OpensOnList => Saved is null ? AnySetUp != false : ServerSays(scope => scope != ProviderScopes.Google) ?? Saved.OtherThanGoogle();

    // Whether any of these scopes is set up on the server; null before its first state.
    private bool? ServerSays(Func<string, bool> which) =>
        Server is { Scopes: { Count: > 0 } scopes } ? scopes.Any(scope => which(scope) && Server.IsConfigured(scope)) : null;

    /// <summary>The list's filter: every account connected, or signed in and not connected now.</summary>
    public IReadOnlyList<ChatAccount> Filters()
    {
        var accounts = Listed.ToList();
        if (Messenger.Connected || Messenger.Saved)
            accounts.Add(new(MessengerModels.Account, "Messenger", "Facebook Messenger", Messenger.Connected ? "Connected" : "Signed in", "", "messenger"));
        // Each Google Voice account is its own filter, so one number can be shown on its own.
        foreach (var voice in Voice.Where(account => account.Number is not null))
            accounts.Add(new(GoogleVoiceModels.Account(voice.Key), GoogleVoiceModels.Network, voice.Number!, voice.State, "", "gvoice"));
        // Instagram's own account id, so this row names the account it stands for: its identities are account-scoped. The id is not known
        // until the saved session has been read, on the first conversation load. Until then the row names no account, which is safe while
        // one account needs no filter of its own, and the next list has the real id.
        if (Instagram.Connected || Instagram.Saved)
            accounts.Add(new(Instagram.AccountId ?? "instagram:pending", InstagramIdentity.Network, "Instagram", Instagram.Connected ? "Connected" : "Signed in", "", "instagram"));
        // One each profile, under the profile's thread id: the list offers Hermes as a service, and each profile once there are two.
        accounts.AddRange(Hermes.Agents.Select(agent => new ChatAccount(HermesIds.Chat(agent.Name) + ":account", HermesIds.Network,
            HermesThreads.Title(agent), HermesThreads.StatusWord(agent.Status), "", "hermes")));
        return accounts;
    }

    /// <summary>The accounts New chat can start a conversation from: connected ones only, since each opens it through the service, and never
    /// Hermes, whose threads are its profiles.</summary>
    public IReadOnlyList<ChatAccount> StartsChats()
    {
        var accounts = Listed.ToList();
        if (Messenger.Connected) accounts.Add(new(MessengerModels.Account, "Messenger", "Facebook Messenger", "Connected", "", "messenger"));
        foreach (var voice in Voice.Where(account => account is { Connected: true, Number: not null }))
            accounts.Add(new(GoogleVoiceModels.Account(voice.Key), GoogleVoiceModels.Network, "Google Voice " + voice.Number, "Connected", "", "gvoice"));
        if (Instagram is { Connected: true, AccountId: { } instagram })
            accounts.Add(new(instagram, InstagramIdentity.Network, "Instagram", "Connected", "", "instagram"));
        return accounts;
    }

    /// <summary>The accounts the title bar's search looks for contacts in: those New chat starts from, but for the first Instagram account. Each lookup
    /// there is a request to Instagram, and this box is typed in for conversations and messages; New chat is where a person on Instagram is looked for.</summary>
    public IReadOnlyList<ChatAccount> FindsContacts() => [.. StartsChats().Where(account => account.Id != Instagram.AccountId)];
}

/// <summary>What this PC's own files say is signed in, connected or not: each service's first account (<see cref="ServiceSetup"/>) and the added ones.
/// Files that can't be read count as signed in: a screen for someone new, shown to someone who isn't, is the worse mistake.</summary>
internal sealed record SavedSignIns(Func<bool> Any, Func<bool> OtherThanGoogle)
{
    public static SavedSignIns Here { get; } = new(() => Read(() => ServiceSetup.Any || Added(google: true)), () => Read(() => ServiceSetup.OtherThanGoogle || Added(google: false)));

    private static bool Added(bool google) => ServerBackupAccounts.HasSessions(new(AppPaths.DataRoot, AppPaths.DataRoot), includeGoogle: google);

    private static bool Read(Func<bool> ask)
    {
        try { return ask(); }
        catch (Exception) { return true; }
    }
}
