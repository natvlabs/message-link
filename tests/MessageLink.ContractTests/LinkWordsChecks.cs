using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// A link's words never name another site than it opens, and a body draws no character that turns the ones around it: the
// PC's side of Fixtures/link-words-cases.json, which the phone's LinkWordsTest reads too.
internal static class LinkWordsChecks
{
    public static void Run()
    {
        using var fixture = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "link-words-cases.json")));
        var root = fixture.RootElement;
        TestKit.Only(root, "about links lines junk endings drawn");
        var failed = new List<string>();
        void Check(bool value, string what) { if (!value) failed.Add(what); }

        var links = 0;
        foreach (var item in root.GetProperty("links").EnumerateArray())
        {
            TestKit.Only(item, "case words target opens");
            var name = item.GetProperty("case").GetString()!;
            var words = item.GetProperty("words").GetString()!; var target = item.GetProperty("target").GetString()!;
            var runs = HermesMarkdown.Inline($"[{words}]({target})");
            Check(string.Concat(runs.Select(run => run.Text)) == words.Replace("**", "", StringComparison.Ordinal), name + ": the words changed");
            // An address in words that are no link to the target may still be a link to itself.
            bool Opens(MessageTextRun run) => run.Link?.OriginalString == target;
            Check(item.GetProperty("opens").GetBoolean() ? runs.All(Opens) : !runs.Any(Opens), name + ": the link is wrong");
            links++;
        }
        foreach (var item in root.GetProperty("lines").EnumerateArray())
        {
            TestKit.Only(item, "case text links");
            var expected = item.GetProperty("links").EnumerateArray().Select(link => (link[0].GetString()!, link[1].GetString()!)).ToList();
            // Runs of one link that differ only in style are one link.
            var shown = new List<(string Words, string Target)>();
            Uri? last = null;
            foreach (var run in HermesMarkdown.Inline(item.GetProperty("text").GetString()!))
            {
                if (run.Link is { } link && ReferenceEquals(link, last)) shown[^1] = (shown[^1].Words + run.Text, link.OriginalString);
                else if (run.Link is not null) shown.Add((run.Text, run.Link.OriginalString));
                last = run.Link;
            }
            Check(shown.SequenceEqual(expected), item.GetProperty("case").GetString() + ": drew " + string.Join(", ", shown));
            links++;
        }
        // Nothing around a case breaks reading it: a message that throws as it is drawn takes its whole conversation with it.
        string[] junk = [.. root.GetProperty("junk").EnumerateArray().Select(item => item.GetString()!), "\ud800", "\udc00"];
        foreach (var item in root.GetProperty("links").EnumerateArray().Concat(root.GetProperty("lines").EnumerateArray()).Concat(root.GetProperty("drawn").EnumerateArray()))
            foreach (var around in junk)
            {
                var written = item.TryGetProperty("words", out var words) ? words.GetString()! : item.GetProperty("text").GetString()!;
                var target = item.TryGetProperty("target", out var opens) ? opens.GetString()! : "https://shop.example/";
                foreach (var text in new[] { around + written + around, $"[{around}{written}{around}]({target})", $"{around}[{written}]({target}){around}", $"[{written}]({target}{around})" })
                    try { HermesMarkdown.Parse(text); MessageText.Parse(text); }
                    catch (Exception ex) { failed.Add(item.GetProperty("case").GetString() + " around " + around + ": " + ex.GetType().Name); break; }
            }
        // However many brackets are left out after an address, or pieces go on from it, a line is drawn without a wait.
        foreach (var (text, count) in new[] { ("https://one.example/" + new string(')', 60000) + "[docs](https://two.example/)", 2),
            ("https://one.example/" + new string('(', 20000) + string.Concat(Enumerable.Repeat("**)**x", 6000)) + "[docs](https://two.example/)", 1),
            // Far past what a reply holds, so that counting the address again at each piece can't pass.
            ("https://one.example/" + new string('(', 600000) + string.Concat(Enumerable.Repeat("`)`x", 180000)) + "[docs](https://two.example/)", 1) })
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            Check(HermesMarkdown.Inline(text).Where(run => run.Link is not null).Select(run => run.Link!.OriginalString).Distinct().Count() == count, "a long line drew other links");
            Check(clock.Elapsed < TimeSpan.FromSeconds(2), $"a long line took {clock.ElapsedMilliseconds} ms");
        }
        // So is an address whose host is as long as a message, every letter of it another.
        var letters = string.Concat(Enumerable.Range(0x4E00, 20000).Select(char.ConvertFromUtf32));
        var reading = System.Diagnostics.Stopwatch.StartNew();
        Check(MessageText.Parse("https://" + letters).Concat(HermesMarkdown.Inline($"[docs](https://{letters}/) https://{letters}.example/a")).All(run => run.Link is null), "a host as long as a message is a link");
        Check(reading.Elapsed < TimeSpan.FromSeconds(2), $"a host as long as a message took {reading.ElapsedMilliseconds} ms");
        // No character has a form that breaks it either: each one that is no character, and each half of one standing alone.
        IEnumerable<string> nothings = [.. Enumerable.Range(0xFDD0, 32).Concat(Enumerable.Range(0, 17).SelectMany(plane => new[] { plane << 16 | 0xFFFE, plane << 16 | 0xFFFF })).Select(char.ConvertFromUtf32),
            .. Enumerable.Range(0xD800, 0x800).Select(half => ((char)half).ToString())];
        foreach (var nothing in nothings)
            foreach (var text in new[] { $"{nothing}[bank](https://one.example/){nothing}[.example](https://one.example/)", $"[a{nothing}.example{nothing}](https://one.example/{nothing})", $"https://one.example/{nothing},{nothing}" })
                try { foreach (var run in HermesMarkdown.Inline(text).Concat(MessageText.Parse(text))) _ = run.Link?.AbsoluteUri; }
                catch (Exception ex) { failed.Add(string.Join(" ", nothing.Select(c => ((int)c).ToString("X4"))) + ": " + ex.GetType().Name); break; }
        foreach (var ending in root.GetProperty("endings").EnumerateArray().Select(item => item.GetString()!))
            Check(HermesMarkdown.Inline($"[see notes.{ending}](https://shop.example/)") is [{ Link.Host: "shop.example" }], "a ." + ending + " file read as a site");
        var drawn = 0;
        foreach (var item in root.GetProperty("drawn").EnumerateArray())
        {
            TestKit.Only(item, "case text shown");
            var name = item.GetProperty("case").GetString()!;
            var text = item.GetProperty("text").GetString()!; var shown = item.GetProperty("shown").GetString()!;
            foreach (var chat in new[] { "google-direct:1", "messenger:1", "gvoice:1", "instagram:1" })
            {
                Check(MessageText.PlainText(Message(chat, text)) == shown, name + ": " + chat + " shows other words");
                Check(MessageText.Parse(MessageText.PlainText(Message(chat, text))).All(run => !run.Bold && (run.Link is null || run.Link.OriginalString == run.Text)),
                    name + ": " + chat + " drew markup");
            }
            drawn++;
        }
        Check(links > 40 && drawn > 6, "the shared cases lost their rows");
        if (failed.Count > 0) throw new Exception(string.Join("\n  ", failed));
        Console.WriteLine($"PASS A link's words never name another site than it opens, and bodies draw no overrides ({links} links, {drawn} bodies shared with the phone)");
    }

    private static ChatMessage Message(string chat, string text) => new(chat + ":m", chat, "p", "Alex", DateTimeOffset.UnixEpoch, "1", text, "text", false, false, false, null, null, [], [],
        new(null, null, null, null, new Dictionary<string, bool?>()));
}
