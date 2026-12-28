using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Storage;

// Somebody picked from a conversation carries the app's form of their id, and somebody found by a service's search the
// service's own. Both name one person to everything New chat and a group change ask, on Messenger and Instagram, and the
// helpers are given the service's own. The real router and backends run over stand-in helpers that note what they are
// asked. Nothing here starts a helper or contacts a service.
internal static class PickedPersonChecks
{
    private const string Added = "0123456789abcdef0123456789abcdef";
    private const string Account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";

    public static async Task RunAsync()
    {
        Naming();
        await PickedOnceAsync();
        await InstagramAsync();
        await MessengerAsync();
    }

    // The rule in Core is the backends' own naming turned round, for a first account and an added one.
    private static void Naming()
    {
        foreach (var slot in new[] { new AccountNamespace(), new AccountNamespace(Added) })
        {
            var instagram = new InstagramIdentity(Account, slot);
            var messenger = new MessengerAccountModels(slot);
            foreach (var (account, qualified) in new[] { (instagram.Account, instagram.Person("200")), (messenger.Account, MessengerModels.Person("200")) })
            {
                Check(qualified != "200" && PersonIds.Native(Person(account, qualified)).Id == "200");
                Check(PersonIds.Native(Person(account, "200")).Id == "200" && PersonIds.Native(Person(account, "")).Id == "");
            }
            // Another account's person is not this one's: left as it is, for the service to refuse.
            var other = new InstagramIdentity(new string('f', 64), slot).Person("200");
            Check(PersonIds.Native(Person(instagram.Account, other)).Id == other);
        }
        // Google's people are named by what its own services gave them.
        Check(PersonIds.Native(Person("google-direct:account", "fb:200")).Id == "fb:200");
        Console.WriteLine("PASS A picked person's id is the service's own whichever way they were found, on a first or an added account");
    }

    // In New chat somebody with a conversation, found by the service's search as well, is one row and joins the To line
    // once.
    private static async Task PickedOnceAsync()
    {
        foreach (var (account, network, qualified) in new[]
        {
            (new InstagramIdentity(Account).Account, "Instagram", new InstagramIdentity(Account).Person("200")),
            (MessengerModels.Account, "Messenger", MessengerModels.Person("200")),
        })
        {
            var chat = new ChatSummary("chat", account, "Ann", network, "single", DateTimeOffset.UtcNow, 0, false, false, false, false, null, null, [], null, null,
                ChatCapabilities.Unknown, [new("self", "Me", null, true), new(qualified, "Ann", null, false)], 2);
            var model = new NewChatViewModel(new Search(account), new FakeTokens(null), new Search(account), () => [chat]);
            model.SetAvailableAccounts([new(account, network, network, "Connected", "", "x")]);
            await model.SelectAllServicesAsync();
            await model.SearchLocalAsync("ann");
            var local = model.Rows.Single(row => !row.IsHeader).Destination!;
            Check(local is { PersonId: "200", Conversation: not null } && model.AddRecipient(local.Contact!), network);
            await model.SearchRemoteAsync("ann");
            Check(model.Rows.Count(row => row.Destination?.Name == "Ann") == 1, $"{network} lists the same person {model.Rows.Count(row => row.Destination?.Name == "Ann")} times");
            foreach (var contact in model.Contacts.ToArray()) model.AddRecipient(contact);
            Check(model.Participants.Select(person => person.Id).SequenceEqual(["200", "300"]), $"{network}'s To line holds {model.Participants.Count} people");
        }
        Console.WriteLine("PASS New chat lists somebody found in a conversation and by search once, and adds them once");
    }

