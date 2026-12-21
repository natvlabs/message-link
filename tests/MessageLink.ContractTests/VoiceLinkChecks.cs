using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// Which Google Voice calls show inside which Google Messages conversation: the table of cases in Fixtures/voice-link-cases.json, which the phone's
// VoiceLinkTest holds its own rule to, asked of MergedConversations as a client holds it: the server's index in the shared state, the merges the person
// made, and the rows the list has seen.
internal static class VoiceLinkChecks
{
    private const string FirstAccount = "0123456789abcdef", Caller = "+12025550110", TextId = "google-direct:sam";
    private static readonly DateTimeOffset At = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly MessageDelivery NoDelivery = new(null, null, null, null, new Dictionary<string, bool?>());

    public static async Task RunAsync()
    {
        var path = Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "voice-link-cases.json");
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        var callers = file.RootElement.GetProperty("callers").EnumerateObject().ToDictionary(c => c.Name, c => c.Value.GetString()!);
        var cases = file.RootElement.GetProperty("cases").EnumerateArray().ToArray();
        Check(cases.Length >= 40, "the table is there");
        foreach (var item in cases)
        {
            var name = TestKit.Only(item, "name enabled targets texts calls unread merges unmerged expect").GetProperty("name").GetString()!;
            var texts = item.TryGetProperty("texts", out var listed) ? listed.EnumerateArray().Select(Text).ToArray() : [Text(default)];
            var rows = texts.Concat(item.GetProperty("calls").EnumerateArray().Select(call => Voice(call.GetProperty("id").GetString()!, call))).ToArray();
            var store = new MemoryState();
            var state = new PrivateState(store, new FakeTokens(TestKit.LocalKey));
            var merges = new MergedConversations(state);
            foreach (var members in List(item, "merges"))
                await merges.MergeAsync("Synthetic merge", [.. members.EnumerateArray().Select(m => Member(m.GetString()!, rows))]);
            var targets = item.TryGetProperty("targets", out var named) ? named.EnumerateObject().ToDictionary(t => callers[t.Name], t => t.Value.GetString()!)
                : new() { [callers[Caller]] = TextId };
            var index = new VoiceLinkIndex(item.TryGetProperty("enabled", out var on) ? [.. on.EnumerateArray().Select(a => a.GetString()!)] : [FirstAccount], [], targets,
                [.. List(item, "unread").Select(p => new VoiceReadPoint(TestKit.Only(p, "owner chat").GetProperty("owner").GetString()!, p.GetProperty("chat").GetString()!, "event", At, "missed"))]);
            await store.WriteAsync(PrivateState.KeyOf((await state.ProfileAsync())!, "preferences", "voice-links"), VoiceLinkIndex.Encode(index));
            await merges.ReloadAsync();
            merges.Observe(rows);
            foreach (var id in List(item, "unmerged"))
            {
                Check(merges.Find(id.GetString()!) is { VoiceCalls: not null }, $"\"{name}\" links {id} before it is taken apart");
                await merges.UnmergeAsync(id.GetString()!);
            }
            var shown = merges.GroupIds.Where(id => merges.Find(id)!.VoiceCalls is not null).Select(id =>
                Shown(id, merges.Members(id).Skip(1).Select(m => m.Id), merges.UnlistedCalls(id).Select(p => p.Chat)));
            var expect = item.GetProperty("expect").EnumerateObject().Select(e =>
                Shown(e.Name, List(TestKit.Only(e.Value, "calls unlisted"), "calls").Select(c => c.GetString()!), List(e.Value, "unlisted").Select(c => c.GetString()!)));
            var (had, wanted) = (string.Join("; ", shown.Order(StringComparer.Ordinal)), string.Join("; ", expect.Order(StringComparer.Ordinal)));
            Check(had == wanted, $"\"{name}\" shows [{had}], not [{wanted}]");
        }
        Console.WriteLine($"PASS Voice link: {cases.Length} cases, which Google Voice calls show inside which Google Messages conversation (the phone holds the same table)");
    }

    private static string Shown(string id, IEnumerable<string> calls, IEnumerable<string> unlisted) =>
        $"{id} calls {string.Join(",", calls.Order(StringComparer.Ordinal))} unlisted {string.Join(",", unlisted.Order(StringComparer.Ordinal))}";

    // A merge's member: the row held here, or one the list has not shown, which the merge keeps its own copy of.
    private static ChatSummary Member(string id, ChatSummary[] rows) => rows.FirstOrDefault(r => r.Id == id) ??
        (GoogleVoiceIds.Parse(id) is not null ? Voice(id, default) : Row(id, id.StartsWith("messenger:", StringComparison.Ordinal) ? "Messenger" : "Instagram", [new("person", "Sam")]));

    private static ChatSummary Text(JsonElement source)
    {
        var number = Word(TestKit.Only(source, "id number group spam readOnly"), "number") ?? Caller;
        return Row(Word(source, "id") ?? TextId, "Google Messages", [new(number, "Sam", IsSelf: false, Phone: number)]) with
        {
            Type = Flag(source, "group") ? "group" : "single", IsSpam = Flag(source, "spam"), IsReadOnly = Flag(source, "readOnly")
        };
    }

    // As GoogleVoiceModels.Map files a Voice row: every id under its account, a person by number, and a thread named t. a text conversation.
    private static ChatSummary Voice(string id, JsonElement source)
    {
        TestKit.Only(source, "id people kind outgoing hidden deleted noMessage spam group");
        var (key, own) = GoogleVoiceIds.Parse(id)!.Value;
        ChatParticipant Person(string number, bool self) => new(GoogleVoiceIds.Qualify(key, "person:" + number), "Sam", IsSelf: self, Phone: number);
        var people = Has(source, "people", out var listed) ? listed.EnumerateArray().Select(p => Person(TestKit.Only(p, "number self").GetProperty("number").GetString()!, Flag(p, "self"))).ToArray()
            : [Person(Caller, self: false)];
        var message = new ChatMessage(Flag(source, "noMessage") ? "" : id + ":event", id, "", null, At, "0001", null, "system", Flag(source, "outgoing"), Flag(source, "deleted"),
            Flag(source, "hidden"), null, null, [], [], NoDelivery) { CallKind = Word(source, "kind") ?? "missed" };
        return Row(id, GoogleVoiceIds.Network, people) with
        {
            AccountId = GoogleVoiceIds.Account(key), Preview = message, UnreadCount = 1, Type = Flag(source, "group") ? "group" : "single",
            IsSpam = Flag(source, "spam"), IsCallHistory = !own.StartsWith("t.", StringComparison.Ordinal)
        };
    }

    private static ChatSummary Row(string id, string network, ChatParticipant[] people) =>
        new(id, "account", "Sam", network, "single", At, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, people, people.Length);

    private static bool Has(JsonElement item, string name, out JsonElement value)
    {
        value = default;
        return item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out value);
    }
    private static IEnumerable<JsonElement> List(JsonElement item, string name) => Has(item, name, out var value) ? value.EnumerateArray() : [];
    private static string? Word(JsonElement item, string name) => Has(item, name, out var value) ? value.GetString() : null;
    private static bool Flag(JsonElement item, string name) => Has(item, name, out var value) && value.GetBoolean();

    private static void Check(bool value, string what, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at VoiceLinkChecks.cs:{line} {what}");
    }
}
