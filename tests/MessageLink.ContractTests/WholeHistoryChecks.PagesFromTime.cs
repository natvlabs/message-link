using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using MessageLink.Server;
using MessageLink.Storage;

// A service that knows where a conversation starts only by being brought nothing (Messenger): what the copy does when
// that turns out wrong, and that finding out never costs the service a read nor the copy a message.
internal static partial class WholeHistoryChecks
{
    private const string Timed = "messenger:t";

    /// <summary>An older message turning up reopens a conversation called whole, for a later scroll to read on from there.
    /// Nothing held goes, nothing is read for it, and a service that says where a conversation starts is believed.</summary>
    public static async Task ReopenedByAnOlderMessageAsync()
    {
        await WithTimedAsync(async (service, history, events) =>
        {
            string? asked = null;
            var thread = TimedThread(12);
            var known = 8;
            service.Answer = (chat, before) =>
            {
                if (chat != Timed) return null;
                asked = before;
                return PageOf(thread[known..], before, more: false);
            };
            var first = await history.SyncAsync(new(Timed));
            Check(first.Complete && Ids(first.Messages) == "t9 t10 t11 t12", "the conversation is called whole at the fourth newest");
            Check((await history.SyncAsync(new(A))) is { Complete: true, Messages.Count: 3 }, "a plain conversation held whole");
            var reads = service.PageReads;

            using var feed = events.Subscribe();
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, Timed, ["t5"], false, IsHistory: true));
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, Timed, ["t12"], false));
            await UntilAsync(async () => !(await HeldAsync(history, Timed)).Complete, "an older message turned up, and the conversation is still called whole");
            var held = await history.SyncAsync(new(Timed, first.Revision, HeldOnly: true));
            Check(held is { Reset: false, Complete: false, Messages.Count: 0, Removed.Count: 0 }, "a copy already up to date is told that there is more before it, and nothing else");
            Check(Ids((await HeldAsync(history, Timed)).Messages) == "t9 t10 t11 t12", "the messages held stay, and one below a gap isn't shown as next to them");
            Check(service.PageReads == reads, "reopening read the service");

            // The next scroll goes on from the oldest held, its own moment included, and finds the start.
            known = 0;
            var older = await history.OlderAsync(new(Timed, thread[8].Timestamp, thread[8].SortKey, thread[8].Id));
            Check(asked == Millis(thread[8], 1) && Ids(older.Messages) == "t1 t2 t3 t4 t5 t6 t7 t8" && older.Complete && service.PageReads == reads + 1,
                "one read brought the rest");

            // The same from a service that says where its conversations start: what lies before is not looked for.
            service.Put(Message(A, "a0", 0));
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, ["a0"], false, IsHistory: true));
            service.Add(A, "a4");
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, ["a4"], false));
            await UntilAsync(async () => (await HeldAsync(history, A)).Messages.Count == 4, "the later event is written");
            Check((await HeldAsync(history, A)).Complete, "a plain service's conversation was reopened");
        });
        Console.WriteLine("PASS An older Messenger message reopens a conversation called whole, keeps everything held and reads nothing until someone scrolls there");
    }

    /// <summary>A conversation the version before this one saved as whole reopens as one of this version does.</summary>
    public static async Task ReopenedFromSavedStateAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-history-" + Guid.NewGuid().ToString("N"));
        var protector = new AesProtector();
        var thread = TimedThread(12);
        try
        {
            // As it wrote it, letter for letter, but for the positions, which are of these messages.
            string At(ChatMessage message) => $$"""{"Ticks":{{message.Timestamp.UtcTicks}},"SortKey":"{{message.SortKey}}","Id":"{{message.Id}}"}""";
            var saved = $$"""{"Filled":true,"Complete":true,"Cursor":null,"Floor":{{At(thread[8])}},"Newest":{{At(thread[11])}},"Verified":{{At(thread[11])}}}""";
            using (var db = new HistoryDatabase(Path.Combine(folder, "history.db"), protector))
            {
                await db.OpenAsync();
                await db.WriteAsync(new(Timed, [.. thread[8..].Select(message => new HistoryPut(message.Id, message.Timestamp.ToUnixTimeMilliseconds(), HistoryParts.Bytes(message)))], [],
                    Encoding.UTF8.GetBytes(saved)));
            }
            await WithTimedAsync(async (service, history, events) =>
            {
                service.Answer = (_, before) => PageOf(thread, before, more: false);
                Check(await HeldAsync(history, Timed) is { Complete: true, Messages.Count: 4 }, "the saved state is read");
                service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, Timed, ["t5"], false, IsHistory: true));
                await UntilAsync(async () => !(await HeldAsync(history, Timed)).Complete, "a conversation the last version called whole stayed so");
            }, folder, protector);
            // Kept across a restart.
            await WithTimedAsync(async (service, history, _) =>
            {
                service.Answer = (_, before) => PageOf(thread, before, more: false);
                Check(await HeldAsync(history, Timed) is { Complete: false, Messages.Count: 4 }, "the reopened state is kept");
                Check((await history.OlderAsync(new(Timed, thread[8].Timestamp, thread[8].SortKey, thread[8].Id))) is { Complete: true, Messages.Count: 8 }, "and read on from");
            }, folder, protector);
        }
        finally { Discard(folder); }
        Console.WriteLine("PASS A Messenger conversation the last version saved as whole reopens too, and stays open across a restart");
    }

    /// <summary>The helper starts again holding little, and its newest page stops short of what is held: what is held
    /// stays, whatever the page says of its end.</summary>
    public static async Task ShortNewestPageAsync()
    {
        await WithTimedAsync(async (service, history, events) =>
        {
            var thread = TimedThread(12);
            var page = thread[..9];
            service.Answer = (chat, before) => chat == Timed ? PageOf(page, before, more: false) : null;
            var first = await history.SyncAsync(new(Timed));
            await history.SyncAsync(new(A));
            Check(Ids(first.Messages) == "t1 t2 t3 t4 t5 t6 t7 t8 t9", "held whole");
            // The last two of twelve, and nothing before them: one is missing between.
            page = thread[10..];
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, Timed, null, false));
            await UntilAsync(async () => (await HeldAsync(history, Timed)).Messages.Count >= 11 || (await HeldAsync(history, Timed)).Messages.Count < 9, "the newest page is taken");
            var synced = await history.SyncAsync(new(Timed, first.Revision, HeldOnly: true));
            Check(!synced.Reset && Ids(synced.Messages) == "t11 t12" && Ids((await HeldAsync(history, Timed)).Messages) == "t1 t2 t3 t4 t5 t6 t7 t8 t9 t11 t12",
                "a short newest page replaced what was held: " + Ids((await HeldAsync(history, Timed)).Messages));
            // The same page again would say the same: it is read again neither by itself, though a read that wasn't taken is
            // (after 200 and 400 ms here), nor for a device that opens the conversation.
            var reads = service.ReadsOf(Timed);
            await history.SyncAsync(new(Timed, synced.Revision));
            await Task.Delay(1000);
            Check(service.ReadsOf(Timed) == reads, $"a short newest page was read {service.ReadsOf(Timed) - reads} times more");
            // Once it says that it has more before that page, the page before is read too, and the two meet what is held.
            service.Answer = (chat, before) => chat == Timed ? PageOf(before is null ? page : thread[7..], before, more: true) : null;
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, Timed, null, false));
            await UntilAsync(async () => (await HeldAsync(history, Timed)).Messages.Count == 12, "the missing message is taken once a page has it");
            Check(service.ReadsOf(Timed) == reads + 2, $"finding where they meet took {service.ReadsOf(Timed) - reads} pages");

            // A service that says where its conversations start has started this one over.
            service.Answer = (chat, before) => chat == A ? PageOf([Message(A, "b1", 900), Message(A, "b2", 901)], before, more: false) : null;
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, A, null, false));
            await UntilAsync(async () => Ids((await HeldAsync(history, A)).Messages) == "b1 b2", "a plain service's conversation starts over");
        });
        Console.WriteLine("PASS A short newest Messenger page joins what is held instead of replacing it, and reads back to what is held once it can");
    }

    /// <summary>What a scroll costs the service: a page read each time, one that failed included, and never a second look
    /// from the newest page. What came before a failure is answered.</summary>
    public static async Task FailedOlderPageAsync()
    {
        await WithTimedAsync(async (service, history, events) =>
        {
            var thread = TimedThread(12);
            var failing = false;
            service.Answer = (chat, before) => chat != Timed ? null
                : before is null ? PageOf(thread[8..], null, more: true)
                : failing ? throw new HelperErrorException("history_failed", HelperOutcome.Refused)
                : PageOf(thread[6..], before, more: true);
            await history.SyncAsync(new(Timed));
            var reads = service.PageReads;
            Task<HistoryOlderResult> Older(ChatMessage before) => history.OlderAsync(new(Timed, before.Timestamp, before.SortKey, before.Id));

            failing = true;
            for (var scroll = 1; scroll <= 3; scroll++)
            {
                await ThrowsAsync<HelperErrorException>(() => Older(thread[8]), "a failed page is said to have failed");
                Check(service.PageReads == reads + scroll, $"scroll {scroll} that failed took {service.PageReads - reads} reads");
            }
            Check(await HeldAsync(history, Timed) is { Complete: false, Messages.Count: 4 }, "a failure changed what is held");

            // The first page of the answer is read and the next one fails: what came is answered, with more before it.
            service.Answer = (chat, before) => chat != Timed ? null
                : before == Millis(thread[8]) ? PageOf(thread[6..], before, more: true)
                : throw new HelperErrorException("history_failed", HelperOutcome.Refused);
            reads = service.PageReads;
            var older = await Older(thread[8]);
            Check(Ids(older.Messages) == "t7 t8" && older is { More: true, Complete: false } && service.PageReads == reads + 2, "what came before the failure is answered");

            // Pages of one message each, as where most rows have nothing to draw: a scroll takes no more of them than it takes
            // full ones.
            service.Answer = (chat, before) => chat != Timed ? null
                : PageOf([.. thread.Where(message => message.Timestamp.ToUnixTimeMilliseconds() < long.Parse(before!, CultureInfo.InvariantCulture)).TakeLast(1)], null, more: true);
            reads = service.PageReads;
            older = await Older(thread[6]);
            Check(Ids(older.Messages) == "t5 t6" && older is { More: true, Complete: false } && service.PageReads == reads + 2, $"a scroll through short pages took {service.PageReads - reads} reads");
        });
        Console.WriteLine("PASS A Messenger page that fails costs one read a scroll, short ones no more than full ones, and what came is shown");
    }

    /// <summary>A copy on a device, whole when it was read and saved, goes on to the older messages the server learns of, held
    /// or read back from this device after a restart.</summary>
    public static async Task ReopenedOnADeviceAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-history-" + Guid.NewGuid().ToString("N"));
        var service = new Service();
        var thread = TimedThread(12);
        service.Thread(Timed, thread);
        var known = 8;
        service.Answer = (_, before) => PageOf(thread[known..], before, more: false);
        try
        {
            using var rig = new CopyRig(folder, service);
            await rig.Opened;
            var rows = new MemoryRows();
            var (held, open, _) = rig.Client(new MemoryRows());
            var (closing, closed, _) = rig.Client(rows);
            foreach (var (client, proxy) in new[] { (held, open), (closing, closed) })
            {
                await SubscribedAsync(client);
                await proxy.GetMessagesAsync(Timed);
                Check(proxy.Copies.Copy(Timed) is { MoreOlder: false, Messages.Count: 4 }, "the conversation is whole on the device");
            }
            closing.Dispose();
            await closed.Copies.FlushAsync();

            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, Timed, ["t5"], false, IsHistory: true));
            await UntilAsync(async () => !(await HeldAsync(rig.History, Timed)).Complete, "the server reopens it");
            var (reopening, later, _) = rig.Client(rows);
            await SubscribedAsync(reopening);
            foreach (var proxy in new[] { open, later })
            {
                await UntilAsync(async () => (await proxy.GetMessagesAsync(Timed)).HasMore, "the device still says the conversation starts there");
                Check(proxy.Copies.Copy(Timed) is { MoreOlder: true, Messages.Count: 4 }, "it holds what it held, with more before it");
            }
            // One scrolls there. The other, which has not, reads on from its own oldest too, from the server's copy.
            known = 0;
            var reads = service.ReadsOf(Timed);
            foreach (var proxy in new[] { open, later })
            {
                await proxy.Copies.OlderAsync(Timed);
                Check(proxy.Copies.Copy(Timed) is { MoreOlder: false } copy && Ids(copy.Messages) == Ids(thread), "a scroll there reads the rest");
            }
            Check(service.ReadsOf(Timed) == reads + 1, "both devices' scrolls cost the service one read");
        }
        finally { Discard(folder); }
        Console.WriteLine("PASS A device whose Messenger conversation looked whole goes on to the older messages once the server knows of them, after a restart too");
    }

    // ---- A Messenger-like service ----

    private static ChatMessage[] TimedThread(int count) => [.. Enumerable.Range(1, count).Select(n => Message(Timed, "t" + n.ToString(CultureInfo.InvariantCulture), n))];

    private static string Millis(ChatMessage message, long after = 0) => (message.Timestamp.ToUnixTimeMilliseconds() + after).ToString(CultureInfo.InvariantCulture);

    // The page of what the helper holds before a time, its cursor the oldest's time whether or not there is more.
    private static Page<ChatMessage> PageOf(ChatMessage[] held, string? before, bool more)
    {
        var page = held.Where(message => before is null || message.Timestamp.ToUnixTimeMilliseconds() < long.Parse(before, CultureInfo.InvariantCulture)).ToArray();
        return new(page, more, page.Length > 0 ? Millis(page[0]) : null, null);
    }

    private static string Ids(IEnumerable<ChatMessage> messages) => string.Join(' ', messages.Select(message => message.Id));

    private static async Task WithTimedAsync(Func<Service, ConversationHistory, EventLog, Task> check, string? folder = null, IStateProtector? protector = null)
    {
        var own = folder is null;
        folder ??= Path.Combine(Path.GetTempPath(), "messagelink-history-" + Guid.NewGuid().ToString("N"));
        var service = new Service();
        service.Thread(A, 3);
        service.Thread(Timed, TimedThread(12));
        try
        {
            using var history = Make(folder, protector ?? new AesProtector(), service, [], refuse: null);
            history.Start();
            await history.Opened;
            using var events = new EventLog(history.Over(service));
            history.Attach(events);
            events.Start();
            await check(service, history, events);
        }
        finally { if (own) Discard(folder); }
    }

    private static void Discard(string folder)
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(folder, recursive: true); } catch (IOException) { }
    }

    private static async Task UntilAsync(Func<Task<bool>> done, string what)
    {
        for (var deadline = Environment.TickCount64 + (long)Patience.TotalMilliseconds; !await done(); await Task.Delay(20))
            if (Environment.TickCount64 > deadline) throw new Exception("Never happened: " + what);
    }

    private static async Task ThrowsAsync<T>(Func<Task> act, string what) where T : Exception
    {
        try { await act(); }
        catch (T) { return; }
        throw new Exception("No " + typeof(T).Name + ": " + what);
    }
}
