using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

internal static class MessageTextChecks
{
    public static void Run()
    {
        var runs = MessageText.Parse("See https://facebook.com/example. Then (https://example.org/a(b)).");
        Check(runs.Count(r => r.Link is not null) == 2 && runs.Last(r => r.Link is not null).Text == "https://example.org/a(b)");
        Console.WriteLine("PASS Plain web URLs become links without trailing prose punctuation");
        foreach (var address in new[] { "cvs.co/synthetic", "i.cvs.com/synthetic", "www.example.com", "example.org/a(b)?x=1&y=2#top" })
        {
            var text = $"Details:{address}. Next";
            runs = MessageText.Parse(text);
            var linked = runs.Single(r => r.Link is not null);
            Check(linked.Text == address && linked.Link == new Uri("https://" + address));
            Check(string.Concat(runs.Select(r => r.Text)) == text);
        }
        AddressEnds();
        runs = MessageText.Parse("[i.cvs.com/synthetic] (cvs.co/synthetic). https://example.org/next");
        Check(runs.Count(r => r.Link is not null) == 3 && runs.First(r => r.Link is not null).Text == "i.cvs.com/synthetic");
        Console.WriteLine("PASS Bare Voice-style web addresses retain text and open HTTPS after colons and punctuation");
        foreach (var plain in new[] { "report.pdf", "version 1.2.3", "person@example.com/path", "ftp://example.com/path",
            "file:///example.com/path", "javascript:example.com/path", "mailto:example.com/path", "tel:example.com/path",
            "https://user:pass@example.com/path" })
            Check(MessageText.Parse(plain).All(r => r.Link is null));
        Console.WriteLine("PASS Bare-link detection excludes email addresses, other schemes and invalid explicit links");
        foreach (var (text, address) in new[] { ("Synthetic@example.com still valid?", "Synthetic@example.com"),
            ("write to first.last+tag@mail.example.org.", "first.last+tag@mail.example.org"), ("(a@b.example)", "a@b.example") })
        {
            runs = MessageText.Parse(text);
            var mail = runs.Single(r => r.Link is not null);
            Check(mail.Text == address && mail.Link!.Scheme == "mailto" && !MessageText.IsWeb(mail.Link) && string.Concat(runs.Select(r => r.Text)) == text);
        }
        Check(MessageText.Parse("a@localhost").All(r => r.Link is null));
        Console.WriteLine("PASS Email addresses open a new mail, as Messages for Web links them, and are never web links");
        // What a person typed is shown as typed on every service; only an address in it is a link, to itself.
        foreach (var chat in new[] { "google-direct:1", "messenger:1", "gvoice:1", "instagram:1", "hermes:default" })
            foreach (var typed in new[] { "<b>x</b> &amp; y", "2 < 3 and 5 > 4", "a <- b", "<script>alert(1)</script>", "<a href='https://example.org/'>words</a>" })
            {
                var message = Message(chat, typed, "text");
                Check(MessageText.PlainText(message) == typed && string.Concat(MessageText.Parse(MessageText.PlainText(message)).Select(r => r.Text)) == typed);
                Check(MessageText.Parse(typed).All(r => !r.Bold && (r.Link is null || r.Link.OriginalString == r.Text)));
            }
        Console.WriteLine("PASS Tags, entities and comparisons someone typed are shown as typed, never as formatting or a link");
        GoogleNotes();
    }

    // Google's notes come as markup, and only its: read as words where the server reads them, and where a row saved before that is shown. The cases are
    // Fixtures/note-words-cases.json, which the phone's NoteLinesTest reads too.
    private static void GoogleNotes()
    {
        using var file = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "note-words-cases.json")));
        var notes = file.RootElement.GetProperty("notes").EnumerateArray().ToArray();
        Check(notes.Length >= 25);
        var chat = new GoogleChat("g", "Synthetic", [new("p1", "Alex", false, "p1")], "", DateTimeOffset.UnixEpoch, false, false);
        foreach (var item in notes)
        {
            string? Of(string property) => item.TryGetProperty(property, out var value) ? value.GetString() : null;
            var (name, markup, words) = (Of("case"), Of("markup")!, Of("words")!);
            var kept = Of("kept") ?? words;
            void Is(string? got, string expected, string what) { if (got != expected) throw new Exception($"Note \"{name}\", {what}: \"{got}\""); }
            var saved = Message("google-direct:1", markup, "system");
            Is(MessageText.PlainText(saved), words, "a row saved as it came");
            var note = GoogleModels.Map(new GoogleMessage("n", "g", "p1", markup, DateTimeOffset.UnixEpoch, "TOMBSTONE_SHOW_LINK_PREVIEWS"), chat);
            Check(note.Type == "system");
            Is(note.Text, kept, "as the server passes it on");
            Is(MessageText.PlainText(note), words, "read from the server");
            Is(GoogleModels.Map(new GoogleMessage("n", "g", "p1", markup, DateTimeOffset.UnixEpoch, "INCOMING_COMPLETE"), chat).Text, markup, "typed by a person");
            Is(MessageText.PlainText(saved with { ChatId = "messenger:1" }), MessageText.PlainText(markup), "a note of another service");
        }
        Console.WriteLine($"PASS {notes.Length} notes of Google's are read as their words, without tags or links, and nothing a person wrote is taken for markup");
    }
    private static ChatMessage Message(string chat, string text, string type) => new(chat + ":m", chat, "p", "Alex", DateTimeOffset.UnixEpoch, "1", text, type, false,
        false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
    private static void Check(bool value) { if (!value) throw new Exception("Message text assertion failed"); }

    // Fixtures/link-end-cases.json, which the phone's SharedLinksTest reads too.
    private static void AddressEnds()
    {
        using var file = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "link-end-cases.json")));
        var cases = file.RootElement.GetProperty("cases").EnumerateArray().ToArray();
        Check(cases.Length >= 21);
        foreach (var item in cases)
        {
            string Text(string property) => item.GetProperty(property) is { ValueKind: System.Text.Json.JsonValueKind.Array } parts
                ? string.Concat(parts.EnumerateArray().Select(part => part.ValueKind == System.Text.Json.JsonValueKind.String ? part.GetString()
                    : string.Concat(Enumerable.Repeat(part.GetProperty("part").GetString(), part.GetProperty("times").GetInt32())))) : item.GetProperty(property).GetString()!;
            var (name, words) = (item.GetProperty("case").GetString(), Text("words"));
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var runs = MessageText.Parse(words);
            if (timer.ElapsedMilliseconds >= 1000) throw new Exception($"An address ending in \"{name}\" took {timer.ElapsedMilliseconds} ms");
            if (runs.Single(run => run.Link is not null).Text != Text("link") || string.Concat(runs.Select(run => run.Text)) != words) throw new Exception($"An address ending in \"{name}\" was linked wrongly");
        }
        Console.WriteLine($"PASS {cases.Length} addresses end where they do on the phone, however many brackets follow one");
    }
}
