using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

internal static class SharedContentChecks
{
    public static Task RunAsync()
    {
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
        Console.WriteLine("PASS Connection health isolates accounts and reports only confirmed outgoing sends");
        return Task.CompletedTask;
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
        Check(again.Zip(all).All(pair => pair.First.Draws(pair.Second)));
        Check(!all[0].Draws(all[0] with { Attachment = all[0].Attachment with { Availability = "preview" } }) && !all[0].Draws(all[1]));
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
            CollectionReordering.Match(listed, wanted, (row, wants) => row == wants, wants => wants);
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
        // One row gone from a long list costs a few passes over it, not one for each row.
        var numbers = new System.Collections.ObjectModel.ObservableCollection<int>(Enumerable.Range(0, 1000));
        var compared = 0;
        CollectionReordering.Match(numbers, [.. Enumerable.Range(1, 999)], (row, wants) => { compared++; return row == wants; }, wants => wants);
        Check(numbers.SequenceEqual(Enumerable.Range(1, 999)) && compared < 5000);
        // The rows themselves are kept through a reversal, not made again: a row can know a download under way.
        object[] first = [new(), new(), new()];
        var rows = new System.Collections.ObjectModel.ObservableCollection<(int Id, object Row)>([(1, first[0]), (2, first[1]), (3, first[2])]);
        CollectionReordering.Match<(int Id, object Row), int>(rows, [3, 2, 4, 1], (row, id) => row.Id == id, id => (Id: id, Row: new object()));
        Check(rows.Select(row => row.Id).SequenceEqual([3, 2, 4, 1]) && rows[0].Row == first[2] && rows[1].Row == first[1] && rows[3].Row == first[0]);
        Console.WriteLine("PASS A shared content list keeps the rows it still wants when earlier ones arrive or one goes");
    }
    private static void Check(bool value) { if (!value) throw new InvalidOperationException("Shared content contract failed."); }
}
