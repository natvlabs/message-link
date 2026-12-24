using System.Text.Json;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Services;

// The history crawl over a stand-in phone, stopped partway and started again as a server's restart does, and read as a
// person does: by searching. What arrived while it was stopped must be found too, and the search may only say the full
// history is indexed when it is.
internal static class GoogleCrawlChecks
{
    private static readonly GoogleIndexPace AtOnce = new(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await StoppedFirstWalkAsync();
        await StoppedCatchUpAsync();
        await ListReadAgainAsync();
    }

    // Two pages into its first walk of a conversation the server stops, and messages arrive before it runs again. The
    // walk goes on from where it stopped, further back, so the newer ones are fetched after it.
    private static async Task StoppedFirstWalkAsync()
    {
        await using var rig = new GoogleAccountRig();
        var phone = await PhoneAsync(rig, 6);
        await CrawlAsync(rig, phone, stopAtPage: 2);
        Check(await FoundAsync(rig) == 4, "the walk was not stopped after two pages");
        phone.Arrive(3);
        await CrawlAsync(rig, phone);
        Check(await FoundAsync(rig) == 9, $"{await FoundAsync(rig)} of 9 messages were found after a stopped first walk");
        Check(rig.Google.SearchScopeDescription.EndsWith("full history indexed", StringComparison.Ordinal), rig.Google.SearchScopeDescription);
        // One page left of the walk, then the newest back to where the walk had begun.
        Check(phone.Pages == 3, $"finishing took {phone.Pages} pages");
        // Nothing new: nothing is read again.
        await CrawlAsync(rig, phone);
        Check(phone.Pages == 0, $"a conversation with nothing new was read again, {phone.Pages} pages");
        Console.WriteLine("PASS Google history: messages that arrived while a first walk was stopped are fetched once it finishes");
    }

    // The same for a finished conversation catching up: stopped after its newest page, it goes on from there, and what
    // arrived meanwhile is fetched after it.
    private static async Task StoppedCatchUpAsync()
    {
        await using var rig = new GoogleAccountRig();
        var phone = await PhoneAsync(rig, 6);
        await CrawlAsync(rig, phone);
        Check(await FoundAsync(rig) == 6 && phone.Pages == 3, "the first walk did not finish");
        phone.Arrive(5);
        await CrawlAsync(rig, phone, stopAtPage: 1);
        Check(await FoundAsync(rig) == 8, "the catch-up was not stopped after one page");
        phone.Arrive(3);
        await CrawlAsync(rig, phone);
        Check(await FoundAsync(rig) == 14, $"{await FoundAsync(rig)} of 14 messages were found after a stopped catch-up");
        // Two pages left of the catch-up, then the newest two back to where it had begun.
        Check(phone.Pages == 4, $"finishing took {phone.Pages} pages");
        await CrawlAsync(rig, phone);
        Check(phone.Pages == 0, $"a conversation with nothing new was read again, {phone.Pages} pages");
        Console.WriteLine("PASS Google history: messages that arrived while a catch-up was stopped are fetched once it finishes");
    }

    // A phone that does not answer the crawl's own conversation list is asked again later; a refusal ends the run.
    private static async Task ListReadAgainAsync()
    {
        await using (var rig = new GoogleAccountRig())
        {
            var phone = await PhoneAsync(rig, 6);
            // The inbox once, then the archive once.
            phone.ListFailures = new(["phone_unavailable", "", "phone_unavailable"]);
            await CrawlAsync(rig, phone);
            Check(await FoundAsync(rig) == 6, $"{await FoundAsync(rig)} of 6 messages were found after a list the phone did not answer");
            Check(phone.Lists == 5, $"the lists were read {phone.Lists} times");
        }
        foreach (var refusal in new[] { "rate_limited", "authentication_required", "access_denied" })
        {
            await using var rig = new GoogleAccountRig();
            var phone = await PhoneAsync(rig, 6);
            phone.ListFailures = new([refusal]);
            await CrawlAsync(rig, phone);
            Check(phone.Lists == 1 && phone.Pages == 0, $"{refusal}: the phone was asked again");
        }
        Console.WriteLine("PASS Google history: a conversation list the phone did not answer is read again, and a refused one is not");
    }

