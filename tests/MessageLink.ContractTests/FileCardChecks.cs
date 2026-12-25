using System.Text;
using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// File cards: which colour family a file belongs to, and what a shared contact card says. Synthetic cards only; the
// 555-01xx numbers are reserved for fiction.
internal static class FileCardChecks
{
    public static void Run()
    {
        Check(AttachmentLabel.Category("Lease.PDF", null) == FileCategory.Pdf);
        Check(AttachmentLabel.Category("notes.docx", "application/octet-stream") == FileCategory.Document);
        Check(AttachmentLabel.Category("budget.csv", null) == FileCategory.Spreadsheet);
        Check(AttachmentLabel.Category("deck.pptx", null) == FileCategory.Presentation);
        Check(AttachmentLabel.Category("photos.zip", null) == FileCategory.Archive);
        Check(AttachmentLabel.Category("Alex Morgan.vcf", null) == FileCategory.Contact);
        Check(AttachmentLabel.Category("invite.ics", null) == FileCategory.Calendar);
        Check(AttachmentLabel.Category("attachment", "text/x-vcard") == FileCategory.Contact);
        Check(AttachmentLabel.Category("attachment", "application/pdf") == FileCategory.Pdf);
        Check(AttachmentLabel.Category("recording", "audio/amr") == FileCategory.Audio);
        Check(AttachmentLabel.Category(null, null) == FileCategory.Other && AttachmentLabel.Category("data.bin", "application/octet-stream") == FileCategory.Other);
        Console.WriteLine("PASS File categories read the extension first and fall back to the MIME type");

        var modern = ContactCardFile.Parse("BEGIN:VCARD\r\nVERSION:4.0\r\nFN:Alex Morgan\r\nN:Morgan;Alex;;;\r\n" +
            "TEL;VALUE=uri;TYPE=\"cell,voice\":tel:+1-555-010-0147\r\nEMAIL:alex@example.com\r\nORG:Example Garden Co.;Design\r\nEND:VCARD\r\n");
        Check(modern is { Name: "Alex Morgan", Organization: "Example Garden Co.", Count: 1 } &&
            modern.Phones.SequenceEqual(["+1-555-010-0147"]) && modern.Emails.SequenceEqual(["alex@example.com"]));
        Console.WriteLine("PASS vCard 4 names, tel: numbers, quoted parameters and organization");

        // Unfolding removes exactly one leading space, so the second space here is part of the number.
        var folded = ContactCardFile.Parse("BEGIN:VCARD\nVERSION:3.0\nN:Rivera;Sam;;Dr.;\nTEL;TYPE=CELL:555 010\n  0199\n" +
            "item1.TEL:555 010 0198\nTEL;TYPE=HOME:555 010 0199\nNOTE:Line one\\nline two\\, with a comma\nEND:VCARD\n");
        Check(folded is { Name: "Dr. Sam Rivera", Organization: null, Photo: null } && folded.Phones.SequenceEqual(["555 010 0199", "555 010 0198"]));
        Console.WriteLine("PASS vCard 3 folded lines, grouped properties, duplicate numbers and a name built from N");

        var legacy = ContactCardFile.Parse(Encoding.UTF8.GetBytes((char)0xFEFF + "BEGIN:VCARD\r\nVERSION:2.1\r\n" +
            "N;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:Mart=C3=ADnez;Jos=C3=A9;;;\r\n" +
            "FN;CHARSET=UTF-8;ENCODING=QUOTED-PRINTABLE:Jos=C3=A9 Mart=C3=ADnez=20=\r\nJr.\r\n" +
            "TEL;CELL;PREF:+15550100147\r\nEND:VCARD\r\nBEGIN:VCARD\r\nVERSION:2.1\r\nFN:Second Person\r\nTEL:5550100111\r\nEND:VCARD\r\n"));
        Check(legacy is { Name: "José Martínez Jr.", Count: 2 } && legacy.Phones.SequenceEqual(["+15550100147"]));
        Console.WriteLine("PASS vCard 2.1 quoted-printable soft breaks, a byte order mark, and later cards counted not merged");

        var photo = Convert.ToBase64String([0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4]);
        var pictured = ContactCardFile.Parse($"BEGIN:VCARD\nVERSION:3.0\nFN:Jordan Lee\nPHOTO;ENCODING=b;TYPE=JPEG:{photo[..6]}\n {photo[6..]}\nEND:VCARD");
        var linked = ContactCardFile.Parse("BEGIN:VCARD\nVERSION:4.0\nFN:Jordan Lee\nPHOTO:https://example.com/face.jpg\nEND:VCARD");
        var inline = ContactCardFile.Parse($"BEGIN:VCARD\nVERSION:4.0\nFN:Jordan Lee\nPHOTO:data:image/jpeg;base64,{photo}\nEND:VCARD");
        Check(pictured?.Photo is { Length: 8 } && pictured.Photo[0] == 0xFF && linked is { Photo: null } && inline?.Photo is { Length: 8 });
        Console.WriteLine("PASS Embedded vCard photos decode; a photo at a web address is never fetched");

        Check(ContactCardFile.Parse("BEGIN:VCARD\nVERSION:3.0\nORG:Example Garden Co.\nEND:VCARD")?.Name == "Example Garden Co.");
        Check(ContactCardFile.Parse("BEGIN:VCARD\nVERSION:3.0\nTEL:555 010 0123\nEND:VCARD")?.Name == "555 010 0123");
        Check(ContactCardFile.Parse("BEGIN:VCARD\nVERSION:3.0\nEND:VCARD") is null && ContactCardFile.Parse("not a contact card") is null && ContactCardFile.Parse("") is null);
        Console.WriteLine("PASS Nameless cards fall back to company or number, and non-cards read as nothing");

        SharedContactCards();
        ReusedBubbleMedia();
        CallCardRecording();
        SavesAgain();
    }

