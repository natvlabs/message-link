using System.Runtime.CompilerServices;
using MessageLink.Presentation.Services;

// What is staged to send, shared by every window's composer: each window's AttachmentTransfers runs on this, and the WinUI
// app cannot be built here, so two windows are two readers of the one module. By account: DraftOwnerChecks.
internal static class StagedAttachmentsChecks
{
    private const string Chat = "messenger:alex", Other = "instagram:sam";

    public static void Run()
    {
        ShownInEveryWindow();
        SentOnceAcrossWindows();
        DrawnThenTaken();
        AnUnsentRemainderComesBack();
        WordsFollowTheSendFromAnyWindow();
        Limits();
        KeptWhateverTheLimits();
    }

    private static StagedAttachment Photo(string id) => new(id, [1, 2], null);
    private static StagedAttachment Pdf(string id) => new(id, [1, 2], null, MimeType: "application/pdf");
    private static string Ids(IEnumerable<StagedAttachment> items) => string.Join(",", items.Select(item => item.Id));

    private static void ShownInEveryWindow()
    {
        var staged = new StagedAttachments<StagedAttachment>();
        var told = new List<string?>();
        staged.Changed += told.Add;
        Check(staged.Add(staged.PlaceFor(Chat), [Photo("a"), Photo("b")]) is null && staged.Add(staged.PlaceFor(Chat), [Photo("c")]) is null, "photos refused");
        Check(staged.Move(Chat, "c", 0) && staged.Remove(Chat, "a") && Ids(staged.Shown(Chat)) == "c,b", $"the order is {Ids(staged.Shown(Chat))}");
        Check(told.SequenceEqual([Chat, Chat, Chat, Chat]), "a change was not told, or was told for another conversation");
        Check(!staged.Remove(Chat, "gone") && !staged.Move(Chat, "gone", 0) && !staged.Remove(Other, "b") && told.Count == 4, "nothing changed, and it was told");
        Check(staged.In(Other).Count == 0 && staged.In(null).Count == 0, "staged in another conversation");
        staged.Remove(Chat, "b"); staged.Remove(Chat, "c");
        Check(!staged.Any, "an emptied conversation still counts as staged");
        Console.WriteLine("PASS What is staged, ordered or removed in one window is the same in every other, which is told its conversation changed");
    }

    // Both windows show the photos. One sends or schedules them; the other must not send, schedule, order or remove them meanwhile.
    private static void SentOnceAcrossWindows()
    {
        foreach (var schedule in new[] { false, true })
        {
            var staged = new StagedAttachments<StagedAttachment>();
            Check(staged.Leave(Chat) is null, "nothing was staged, and it left");
            staged.Add(staged.PlaceFor(Chat), [Photo("a"), Photo("b")]);
            staged.Add(staged.PlaceFor(Other), [Photo("z")]);
            var first = staged.Leave(Chat, schedule);
            Check(first is not null && Ids(first.Files) == "a,b" && staged.IsLeaving(Chat), "the first window's send");
            Check(staged.Leave(Chat) is null && staged.Leave(Chat, schedule: true) is null, "a second window took the same photos");
            Check(!staged.Remove(Chat, "a") && !staged.Move(Chat, "b", 0) && Ids(staged.In(Chat)) == "a,b", "changed while on their way");
            Check(staged.SendTo(Chat) is not null == !schedule && staged.SendTo(Other) is null && !staged.IsLeaving(Other), "a schedule is not a send, and another conversation is free");
            using (staged.Leave(Other)) Check(staged.IsLeaving(Other), "another conversation could not send meanwhile");
            // Refused before anything went: staged as it was, and free to be sent again.
            first!.Dispose();
            using var again = staged.Leave(Chat);
            Check(again is not null && Ids(again.Files) == "a,b", "a send that took nothing did not leave them staged");
            first.Dispose();
            Check(staged.IsLeaving(Chat), "an ended send's second end ended the next one");
        }
        Console.WriteLine("PASS Photos one window is sending or scheduling cannot be sent, scheduled, ordered or removed from another");
    }

    private static void DrawnThenTaken()
    {
        var staged = new StagedAttachments<StagedAttachment>();
        staged.Add(staged.PlaceFor(Chat), [Photo("a"), Photo("b")]);
        using (var send = staged.Leave(Chat)!)
        {
            Check(Ids(staged.Shown(Chat)) == "a,b", "left the strips before their row was drawn");
            send.Drawn(["a", "b"]);
            Check(staged.Shown(Chat).Count == 0 && staged.In(Chat).Count == 2, "drawn in the conversation and in a strip");
            send.Taken(["a", "b"]);
            Check(!staged.Any && staged.IsLeaving(Chat), "taken, and still staged");
        }
        Check(!staged.IsLeaving(Chat) && staged.Add(staged.PlaceFor(Chat), [Photo("c")]) is null && Ids(staged.Shown(Chat)) == "c", "the next photo after a send");
        Console.WriteLine("PASS A sent photo leaves every window's strip as its row is drawn, and is not staged once handed over");
    }

