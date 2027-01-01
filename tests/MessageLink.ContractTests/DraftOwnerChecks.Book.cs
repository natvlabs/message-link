using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// The drafts as one module (ComposerDrafts), with no composer built: a box stands in for each window's composer. What
// it does is only what a composer does with its box (hand the words it leaves to the drafts, show what they open, say
// when words were typed); everything checked here is the drafts' own.
internal static partial class DraftOwnerChecks
{
    public static async Task RunBookAsync()
    {
        await TwoWindowsShowOneDraftAsync();
        // Two composers at work at once are on the one interface thread, as the app's are.
        using (var ui = new UiThread()) await ui.Run(async () => { await AccountSwitchWithTwoWindowsAsync(); await WordsComeBackToTheirAccountAsync(); await SessionEndKeepsWordsWithTheirAccountAsync(); await FailedReadThenSecondWindowAsync(); return true; });
        await HeldSendReturnsToAConversationNoBoxHoldsAsync();
        await SavedReplyStaysWhenReadLateAsync();
        await EditedRefusalJoinsTheSavedDraftAsync();
        await AccountSwitchDuringARestoreAsync();
        await UndoAfterTheWindowClosedAsync();
        await WaitingDraftIsKeptAsync();
        Console.WriteLine("PASS The drafts keep one copy of a conversation that every window shows, none of it across a change of account, take held sends and edited refusals into conversations no window shows without replacing what is saved there, move words shown from a merged conversation's other service only once they are saved, open again as an account that changed during a restore, and undo a send whose window has closed");
        await RepliesAsync();
        Console.WriteLine("PASS A draft's reply: one put back never replaces one chosen since, Send later lets go of only the one it kept, the box holding it hears each change, and a reply with no kept words shows Earlier message without saving it");
    }

    // The reply a draft answers is the drafts' own. A reply that comes back with words (an undone or refused send, an edited
    // scheduled message) never replaces one chosen since; Send later lets go of only the reply it kept; the box holding the
    // conversation hears each change and no other does; and the strip's line stands in for words that weren't kept.
    private static async Task RepliesAsync()
    {
        const string X = "google-direct:replies", Y = "google-direct:replies-unboxed";
        var f = Fixture();
        var book = new ComposerDrafts(f.Owners);
        var box = new Box(book, f);
        await box.OpenAsync(X);
        var profile = (await f.State.ProfileAsync())!;
        var heard = box.RepliesHeard;
        BookCheck(book.ReplyOf(X) is null && book.ReplyLine(X) == "");

        book.ChooseReply(X, new("m1", "What was said"));
        BookCheck(book.ReplyLine(X) == "What was said" && box.RepliesHeard == heard + 1);
        book.PutBackReply(X, new("m2", null));
        BookCheck(book.ReplyOf(X) == new DraftReply("m1", "What was said") && box.RepliesHeard == heard + 1);
        BookCheck(book.TakeReply(X) == new DraftReply("m1", "What was said") && book.ReplyOf(X) is null && box.RepliesHeard == heard + 2);
        book.PutBackReply(X, new("m2", null));
        BookCheck(book.ReplyLine(X) == "Earlier message" && box.RepliesHeard == heard + 3);
        book.PutBackReply(X, null);
        BookCheck(book.ReplyOf(X)?.MessageId == "m2" && box.RepliesHeard == heard + 3);

        // Choosing the same reply again is heard too: it puts the caret back in the box.
        book.ChooseReply(X, new("m2", null));
        BookCheck(box.RepliesHeard == heard + 4);
        heard++;
        // A draft saved before "Earlier message" carries the older stand-in (the phone's too): shown as the new one.
        book.ChooseReply(X, new("m3", "Reply to an earlier message"));
        BookCheck(book.ReplyLine(X) == "Earlier message" && box.RepliesHeard == heard + 4);
        // Send later lets go of the reply it kept, and not of one chosen while it was being kept.
        book.LetGoOfReply(X, new("m2", null));
        BookCheck(book.ReplyOf(X)?.MessageId == "m3");
        book.LetGoOfReply(X, new("m3", "Reply to an earlier message"));
        BookCheck(book.ReplyOf(X) is null && box.RepliesHeard == heard + 5);

        // A conversation no box holds keeps its reply, and no box hears of it.
        book.PutBackReply(Y, new("m4", null));
        BookCheck(book.ReplyLine(Y) == "Earlier message" && box.RepliesHeard == heard + 5);

        // The stand-in is shown only: the draft keeps the words it was saved with, or none.
        book.PutBackReply(X, new("m5", null));
        box.Type("Words");
        BookCheck(await book.FlushAsync(X, box) && await f.State.ReadAsync<SavedDraft>(profile, "draft", X) is { Text: "Words", ReplyId: "m5", ReplyPreview: null });
        book.CancelReply(X);
        BookCheck(await book.FlushAsync(X, box) && await f.State.ReadAsync<SavedDraft>(profile, "draft", X) is { Text: "Words", ReplyId: null });
    }