    private static async Task InstagramAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-picked-instagram-" + Guid.NewGuid().ToString("N"));
        var asked = new List<(string Method, JsonElement Parameters)>();
        var chat = new InstagramChat("t1", "Ann", [new("1", "Me", Self: true), new("200", "Ann")], null, 2000, false, false, false, false, "inbox");
        var helpers = new FakeHelper((method, parameters, _) =>
        {
            lock (asked) asked.Add((method, parameters));
            return Task.FromResult<object?>(method switch
            {
                "hello" => new { protocol = 2 },
                "session" => new { accountKey = Account, seqID = 1 },
                "ui.chats" => new[] { chat },
                "ui.startDirect" => chat with { Id = "t2" },
                "ui.startDirectWithText" => new InstagramStartedChat(chat with { Id = "t3" }, "m1", 3000),
                "ui.createGroup" => new InstagramCreatedGroup(chat with { Id = "t4", Group = true }, "t4", true),
                _ => new { },
            });
        });
        try
        {
            var protector = new XorProtector();
            await using var backend = new InstagramBackend(protector, new Present(), new InstagramSessionStore(root, protector)) { Helper = { Launcher = helpers } };
            await backend.ConnectAsync(new() { ["ds_user_id"] = "101", ["sessionid"] = "synthetic" });
            var router = new DirectoryRouter(new ConversationOwners(null!, null!, null!, null!, backend, null, _ => { }));
            var ids = new InstagramIdentity(Account);
            ContactPerson Ann(string id) => Person(ids.Account, id);

            // A group of one person from a conversation and one from search, asked for once, by Instagram's own ids.
            Check((await router.CreateGroupAsync(ids.Account, [Ann(ids.Person("200")), Ann("300")], "Group")).Id == ids.Chat("t4"));
            Check(Texts(One(asked, "ui.createGroup"), "personIds").SequenceEqual(["200", "300"]), "Instagram was not given its own ids for a group");
            await SaysItsFileLimitAsync(router, backend, ids.Account, ids.Chat("t1"), 25L << 20);
            // The same person twice is refused before anything is asked.
            Check(await RefusedAsync(() => router.CreateGroupAsync(ids.Account, [Ann(ids.Person("200")), Ann("200")], "")));
            Check(asked.Count(call => call.Method == "ui.createGroup") == 1);

            // An open conversation is found by either form, so Instagram is not asked for it.
            foreach (var id in new[] { "200", ids.Person("200") })
                Check(router.FindDirectChat(Ann(id))?.Id == ids.Chat("t1") && (await router.StartDirectAsync(Ann(id), false)).Id == ids.Chat("t1"), "a conversation in the list was not found");
            Check(asked.All(call => call.Method != "ui.startDirect"));
            // One that is not in the list is asked for once, and a first message sent once, by Instagram's own id.
            await router.StartDirectAsync(Ann(ids.Person("300")), false);
            Check(One(asked, "ui.startDirect").GetProperty("personId").GetString() == "300");
            await router.StartDirectWithMessageAsync(Ann(ids.Person("300")), "Hello");
            Check(One(asked, "ui.startDirectWithText").GetProperty("personId").GetString() == "300");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        Console.WriteLine("PASS Instagram makes a group, opens a conversation and sends a first message by its own ids, each asked for once");
    }

