using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using MessageLink.Server;
using MessageLink.Storage;

// What a client is answered from a conversation of very long messages: every history answer and event stays within the
// byte budget and says there is more, paging reaches every message, and one that still can't be sent fails its own
// request. The server's own reads of the same are whole. Over a SQLite file in a temporary folder and an in-memory wire, with invented messages.
internal static class HistoryBudgetChecks
{
    private const string Long = "svc:long", Plain = "svc:plain";
    private static readonly DateTimeOffset T0 = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    private const string CutMark = "[The rest of this message is too long to show.]";

    // The harness waits for no suite, and a run that hangs holds the PC's lock.
    public static async Task RunAsync()
    {
        await AnswersAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await EditsAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await LastGuardAsync().WaitAsync(TimeSpan.FromMinutes(1));
        await SearchAsync().WaitAsync(TimeSpan.FromMinutes(1));
    }

    private static async Task AnswersAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-history-budget-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var service = new Service();
        for (var i = 0; i < 120; i++) service.Add(Long, "m" + i.ToString("D3"), T0.AddMinutes(i), 60_000);
        service.Add(Plain, "p1", T0, 5);
        using var db = new HistoryDatabase(Path.Combine(folder, "history.db"), new XorProtector());
        using var history = new ConversationHistory(db, service, service, null, service, null, null, _ => { }, new Facts());
        using var events = new EventLog(history.Over(service));
        try
        {
            history.Attach(events);
            history.Start();
            events.Start();
            await history.Opened.WaitAsync(TimeSpan.FromSeconds(10));
            using var wire = ProtocolRig.Start(new ProtocolServices(Chats: history, Sender: history, Peek: history, History: history, WholeHistory: history, Events: events,
                ConversationSync: new ConversationSync(history)), "0.0-test");
            await wire.Client.ConnectAsync();
            Task<TResult> AskAsync<TParams, TResult>(string method, TParams request) where TParams : class => wire.Client.CallAsync<TParams, TResult>(method, request);

            // The newest page of either kind holds the newest messages that fit, and pages back reach every one.
            var first = await history.SyncAsync(new(Long, null, 200));
            Check(first is { Reset: true, MoreOlder: true } && first.Messages.Count is > 1 and < 120 && first.Messages[^1].Id == "m119", $"newest {first.Messages.Count}");
            Within(first.Messages);
            var seen = new List<string>(first.Messages.Select(message => message.Id));
            for (var oldest = first.Messages[0]; ;)
            {
                var older = await history.OlderAsync(new(Long, oldest.Timestamp, oldest.SortKey, oldest.Id, 200, HeldOnly: seen.Count % 2 == 0));
                Within(older.Messages);
                seen.InsertRange(0, older.Messages.Select(message => message.Id));
                if (!older.More) break;
                Check(older.Messages.Count > 0, "a page that says there is more carries something");
                oldest = older.Messages[0];
            }
            Check(seen.SequenceEqual(Enumerable.Range(0, 120).Select(i => "m" + i.ToString("D3"))), $"paging reached {seen.Count}");
            var paged = new List<string>();
            for (string? cursor = null; ;)
            {
                var page = await AskAsync<MessagesPageParams, Page<ChatMessage>>(ProtocolMethods.MessagesPage, new(Long, cursor));
                Within(page.Items);
                paged.InsertRange(0, page.Items.Select(message => message.Id));
                if (!page.HasMore) break;
                cursor = page.OldestCursor ?? throw new Exception("no cursor for what is older");
            }
            Check(paged.SequenceEqual(seen), $"message pages reached {paged.Count}");
            Console.WriteLine("PASS A conversation of long messages comes in pages that fit a frame, and paging back reaches every message once");

            // More changed than an answer carries: the copy starts over with the newest, and patches on from there.
            using var feed = events.Subscribe();
            var plain = await history.SyncAsync(new(Plain, null));
            for (var i = 0; i < 60; i++) service.Add(Plain, "q" + i.ToString("D3"), T0.AddDays(1).AddMinutes(i), 60_000);
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, Plain, [.. Enumerable.Range(0, 60).Select(i => "q" + i.ToString("D3"))]));
            var change = await NextHistoryAsync(feed);
            Check(change is { Truncated: true, Messages.Count: 0 } && Size(change) < WholeHistoryLimits.MaxAnswerBytes, "an event too big to carry says to read the copy");
            var synced = await history.SyncAsync(new(Plain, plain.Revision));
            Check(synced is { Reset: true, MoreOlder: true } && synced.Messages[^1].Id == "q059", $"reset={synced.Reset} count={synced.Messages.Count}");
            Within(synced.Messages);
            Check(await history.SyncAsync(new(Plain, synced.Revision)) is { Reset: false, Messages.Count: 0 }, "the start-over's revision goes on from there");
            Console.WriteLine("PASS More changed text than an answer or event carries starts the copy over with the newest, which goes on from there");

            // One message bigger than an answer: its event says to read it, every client's read cuts its words alike and says
            // so, and the server reads it whole.
            service.Add(Plain, "big", T0.AddDays(2), 2_000_000, 'x');
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, Plain, ["big"]));
            Check(await NextHistoryAsync(feed) is { Truncated: true, Messages.Count: 0 }, "an event never carries a message cut");
            var patched = await history.SyncAsync(new(Plain, synced.Revision));
            var lone = patched.Messages.Single();
            Check(!patched.Reset && lone.Text!.StartsWith("xxx", StringComparison.Ordinal) && lone.Text.EndsWith(CutMark, StringComparison.Ordinal), "a message too long for one answer is cut and says so");
            Within([lone]);
            var one = new MessageIdParams(Plain, "big");
            // The list's rows may come first in the feed, and fill an answer.
            var fed = new List<ChatMessage>();
            for (var since = synced.Revision; ;)
            {
                var answer = await history.FeedAsync(new(since));
                fed.AddRange(answer.Changes.Where(chat => chat.ChatId == Plain).SelectMany(chat => chat.Messages));
                if (!answer.More) break;
                Check(answer.Revision != since, "the feed goes on");
                since = answer.Revision;
            }
            foreach (var (how, read) in new (string, ChatMessage?)[]
            {
                ("older", (await history.OlderAsync(new(Plain, T0.AddDays(4), "", "", 1))).Messages.Single()),
                ("feed", fed.Single()),
                ("resolve", await AskAsync<MessageIdParams, ChatMessage>(ProtocolMethods.MessagesResolve, one)),
                ("peek", await AskAsync<MessageIdParams, ChatMessage?>(ProtocolMethods.MessagesPeek, one)),
                ("peekWhole", await AskAsync<MessageIdParams, ChatMessage?>(ProtocolMethods.MessagesPeekWhole, one)),
                ("held", (await AskAsync<HistoryHeldParams, HeldHistory>(ProtocolMethods.HistoryHeld, new(Plain, T0.AddDays(2).AddTicks(-1), 10))).Messages.Single()),
            }) Check(read?.Text == lone.Text, how + " cuts it as the sync does");
            var copied = (await history.SyncAsync(new(Plain, null))).Messages;
            var verified = await history.VerifyAsync(new([new(Plain, patched.Revision, copied[0].Timestamp, copied[0].SortKey, copied[0].Id, copied.Count, HistoryDigest.Of(copied))]));
            Check(verified.Chats.Single().Outcome == HistoryCopyOutcomes.Same, "a client's copy with the cut words is the server's: " + verified.Chats.Single().Outcome);
            Check((await history.ResolveMessageAsync(Plain, "big")).Text!.Length == 2_000_000 && (await ((IMessagePeek)history).PeekAsync(Plain, "big"))!.Text!.Length == 2_000_000
                && (await history.ReadHeldAsync(Plain, T0.AddDays(2).AddTicks(-1), 10))!.Messages.Single().Text!.Length == 2_000_000, "the server reads it whole");
            Console.WriteLine("PASS A message longer than an answer is cut to fit and says so, the same however a client reads it, and the server has it whole");

            // What hangs on a message is never dropped to make it fit: nothing would say so.
            service.AddAttached(Plain, "hung", T0.AddDays(5), 9_000);
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, Plain, ["hung"]));
            var hung = (await history.ResolveMessageAsync(Plain, "hung"));
            Check(Size(hung) > WholeHistoryLimits.MaxAnswerBytes && hung.Attachments.Count == 9_000, $"{hung.Attachments.Count} attachments, {Size(hung)} bytes");
            Console.WriteLine("PASS A message whose attachments are more than an answer carries keeps them all");

            // A window keeps every message asked for, from the server's copy or the service: a client joins it with those
            // of a merged conversation's other members, where one left out would be a gap nobody sees.
            for (var i = 0; i < 40; i++) service.Add("svc:unheld", "s" + i.ToString("D3"), T0.AddMinutes(i), 60_000);
            service.Add("svc:unheld", "before", T0.AddMinutes(-1), 5);
            service.Refreshes = true;
            foreach (var (chat, at, count) in new[] { (Long, T0.AddMinutes(60), 40), ("svc:unheld", T0, 41) })
            {
                Check((await history.ReadWindowAsync(chat, at, 20, 20)).Messages is { } whole && whole.Count == count && whole.All(message => !message.Text!.EndsWith(CutMark, StringComparison.Ordinal)), $"{chat}: the server's own window is whole");
                var window = await AskAsync<HistoryWindowParams, HistoryWindowReply>(ProtocolMethods.HistoryWindow, new(chat, at, 20, 20));
                Within(window.Messages);
                Check(window.Messages.Count == count && window.Messages[^1].Text!.EndsWith(CutMark, StringComparison.Ordinal), $"{chat}: a window of {window.Messages.Count}");
                // The fresher copies that follow it are as long.
                Check(window.Refresh is not null == (chat != Long), "the service's window has fresher copies to wait for");
                if (window.Refresh is not { } token) continue;
                var refreshed = (await AskAsync<WindowRefreshParams, WindowRefreshed>(ProtocolMethods.HistoryWindowRefresh, new(token))).Messages;
                Within(refreshed);
                Check(refreshed.Count == count, "the fresher copies keep every message");
            }
            Check(await AskAsync<HistoryHeldParams, HeldHistory>(ProtocolMethods.HistoryHeld, new(Long, T0, 200)) is { Complete: false } after && after.Messages[^1].Id == "m119" && Sum(after.Messages) <= WholeHistoryLimits.MaxAnswerBytes, "what is held after a moment is the newest that fits, and not all of it");
            Check(await history.ReadHeldAsync(Long, T0, 200) is { Messages.Count: 119, Complete: true }, "the server's own read of it is all of it");
            Console.WriteLine("PASS A window of long messages, and its fresher copies, keep every message asked for, with long texts shortened to fit");

            // The service's own page and the list can't be asked for in smaller pieces.
            service.Loading = true;
            var passed = await AskAsync<MessagesPageParams, Page<ChatMessage>>(ProtocolMethods.MessagesPage, new("svc:unheld"));
            Check(passed.Items.Count == 41, "the service's page keeps every message");
            Within(passed.Items);
            service.Loading = false;
            var list = await AskAsync<ChatsListParams, Page<ChatSummary>>(ProtocolMethods.ChatsList, new());
            Check(list.Items.Count == Service.Listed && Sum(list.Items.Select(row => row.Preview!)) <= WholeHistoryLimits.MaxAnswerBytes, "the list keeps every row");
            var listed = 0;
            for (string? next = null; ;)
            {
                var part = await AskAsync<ChatsSyncParams, ChatsSyncResult>(ProtocolMethods.ChatsSync, new(Page: next));
                Check(Sum(part.Items.Select(row => row.Preview!)) <= WholeHistoryLimits.MaxAnswerBytes, "a page of the list's sync fits");
                listed += part.Items.Count;
                if ((next = part.NextPage) is null) break;
            }
            Check(listed == Service.Listed, $"the list's sync keeps every row: {listed}");
            Console.WriteLine("PASS A service's own page and the conversation list keep every row, with long texts shortened to fit");
        }
        finally
        {
            history.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
        }
    }

    // A shortened text put back as an edit would replace the whole message, for everyone, with its beginning. The frames are
    // a released client's: it offers Edit on any message of its own and sends back the words it was shown as the original.
    private static async Task EditsAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messages-history-edits-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var service = new Service();
        for (var i = 0; i < 100; i++) service.Add(Long, "m" + i.ToString("D3"), T0.AddMinutes(i), 19_000);
        service.Add(Plain, "huge", T0, 3_000_000);
        service.Add(Plain, "short", T0.AddMinutes(1), 5);
        using var db = new HistoryDatabase(Path.Combine(folder, "history.db"), new XorProtector());
        using var history = new ConversationHistory(db, service, service, null, service, null, service, _ => { }, new Facts());
        using var events = new EventLog(history.Over(service));
        try
        {
            history.Attach(events);
            history.Start();
            await history.Opened.WaitAsync(TimeSpan.FromSeconds(10));
            foreach (var chat in new[] { Long, Plain }) await history.SyncAsync(new(chat, null));
            var (client, server) = ProtocolRig.CreatePair();
            var dispatcher = new ProtocolDispatcher(server, new ProtocolServices(Chats: history, Sender: history, History: history, Mutations: history, Events: events), "0.0-test");
            _ = dispatcher.Start();
            var number = 0;
            async Task<ResponseFrame> AskAsync(string method, object parameters)
            {
                var id = (++number).ToString();
                await client.SendAsync(JsonSerializer.Serialize(new { t = "req", id, method, @params = parameters }), default);
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (true) if (Frames.TryParse(await client.Incoming.ReadAsync(limit.Token), out var frame, out _) && frame is ResponseFrame answer && answer.Id == id) return answer;
            }
            Task<ResponseFrame> EditAsync(string chatId, string messageId, string? originalText, string text) =>
                AskAsync("messages.edit", new { clientOpId = "edit-" + number, chatId, messageId, originalText, text });
            await client.SendAsync($$"""{"t":"hello","protocol":{{ProtocolVersion.Minimum}},"app":"0.0-released","client":"android"}""", default);

            var window = (await AskAsync("history.window", new { chatId = Long, at = T0.AddMinutes(50), older = 100, newer = 100 })).Result.GetProperty("messages");
            var shown = window.EnumerateArray().Single(message => message.GetProperty("id").GetString() == "m050").GetProperty("text").GetString()!;
            Check(window.GetArrayLength() == 100 && shown.Length < 19_000 && shown.EndsWith(CutMark, StringComparison.Ordinal), $"a window of {window.GetArrayLength()} shows {shown.Length} characters");
            foreach (var (chat, message, original, text, what) in new (string, string, string?, string, string)[]
            {
                (Long, "m050", shown, "fixed" + shown[1..], "the shortened words with a typo fixed"),
                (Long, "m050", shown, "fixed", "the shortened words, the line that says so taken off"),
                (Long, "m050", null, "fixed" + shown[1..], "nothing said of what it started from, the line still in it"),
                (Plain, "huge", null, "fixed", "nothing said, and the copy itself only has it shortened"),
            })
            {
                var refused = (await EditAsync(chat, message, original, text)).Error;
                Check(service.Edits.Count == 0, what + ": reached the service");
                Check(refused is { OutcomeUnknown: false, Message.Text: "This message is too long to edit here." }, what + ": " + refused?.Message.Text);
            }
            Check((await EditAsync(Plain, "short", "<<<<<", "better")).Error is null && (await EditAsync(Long, "m051", null, "better")).Error is null
                && service.Edits.SequenceEqual(["short", "m051"]), "an edit of a whole message goes on");
            client.Close();
            Console.WriteLine("PASS An edit begun from shortened words, as a released client sends it, is refused before the service is asked, and any other goes on");
        }
        finally
        {
            history.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
        }
    }

    // Past every budget: an answer longer than a frame fails its own request, a send's as one that may have gone, and an
    // event that long is a resync. The connection stays.
    private static async Task LastGuardAsync()
    {
        var service = new Service();
        // What hangs on a message is never cut.
        service.AddAttached(Plain, "vast", T0, WebSocketFrameChannel.MaxMessageBytes / 150);
        using var events = new EventLog(service);
        using var wire = ProtocolRig.Start(new ProtocolServices(Chats: service, Sender: service, Events: events), "0.0-test");
        await wire.Client.ConnectAsync();
        var failed = await FailsAsync(() => wire.Client.CallAsync<MessagesPageParams, Page<ChatMessage>>(ProtocolMethods.MessagesPage, new(Plain)));
        Check(failed is BackendException { Failure: BackendFailure.InvalidResponse }, "a read, not a lost connection: " + failed.GetType().Name);
        failed = await FailsAsync(() => wire.Client.MutateAsync<SendTextParams, SendReceipt>(ProtocolMethods.MessagesSend, new("op-1", Plain, "words")));
        Check(failed is SendException { OutcomeUnknown: true }, "a send: " + failed.GetType().Name);
        events.AppendState(ProtocolTransportChecks.FakeState());
        var feed = await wire.Client.SubscribeEventsAsync(null, null);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task<EventItem> NextAsync() => await feed.ReadAsync(limit.Token) ?? throw new Exception("the feed ended");
        Check(await NextAsync() is { IsResync: true } && await NextAsync() is { State: not null }, "the opening");
        var at = events.AppendHistory(new HistoryChange(Plain, "e.1", "e.2", [service.Only(Plain)], []));
        Check(await NextAsync() is { IsResync: true } resync && resync.Seq == at && await NextAsync() is { State: not null } state && state.Seq == at, "a resync, then the state");
        Check((await wire.Client.CallAsync<ChatIdParams, SendPermission>(ProtocolMethods.ChatsSendPermission, new(Plain))).Allowed, "the connection still answers");
        Console.WriteLine("PASS An answer longer than a frame fails its own request, a send's as one that may have gone, an event that long is a resync and the state, and the connection stays");
    }

    // A kept search has no next page to go on to, so its one answer carries the newest matches a frame holds, and says when
    // that is not all of them.
    private static async Task SearchAsync()
    {
        foreach (var (matches, length, all) in new[] { (120, 60_000, false), (50, 60_000, true), (3, 5, true), (3, 2_000_000, true) })
        {
            var kept = new KeptSearchCase("budget", [.. Enumerable.Range(0, matches).Select(i => KeptSearchCase.Hit("m" + i.ToString("D3"), T0.AddMinutes(-i), new string('x', length)))], false, null);
            using var wire = ProtocolRig.Start(new ProtocolServices(KeptHistory: kept), "0.0-test");
            var found = await new KeptHistoryProxy(wire.Client).SearchAsync(new("x", SearchKind.Messages), default);
            var size = Size(found);
            Check(found.HasMore == !all && found.OldestCursor is null && found.Items.Count == matches == all, $"{matches} matches of {length}: {found.Items.Count} came, more={found.HasMore}");
            Check(found.Items.Select(hit => hit.Message!.Id).SequenceEqual(kept.Found.Take(found.Items.Count).Select(hit => hit.Message!.Id)), "the newest, in order");
            // The most that fits, not a history page's share: what is left out here can't be asked for next.
            Check(all || size > 2_500_000 && size < WebSocketFrameChannel.MaxMessageBytes, $"{size} bytes");
        }
        Console.WriteLine("PASS A kept search too big for one answer gives the newest matches that fit and says older ones were left out, and any other gives them all");
    }

    private static async Task<Exception> FailsAsync(Func<Task> call)
    {
        try { await call().WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (Exception failure) { return failure; }
        throw new Exception("the call was answered");
    }

    private static async Task<HistoryChange> NextHistoryAsync(EventSubscription feed)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await feed.ReadAsync(limit.Token) is { } item) if (item.History is { } change) return change;
        throw new Exception("the feed ended");
    }

    private static int Size<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, ProtocolJson.Options).Length;
    private static int Sum(IEnumerable<ChatMessage> messages) => messages.Sum(Size);

    private static void Within(IReadOnlyList<ChatMessage> messages, [CallerLineNumber] int line = 0) =>
        Check(messages.Count > 0 && Sum(messages) <= WholeHistoryLimits.MaxAnswerBytes, $"{messages.Count} messages, {Sum(messages)} bytes", line);

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HistoryBudgetChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    private sealed class Facts : IHistoryFacts
    {
        public HistoryFacts FactsOf(string chatId) => HistoryFacts.Plain;
        public bool TryTakeUnaskedRead(string chatId) => true;
    }

    // A service that answers every conversation in one page, whatever its size.
    private sealed class Service : IChatReader, IMessageSender, IRealtimeFeed, IHistoryWindowReader, IMessageMutations
    {
        public const int Listed = 60;
        private readonly Dictionary<string, List<ChatMessage>> threads = new(StringComparer.Ordinal);
        private readonly System.Threading.Channels.Channel<RealtimeEvent> feed = System.Threading.Channels.Channel.CreateUnbounded<RealtimeEvent>();
        // Its pages are still loading, so the server's copy takes none and hands them on.
        public bool Loading;
        // Its windows are followed by fresher copies of the same messages.
        public bool Refreshes;
        public readonly List<string> Edits = [];

        public Task EditAsync(string chatId, string messageId, string? originalText, string text, CancellationToken cancellationToken = default) { Edits.Add(messageId); return Task.CompletedTask; }
        public Task DeleteAsync(string chatId, string messageId, bool forEveryone, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void Add(string chat, string id, DateTimeOffset at, int length, char of = '<') => Add(chat, Message(chat, id, at, length, of));
        public void AddAttached(string chat, string id, DateTimeOffset at, int count) =>
            Add(chat, Message(chat, id, at, 5) with { Attachments = [.. Enumerable.Range(0, count).Select(i => new MessageAttachment(new string('n', 150), "file", null, null, false, false, false, "a" + i))] });
        private void Add(string chat, ChatMessage message)
        {
            lock (threads)
            {
                if (!threads.TryGetValue(chat, out var thread)) threads[chat] = thread = [];
                thread.Add(message);
            }
        }

        private static ChatMessage Message(string chat, string id, DateTimeOffset at, int length, char of = '<') => new(id, chat, "p", "Person", at, id.PadLeft(8, '0'), new string(of, length), "text",
            false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

        public ChatMessage Only(string chat) { lock (threads) return threads[chat].Single(); }
        public void Emit(RealtimeEvent change) => feed.Writer.TryWrite(change);

        public async Task RunAsync(Func<RealtimeEvent, CancellationToken, Task> receive, CancellationToken cancellationToken)
        {
            await foreach (var change in feed.Reader.ReadAllAsync(cancellationToken)) await receive(change, cancellationToken);
        }

        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            lock (threads) return Task.FromResult(new Page<ChatMessage>(olderThan is null ? [.. threads[chatId].OrderBy(message => message.Timestamp)] : [], false, null, null, IsRefreshing: Loading));
        }

        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            lock (threads) return Task.FromResult(threads[chatId].Single(message => message.Id == messageId));
        }

        public bool CanReadWindow(string chatId) => true;
        public Task<HistoryWindow> ReadWindowAsync(string chatId, DateTimeOffset at, int older, int newer, CancellationToken cancellationToken = default)
        {
            ChatMessage[] messages;
            lock (threads) messages = [.. threads[chatId].OrderBy(message => message.Timestamp)];
            return Task.FromResult(new HistoryWindow(messages, false, false) { Refreshed = Refreshes ? Task.FromResult<IReadOnlyList<ChatMessage>>(messages) : null });
        }

        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => Task.FromResult(new Page<ChatSummary>(
            [.. Enumerable.Range(0, Listed).Select(i => new ChatSummary("svc:row" + i, "svc:me", "Row", "Service", "single", T0, 0, false, false, false, false, null, Message("svc:row" + i, "r", T0, 60_000), [],
                null, null, ChatCapabilities.Unknown, [], 0))], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $"Synthetic"));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) =>
            Task.FromResult(new SendReceipt(chatId, new string('x', WebSocketFrameChannel.MaxMessageBytes)));
    }
}