    // One conversation shown in the main window and in a window of its own: the second box opens it from the one copy held
    // (no read of the store), each shows what is typed in the other in the same turn, words that come back from a send are
    // in both once, and closing one leaves the draft to the other.
    private static async Task TwoWindowsShowOneDraftAsync()
    {
        const string X = "google-direct:two-windows";
        var f = Fixture();
        var book = new ComposerDrafts(f.Owners);
        var main = new Box(book, f); var window = new Box(book, f);
        var profile = (await f.State.ProfileAsync())!;
        Task<Draft?> Row() => f.State.ReadAsync<Draft>(profile, "draft", X);

        await main.OpenAsync(X);
        main.Type("Written in the main window");
        var reads = f.Store.Reads.Count;
        await window.OpenAsync(X);
        BookCheck(window.Text == "Written in the main window" && f.Store.Reads.Count == reads);
        window.Type("Changed in its own window");
        BookCheck(main.Text == "Changed in its own window");
        main.Type("Changed in the main window");
        BookCheck(window.Text == "Changed in the main window");
        BookCheck(await book.FlushAllAsync(main) && (await Row())?.Text == "Changed in the main window");

        // Both hear of a reply, and words a send gave back join the draft once.
        var heard = (main.RepliesHeard, window.RepliesHeard);
        book.ChooseReply(X, new("m1", "What was said"));
        BookCheck(main.RepliesHeard == heard.Item1 + 1 && window.RepliesHeard == heard.Item2 + 1);
        book.CancelReply(X);
        book.Restore(main, X, "Came back");
        var both = "Changed in the main window" + Environment.NewLine + "Came back";
        BookCheck(window.Text == both && main.Text == both);

        window.Close();
        main.Type("After the window closed");
        BookCheck(window.Text == both && await book.FlushAsync(X, main) && (await Row())?.Text == "After the window closed");
        main.Close();
    }

