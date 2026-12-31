using Microsoft.Data.Sqlite;
using MessageLink.App.Services.Hermes;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using MessageLink.Server;
using MessageLink.Server.Backup;
using MessageLink.Storage;

// What the history holds is kept, and what it owes is read: a Hermes conversation a backup brought back, a read a
// reconnect owes, a read that failed after a check decided on it, and a newest message taken back without a word.
internal static partial class WholeHistoryChecks
{
    private const string RestoredHermes = "hermes:mltest";

    // A server's Hermes and history over one data folder, as a server opens them. Its walk waits, so what happens is
    // what the assistant's own events set going, unless the check asks for the walk at once. With no [feed], no event sets
    // anything going.
    private static async Task RunHermesServerAsync(ServerBackupPaths paths, IStateProtector protector, HermesChecks.FakeHermes hermes, TimeSpan walkDelay,
        Func<HermesBackend, ConversationHistory, EventLog, Task> work, bool feed = true)
    {
        var backend = new HermesBackend(new HermesChecks.Protector(), new HermesStore(Path.Combine(paths.Data, "Hermes"), new HermesChecks.Protector()),
            new HttpClient(hermes) { Timeout = Timeout.InfiniteTimeSpan }, log: _ => { }) { AcceptWait = TimeSpan.FromSeconds(2), FillEvery = TimeSpan.Zero, HoldUpTo = 0 };
        var history = new ConversationHistory(new HistoryDatabase(paths.History, protector), backend, backend, null, null, null, null, _ => { }, new Facts(_ => true))
        {
            WalkDelay = walkDelay, Pace = TimeSpan.Zero, ConfirmAfter = [], AbsenceGrace = TimeSpan.Zero, RetryAfter = TimeSpan.FromMilliseconds(100),
        };
        try
        {
            history.Start();
            await history.Opened;
            using var events = new EventLog(history.Over(backend));
            history.Attach(events);
            if (feed) events.Start();
            await work(backend, history, events);
        }
        finally
        {
            history.Dispose();
            await backend.CloseAsync();
            backend.Dispose();
            SqliteConnection.ClearAllPools();
        }
    }

    private static HermesStoredMessage[] HermesThreadOf(string series, int count, DateTimeOffset start) =>
        [.. Enumerable.Range(1, count).Select(n => new HermesStoredMessage($"{RestoredHermes}:{series}{n:x14}", start.AddMinutes(n), n % 2 == 1, $"words {series} {n}",
            State: n % 2 == 1 ? HermesMessageState.Sent : HermesMessageState.Done))];

    // What the server holds, read from no service.
    private static async Task<HistorySyncResult> HeldAsync(ConversationHistory history, string chat, string? since = null) =>
        await history.SyncAsync(new(chat, since, WholeHistoryLimits.MaxPage, HeldOnly: true));

