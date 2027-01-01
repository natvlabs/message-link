using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

internal static class UniversalSearchChecks
{
    private static readonly DateTimeOffset At = new(2026, 8, 15, 12, 0, 0, TimeSpan.Zero);
    public static async Task RunAsync()
    {
        var count = 0;
        var chat = Chat("instagram:a", "Instagram", "Café Friend");
        var photo = Message(chat.Id, "photo", 0) with { Text = null, Attachments = [new("Birthday", "img", "image/jpeg", 1, false, false, false)] };
        Check(MessageSearch.Matches(chat, photo, new("birthday", SearchKind.Messages, Filters: new("cafe", "Instagram", Content: SearchContent.Photos))));
        Check(!MessageSearch.Matches(chat, photo, new("birthday", SearchKind.Messages, Filters: new(Service: "Messenger"))));
        var day = DateOnly.FromDateTime(photo.Timestamp.LocalDateTime);
        Check(MessageSearch.Matches(chat, photo, new("", SearchKind.Messages, Filters: new(From: day, Through: day))));
        Check(!MessageSearch.Matches(chat, photo, new("", SearchKind.Messages, Filters: new(Through: day.AddDays(-1)))));
        Pass("person, service and inclusive local dates combine with attachment-only text search");

        var share = photo with { Attachments = [photo.Attachments[0] with { Link = "https://www.instagram.com/reel/synthetic/", Play = true, Caption = "A birthday reel", Description = "A garden" }] };
        Check(MessageSearch.HasContent(share, SearchContent.Links) && MessageSearch.HasContent(share, SearchContent.Videos) && !MessageSearch.HasContent(share, SearchContent.Photos));
        Check(MessageSearch.WordsMatch(MessageSearch.SearchableText(share), "birth gard"));
        var link = Message(chat.Id, "link", 1) with { Text = "<a href='https://example.test/page'>A page</a>" };
        Check(MessageSearch.HasContent(link, SearchContent.Links));
        var voicemail = Message(chat.Id, "vm", 1) with { CallKind = "voicemail", Text = "About the truck", Attachments = [new("Voicemail", "audio", "audio/mpeg", null, true, false, false)] };
        Check(MessageSearch.HasContent(voicemail, SearchContent.Voicemail) && MessageSearch.HasContent(voicemail, SearchContent.Audio) && !MessageSearch.HasContent(voicemail, SearchContent.Calls));
        Check(MessageSearch.HasContent(voicemail with { CallKind = "missed", Attachments = [] }, SearchContent.Calls));
        Check(MessageSearch.HasContent(photo with { Attachments = [new("Manual", "file", "application/pdf", 1, false, false, false)] }, SearchContent.Files));
        // A file deleted from the server's store is no longer a file to find.
        Check(!MessageSearch.HasContent(photo with { Attachments = [new("Manual", "file", null, null, false, false, false, Availability: AttachmentAvailability.Deleted)] }, SearchContent.Files));
        Pass("photos, video shares, HTML links, files, audio, calls and voicemail classify without media downloads");

        var tokens = new FakeTokens("test");
        var catalog = new LocalSearchCatalog();
        var generation = catalog.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        catalog.Observe([chat], generation);
        catalog.Observe([photo, link, voicemail], generation);
        Check(catalog.Search(new("", SearchKind.Messages, Filters: new(Content: SearchContent.Photos)), default).Count == 1);
        catalog.Observe([photo with { IsDeleted = true }, link with { Text = "Replacement" }], generation);
        Check(catalog.Search(new("birthday", SearchKind.Messages), default).Count == 0 && catalog.Search(new("replacement", SearchKind.Messages), default).Count == 1);
        // A receipt leaves the words as they were, so the message stays findable; any other change hides it until
        // reread.
        catalog.Invalidate(new(RealtimeKind.MessageChanged, chat.Id, [link.Id], false, ReceiptOnly: true));
        Check(catalog.Search(new("replacement", SearchKind.Messages), default).Count == 1);
        catalog.Invalidate(new(RealtimeKind.MessageChanged, chat.Id, [link.Id]));
        Check(catalog.Search(new("replacement", SearchKind.Messages), default).Count == 0);
        catalog.Invalidate(new(RealtimeKind.ChatDeleted, chat.Id));
        Check(catalog.Search(new("truck", SearchKind.Messages), default).Count == 0);
        Pass("edits and removals cannot leave stale indexed message text, and receipts leave it findable");

        catalog.Observe([chat], generation); catalog.Observe([photo], generation);
        catalog.Invalidate(new(RealtimeKind.Connected, Scope: "instagram:"));
        catalog.Observe([chat], generation); catalog.Observe([photo], generation);
        Check(catalog.Search(new("birthday", SearchKind.Messages), default).Count == 0);
        generation = catalog.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        catalog.Observe([chat], generation); catalog.Observe([photo], generation);
        tokens.Value = "other"; catalog.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        Check(catalog.Search(new("birthday", SearchKind.Messages), default).Count == 0);
        Pass("account reconnect rejects late old reads and profile changes discard the session index");

        // Every service the search window offers as a filter finds its own messages and no other's.
        var everyone = new LocalSearchCatalog();
        var mine = new FakeTokens("test");
        var all = everyone.SetProfile(await ProfileEpochs.ReadAsync(mine));
        foreach (var service in ServiceTags.All.Where(service => service != ServiceTags.GoogleMessages))
        {
            var own = Chat(service.Prefix + "a", service.Name, "Friend");
            everyone.Observe([own], all);
            everyone.Observe([Message(own.Id, "said", 0)], all);
        }
        var filtered = new UniversalSearchBackend(new Archive([]), everyone, mine);
        foreach (var service in ServiceTags.All.Where(service => service != ServiceTags.GoogleMessages))
            Check((await filtered.SearchAsync(new("hello", SearchKind.Messages, Filters: new(Service: service.Name)))).Items.Single().Chat.Network == service.Name);
        Pass("each service's filter, Hermes included, finds its own messages loaded this session");

        tokens.Value = "test"; generation = catalog.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        var messenger = Chat("messenger:b", "Messenger", "Friend");
        catalog.Observe([messenger], generation);
        catalog.Observe(Enumerable.Range(0, 47).Select(i => Message(messenger.Id, "same-" + i, i * 2)), generation);
        var google = Chat("google-direct:a", "Google Messages", "Friend");
        var archived = Enumerable.Range(0, 47).Select(i => new SearchHit(google, Message(google.Id, "same-" + i, i * 2 + 1))).OrderByDescending(h => h.Message!.Timestamp).ToArray();
        var backend = new UniversalSearchBackend(new Archive(archived), catalog, tokens);
        var request = new SearchRequest("hello", SearchKind.Messages);
        var found = new List<SearchHit>(); string? cursor = null;
        do
        {
            var page = await backend.SearchAsync(request, cursor); found.AddRange(page.Items); cursor = page.OldestCursor;
            Check(page.Items.Count <= 30 && page.HasMore == (cursor is not null));
        } while (cursor is not null);
        Check(found.Count == 94 && found.Select(h => MessageIdentity.Key(h.Message!)).Distinct().Count() == 94);
        Check(found.Select(h => h.Message!.Timestamp).SequenceEqual(found.Select(h => h.Message!.Timestamp).OrderDescending()));
        Pass("uneven paged service results remain newest-first without duplicates or missing messages");

        var first = await backend.SearchAsync(request);
        try { await backend.SearchAsync(request with { Query = "changed" }, first.OldestCursor); throw new Exception("Changed search cursor accepted"); }
        catch (MessageLink.Core.Backend.BackendException) { }
        using (var cancellation = new CancellationTokenSource())
        {
            cancellation.Cancel();
            try { await backend.SearchAsync(request, cancellationToken: cancellation.Token); throw new Exception("Cancellation ignored"); }
            catch (OperationCanceledException) { }
        }
        Pass("search cursors bind to filters and cancelled requests stop");

        var calls = 0;
        using (var model = new SearchViewModel(new DelegateSearch((_, _, _) => { calls++; return Task.FromResult(new Page<SearchHit>([], false, null, null)); })))
        {
            await model.SearchAsync(new("", SearchKind.Messages, Filters: new(Content: SearchContent.Photos)));
            Check(calls == 1);
            await model.SearchAsync(new("", SearchKind.Messages, chat.Id));
            Check(calls == 2);
            await model.SearchAsync(new("", SearchKind.Messages, Filters: new(From: day, Through: day.AddDays(-1))));
            Check(calls == 2 && model.Status.StartsWith("Choose an end"));
        }
        Pass("blank words browse filters or a selected conversation and reversed dates stay local");

        // The day a person picks is theirs, whatever clock the server runs on: two zones a day apart nearly, so this computer's
        // own can't stand in for both. Each search is read as a server reads it.
        foreach (var hours in new[] { 13, -10 })
        {
            var zone = TimeZoneInfo.CreateCustomTimeZone("invented " + hours, TimeSpan.FromHours(hours), null, null);
            var sent = await SentAsync(new(From: day, Through: day), zone);
            var midnight = new DateTimeOffset(day.ToDateTime(default), zone.BaseUtcOffset);
            bool Found(DateTimeOffset at) => MessageSearch.Matches(chat, photo with { Timestamp = at }, new("", SearchKind.Messages, Filters: sent.Read));
            Check(Found(midnight) && Found(midnight.AddDays(1).AddTicks(-1)) && !Found(midnight.AddTicks(-1)) && !Found(midnight.AddDays(1)), $"a day {hours} hours from UTC");
            // A server from before the moments skips them and goes by the days, which are still there.
            Check(sent.Json.Contains($"\"from\":\"{day:yyyy-MM-dd}\",\"through\":\"{day:yyyy-MM-dd}\"", StringComparison.Ordinal), sent.Json);
        }
        // Clocks that change at midnight: the day with no midnight starts as they go forward, and the one with two at the first.
        var changing = TimeZoneInfo.CreateCustomTimeZone("invented changing", TimeSpan.FromHours(-5), null, null, null,
            [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(DateTime.MinValue.Date, DateTime.MaxValue.Date, TimeSpan.FromHours(1),
                TimeZoneInfo.TransitionTime.CreateFixedDateRule(default, 3, 8), TimeZoneInfo.TransitionTime.CreateFixedDateRule(new(1, 1, 1, 1, 0, 0), 11, 1))]);
        foreach (var (on, starts, ends) in new[] { (new DateOnly(2026, 3, 8), "2026-03-08T05:00Z", "2026-03-09T04:00Z"), (new(2026, 11, 1), "2026-11-01T04:00Z", "2026-11-02T05:00Z") })
        {
            var sent = (await SentAsync(new(From: on, Through: on), changing)).Read;
            Check(sent.FromTime == DateTimeOffset.Parse(starts) && sent.BeforeTime == DateTimeOffset.Parse(ends), $"{on}: {sent.FromTime} to {sent.BeforeTime}");
        }
        var open = (await SentAsync(new(From: day), changing)).Read;
        Check(open is { FromTime: not null, BeforeTime: null } && (await SentAsync(new(Service: "Messenger"), changing)).Read is { FromTime: null, BeforeTime: null });
        // An app from before the moments sends the days alone, and they are the server's own as they were.
        Check(MessageSearch.MatchesDate(photo.Timestamp, new(From: day, Through: day)) && !MessageSearch.MatchesDate(photo.Timestamp, new(From: day.AddDays(1))));
        Pass("a day is the person's own from midnight to midnight, on any server's clock, and days alone still work");

        foreach (var item in KeptSearchCase.All())
        {
            using var model = new SearchViewModel(item.Search());
            await model.SearchAsync(new("sample", SearchKind.Messages));
            Check(model.Results.Select(row => row.Hit.Message!.Id).SequenceEqual(item.Found.Select(hit => hit.Message!.Id)), item.Name);
            Check(item.Notice is null ? !model.Status.Contains("newest matches", StringComparison.Ordinal) : model.Status.EndsWith(" · " + item.Notice, StringComparison.Ordinal), $"{item.Name}: {model.Status}");
        }
        Pass("a search that leaves older Messenger matches out says so with its results");

        var merges = new MergedConversations(new PrivateState(new MemoryState(), tokens));
        var alias = messenger with { Title = "Different handle", Participants = [new("person-b", "Different handle", IsSelf: false)] };
        var merged = await merges.MergeAsync("Friendly name", [google, alias]);
        Check(merges.SearchMemberIds("friendly").Order().SequenceEqual(new[] { google.Id, alias.Id }.Order()));
        catalog.Observe([alias], generation);
        var linked = new UniversalSearchBackend(new Archive(archived), catalog, tokens, merges);
        var linkedPage = await linked.SearchAsync(new("hello", SearchKind.Messages, Filters: new(Person: "Friendly name", Service: "Messenger")));
        Check(linkedPage.Items.Count == 30 && linkedPage.Items.All(h => h.Chat.Id == alias.Id));
        Pass("person aliases expand only through explicit linked conversations and still respect service filters");

        var reader = new Reader(google, [photo with { ChatId = alias.Id }]);
        var mergedSearch = new MergedSearchBackend(backend, reader, merges);
        var mergedPage = await mergedSearch.SearchAsync(new("", SearchKind.Messages, merged, new(Content: SearchContent.Photos)));
        Check(mergedPage.Items.Count == 1 && mergedPage.Items[0].Chat.Id == alias.Id);
        Pass("merged conversation content filters preserve the source message and conversation");

        var linkCatalog = new LocalSearchCatalog();
        var linkGeneration = linkCatalog.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        linkCatalog.Observe([chat], linkGeneration); linkCatalog.Observe([photo], linkGeneration);
        // The PC's own link to its server dropped (RealtimeFeedProxy): the server and its accounts ran on.
        linkCatalog.Invalidate(new(RealtimeKind.Disconnected, ClientLink: true));
        Check(linkCatalog.Search(new("birthday", SearchKind.Messages), default).Count == 1);
        linkCatalog.Invalidate(new(RealtimeKind.Disconnected));
        Check(linkCatalog.Search(new("birthday", SearchKind.Messages), default).Count == 0);
        // The link drops and the server could not resume the feed (it restarted): what it missed is never replayed.
        linkCatalog.Observe([chat], linkGeneration + 1); linkCatalog.Observe([photo], linkGeneration + 1);
        Check(linkCatalog.Search(new("birthday", SearchKind.Messages), default).Count == 1);
        linkCatalog.Invalidate(new(RealtimeKind.Disconnected, ClientLink: true));
        linkCatalog.Invalidate(new(RealtimeKind.ResyncRequired));
        Check(linkCatalog.Search(new("birthday", SearchKind.Messages), default).Count == 0);
        Pass("the PC losing its link to its server keeps the index, and a service's own disconnect or a feed that could not resume clears it");

        // An added account's ids begin with its service's own prefix, which is the first account's scope.
        const string addedScope = "messenger:account:0123456789abcdef0123456789abcdef:";
        foreach (var (scope, clearsFirst, clearsAdded) in new[] { ("messenger:", true, false), (addedScope, false, true), (null, true, true) })
            foreach (var kind in new[] { RealtimeKind.Connected, RealtimeKind.Disconnected, RealtimeKind.AuthenticationRequired })
            {
                var several = new LocalSearchCatalog();
                var severalGeneration = several.SetProfile(await ProfileEpochs.ReadAsync(tokens));
                ChatSummary[] both = [Chat("messenger:b", "Messenger", "Friend"), Chat(addedScope + "b", "Messenger", "Friend")];
                several.Observe(both, severalGeneration);
                foreach (var one in both) several.Observe([Message(one.Id, "m", 1)], severalGeneration);
                var seeds = several.TakeUnseeded(both.Select(one => one.Id), 2);
                several.Invalidate(new(kind, Scope: scope));
                foreach (var (one, cleared) in new[] { (both[0].Id, clearsFirst), (both[1].Id, clearsAdded) })
                {
                    Check(several.Search(new("hello", SearchKind.Messages), default).Any(hit => hit.Chat.Id == one) == !cleared);
                    Check(several.Search(new("friend", SearchKind.Conversations), default).Any(hit => hit.Chat.Id == one) == !cleared);
                    Check(several.StillSeeding(one, seeds.Single(seed => seed.ChatId == one).Token) == !cleared);
                }
            }
        Pass("an account's connection clears its own conversations from the index, never another account's on the same service");

        var moving = new LocalSearchCatalog();
        var movingGeneration = moving.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        moving.Observe([messenger], movingGeneration);
        moving.Observe(Enumerable.Range(0, 47).Select(i => Message(messenger.Id, "same-" + i, i * 2)), movingGeneration);
        var movingSearch = new UniversalSearchBackend(new Archive([]), moving, tokens);
        var firstPage = await movingSearch.SearchAsync(request);
        // Between pages a newer match arrives and an older one not shown yet goes.
        moving.Observe([Message(messenger.Id, "arrived", 500)], movingGeneration);
        moving.Invalidate(new(RealtimeKind.MessageChanged, messenger.Id, ["same-0"]));
        var secondPage = await movingSearch.SearchAsync(request, firstPage.OldestCursor);
        var paged = firstPage.Items.Concat(secondPage.Items).Select(h => h.Message!.Id).ToArray();
        Check(firstPage.Items.Count == 30 && paged.Distinct().Count() == paged.Length && paged.Length == 46 && !paged.Contains("same-0") && secondPage.OldestCursor is null);
        Pass("a message arriving or going between pages neither repeats nor skips a local result");

        await ShownNamesAsync();
        Pass("a Google conversation is found by the name the list shows, and once, under that name, by its number or its messages");
        await RemovedNamesAsync();
        Pass("a deleted or spam Google conversation is not found by the name it was shown with");
        await MergeNamesAsync();
        Pass("a merged conversation is found by the name it was given, once, and not beside a member already found");
        await PagedNamesAsync();
        Pass("conversations the archive and the list both hold come once across pages, newest first, none missing");
        await MovedNamesAsync();
        Pass("a conversation whose time moves between pages, in the list or the archive, is neither lost nor repeated");
        await BlockedMemberAsync();
        Pass("a merge found by its name shows nothing of a blocked member, and is not found with only blocked ones left");
        await ShownTimesAsync();
        Pass("results are in the order of the times they show where the archive and the list disagree");
        await PersonNamesAsync();
        Pass("a person filter takes in Google conversations by the name shown, the same ones on every page");

        var index = new TextSearchIndex();
        for (var i = 0; i < 5000; i++) index.Set("replace", "word" + i);
        Check(index.Query("word4999").SequenceEqual(["replace"]) && index.Query("word100").Count == 0);
        Pass("repeated edits compact dead word postings without reviving old text");

        // Names split into words as the phone splits them (merge-suggestion-cases.json's tokens): a vowel sign stays inside
        // its word, styled letters and Roman numerals are words, and a capital Greek name matches it in lower case, a
        // prefix ending in Σ included.
        var names = new TextSearchIndex();
        foreach (var (id, name) in new[] { ("devanagari", "राहुल शर्मा"), ("other", "रमेश हलवाई"), ("styled", "𝐀𝐥𝐞𝐱 𝐌𝐨𝐫𝐠𝐚𝐧"), ("greek", "ΝΙΚΟΣ ΠΑΠΑΣ"), ("numeral", "Louis Ⅻ") })
            names.Set(id, name);
        Check(names.Query("राहुल").SequenceEqual(["devanagari"]) && names.Query("𝐀𝐥𝐞𝐱").SequenceEqual(["styled"]) &&
            names.Query("Νίκος Παπάς").SequenceEqual(["greek"]) && names.Query("ΠΑΠΑΣ").SequenceEqual(["greek"]) &&
            names.Query("ⅻ").SequenceEqual(["numeral"]));
        Check(MessageSearch.WordsMatch("ΝΙΚΟΣ ΠΑΠΑΣ", "παπάς") && MessageSearch.WordsMatch("Οστά", "ΟΣ") && MessageSearch.WordsMatch("𝐀𝐥𝐞𝐱 𝐌𝐨𝐫𝐠𝐚𝐧", "𝐌𝐨𝐫") &&
            MessageSearch.WordsMatch("Louis Ⅻ", "Ⅻ") && !MessageSearch.WordsMatch("रमेश हलवाई", "राहुल"));
        Pass("Devanagari, styled-letter, Greek and Roman-numeral names are found by their own words");
        Console.WriteLine($"{count} universal search checks passed.");
        void Pass(string text) { count++; Console.WriteLine("PASS Universal search: " + text); }
    }

