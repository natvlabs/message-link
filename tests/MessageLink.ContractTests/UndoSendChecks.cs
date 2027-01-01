using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// Undo send: a composer's message waits on this PC for the chosen time before the provider is called. Undo takes it
// back whole, the words return to where they were typed, and nothing reaches the provider; once the wait ends it is
// sent once. Every send here goes to a counting fake.
internal static class UndoSendChecks
{
    private static readonly TimeSpan Hold = TimeSpan.FromMilliseconds(300);
    // The quick lookups after a receipt, 2, 4 and 6 s apart in the app, which each send here would otherwise sit
    // through.
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(20);

    public static async Task RunAsync()
    {
        using var ui = new UiThread();
        await ui.InvokeAsync(RunOnUiAsync);
    }

    // Outbox is interface-thread owned. Without a synchronization context the hold's timer resumes on a pool thread
    // and removes holds while IsHolding enumerates its dictionary on the check's thread, and that unsupported
    // concurrent walk can yield a cleared/null key to IsHeld. The timer continuations and the assertions run on the
    // app's interface thread.
    private static async Task RunOnUiAsync()
    {
        await WaitsThenSendsOnceAsync();
        await UndoTakesItBackAsync();
        await ReleaseAndOffAsync();
        await ComposerAsync();
        await QuitReturnsToDraftsAsync();
        await SessionEndReturnsWaitingWordsAsync();
        await SlowStoreKeepsEveryTextAsync();
        await CancelledSessionEndKeepsWaitingAsync();
        await FailedUploadGivesBackOnceAsync();
    }

    private static async Task WaitsThenSendsOnceAsync()
    {
        var sender = new CountingSender();
        using var outbox = new Outbox(sender, [], Step) { Hold = Hold };
        var ownerThread = Environment.CurrentManagedThreadId;
        var changedOnOwner = true;
        outbox.ItemChanged += (_, _) => changedOnOwner &= Environment.CurrentManagedThreadId == ownerThread;
        var owner = new object();
        var sending = outbox.SendAsync("messenger:1", "Held words", owner);
        var held = outbox.ForChat("messenger:1").Single();
        Check(held.State == OutgoingState.Held && outbox.IsHeld(held.LocalId) && sender.Sends == 0);
        // Fixed: the wait has to pass in real time to show nothing was sent during it.
        await Task.Delay(100);
        Check(sender.Sends == 0 && outbox.IsHolding);
        await sending;
        Check(sender.Sends == 1 && !outbox.IsHolding && !outbox.TryUndo(held.LocalId) && changedOnOwner);
        Console.WriteLine("PASS Undo send: a held message reaches no provider until its wait ends, then is sent once and cannot be taken back");
    }

    private static async Task UndoTakesItBackAsync()
    {
        var sender = new CountingSender();
        using var outbox = new Outbox(sender, [], Step) { Hold = Hold };
        var owner = new object();
        Outbox.UndoneSend? undone = null;
        outbox.Undone += (_, value) => undone = value;
        var sending = outbox.SendOperationAsync("messenger:1", "Take this back", ct => sender.SendTextAsync("messenger:1", "Take this back", ct), true,
            replyToId: "quoted", holdFor: owner);
        var held = outbox.ForChat("messenger:1").Single();
        Check(outbox.TryUndo(held.LocalId));
        await sending;
        // Fixed: the wait has to pass in real time to show nothing was sent after it.
        await Task.Delay(Hold + TimeSpan.FromMilliseconds(100));
        Check(sender.Sends == 0 && outbox.ForChat("messenger:1").Count == 0 && !outbox.HasUnsettled);
        Check(undone is { } back && ReferenceEquals(back.Owner, owner) && back.Message.Text == "Take this back" && back.Message.ReplyToId == "quoted");
        Check(!outbox.TryUndo(held.LocalId));
        Console.WriteLine("PASS Undo send: Undo removes the held message, calls no provider and hands its words and reply to the composer that sent it");
    }