    /// <summary>
    /// A server backup holds an assistant's messages in the history and nothing of the assistant itself. Added again
    /// on the restored server it starts with an empty thread, whose first line is its greeting: the messages the
    /// backup brought back stay, on the server and in every client's copy, and what comes after joins them.
    /// </summary>
    public static async Task HermesRestoredAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messagelink-history-restored-" + Guid.NewGuid().ToString("N"));
        HermesProfileInput[] assistant = [new("mltest", "key-one")];
        const string address = "http://hermes.test:8642/";
        var start = DateTimeOffset.UtcNow.AddDays(-2);
        var before = HermesThreadOf("aa", 120, start);
        string[] restored = [.. before.Select(m => m.Id)];
        try
        {
            // The server that was backed up: its assistant's thread held whole, in one case, and only from its newest
            // page in the other (its cursor names a message no later thread has).
            foreach (var whole in new[] { true, false })
            {
                var name = whole ? "whole" : "newest";
                var paths = ServerBackupChecks.NewServer(root, name, out var protector);
                var store = new HermesStore(Path.Combine(paths.Data, "Hermes"), new HermesChecks.Protector());
                await store.SaveSettingsAsync(new(address, [new("mltest", "key-one")]));
                await store.SaveThreadAsync(new("mltest", "20261101_070000_0a0b0c0d", before, ReadUpTo: before[^1].At));
                await RunHermesServerAsync(paths, protector, new HermesChecks.FakeHermes(), TimeSpan.FromHours(1), async (_, history, _) =>
                {
                    var page = await history.GetMessagesAsync(RestoredHermes);
                    while (whole && page.HasMore) page = await history.GetMessagesAsync(RestoredHermes, page.OldestCursor);
                    Check((await HeldAsync(history, RestoredHermes)).Messages.Count == (whole ? 120 : 50), "the copy before the backup");
                }, feed: false);
                var folder = Path.Combine(root, name, "backups");
                Directory.CreateDirectory(folder);
                var backup = new ServerBackupService(paths, protector, folder, null, "9.9.9", _ => { });
                await backup.SetPasswordAsync("correct horse battery");
                Check((await backup.BackUpNowAsync()).Succeeded, "the backup");

                var added = ServerBackupChecks.NewServer(root, name + "-restored", out var addedProtector);
                await RestoreAsync(added, addedProtector, folder, backup.Settings.LastName!);
                Check(!Directory.Exists(Path.Combine(added.Data, "Hermes")), "a backup holds nothing of Hermes itself");
                string[] kept = whole ? restored : restored[70..];
                await RunHermesServerAsync(added, addedProtector, new HermesChecks.FakeHermes(), TimeSpan.FromHours(1), async (backend, history, events) =>
                {
                    var client = await HeldAsync(history, RestoredHermes);
                    Check(client.Messages.Select(m => m.Id).SequenceEqual(kept), "the backup's messages are held before the assistant is added");
                    using var feed = events.Subscribe();
                    await backend.ConfigureAsync(address, assistant);
                    // The greeting, written when the assistant first answers, with nothing sent.
                    await Until(async () => (await HeldAsync(history, RestoredHermes)).Messages[^1].Text == HermesBackend.Greeting, "the greeting in the copy");
                    // The read of the whole thread the greeting set going has ended: the copy is whole again.
                    await Until(() => ReadAgainAsync(history), "the thread read again after the greeting");
                    await history.SettledAsync();
                    var greeted = await HeldAsync(history, RestoredHermes, client.Revision);
                    Check(!greeted.Reset && greeted.Removed.Count == 0 && greeted.Messages.Count == 1,
                        $"the greeting is all that changed for a client: reset={greeted.Reset} removed={greeted.Removed.Count} messages={greeted.Messages.Count}");
                    var sent = await backend.SendTextAsync(RestoredHermes, "A new question");
                    await Until(async () => (await HeldAsync(history, RestoredHermes)).Messages[^1] is { IsOutgoing: false, Text: "Hello there" }, "the reply in the copy");
                    await Until(() => history.Queued == 0, "the reads the reply set going");
                    await history.SettledAsync();
                    var after = await HeldAsync(history, RestoredHermes, client.Revision);
                    Check(!after.Reset && after.Removed.Count == 0, "a client was told to replace its copy");
                    var held = await HeldAsync(history, RestoredHermes);
                    Check(held.Messages.Take(kept.Length).Select(m => m.Id).SequenceEqual(kept) && held.Messages.Count == kept.Length + 3
                        && held.Messages[kept.Length + 1].Id == sent.PendingMessageId, $"the restored messages, then the greeting, the question and its answer: {held.Messages.Count}");
                    // Scrolled back to where the copy begins, there is nothing older, and no error on the way.
                    var page = await history.GetMessagesAsync(RestoredHermes);
                    var ids = page.Items.Select(m => m.Id).ToList();
                    for (var pages = 0; page.HasMore; pages++)
                    {
                        Check(pages < 10, "the pages back never end");
                        page = await history.GetMessagesAsync(RestoredHermes, page.OldestCursor);
                        ids.InsertRange(0, page.Items.Select(m => m.Id));
                    }
                    Check(ids.Take(kept.Length).SequenceEqual(kept) && ids.Count == kept.Length + 3, $"paged back through the restored messages: {ids.Count}");
                });
                // And after the next start, whose walk reads the thread whole again.
                await RunHermesServerAsync(added, addedProtector, new HermesChecks.FakeHermes(), TimeSpan.Zero, async (_, history, _) =>
                {
                    await Until(() => ReadAgainAsync(history), "the start's walk read the thread");
                    Check((await HeldAsync(history, RestoredHermes)).Messages.Count == kept.Length + 3, "the next start's walk kept them");
                });
            }
            Console.WriteLine("PASS A restored Hermes conversation keeps its messages when the assistant is added again, through its greeting, a question and a restart");

            // The assistant was added to the new server while the old one still ran, so its thread began before the
            // backup's last message: the old server's messages from then on are in no thread, and stay.
            var early = ServerBackupChecks.NewServer(root, "early", out var earlyProtector);
            var own = HermesThreadOf("bb", 30, start.AddMinutes(100).AddSeconds(30));
            var ownStore = new HermesStore(Path.Combine(early.Data, "Hermes"), new HermesChecks.Protector());
            await ownStore.SaveSettingsAsync(new(address, [new("mltest", "key-one")]));
            await ownStore.SaveThreadAsync(new("mltest", "20261102_070000_0a0b0c0d", own, ReadUpTo: own[^1].At));
            var made = Path.Combine(root, "whole", "backups");
            await RestoreAsync(early, earlyProtector, made, Path.GetFileName(Directory.EnumerateFiles(made).Single()));
            await RunHermesServerAsync(early, earlyProtector, new HermesChecks.FakeHermes(), TimeSpan.Zero, async (_, history, _) =>
            {
                await Until(async () => (await HeldAsync(history, RestoredHermes)).Messages.Count(m => own.Any(o => o.Id == m.Id)) == 30, "this server's own thread in the copy");
                var held = (await HeldAsync(history, RestoredHermes)).Messages.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
                Check(held.Count == 150 && restored.All(held.Contains), $"the backup's messages beside this server's own: {held.Count}");
            });
            Console.WriteLine("PASS A restored Hermes conversation keeps the backup's messages that fall among the ones this server's own thread holds");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }

