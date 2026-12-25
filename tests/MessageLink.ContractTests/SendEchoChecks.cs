using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// A sent message's own copy from the network can arrive before the send call returns. It must not be drawn twice.
internal static class SendEchoChecks
{
    // On one thread, as the app draws: a send's follow-up render would otherwise run beside the check's own.
    public static async Task RunAsync()
    {
        using var ui = new UiThread();
        await ui.InvokeAsync(EchoesAsync);
        await ui.InvokeAsync(ChangedSinceAsync);
        await ui.InvokeAsync(LateReadAsync);
    }

    private static async Task EchoesAsync()
    {
        var backend = new Backend();
        using var outbox = new Outbox(backend);
        using var history = new ConversationViewModel(backend, new());
        history.AttachOutbox(outbox);
        await history.OpenAsync(backend.Chat);

        // Two identical sends; neither call has returned yet.
        _ = outbox.SendAsync("c", "ok");
        _ = outbox.SendAsync("c", "ok");
        Check(history.Messages.Count(m => m.Message.Text == "ok") == 2);

        // The network's copy of the first arrives before its send call returns.
        backend.Rows = [.. backend.Rows, new("echo1", "c", "me", null, DateTimeOffset.UtcNow, "z1", "ok", "text", true, false, false, null, null, [], [],
            new("SUCCESS", null, null, null, new Dictionary<string, bool?>()))];
        await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, "c", ["echo1"])], true, default);
        Check(history.Messages.Count(m => m.Message.Text == "ok") == 2);
        Check(history.Messages.Count(m => m.Message.Id == "echo1") == 1);
        Console.WriteLine("PASS An early network copy replaces its pending message instead of doubling it; two identical sends stay two");
        backend.Release.TrySetResult();

        // The send call returns first with a transaction id the network's copy does not carry, and the copy follows.
        var accepting = new Backend { Accept = true };
        using var outbox2 = new Outbox(accepting);
        using var history2 = new ConversationViewModel(accepting, new());
        history2.AttachOutbox(outbox2);
        await history2.OpenAsync(accepting.Chat);
        _ = outbox2.SendAsync("c", "hello");
        // Fixed: the send gives no signal that it has begun; the network's copy must arrive while it is under way.
        await Task.Delay(50);
        accepting.Rows = [new("real1", "c", "me", null, DateTimeOffset.UtcNow, "z1", "hello", "text", true, false, false, null, null, [], [],
            new("PENDING", null, null, null, new Dictionary<string, bool?>()))];
        await history2.ApplyEventsAsync(accepting, [new(RealtimeKind.MessageChanged, "c", ["real1"])], true, default);
        Check(history2.Messages.Count(m => m.Message.Text == "hello") == 1);
        Console.WriteLine("PASS A network copy arriving after the send call returned a transaction id is not drawn twice");

        // Each send reports its outcome once, as fixed words and numbers: no conversation, message id or text.
        var confirmable = new Backend { Accept = true };
        confirmable.Rows = [new("transaction-1", "google-direct:c", "me", null, DateTimeOffset.UtcNow, "z1", "secret words", "text", true, false, false, null, null, [], [],
            new("SUCCESS", null, null, null, new Dictionary<string, bool?>()))];
        using var timed = new Outbox(confirmable, followUpDelays: [], lookupStep: TimeSpan.FromMilliseconds(10));
        var lines = new List<string>();
        timed.Timed += (_, line) => lines.Add(line);
        await timed.SendAsync("google-direct:c", "secret words");
        Check(lines.Count == 1 && System.Text.RegularExpressions.Regex.IsMatch(lines[0], @"^send outcome=confirmed ms=\d+ via=lookup service=google_messages$"));

        // Not yet findable: it reports unconfirmed, and the echo that follows still reports how long it really took.
        confirmable.Rows = [];
        lines.Clear();
        await timed.SendAsync("google-direct:c", "later words");
        Check(lines.Count == 1 && System.Text.RegularExpressions.Regex.IsMatch(lines[0], @"^send outcome=unconfirmed ms=\d+ service=google_messages$"));
        // A lookup that fails because the row is absent (the helper knows the pairing but never got the row; the throw
        // here is the in-process InvalidOperationException, the remote server's is a ProtocolException) is "not yet":
        // the pass does not fail, the message stays pending and nothing is sent again.
        await timed.ReconcileAsync("google-direct:c");
        Check(lines.Count == 1 && confirmable.Sends == 2);
        confirmable.Rows = [new("transaction-1", "google-direct:c", "me", null, DateTimeOffset.UtcNow, "z1", "later words", "text", true, false, false, null, null, [], [],
            new("SUCCESS", null, null, null, new Dictionary<string, bool?>()))];
        await timed.ReconcileAsync("google-direct:c");
        Check(lines.Count == 2 && System.Text.RegularExpressions.Regex.IsMatch(lines[1], @"^send outcome=confirmed ms=\d+ via=reconcile service=google_messages$"));
        Console.WriteLine("PASS A lookup that throws because the row is absent leaves the send pending, fails no reconcile pass, and confirms once the row appears");

        // A refusal and an uncertain outcome each say so, and nothing else.
        foreach (var (unknown, word) in new[] { (false, "failed"), (true, "unknown") })
        {
            var refusing = new Backend { Unknown = unknown };
            refusing.Release.TrySetResult();
            using var failing = new Outbox(refusing);
            var failures = new List<string>();
            failing.Timed += (_, line) => failures.Add(line);
            await failing.SendAsync("messenger:c", "words");
            Check(failures.Count == 1 && System.Text.RegularExpressions.Regex.IsMatch(failures[0], $"^send outcome={word} ms=\\d+ service=messenger$"));
        }
        Console.WriteLine("PASS A send reports confirmed, unconfirmed, failed or unknown once, in fixed words and milliseconds");
    }

    // What a view keeps of a confirmed send only fills the gap until the history holds it. A message edited, reacted to or deleted elsewhere while the
    // view shows another conversation is drawn as the history has it, in the view it was sent from and in one that has not opened it yet.
    private static async Task ChangedSinceAsync()
    {
        var backend = new Backend { Accept = true };
        ChatMessage sent = new("transaction-1", "c", "me", null, DateTimeOffset.UtcNow, "z1", "first words", "text", true, false, false, null, null, [], [],
            new("SUCCESS", null, null, null, new Dictionary<string, bool?>()));
        using var outbox = new Outbox(backend, followUpDelays: [], lookupStep: TimeSpan.FromMilliseconds(10));
        var kept = new ConversationCache();
        using var from = new ConversationViewModel(backend, kept); using var other = new ConversationViewModel(backend, kept); using var away = new ConversationViewModel(backend, kept);
        var elsewhere = backend.Chat with { Id = "d" };
        foreach (var view in new[] { from, other, away }) view.AttachOutbox(outbox);
        await from.OpenAsync(backend.Chat); await other.OpenAsync(elsewhere); await away.OpenAsync(elsewhere);
        // The service confirms the send before any history holds it: it stays drawn.
        backend.Known = [sent];
        await outbox.SendAsync("c", "first words");
        Check(!outbox.HasUnsettled && from.Messages.Single().Message is { Id: "transaction-1", Text: "first words" });
        await from.OpenAsync(elsewhere);
        await from.OpenAsync(backend.Chat);
        Check(from.Messages.Single().Message.Text == "first words");

        await from.OpenAsync(elsewhere);
        backend.Rows = [sent with { Text = "edited words", EditedAt = DateTimeOffset.UtcNow, Reactions = [new("❤️", "them")] }];
        RealtimeEvent[] edited = [new(RealtimeKind.MessageChanged, "c", ["transaction-1"], false)];
        kept.Invalidate(edited, false);
        await from.ApplyEventsAsync(backend, edited, false, default); await other.ApplyEventsAsync(backend, edited, false, default);
        foreach (var view in new[] { from, other })
        {
            await view.OpenAsync(backend.Chat);
            Check(view.Messages.Single().Message is { Text: "edited words", Reactions.Count: 1 });
        }

        // Deleted while the service was not connected here, so the batch only passed the view by.
        backend.Rows = [];
        RealtimeEvent[] deleted = [new(RealtimeKind.MessageDeleted, "c", ["transaction-1"])];
        kept.Invalidate(deleted, false);
        away.PassedBy(deleted, false);
        await away.OpenAsync(backend.Chat);
        Check(away.Messages.Count == 0);
        Console.WriteLine("PASS A sent message changed or deleted elsewhere is drawn as it is now, in every view, and one the history does not hold yet stays drawn");
    }

    // A history read that began before a send was confirmed can be answered after the sent message is drawn. It does not hold the message, which stays drawn
    // however the send was settled: by looking it up, or by its copy. A read that began since says what became of it, changed or gone.
    private static async Task LateReadAsync()
    {
        foreach (var (byCopy, gone) in new[] { (false, false), (false, true), (true, false), (true, true) })
        {
            var backend = new Backend { Accept = true };
            using var outbox = new Outbox(backend, followUpDelays: [], lookupStep: TimeSpan.FromMilliseconds(10));
            using var history = new ConversationViewModel(backend, new());
            history.AttachOutbox(outbox);
            await history.OpenAsync(backend.Chat);
            var late = backend.Late = new();
            var reading = history.RefreshCommand.ExecuteAsync(null);
            backend.Late = null;
            await outbox.SendAsync("c", "first words");
            ChatMessage sent = new(byCopy ? "real1" : "transaction-1", "c", "me", null, DateTimeOffset.UtcNow, "z1", "first words", "text", true, false, false, null, null, [], [],
                new("SUCCESS", null, null, null, new Dictionary<string, bool?>()));
            backend.Known = [sent];
            await history.ApplyEventsAsync(backend, [new(RealtimeKind.MessageChanged, "c", [sent.Id])], false, default);
            if (!byCopy) await outbox.ReconcileAsync("c");
            Check(!outbox.HasUnsettled && history.Messages.Single().Message.Id == sent.Id && !reading.IsCompleted);
            late.SetResult();
            await reading;
            Check(history.Messages.Count == 1 && history.Messages[0].Message is { Text: "first words" } drawn && drawn.Id == sent.Id);

            backend.Rows = gone ? [] : [sent with { Text = "edited words" }];
            await history.RefreshCommand.ExecuteAsync(null);
            Check(gone ? history.Messages.Count == 0 : history.Messages.Single().Message.Text == "edited words");
        }
        Console.WriteLine("PASS A confirmed send stays drawn when a history read from before it is answered late, and a read that began since draws it as it is now, or gone");
    }

    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Send echo assertion failed at SendEchoChecks.cs:{line}"); }

    private sealed class Backend : IChatReader, IMessageSender
    {
        public readonly TaskCompletionSource Release = new();
        public bool Accept, Unknown;
        public int Sends;
        public ChatSummary Chat { get; } = new("c", "a", "Chat", "Network", "single", null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
        // The history, and what only a lookup by id finds.
        public ChatMessage[] Rows = [], Known = [];
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat with { Id = chatId });
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        // Holds back the answer to a history read, which is the history as it was when it was asked for.
        public TaskCompletionSource? Late;
        public async Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            var page = new Page<ChatMessage>([.. Rows.Where(m => m.ChatId == chatId)], false, null, null);
            if (Late is { } late) await late.Task;
            return page;
        }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Rows.Concat(Known).First(m => m.Id == messageId));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $"test"));
        public async Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default)
        {
            Sends++;
            if (Accept) return new SendReceipt(chatId, "transaction-1");
            await Release.Task;
            throw new SendException(Unknown, $"not sent in test");
        }
    }
}
