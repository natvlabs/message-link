using Microsoft.Data.Sqlite;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using MessageLink.Server;
using MessageLink.Storage;

// What a resolve answers between an event naming a message and the copy holding what was read for it: the write waits
// its turn behind a page read of the same conversation, which these checks hold.
internal static partial class WholeHistoryChecks
{
    /// <summary>
    /// From an event on, a resolve answers the message at least as new as the event, with no request beyond the
    /// event's own read, however long the copy's write waits; and once that work ends, however it ends, the copy
    /// answers again.
    /// </summary>
    public static async Task AnnouncedBeforeWrittenAsync()
    {
        await Task.WhenAll(
            WriteWaitsAsync("svc:n"), WriteWaitsAsync("instagram:n"), WriteWaitsAsync("hermes:n"),
            ReadFailsAsync(), ReadsOverlapAsync(), WriteFailsAsync(), DeletedMeanwhileAsync(), ForgottenMeanwhileAsync());
        Console.WriteLine("PASS Whole history answers an announced message as new as its event while the copy's write waits, with no second request, and from the copy once that work ends or fails");
    }

    private static async Task WriteWaitsAsync(string chat)
    {
        await using var rig = await AnnouncedRig.StartAsync(chat);
        await rig.HoldWritesAsync();
        rig.Service.Say(chat, "n3", "second");
        await rig.AnnounceAsync("n3");
        await rig.ReadEndedAsync();
        var answer = await Within(rig.History.ResolveMessageAsync(chat, "n3"));
        Check(answer.Text == "second", $"{chat}: announced, its write still waiting, the resolve answers: {answer.Text}");
        Check(rig.Service.Resolves == 1, $"{chat}: the event's read is the only one: {rig.Service.Resolves}");
        rig.ReleaseWrites();
        await Within(rig.History.SettledAsync());
        // Changed again with no event naming it, and found by a page read: the copy answers, not the event's read.
        rig.Service.Say(chat, "n3", "third");
        await rig.RefreshUntilAsync("n3", "third");
        answer = await Within(rig.History.ResolveMessageAsync(chat, "n3"));
        Check(answer.Text == "third" && rig.Service.Resolves == 1, $"{chat}: once written, the copy answers: {answer.Text}, reads {rig.Service.Resolves}");
    }

    // A read that brought nothing has nothing to write: the copy answers at once, and the service isn't asked for each
    // resolve while the work before it waits.
    private static async Task ReadFailsAsync()
    {
        const string Chat = "svc:n";
        await using var rig = await AnnouncedRig.StartAsync(Chat);
        await rig.HoldWritesAsync();
        // Its write is what the failed read's work waits behind.
        await rig.AnnounceAsync("n2");
        rig.Resolves.Fail = true;
        await rig.AnnounceAsync("n3");
        rig.Resolves.Fail = false;
        await Until(async () =>
        {
            var asked = rig.Resolves.Asked;
            return (await rig.History.ResolveMessageAsync(Chat, "n3")).Text == "words n3" && rig.Resolves.Asked == asked;
        }, "after a failed read the copy answers, the service not asked");
    }

    // Two events name one message and the first one's read ends last: the newer read's words are answered and kept.
    private static async Task ReadsOverlapAsync()
    {
        const string Chat = "svc:n";
        await using var rig = await AnnouncedRig.StartAsync(Chat);
        rig.Service.Say(Chat, "n3", "older");
        var late = rig.Resolves.Late = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.AnnounceAsync("n3");
        rig.Service.Say(Chat, "n3", "newer");
        await rig.AnnounceAsync("n3");
        await rig.ReadEndedAsync();
        var answer = await Within(rig.History.ResolveMessageAsync(Chat, "n3"));
        Check(answer.Text == "newer", $"two reads, the older unfinished: {answer.Text}");
        late.SetResult();
        await Within(rig.History.SettledAsync());
        answer = await Within(rig.History.ResolveMessageAsync(Chat, "n3"));
        Check(answer.Text == "newer" && rig.Service.Resolves == 2, $"two reads, both written: {answer.Text}, reads {rig.Service.Resolves}");
    }

    private static async Task WriteFailsAsync()
    {
        const string Chat = "svc:n";
        await using var rig = await AnnouncedRig.StartAsync(Chat);
        rig.Store("CREATE TRIGGER refuse BEFORE UPDATE ON messages BEGIN SELECT RAISE(ABORT, 'refused'); END");
        rig.Service.Say(Chat, "n3", "second");
        await rig.AnnounceAsync("n3");
        await Within(rig.History.SettledAsync());
        Check(rig.Logged("history write failed"), "the write was refused");
        rig.Store("DROP TRIGGER refuse");
        rig.Service.Say(Chat, "n3", "third");
        await rig.RefreshUntilAsync("n3", "third");
        var answer = await Within(rig.History.ResolveMessageAsync(Chat, "n3"));
        Check(answer.Text == "third", $"after a failed write the copy answers: {answer.Text}");
    }

    // A message that came and was deleted before the copy wrote either: what was read of it is no answer any more (a
    // push would show the words of a message unsent).
    private static async Task DeletedMeanwhileAsync()
    {
        const string Chat = "svc:n";
        await using var rig = await AnnouncedRig.StartAsync(Chat);
        await rig.HoldWritesAsync();
        rig.Service.Add(Chat, "n-gone");
        await rig.AnnounceAsync("n-gone");
        await rig.ReadEndedAsync();
        rig.Service.Remove(Chat, "n-gone");
        rig.Service.Emit(new RealtimeEvent(RealtimeKind.MessageDeleted, Chat, ["n-gone"]));
        await NextRealtimeAsync(rig.Feed);
        Check(await rig.GoneAsync("n-gone"), "a message deleted while its write waits is answered");
    }