    private static async Task ReleaseAndOffAsync()
    {
        {
            // Quitting takes back what is held: it ends the wait as Undo does, and nothing is sent, then or later.
            var sender = new CountingSender();
            using var outbox = new Outbox(sender, [], Step) { Hold = Hold };
            var owner = new object();
            var sending = outbox.SendAsync("messenger:1", "Held at quit", owner);
            var taken = outbox.TakeHeld();
            Check(taken.Count == 1 && taken[0].Message.Text == "Held at quit" && ReferenceEquals(taken[0].Owner, owner));
            await sending;
            // Fixed: the wait has to pass in real time to show nothing was sent after it.
            await Task.Delay(Hold + TimeSpan.FromMilliseconds(100));
            Check(sender.Sends == 0 && !outbox.IsHolding && !outbox.HasUnsettled && outbox.TakeHeld().Count == 0);
        }
        {
            // Words queued behind photos still uploading are taken back too: otherwise the end of a Windows session
            // during an upload leaves them in neither the conversation nor the draft. Taken, they are never sent,
            // even when the photos are then accepted.
            var sender = new CountingSender();
            using var outbox = new Outbox(sender, [], Step);
            var photos = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var (queued, accepted) = outbox.SendAfter("messenger:1", "Queued behind a photo", photos.Task);
            Check(outbox.Withhold(queued) && outbox.ForChat("messenger:1").Count == 0);
            photos.SetResult(true);
            Check(!await Within(accepted));
            // Fixed: nothing signals that a taken-back message was not sent after the photos were accepted.
            await Task.Delay(100);
            Check(sender.Sends == 0 && outbox.Withhold(queued) && !outbox.HasUnsettled);
            // One already let go is not taken back: it is the provider's now.
            var ready = outbox.SendAfter("messenger:1", "Let go", Task.FromResult(true));
            Check(await Within(ready.Accepted) && !outbox.Withhold(ready.LocalId) && sender.Sends == 1);
        }
        {
            // With no wait chosen, or with no composer asking (the console's sends), nothing waits.
            var sender = new CountingSender();
            using var off = new Outbox(sender, [], Step);
            await off.SendAsync("messenger:1", "At once", new object());
            using var console = new Outbox(sender, [], Step) { Hold = Hold };
            console.Submit("messenger:1", "Console words");
            Check(sender.Sends == 2 && !off.IsHolding && !console.IsHolding);
        }
        {
            // Signing out (Clear) during the wait sends nothing.
            var sender = new CountingSender();
            using var outbox = new Outbox(sender, [], Step) { Hold = Hold };
            var sending = outbox.SendAsync("messenger:1", "Never sent", new object());
            outbox.Clear();
            await sending;
            // Fixed: the wait has to pass in real time to show nothing was sent after it.
            await Task.Delay(Hold);
            Check(sender.Sends == 0 && !outbox.HasUnsettled);
        }
        {
            // A send whose wait has ended is on its way: neither Undo nor quitting can take it back, and it is sent
            // once.
            var sender = new CountingSender { Block = new() };
            using var outbox = new Outbox(sender, [], Step) { Hold = TimeSpan.FromMilliseconds(50) };
            var sending = outbox.SendAsync("messenger:1", "Already going", new object());
            var local = outbox.ForChat("messenger:1").Single().LocalId;
            await Until(() => sender.Sends != 0, "the send to start");
            Check(sender.Sends == 1 && outbox.Find(local)?.State == OutgoingState.Sending);
            Check(!outbox.IsHeld(local) && !outbox.IsHolding && outbox.TakeHeld().Count == 0 && !outbox.TryUndo(local));
            Check(outbox.Find(local) is not null);
            sender.Block.SetResult(new("messenger:1", "pending-1"));
            await sending;
            Check(sender.Sends == 1);
        }
        Console.WriteLine("PASS Undo send: quitting takes a held message back unsent; no wait without the setting or for the console; signing out sends nothing; a send under way is never taken back");
    }

