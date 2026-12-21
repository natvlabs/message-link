using System.Globalization;
using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// The merged route: which member a merged conversation's text goes through and why, where the person last wrote, the
// last message sent, and the look further back through older pages. The window, its picker, Send's card and mlink all
// read this one answer. What the phone answers too is the table of cases in Fixtures/merged-route-cases.json, which its
// MergedRouteTest holds its own rule to; the rest is what only the PC does.
internal static class MergedRouteChecks
{
    private static readonly DateTimeOffset At = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly ChatSummary Google = Chat("google:pat", "Google Messages", 1);
    private static readonly ChatSummary Messenger = Chat("messenger:pat", "Messenger", 2);
    private static readonly ChatSummary Voice = Chat("gvoice:pat", "Google Voice", 3);
    private static readonly ChatSummary[] Routes = [Google, Messenger, Voice];

    public static async Task RunAsync()
    {
        await TableAsync();
        static bool Never(ChatSummary _) => false;
        MergedRoute? Choose(MergedConversation? group = null, IReadOnlyList<ChatSummary>? routes = null, Func<ChatSummary, bool>? signIn = null,
            IEnumerable<ChatMessage>? loaded = null) => MergedRoute.Choose(group, routes ?? Routes, signIn ?? Never, loaded ?? []);
        var plain = Group();
        var pinned = plain with { PinnedRoute = new(Voice.Id, At) };
        var chosen = plain with { SendingRoute = new(Messenger.Id, At.AddMinutes(10)) };
        bool VoiceWaits(ChatSummary chat) => chat.Id == Voice.Id;

        // A Send using choice holds over what is on screen: the merge's copy is ended by a newer incoming text
        // (EndsChoice), not the route's answer, which a service's clock ahead of this PC's would end at once. The phone
        // judges the end in its answer, so this is not in the table.
        Check(Choose(chosen, loaded: [Said(Google, "skewed", 11)], routes: [Google with { Preview = Said(Google, "p", 12) }, Messenger, Voice])
            is { Basis: MergedRouteBasis.Chosen, Chat.Id: "messenger:pat", Choice.ChatId: "messenger:pat" });
        // No choice is none to carry: the phone's rule is asked only about one there is.
        Check(MergedRoute.Carried(null, At, [], [Said(Voice, "added", 25)]) is null);
        // Nor does a member with no list preview move the time of one.
        Check(MergedRoute.ChoiceTime(At, [null]) == At);
        Console.WriteLine("PASS merged route: Send using holds until the merge itself ends it");

        // What mlink sends by at once, and what the window looks further back for.
        var previewed = new[] { Google with { Preview = Said(Google, "p", 20) }, Messenger with { Preview = Sent(Messenger, "o", 30) }, Voice };
        Check(Choose(pinned) is { Proven: true, FromPreviews: false } && Choose(plain, loaded: [Said(Google, "in", 20)]) is { Proven: true, FromPreviews: false });
        Check(Choose(pinned, routes: [Voice], signIn: VoiceWaits) is { Basis: MergedRouteBasis.PinnedOnly, Proven: true, FromPreviews: false });
        Check(Choose(plain, routes: [Google with { Preview = Said(Google, "p", 40) }, Messenger, Voice]) is { Basis: MergedRouteBasis.Previewed, Proven: true, FromPreviews: true });
        Check(Choose(plain, routes: previewed) is { Basis: MergedRouteBasis.NewestPreview, Proven: false, FromPreviews: true });
        Check(Choose(plain) is { Basis: MergedRouteBasis.MostRecent, Proven: false, FromPreviews: true });
        Console.WriteLine("PASS merged route: a member settled by a setting or where the person wrote is told from a guess");

        // Further back: a route from the previews waits for the older pages, which settle it by the person's newest
        // incoming message there.
        var reads = 0;
        MergedPages Pages(params Page<ChatMessage>[] pages) => (cursor, _) =>
        {
            reads++;
            return Task.FromResult(pages[int.Parse(cursor, System.Globalization.CultureInfo.InvariantCulture)]);
        };
        Page<ChatMessage> Older(int next, params ChatMessage[] items) => new(items, true, next.ToString(System.Globalization.CultureInfo.InvariantCulture), null);
        Page<ChatMessage> Last(params ChatMessage[] items) => new(items, false, null, null);
        Task<MergedRoute?> Back(MergedConversation group, IReadOnlyList<ChatSummary> routes, MergedPages pages, IReadOnlyList<ChatMessage>? loaded = null,
            Func<ChatSummary, bool>? signIn = null, string? cursor = "0") =>
            MergedRoute.ChooseAsync(group, routes, signIn ?? Never, loaded ?? [Sent(Messenger, "o", 30)], null, cursor, pages, CancellationToken.None);
        Check(Choose(plain, routes: previewed, loaded: [Sent(Messenger, "o", 30)])!.LooksBack([Sent(Messenger, "o", 30)]));
        Check(await Back(plain, previewed, Pages(Older(1, Sent(Google, "x", 18)), Last(Said(Messenger, "m", 15), Said(Voice, "v", 12))))
            is { Basis: MergedRouteBasis.Answered, Chat.Id: "messenger:pat", OlderUnread: false } && reads == 2);
        Check(await Back(plain, previewed, Pages(Last(Sent(Google, "x", 18)))) is { Basis: MergedRouteBasis.MostRecent, Chat.Id: "gvoice:pat" });
        // A page that can't be read, or one still refreshing, leaves the guess, said to be unchecked; so does one that
        // throws.
        Check(await Back(plain, previewed, Pages(new Page<ChatMessage>([], true, "1", null, Warning: "partial"))) is { Basis: MergedRouteBasis.NewestPreview, OlderUnread: true });
        Check(await Back(plain, previewed, Pages(new Page<ChatMessage>([], true, "1", null, IsRefreshing: true))) is { OlderUnread: true });
        Check(await Back(plain, previewed, (_, _) => throw new IOException("offline")) is { Basis: MergedRouteBasis.NewestPreview, OlderUnread: true });
        // Nothing older, a proven route, or a pin waiting on sign-in reads nothing.
        reads = 0;
        Check(await Back(plain, previewed, Pages(), cursor: null) is { Basis: MergedRouteBasis.NewestPreview, OlderUnread: false } &&
            await Back(plain, previewed, Pages(), loaded: [Said(Google, "in", 20)]) is { Basis: MergedRouteBasis.Answered } &&
            await Back(pinned, previewed, Pages()) is { Basis: MergedRouteBasis.Pinned } &&
            await Back(pinned, previewed, Pages(), signIn: VoiceWaits) is { WaitingPin.Id: "gvoice:pat", OlderUnread: false } && reads == 0);
        // A choice older than everything loaded: an incoming text after it further back ends it; one before it, or the
        // page reaching it, keeps it.
        var newerThanChoice = new[] { Sent(Messenger, "o1", 40), Sent(Messenger, "o2", 41) };
        Check(await Back(chosen, Routes, Pages(Last(Said(Google, "after", 15))), loaded: newerThanChoice) is { Basis: MergedRouteBasis.Answered, Chat.Id: "google:pat" });
        Check(await Back(chosen, Routes, Pages(Last(Said(Google, "before", 5))), loaded: newerThanChoice) is { Basis: MergedRouteBasis.Chosen });
        Check(await Back(chosen, Routes, Pages(Older(1, Sent(Google, "x", 9)), Last(Said(Google, "after", 15))), loaded: newerThanChoice) is { Basis: MergedRouteBasis.Chosen });
        Check(await Back(chosen, Routes, Pages(Last(Said(Google, "edit", 15) with { EditedAt = At.AddMinutes(16) })), loaded: newerThanChoice) is { Basis: MergedRouteBasis.Chosen });
        reads = 0;
        Check(await Back(chosen, Routes, Pages(), loaded: [Sent(Messenger, "o0", 9), .. newerThanChoice]) is { Basis: MergedRouteBasis.Chosen } && reads == 0);
        Console.WriteLine("PASS merged route looks further back for a route from the previews or an older choice, and says when it couldn't");
    }

