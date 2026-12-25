using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using MessageLink.App.Services;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Protocol;
using static SharedRig;

// Which accounts the Windows app has (AppAccounts), over the server's state as the client keeps it: what a launch opens on for each kind
// of PC and server, what counts as set up and as connected, and which accounts each list offers. And what this device lets go when the
// server says one is gone. Every account is invented.
internal static class AppAccountsChecks
{
    public static async Task RunAsync()
    {
        Launches();
        SetUpAndConnected();
        SavedHere();
        Lists();
        await TitleSearchAsync();
        Lacking();
        await RemovedAsync();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at AppAccountsChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private const string VoiceOne = "00000000000000aa", VoiceTwo = "00000000000000bb";
    private static readonly string AddedMessenger = new AccountNamespace(new string('1', 32)).Qualify("messenger:");
    private static readonly MessengerAccountState NoMessenger = new(false, false, false, MessengerEncryption.Unknown);
    private static readonly InstagramAccountState NoInstagram = new(false, false, null, null);
    private static readonly HermesAccountState OneAgent = new("http://assistant.invalid", [new HermesAgentState("default", null, "connected")]);
    private static readonly ChatAccount Google = new("google-direct:me", "Google Messages", "Google Messages", "Connected", "", "google");
    private static readonly SavedSignIns Nothing = new(() => false, () => false), GoogleOnly = new(() => true, () => false), Others = new(() => true, () => true);

    // The server's state for these scopes: the three every server names, not set up unless given, and any others given.
    private static ServerStateCache State(params (string Scope, AccountHealth Health)[] accounts) => State(older: false, null, accounts);
    private static ServerStateCache State(bool older, HermesAccountState? hermes, params (string Scope, AccountHealth Health)[] accounts)
    {
        var cache = new ServerStateCache();
        cache.Apply(Said(older, hermes, accounts));
        return cache;
    }
    // The same from a server that says these are its limits; none is a server that sent no word of them.
    private static ServerStateCache State(ServerLimits? limits, params (string Scope, AccountHealth Health)[] accounts)
    {
        var cache = new ServerStateCache();
        cache.Apply(Said(older: false, null, accounts) with { Limits = limits! });
        return cache;
    }
    private static ServerState Said(bool older, HermesAccountState? hermes, params (string Scope, AccountHealth Health)[] accounts)
    {
        var health = new[] { ProviderScopes.Google, ProviderScopes.Messenger, ProviderScopes.Instagram }.ToDictionary(scope => scope, _ => AccountHealth.NotSetUp);
        foreach (var (scope, now) in accounts) health[scope] = now;
        var scopes = health.Select(item => ScopeState.For(item.Key, item.Value))
            // An older server says no word for the health, only the flags.
            .Select(row => older ? row with { Health = null, Reason = null } : row).ToArray();
        return new ServerState(scopes, NoMessenger, NoInstagram, new(false, false, false, false, null, null, false), [], [], new(), new(), new(), Hermes: hermes);
    }

    private static AppAccounts Accounts(ServerStateCache? server, SavedSignIns? saved, IReadOnlyList<ChatAccount>? listed = null, MessengerAccountState? messenger = null,
        InstagramAccountState? instagram = null, IReadOnlyList<GoogleVoiceAccountState>? voice = null) =>
        new(listed ?? [], messenger ?? NoMessenger, instagram ?? NoInstagram, voice ?? [], server?.Hermes ?? HermesAccountState.None,
            server is null ? null : new Connections(server), saved);

    // The client's connection state over the cache, as the window reads it.
    private sealed class Connections(ServerStateCache state) : IProviderConnectionState
    {
        public bool AnyConnected => state.AnyConnected;
        public bool IsConnected(string chatId) => state.IsConnected(chatId);
        public bool IsScopeConnected(string scope) => state.IsScopeConnected(scope);
        public bool IsConfigured(string scope) => state.IsConfigured(scope);
        public AccountHealth Health(string scopeOrChatId) => state.Health(scopeOrChatId);
        public IReadOnlyList<string> Scopes => state.Scopes;
        public bool Lacks(string scopeOrChatId) => state.Lacks(scopeOrChatId);
    }

    // What the window opens on before, or without, Google Messages connecting.
    private static void Launches()
    {
        var stopped = AccountHealth.WaitsOnSignIn(AccountHealthReasons.SignedOut);
        var unheard = new ServerStateCache();
        var wrong = new List<string>();
        void Opens(string what, bool list, bool welcome, AppAccounts accounts)
        {
            if (accounts.OpensOnList != list) wrong.Add($"{what}: {(list ? "not the list" : "the list")}");
            if (FirstUse.WelcomeShows(welcomeDone: false, accounts.Saved?.Any(), sample: false) != welcome) wrong.Add($"{what}: {(welcome ? "no welcome" : "the welcome")}");
        }

        // A PC that runs its own server: nothing signed in is a new copy, before and after its server has said so.
        Opens("a new copy, before its server answers", list: false, welcome: true, Accounts(unheard, Nothing));
        Opens("a new copy, its server up", list: false, welcome: true, Accounts(State(), Nothing));
        Opens("its own server, Messenger saved, no answer yet", list: true, welcome: false, Accounts(unheard, Others));
        Opens("its own server, Google Messages alone, no answer yet", list: false, welcome: false, Accounts(unheard, GoogleOnly));
        Opens("its own server, Google Messages alone", list: false, welcome: false, Accounts(State((ProviderScopes.Google, AccountHealth.Reconnecting)), GoogleOnly));
        Opens("its own server, Messenger waiting on a sign-in", list: true, welcome: false, Accounts(State((ProviderScopes.Messenger, stopped)), Others));

        // A PC joined to a server elsewhere has none of its sign-ins, and no welcome.
        Opens("joined, the server out of reach", list: true, welcome: false, Accounts(unheard, null));
        Opens("joined, no Google Messages", list: true, welcome: false, Accounts(State((ProviderScopes.Messenger, AccountHealth.Connected)), null));
        Opens("joined, Instagram waiting on a sign-in", list: true, welcome: false, Accounts(State((ProviderScopes.Instagram, stopped)), null));
        Opens("joined, Google Voice alone", list: true, welcome: false, Accounts(State((ProviderScopes.Voice(VoiceOne), AccountHealth.Connected)), null));
        Opens("joined, an added account alone", list: true, welcome: false, Accounts(State((AddedMessenger, AccountHealth.Connected)), null));
        Opens("joined, Google Messages alone, its phone out of reach", list: true, welcome: false, Accounts(State((ProviderScopes.Google, AccountHealth.Reconnecting)), null));
        Opens("joined, Hermes alone", list: true, welcome: false, Accounts(State(older: false, OneAgent, (ProviderScopes.Hermes, AccountHealth.Connected)), null));
        Opens("joined, an older server with Messenger", list: true, welcome: false, Accounts(State(older: true, null, (ProviderScopes.Messenger, AccountHealth.Reconnecting)), null));
        Opens("joined, a server with no account", list: false, welcome: false, Accounts(State(), null));
        // Once heard, a server that goes out of reach has the accounts it last said.
        var lost = State((ProviderScopes.Messenger, AccountHealth.Connected));
        lost.MarkLost();
        Opens("joined, the server lost since", list: true, welcome: false, Accounts(lost, null));
        Check(wrong.Count == 0, string.Join("; ", wrong));
        Console.WriteLine("PASS A PC joined to a server opens on its conversations whichever services that server has, Hermes and older servers included, and when it can't be reached; a new copy opens on the welcome, and a server with no account asks for one");
    }

    private static void SetUpAndConnected()
    {
        // Not known yet is an answer of its own: a server out of reach never reads as nothing set up.
        Check(Accounts(new ServerStateCache(), null).AnySetUp is null, "a server that has said nothing");
        Check(Accounts(State(), null).AnySetUp == false && Accounts(new ServerStateCache(), Nothing).AnySetUp == false, "nothing set up");
        Check(Accounts(new ServerStateCache(), GoogleOnly).AnySetUp == true, "a new start of a PC with its own server");
        // The server's word replaces the files' once it has said anything.
        Check(Accounts(State(), Others).AnySetUp == false, "an account the server no longer has");
        Check(Accounts(State((ProviderScopes.Instagram, AccountHealth.Reconnecting)), null).AnySetUp == true, "set up, not connected");
        Check(Accounts(State((ProviderScopes.Voice(VoiceOne), new(AccountHealthState.GaveUp))), null).AnySetUp == true, "Google Voice, given up");
        // Hermes counts like any other: set up on its own, it ends the welcome and brings the setup pages.
        var hermes = Accounts(State(older: false, OneAgent, (ProviderScopes.Hermes, AccountHealth.Connected)), Nothing);
        Check(hermes.AnyConnected && hermes.AnySetUp == true, "Hermes alone");
        Check(!Accounts(State(older: false, HermesAccountState.None, (ProviderScopes.Hermes, AccountHealth.NotSetUp)), Nothing).AnyConnected, "a server that runs Hermes with no profile");
        Check(Accounts(null, null, messenger: new(true, true, false, MessengerEncryption.Off)).AnyConnected && Accounts(null, null, listed: [Google]).AnySetUp == true, "the samples, which have no server");
        // The setup pages are on their way from the moment an account is set up, or may be, so the tour waits for them.
        Check(FirstUse.TourHeldForSetup(true, true, armed: false, anySetUp: null) && FirstUse.TourHeldForSetup(true, true, armed: false, anySetUp: true), "the tour ahead of the setup pages");
        Console.WriteLine("PASS Set up and connected are the server's to say, Hermes included; before its first state a PC with its own server goes by its files and a joined one doesn't know yet");
    }

    // An added account alone, its service's first one removed since: its sign-in is in a folder of its own.
    private static void SavedHere()
    {
        var before = (Any: SavedSignIns.Here.Any(), Other: SavedSignIns.Here.OtherThanGoogle());
        foreach (var (service, google) in new[] { (Path.Combine("Messenger", "session.protected"), false), (Path.Combine("GoogleMessagesSpike", "session.protected"), true) })
        {
            var slot = AppPaths.Combine("ProviderAccounts", Guid.NewGuid().ToString("N"));
            var session = Path.Combine(slot, service);
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(session)!);
            try
            {
                File.WriteAllText(session, "invented");
                Check(SavedSignIns.Here.Any() && SavedSignIns.Here.OtherThanGoogle() == (before.Other || !google), "an added account saved on this PC, Google Messages=" + google);
            }
            finally { System.IO.Directory.Delete(slot, recursive: true); }
        }
        Check(SavedSignIns.Here.Any() == before.Any, "an account no longer saved");
        Console.WriteLine("PASS A sign-in saved on this PC counts whether its account is its service's first or an added one");
    }

