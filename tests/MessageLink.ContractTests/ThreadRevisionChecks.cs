using System.Runtime.CompilerServices;
using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Protocol;

// The one rule for whether a thread copy takes a change: the table of cases in Fixtures/thread-copy-cases.json, which the
// phone's WholeHistoryTest holds its own rule to, held here to ThreadRevision, the rule every copy on the PC takes changes by.
internal static class ThreadRevisionChecks
{
    public static void Run()
    {
        var path = Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "thread-copy-cases.json");
        using var file = JsonDocument.Parse(File.ReadAllText(path));
        var changes = file.RootElement.GetProperty("changes").EnumerateArray().ToArray();
        var answers = file.RootElement.GetProperty("answers").EnumerateArray().ToArray();
        var applied = file.RootElement.GetProperty("applied").EnumerateArray().ToArray();
        var syncs = file.RootElement.GetProperty("syncs").EnumerateArray().ToArray();
        Check(changes.Length >= 15 && answers.Length >= 4 && applied.Length >= 7 && syncs.Length >= 6, "the table is there");
        foreach (var item in changes)
        {
            var name = item.GetProperty("name").GetString()!;
            var copy = item.GetProperty("copy").GetString();
            var c = item.GetProperty("change");
            var change = new HistoryChange("chat", c.GetProperty("from").GetString()!, c.GetProperty("to").GetString()!, [], [],
                Reset: c.TryGetProperty("reset", out var reset) && reset.GetBoolean(), Truncated: c.TryGetProperty("truncated", out var truncated) && truncated.GetBoolean());
            var take = ThreadRevision.Take(copy, change);
            var expected = item.GetProperty("take").GetString();
            Check(take.ToString().Equals(expected, StringComparison.OrdinalIgnoreCase), $"{name}: {take}, not {expected}");
            if (take == ChangeTake.Follows) Check(ThreadRevision.After(copy, change) == item.GetProperty("after").GetString(), $"{name}: after");
        }
        foreach (var item in answers)
        {
            var name = item.GetProperty("name").GetString()!;
            Check(ThreadRevision.Ahead(item.GetProperty("copy").GetString(), item.GetProperty("answer").GetString()!) == item.GetProperty("ahead").GetBoolean(), name);
        }
        foreach (var item in applied)
        {
            string[] removed = [.. Messages(item, "removed").Select(message => message.Id)];
            MessageLink.Protocol.ThreadState copy = new([.. Messages(item, "copy")], "e1.4", item.GetProperty("more").GetBoolean());
            Holds(item, "a change", ThreadCopies.Taking(copy, new("chat", "e1.4", "e1.7", Messages(item, "changed"), removed), 100).Next.Messages);
            Holds(item, "a sync", ThreadCopies.Synced(copy, new("e1.7", false, Messages(item, "changed"), removed, false, false)).Messages);
        }
        foreach (var item in syncs)
        {
            bool Says(string what) => item.TryGetProperty(what, out var value) && value.GetBoolean();
            var next = ThreadCopies.Synced(new([.. Messages(item, "copy")], "e1.4", Says("more")), new("e1.7", Says("reset"), Messages(item, "changed"), [], Says("moreOlder"), Says("complete")));
            Holds(item, "a sync", next.Messages);
            Check(next.MoreOlder == Says("nowMore") && next.Revision == "e1.7", $"{item.GetProperty("name").GetString()}: more is {next.MoreOlder}");
        }
        // Every copy on the PC takes changes by it: the copies follow the one rule, and nothing else compares revisions.
        var copies = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.Protocol", "ThreadCopies.cs"));
        Check(copies.Contains("ThreadRevision.Take(", StringComparison.Ordinal), "the copies take changes by a rule of their own");
        Console.WriteLine($"PASS A thread copy takes a change by the one table the phone holds too ({changes.Length} changes, what {applied.Length} put in, {answers.Length + syncs.Length} sync answers)");
    }

    private static ChatMessage[] Messages(JsonElement item, string property) => [.. item.GetProperty(property).EnumerateArray().Select(minute => Message(minute.GetInt32()))];

    private static void Holds(JsonElement item, string taken, IEnumerable<ChatMessage> messages)
    {
        var now = string.Join(",", messages.Select(message => message.Id));
        Check(now == string.Join(",", Messages(item, "now").Select(message => message.Id)), $"{item.GetProperty("name").GetString()}, {taken}: {now}");
    }

    private static ChatMessage Message(int minute) => new("m" + minute, "chat", "p", "Synthetic", DateTimeOffset.UnixEpoch.AddMinutes(minute), minute.ToString("D4"), "Synthetic", "text",
        false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ThreadRevisionChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