    // The Messenger account changes while both windows show the same thread. Neither shows, saves or keeps the first
    // account's words as the second's, whichever of them opens it again first.
    private static async Task AccountSwitchWithTwoWindowsAsync()
    {
        var f = Fixture();
        var profile = (await f.State.ProfileAsync())!;
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        var book = new ComposerDrafts(f.Owners);
        using var main = f.Composer(book); using var window = f.Composer(book);
        await main.SelectAsync(Group); await window.SelectAsync(Group);
        window.Text = "Written as A";
        BookCheck(main.Text == "Written as A");
        f.Identity.Messenger = B; await f.Owners.RefreshAsync();
        await Until(() => main.IsReady && window.IsReady && main.Text == "" && window.Text == "");
        main.Text = "Written as B";
        BookCheck(window.Text == "Written as B" && await main.FlushDraftsAsync());
        BookCheck((await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, A), "draft", Group))?.Text == "Written as A");
        BookCheck((await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, B), "draft", Group))?.Text == "Written as B");
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        await Until(() => main.IsReady && window.IsReady && main.Text == "Written as A" && window.Text == "Written as A");
    }

    // Words queued behind an upload as A come back once B is signed in to the same thread: into A's draft, after what A had left there, and never B's.
    private static async Task WordsComeBackToTheirAccountAsync()
    {
        foreach (var failing in new[] { false, true })
        {
            var f = Fixture();
            var profile = (await f.State.ProfileAsync())!;
            var rowA = DraftOwners.FileUnder(profile, Group, A);
            f.Identity.Messenger = A; await f.Owners.RefreshAsync();
            var book = new ComposerDrafts(f.Owners);
            using var main = f.Composer(book); using var window = f.Composer(book);
            await main.SelectAsync(Group); await window.SelectAsync(Group);
            window.Text = "Queued as A";
            var words = window.LeaveWords()!;
            BookCheck(words.Take());
            main.Text = "Left by A";
            f.Identity.Messenger = B; await f.Owners.RefreshAsync();
            await Until(() => main.IsReady && window.IsReady && main.Text == "" && window.Text == "");
            main.Text = "Written as B";
            // Storage that fails for a moment loses nothing: the words are kept for A and saved with the next save.
            if (failing) f.Store.FailWrite = _ => true;
            words.GiveBack();
            BookCheck(main.Text == "Written as B" && window.Text == "Written as B");
            f.Store.FailWrite = null;
            BookCheck(await main.FlushDraftsAsync());
            var both = "Left by A" + Environment.NewLine + "Queued as A";
            await Until(async () => (await f.State.ReadAsync<Draft>(rowA, "draft", Group))?.Text == both);
            BookCheck((await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, B), "draft", Group))?.Text == "Written as B");
            f.Identity.Messenger = A; await f.Owners.RefreshAsync();
            await Until(() => main.IsReady && window.IsReady && main.Text == both && window.Text == both);
        }
    }

    // Words queued behind an upload as A, and the Windows session ends once B is signed in to the same thread, before the upload does: into A's saved draft, in
    // order, with nothing more saved, and never B's.
    private static async Task SessionEndKeepsWordsWithTheirAccountAsync()
    {
        var f = Fixture();
        var profile = (await f.State.ProfileAsync())!;
        async Task<string?> Row(string account) => (await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, account), "draft", Group))?.Text;
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        using var main = f.Composer(new ComposerDrafts(f.Owners));
        await main.SelectAsync(Group);
        var uploading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new UploadQueue(f.Outbox, Group, uploading.Task);
        var queued = Task.WhenAll(queue.SendAsync(main, "Queued as A"), queue.SendAsync(main, "Then this"));
        main.Text = "Left by A";
        f.Identity.Messenger = B; await f.Owners.RefreshAsync();
        await Until(() => main.IsReady && main.Text == "");
        main.Text = "Written as B";
        BookCheck(await main.FlushDraftsAsync());

        var outcome = await HeldSends.ReturnToDraftsAsync(f.Outbox, [main], ending: true);
        BookCheck(main.Text == "Written as B" && await Row(B) == "Written as B", "A's words reached B's draft");
        var all = string.Join(Environment.NewLine, "Left by A", "Queued as A", "Then this");
        BookCheck(await Row(A) == all && outcome == new HeldSends.Outcome(2, 2), "A's saved draft doesn't hold its words");
        uploading.SetResult(false);
        await Within(queued, "the queued texts to end");
        BookCheck(await main.FlushDraftsAsync() && await Row(A) == all && await Row(B) == "Written as B" && f.Sender.Sends == 0);
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        await Until(() => main.IsReady && main.Text == all);
        Console.WriteLine("PASS Words waiting for an upload when the Windows session ends go back to the account that wrote them, whoever is signed in by then");
    }

    // The first window could not read the saved draft, and words were typed there. The second window reads it: the two are joined in both,
    // or, once the typed words were saved over it, they stay as they are now.
    private static async Task FailedReadThenSecondWindowAsync()
    {
        const string X = "google-direct:failed-read";
        foreach (var (savedSince, saveFails) in new[] { (false, false), (true, false), (false, true) })
        {
            var f = Fixture();
            var profile = (await f.State.ProfileAsync())!;
            await f.State.WriteAsync(profile, "draft", X, new Draft("Saved before", null, null));
            var book = new ComposerDrafts(f.Owners);
            var main = new Box(book, f); var window = new Box(book, f);
            var failed = false;
            f.Store.FailRead = _ => !failed && (failed = true);
            await main.OpenAsync(X);
            f.Store.FailRead = null;
            BookCheck(failed && main.Text == "");
            main.Type("Typed since");
            // A save that fails replaced nothing: what could not be read is still there to join.
            if (saveFails) { f.Store.FailWrite = _ => true; BookCheck(!await book.FlushAsync(X, main)); f.Store.FailWrite = null; }
            if (savedSince) { BookCheck(await book.FlushAsync(X, main)); main.Type("Typed since, and more"); }
            await window.OpenAsync(X);
            var expected = savedSince ? "Typed since, and more" : "Saved before" + Environment.NewLine + "Typed since";
            BookCheck(main.Text == expected && window.Text == expected);
            BookCheck(await book.FlushAsync(X, main) && (await f.State.ReadAsync<Draft>(profile, "draft", X))?.Text == expected);
            main.Close(); window.Close();
        }
    }

    // Undo send at quit, for a conversation no window shows: the saved draft is read first and the words follow it. A
    // Messenger conversation with no account known keeps them for none, and they are the account's once it is known.
    private static async Task HeldSendReturnsToAConversationNoBoxHoldsAsync()
    {
        const string X = "google-direct:held-while-away", Y = "google-direct:shown-instead";
        var f = Fixture();
        var book = new ComposerDrafts(f.Owners);
        var box = new Box(book, f);
        var profile = (await f.State.ProfileAsync())!;
        await f.State.WriteAsync(profile, "draft", X, new Draft("Saved before quitting", null, null));
        await box.OpenAsync(Y);
        box.Type("Typed in another conversation");

        BookCheck(await book.ReturnHeldAsync(box, Held(X, "Held at quit")));
        BookCheck((await f.State.ReadAsync<Draft>(profile, "draft", X))?.Text == "Saved before quitting" + Environment.NewLine + "Held at quit");
        BookCheck(box.Text == "Typed in another conversation" && box.Open == Y);

        // Signed out of Messenger: kept for no account, and under none.
        BookCheck(await book.ReturnHeldAsync(box, Held(Group, "Held while signed out")));
        BookCheck(await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, A), "draft", Group) is null);
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        await Until(() => f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, A), "draft", Group).Result?.Text == "Held while signed out");
        box.Close();

        static OutgoingMessage Held(string chat, string words) => new("local:" + Guid.NewGuid().ToString("N"), chat, words, DateTimeOffset.UtcNow, OutgoingState.Rejected);
    }

    // Edit on a refused message of a conversation no window has opened: its saved draft is read first and the words follow it. While that draft can't be
    // read, the words are held and it is left as it is; they are joined at the next save that can read it, or in the box that opens it.
    private static async Task EditedRefusalJoinsTheSavedDraftAsync()
    {
        const string X = "google-direct:refused-while-away", Y = "google-direct:shown-meanwhile";
        var both = "Saved before" + Environment.NewLine + "Refused";
        foreach (var (unreadable, opened, typed) in new[] { (false, false, false), (true, false, false), (true, true, false), (true, true, true) })
        {
            var f = Fixture();
            var profile = (await f.State.ProfileAsync())!;
            var key = PrivateState.KeyOf(profile, "draft", X);
            await f.State.WriteAsync(profile, "draft", X, new Draft("Saved before", "m1", "What was said"));
            // The refused message answers another than the saved draft does.
            await f.Outbox.SendOperationAsync(X, "Refused", _ => throw new SendException(false, $"Refused"), canRestoreText: true, replyToId: "m2");
            using var composer = f.Composer(new ComposerDrafts(f.Owners));
            await composer.SelectAsync(Y);
            composer.Text = "Typed in another conversation";
            if (unreadable) f.Store.FailRead = read => read == key;
            BookCheck(!composer.EditNotSent(f.Outbox.ForChat(X).Single().LocalId) && f.Outbox.ForChat(X).Count == 0 && composer.Text == "Typed in another conversation");
            if (unreadable)
            {
                BookCheck(!await composer.FlushDraftsAsync() && !composer.DraftsSaved);
                if (opened)
                {
                    await composer.SelectAsync(X);
                    BookCheck(composer.Text == "Refused");
                    // Words typed over what could not be read replace it, as anywhere.
                    if (typed) composer.Text = "Typed since";
                    BookCheck(await composer.FlushDraftsAsync() == typed);
                    await composer.SelectAsync(Y);
                }
                f.Store.FailRead = null;
                BookCheck((await f.State.ReadAsync<Draft>(profile, "draft", X))?.Text == (typed ? "Typed since" : "Saved before"));
            }
            BookCheck(await composer.FlushDraftsAsync() && composer.DraftsSaved);
            BookCheck(await f.State.ReadAsync<Draft>(profile, "draft", X) is { } joined && joined.Text == (typed ? "Typed since" : both) && (typed || joined.ReplyId == "m1"));
            await composer.SelectAsync(X);
            BookCheck(composer.Text == (typed ? "Typed since" : both));
        }
    }

    // Words given back with the message they replied to, to a conversation whose saved draft can be read only later. The saved draft keeps its own reply,
    // as it does when it is read first, however it comes to be read; a reply chosen meanwhile is what the person wants, and stays.
    private static async Task SavedReplyStaysWhenReadLateAsync()
    {
        const string X = "google-direct:read-late", Y = "google-direct:read-late-elsewhere";
        var both = "Saved before" + Environment.NewLine + "Refused";
        foreach (var opened in new[] { false, true })
            foreach (var (saved, chosen, expected) in new[] { ("m1", (string?)null, "m1"), (null, null, "m2"), ("m1", "m3", "m3") })
            {
                var f = Fixture();
                var profile = (await f.State.ProfileAsync())!;
                await f.State.WriteAsync(profile, "draft", X, new Draft("Saved before", saved, null));
                var book = new ComposerDrafts(f.Owners);
                var box = new Box(book, f);
                await box.OpenAsync(Y);
                f.Store.FailRead = key => key == PrivateState.KeyOf(profile, "draft", X);
                await book.GiveBackAsync(box, X, "Refused", new("m2", null));
                if (chosen is not null) book.ChooseReply(X, new(chosen, null));
                f.Store.FailRead = null;
                if (opened) await box.OpenAsync(X);
                BookCheck(await book.FlushAllAsync(box) && book.WordsOf(X) == both && book.ReplyOf(X)?.MessageId == expected);
                BookCheck(await f.State.ReadAsync<Draft>(profile, "draft", X) is { } joined && joined.Text == both && joined.ReplyId == expected);
            }

        // A Messenger conversation while the account is not known: the words wait for it, and its saved draft is read then.
        foreach (var opened in new[] { false, true })
        {
            var f = Fixture();
            var profile = (await f.State.ProfileAsync())!;
            var row = DraftOwners.FileUnder(profile, Group, A);
            await f.State.WriteAsync(row, "draft", Group, new Draft("Saved before", "m1", null));
            var book = new ComposerDrafts(f.Owners);
            var box = new Box(book, f);
            await box.OpenAsync(Y);
            await book.GiveBackAsync(box, Group, "Refused", new("m2", null));
            BookCheck(book.ReplyOf(Group)?.MessageId == "m2");
            f.Identity.Messenger = A;
            if (opened) await box.OpenAsync(Group); else await f.Owners.RefreshAsync();
            await Until(() => book.WordsOf(Group) == both);
            BookCheck(await book.FlushAllAsync(box) && await f.State.ReadAsync<Draft>(row, "draft", Group) is { ReplyId: "m1" } joined && joined.Text == both);
        }
        Console.WriteLine("PASS A saved draft that could be read only after a refused message's words came back keeps its own reply, unless it had none or another was chosen since");
    }

    // The account changes while a conversation's saved draft is read: what the read brings back was written as the
    // account before, so it is not the new one's to send, and opening again as the new one shows that one's (none), A's
    // row untouched.
    private static async Task AccountSwitchDuringARestoreAsync()
    {
        var f = Fixture();
        var profile = (await f.State.ProfileAsync())!;
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        var rowA = DraftOwners.FileUnder(profile, Group, A);
        await f.State.WriteAsync(rowA, "draft", Group, new Draft("Written as A", null, null));
        var keyA = PrivateState.KeyOf(rowA, "draft", Group);
        f.Store.OnRead = key => { if (key == keyA && f.Identity.Messenger == A) { f.Identity.Messenger = B; _ = f.Owners.RefreshAsync(); } };

        // The drafts alone: the box shows A's words, and the drafts say they are not B's.
        {
            var book = new ComposerDrafts(f.Owners);
            var box = new Box(book, f);
            await box.OpenAsync(Group);
            BookCheck(box.Text == "Written as A" && !book.HeldAsSignedInAccount(Group));
            await box.OpenAsync(Group);
            BookCheck(box.Text == "" && book.HeldAsSignedInAccount(Group));
            BookCheck((await f.State.ReadAsync<Draft>(rowA, "draft", Group))?.Text == "Written as A");
            box.Close();
        }
        // A composer opens it again itself.
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        {
            using var composer = f.Composer();
            await composer.SelectAsync(Group);
            await Until(() => composer.IsReady && composer.ChatId == Group);
            BookCheck(composer.Text == "" && (await f.State.ReadAsync<Draft>(rowA, "draft", Group))?.Text == "Written as A");
            composer.Text = "B is typing";
            BookCheck(await composer.FlushDraftAsync(Group) && (await f.State.ReadAsync<Draft>(DraftOwners.FileUnder(profile, Group, B), "draft", Group))?.Text == "B is typing");
        }
        f.Store.OnRead = null;
    }

    // A box that shows the draft waiting under another service of its merged conversation: the words are never in neither row, never the other Messenger
    // account's to see, and come back from Undo as the draft of the service they were sent with.
    private static async Task WaitingDraftIsKeptAsync()
    {
        const string X = "google-direct:waits-elsewhere", Y = "google-voice:synthetic:t.12025550123";
        var f = Fixture();
        var profile = (await f.State.ProfileAsync())!;
        async Task<string?> RowAsync(string filed, string chat) => (await f.State.ReadAsync<Draft>(filed, "draft", chat))?.Text;
        await f.State.WriteAsync(profile, "draft", X, new Draft("Waiting", null, null));
        using (var composer = f.Composer(new ComposerDrafts(f.Owners)))
        {
            await composer.SelectAsync(Y);
            await composer.ShowWaitingDraftAsync([X, Y]);
            BookCheck(composer.Text == "Waiting" && composer.ChatId == Y && composer.DraftsSaved);
            // Its new row can't be written: the one it came from stays until it can.
            var key = PrivateState.KeyOf(profile, "draft", Y);
            f.Store.FailWrite = write => write == key;
            composer.Text = "Waiting, then written in";
            BookCheck(!await composer.FlushDraftAsync(Y) && await RowAsync(profile, X) == "Waiting" && await RowAsync(profile, Y) is null);
            f.Store.FailWrite = null;
            BookCheck(await composer.FlushDraftsAsync() && await RowAsync(profile, X) is null && await RowAsync(profile, Y) == "Waiting, then written in");
            // Saved again at quit, nothing of it comes back.
            BookCheck(await composer.FlushDraftsAsync() && await RowAsync(profile, X) is null);
        }
        // Undo.
        await f.State.WriteAsync(profile, "draft", X, new Draft("Waiting", null, null));
        await f.State.RemoveAsync(profile, "draft", Y);
        f.Outbox.Hold = TimeSpan.FromHours(1);
        using (var composer = f.Composer(new ComposerDrafts(f.Owners)))
        {
            await composer.SelectAsync(Y);
            await composer.ShowWaitingDraftAsync([X, Y]);
            _ = composer.SendCommand.ExecuteAsync(null);
            await Until(() => f.Outbox.ForChat(Y).Count == 1 && composer.Text == "" && f.State.ReadAsync<Draft>(profile, "draft", X).Result is null);
            BookCheck(await RowAsync(profile, Y) == "Waiting");
            BookCheck(f.Outbox.TryUndo(f.Outbox.ForChat(Y).Single().LocalId) && composer.Text == "Waiting" && f.Sender.Sends == 0);
            BookCheck(await composer.FlushDraftsAsync() && await RowAsync(profile, Y) == "Waiting" && await RowAsync(profile, X) is null);
            // Words that come back while the box shows another service's go after them.
            composer.Text = "";
            BookCheck(await composer.FlushDraftsAsync());
            await f.State.WriteAsync(profile, "draft", "google-direct:another", new Draft("Also waiting", null, null));
            await composer.ShowWaitingDraftAsync(["google-direct:another", Y]);
            composer.RestoreSubmittedText(Y, "Given back");
            BookCheck(composer.Text == "Also waiting" + Environment.NewLine + "Given back");
        }
        // Written as one Messenger account, and another signs in: gone from the box, and still the first one's.
        f.Identity.Messenger = A; await f.Owners.RefreshAsync();
        var rowA = DraftOwners.FileUnder(profile, Group, A);
        await f.State.WriteAsync(rowA, "draft", Group, new Draft("Written as A", null, null));
        await f.State.RemoveAsync(profile, "draft", Y);
        using (var composer = f.Composer(new ComposerDrafts(f.Owners)))
        {
            await composer.SelectAsync(Y);
            await composer.ShowWaitingDraftAsync([Group, Y]);
            BookCheck(composer.Text == "Written as A");
            f.Identity.Messenger = B; await f.Owners.RefreshAsync();
            await Until(() => composer.Text == "" && composer.IsReady && composer.ChatId == Y);
            await composer.ShowWaitingDraftAsync([Group, Y]);
            BookCheck(composer.Text == "");
            composer.Text = "B's own";
            BookCheck(await composer.FlushDraftsAsync() && await RowAsync(rowA, Group) == "Written as A" && await RowAsync(profile, Y) == "B's own");
        }
    }

    // A send from a window of its own waits for Undo, and the window closes: Undo still puts the words back, in the box
    // that holds the conversation now.
    private static async Task UndoAfterTheWindowClosedAsync()
    {
        const string X = "google-direct:undone-after-closing";
        var f = Fixture();
        var book = new ComposerDrafts(f.Owners);
        using var main = f.Composer(book);
        var window = f.Composer(book);
        f.Outbox.Hold = TimeSpan.FromHours(1);
        await window.SelectAsync(X);
        window.Text = "Sent from its own window";
        _ = window.SendCommand.ExecuteAsync(null);
        await Until(() => f.Outbox.ForChat(X).Count == 1 && window.Text == "");
        window.Dispose();
        await main.SelectAsync(X);
        BookCheck(main.Text == "");
        BookCheck(f.Outbox.TryUndo(f.Outbox.ForChat(X).Single().LocalId));
        BookCheck(main.Text == "Sent from its own window" && f.Sender.Sends == 0);
        BookCheck(await main.FlushDraftAsync(X) && (await f.State.ReadAsync<Draft>((await f.State.ProfileAsync())!, "draft", X))?.Text == "Sent from its own window");
    }

    private static void BookCheck(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Draft book assertion failed at DraftOwnerChecks.Book.cs:{line}{(what is null ? "" : ": " + what)}"); }

    // A window's composer as the drafts see it, doing with its box only what a composer does.
    private sealed class Box : IDraftBox
    {
        private readonly ComposerDrafts book;
        public Box(ComposerDrafts book, Rig f) { this.book = book; book.Attach(this, f.State, f.Owners); }
        public string? Open { get; private set; }
        public string Text = "";
        public bool Guarded { get; set; }
        string? IDraftBox.Open => Open;
        public void Take(string words) => Text = words;
        public void LeavingChanged() { }
        public int RepliesHeard;
        public void RepliesChanged() => RepliesHeard++;
        public void ReportStorage(string? status) { }
        public void ShowNotice(string notice) { }
        public Task AccountChangedAsync(bool reopen) => reopen && Open is { } id ? OpenAsync(id) : Task.CompletedTask;

        // The box lets go, the drafts open the next conversation, and the box shows it once they have.
        public async Task OpenAsync(string? id)
        {
            var previous = Open;
            Open = null;
            Text = id is not null && book.HeldAsSignedInAccount(id) ? book.WordsOf(id) : "";
            if (previous is not null) await book.FlushAsync(previous, this);
            await book.OpenAsync(this, id, () => true);
            Open = id;
        }
        public void Type(string text) { Text = text; book.Typed(this, Open!, text); }
        public async Task ReleaseAsync(string id)
        {
            Open = null;
            await book.FlushAsync(id, this);
            Text = "";
            await book.ReleasedAsync(id, alone: false);
        }
        public void Close()
        {
            Open = null;
            book.Detach(this, last: false);
        }
    }
}