    private static readonly MessengerAccountState MessengerOn = new(true, true, false, MessengerEncryption.Off), MessengerSaved = new(false, true, false, MessengerEncryption.Off);
    private static readonly InstagramAccountState InstagramOn = new(true, true, "instagram:1:account", "invented"), InstagramSaved = new(false, true, null, null);
    private static readonly GoogleVoiceAccountState[] VoiceNumbers = [new(VoiceOne, "+12025550101", "Connected", 3, true), new(VoiceTwo, "+12025550102", "Reconnecting", 1, false)];

    private static void Lists()
    {
        static string Ids(IReadOnlyList<ChatAccount> accounts) => string.Join(" ", accounts.Select(account => account.Id));
        var connected = Accounts(State(older: false, OneAgent), null, [Google], MessengerOn, InstagramOn, VoiceNumbers);
        Check(Ids(connected.Filters()) == $"google-direct:me messenger:me gvoice:{VoiceOne} gvoice:{VoiceTwo} instagram:1:account hermes:default:account", Ids(connected.Filters()));
        Check(Ids(connected.StartsChats()) == $"google-direct:me messenger:me gvoice:{VoiceOne} instagram:1:account", Ids(connected.StartsChats()));
        // Signed in and not connected: still a filter, and nothing starts from it.
        var saved = Accounts(State(), null, [], MessengerSaved, InstagramSaved, [VoiceNumbers[1]]);
        Check(Ids(saved.Filters()) == $"messenger:me gvoice:{VoiceTwo} instagram:pending", Ids(saved.Filters()));
        Check(saved.StartsChats().Count == 0, Ids(saved.StartsChats()));
        Console.WriteLine("PASS The filter offers every account signed in, connected or not, and Hermes's profiles; New chat offers the connected ones and never Hermes");
    }