    // ---- Names the list shows ----

    // A Google conversation as the archive holds it, under its number, and as the list shows it, under the name set here.
    private static GoogleChat Kept(string id, string title, int minutes = 0) =>
        new(id, title, [new("+12025550100", title, false, "p-" + id)], "", At.AddMinutes(minutes), false, false);
    private static ChatSummary Shown(GoogleChat chat, string name)
    {
        var row = GoogleModels.Map(chat);
        return row with { Title = name, Participants = [.. row.Participants.Select(p => p with { DisplayName = name })] };
    }
    private static async Task<(LocalSearchCatalog Catalog, int Generation)> ListAsync(FakeTokens tokens, params ChatSummary[] rows)
    {
        var catalog = new LocalSearchCatalog();
        var generation = catalog.SetProfile(await ProfileEpochs.ReadAsync(tokens));
        catalog.Observe(rows, generation);
        return (catalog, generation);
    }
    private static async Task<List<SearchHit>> EveryPageAsync(ISearchBackend search, SearchRequest request)
    {
        var found = new List<SearchHit>(); string? cursor = null;
        do
        {
            var page = await search.SearchAsync(request, cursor);
            Check(page.Items.Count <= 30 && (page.Items.Count == 30 || !page.HasMore), $"a page of {page.Items.Count} more={page.HasMore}");
            found.AddRange(page.Items); cursor = page.OldestCursor;
        } while (cursor is not null);
        return found;
    }
    private static string Titles(IEnumerable<SearchHit> hits) => string.Join(",", hits.Select(hit => hit.Chat.Id + "=" + hit.Chat.Title));