    // Undo send at quit: every held message goes back to its conversation's saved draft (HeldSends) — into the box of a
    // composer showing it, after anything typed since; to a conversation's saved draft, after what was saved there;
    // with its reply — and is written, so a launch after the quit finds it. Nothing reaches the provider.
    private static async Task QuitReturnsToDraftsAsync()
    {
        var sender = new CountingSender();
        var state = new PrivateState(new MemoryState(), new FakeTokens("synthetic-undo-send-token"));
        using var outbox = new Outbox(sender, [], Step) { Hold = TimeSpan.FromMinutes(5) };
        using (var earlier = new ComposerViewModel(sender, outbox, privateState: state))
        { await earlier.SelectAsync("messenger:3"); earlier.Text = "Saved before"; Check(await earlier.FlushDraftsAsync()); }

        using var main = new ComposerViewModel(sender, outbox, privateState: state) { IsLive = true };
        using var window = new ComposerViewModel(sender, outbox, privateState: state) { IsLive = true };
        await main.SelectAsync("messenger:1");
        main.Text = "First thought";
        var mainSending = main.SendCommand.ExecuteAsync(null);
        main.Text = "Typed meanwhile";
        await window.SelectAsync("messenger:2");
        window.Text = "Window words";
        var windowSending = window.SendCommand.ExecuteAsync(null);
        // Sent from somewhere no longer open (a closed window): the main composer takes it, adding to the saved draft.
        var orphan = outbox.SendAsync("messenger:3", "Orphan words", new object());
        var reply = outbox.SendOperationAsync("messenger:4", "Replied words", ct => sender.SendTextAsync("messenger:4", "Replied words", ct), true,
            replyToId: "quoted", holdFor: new object());
        Check(outbox.IsHolding && outbox.Unsettled.Count == 4 && sender.Sends == 0);

        var outcome = await HeldSends.ReturnToDraftsAsync(outbox, [main, window]);
        await Task.WhenAll(mainSending, windowSending, orphan, reply);
        Check(outcome == new HeldSends.Outcome(4, 4) && sender.Sends == 0 && !outbox.IsHolding && !outbox.HasUnsettled);
        Check(main.Text == "Typed meanwhile" + Environment.NewLine + "First thought" && window.Text == "Window words");
        Check(await HeldSends.ReturnToDraftsAsync(outbox, [main, window]) == new HeldSends.Outcome(0, 0));

        // What the next launch finds.
        using var next = new ComposerViewModel(sender, outbox, privateState: state);
        await next.SelectAsync("messenger:1"); Check(next.Text == "Typed meanwhile" + Environment.NewLine + "First thought");
        await next.SelectAsync("messenger:2"); Check(next.Text == "Window words");
        await next.SelectAsync("messenger:3"); Check(next.Text == "Saved before" + Environment.NewLine + "Orphan words");
        await next.SelectAsync("messenger:4"); Check(next.Text == "Replied words" && next.HasReply);
        // Fixed: nothing signals that nothing was sent while the drafts loaded.
        await Task.Delay(100);
        Check(sender.Sends == 0);
        Console.WriteLine("PASS Undo send: quitting puts each held message back in its conversation's saved draft, after what was there, with its reply, and sends nothing");
    }

    // The Windows session ends with no Undo send and two texts waiting for an upload: both go back to the saved draft, once
    // and in order, whether the upload is still going, is cut off by the close or is accepted after all. Nothing is sent.
    private static async Task SessionEndReturnsWaitingWordsAsync()
    {
        foreach (var upload in new bool?[] { null, false, true })
        {
            var sender = new CountingSender();
            var state = new PrivateState(new MemoryState(), new FakeTokens("synthetic-session-end-token"));
            using var outbox = new Outbox(sender, [], Step);
            using var main = new ComposerViewModel(sender, outbox, privateState: state) { IsLive = true };
            await main.SelectAsync("messenger:1");
            var uploading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var queue = new UploadQueue(outbox, "messenger:1", uploading.Task);
            var first = queue.SendAsync(main, "First waiting");
            var second = queue.SendAsync(main, "Second waiting");
            main.Text = "Typed since";
            Check(outbox.Unsettled.Count == 2 && !outbox.IsHolding);

            var returning = HeldSends.ReturnToDraftsAsync(outbox, [main], ending: true);
            if (upload is { } accepted) uploading.SetResult(accepted);
            var outcome = await returning;
            uploading.TrySetResult(false);
            await Within(Task.WhenAll(first, second), "the waiting texts to end");

            var words = string.Join(Environment.NewLine, "Typed since", "First waiting", "Second waiting");
            Check(outcome == new HeldSends.Outcome(2, 2), $"upload={upload} returned={outcome.Returned} saved={outcome.Saved}");
            Check(main.Text == words, $"upload={upload}: the box doesn't hold each text once");
            Check(!outbox.HasUnsettled && await HeldSends.ReturnToDraftsAsync(outbox, [main], ending: true) == new HeldSends.Outcome(0, 0));
            // What the next launch finds, with nothing saved since.
            using var next = new ComposerViewModel(sender, outbox, privateState: state);
            await next.SelectAsync("messenger:1");
            Check(next.Text == words, $"upload={upload}: the saved draft doesn't hold each text once");
            // Fixed: nothing signals that a text given back was not sent afterwards.
            await Task.Delay(50);
            Check(sender.Sends == 0);
        }
        Console.WriteLine("PASS Undo send: a Windows session ending during an upload puts each waiting text in its draft once, in order, and sends nothing");
    }