    // ---- Title search ----

    // Answers contact lookups for each account and counts them. Messenger and Instagram answer over the network, as their backends say.
    private sealed class Directory : ISearchBackend, IContactBackend
    {
        public readonly ConcurrentDictionary<string, int> Asked = new();
        public readonly Dictionary<string, ContactPerson[]> People = [];
        public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<SearchHit>([], false, null, null));
        public Task<ContactOptions> GetContactOptionsAsync(string accountId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ContactOptions(true, true, "", RemoteSearch: accountId.StartsWith("messenger:", StringComparison.Ordinal) || accountId.StartsWith("instagram:", StringComparison.Ordinal)));
        public Task<IReadOnlyList<ContactPerson>> FindContactsAsync(string accountId, string query, CancellationToken cancellationToken = default)
        {
            Asked.AddOrUpdate(accountId, 1, (_, count) => count + 1);
            return Task.FromResult<IReadOnlyList<ContactPerson>>(People.GetValueOrDefault(accountId) ?? []);
        }
        public Task<ChatSummary> StartDirectAsync(ContactPerson contact, bool allowInvite, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private static async Task TitleSearchAsync()
    {
        var addedInstagram = new ChatAccount(new AccountNamespace(new string('2', 32)).Qualify("instagram:") + "2:account", "Instagram", "Instagram 2", "Connected", "", "instagram");
        var accounts = Accounts(State(), null, [Google, addedInstagram], MessengerOn, InstagramOn,
            [VoiceNumbers[0], VoiceNumbers[1] with { Connected = true }]);
        string one = "gvoice:" + VoiceOne, two = "gvoice:" + VoiceTwo;
        ContactPerson Person(string account, string id, string name, string? phone) => new(account, id, name, null, phone, null, false);
        var directory = new Directory();
        // Google Voice's contacts are its Google account's, so both numbers know the people the phone does.
        directory.People["google-direct:me"] = [Person("google-direct:me", "g1", "Robin Vale", "(202) 555-0111")];
        directory.People["messenger:me"] = [Person("messenger:me", "fb1", "Robin Marsh", null)];
        directory.People[one] = [Person(one, "v1", "Robin Vale", "+12025550111"), Person(one, "v2", "Robin Hale", "+12025550112")];
        directory.People[two] = [Person(two, "v1", "Robin Vale", "+12025550111"), Person(two, "v2", "Robin Hale", "+12025550112"), Person(two, "v3", "Robin Dale", "+12025550113")];

        var cache = new RemoteContactCache();
        async Task<string[]> Search(string text) =>
            [.. (await new UnifiedSearchViewModel(directory, directory, cache).SearchAsync(text, accounts.FindsContacts(), default)).Where(row => row.Contact is not null).Select(row => row.Title)];
        var found = await Search("robin");
        string Asked() => string.Join(" ", directory.Asked.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => $"{item.Key}={item.Value}"));
        Check(directory.Asked.GetValueOrDefault("messenger:me") == 1 && directory.Asked.GetValueOrDefault(one) == 1 && directory.Asked.GetValueOrDefault(two) == 1, "Messenger or Google Voice was not asked: " + Asked());
        // An added Instagram account was asked before, and is still. The first never was: each lookup is a request to Instagram.
        Check(!directory.Asked.ContainsKey("instagram:1:account") && directory.Asked.GetValueOrDefault(addedInstagram.Id) == 1, "title search asked Instagram: " + Asked());
        Check(found.SequenceEqual(["Robin Vale", "Robin Marsh", "Robin Hale", "Robin Dale"]) , string.Join(", ", found));
        // The same words again ask Messenger nothing, and one or two letters never do.
        await Search("robin");
        await Search("ro");
        Check(directory.Asked["messenger:me"] == 1 && directory.Asked[addedInstagram.Id] == 1 && !directory.Asked.ContainsKey("instagram:1:account"), Asked());
        Console.WriteLine("PASS Title search finds contacts on the first Messenger and every Google Voice number, each number once, with no request to Instagram it didn't make before and Messenger held to New chat's limits");
    }