    private static async Task ShownNamesAsync()
    {
        var tokens = new FakeTokens("names");
        GoogleChat named = Kept("named", "(202) 555-0100"), unlisted = Kept("unlisted", "(202) 555-0101", -1);
        GoogleMessage[] said = [new("1", "named", "p-named", "Hello there", At, "INCOMING_COMPLETE"), new("2", "unlisted", "p-unlisted", "Hello again", At.AddMinutes(-1), "INCOMING_COMPLETE")];
        var (catalog, _) = await ListAsync(tokens, Shown(named, "Harbor Aunt"));
        var search = new UniversalSearchBackend(new GoogleArchive([named, unlisted], said), catalog, tokens);
        foreach (var kind in new[] { SearchKind.Conversations, SearchKind.Participants })
        {
            var byName = Titles(await EveryPageAsync(search, new("harbor", kind)));
            Check(byName == "google-direct:named=Harbor Aunt", $"{kind} by the name shown: {byName}");
            var byNumber = Titles(await EveryPageAsync(search, new("202 555", kind)));
            Check(byNumber == "google-direct:named=Harbor Aunt,google-direct:unlisted=(202) 555-0101", $"{kind} by number: {byNumber}");
        }
        var messages = Titles(await EveryPageAsync(search, new("hello", SearchKind.Messages)));
        Check(messages == "google-direct:named=Harbor Aunt,google-direct:unlisted=(202) 555-0101", "messages: " + messages);
    }