    private static async Task<Phone> PhoneAsync(GoogleAccountRig rig, int messages)
    {
        var phone = new Phone();
        phone.Arrive(messages);
        rig.Answer("ui.chatList", parameters => Task.FromResult(phone.List(parameters)));
        rig.Answer("ui.archivePage", parameters => Task.FromResult(phone.Page(parameters)));
        rig.Google.IndexPace = AtOnce;
        rig.Archive.LoadRetryAfter = TimeSpan.Zero;
        await rig.SaveSessionAsync();
        await Within(rig.Google.DiscoverAsync());
        return phone;
    }

    // One run of the crawl, to its end or, as the server stopping ends it, with the page it is reading its last.
    private static async Task CrawlAsync(GoogleAccountRig rig, Phone phone, int stopAtPage = 0)
    {
        phone.Lists = phone.Pages = 0;
        phone.Reading = page => { if (page == stopAtPage) rig.Google.HistoryIndexingEnabled = false; };
        rig.Google.HistoryIndexingEnabled = true;
        await Until(() => rig.Google.SearchScopeDescription, said => said.Contains("saved", StringComparison.Ordinal) && !said.Contains("indexing older", StringComparison.Ordinal),
            "the crawl's run ending");
        rig.Google.HistoryIndexingEnabled = false;
    }

    private static async Task<int> FoundAsync(GoogleAccountRig rig) =>
        (await Within(rig.Google.SearchAsync(new SearchRequest("synthetic", SearchKind.Messages)))).Items.Select(hit => hit.Message!.Id).Distinct().Count();

    // A phone with one conversation, two messages to a page: the newest page without a cursor, and each older one from
    // the cursor the page before it gave.
    private sealed class Phone
    {
        private static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        private readonly List<GoogleMessage> newestFirst = [];

        public int Lists { get; set; }
        public int Pages { get; set; }
        // What the next list reads fail with, in turn; "" for one that is answered.
        public Queue<string> ListFailures { get; set; } = new();
        public Action<int>? Reading { get; set; }

        public void Arrive(int count)
        {
            for (; count > 0; count--)
                newestFirst.Insert(0, new($"m{newestFirst.Count + 1}", "c1", "p1", $"synthetic {newestFirst.Count + 1}", Start.AddMinutes(newestFirst.Count + 1), "INCOMING_COMPLETE"));
        }

        public object? List(JsonElement parameters)
        {
            // The connection reads the list without a folder; the crawl names each.
            if (!parameters.TryGetProperty("folder", out var folder)) return Array.Empty<GoogleChat>();
            Lists++;
            if (ListFailures.TryDequeue(out var code) && code.Length > 0) throw new InvalidOperationException(code);
            return folder.GetString() == "inbox"
                ? new[] { new GoogleChat("c1", "Synthetic", [], "", newestFirst[0].At, false, false) } : Array.Empty<GoogleChat>();
        }

        public object? Page(JsonElement parameters)
        {
            Reading?.Invoke(++Pages);
            var cursor = parameters.GetProperty("cursor");
            var from = cursor.ValueKind == JsonValueKind.Null ? 0 : newestFirst.FindIndex(message => message.Id == cursor.GetProperty("lastItemID").GetString()) + 1;
            var page = newestFirst.Skip(from).Take(2).ToArray();
            return new { messages = page, cursor = from + page.Length < newestFirst.Count ? new { lastItemID = page[^1].Id } : null, total = newestFirst.Count };
        }
    }

    private static void Check(bool value, string what)
    {
        if (!value) throw new Exception("Google crawl: " + what);
    }
}