    // Which conversations' accounts the server doesn't have: only by its own word, and never one it has but can't reach.
    private static void Lacking()
    {
        var stopped = AccountHealth.WaitsOnSignIn(AccountHealthReasons.SignedOut);
        IProviderConnectionState unheard = new Connections(new ServerStateCache());
        Check(!unheard.Lacks("messenger:1") && !unheard.Lacks(AddedMessenger + "1"), "before the server's first word");
        foreach (var older in new[] { false, true })
        {
            var cache = State(older, null, (ProviderScopes.Google, AccountHealth.Connected), (AddedMessenger, stopped), (ProviderScopes.Voice(VoiceOne), AccountHealth.Reconnecting),
                (ProviderScopes.Hermes, AccountHealth.NotSetUp));
            IProviderConnectionState server = new Connections(cache);
            void Holds(string when)
            {
                Check(!server.Lacks("google-direct:7") && !server.Lacks(AddedMessenger + "7") && !server.Lacks(ProviderScopes.Voice(VoiceOne) + "7"), $"{when}: an account it has, older={older}");
                Check(server.Lacks("messenger:7") && server.Lacks("instagram:7") && server.Lacks(ProviderScopes.Voice(VoiceTwo) + "7"), $"{when}: an account it doesn't, older={older}");
                // An added account never named, beside the first one it has: its own answer, not the first one's.
                Check(server.Lacks(new AccountNamespace(new string('2', 32)).Qualify("google-direct:7")), $"{when}: an added account it doesn't have, older={older}");
                // Hermes says the same while it can't read its settings; a merge names no one account.
                Check(!server.Lacks("hermes:default") && !server.Lacks("merged:one") && !server.Lacks("somewhere-new:1") && !server.Lacks(""), $"{when}: not an account's, older={older}");
            }
            Holds("connected");
            cache.MarkLost();
            Holds("out of reach");
        }
        // A service this server can't run at this start: it names none of its accounts, or names them as not set up, and has lost none.
        string voice = ProviderScopes.Voice(VoiceOne) + "7", google = "google-direct:7", instagram = "instagram:7", messenger = "messenger:7";
        string Added(string id) => new AccountNamespace(new string('3', 32)).Qualify(id);
        string Gone(ServerLimits? limits, params (string Scope, AccountHealth Health)[] accounts)
        {
            IProviderConnectionState server = new Connections(State(limits, accounts));
            return string.Join(" ", new[] { google, Added(google), messenger, Added(messenger), instagram, Added(instagram), voice }.Where(server.Lacks)
                .Select(id => (ConnectionScope.Of(id)!.Account is null || id == voice ? "" : "added ") + ConnectionScope.Of(id)!.Service.Name));
        }
        var wrong = new List<string>();
        void Lost(string what, string expected, string found) { if (found != expected) wrong.Add($"{what}: gone [{found}], not [{expected}]"); }
        const string all = "Google Messages added Google Messages Messenger added Messenger Instagram added Instagram Google Voice";
        Lost("a server that runs every service", all, Gone(new()));
        Lost("a server without its Chrome", all.Replace(" Google Voice", ""), Gone(new(VoiceAbsent: true)));
        Lost("a server without Google Messages", all.Replace("Google Messages added Google Messages ", ""), Gone(new(GoogleAbsent: true)));
        Lost("a server without Instagram", all.Replace(" Instagram added Instagram", ""), Gone(new(InstagramAbsent: true)));
        Lost("a server that sent no limits", "", Gone(null));
        // Restored from a backup, which has no sign-in in it: an added account is there, waiting to be signed in again.
        Lost("an added account not signed in yet", all.Replace(" added Messenger", ""), Gone(new(), (new AccountNamespace(new string('3', 32)).Qualify("messenger:"), AccountHealth.NotSetUp)));
        // A saved account whose service hasn't connected it yet, or whose helper can't start.
        foreach (var health in new[] { AccountHealth.Reconnecting, AccountHealth.GaveUp, stopped })
            Lost("a saved Messenger account that is " + health.State, all.Replace(" Messenger added", " added"), Gone(new(), (ProviderScopes.Messenger, health)));
        // A row left out says nothing of a service's first account, which every server names.
        var unnamed = new ServerStateCache();
        unnamed.Apply(Said(older: false, null) with { Scopes = [ScopeState.For(ProviderScopes.Google, AccountHealth.Connected)] });
        Lost("a server that names no Messenger", "", ((IProviderConnectionState)new Connections(unnamed)).Lacks(messenger) ? "Messenger" : "");
        Check(wrong.Count == 0, string.Join("; ", wrong));
        Console.WriteLine("PASS An account counts as gone from the server only by the server's word, an added one apart from its service's first, and never for a service that server can't run or says nothing of");
    }