    private static async Task RemovedNamesAsync()
    {
        var tokens = new FakeTokens("names");
        var named = Kept("named", "(202) 555-0100");
        var row = Shown(named, "Harbor Aunt");
        foreach (var removed in new[] { "deleted", "spam" })
        {
            var (catalog, generation) = await ListAsync(tokens, row);
            var search = new UniversalSearchBackend(new GoogleArchive([named with { Hidden = removed == "deleted", Spam = removed == "spam" }]), catalog, tokens);
            Check((await search.SearchAsync(new("harbor", SearchKind.Conversations))).Items.Count == 1, "listed");
            if (removed == "deleted") catalog.Invalidate(new(RealtimeKind.ChatDeleted, row.Id));
            else catalog.Observe([row with { IsSpam = true }], generation);
            foreach (var words in new[] { "harbor", "202" })
                Check((await search.SearchAsync(new(words, SearchKind.Conversations))).Items.Count == 0, $"{removed} found by {words}");
        }
    }

    private static async Task MergeNamesAsync()
    {
        var tokens = new FakeTokens("names");
        var texts = Kept("texts", "Robin Vale");
        var other = Chat("messenger:robin", "Messenger", "rv handle");
        var merges = new MergedConversations(new PrivateState(new MemoryState(), tokens));
        var id = await merges.MergeAsync("", [GoogleModels.Map(texts), other]);
        var (catalog, _) = await ListAsync(tokens, GoogleModels.Map(texts), other);
        var search = new UniversalSearchBackend(new GoogleArchive([texts]), catalog, tokens, merges);
        // Left with its first member's name, the merge adds nothing to that member.
        var member = Titles(await EveryPageAsync(search, new("robin", SearchKind.Conversations)));
        Check(member == "google-direct:texts=Robin Vale", "a member's name: " + member);
        await merges.SetAsync(id, group => group with { Title = "Lighthouse Robin" });
        foreach (var kind in new[] { SearchKind.Conversations, SearchKind.Participants })
        {
            var given = await EveryPageAsync(search, new("lighthouse", kind));
            Check(Titles(given) == id + "=Lighthouse Robin", $"{kind} by the merge's name: {Titles(given)}");
            // What opening a result asks: the conversation the list shows.
            Check(merges.DisplayId(given.Single().Chat.Id) == id && given[0].Chat.MemberChatIds.Count == 2 && given[0].Message is null);
        }
        member = Titles(await EveryPageAsync(search, new("robin", SearchKind.Conversations)));
        Check(member == "google-direct:texts=Robin Vale", "a name the merge and a member share: " + member);
        // A member only the archive holds is the merge's own, already found.
        var (without, _) = await ListAsync(tokens, other);
        var older = Titles(await EveryPageAsync(new UniversalSearchBackend(new GoogleArchive([texts]), without, tokens, merges), new("robin", SearchKind.Conversations)));
        Check(older == id + "=Lighthouse Robin", "a member the list has not shown: " + older);
        // Words in messages and another profile's merges are not names to find here.
        Check((await search.SearchAsync(new("lighthouse", SearchKind.Messages))).Items.Count == 0);
        tokens.Value = "someone else";
        Check((await search.SearchAsync(new("lighthouse", SearchKind.Conversations))).Items.Count == 0, "another profile's merge was found");
    }