    // The table's cases as the PC lives them: a merge its person made, with the pin and choice it holds, whose choice the
    // merge ends as it sees the loaded messages, then the route over what the merge says now.
    private static async Task TableAsync()
    {
        var path = Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "merged-route-cases.json");
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        JsonElement[] Table(string name) => file.RootElement.GetProperty(name).EnumerateArray().ToArray();
        var cases = Table("cases");
        var reached = new HashSet<MergedRouteBasis>();
        foreach (var item in cases)
        {
            TestKit.Only(item, "name pin choice members loaded sending expect");
            var differs = item.TryGetProperty("members", out var given) ? TestKit.Only(given, "google-direct:pat messenger:pat gvoice:pat").EnumerateObject().ToDictionary(m => m.Name, m => m.Value) : [];
            var members = new[] { Chat("google-direct:pat", "Google Messages", 1), Chat("messenger:pat", "Messenger", 2), Chat("gvoice:pat", "Google Voice", 3) }
                .Select(chat => Member(chat, differs.GetValueOrDefault(chat.Id))).ToArray();
            var loaded = Messages(item, "loaded");
            var choice = item.TryGetProperty("choice", out var made) ? new ManualSendingRoute(Word(TestKit.Only(made, "member at"), "member")!, Minute(made, "at")) : null;
            var merges = new MergedConversations(new PrivateState(new MemoryState(), new FakeTokens(TestKit.LocalKey)));
            var id = await merges.MergeAsync("Pat", members);
            await merges.SetAsync(id, group => group with
            {
                PinnedRoute = Word(item, "pin") is { } pin ? new(pin, At) : null,
                SendingRoute = choice
            });
            await merges.ObserveIncomingMessagesAsync(id, loaded);
            var sending = List(item, "sending").Select((send, i) => new OutgoingMessage("local:" + i, Word(TestKit.Only(send, "on at refused"), "on")!, "hi", Minute(send, "at"),
                Flag(send, "refused") ? OutgoingState.Rejected : OutgoingState.Pending));
            var route = MergedRoute.Choose(merges.Find(id), [.. merges.Members(id).Where(m => !MergedConversations.IsCall(m) && !m.IsReadOnly)],
                chat => Flag(differs.GetValueOrDefault(chat.Id), "waits"), loaded, sending);
            if (route is not null) reached.Add(route.Basis);
            var had = route is null ? "no route" : Answer(route.Chat.Id, route.Basis.ToString(), route.WaitingPin?.Id, route.Heard?.Id,
                route.LastSent is { } sent ? (sent.ChatId, sent.At, sent.Message?.Id) : null, route.Choice);
            // The choice comes with the route it is behind, and with no other.
            var expect = TestKit.Only(item.GetProperty("expect"), "member basis waitingPin heard lastSent");
            var wanted = expect.ValueKind == JsonValueKind.Null ? "no route" : Answer(Word(expect, "member"), Word(expect, "basis"), Word(expect, "waitingPin"), Word(expect, "heard"),
                expect.TryGetProperty("lastSent", out var last) ? (Word(TestKit.Only(last, "member at message"), "member")!, Minute(last, "at"), Word(last, "message")) : null,
                Word(expect, "basis") == "Chosen" ? choice : null);
            Same(item, had, wanted);
        }
        Check(reached.SetEquals(Enum.GetValues<MergedRouteBasis>()));
        var times = Table("choiceTimes");
        foreach (var item in times)
            Same(TestKit.Only(item, "name now seen expect"), MergedRoute.ChoiceTime(Minute(item, "now"), Messages(item, "seen")), Minute(item, "expect"));
        var carried = Table("carried");
        foreach (var item in carried)
            Same(TestKit.Only(item, "name choice now shown added expect"), MergedRoute.Carried(new("messenger:pat", Minute(item, "choice")), Minute(item, "now"), Messages(item, "shown"), Messages(item, "added")),
                new ManualSendingRoute("messenger:pat", Minute(item, "expect")));
        Check(cases.Length >= 40 && times.Length >= 4 && carried.Length >= 6);
        Console.WriteLine($"PASS merged route: {cases.Length} cases of the member a text goes through, {times.Length} of when a choice counts from and {carried.Length} of one carried through an add (the phone holds the same table)");
    }

    private static string Answer(string? member, string? basis, string? waiting, string? heard,
        (string Member, DateTimeOffset At, string? Message)? sent, ManualSendingRoute? choice) =>
        $"{member} {basis}, waiting pin {waiting ?? "none"}, heard {heard ?? "none"}, last sent {(sent is { } s ? $"{s.Member} {s.Message ?? "on its way"} at {s.At:HH:mm}" : "none")}, choice {(choice is { } c ? $"{c.ChatId} at {c.ChosenAt:HH:mm}" : "none")}";

    private static void Same<T>(JsonElement item, T had, T wanted)
    { if (!EqualityComparer<T>.Default.Equals(had, wanted)) throw new Exception($"Merged route \"{Word(item, "name")}\" gave [{had}], not [{wanted}]"); }

    private static ChatSummary Member(ChatSummary chat, JsonElement differs)
    {
        chat = chat with { Participants = [new("person", "Pat")], IsReadOnly = Flag(differs, "readOnly") };
        if (TestKit.Only(differs, "at preview readOnly waits").ValueKind != JsonValueKind.Object) return chat;
        if (differs.TryGetProperty("at", out var at)) chat = chat with { LastActivity = at.ValueKind == JsonValueKind.Null ? null : Minute(differs, "at") };
        return differs.TryGetProperty("preview", out var preview) ? chat with { Preview = Message(preview, chat.Id) } : chat;
    }

    private static ChatMessage[] Messages(JsonElement item, string name) => [.. List(item, name).Select(m => Message(m, Word(m, "on")!))];

    // A call record is a system line and a voicemail a message, as GoogleVoiceModels.Map makes them.
    private static ChatMessage Message(JsonElement source, string chatId)
    {
        TestKit.Only(source, "on id at key outgoing deleted hidden system edited call state");
        var (id, at, call, outgoing) = (Word(source, "id")!, source.GetProperty("at").GetInt32(), Word(source, "call"), Flag(source, "outgoing"));
        return new(id, chatId, outgoing ? "self" : "person", "Pat", At.AddMinutes(at), Word(source, "key") ?? at.ToString("D6", CultureInfo.InvariantCulture) + id, "hi",
            Flag(source, "system") || call is not (null or "voicemail") ? "system" : "text", outgoing, Flag(source, "deleted"), Flag(source, "hidden"),
            source.TryGetProperty("edited", out _) ? Minute(source, "edited") : null, null, [], [], Delivery(Word(source, "state"))) { CallKind = call };
    }

    private static IEnumerable<JsonElement> List(JsonElement item, string name) => item.TryGetProperty(name, out var value) ? value.EnumerateArray() : [];
    private static string? Word(JsonElement item, string name) => item.TryGetProperty(name, out var value) ? value.GetString() : null;
    private static bool Flag(JsonElement item, string name) => item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) && value.GetBoolean();
    private static DateTimeOffset Minute(JsonElement item, string name) => At.AddMinutes(item.GetProperty(name).GetInt32());

    private static MergedConversation Group() => new("merged:pat", "Pat", Routes);

    private static ChatSummary Chat(string id, string network, int minute) => new(id, "account", "Pat", network, "single", At.AddMinutes(minute), 0, false, false, false,
        false, null, null, [], null, null, ChatCapabilities.Unknown, [], 2);

    private static MessageDelivery Delivery(string? state = null) => new(state, null, null, null, new Dictionary<string, bool?>());

    private static ChatMessage Said(ChatSummary route, string id, int minute) =>
        new(id, route.Id, "person", "Pat", At.AddMinutes(minute), minute.ToString("D6") + id, "hi", "text", false, false, false, null, null, [], [], Delivery());

    private static ChatMessage Sent(ChatSummary route, string id, int minute) => Said(route, id, minute) with { SenderId = "self", IsOutgoing = true };

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Merged route assertion failed at MergedRouteChecks.cs:{line}"); }
}