    // An account the server says is gone leaves search on this device, whatever its helper was doing and whether or not anything else said so. One that is
    // signed out, reconnecting or out of reach stays, and so do the others.
    private static async Task RemovedAsync()
    {
        const string first = "messenger:1";
        var added = AddedMessenger + "1";
        var voice = ProviderScopes.Voice(VoiceOne) + "1";
        using var root = new Folder();
        using var host = new TestServer();
        using var client = new TestClient(host, root.Sub("a"), chats: new Listed([ProtocolSharedPreferenceChecks.Chat(first, "Messenger"),
            ProtocolSharedPreferenceChecks.Chat(added, "Messenger"), ProtocolSharedPreferenceChecks.Chat(voice, "Google Voice")]));
        await Until(() => client.ServerState.HasState, "the server's own first state");
        var told = new ConcurrentQueue<string>();
        void Say(params (string Scope, AccountHealth Health)[] accounts) => client.ServerState.Apply(Said(false, null, accounts));
        void SayWithout(ServerLimits limits, params (string Scope, AccountHealth Health)[] accounts) => client.ServerState.Apply(Said(false, null, accounts) with { Limits = limits });
        (string, AccountHealth) Has(string scope, AccountHealth? health = null) => (scope, health ?? AccountHealth.Connected);
        var voiceScope = ProviderScopes.Voice(VoiceOne);
        string Found() => string.Join(" ", new[] { first, added, voice }.Where(id => client.Composed.SearchCatalog.Chat(id) is not null).Select(id => id == first ? "first" : id == added ? "added" : "voice"));

        await client.Reader.GetChatsAsync();
        await Until(() => Found() == "first added voice", "the conversations in search");
        client.Composed.Accounts!.Changed += left => told.Enqueue(string.Join(" ", left));
        Say(Has(ProviderScopes.Messenger), Has(AddedMessenger), Has(voiceScope));
        Check(Found() == "first added voice" && told.SequenceEqual([""]), "the first word: " + Found() + " | " + string.Join(",", told));
        Say(Has(ProviderScopes.Messenger, AccountHealth.WaitsOnSignIn(AccountHealthReasons.SignedOut)), Has(AddedMessenger, AccountHealth.Reconnecting), Has(voiceScope, AccountHealth.GaveUp));
        client.ServerState.MarkLost();
        client.ServerState.Resubscribed(resync: false);
        Check(Found() == "first added voice" && told.Count == 1, "accounts that are only down: " + Found());
        // The server starts again without its Chrome: it names no number, and has lost none.
        SayWithout(new(VoiceAbsent: true), Has(ProviderScopes.Messenger), Has(AddedMessenger));
        Check(Found() == "first added voice" && told.Count == 1, "a service the server can't run at this start: " + Found() + " | " + string.Join(",", told));

        Say(Has(AddedMessenger), Has(voiceScope));
        Check(Found() == "added voice" && told.Last() == "messenger:", "the first account removed: " + Found() + " | " + told.Last());
        Say(Has(voiceScope));
        Check(Found() == "voice" && told.Last() == AddedMessenger, "the added account removed: " + Found());
        Say();
        Check(Found() == "" && told.Last() == voiceScope, "the Voice number removed: " + Found());
        // Signed in again, it is told as a change with nothing gone.
        Say(Has(ProviderScopes.Messenger, AccountHealth.Reconnecting));
        Check(told.Last() == "" && told.Count == 5, string.Join(",", told));
        Console.WriteLine("PASS An account the server says is gone leaves this device's search, one that is only down or out of reach stays");
    }

    private sealed class Listed(IReadOnlyList<ChatSummary> chats) : IChatReader
    {
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>(chats, false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chats.Single(chat => chat.Id == chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>([], false, null, null));
    }
}
