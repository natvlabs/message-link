using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.Messenger;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// A Messenger mute set on another device shows here (received only), Settings says when the
// encrypted connection is down, and an existing ordinary group can be renamed and have people added or removed, each
// once, from a dialog that says everybody in the group sees it. Every conversation, person and moment is synthetic,
// and nothing here starts a helper or reaches an account.
internal static class MessengerGroupChecks
{
    public static async Task RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "MessageLink-messenger-group-" + Guid.NewGuid().ToString("N"));
        try
        {
            ModelMapping();
            await ServiceMuteReadAsync(Path.Combine(root, "reader"));
            await SetAsideStoreAsync(Path.Combine(root, "store"));
            EncryptedStatus();
            GroupChangeWords();
            await AccountGroupChangesAsync();
            SourceRules();
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    // The helper's chat shape carries the mute and the offered changes; the app maps them and nothing else.
    private static void ModelMapping()
    {
        var future = DateTimeOffset.UtcNow.AddHours(3).ToUnixTimeMilliseconds();
        var muted = JsonSerializer.Deserialize<MessengerChat>(
            $$"""{"id":"40","title":"Synthetic group","participants":[],"preview":"","at":"2026-10-04T00:00:00Z","unread":false,"group":true,"mutedUntil":{{future}},"canRename":true,"canAddMembers":true}""", Json)!;
        var mapped = MessengerModels.Map(muted);
        Check(mapped.ServiceMute is { Until: { } until } && until.ToUnixTimeMilliseconds() == future);
        Check(mapped.Capabilities is { RenameGroup: true, AddMembers: true, RemoveMembers: null, ReadReceipts: true });
        // The local mute is not the provider's to set: the mapped summary stays unmuted until the reader decides.
        Check(!mapped.IsMuted);
        Check(MessengerModels.Map(muted with { MutedUntil = -1 }).ServiceMute is { Until: null });
        Check(MessengerModels.Map(muted with { MutedUntil = 0 }).ServiceMute is null);
        Check(MessengerModels.ServiceMuteOf(long.MaxValue) is null);
        // A one-to-one never offers a group change, whatever a damaged answer says; a group that offers none stays
        // unknown.
        Check(MessengerModels.Map(muted with { Group = false }).Capabilities is { RenameGroup: null, AddMembers: null, RemoveMembers: null });
        Check(MessengerModels.Map(muted with { CanRename = false, CanAddMembers = false }).Capabilities is { RenameGroup: null, AddMembers: null, RemoveMembers: null });
        Check(ChatCapabilities.Unknown is { RenameGroup: null, AddMembers: null, RemoveMembers: null });
        // A group's line names who wrote it as its messages do (fb:<id>, the helper's name); never this account's own
        // line or a one-to-one's.
        var written = JsonSerializer.Deserialize<MessengerChat>(
            """{"id":"41","title":"Synthetic group","participants":[],"preview":"Synthetic words","at":"2026-10-28T00:00:00Z","unread":true,"group":true,"previewSender":"300","previewName":"Synthetic Writer"}""", Json)!;
        Check(MessengerModels.Map(written).Preview is { SenderId: "fb:300", SenderName: "Synthetic Writer" });
        Check(MessengerModels.Map(written with { PreviewOutgoing = true }).Preview is { SenderId: "", SenderName: null });
        Check(MessengerModels.Map(written with { Group = false }).Preview is { SenderId: "", SenderName: null });
        Console.WriteLine("PASS Messenger group: the helper's mute and offered group changes map onto the conversation, and nothing else does");
    }

    private static ChatSummary Chat(string id, ServiceMute? mute) => new(id, MessengerModels.Account, "Synthetic", "Messenger", "single",
        DateTimeOffset.UtcNow.AddMinutes(-5), 1, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown,
        [new("fb:200", "Synthetic person")], 2, ServiceMute: mute);

    private static async Task ServiceMuteReadAsync(string directory)
    {
        var tokens = new FakeTokens("synthetic-credential"); var profile = (await NotificationIdentity.ProfileAsync(tokens))!;
        var store = new LocalChatPreferenceStore(directory);
        var soon = DateTimeOffset.UtcNow.AddHours(1);
        var later = DateTimeOffset.UtcNow.AddHours(5);
        var source = new ListedChats()
        {
            Chats = [Chat("messenger:phone", new(null)), Chat("messenger:timed", new(soon)), Chat("messenger:ended", new(DateTimeOffset.UtcNow.AddMinutes(-1))),
                Chat("messenger:both", new(soon)), Chat("messenger:aside", new(null)), Chat("messenger:none", null)],
        };
        var reader = new LocalPreferenceChatReader(source, store, tokens);
        Check(await reader.GetChatAsync("messenger:phone") is { IsMuted: true, MutedUntil: null });
        Check(await reader.GetChatAsync("messenger:timed") is { IsMuted: true, MutedUntil: { } end } && end == soon);
        Check(await reader.GetChatAsync("messenger:ended") is { IsMuted: false, MutedUntil: null });
        Check(await reader.GetChatAsync("messenger:none") is { IsMuted: false });
        // Muted here as well: the longer of the two holds, and until turned off beats a moment.
        await store.SetMutedAsync(profile, "messenger:both", true, later);
        Check(await reader.GetChatAsync("messenger:both") is { IsMuted: true, MutedUntil: { } longer } && Math.Abs((longer - later).TotalMilliseconds) < 1);
        await store.SetMutedAsync(profile, "messenger:both", true, null);
        Check(await reader.GetChatAsync("messenger:both") is { IsMuted: true, MutedUntil: null });
        Console.WriteLine("PASS Messenger mute: a mute from another device shows muted, a timed one until its end, an ended one not at all, and a mute here still adds to it");

        // Unmuted here: set aside for as long as Messenger reports that same mute; a different one shows again.
        await store.SetAsideServiceMuteAsync(profile, "messenger:aside", new(null));
        Check(await reader.GetChatAsync("messenger:aside") is { IsMuted: false, MutedUntil: null });
        source.Chats = [.. source.Chats.Select(chat => chat.Id == "messenger:aside" ? chat with { ServiceMute = new(soon) } : chat)];
        Check(await reader.GetChatAsync("messenger:aside") is { IsMuted: true, MutedUntil: { } again } && again == soon);
        // Muting here again replaces the set-aside, as any mute does.
        await store.SetAsideServiceMuteAsync(profile, "messenger:aside", new(soon));
        Check(await reader.GetChatAsync("messenger:aside") is { IsMuted: false });
        await store.SetAsync(profile, "messenger:aside", ChatSetting.Muted, true);
        Check(await reader.GetChatAsync("messenger:aside") is { IsMuted: true, MutedUntil: null });
        Console.WriteLine("PASS Messenger mute: unmuting here sets the phone's mute aside on this PC only, until Messenger reports a different one");

        // No profile: nothing local applies, but what the service says still shows.
        var signedOut = new LocalPreferenceChatReader(source, store, new FakeTokens(null));
        Check(await signedOut.GetChatAsync("messenger:phone") is { IsMuted: true, IsPinned: false });
        Check(await signedOut.GetChatAsync("messenger:none") is { IsMuted: false });
        Console.WriteLine("PASS Messenger mute: with no profile the service's own mute still shows");
    }

    // The set-aside is the mute file itself, in the shape every build and the backup already read.
    private static async Task SetAsideStoreAsync(string directory)
    {
        var tokens = new FakeTokens("synthetic-credential"); var profile = (await NotificationIdentity.ProfileAsync(tokens))!;
        var store = new LocalChatPreferenceStore(directory);
        var mute = new ServiceMute(DateTimeOffset.FromUnixTimeMilliseconds(1_900_000_000_000));
        await store.SetAsideServiceMuteAsync(profile, "messenger:file", mute);
        var file = Path.Combine(directory, NotificationIdentity.Hash(profile + "\n" + "messenger:file") + "." + ChatSetting.Muted + ".json");
        Check(File.ReadAllText(file) == """{"Version":1,"Value":false,"Until":1900000000000}""");
        Check(await store.GetAsync(profile, "messenger:file") is { Muted: false, MutedUntil: null, ServiceMuteSetAside: 1_900_000_000_000 });
        await store.SetAsideServiceMuteAsync(profile, "messenger:file", new(null));
        Check(await store.GetAsync(profile, "messenger:file") is { Muted: false, ServiceMuteSetAside: -1 });
        // Unmuting with no service mute removes the file, set-aside and all.
        await store.SetMutedAsync(profile, "messenger:file", false, null);
        Check(!File.Exists(file) && await store.GetAsync(profile, "messenger:file") is { ServiceMuteSetAside: null });
        // A store that keeps no set-aside still unmutes its own.
        ILocalChatPreferences plain = new Plain();
        await plain.SetAsideServiceMuteAsync(profile, "x", mute);
        Check(((Plain)plain).Unmuted == "x");
        Console.WriteLine("PASS Messenger mute: the set-aside is the mute file with Value false and Until naming the mute, which older builds read as no mute");
    }

    private static readonly string[] DeveloperWords = ["helper", "Build.ps1", "ebuild", "library", "session", "browser-trust", "socket"];

    private static void EncryptedStatus()
    {
        Check(MessengerEncryptedStatus.Parse("ready", false) == MessengerEncryption.Ready);
        Check(MessengerEncryptedStatus.Parse("down", false) == MessengerEncryption.Down);
        Check(MessengerEncryptedStatus.Parse("connecting", false) == MessengerEncryption.Connecting);
        Check(MessengerEncryptedStatus.Parse("off", false) == MessengerEncryption.Off);
        Check(MessengerEncryptedStatus.Parse("device_gone", false) == MessengerEncryption.DeviceGone);
        // An older helper says only deviceGone; that still wins.
        Check(MessengerEncryptedStatus.Parse(null, true) == MessengerEncryption.DeviceGone);
        Check(MessengerEncryptedStatus.Parse(null, false) == MessengerEncryption.Unknown);
        Check(MessengerEncryptedStatus.Parse("ready", true) == MessengerEncryption.DeviceGone);

        // Turned on and not carrying anything is said plainly; turned off, or working, adds nothing.
        Check(MessengerEncryptedStatus.Problem(MessengerEncryption.Down, true) == MessengerEncryptedStatus.Down);
        Check(MessengerEncryptedStatus.Problem(MessengerEncryption.Off, true) == MessengerEncryptedStatus.Down);
        Check(MessengerEncryptedStatus.Problem(MessengerEncryption.Connecting, true) == MessengerEncryptedStatus.Connecting);
        Check(MessengerEncryptedStatus.Problem(MessengerEncryption.Ready, true) is null);
        Check(MessengerEncryptedStatus.Problem(MessengerEncryption.Unknown, true) is null);
        Check(MessengerEncryptedStatus.Problem(MessengerEncryption.Off, false) is null);
        Check(MessengerEncryptedStatus.Problem(MessengerEncryption.Down, false) is null);
        Check(MessengerEncryptedStatus.Problem(MessengerEncryption.DeviceGone, false) == MessengerEncryptedStatus.DeviceGone);
        Check(MessengerEncryptedStatus.Down.Contains("down", StringComparison.Ordinal) && MessengerEncryptedStatus.Down.Contains("can't send or receive", StringComparison.Ordinal));
        // Not every refusal is tried again, so the words promise nothing and say what the person can do.
        Check(!MessengerEncryptedStatus.Down.Contains("trying", StringComparison.Ordinal) && MessengerEncryptedStatus.Down.Contains("restart Messenger in Settings → Troubleshooting → Connection health", StringComparison.Ordinal));
        // The pill is not On while nothing is carried.
        Check(MessengerEncryptedStatus.Pill(MessengerEncryption.Ready) == ("On", true));
        Check(MessengerEncryptedStatus.Pill(MessengerEncryption.Unknown) == ("On", true));
        foreach (var state in new[] { MessengerEncryption.Down, MessengerEncryption.Off, MessengerEncryption.Connecting, MessengerEncryption.DeviceGone })
            Check(MessengerEncryptedStatus.Pill(state) is { Healthy: false, Label: not "On" });
        foreach (var sentence in Enum.GetValues<MessengerEncryption>().Select(MessengerEncryptedStatus.Description)
            .Concat([MessengerEncryptedStatus.Down, MessengerEncryptedStatus.Connecting, MessengerEncryptedStatus.DeviceGone]))
            Check(!DeveloperWords.Any(word => sentence.Contains(word, StringComparison.OrdinalIgnoreCase)) && !sentence.Contains('_'));
        // DescribeAsync and the Settings card read it, never a bare "Connected" line.
        var describe = Source(@"src\MessageLink.Backends\Services\Messenger\MessengerBackend.cs");
        Check(describe.Contains("MessengerEncryptedStatus.Problem(encrypted, EncryptionEnabled)", StringComparison.Ordinal));
        // Signed out: the switch and the keys stay, but nothing runs, so the card says a neutral Off
        // rather than a green On.
        Check(MessengerEncryptedStatus.Card(MessengerEncryption.Unknown, signedIn: false) == ("Off", null, MessengerEncryptedStatus.SignedOut)
            && MessengerEncryptedStatus.Card(MessengerEncryption.Ready, signedIn: true) == ("On", true, MessengerEncryptedStatus.Description(MessengerEncryption.Ready)));
        Check(!DeveloperWords.Any(word => MessengerEncryptedStatus.SignedOut.Contains(word, StringComparison.OrdinalIgnoreCase)));
        // What the card makes of it is ConnectionRows' (ConnectionRowChecks); the window hands it these words.
        Check(Source(@"src\MessageLink.App\MainWindow.Settings.cs").Contains("ConnectionRows.MessengerEncrypted(messenger, MessengerEncryptedStatus.Card)", StringComparison.Ordinal));
        Check(MessengerEncryptedStatus.DeviceGone.Contains("Sign in to Messenger again", StringComparison.Ordinal));
        // Settings has no button for it: a new sign-in on the server's page turns it on.
        Check(!Source(@"src\MessageLink.App\MainWindow.Settings.cs").Contains("MessengerEncryptedButton", StringComparison.Ordinal));
        Check(Source(@"helpers\Messenger\helper\main.go").Contains("\"encrypted\": encryptedNow", StringComparison.Ordinal));
        Console.WriteLine("PASS Messenger encrypted state: Settings says plainly when encrypted conversations are on but their connection is down, in fixed words");
    }

    private static void GroupChangeWords()
    {
        foreach (var confirmation in new[] { GroupChangeWording.RenameExplanation, GroupChangeWording.AddConfirm(["Ann", "Bo"], "Synthetic"),
            GroupChangeWording.RemoveConfirm("Ann", "Synthetic") })
            Check(confirmation.Contains("Everyone in the group will see", StringComparison.Ordinal));
        Check(GroupChangeWording.AddConfirm(["Ann", "Bo", "Cy"], "G").StartsWith("Ann, Bo and Cy will be added to “G”.", StringComparison.Ordinal));
        Check(GroupChangeWording.AddConfirmTitle(1) == "Add 1 person to the group?" && GroupChangeWording.AddConfirmTitle(3) == "Add 3 people to the group?");
        // Refused before or by Messenger is said to be; anything else may have happened and is never "failed".
        foreach (var code in new[] { "invalid_input", "unknown_chat", "login_required", "not_connected" })
            Check(!Change(code).OutcomeUnknown && Change(code).Message != MessengerGroupChanges.Unknown);
        foreach (var code in new[] { "change_uncertain", "upstream prose" })
            Check(Change(code).OutcomeUnknown && Change(code).Message == MessengerGroupChanges.Unknown);
        // The helper's own answers to a change (groupstate.go): Messenger's refusal, and its check that the group offers
        // the change, say nothing changed; an error or no answer may still mean it was made.
        foreach (var method in new[] { "ui.renameGroup", "ui.addGroupMembers", "ui.removeGroupMember" })
        {
            foreach (var code in new[] { "change_rejected", "not_allowed" })
                Check(Change(code, method) is { OutcomeUnknown: false } refused && refused.Message == MessengerGroupChanges.Explain(code).Text &&
                    refused.Message != MessengerGroupChanges.Unknown);
            Check(MessageLink.App.Services.Helpers.HelperErrorCodes.Sanitize("change_uncertain") == "change_uncertain" &&
                Change("change_uncertain", method) is { OutcomeUnknown: true, Message: MessengerGroupChanges.Unknown });
        }
        foreach (var failure in new Exception[] { new IOException("synthetic"), new TimeoutException() })
            Check(MessengerFailure.Failed(failure, MessengerGroupChanges.Explain, send: false) is { OutcomeUnknown: true, Message: MessengerGroupChanges.Unknown });
        // One that never reached the helper changed nothing.
        Check(!MessengerFailure.Failed(HelperConnection.Answered("ui.renameGroup", "request_cancelled"), MessengerGroupChanges.Explain, send: false).OutcomeUnknown);
        Check(MessengerGroupChanges.Unknown.Contains("Check the group in Messenger before trying again", StringComparison.Ordinal));
        foreach (var sentence in new[] { MessengerGroupChanges.Unknown, MessengerGroupChanges.NotHere, MessengerGroupChanges.OtherService,
            MessengerGroupChanges.Explain("change_rejected"), MessengerGroupChanges.Explain("invalid_input") })
            Check(!DeveloperWords.Any(word => sentence.Contains(word, StringComparison.OrdinalIgnoreCase)) && !sentence.Contains('_'));
        Console.WriteLine("PASS Messenger group: every confirmation says everyone in the group will see it, and an unanswered change is unknown, never failed");
    }

    // Both accounts have the same native group and participant ids. Each change must reach only its own helper.
    private static async Task AccountGroupChangesAsync()
    {
        await using var set = await MultipleAccountChecks.AccountSet.OpenAsync();
        var added = (await set.Pool.AddAsync("messenger")).MessengerOf()!;
        IGroupManagement groups = new DirectoryRouter(new ConversationOwners(set.Google, null!, set.Messenger, null!, set.Instagram))
            { Accounts = set.Pool };
        foreach (var (backend, other, self) in new[] { (set.Messenger, added, "1"), (added, set.Messenger, "2") })
        {
            var group = new MessengerChat("40", "Group", [new("200", "Ann", false, "200"), new(self, "Me", true, self)],
                "", DateTimeOffset.UnixEpoch, false, true, CanRename: true, CanAddMembers: true, CanRemoveMembers: true);
            var changes = new List<(string Method, JsonElement Parameters)>();
            backend.Helper.Launcher = new FakeHelper((method, parameters, _) =>
            {
                if (method is "ui.renameGroup" or "ui.addGroupMembers" or "ui.removeGroupMember") changes.Add((method, parameters));
                return Task.FromResult<object?>(method switch
                {
                    "hello" => new { protocol = 4 },
                    "session" => new { cookies = new { c_user = self } },
                    "ui.chats" => new[] { group, group with { Id = "41", CanRename = false }, group with { Id = "42", CanAddMembers = false },
                        group with { Id = "43", CanRemoveMembers = false }, group with { Id = "44", Group = false } },
                    "ui.renameGroup" when parameters.GetProperty("title").GetString() == "Unconfirmed" => throw new InvalidOperationException("change_uncertain"),
                    "ui.renameGroup" => new MessengerGroupChange(true, group with { Title = "New name" }),
                    "ui.addGroupMembers" or "ui.removeGroupMember" => new MessengerGroupChange(true, group),
                    _ => new { },
                });
            });
            await Within(backend.ConnectAsync(new() { ["c_user"] = self }));
            var chats = (await backend.GetChatsAsync()).Items;
            var chat = chats.Single(c => c.Id == backend.Models.Qualify("40"));
            var person = new ContactPerson(chat.AccountId, "fb:300", "Bo", null, null, null, false);
            await RefusedAsync(() => groups.RenameGroupAsync(backend.Models.Qualify("41"), "New name"), MessengerGroupChanges.NotHere);
            await RefusedAsync(() => groups.AddGroupMembersAsync(backend.Models.Qualify("42"), [person]), MessengerGroupChanges.NotHere);
            await RefusedAsync(() => groups.RemoveGroupMemberAsync(backend.Models.Qualify("43"), "fb:200"), MessengerGroupChanges.NotHere);
            foreach (var id in new[] { backend.Models.Qualify("44"), backend.Models.Qualify("45") })
            {
                await RefusedAsync(() => groups.RenameGroupAsync(id, "New name"), MessengerGroupChanges.NotHere);
                await RefusedAsync(() => groups.AddGroupMembersAsync(id, [person]), MessengerGroupChanges.NotHere);
                await RefusedAsync(() => groups.RemoveGroupMemberAsync(id, "fb:200"), MessengerGroupChanges.NotHere);
            }
            foreach (var id in new[] { other.Models.Qualify("40"), "instagram:synthetic:chat:40", "google-direct:40" })
                await RefusedAsync(() => backend.RenameGroupAsync(id, "New name"), MessengerGroupChanges.NotHere);
            await RefusedAsync(() => groups.RenameGroupAsync(chat.Id, ""), "Enter a group name.");
            await RefusedAsync(() => groups.RenameGroupAsync(chat.Id, new string('x', 101)));
            await RefusedAsync(() => groups.RemoveGroupMemberAsync(chat.Id, ""));
            await RefusedAsync(() => groups.AddGroupMembersAsync(chat.Id, []));
            await RefusedAsync(() => groups.AddGroupMembersAsync(chat.Id, [person, person with { Id = "300" }]));
            await RefusedAsync(() => groups.AddGroupMembersAsync(chat.Id, [person with { Id = self, IsSelf = true }]));
            await RefusedAsync(() => groups.AddGroupMembersAsync(chat.Id, [person with { CannotMessage = true }]));
            await RefusedAsync(() => groups.AddGroupMembersAsync(chat.Id, [person with { AccountId = "instagram:synthetic" }]));
            await RefusedAsync(() => groups.AddGroupMembersAsync(chat.Id, [person with { AccountId = other.Models.Account }]));
            await RefusedAsync(() => groups.AddGroupMembersAsync(chat.Id, [.. Enumerable.Range(300, 51).Select(id => person with { Id = id.ToString() })]));
            var member = person with { Id = "fb:200", Name = "Ann" };
            Check(groups.IsMember(chat, member) && !groups.IsMember(chat, person));
            await RefusedAsync(() => groups.AddGroupMembersAsync(chat.Id, [member]), GroupChangeWording.AlreadyMember(member).Text);
            Check(changes.Count == 0);

            var renamed = await groups.RenameGroupAsync(chat.Id, "New name");
            Check(renamed.Id == chat.Id && renamed.AccountId == chat.AccountId && renamed.Title == "New name");
            var removed = await groups.RemoveGroupMemberAsync(chat.Id, chat.Participants.Single(p => p.IsSelf != true).Id);
            Check(removed.Id == chat.Id && removed.AccountId == chat.AccountId);
            var updated = await groups.AddGroupMembersAsync(chat.Id, [person, person with { Id = "400", Name = "Cy" }]);
            Check(updated.Id == chat.Id && updated.AccountId == chat.AccountId);
            Check(changes.Select(c => c.Method).SequenceEqual(["ui.renameGroup", "ui.removeGroupMember", "ui.addGroupMembers"]));
            Check(changes.All(c => c.Parameters.GetProperty("chatId").GetString() == "40"));
            Check(changes[0].Parameters.GetProperty("title").GetString() == "New name");
            Check(changes[1].Parameters.GetProperty("personId").GetString() == "200");
            Check(changes[2].Parameters.GetProperty("personIds").EnumerateArray().Select(id => id.GetString()).SequenceEqual(["300", "400"]));

            changes.Clear();
            try
            {
                await groups.RenameGroupAsync(chat.Id, "Unconfirmed");
                throw new Exception("Messenger reported an uncertain rename as complete");
            }
            catch (SendException failure) when (failure.OutcomeUnknown && failure.Message == MessengerGroupChanges.Unknown) { }
            Check(changes.Single().Method == "ui.renameGroup");
        }
        Console.WriteLine("PASS Messenger group: each account changes only its own group by native ids and refuses unavailable changes before asking the helper");
    }

    private static async Task RefusedAsync(Func<Task> change, string? message = null)
    {
        try { await change(); }
        catch (SendException refusal) when (!refusal.OutcomeUnknown && (message is null || refusal.Message == message)) { return; }
        throw new Exception("Messenger accepted an unavailable group change");
    }

    // What the helper and the app hold to in source: the tasks, no retry, no mute sent, Instagram and Google never
    // offered.
    private static void SourceRules()
    {
        var helper = Source(@"helpers\Messenger\helper\groupstate.go");
        Check(helper.Contains("&socket.RenameThreadTask{ThreadKey: key, ThreadName: title, SyncGroup: 1}", StringComparison.Ordinal) &&
            helper.Contains("&socket.AddParticipantsTask{ThreadKey: key, ContactIDs: people, SyncGroup: 1}", StringComparison.Ordinal) &&
            helper.Contains("&socket.RemoveParticipantTask{ThreadID: key, ContactID: person}", StringComparison.Ordinal));
        Check(!Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "helpers", "Messenger", "helper"), "*.go")
            .Where(path => !path.EndsWith("_test.go", StringComparison.Ordinal))
            .Any(path => File.ReadAllText(path).Contains("MuteThreadTask", StringComparison.Ordinal)));
        var instagram = Source(@"src\MessageLink.Backends\Services\Instagram\InstagramModels.cs") + Source(@"src\MessageLink.Backends\Services\GoogleMessages\GoogleMessagesBackend.cs");
        Check(!instagram.Contains("RenameGroup", StringComparison.Ordinal) && !instagram.Contains("AddMembers", StringComparison.Ordinal));
        var window = Source(@"src\MessageLink.App\MainWindow.GroupManagement.cs");
        Check(window.Contains("if (groupChangeBusy) return;", StringComparison.Ordinal) && window.Contains("RemoteSearchRules.Idle", StringComparison.Ordinal));
        Console.WriteLine("PASS Messenger group: the helper sends the bridge's rename, add and remove tasks, never a mute, and no other service offers them");
    }
    private static string Source(string relative) => File.ReadAllText(Path.Combine(RepositoryRoot(), relative.Replace('\\', Path.DirectorySeparatorChar)));

    // What Messenger says when its helper answers a group change with the code, as the transport hands that answer over.
    private static SendException Change(string code, string method = "ui.renameGroup") =>
        MessengerFailure.Failed(HelperConnection.Answered(method,MessageLink.App.Services.Helpers.HelperErrorCodes.Sanitize(code)), MessengerGroupChanges.Explain, send: false);

    private static void Check(bool value) { if (!value) throw new Exception("Messenger group assertion failed"); }

    private sealed class Plain : ILocalChatPreferences
    {
        public string? Unmuted;
        public Task<LocalChatPreferences> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new LocalChatPreferences());
        public Task SetAsync(string profile, string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default)
        {
            if (setting == ChatSetting.Muted && !value) Unmuted = chatId;
            return Task.CompletedTask;
        }
    }
}