    private static async Task PagedNamesAsync()
    {
        var tokens = new FakeTokens("names");
        // Every other one named here, the rest as Google has them, among as many on Messenger; five the list has not shown.
        var kept = Enumerable.Range(0, 52).Select(i => Kept($"g{i:00}", i % 2 == 0 ? "Crew " + i : "(202) 555-0100", i * 2)).ToArray();
        var rows = kept.Skip(5).Select(chat => Shown(chat, "Crew " + chat.Id)).ToArray();
        // The list read this one, which both call that, again since: first by the list's time, among the last by the archive's.
        rows[1] = rows[1] with { LastActivity = At.AddMinutes(900) };
        var others = Enumerable.Range(0, 47).Select(i => Chat($"messenger:m{i:00}", "Messenger", "Crew") with { LastActivity = At.AddMinutes(i * 2 + 1) }).ToArray();
        var merges = new MergedConversations(new PrivateState(new MemoryState(), tokens));
        ChatSummary[] pair = [Chat("messenger:x", "Messenger", "One") with { LastActivity = At.AddMinutes(20).AddSeconds(30) }, Chat("instagram:x", "Instagram", "Two")];
        var merged = await merges.MergeAsync("Crew together", pair);
        var (catalog, _) = await ListAsync(tokens, [.. rows, .. others, .. pair]);
        var archive = new GoogleArchive(kept);
        var found = await EveryPageAsync(new UniversalSearchBackend(archive, catalog, tokens, merges), new("crew", SearchKind.Conversations));
        // Of the five not shown, the three Google itself calls that.
        var expected = rows.Concat(others).Select(row => row.Id).Append(merged).Concat(["google-direct:g00", "google-direct:g02", "google-direct:g04"]).Order(StringComparer.Ordinal).ToArray();
        Check(found.Select(hit => hit.Chat.Id).Order(StringComparer.Ordinal).SequenceEqual(expected), $"{found.Count} found of {expected.Length}, {found.DistinctBy(hit => hit.Chat.Id).Count()} different");
        Check(found.Select(hit => hit.Chat.LastActivity).SequenceEqual(found.Select(hit => hit.Chat.LastActivity).OrderDescending()), "order");
        // The archive is paged as its results are reached, not read through for the first page.
        archive.Reads = 0;
        await new UniversalSearchBackend(archive, catalog, tokens, merges).SearchAsync(new("google", SearchKind.Conversations));
        Check(archive.Reads <= 5, $"the first page read the archive {archive.Reads} times");
    }