    // Two conversations with words to give back and a store that is slow to write: every text is in its draft before the first
    // write is answered, so nothing after it depends on that one, and each conversation is written once.
    private static async Task SlowStoreKeepsEveryTextAsync()
    {
        foreach (var hold in new[] { TimeSpan.Zero, TimeSpan.FromMinutes(5) })
        {
            var sender = new CountingSender();
            var store = new SlowStore();
            var state = new PrivateState(store, new FakeTokens("synthetic-slow-store-token"));
            var drafts = new ComposerDrafts();
            using var outbox = new Outbox(sender, [], Step) { Hold = hold };
            using var main = new ComposerViewModel(sender, outbox, privateState: state, draftIndex: drafts) { IsLive = true };
            using var window = new ComposerViewModel(sender, outbox, privateState: state, draftIndex: drafts) { IsLive = true };
            await main.SelectAsync("messenger:1"); await window.SelectAsync("messenger:2");
            var uploading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var ended = new List<Task>();
            foreach (var (composer, id) in new[] { (main, "messenger:1"), (window, "messenger:2") })
            {
                var queue = new UploadQueue(outbox, id, uploading.Task);
                foreach (var text in new[] { "First", "Second" })
                {
                    if (hold == TimeSpan.Zero) { ended.Add(queue.SendAsync(composer, text)); continue; }
                    composer.Text = text; ended.Add(composer.SendCommand.ExecuteAsync(null));
                }
            }
            Check(await main.FlushDraftsAsync());
            store.Writes.Clear(); store.Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

            var returning = HeldSends.ReturnToDraftsAsync(outbox, [main, window], ending: true);
            await Until(() => store.Writes.Count > 0, "the first write to start");
            var words = "First" + Environment.NewLine + "Second";
            Check(main.Text == words && window.Text == words, $"hold={hold > TimeSpan.Zero}: a text waited for another's write");
            Check(!returning.IsCompleted && store.Writes.Count == 1);
            store.Gate.SetResult();
            Check(await returning == new HeldSends.Outcome(4, 4));
            uploading.SetResult(false);
            await Within(Task.WhenAll(ended), "the texts to end");
            Check(store.Writes.Count == 2 && store.Writes.Distinct().Count() == 2, $"hold={hold > TimeSpan.Zero}: {store.Writes.Count} writes for two conversations");
            using var next = new ComposerViewModel(sender, outbox, privateState: state);
            await next.SelectAsync("messenger:1"); Check(next.Text == words);
            await next.SelectAsync("messenger:2"); Check(next.Text == words && sender.Sends == 0);
        }
        Console.WriteLine("PASS Undo send: with a slow store, every text a quit gives back is in its draft before the first write ends, and each conversation is written once");
    }

    // Draft writes wait for Gate, once there is one.
    private sealed class SlowStore : IPrivateStateStore
    {
        private readonly MemoryState inner = new();
        public readonly List<string> Writes = [];
        public TaskCompletionSource? Gate;
        public Task<byte[]?> ReadAsync(string key, CancellationToken cancellationToken = default) => inner.ReadAsync(key, cancellationToken);
        public async Task WriteAsync(string key, byte[] value, CancellationToken cancellationToken = default)
        {
            Writes.Add(key);
            if (Gate is { } gate) await gate.Task;
            await inner.WriteAsync(key, value, cancellationToken);
        }
        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => inner.DeleteAsync(key, cancellationToken);
        public Task<IReadOnlyList<string>> KeysAsync(string prefix, CancellationToken cancellationToken = default) => inner.KeysAsync(prefix, cancellationToken);
    }

