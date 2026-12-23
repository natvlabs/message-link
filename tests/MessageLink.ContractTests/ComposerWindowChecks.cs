using System.Runtime.CompilerServices;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using static ScheduledRig;
using Rig = ScheduledRig;

// A conversation's two composers: one in a window of its own, and the main window's. Both can be written in at once, and
// show one draft. What one of them starts and the other finishes, or what finishes after one has let the conversation go,
// played through the composers and the schedule the windows use, over the scheduled rig.
internal static class ComposerWindowChecks
{
    private const string Chat = "messenger:composer-window", Other = "messenger:composer-window-other";
    private const string Words = "synthetic window words";

    // Every window's composer runs on the one interface thread, so the checks do too.
    public static async Task RunAsync()
    {
        using var ui = new UiThread();
        await ui.Run(async () => { await RunAllAsync(); return true; });
    }

    private static async Task RunAllAsync()
    {
        await SendClearsBothAsync();
        await NoSecondSendWhileSchedulingAsync();
        await CaptionLeavesOnceAsync();
        await EditInOneWindowKeepsTheDraftAsync();
        await OneEditOfARowAsync();
        await NoFilesSentWhileLettingGoAsync();
        await UncertainEditWarnsWhereTheWordsLandAsync();
        await MergedHandOffLetsTheOpenOneGoFirstAsync();
        await EditReturningWhileTheWindowClosesAsync();
        await EditWithFilesReadsThemInsideTheEditAsync();
        await WarningOutlastsTheSendCheckAsync();
    }

    // The same words are in both boxes, so Enter in one must leave nothing for Enter in the other to send again, waiting for a send check or not.
    private static async Task SendClearsBothAsync()
    {
        using var rig = await Rig.CreateAsync();
        var drafts = new ComposerDrafts();
        var outbox = new Outbox(rig.Sender, lookupStep: Quick.Lookup);
        using var main = Composer(rig, drafts, outbox);
        using var popout = Composer(rig, drafts, outbox);
        await main.SelectAsync(Chat);
        await popout.SelectAsync(Chat);
        popout.Text = Words;
        Check(main.Text == Words && main.CanSendOrQueue, "what was typed in the window is not in the main one");
        var first = popout.SendOrQueueAsync();
        var second = main.SendOrQueueAsync();
        await Task.WhenAll(first, second);
        Check(main.Text == "" && popout.Text == "" && rig.Sender.Sends == 1, $"sent {rig.Sender.Sends} times");
        // Enter pressed in both while the send check still runs: one message, once it ends.
        var check = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sender.PermissionGate = check.Task;
        var checking = Task.WhenAll(main.RefreshPermissionAsync(), popout.RefreshPermissionAsync());
        main.Text = Words;
        var queued = Task.WhenAll(main.SendOrQueueAsync(), popout.SendOrQueueAsync());
        rig.Sender.PermissionGate = null;
        check.SetResult();
        await Task.WhenAll(checking, queued);
        Check(main.Text == "" && popout.Text == "" && rig.Sender.Sends == 2, $"queued in both windows, sent {rig.Sender.Sends - 1} times");
        Console.WriteLine("PASS Composer windows: words typed in one window are in the other, and Enter in both sends them once");
    }