    private static async Task MovedNamesAsync()
    {
        var tokens = new FakeTokens("names");
        var request = new SearchRequest("crew", SearchKind.Conversations);
        DateTimeOffset newest = At.AddMinutes(900), oldest = At.AddMinutes(-900);
        var wrong = new List<string>();
        var others = Enumerable.Range(0, 47).Select(i => Chat($"messenger:m{i:00}", "Messenger", "Crew") with { LastActivity = At.AddMinutes(i) }).ToArray();
        // One Google conversation, alone or as the member of a merge that takes its name, by the archive's time and by the
        // list's before and after the first page.
        foreach (var merge in new[] { false, true })
            foreach (var kept in new[] { newest, oldest })
                foreach (var before in new[] { newest, oldest })
                    foreach (var after in new[] { newest, oldest })
                    {
                        var google = Kept("moving", "Crew lead") with { At = kept };
                        var row = Shown(google, merge ? "Skipper" : "Crew boss") with { LastActivity = before };
                        var partner = Chat("instagram:partner", "Instagram", "Partner") with { LastActivity = oldest };
                        var merges = new MergedConversations(new PrivateState(new MemoryState(), tokens));
                        var id = merge ? await merges.MergeAsync("Crew pair", [row, partner]) : row.Id;
                        var (catalog, generation) = await ListAsync(tokens, [row, partner, .. others]);
                        var search = new UniversalSearchBackend(new GoogleArchive([google]), catalog, tokens, merges);
                        var first = await search.SearchAsync(request);
                        catalog.Observe([row with { LastActivity = after }], generation);
                        merges.Observe([row with { LastActivity = after }]);
                        var second = await search.SearchAsync(request, first.OldestCursor);
                        var found = first.Items.Concat(second.Items).Select(hit => hit.Chat.Id).ToArray();
                        if (!found.Order(StringComparer.Ordinal).SequenceEqual(others.Select(other => other.Id).Append(id).Order(StringComparer.Ordinal)) || second.HasMore)
                            wrong.Add($"merge={merge} archive={(kept == newest ? "new" : "old")} list={(before == newest ? "new" : "old")} then {(after == newest ? "new" : "old")}: given {found.Count(one => one == id)} times of {found.Length}");
                    }
        Check(wrong.Count == 0, string.Join("; ", wrong));
    }