    private static async Task ForgottenMeanwhileAsync()
    {
        const string Chat = "svc:n";
        await using var rig = await AnnouncedRig.StartAsync(Chat);
        // An earlier event's read, unfinished, is what the write waits behind.
        var late = rig.Resolves.Late = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await rig.AnnounceAsync("n2");
        rig.Service.Add(Chat, "n-gone");
        await rig.AnnounceAsync("n-gone");
        await rig.ReadEndedAsync();
        rig.Service.Remove(Chat, "n-gone");
        rig.Service.Emit(new RealtimeEvent(RealtimeKind.ChatDeleted, Chat, [Chat]));
        await Until(async () => await rig.History.SavedReactionTargetAsync(Chat, "n1", default) is null, "the deleted conversation leaves the copy");
        Check(await rig.GoneAsync("n-gone"), "a message of a conversation deleted while its write waits is answered");
        late.SetResult();
    }

    // A history over one conversation of three messages, whose writes wait while a page read of it is held.
    private sealed class AnnouncedRig : IAsyncDisposable
    {
        private readonly string chat, folder = Path.Combine(Path.GetTempPath(), "messagelink-history-announced-" + Guid.NewGuid().ToString("N"));
        private readonly HeldReader pages;
        private readonly List<string> lines = [];
        private readonly EventLog events;

        public Service Service { get; } = new();
        public HeldResolver Resolves { get; }
        public ConversationHistory History { get; }
        public EventSubscription Feed { get; private set; } = null!;

        private AnnouncedRig(string chat)
        {
            this.chat = chat;
            Service.Thread(chat, 3);
            pages = new(Service) { Newest = true };
            Resolves = new(Service);
            History = new(new HistoryDatabase(Path.Combine(folder, "history.db"), new AesProtector()), pages, Resolves, null, null, Service, Service,
                line => { lock (lines) lines.Add(line); }, new Facts(_ => false))
            {
                WalkDelay = TimeSpan.FromHours(1), Pace = TimeSpan.Zero, ConfirmAfter = [], AbsenceGrace = TimeSpan.Zero, SentReadBack = TimeSpan.Zero,
            };
            events = new(History.Over(Service));
        }

        public static async Task<AnnouncedRig> StartAsync(string chat)
        {
            var rig = new AnnouncedRig(chat);
            rig.History.Start();
            await rig.History.Opened;
            rig.History.Attach(rig.events);
            rig.events.Start();
            Check((await rig.History.GetMessagesAsync(chat)).Items.Count == 3, $"{chat}: held whole");
            rig.Feed = rig.events.Subscribe();
            return rig;
        }

        public async Task HoldWritesAsync()
        {
            pages.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            History.Started(chat);
            await Within(pages.Holding.Task, $"{chat}: the page read held");
        }

        public void ReleaseWrites()
        {
            var hold = pages.Hold;
            pages.Hold = null;
            hold?.TrySetResult();
        }

        public async Task AnnounceAsync(string id)
        {
            Service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, chat, [id], true));
            while ((await NextRealtimeAsync(Feed)).Ids?.Contains(id) != true) { }
        }

        // Fixed: the read has ended once its event is out (the fake answers at once), but nothing signals that what
        // follows it beside the feed has run, short of the write.
        public Task ReadEndedAsync() => Task.Delay(150);

        public async Task RefreshUntilAsync(string id, string text)
        {
            History.Started(chat);
            await Until(async () => (await History.SyncAsync(new(chat, HeldOnly: true))).Messages.Any(m => m.Id == id && m.Text == text), $"{chat}: a page read finds {text}");
        }

        // The copy has no answer, so the service is asked, and it has none.
        public async Task<bool> GoneAsync(string id)
        {
            try { await Within(History.ResolveMessageAsync(chat, id)); return false; }
            catch (InvalidOperationException) { return true; }
        }

        public bool Logged(string start) { lock (lines) return lines.Any(line => line.StartsWith(start, StringComparison.Ordinal)); }

        public void Store(string sql)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, "history.db"), Pooling = false }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        public ValueTask DisposeAsync()
        {
            ReleaseWrites();
            Resolves.Late?.TrySetResult();
            Feed?.Dispose();
            events.Dispose();
            History.Dispose();
            try { Directory.Delete(folder, true); } catch (IOException) { }
            return ValueTask.CompletedTask;
        }
    }

    // The service's resolves: with Late set, the next one takes its answer at once and gives it only when Late
    // completes; with Fail, each fails.
    private sealed class HeldResolver(IMessageSender inner) : IMessageSender
    {
        private int asked;
        public TaskCompletionSource? Late;
        public volatile bool Fail;
        public int Asked => Volatile.Read(ref asked);

        public async Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref asked);
            if (Fail) throw new IOException("Synthetic read failed.");
            var late = Interlocked.Exchange(ref Late, null);
            var answer = await inner.ResolveMessageAsync(chatId, messageId, cancellationToken);
            if (late is not null) await late.Task.WaitAsync(cancellationToken);
            return answer;
        }
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => inner.GetSendPermissionAsync(chatId, cancellationToken);
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => inner.SendTextAsync(chatId, text, cancellationToken);
    }
}
