using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

internal static class SharedContentChecks
{
    public static async Task RunAsync()
    {
        await NotYetAsync();
        var photo = new MessageAttachment("photo", "img", "image/jpeg", null, false, false, false, "photo-id");
        var link = photo with { Link = "https://example.com/share", Name = "Shared post" };
        var audio = photo with { Type = "audio", MimeType = "audio/mpeg", IsVoiceNote = true };
        var file = photo with { Type = "file", MimeType = "application/pdf" };
        var message = new ChatMessage("same-id", "messenger:test", "sender", null, DateTimeOffset.UtcNow, "1",
            "https://example.com/share and <a href='https://example.com/other'>another</a>", "text", false, false, false,
            null, null, [photo, link, audio, file], [], new(null, null, null, null, new Dictionary<string, bool?>()));
        Check(SharedContent.Collect([message], SharedContentKind.Links).Count == 2);
        Check(SharedContent.Collect([message], SharedContentKind.Media).Count == 1);
        Check(SharedContent.Collect([message], SharedContentKind.Audio).Single().Attachment == audio);
        Check(SharedContent.Collect([message], SharedContentKind.Files).Single().Attachment == file);
        var deleted = file with { Name = "Gone.pdf", MimeType = null, Id = null, Availability = AttachmentAvailability.Deleted };
        Check(SharedContent.Collect([message with { Attachments = [file, deleted] }], SharedContentKind.Files).Single().Attachment == file);
        Console.WriteLine("PASS Shared content separates link previews, media, documents and audio without duplicate links");
        var otherSource = message with { ChatId = "instagram:other", Timestamp = message.Timestamp.AddDays(-1) };
        Check(SharedContent.Collect([otherSource, message, message], SharedContentKind.Media).Select(item => item.Message.ChatId).SequenceEqual([message.ChatId, otherSource.ChatId]));
        foreach (var kind in Enum.GetValues<SharedContentKind>())
            Check(SharedContent.Collect([message with { IsDeleted = true }, otherSource with { IsHidden = true }], kind).Count == 0);
        var unsafeLink = message with { Text = "<a href='javascript:bad'>bad</a>", Attachments = [link with { Link = "file:///private" }] };
        Check(SharedContent.Collect([unsafeLink], SharedContentKind.Links).Count == 0);
        Console.WriteLine("PASS Shared content keeps source identity and excludes hidden, deleted and unsafe destinations");
        Gallery(message with { Attachments = [] });
        Matching();
        var health = new ConnectionHealth();
        health.Observe(new(RealtimeKind.MessageChanged, "gvoice:account:thread"));
        Check(health.LastEvent("gvoice:account:") is not null && health.LastEvent("gvoice:other:") is null);
        health.Confirmed(message with { IsOutgoing = true, Delivery = message.Delivery with { SendState = "PENDING" } });
        Check(health.LastConfirmedSend("messenger:") is null);
        health.Confirmed(message with { IsOutgoing = true, Delivery = message.Delivery with { SendState = "SUCCESS" } });
        Check(health.LastConfirmedSend("messenger:") is not null && health.LastConfirmedSend("instagram:") is null);
        // An added account's activity, sends and connections are its own, by the scope its card reads (ConnectionHealthCards), never the first account's.
        const string added = "messenger:account:0123456789abcdef0123456789abcdef:";
        var several = new ConnectionHealth();
        var connected = new List<string>();
        several.Connected += connected.Add;
        several.Observe(new(RealtimeKind.MessageChanged, added + "thread", Scope: added));
        several.Confirmed(message with { ChatId = added + "thread", IsOutgoing = true, Delivery = message.Delivery with { SendState = "SENT" } });
        Check(several.LastEvent(added) is not null && several.LastEvent("messenger:") is null);
        Check(several.LastConfirmedSend(added) is not null && several.LastConfirmedSend("messenger:") is null);
        foreach (var scope in new[] { added, "messenger:", "gvoice:0123456789abcdef:", "hermes:" }) several.Observe(new(RealtimeKind.Connected, Scope: scope));
        Check(connected.SequenceEqual([added, "messenger:", "gvoice:0123456789abcdef:", "hermes:"]) && several.LastEvent("messenger:") is not null);
        // What names no one account is nobody's: every Voice number at once, a malformed account, an event for everything.
        foreach (var scope in new[] { "gvoice:", "messenger:account:bad:", null }) several.Observe(new(RealtimeKind.Connected, Scope: scope));
        Check(connected.Count == 4);
        Console.WriteLine("PASS Connection health isolates accounts and reports only confirmed outgoing sends");
    }
    // A service that answers "not yet" while the dialog reads back: earlier items stay on offer from the same place, and
    // only the person's own press asks again.
    private static async Task NotYetAsync()
    {
        var row = new ChatMessage("m", "messenger:test", "sender", null, DateTimeOffset.UtcNow, "1", null, "text", false, false, false,
            null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
        Page<ChatMessage> notYet = new([], true, null, null), last = new([row], false, null, null);
        Page<ChatMessage> Good(string cursor) => new([row], true, cursor, null);
        var answers = new Queue<Page<ChatMessage>>([Good("c1"), notYet, notYet, Good("c2"), last]);
        var asked = new List<string?>();
        var pages = new SharedContentPages();
        // As the dialog reads: false when nothing was asked.
        async Task<bool?> ReadAsync(bool byItself)
        {
            if (!pages.MayRead(byItself)) return null;
            asked.Add(pages.Cursor);
            await Task.Yield();
            return pages.Take(answers.Dequeue());
        }
        Check(!pages.MayRead(false) && pages.Take(answers.Dequeue()) && pages is { HasMore: true, Cursor: "c1" });
        Check(await ReadAsync(byItself: true) == false && pages is { HasMore: true, Cursor: "c1" });
        // The grid still has room and the person still scrolls: neither asks the service again.
        for (var fill = 0; fill < 5; fill++) Check(await ReadAsync(byItself: true) is null);
        Check(asked.SequenceEqual(["c1"]));
        // One press, one request, from the same place; then what came lets the dialog read on.
        Check(await ReadAsync(byItself: false) == false && await ReadAsync(byItself: true) is null);
        Check(await ReadAsync(byItself: false) == true && pages is { HasMore: true, Cursor: "c2" });
        Check(await ReadAsync(byItself: true) == true && pages.HasMore == false && await ReadAsync(byItself: false) is null);
        Check(asked.SequenceEqual(["c1", "c1", "c1", "c2"]));
        // The newest page itself can be "not yet".
        var opened = new SharedContentPages();
        Check(!opened.Take(notYet) && opened is { HasMore: true, Cursor: null } && !opened.MayRead(true) && opened.MayRead(false));
        // An end is an end: nothing more, the same place again, or rows with no way further back.
        foreach (var end in new Page<ChatMessage>[] { new([], false, null, null), new([row], true, null, null) })
        {
            var ended = new SharedContentPages();
            Check(ended.Take(end) && !ended.HasMore);
        }
        var repeated = new SharedContentPages();
        Check(repeated.Take(Good("c1")) && repeated.Take(Good("c1")) && !repeated.HasMore);
        // The open conversation's window keeps the place itself.
        opened.Follow(true);
        Check(opened.MayRead(true));
        opened.Follow(false);
        Check(!opened.MayRead(false));
        Console.WriteLine("PASS Shared content keeps offering earlier items after a \"not yet\", and asks again only when pressed");
    }
    // What the Media tab shows: each picture once, newest first, under its day's heading, whatever messages carry it.
    private static void Gallery(ChatMessage message)
    {
        var now = new DateTimeOffset(2026, 9, 21, 16, 0, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 9, 21, 16, 0, 0)));
        MessageAttachment Photo(string? id, string type = "img") => new(id + ".jpg", type, null, null, false, false, false, id);
        ChatMessage At(string id, int daysAgo, params MessageAttachment[] attachments) =>
            message with { Id = id, SortKey = id, Timestamp = now.AddDays(-daysAgo), Text = null, Attachments = attachments };
        var sentAgain = At("again", 0, Photo("a") with { Name = "again.jpg" });
        var older = At("older", 40, Photo("a"), Photo("b"), Photo("clip", "video"), Photo(null));
        var all = SharedMedia.Collect([older, sentAgain, sentAgain]);
        Check(all.Select(item => item.Key).SequenceEqual(["a", "b", "clip"]) && all[0].Message == sentAgain && all[0].Attachment.Name == "again.jpg");
        Check(all.Select(item => item.IsVideo).SequenceEqual([false, false, true]));
        var groups = SharedMedia.Group(all, now);
        Check(groups.Select(group => group.Items.Count).SequenceEqual([1, 2]) && groups[0].Heading == "Today" && groups[1].Heading == PhotoGalleryGrouping.Heading(older.Timestamp, now));
        // Read again: a reaction changes the message and not its tile, a picture the phone has finished downloading does.
        var again = SharedMedia.Collect([older with { Text = "edited" }, sentAgain]);
        Check(again.Select(item => item.Drawn).SequenceEqual(all.Select(item => item.Drawn)));
        Check(all[0].Drawn != (all[0] with { Attachment = all[0].Attachment with { Availability = "preview" } }).Drawn && all[0].Drawn != all[1].Drawn);
        Console.WriteLine("PASS Shared media lists a picture carried by two messages once, with its newest message, under its day's heading");
    }
    // A list that is matched to what is wanted keeps the rows both have, whatever came, went or moved.
    private static void Matching()
    {
        var listed = new System.Collections.ObjectModel.ObservableCollection<string>();
        var changes = 0;
        listed.CollectionChanged += (_, _) => changes++;
        int To(params string[] wanted)
        {
            changes = 0;
            CollectionReordering.Match(listed, wanted, row => row, wants => wants, wants => wants);
            Check(listed.SequenceEqual(wanted));
            return changes;
        }
        Check(To("a", "b", "c") == 3 && To("a", "b", "c") == 0);
        Check(To("a", "b", "c", "d", "e") == 2);   // Earlier ones arrive at the end.
        Check(To("new", "a", "b", "c", "d", "e") == 1);
        Check(To("new", "a", "c", "d", "e") == 1);
        To("e", "d", "c", "a", "new");
        To("x", "c", "y");
        Check(To() == 3);
        // Two that look the same are two rows, whichever goes.
        To("b", "a", "a"); To("a", "b"); To("a", "b", "a", "a"); To("a", "a", "b");
        // Any list from any other, against the plainest rule: the wanted order, and every row that could stay is the object it was.
        var random = new Random(7);
        for (var round = 0; round < 2000; round++)
        {
            int[] before = [.. Enumerable.Range(0, random.Next(9)).Select(_ => random.Next(6))], after = [.. Enumerable.Range(0, random.Next(9)).Select(_ => random.Next(6))];
            var rows = new System.Collections.ObjectModel.ObservableCollection<Row>(before.Select(id => new Row(id)));
            var first = rows.ToArray();
            CollectionReordering.Match(rows, after, row => row.Id, id => id, id => new Row(id));
            Check(rows.Select(row => row.Id).SequenceEqual(after) && rows.Distinct().Count() == after.Length);
            Check(rows.Count(first.Contains) == after.GroupBy(id => id).Sum(group => Math.Min(group.Count(), before.Count(id => id == group.Key))));
        }
        // A long list is walked a few times over, however it is filtered or turned, never once for each of its rows.
        var numbers = new System.Collections.ObjectModel.ObservableCollection<Counted>(Enumerable.Range(0, 1000).Select(n => new Counted(n)));
        foreach (var wanted in new[] { Enumerable.Range(1, 999), Enumerable.Range(1, 999).Where(n => n % 2 == 0), Enumerable.Range(0, 1000), Enumerable.Range(0, 1000).Reverse() })
        {
            Counted[] next = [.. wanted.Select(n => new Counted(n))];
            Counted.Compared = 0;
            CollectionReordering.Match(numbers, next, row => row, row => row, row => row);
            Check(numbers.Select(row => row.Id).SequenceEqual(next.Select(row => row.Id)) && Counted.Compared < 20_000);
        }
        Console.WriteLine("PASS A shared content list keeps the rows it still wants when earlier ones arrive or one goes");
    }
    private sealed class Row(int id) { public int Id => id; }
    private readonly struct Counted(int id) : IEquatable<Counted>
    {
        public static int Compared;
        public int Id => id;
        public bool Equals(Counted other) { Compared++; return Id == other.Id; }
        public override bool Equals(object? other) => other is Counted counted && Equals(counted);
        public override int GetHashCode() => Id;
    }
    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) { if (!value) throw new InvalidOperationException($"Shared content contract failed at line {line}."); }
}