    private static async Task BlockedMemberAsync()
    {
        var tokens = new FakeTokens("names");
        ChatSummary wanted = Chat("messenger:wanted", "Messenger", "One"), blocked = GoogleModels.Map(Kept("blocked", "Two", 60));
        wanted = wanted with { Preview = Message(wanted.Id, "kind", 0) with { Text = "Kind words" } };
        blocked = blocked with { Preview = Message(blocked.Id, "unwanted", 60) with { Text = "Unwanted words" } };
        var merges = new MergedConversations(new PrivateState(new MemoryState(), tokens));
        await merges.MergeAsync("Lighthouse", [wanted, blocked]);
        merges.Observe([wanted, blocked with { IsSpam = true }]);
        var (catalog, _) = await ListAsync(tokens, wanted);
        var search = new UniversalSearchBackend(new GoogleArchive([]), catalog, tokens, merges);
        var row = (await search.SearchAsync(new("lighthouse", SearchKind.Conversations))).Items.Single().Chat;
        Check(row.Preview?.Text == "Kind words" && row.LastActivity == wanted.LastActivity, $"shown with {row.Preview?.Text} at {row.LastActivity:t}");
        merges.Observe([wanted with { IsSpam = true }]);
        Check((await search.SearchAsync(new("lighthouse", SearchKind.Conversations))).Items.Count == 0, "found with only blocked members");
    }

    private static async Task ShownTimesAsync()
    {
        var tokens = new FakeTokens("names");
        GoogleChat upper = Kept("upper", "(202) 555-0100", 20), lower = Kept("lower", "(202) 555-0101", 10);
        // The list read the lower one again since the archive did.
        var (catalog, _) = await ListAsync(tokens, Shown(upper, "Upper"), Shown(lower, "Lower") with { LastActivity = At.AddMinutes(30) });
        var found = await EveryPageAsync(new UniversalSearchBackend(new GoogleArchive([upper, lower]), catalog, tokens), new("202", SearchKind.Conversations));
        Check(Titles(found) is "google-direct:upper=Upper,google-direct:lower=Lower" && found.All(hit => hit.Chat.Participants.Single().DisplayName == hit.Chat.Title), Titles(found));
        Check(found.Select(hit => hit.Chat.LastActivity).SequenceEqual(found.Select(hit => hit.Chat.LastActivity).OrderDescending()), "shown out of order: " + string.Join(",", found.Select(hit => hit.Chat.LastActivity)));
    }