        // Every conversation is in doubt after a start, until a read of its thread.
        static async Task<bool> ReadAgainAsync(ConversationHistory history) =>
            await history.ReadHeldAsync(RestoredHermes, DateTimeOffset.UtcNow.AddHours(-1), 500) is { Complete: true };

        static async Task RestoreAsync(ServerBackupPaths paths, IStateProtector protector, string folder, string file)
        {
            await ServerRestore.StageAsync(paths, protector, new RestorePlan(1, file, "correct horse battery", [], DateTimeOffset.UtcNow));
            Check(await ServerRestore.StartAsync(paths, protector, folder, () => false, _ => { }) is RestoreStart.Open { Outcome.Outcome: RestoreOutcomes.Restored }, "the restore");
        }
    }

    /// <summary>
    /// What a reconnect owes is read. Messenger says it connected and straight after names every conversation as
    /// changed: each is read again though its list row did not move, so a reaction made while it was away is there. And
    /// a conversation read because its row moved is read again when that read fails, though the row moves no more.
    /// </summary>
    public static async Task OwedReadsAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-history-owed-" + Guid.NewGuid().ToString("N"));
        var service = new Service();
        string[] chats = [.. Enumerable.Range(1, 6).Select(n => $"svc:{(char)('p' + n)}")];
        foreach (var chat in chats) service.Thread(chat, 4);
        try
        {
            using var history = new ConversationHistory(new HistoryDatabase(Path.Combine(folder, "history.db"), new AesProtector()), service, service, null, null, null, null, _ => { },
                new Facts(_ => true))
            {
                // Paced, so the conversations wait in the queue as they do on a server.
                WalkDelay = TimeSpan.FromHours(1), Pace = TimeSpan.FromMilliseconds(60), ConfirmAfter = [], AbsenceGrace = TimeSpan.Zero, RetryAfter = TimeSpan.FromMilliseconds(100),
            };
            history.Start();
            await history.Opened;
            using var events = new EventLog(history.Over(service));
            history.Attach(events);
            events.Start();
            foreach (var chat in chats) await history.GetMessagesAsync(chat);
            service.Emit(new RealtimeEvent(RealtimeKind.Disconnected, Scope: "svc:"));
            foreach (var chat in chats) service.React(chat, chat[^1] + "2", "y");
            service.Emit(new RealtimeEvent(RealtimeKind.Connected, Scope: "svc:"));
            service.Emit(new RealtimeEvent(RealtimeKind.ChatChanged, null, chats));
            foreach (var chat in chats)
                await Until(async () => (await HeldAsync(history, chat)).Messages.Single(m => m.Id == chat[^1] + "2").Reactions.Count == 1, "a reaction made while the service was away: " + chat);
            await Until(() => history.Queued == 0, "the reconnect's reads");
            Console.WriteLine("PASS A reconnect reads each conversation again though the service names it as changed straight after and its row did not move");

            // The row moved, and the read it asks for fails.
            var moved = chats[0];
            service.Add(moved, "missed");
            var failing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            failing.SetResult();
            service.FailNextRead = failing;
            service.Emit(new RealtimeEvent(RealtimeKind.ChatChanged, null, [moved]));
            Check(await service.ReadHeld.WaitAsync(Patience), "a conversation whose row moved is read");
            await Until(async () => (await HeldAsync(history, moved)).Messages[^1].Id == "missed", "the message, once the read that failed is made again");

            // And one that could not be taken (an older page still loading), the same.
            service.RefreshingOlder = true;
            service.Add(moved, [.. Enumerable.Range(1, 7).Select(n => "later" + n)]);
            service.Emit(new RealtimeEvent(RealtimeKind.ChatChanged, null, [moved]));
            await Within(service.RefreshingServed.Task, "a read that meets a page still loading");
            service.RefreshingOlder = false;
            await Until(async () => (await HeldAsync(history, moved)).Messages.Count(m => m.Id.StartsWith("later", StringComparison.Ordinal)) == 7, "the messages, once the page has loaded");
            Console.WriteLine("PASS A conversation read because its row moved is read again when that read fails or can't be taken");
        }
        finally { try { Directory.Delete(folder, recursive: true); } catch (Exception) { } }
    }

    /// <summary>
    /// The newest message, taken back or deleted elsewhere on a service that says nothing of it: no later message spans
    /// it, so it goes once two reads, some minutes apart, both lack it. One read lacking it may be a moment old, and a
    /// read that has it again starts over. No read is made for it, and a service that announces removals is believed.
    /// </summary>
    public static async Task TakenBackNewestAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-history-taken-back-" + Guid.NewGuid().ToString("N"));
        const string instagram = "instagram:me:chat:i", voice = "gvoice:0123456789abcdef:t.v", plain = "svc:p", late = "instagram:me:chat:l";
        var service = new Service();
        foreach (var chat in new[] { instagram, voice, plain, late }) service.Thread(chat, 4);
        var clock = new ManualClock();
        var lines = new List<string>();
        try
        {
            // No budget for a read nobody asked for, so every read here is an open's.
            using var history = new ConversationHistory(new HistoryDatabase(Path.Combine(folder, "history.db"), new AesProtector()), service, service, null, null, null, null,
                line => { lock (lines) lines.Add(line); }, new Facts(_ => false))
            {
                WalkDelay = TimeSpan.FromHours(1), Pace = TimeSpan.Zero, ConfirmAfter = [], AbsenceGrace = TimeSpan.Zero, OpenRefreshAfter = TimeSpan.Zero, Clock = clock,
                RetryAfter = TimeSpan.FromMilliseconds(100),
            };
            history.Start();
            await history.Opened;
            using var events = new EventLog(history.Over(service));
            history.Attach(events);
            events.Start();
            var opens = new Dictionary<string, int>(StringComparer.Ordinal);
            int Settled(string chat) { lock (lines) return lines.Count(line => line.StartsWith("history fill chat=" + ConversationHistory.Tag(chat) + " ", StringComparison.Ordinal)); }
            async Task OpenAsync(string chat)
            {
                var settled = Settled(chat);
                // Stale only once a millisecond has passed since the last read (OpenRefreshAfter is zero here).
                await Task.Delay(5);
                await history.GetMessagesAsync(chat);
                await Until(() => Settled(chat) > settled && history.Queued == 0, "the open's read");
                opens[chat] = opens.GetValueOrDefault(chat) + 1;
            }
            async Task<string[]> HeldIdsAsync(string chat) => [.. (await HeldAsync(history, chat)).Messages.Select(m => m.Id)];

            foreach (var chat in new[] { instagram, voice, plain })
            {
                await OpenAsync(chat);
                var newest = chat[^1] + "4";
                var client = await HeldAsync(history, chat);
                Check(client.Messages.Count == 4, "the conversation filled");
                using var feed = events.Subscribe();
                service.Remove(chat, newest);
                await OpenAsync(chat);
                await OpenAsync(chat);
                Check((await HeldIdsAsync(chat)).Contains(newest), "two reads at one moment took a message that may have only just come: " + chat);
                // The service answers with it after all, so the reads without it were old.
                service.Add(chat, newest);
                clock.Now += TimeSpan.FromMinutes(6);
                await OpenAsync(chat);
                service.Remove(chat, newest);
                await OpenAsync(chat);
                Check((await HeldIdsAsync(chat)).Contains(newest), "a read that had the message did not start the wait over: " + chat);
                clock.Now += TimeSpan.FromMinutes(6);
                await OpenAsync(chat);
                if (chat == plain)
                {
                    Check((await HeldIdsAsync(chat)).Contains(newest), "a message was taken as gone though its service announces that and did not");
                    continue;
                }
                var after = await HeldAsync(history, chat, client.Revision);
                Check(!after.Reset && after.Removed.SequenceEqual([newest]) && !(await HeldIdsAsync(chat)).Contains(newest), "a newest message taken back stayed after a second read: " + chat);
                await UntilRealtimeAsync(feed, change => change is { Kind: RealtimeKind.MessageDeleted } && change.ChatId == chat && change.Ids!.SequenceEqual([newest]), "its deletion said to every client");
                Check((await history.GetChatAsync(chat)).Preview?.Id == chat[^1] + "3", "the list row says the message before it");
                // What comes next joins, and the conversation reads on as before.
                service.Add(chat, "next");
                await OpenAsync(chat);
                Check((await HeldIdsAsync(chat)).SequenceEqual([chat[^1] + "1", chat[^1] + "2", chat[^1] + "3", "next"]), "the next message after it");
                // Listed again after all, it is held again.
                service.Remove(chat, "next");
                service.Add(chat, newest, "next");
                await OpenAsync(chat);
                Check((await HeldIdsAsync(chat)).Contains(newest), "a message taken as gone stayed out though the service lists it: " + chat);
            }
            foreach (var (chat, asked) in opens) Check(service.ReadsOf(chat) == asked, $"a read nobody asked for: {chat} {service.ReadsOf(chat)} for {asked} opens");
            Console.WriteLine("PASS A newest message taken back where the service says nothing goes once two reads apart both lack it, with no read made for it");

            // One no page was ever read with: it came as an event and went before the conversation was read again. The
            // open's own retries, which stop once nothing is left to reach, settle it.
            await OpenAsync(late);
            service.Add(late, "brief");
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, late, ["brief"], true));
            await Until(async () => (await HeldIdsAsync(late)).Contains("brief"), "the event's message in the copy");
            service.Remove(late, "brief");
            var reads = Settled(late);
            await Task.Delay(5);
            await history.GetMessagesAsync(late);
            await Until(() => Settled(late) > reads, "the first read without it");
            Check((await HeldIdsAsync(late)).Contains("brief"), "one read took the event's message");
            clock.Now += TimeSpan.FromMinutes(6);
            await Until(async () => !(await HeldIdsAsync(late)).Contains("brief"), "the event's message gone after a second read");
            await Until(async () => history.Queued == 0 && await history.ReadHeldAsync(late, new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), 50) is { Complete: true },
                "the conversation whole again, with no retry left");
            Console.WriteLine("PASS A message that came as an event and was taken back before any page showed it goes the same way, and the conversation is whole again");
        }
        finally { try { Directory.Delete(folder, recursive: true); } catch (Exception) { } }
    }

    // A check reads only when the list moved, so it never stands in for a read that is due whatever the list says: the
    // two become the read, in the check's place. A read put off until later keeps its own time, and the check goes on
    // beside it.
    private static async Task WorkQueueCheckAsync()
    {
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var owed in new[] { HistoryWork.Refresh, HistoryWork.CatchUp, HistoryWork.Initial, HistoryWork.Mirror })
            foreach (var checkFirst in new[] { true, false })
            {
                var queue = new HistoryWorkQueue();
                queue.Add("ahead", HistoryWork.CatchUp);
                queue.Add("chat", checkFirst ? HistoryWork.Check : owed);
                queue.Add("chat", checkFirst ? owed : HistoryWork.Check);
                Check(await queue.TakeAsync(patience.Token) is { ChatId: "chat", Work: HistoryWork.Refresh } && queue.Count == 1, $"a check took the place of a read that was due: {owed}");
            }
        var arrival = new HistoryWorkQueue();
        arrival.Add("chat", HistoryWork.Check);
        arrival.Add("chat", HistoryWork.Arrival);
        Check(await arrival.TakeAsync(patience.Token) is { Work: HistoryWork.Arrival } && arrival.Count == 0, "a check put off an arrival");
        var opened = new HistoryWorkQueue();
        opened.Add("chat", HistoryWork.Check);
        opened.Add("chat", HistoryWork.Open);
        Check(await opened.TakeAsync(patience.Token) is { Work: HistoryWork.Open } && opened.Count == 0, "an open left a check behind it");
        // Put off as a retry, or with no try made because the budget did not allow the read.
        foreach (var (checkFirst, tries) in new[] { (true, 3), (false, 3), (true, 0), (false, 0) })
        {
            var later = new HistoryWorkQueue();
            if (checkFirst) later.Add("chat", HistoryWork.Check);
            later.Later("chat", HistoryWork.CatchUp, TimeSpan.FromMinutes(8), tries);
            if (!checkFirst) later.Add("chat", HistoryWork.Check);
            Check(await later.TakeAsync(patience.Token) is { Work: HistoryWork.Check } && later.Count == 1, "a check brought a read put off until later forward, or took its place");
            // The check read the conversation after all, so the read put off has what it was for.
            later.RetirePutOff("chat");
            Check(later.Count == 0, "a read put off stayed after the conversation was read");
        }
        // Come due while the check still waits, the read is made in its place, and once.
        var due = new HistoryWorkQueue();
        due.Later("chat", HistoryWork.CatchUp, TimeSpan.FromMilliseconds(50), tries: 1);
        due.Add("chat", HistoryWork.Check);
        await Task.Delay(TimeSpan.FromMilliseconds(200));
        Check(await due.TakeAsync(patience.Token) is { Work: HistoryWork.Refresh, Tries: 1 } && due.Count == 0, "a check and a read both due were not one read");
        Console.WriteLine("PASS The history's queue never lets a check stand in for a read that is due, nor bring one put off until later forward");
    }
}