    // The second of three did not go: it and the third show again. One staged meanwhile stays too.
    private static void AnUnsentRemainderComesBack()
    {
        var staged = new StagedAttachments<StagedAttachment>();
        staged.Add(staged.PlaceFor(Chat), [Photo("a"), Photo("b"), Photo("c")]);
        using (var send = staged.Leave(Chat)!)
        {
            send.Drawn(["a", "b", "c"]);
            send.Taken(["a"]);
            Check(staged.Add(staged.PlaceFor(Chat), [Photo("d")]) is null && Ids(staged.Shown(Chat)) == "d", "staged from another window during a send");
        }
        Check(Ids(staged.Shown(Chat)) == "b,c,d", $"after a send that stopped: {Ids(staged.Shown(Chat))}");
        Console.WriteLine("PASS Photos a send did not hand over show again when it ends, with any staged meanwhile");
    }

    // Words written during an upload wait behind it, then behind the words before them, from whichever window they were written in.
    private static void WordsFollowTheSendFromAnyWindow()
    {
        var staged = new StagedAttachments<StagedAttachment>();
        staged.Add(staged.PlaceFor(Chat), [Photo("a")]);
        using (var send = staged.Leave(Chat)!)
        {
            Check(staged.SendTo(Chat) is { Tail: null }, "a wait before the send has an outcome");
            var upload = send.Tail = Task.FromResult(true);
            Check(staged.SendTo(Chat)?.Tail == upload, "another window did not find what to wait for");
            var words = staged.SendTo(Chat)!.Tail = Task.FromResult(false);
            Check(staged.SendTo(Chat)?.Tail == words, "the next words did not wait for the ones before");
        }
        Check(staged.SendTo(Chat) is null, "words waited for a send that had ended");
        Console.WriteLine("PASS Words written in either window during an upload find the same place in line behind it");
    }

    private static void Limits()
    {
        var staged = new StagedAttachments<StagedAttachment>();
        staged.Add(staged.PlaceFor(Chat), [Photo("a")]);
        Check(staged.Add(staged.PlaceFor(Chat), [Pdf("p")]) == StagedAttachments<StagedAttachment>.OneFile, "a file joined a photo");
        staged.Add(staged.PlaceFor(Other), [Pdf("p")]);
        Check(staged.Add(staged.PlaceFor(Other), [Photo("b")]) == StagedAttachments<StagedAttachment>.OneFile, "a photo joined a file");
        Check(staged.Refusal(Chat, [.. Enumerable.Repeat(new AttachmentBatchItem("image/png", 1), 10)]) is not null, "eleven photos in one conversation");
        staged.Add(staged.PlaceFor("google-direct:c"), [Photo("c")]); staged.Add(staged.PlaceFor("google-direct:d"), [Photo("d")]);
        Check(!staged.HasRoom("google-direct:e") && staged.Add(staged.PlaceFor("google-direct:e"), [Photo("e")]) == StagedAttachments<StagedAttachment>.NoRoom, "a fifth conversation");
        Check(staged.HasRoom(Chat) && staged.Add(staged.PlaceFor(Chat), [Photo("a2")]) is null, "no room left in a conversation that has some staged");
        Check(Ids(staged.In(Chat)) == "a,a2" && Ids(staged.In(Other)) == "p", "a refusal changed what is staged");
        staged.Clear();
        Check(!staged.Any && staged.HasRoom("google-direct:e"), "cleared");
        Console.WriteLine("PASS Photos do not mix with a file, and the limits by conversation and across conversations hold for every window together");
    }

    // An Edit took a scheduled message back: its files are nowhere else, so they are staged whatever is there.
    private static void KeptWhateverTheLimits()
    {
        var staged = new StagedAttachments<StagedAttachment>();
        staged.Add(staged.PlaceFor(Chat), [Photo("a")]);
        Check(staged.Keep(staged.PlaceFor(Chat), [Pdf("p")]) && Ids(staged.Shown(Chat)) == "a,p", "files with nowhere else to be were not kept");
        Console.WriteLine("PASS Files an Edit took back are staged in their conversation whatever is waiting there");
    }

    private static void Check(bool value, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Staged attachments assertion failed at StagedAttachmentsChecks.cs:{line} {what}");
    }
}