    // Send later keeps the words in the box until the schedule is kept. Meanwhile neither window sends or schedules them.
    private static async Task NoSecondSendWhileSchedulingAsync()
    {
        using var rig = Rig.Linked();
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var drafts = new ComposerDrafts();
        using var main = Composer(rig, drafts);
        using var popout = Composer(rig, drafts);
        await main.SelectAsync(Chat);
        await popout.SelectAsync(Chat);
        popout.Text = Words;
        var told = 0;
        main.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(main.CanSchedule)) told++; };
        var create = rig.Link!.HoldNext(Verb.Create);
        var scheduling = popout.ScheduleAsync(rig.Clock.GetUtcNow().AddHours(1));
        await Within(create.Reached);
        Check(!main.CanSendOrQueue && !main.CanSendFiles && !main.CanScheduleWith(files: true) && !main.CanSchedule && !main.SendCommand.CanExecute(null) && told > 0, "the main window could send words being scheduled in the other");
        create.Release();
        Check(await scheduling && main.Text == "" && popout.Text == "", "scheduled words stayed in a window");
        main.Text = "next";
        Check(main.CanSchedule && popout.CanSchedule, "the hold outlasted the schedule");
        Console.WriteLine("PASS Composer windows: words being kept for Send later in one window are not sent or scheduled from the other");
    }

    // A captioned photo is sent from one window. While its checks run the caption is still in both boxes, and neither window sends, queues or
    // schedules it again; a send refused by them leaves it to be sent. No caption holds nothing, so words typed meanwhile can follow the photo.
    private static async Task CaptionLeavesOnceAsync()
    {
        using var rig = await Rig.CreateAsync();
        var drafts = new ComposerDrafts();
        using var main = Composer(rig, drafts);
        using var popout = Composer(rig, drafts);
        await main.SelectAsync(Chat);
        await popout.SelectAsync(Chat);
        popout.Text = "Yes";
        using (popout.LeaveWords())
        {
            Check(!main.CanSendOrQueue && !main.CanSendFiles && !popout.CanSendOrQueue && main.LeaveWords() is null, "a caption on its way could be sent again");
            await main.SendOrQueueAsync();
            Check(rig.Sender.Sends == 0 && main.Text == "Yes", "the caption went on its own");
        }
        Check(main.CanSendOrQueue && popout.CanSendFiles, "a send refused by its checks kept its caption from being sent");
        using (var words = popout.LeaveWords()!)
        {
            Check(words.Take() && main.Text == "", "the caption stayed");
            main.Text = "Yes please";
            Check(main.CanSendOrQueue && words.Take() && popout.Text == "Yes please", $"words typed after the caption went were taken with it: '{popout.Text}'");
        }
        main.Text = "";
        using var bare = popout.LeaveWords();
        main.Text = "after the photo";
        Check(bare is { Text: "" } && main.CanSendOrQueue && !bare.Take() && main.Text == "after the photo", "a photo without words held the words typed after it");
        Console.WriteLine("PASS Composer windows: a photo's caption leaves once, from every window, and never takes words typed after it");
    }

    // A sent message is edited in one window while the draft is written in the other: the draft comes back as it is now.
    private static async Task EditInOneWindowKeepsTheDraftAsync()
    {
        using var rig = await Rig.CreateAsync();
        var drafts = new ComposerDrafts();
        using var main = Composer(rig, drafts);
        using var popout = Composer(rig, drafts);
        await main.SelectAsync(Chat);
        await popout.SelectAsync(Chat);
        main.Text = "draft";
        var sent = new MessageLink.Core.Messaging.ChatMessage("sent", Chat, "me", "You", DateTimeOffset.UtcNow, "1", "sent words", "text",
            true, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
        Check(main.BeginEdit(sent, null, 1000) && main.Text == "sent words" && popout.Text == "draft", "the edit reached the other window");
        main.Text = "sent words, edited";
        popout.Text = "draft, continued";
        Check(main.Text == "sent words, edited" && popout.Text == "draft, continued", "an edit and the draft mixed");
        main.CancelEdit();
        Check(main.Text == "draft, continued", $"the draft typed meanwhile was lost: '{main.Text}'");
        Console.WriteLine("PASS Composer windows: a sent message edited in one window leaves the draft to the other, and shows it as it is when the edit ends");
    }

    // A merged conversation's window lets each member go in turn. With the open member (B) after another (A), the
    // composer would stay ready for B while A's draft is saved, and a photo could be sent to B from a window about to
    // close. The open one goes first, so files stop before any wait.
    private static async Task MergedHandOffLetsTheOpenOneGoFirstAsync()
    {
        using var rig = await Rig.CreateAsync();
        using var composer = Composer(rig, new ComposerDrafts());
        await composer.SelectAsync(Other);
        var save = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Store.GateOnly = "draft:";
        rig.Store.GateReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Store.Gate = save.Task;
        // The other member's words are being saved (put back by a send that did not go), so its turn waits.
        composer.RestoreSubmittedText(Chat, "member words");
        await Within(rig.Store.GateReached.Task);
        var letting = composer.ReleaseAsync([Chat, Other]);
        Check(!composer.CanSendFiles, "files could be sent to the open member while another member's draft was saved");
        rig.Store.Gate = null;
        save.SetResult();
        Check(await letting && !composer.CanSendFiles && !composer.HasConversation, "the merged conversation was not let go");
        Console.WriteLine("PASS Composer windows: a merged conversation's window lets its open member go first, so no file is sent while the others are saved");
    }

    // An uncertain Edit returns while its window saves the draft to close. The words join the draft and the warning is kept
    // for the next window to show it, rather than said in the one closing.
    private static async Task EditReturningWhileTheWindowClosesAsync()
    {
        using var rig = Rig.Linked();
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var link = rig.Link!;
        var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
        await rig.SettleAsync();
        var drafts = new ComposerDrafts();
        using var main = Composer(rig, drafts);
        var popout = Composer(rig, drafts);
        await main.SelectAsync(Other);
        await popout.SelectAsync(Chat);
        popout.Text = "typed here";
        var save = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Store.GateOnly = "draft:";
        rig.Store.GateReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Store.Gate = save.Task;
        var letting = popout.ReleaseAsync(Chat);
        await Within(rig.Store.GateReached.Task);
        link.Plan(Verb.Edit, Answer.LostUnreached);
        Check(await popout.EditScheduledAsync(item.Id) == 0, "the uncertain Edit gave no words back");
        rig.Store.Gate = null;
        save.SetResult();
        Check(await letting, "the window could not let the conversation go");
        popout.Dispose();
        await main.SelectAsync(Chat);
        Check(main.Text == "typed here" + Environment.NewLine + Words, $"the words that came back while the window closed were lost: '{main.Text}'");
        Check(main.Status == HostedScheduledSends.EditUnresolvedSentence, $"the warning was lost: {main.Status}");
        Console.WriteLine("PASS Composer windows: words and warning an Edit brings back while its window saves the draft to close reach the main window");
    }

    // Edit of a row with files: the window reads them before the take. Read outside the one Edit of the row, a second
    // Edit could read meanwhile, and after the first comes back uncertain (the stand-in still there) take it again and
    // bring the words back a second time. The read is inside the Edit: a second Edit asks nothing.
    private static async Task EditWithFilesReadsThemInsideTheEditAsync()
    {
        using var rig = Rig.Linked();
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var link = rig.Link!;
        link.Plan(Verb.Create, Answer.LostUnreached);
        var stand = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
        await rig.SettleAsync();
        var drafts = new ComposerDrafts();
        using var main = Composer(rig, drafts);
        using var popout = Composer(rig, drafts);
        await main.SelectAsync(Other);
        await popout.SelectAsync(Chat);
        link.Plan(Verb.Discard, Answer.LostUnreached, Answer.LostUnreached);
        var reading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slow = main.EditScheduledAsync(stand.Id, () => { read.TrySetResult(); return reading.Task; });
        await Within(read.Task);
        var asked = false;
        var fast = await popout.EditScheduledAsync(stand.Id, () => { asked = true; return Task.FromResult(true); });
        Check(fast is null && !asked, "a second Edit was asked while the first read its files");
        reading.SetResult(true);
        Check(await slow == 0, "the first Edit gave no words back");
        Check(popout.Text == Words, $"the words came back other than once: '{popout.Text}'");
        Console.WriteLine("PASS Composer windows: Edit reads a row's files inside the one Edit of the row, so another Edit meanwhile asks nothing");
    }

    // The warning reaches the main window's composer while its send check for the conversation is under way, whose hint
    // would replace it at once. It is said once the check ends.
    private static async Task WarningOutlastsTheSendCheckAsync()
    {
        using var rig = Rig.Linked();
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var link = rig.Link!;
        var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
        await rig.SettleAsync();
        var drafts = new ComposerDrafts();
        using var main = Composer(rig, drafts);
        var popout = Composer(rig, drafts);
        await main.SelectAsync(Other);
        await popout.SelectAsync(Chat);
        link.Plan(Verb.Edit, Answer.LostUnreached);
        var edit = link.HoldNext(Verb.Edit);
        var editing = popout.EditScheduledAsync(item.Id);
        await Within(edit.Reached);
        Check(await popout.ReleaseAsync(Chat), "the window could not let the conversation go");
        popout.Dispose();
        var check = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Sender.PermissionGate = check.Task;
        var opening = main.SelectAsync(Chat);
        await Within(rig.Sender.PermissionReached.Task);
        edit.Release();
        Check(await editing == 0, "the uncertain Edit gave no words back");
        rig.Sender.PermissionGate = null;
        check.SetResult();
        await opening;
        Check(main.Text == Words && main.Status == HostedScheduledSends.EditUnresolvedSentence, $"the send check's hint replaced the warning: {main.Status}");
        Console.WriteLine("PASS Composer windows: an uncertain Edit's warning that arrives during the send check is said when the check ends");
    }

    private static ComposerViewModel Composer(Rig rig, ComposerDrafts drafts, Outbox? outbox = null) =>
        new(rig.Sender, outbox ?? rig.Outbox, rig.Sender, rig.State, rig.Interrupted, drafts, rig.Scheduled) { IsLive = true };

    // Edit pressed on one scheduled row in the conversation's own window and in the main window before either returns.
    // A stand-in's discard is one journaled operation, so both would get its success and the words would come back
    // twice (into the one box holding the conversation). One Edit of a row at a time, whichever window asks.
    private static async Task OneEditOfARowAsync()
    {
        using var rig = Rig.Linked();
        await rig.Scheduled.StartAsync();
        await rig.SettleAsync();
        var link = rig.Link!;
        link.Plan(Verb.Create, Answer.LostUnreached);
        var stand = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
        await rig.SettleAsync();
        var drafts = new ComposerDrafts();
        using var main = Composer(rig, drafts);
        using var popout = Composer(rig, drafts);
        await main.SelectAsync(Other);
        await popout.SelectAsync(Chat);
        var discard = link.HoldNext(Verb.Discard);
        var first = popout.EditScheduledAsync(stand.Id);
        await Within(discard.Reached);
        var second = main.EditScheduledAsync(stand.Id);
        discard.Release();
        var answers = await Task.WhenAll(first, second);
        Check(answers.Count(answer => answer is not null) == 1, $"both Edits took the row back ({string.Join(",", answers.Select(answer => answer?.ToString() ?? "null"))})");
        Check(popout.Text == Words && main.Text == "", "the words came back other than once, in the box holding the conversation");
        Check(rig.Scheduled.Find(stand.Id) is null && link.Calls.Count(call => call == "discard-edit") == 1, $"calls: {string.Join(",", link.Calls)}");
        Console.WriteLine("PASS Composer windows: Edit pressed on one scheduled row in both windows before either returns brings the words back once");
    }

    // A conversation's own window saves its draft, then closes. A photo sent in that wait would be on its way from a window
    // that closes anyway. Files go only from a composer that shows its conversation, as words do: not while it lets the
    // conversation go, nor after; again once a draft that could not be saved keeps it.
    private static async Task NoFilesSentWhileLettingGoAsync()
    {
        using var rig = await Rig.CreateAsync();
        using var composer = Composer(rig, new ComposerDrafts());
        await composer.SelectAsync(Chat);
        composer.Text = "caption";
        Check(composer.CanSendFiles, "files could not be sent from an open conversation");
        var save = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Store.GateOnly = "draft:";
        rig.Store.GateReached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Store.Gate = save.Task;
        var letting = composer.ReleaseAsync(Chat);
        await Within(rig.Store.GateReached.Task);
        Check(!composer.CanSendFiles, "files could be sent while the window saved its draft to close");
        rig.Store.FailOnce = true;
        save.SetResult();
        Check(!await letting && composer.CanSendFiles, "a window whose draft could not be saved stays open, and could not send its files");
        rig.Store.Gate = null;
        Check(await composer.ReleaseAsync(Chat) && !composer.CanSendFiles, "files could be sent after the window let the conversation go");
        Console.WriteLine("PASS Composer windows: no photo or file is sent from a window while it lets its conversation go, or after; a window kept open by its draft sends again");
    }

    // An Edit whose outcome could not be told hands the words back as a copy, with the warning that the original may
    // still send. When its window closes before it returns, the words go to the main window's composer through the
    // shared drafts, and the warning must not go to nobody. The warning goes where the words go: to the composer
    // holding the conversation when the Edit returns, or to the one that opens it next.
    private static async Task UncertainEditWarnsWhereTheWordsLandAsync()
    {
        foreach (var openedFirst in new[] { true, false })
        {
            using var rig = Rig.Linked();
            await rig.Scheduled.StartAsync();
            await rig.SettleAsync();
            var link = rig.Link!;
            var item = await rig.Scheduled.ScheduleAsync(Chat, Words, rig.Clock.GetUtcNow().AddHours(1));
            await rig.SettleAsync();
            var drafts = new ComposerDrafts();
            using var main = Composer(rig, drafts);
            var popout = Composer(rig, drafts);
            await main.SelectAsync(Other);
            await popout.SelectAsync(Chat);
            link.Plan(Verb.Edit, Answer.LostUnreached);
            var edit = link.HoldNext(Verb.Edit);
            var editing = popout.EditScheduledAsync(item.Id);
            await Within(edit.Reached);
            // The window closes as ConversationWindow does: its composer lets the conversation go and is disposed. The
            // main window writes it again, before or after the Edit returns.
            Check(await popout.ReleaseAsync(Chat), "the window could not let the conversation go");
            popout.Dispose();
            if (openedFirst) await main.SelectAsync(Chat);
            edit.Release();
            Check(await editing == 0, "the uncertain Edit gave no words back");
            if (!openedFirst) await main.SelectAsync(Chat);
            Check(main.Text == Words, $"the words did not reach the main window (opened first: {openedFirst})");
            Check(main.Status == HostedScheduledSends.EditUnresolvedSentence, $"the main window did not say the original may still send (opened first: {openedFirst}): {main.Status}");
            // Said once: the conversation opened again later is an ordinary one.
            await main.SelectAsync(Other);
            await main.SelectAsync(Chat);
            Check(main.Status != HostedScheduledSends.EditUnresolvedSentence, "the warning came back with every opening");
        }
        Console.WriteLine("PASS Composer windows: an uncertain Edit's warning goes with its words to the composer holding the conversation, after its own window closed");
    }

    private static void Check(bool value, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Composer window assertion failed at ComposerWindowChecks.cs:{line} {what}");
    }
}
