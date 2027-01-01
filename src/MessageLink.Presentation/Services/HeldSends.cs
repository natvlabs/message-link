using MessageLink.Presentation.ViewModels;

namespace MessageLink.Presentation.Services;

// Undo send at quit. A message still in its Undo send wait when Message Link quits is not sent: it goes back to
// its conversation's saved draft, as Undo would have put it back in the box. Sending it would make quitting within the
// wait the one way to have no chance to take it back. Every quit path does this first,
// before its drafts are written and its windows closed (MainWindow.ReturnHeldSendsAsync): the tray's Quit and the close
// button through their confirmation, MessageLink.exe --quit (which tools\Stop-MessageLink.ps1 uses), and the end of a
// Windows session or a Store update's close through the session flush; App's shutdown asks once more for anything those missed.
// Words waiting for an upload (sent with photos that go before them, or during the upload) go back only from that last one, once
// the run is certainly ending: Windows can still cancel a session end it asked about, and the upload then finishes and lets them go.
// Both are text only (a composer's text or reply), so there are never attachments to put back.
public static class HeldSends
{
    public sealed record Outcome(int Returned, int Saved);

    // Each one goes to the composer showing its conversation now; else the composer that sent it, if it is still open;
    // else the first one given, the main window's, which reads the conversation's saved draft and adds to it.
    // ending: the run is certainly ending, so words waiting for an upload go back too, to the draft and account they left (WordsLeaving).
    // Every one is in its draft before any draft is written, and each draft is written once: a slow write holds back no other words.
    public static async Task<Outcome> ReturnToDraftsAsync(Outbox outbox, IReadOnlyList<ComposerViewModel> composers, bool ending = false)
    {
        // Taken before the first await, so nothing lets one go meanwhile.
        var taken = outbox.TakeHeld();
        int returned = taken.Count, saved = 0;
        var back = new List<(ComposerViewModel By, ComposerDrafts.PutBack Place)>();
        foreach (var held in taken)
        {
            var composer = composers.FirstOrDefault(open => open.ChatId == held.Message.ChatId)
                ?? composers.FirstOrDefault(open => ReferenceEquals(open, held.Owner)) ?? composers.FirstOrDefault();
            if (composer is null) continue;
            // Words that waited in their saved draft (ComposerDrafts.CaptureDraft) are already where they are going. Added to it by a composer that keeps its drafts
            // elsewhere than the one they waited in, they would be there twice; one that keeps them in the same place takes them from the wait into the draft.
            var owner = held.Owner as ComposerViewModel;
            // Nor does another account's box take words its own draft holds, whichever composer it is.
            var otherAccount = owner?.WaitingAsOtherAccount(held.Message) == true;
            if (owner?.ForgetWaiting(held.Message) == true && (otherAccount || !owner.SharesDraftsWith(composer))) { saved++; continue; }
            // One draft that can't be read must not keep the rest from theirs.
            try { if (await composer.Drafts.PutHeldBackAsync(held.Message)) back.Add((composer, new(held.Message.ChatId))); }
            catch (Exception) { }
        }
        if (ending)
            foreach (var composer in composers.DistinctBy(open => open.Drafts))
            {
                var places = await composer.Drafts.TakeBackLeavingAsync();
                returned += places.Count;
                back.AddRange(places.Select(place => (composer, place)));
            }
        foreach (var draft in back.GroupBy(words => (words.By.Drafts, words.Place)))
        {
            // Nor one that will not write.
            try { if (await draft.Key.Drafts.SavePutBackAsync(draft.First().By, draft.Key.Place)) saved += draft.Count(); }
            catch (Exception) { }
        }
        return new(returned, saved);
    }
}