    private static async Task MessengerAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-picked-messenger-" + Guid.NewGuid().ToString("N"));
        var asked = new List<(string Method, JsonElement Parameters)>();
        MessengerPerson[] people = [new("200", "Ann", false, "200"), new("1", "Me", true, "1")];
        var direct = new MessengerChat("200", "Ann", people, "", DateTimeOffset.UnixEpoch, false, false, DirectWith: "200");
        var group = new MessengerChat("40", "Group", people, "", DateTimeOffset.UnixEpoch, false, true, CanAddMembers: true, CanRemoveMembers: true);
        var helpers = new FakeHelper((method, parameters, _) =>
        {
            lock (asked) asked.Add((method, parameters));
            return Task.FromResult<object?>(method switch
            {
                "hello" => new { protocol = 4 },
                "session" => new { cookies = new { c_user = "1" } },
                "ui.chats" => new[] { direct, group },
                "ui.startDirect" => direct with { Id = "300", DirectWith = "300" },
                "ui.startGroup" => new MessengerCreatedGroup(group with { Id = "41" }, "41", true),
                "ui.addGroupMembers" or "ui.removeGroupMember" => new MessengerGroupChange(true, group),
                _ => new { },
            });
        });
        try
        {
            using var backend = new MessengerBackend(new XorProtector(), new ProviderAccountSlot(null, root)) { Helper = { Launcher = helpers } };
            await Within(backend.ConnectAsync(new() { ["c_user"] = "1" }));
            await Within(backend.GetChatsAsync());
            var router = new DirectoryRouter(new ConversationOwners(null!, null!, backend, null!, null!, null, _ => { }));
            ContactPerson Named(string id) => Person(MessengerModels.Account, id);

            Check((await router.CreateGroupAsync(MessengerModels.Account, [Named("fb:200"), Named("300")], "Group")).Id == "messenger:41");
            Check(Texts(One(asked, "ui.startGroup"), "personIds").SequenceEqual(["200", "300"]), "Messenger was not given its own ids for a group");
            await SaysItsFileLimitAsync(router, backend, MessengerModels.Account, "messenger:40", 25L << 20);
            Check(await RefusedAsync(() => router.CreateGroupAsync(MessengerModels.Account, [Named("fb:200"), Named("200")], "")));
            Check(asked.Count(call => call.Method == "ui.startGroup") == 1);

            // Somebody in the group already is refused by name in either form, and somebody new is added by Facebook's id.
            foreach (var id in new[] { "200", "fb:200" })
                Check(await RefusedAsync(() => router.AddGroupMembersAsync("messenger:40", [Named(id)])), $"somebody already in the group was offered to it as {id[..2]}");
            Check(asked.All(call => call.Method != "ui.addGroupMembers"));
            await router.AddGroupMembersAsync("messenger:40", [Named("fb:300")]);
            Check(Texts(One(asked, "ui.addGroupMembers"), "personIds").SequenceEqual(["300"]));
            await router.RemoveGroupMemberAsync("messenger:40", "fb:200");
            Check(One(asked, "ui.removeGroupMember").GetProperty("personId").GetString() == "200");
            foreach (var id in new[] { "200", "fb:200" })
                Check(router.IsMember(MessengerModels.Map(group), Named(id)) && !router.IsMember(MessengerModels.Map(group), Named("300")));

            foreach (var id in new[] { "200", "fb:200" })
                Check((await router.StartDirectAsync(Named(id), false)).Id == "messenger:200" && router.FindDirectChat(Named(id))?.Id == "messenger:200");
            await router.StartDirectAsync(Named("fb:300"), false);
            Check(One(asked, "ui.startDirect").GetProperty("personId").GetString() == "300");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
        Console.WriteLine("PASS Messenger makes a group, changes one and opens a conversation by Facebook's own ids, each asked for once");
    }

    // The file size a group is said to take before it is made is the one its conversations are held to.
    private static async Task SaysItsFileLimitAsync(IGroupBackend groups, IAttachmentBackend files, string account, string chatId, long most)
    {
        Check((await groups.GetGroupOptionsAsync(account)).FileBytesMaximum == most);
        foreach (var length in new[] { most, most + 1 })
            Check((await files.GetFilePermissionAsync(chatId, new("clip.mp4", "video/mp4", length, _ => Task.FromResult(Stream.Null)))).Allowed == (length == most), $"a file of {length} bytes");
    }

    private static ContactPerson Person(string account, string id) => new(account, id, "Ann", null, null, null, false);

    private static JsonElement One(List<(string Method, JsonElement Parameters)> asked, string method) => asked.Single(call => call.Method == method).Parameters;

    private static IEnumerable<string?> Texts(JsonElement parameters, string name) => parameters.GetProperty(name).EnumerateArray().Select(item => item.GetString());

    private static async Task<bool> RefusedAsync(Func<Task> act)
    {
        try { await act(); return false; }
        catch (SendException refused) { return !refused.OutcomeUnknown; }
    }

    // A service that searches over the network and answers with its own ids: Ann, who has a conversation, and Bo.
    private sealed class Search(string account) : IContactBackend, IGroupBackend
    {
        public Task<ContactOptions> GetContactOptionsAsync(string accountId, CancellationToken cancellationToken = default) => Task.FromResult(new ContactOptions(true, true, "Search.", RemoteSearch: true));
        public Task<IReadOnlyList<ContactPerson>> FindContactsAsync(string accountId, string query, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ContactPerson>>([Person(account, "200"), Person(account, "300") with { Name = "Annika" }]);
        public Task<ChatSummary> StartDirectAsync(ContactPerson contact, bool allowInvite, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<GroupOptions> GetGroupOptionsAsync(string accountId, CancellationToken cancellationToken = default) => Task.FromResult(new GroupOptions(true, $"Add people.", Maximum: 10, NameAllowed: true));
        public Task<ChatSummary> CreateGroupAsync(string accountId, IReadOnlyList<ContactPerson> people, string title, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Present : IAppPresence
    {
        bool IAppPresence.Present => true;
        public event Action<bool>? Changed { add { } remove { } }
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at PickedPersonChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