    // Windows asks before it ends the session, and may not end it. A held message goes back when it asks; words waiting for
    // an upload keep waiting, and go once the upload is accepted.
    private static async Task CancelledSessionEndKeepsWaitingAsync()
    {
        var sender = new CountingSender();
        using var outbox = new Outbox(sender, [], Step) { Hold = TimeSpan.FromMinutes(5) };
        using var main = new ComposerViewModel(sender, outbox) { IsLive = true };
        using var window = new ComposerViewModel(sender, outbox) { IsLive = true };
        await main.SelectAsync("messenger:1");
        await window.SelectAsync("messenger:2");
        window.Text = "Held words";
        var held = window.SendCommand.ExecuteAsync(null);
        var uploading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queue = new UploadQueue(outbox, "messenger:1", uploading.Task);
        var waiting = Task.WhenAll(queue.SendAsync(main, "First waiting"), queue.SendAsync(main, "Second waiting"));
        Check(await HeldSends.ReturnToDraftsAsync(outbox, [main, window]) == new HeldSends.Outcome(1, 1));
        await held;
        Check(window.Text == "Held words" && main.Text == "" && outbox.ForChat("messenger:1").Count == 2 && sender.Sends == 0);
        uploading.SetResult(true);
        await Within(waiting, "the waiting texts to be let go");
        await Until(() => sender.Sends == 2, "both waiting texts to be sent");
        Check(await HeldSends.ReturnToDraftsAsync(outbox, [main, window], ending: true) == new HeldSends.Outcome(0, 0) && main.Text == "");
        Console.WriteLine("PASS Undo send: a session end Windows cancels leaves words waiting for an upload to be sent once it is accepted");
    }

    // An upload that fails gives each text back once, and a session ending in the turn the first comes back doesn't put it in
    // the draft again.
    private static async Task FailedUploadGivesBackOnceAsync()
    {
        var sender = new CountingSender();
        using var outbox = new Outbox(sender, [], Step);
        using var main = new ComposerViewModel(sender, outbox) { IsLive = true };
        await main.SelectAsync("messenger:1");
        var uploading = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? quitting = null;
        var queue = new UploadQueue(outbox, "messenger:1", uploading.Task, () => quitting ??= HeldSends.ReturnToDraftsAsync(outbox, [main], ending: true));
        var waiting = Task.WhenAll(queue.SendAsync(main, "First waiting"), queue.SendAsync(main, "Second waiting"));
        uploading.SetResult(false);
        await Within(waiting, "the waiting texts to come back");
        await quitting!;
        Check(main.Text == "First waiting" + Environment.NewLine + "Second waiting" && sender.Sends == 0 && !outbox.HasUnsettled);
        Check(await HeldSends.ReturnToDraftsAsync(outbox, [main], ending: true) == new HeldSends.Outcome(0, 0));
        Console.WriteLine("PASS Undo send: an upload that fails gives each waiting text back once, in order");
    }

    private static async Task ComposerAsync()
    {
        var sender = new CountingSender();
        using var outbox = new Outbox(sender, [], Step) { Hold = TimeSpan.FromMinutes(5) };
        using var composer = new ComposerViewModel(sender, outbox) { IsLive = true };
        await composer.SelectAsync("messenger:1");
        composer.Text = "First thought";
        var sending = composer.SendCommand.ExecuteAsync(null);
        Check(composer.Text == "" && outbox.ForChat("messenger:1").Single().State == OutgoingState.Held);
        composer.Text = "Typed meanwhile";
        Check(outbox.TryUndo(outbox.ForChat("messenger:1").Single().LocalId));
        await sending;
        // Back in the box, after what was typed meanwhile, as Restore puts a refused message back.
        Check(composer.Text == "Typed meanwhile" + Environment.NewLine + "First thought" && sender.Sends == 0);
        // Another composer's Undo is not this one's to take.
        using var other = new ComposerViewModel(sender, outbox) { IsLive = true };
        await other.SelectAsync("messenger:1");
        other.Text = "Other window";
        var otherSending = other.SendCommand.ExecuteAsync(null);
        Check(outbox.TryUndo(outbox.ForChat("messenger:1").Single().LocalId));
        await otherSending;
        Check(other.Text == "Other window" && composer.Text == "Typed meanwhile" + Environment.NewLine + "First thought");
        Console.WriteLine("PASS Undo send: the composer that sent a held message gets its words back after anything typed since, and no other composer does");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Undo send assertion failed at UndoSendChecks.cs:{line}{(what is null ? "" : ": " + what)}"); }

    private sealed class CountingSender : IMessageSender
    {
        public int Sends;
        // A submission that has not come back yet, as a send still on the wire.
        public TaskCompletionSource<SendReceipt>? Block;
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        { Sends++; return Block?.Task ?? Task.FromResult(new SendReceipt(chatId, "pending-" + Sends)); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            throw new MessageLink.Core.Backend.BackendException(MessageLink.Core.Backend.BackendFailure.NotReady, $"Generated send is not known yet.");
    }
}