    private static async Task PersonNamesAsync()
    {
        var tokens = new FakeTokens("names");
        GoogleChat named = Kept("named", "(202) 555-0100"), late = Kept("late", "(202) 555-0101"), stranger = Kept("stranger", "(202) 555-0102");
        var said = Enumerable.Range(0, 120).Select(i => new GoogleMessage("m" + i, (i % 3) switch { 0 => "named", 1 => "late", _ => "stranger" }, "p", "Hello", At.AddMinutes(i), "INCOMING_COMPLETE")).ToArray();
        var (catalog, generation) = await ListAsync(tokens, Shown(named, "Harbor Aunt"), GoogleModels.Map(stranger));
        var merges = new MergedConversations(new PrivateState(new MemoryState(), tokens));
        var search = new UniversalSearchBackend(new GoogleArchive([named, late, stranger], said), catalog, tokens, merges);
        var request = new SearchRequest("hello", SearchKind.Messages, Filters: new(Person: "harbor"));
        var first = await search.SearchAsync(request);
        // Another conversation takes the name between pages: this search goes on with the ones it began with.
        catalog.Observe([Shown(late, "Harbor Uncle")], generation);
        var second = await search.SearchAsync(request, first.OldestCursor);
        var found = first.Items.Concat(second.Items).ToArray();
        Check(found.Length == 40 && found.All(hit => hit.Chat.Title == "Harbor Aunt") && found.DistinctBy(hit => hit.Message!.Id).Count() == 40 && !second.HasMore,
            $"{found.Length} messages from {string.Join(",", found.Select(hit => hit.Chat.Id).Distinct())}");
        Check((await EveryPageAsync(search, request)).Count == 80, "a new search takes in both");
    }

    // The Google archive's own matching (GoogleDirectory.Search), a few results a page.
    private sealed class GoogleArchive(GoogleChat[] chats, GoogleMessage[]? messages = null) : ISearchBackend
    {
        public int Reads { get; set; }
        public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default)
        {
            Reads++;
            var hits = GoogleDirectory.Search(chats, messages ?? [], request);
            var offset = cursor is null ? 0 : int.Parse(cursor);
            var page = hits.Skip(offset).Take(7).ToArray(); var more = hits.Count > offset + page.Length;
            return Task.FromResult(new Page<SearchHit>(page, more, more ? (offset + page.Length).ToString() : null, null));
        }
    }

    private static ChatSummary Chat(string id, string network, string title) => new(id, network + ":account", title, network, "single", At, 0,
        false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [new("person", title, IsSelf: false)], 1);
    private static ChatMessage Message(string chat, string id, int minutes) => new(id, chat, "person", "Friend", At.AddMinutes(minutes), id,
        "Hello synthetic", "text", false, false, false, null, null, [], [], new("SUCCESS", null, null, null, new Dictionary<string, bool?>()));
    // The filters a search sends, as JSON and as a server reads them back.
    private static async Task<(string Json, SearchFilters Read)> SentAsync(SearchFilters filters, TimeZoneInfo zone)
    {
        SearchRequest? sent = null;
        using var model = new SearchViewModel(new DelegateSearch((request, _, _) => { sent = request; return Task.FromResult(new Page<SearchHit>([], false, null, null)); }), zone);
        await model.SearchAsync(new("", SearchKind.Messages, Filters: filters));
        var json = System.Text.Json.JsonSerializer.Serialize(sent!.Filters, MessageLink.Protocol.ProtocolJson.Options);
        return (json, System.Text.Json.JsonSerializer.Deserialize<SearchFilters>(json, MessageLink.Protocol.ProtocolJson.Options)!);
    }
    private static void Check(bool condition, string? what = null) { if (!condition) throw new Exception("Universal search assertion failed. " + what); }
    private sealed class Archive(SearchHit[] rows) : ISearchBackend
    {
        public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default)
        {
            var filtered = rows.Where(h => MessageSearch.Matches(h.Chat, h.Message!, request)).ToArray();
            var offset = cursor is null ? 0 : int.Parse(cursor);
            var page = filtered.Skip(offset).Take(7).ToArray(); var more = filtered.Length > offset + page.Length;
            return Task.FromResult(new Page<SearchHit>(page, more, more ? (offset + page.Length).ToString() : null, null));
        }
    }
    private sealed class DelegateSearch(Func<SearchRequest, string?, CancellationToken, Task<Page<SearchHit>>> call) : ISearchBackend
    { public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default) => call(request, cursor, cancellationToken); }
    private sealed class Reader(ChatSummary chat, ChatMessage[] messages) : IChatReader
    {
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>([chat], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(chat);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatMessage>(messages, false, null, null));
    }
}