    // Fixtures/contact-card-cases.json, which the phone's SharedContactTest reads too; and what only the PC shows, a card's numbers and addresses.
    private static void SharedContactCards()
    {
        using var file = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "contact-card-cases.json")));
        var cases = file.RootElement.GetProperty("cases").EnumerateArray().ToArray();
        Check(cases.Length >= 12);
        foreach (var item in cases)
        {
            var name = item.GetProperty("name").GetString();
            var card = string.Concat(item.GetProperty("lines").EnumerateArray().Select(line => line.ValueKind == JsonValueKind.String ? line.GetString() + "\r\n"
                : string.Concat(Enumerable.Repeat(line.GetProperty("line").GetString() + "\r\n", line.GetProperty("times").GetInt32()))));
            Check(card.Length <= ContactCardFile.ReadLimit);
            var read = Quickly(card, name!);
            if (read?.Name != item.GetProperty("expect").GetString()) throw new Exception($"\"{name}\" read as \"{read?.Name}\"");
        }
        foreach (var item in file.RootElement.GetProperty("files").EnumerateArray())
        {
            var (name, mime) = (item.GetProperty("name").GetString(), item.GetProperty("mime").GetString());
            // As the card judges it (AttachmentCard): by the name it saves.
            var card = AttachmentLabel.Category(ReceivedFiles.SaveName(name, mime, ReceivedFiles.Unnamed), mime) == FileCategory.Contact;
            if (card != item.GetProperty("card").GetBoolean()) throw new Exception($"\"{name}\" sent as {mime} was {(item.GetProperty("card").GetBoolean() ? "no" : "a")} contact card");
        }
        Console.WriteLine($"PASS {cases.Length} contact cards give their names, folded lines undone, each read quickly (the phone holds the same cases)");

        var crowded = Quickly("BEGIN:VCARD\nFN:Sam Rivera\n" + string.Concat(Enumerable.Range(0, 10_000).Select(i => $"TEL:{i}\nEMAIL:{i}@a.b\n")) + "END:VCARD", "a crowded card");
        Check(crowded is { Phones.Count: 100, Emails.Count: 100 } && crowded.Phones[0] == "0" && crowded.Phones[99] == "99");
        Console.WriteLine("PASS A contact card shows its first hundred numbers and addresses, however many it lists");
    }

    private static ContactCardFile? Quickly(string card, string name)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var read = ContactCardFile.Parse(card);
        if (timer.Elapsed > TimeSpan.FromSeconds(1)) throw new Exception($"\"{name}\" took {timer.ElapsedMilliseconds} ms to read");
        return read;
    }

    // A bubble reused for the same message hands each of its controls the attachment at its place in the list the
    // rebuild built it from: one kind per attachment, in message order, so a refreshed file or video reaches its own
    // control.
    private static void ReusedBubbleMedia()
    {
        static MessageAttachment A(string name, string type, string? mime, bool gif = false) => new(name, type, mime, 10, false, gif, false, Id: name);
        MessageAttachment[] message = [A("lease.pdf", "file", "application/pdf"), A("clip", "video", null), A("photo", "img", "image/jpeg"),
            A("loop", "video", "video/mp4", gif: true), A("memo", "audio", "audio/amr"), A("notes.txt", "file", "text/plain"),
            A("film", "file", "video/mp4"), A("still", "file", "image/png"), A("ring.m4a", "file", "audio/mp4")];
        Check(BubbleMedia.Videos(message).Select(a => a.Name).SequenceEqual(["clip", "film"]));
        Check(BubbleMedia.Clips(message).Select(a => a.Name).SequenceEqual(["loop"]));
        Check(BubbleMedia.Recordings(message).Select(a => a.Name).SequenceEqual(["memo"]));
        Check(BubbleMedia.Files(message).Select(a => a.Name).SequenceEqual(["lease.pdf", "notes.txt", "ring.m4a"]));
        var kinds = message.Select(a => new[] { PhotoPresentation.IsPhoto(a), BubbleMedia.Clips([a]).Length > 0, BubbleMedia.Videos([a]).Length > 0,
            BubbleMedia.Recordings([a]).Length > 0, BubbleMedia.Files([a]).Length > 0 }.Count(kind => kind));
        Check(kinds.All(count => count == 1));
        // Pictures are stacked as they were sent: photos side by side make one set, anything else stands alone.
        static string Stack(params MessageAttachment[] sent) => string.Join(" | ", BubbleMedia.Pictures(sent).Select(set => string.Join("+", set.Select(a => a.Name))));
        MessageAttachment p1 = A("p1", "img", null), p2 = A("p2", "img", null), p3 = A("p3", "img", null), clip = A("clip", "video", null), gif = A("gif", "video", "video/mp4", gif: true);
        var card = A("card", "img", null) with { Link = "https://example.com/" };
        Check(Stack(p1, clip, p2) == "p1 | clip | p2" && Stack(clip, p1, p2, gif, p3) == "clip | p1+p2 | gif | p3");
        Check(Stack(p1, p2, p3) == "p1+p2+p3" && Stack(p1, card, p2) == "p1 | card | p2" && Stack() == "");
        Check(Stack(message) == "clip | photo | loop | film | still");

        // The window's half is WinUI: its source is held to building from those lists and refreshing videos and files
        // in place.
        var views = Path.Combine(RepositoryRoot(), "src", "MessageLink.App", "Views");
        var bubble = File.ReadAllText(Path.Combine(views, "MessageBubble.xaml.cs"));
        var reuse = bubble[bubble.IndexOf("var recordings = BubbleMedia.Recordings(message.Attachments);", StringComparison.Ordinal)..];
        reuse = reuse[..reuse.IndexOf("return;", StringComparison.Ordinal)];
        Check(reuse.Contains("BubbleMedia.Videos(message.Attachments)", StringComparison.Ordinal) && reuse.Contains("UpdateVideo(videoControls[i], videos[i])", StringComparison.Ordinal) &&
            reuse.Contains("BubbleMedia.Files(message.Attachments)", StringComparison.Ordinal) && reuse.Contains("cards[i].UpdateAttachment(files[i])", StringComparison.Ordinal));
        Check(bubble.Contains("foreach (var attachment in BubbleMedia.Files(item.Message.Attachments))", StringComparison.Ordinal) &&
            bubble.Contains("foreach (var attachment in BubbleMedia.Recordings(item.Message.Attachments))", StringComparison.Ordinal) &&
            bubble.Contains("sender is Button { Tag: MessageLink.Core.Messaging.MessageAttachment video }", StringComparison.Ordinal));
        Check(File.ReadAllText(Path.Combine(views, "VideoStillTile.cs")).Contains("play.Tag = updated;", StringComparison.Ordinal) &&
            File.ReadAllText(Path.Combine(views, "AttachmentCard.cs")).Contains("public void UpdateAttachment(MessageAttachment updated)", StringComparison.Ordinal));
        // An earlier player's failure, arriving after another started, leaves the one playing now alone.
        Check(File.ReadAllText(Path.Combine(views, "AudioAttachment.cs")).Contains("MediaFailed += (failed, _) => DispatcherQueue.TryEnqueue(() => { if (player != failed) return;", StringComparison.Ordinal));
        Console.WriteLine("PASS A reused bubble's videos, files and recordings take their refreshed attachments in the rebuild's order; only the current player's failure stops playback");
    }

    // The card of a call that is its whole conversation is drawn again at every change to that conversation: read here or
    // on a phone, a transcript come in, a reconnect. The recording in it goes on playing through those.
    private static void CallCardRecording()
    {
        var recording = new MessageAttachment("voicemail", "audio", "audio/mpeg", 10, false, false, true, Id: "gvoice-voicemail:one");
        var unread = new ChatMessage("one", "gvoice:test:call", "caller", null, DateTimeOffset.UtcNow, "1", "Voicemail:", "text", false, false, false,
            null, null, [recording], [], new(null, null, null, null, new Dictionary<string, bool?>())) { CallKind = "voicemail" };
        Check(BubbleMedia.SameRecording(unread, unread));
        Check(BubbleMedia.SameRecording(unread, unread with { Text = "Voicemail: hello", Attachments = [recording with { Name = "Voicemail.mp3", Size = 20 }] }));
        // Another call, another conversation, another recording, or none to go on with.
        Check(!BubbleMedia.SameRecording(unread, unread with { Id = "two" }) && !BubbleMedia.SameRecording(unread, unread with { ChatId = "gvoice:test:other" }));
        Check(!BubbleMedia.SameRecording(unread, unread with { Attachments = [recording with { Id = "gvoice-voicemail:two" }] }));
        Check(!BubbleMedia.SameRecording(unread, unread with { Attachments = [] }) && !BubbleMedia.SameRecording(unread with { Attachments = [] }, unread));
        Check(!BubbleMedia.SameRecording(null, unread) && !BubbleMedia.SameRecording(unread, null) && !BubbleMedia.SameRecording(null, null));
        Console.WriteLine("PASS A voicemail's card keeps its player while its conversation refreshes, and takes a new one for another recording");
    }

    // A file or recording drawn while its service was away offers its save once the service is back.
    private static void SavesAgain()
    {
        var file = new MessageAttachment("lease.pdf", "file", "application/pdf", 10, false, false, false, Id: "file");
        var (connected, asked) = (false, 0);
        var offer = new SaveOffer(file, _ => { asked++; return connected; });
        Check(!offer.CanSave && !offer.Update(file) && !offer.CanSave);
        connected = true;
        Check(offer.Update(file) && offer.CanSave);
        // Offered, it stays so through a disconnect and is not asked again for the same file.
        connected = false;
        asked = 0;
        Check(!offer.Update(file) && offer.CanSave && asked == 0);
        // A refreshed file is the one saved from then on.
        connected = true;
        Check(offer.Update(file with { Name = "Lease 2027.pdf" }) && offer.Attachment.Name == "Lease 2027.pdf" && offer.CanSave && asked == 1);
        Console.WriteLine("PASS A file drawn while its service was away offers its save again when its row next refreshes");
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) { if (!value) throw new Exception($"File card assertion failed at line {line}"); }
}
