using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using MessageLink.Protocol;

// How far a read reaches and what it ends, asked the same way of every path that reads: the open conversation, a merged
// one, /read, Send read receipt, a notification's Mark read and the menu. Each runs over the gate and a counting service,
// so what a path asks and sends is held to a number here. Invented people; nothing reaches a service.
internal static class ReadReachChecks
{
    private static readonly DateTimeOffset At = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
    private static readonly string Voice = "gvoice:" + new string('b', 64) + ":";

    public static async Task RunAsync()
    {
        using var ui = new UiThread();
        await ui.InvokeAsync(async () =>
        {
            await RequestsAsync();
            await LateRowPlainAsync();
            await LateRowExplicitAsync();
            await ArrivalInSettleAsync();
            await SeenEndsMarksAsync();
            await DroppedMarkedMemberAsync();
            await SpamMemberAsync();
            await MarkMadeMeanwhileAsync();
            await ReceiptAsync();
            await ExplicitMergeAsync();
        });
    }

    // ---- What each path asks a service and sends it ----

    private static async Task RequestsAsync()
    {
        var google = Chat("google-direct:pat", "Google Messages", 30, unread: 1);
        var messenger = Chat("messenger:pat", "Messenger", 20, unread: 1);
        var instagram = Chat("instagram:pat", "Instagram", 10, unread: 1);
        var spam = messenger with { IsSpam = true };

        foreach (var hidden in new[] { false, true })
        {
            var where = hidden ? "private" : "told";
            await Counts($"open, Google, {where}", 0, hidden ? 0 : 1, [google], hidden, f => f.OpenAndReadAsync(google));
            await Counts($"open, Messenger, {where}", hidden ? 0 : 1, hidden ? 0 : 1, [messenger], hidden, f => f.OpenAndReadAsync(messenger));
            await Counts($"open, merged, three members, {where}", hidden ? 0 : 3, hidden ? 0 : 3, [google, messenger, instagram], hidden, f => f.MergeAndReadAsync());
            await Counts($"open, merged, one of them spam and shown, {where}", hidden ? 0 : 2, hidden ? 0 : 2, [google, messenger, instagram], hidden,
                f => f.MergeAndReadAsync(() => f.Include(spam)));
            await Counts($"open, merged, one of them spam and off the page, {where}", hidden ? 0 : 2, hidden ? 0 : 2, [google, messenger, instagram], hidden, f =>
            {
                f.Rows.Histories[messenger.Id] = [];
                return f.MergeAndReadAsync(() => f.Include(spam));
            });
        }
        await Counts("open, Messenger, looked at three times", 1, 1, [messenger], false, async f =>
        {
            await f.OpenAndReadAsync(messenger);
            await f.Read.ScheduleAsync();
            await f.Read.ScheduleAsync();
        });
        // Hermes is told nothing: its marker is this server's own, so private reading, which names four services, holds nothing back.
        var hermes = Chat("hermes:pat", "Hermes", 5, unread: 1);
        foreach (var hidden in new[] { false, true })
        {
            await Counts("open, Hermes, looked at three times", 1, 1, [hermes], hidden, async f =>
            {
                await f.OpenAndReadAsync(hermes);
                await f.Read.ScheduleAsync();
                await f.Read.ScheduleAsync();
                Check(f.Marks.Through(hermes.Id) is null, "a Hermes read is kept by its server");
            });
            await Counts("open, Hermes, nothing unread", 0, 0, [hermes with { UnreadCount = 0 }], hidden, f => f.OpenAndReadAsync(hermes));
        }
        await Counts("open, merged, looked at three times", 3, 3, [google, messenger, instagram], false, async f =>
        {
            await f.MergeAndReadAsync();
            await f.Read.ScheduleAsync();
            await f.Read.ScheduleAsync();
        });

        // The row catches up with the message shown between the looks, still unread to its service.
        await Counts("open, Messenger, its row late, looked at three times", 1, 1, [Behind(messenger)], false, async f =>
        {
            f.Rows.Histories[messenger.Id] = [messenger.Preview!];
            await f.OpenAndReadAsync(Behind(messenger));
            f.Include(messenger);
            await f.Read.ScheduleAsync();
            await f.Read.ScheduleAsync();
        });
        await Counts("open, merged, a row late, looked at three times", 2, 2, [google, Behind(messenger)], false, async f =>
        {
            f.Rows.Histories[messenger.Id] = [messenger.Preview!];
            await f.MergeAndReadAsync();
            f.Include(messenger);
            await f.Read.ScheduleAsync();
            await f.Read.ScheduleAsync();
        });
        await Counts("open, merged, one off the page and only marked unread", 1, 1, [google, messenger with { UnreadCount = 0, IsMarkedUnread = true }], false, f =>
        {
            f.Rows.Histories[messenger.Id] = [];
            return f.MergeAndReadAsync();
        });
        // Its copy counts one, which could be a message as well as the mark, so it is told as an unread one is, unless its service can say as the merge opens.
        var marked = messenger with { UnreadCount = 0, IsMarkedUnread = true };
        foreach (var (answers, looks) in new[] { (false, 1), (false, 3), (true, 1), (true, 3) })
            await Counts($"open, merged, one off the page, only marked unread and dropped from the list, {(answers ? "its service answering, " : "")}looked at {looks} times",
                answers ? 1 : 2, answers ? 1 : 2, [google, marked], false, async f =>
            {
                f.Rows.Histories[messenger.Id] = [];
                await f.MergeAsync();
                await f.DropAsync(messenger.Id, answers ? marked : null);
                await f.OpenMergedAsync();
                for (var i = 0; i < looks; i++) await f.Read.ScheduleAsync();
            });
        await Counts("open, merged, a spam one off the page, marked unread and dropped from the list", 1, 1, [google, messenger with { IsMarkedUnread = true }], false, async f =>
        {
            f.Rows.Histories[messenger.Id] = [];
            await f.MergeAsync(() => f.Include(spam with { IsMarkedUnread = true }));
            await f.DropAsync(messenger.Id);
            await f.OpenMergedAsync();
            await f.Read.ScheduleAsync();
        });
        await Counts("open, merged, one unread and dropped from the list, looked at three times", 2, 2, [google, messenger], false, async f =>
        {
            await f.MergeAsync();
            f.Rows.Chats = [google];
            f.Rows.Unlisted = [messenger];
            await f.List.RefreshCommand.ExecuteAsync(null);
            await f.OpenMergedAsync();
            await f.Read.ScheduleAsync();
            await f.Read.ScheduleAsync();
            await f.Read.ScheduleAsync();
        });

        var text = Chat("google-direct:sam", "Google Messages", 5);
        var call = Chat(Voice + "c.sam", "Google Voice", 60, unread: 1) with { IsCallHistory = true };
        await Counts("a call read past", 1, 1, [text, call], false, f => f.MergeAsync());
        await Counts("a spam call read past", 0, 0, [text, call], false, f => f.MergeAsync(() => f.Include(call with { IsSpam = true }), listed: false));

        await Counts("/read, one conversation", 1, 1, [messenger], true, async f =>
            Check(await f.Explicit.MarkAsync(Target(messenger.Id, messenger), _ => null) == ReadOutcome.Complete));
        await Counts("/read, merged, one of them spam", 3, 3, [google, messenger, instagram], true, async f =>
        {
            var id = await f.MergeAsync(() => f.Include(spam));
            Check(await f.Explicit.MarkAsync(Target(id, [.. f.Merges.Members(id)]), _ => null) == ReadOutcome.Complete);
        });
        // The console names the members it marks: neither spam nor Instagram.
        await Counts("/read all", 1, 1, [google, messenger, instagram], true, async f =>
        {
            var id = await f.MergeAsync(() => f.Include(spam));
            var members = f.Merges.Members(id).Where(m => !m.IsSpam && m.Network != ConsoleReadAll.LeftOut).ToArray();
            Check(await f.Explicit.MarkAllAsync([Target(id, members)], _ => null) is { Complete: 1 });
        });

        await Counts("Send read receipt, one conversation", 1, 1, [messenger], true, async f =>
        {
            await f.OpenAndReadAsync(messenger);
            Check(await f.SendReceiptAsync(messenger.Id) == ReadOutcome.Complete);
        });
        await Counts("Send read receipt, merged, three offered", 3, 3, [google, messenger, instagram], true, async f =>
        {
            var id = await f.MergeAndReadAsync();
            Check(await f.SendReceiptAsync(id) == ReadOutcome.Complete);
        });
        await Counts("Send read receipt, a newer message waiting", 0, 0, [messenger], true, async f =>
        {
            await f.OpenAndReadAsync(messenger);
            f.Include(Next(messenger));
            await f.SendReceiptAsync(messenger.Id);
        });

        await Counts("a notification's Mark read, merged", 1, 1, [google, messenger], true, async f =>
        {
            await f.MergeAsync();
            await f.MarkReadFromNotificationAsync(messenger);
        });
        await Counts("the menu's Mark as unread and Mark as read, merged", 0, 0, [google, messenger], false, async f =>
        {
            var id = await f.MergeAsync();
            var tokens = new FakeTokens(Profile);
            var preferences = new ConversationPreferences(new Preferences(), new Snoozes(), f.Merges, f.List.Inbox, tokens, _ => { });
            Check((await preferences.SetAsync(f.Merges.Summary(id), ChatSetting.MarkedUnread, true)).Outcome == ConsoleActionOutcome.Done);
            Check((await preferences.SetAsync(f.Merges.Summary(id), ChatSetting.MarkedUnread, false)).Outcome == ConsoleActionOutcome.Done);
        });
        Console.WriteLine("PASS Every path that reads asks and tells a service no more than its number, and a spam member of a merged conversation nothing");
    }

    private static async Task Counts(string path, int asks, int markers, ChatSummary[] rows, bool hidden, Func<Fixture, Task> act)
    {
        await using var f = await Fixture.CreateAsync(rows, hidden);
        await act(f);
        if (f.Service.Asks.Count != asks || f.Service.Marks.Count != markers)
            throw new Exception($"{path}: asked {f.Service.Asks.Count} and told {f.Service.Marks.Count}, not {asks} and {markers}");
    }

    // ---- A row that catches up with the message on screen ----

    private static async Task LateRowPlainAsync()
    {
        foreach (var (id, network) in new[] { ("google-direct:sal", "Google Messages"), ("messenger:sal", "Messenger") })
            foreach (var hidden in new[] { false, true })
                foreach (var during in new[] { false, true })
                {
                    var shown = Chat(id, network, 5, unread: 1);
                    var behind = Behind(shown);
                    await using var f = await Fixture.CreateAsync([behind], hidden);
                    f.Rows.Histories[id] = [behind.Preview!, shown.Preview!];
                    await f.OpenAsync(behind);
                    if (during) f.InSettle = () => f.Include(shown);
                    await f.Read.ScheduleAsync();
                    if (!during) f.Include(shown);
                    var what = $"{network} {(hidden ? "private" : "told")} {(during ? "during" : "after")} the settle";
                    Check(f.List.Inbox.UnreadChatCount == 0, what);
                    Check(f.Marks.Through(id) == (hidden ? shown.LastActivity : null), what);
                    await f.Read.ScheduleAsync();
                    Check(f.Service.Marks.Count == (hidden ? 0 : 1) && f.List.Inbox.UnreadChatCount == 0, what);
                    f.Include(Next(shown));
                    Check(f.List.Inbox.UnreadChatCount == 1, what);
                }
        // A conversation opened from outside the list has no row at all until later.
        var outside = Chat("messenger:outside", "Messenger", 5, unread: 1);
        await using (var f = await Fixture.CreateAsync([], hidden: true))
        {
            f.Rows.Histories[outside.Id] = [outside.Preview!];
            f.Rows.Unlisted = [outside];
            await f.OpenAsync(outside);
            await f.Read.ScheduleAsync();
            f.Include(outside);
            Check(f.List.Inbox.UnreadChatCount == 0 && f.Marks.Through(outside.Id) == outside.LastActivity);
        }
        Console.WriteLine("PASS An open conversation stays read when its row catches up with the message shown, is told once, and a later message is unread");
    }

    private static async Task LateRowExplicitAsync()
    {
        var shown = Chat("messenger:sal", "Messenger", 5, unread: 1);
        var behind = Behind(shown);
        await using var f = await Fixture.CreateAsync([behind], hidden: false);
        Check(await f.Explicit.MarkAsync(Target(behind.Id, behind), _ => shown.Preview) == ReadOutcome.Complete);
        Check(f.Service.Marks.SequenceEqual([(shown.Id, shown.Preview!.Id)]));
        f.Include(shown);
        Check(f.List.Inbox.UnreadChatCount == 0);
        f.Include(Next(shown));
        Check(f.List.Inbox.UnreadChatCount == 1);
        Console.WriteLine("PASS Marked read through a message the row has yet to name, the conversation stays read when the row does");
    }

    // The other way round: the row names a message nobody has seen.
    private static async Task ArrivalInSettleAsync()
    {
        var google = Chat("google-direct:pat", "Google Messages", 30);
        var messenger = Chat("messenger:pat", "Messenger", 20, unread: 1);
        await using var f = await Fixture.CreateAsync([google, messenger], hidden: true);
        await f.MergeAsync();
        var newer = Next(messenger);
        f.InSettle = () => f.Include(newer);
        await f.OpenMergedAsync();
        await f.Read.ScheduleAsync();
        Check(f.List.Inbox.UnreadChats.SingleOrDefault()?.Id == f.DisplayId, "the arrival is unread");
        Check(!ShownUnread.Covers(newer.LastActivity, f.Marks.Through(messenger.Id)), "no mark covers it");
        Console.WriteLine("PASS A message that reaches only the list while a merged read settles stays unread");
    }

    // ---- What seeing a merged conversation ends ----

    private static async Task SeenEndsMarksAsync()
    {
        var until = DateTimeOffset.UtcNow.AddHours(3);
        var google = Chat("google-direct:pat", "Google Messages", 5);
        var marked = Chat("messenger:pat", "Messenger", 40) with { IsMarkedUnread = true, SnoozedUntil = until };
        foreach (var dropped in new[] { false, true })
        {
            await using var f = await Fixture.CreateAsync([google, marked], hidden: false);
            f.Rows.Histories[marked.Id] = [];
            await f.MergeAsync();
            // Asked for by name as the merge opens, it is marked and has nothing unread.
            if (dropped) await f.DropAsync(marked.Id, answer: marked);
            await f.Merges.SetAsync(f.DisplayId, g => g with { SnoozedUntil = until });
            Check(f.List.Inbox.UnreadChats.Single().IsMarkedUnread, "bold before");
            await f.OpenMergedAsync();
            await f.Read.ScheduleAsync();
            var what = dropped ? "dropped from the list" : "listed";
            Check(f.List.Inbox.UnreadChatCount == 0 && f.Merges.Source(marked.Id) is { IsMarkedUnread: false, SnoozedUntil: null }, what);
            Check(f.Merges.Find(f.DisplayId) is { MarkedUnread: false, SnoozedUntil: null }, what);
            Check(f.Unmarked.Contains(marked.Id) && f.Unsnoozed.Contains(marked.Id) && f.Unsnoozed.Contains(f.DisplayId), what);
            Check(f.Service.Marks.All(m => m.Chat == google.Id) && f.Service.Asks.All(id => id == google.Id), what);
            // Ended once: another look writes nothing again.
            var ended = f.Unmarked.Count + f.Unsnoozed.Count;
            await f.Read.ScheduleAsync();
            Check(f.Unmarked.Count + f.Unsnoozed.Count == ended, what);
        }
        // Nothing on the page is nothing seen.
        await using (var f = await Fixture.CreateAsync([google, marked], hidden: false))
        {
            f.Rows.Histories.Clear();
            await f.MergeAsync();
            await f.OpenMergedAsync();
            await f.Read.ScheduleAsync();
            Check(f.List.Inbox.UnreadChats.Single().IsMarkedUnread && f.Unmarked.Count == 0);
        }
        // Whatever the services say: a refused member stays unread by its count, and only that.
        var unread = Chat("instagram:pat", "Instagram", 10, unread: 2) with { IsMarkedUnread = true };
        await using (var f = await Fixture.CreateAsync([google, unread], hidden: false))
        {
            f.Service.Unavailable.Add(unread.Id);
            f.Service.Unavailable.Add(google.Id);
            await f.MergeAsync();
            await f.Merges.SetAsync(f.DisplayId, g => g with { MarkedUnread = true });
            await f.OpenMergedAsync();
            await f.Read.ScheduleAsync();
            Check(f.List.Inbox.UnreadChats.Single() is { UnreadCount: 2, IsMarkedUnread: false } && f.Service.Marks.Count == 0);
        }
        Console.WriteLine("PASS Opening a merged conversation ends its own and every member's Mark unread and reminder, once, on the page or not");
    }

    // A member the list no longer holds, marked unread with one message unread: its copy looks the same as one only marked, so it is never taken for read
    // without its service saying so, or the read being kept here.
    private static async Task DroppedMarkedMemberAsync()
    {
        var google = Chat("google-direct:pat", "Google Messages", 5);
        var marked = Chat("messenger:pat", "Messenger", 40, unread: 1) with { IsMarkedUnread = true };
        foreach (var (hidden, refused) in new[] { (false, false), (false, true), (true, false) })
        {
            await using var f = await Fixture.CreateAsync([google, marked], hidden);
            f.Rows.Histories[marked.Id] = [];
            if (refused) f.Service.Unavailable.Add(marked.Id);
            await f.MergeAsync();
            await f.DropAsync(marked.Id);
            await f.OpenMergedAsync();
            // Its service cannot be asked for it by name, before the read or after, so only what the read itself did is shown.
            await f.Read.ScheduleAsync();
            var what = hidden ? "private" : refused ? "refused" : "told";
            Check(f.Service.Marks.Where(m => m.Chat == marked.Id).SequenceEqual(hidden || refused ? [] : [(marked.Id, marked.Preview!.Id)]), what);
            Check(f.Marks.Through(marked.Id) == (hidden ? marked.LastActivity : null), what);
            Check(f.Unmarked.SequenceEqual([marked.Id]) && f.Merges.Source(marked.Id) is { IsMarkedUnread: false, UnreadCount: 1 }, what);
            Check(f.List.Inbox.UnreadChatCount == (hidden ? 0 : 1), what);
        }
        Console.WriteLine("PASS A merged conversation's member off the list, marked unread with one message unread, is told or read here, and stays unread if refused");
    }

    private static async Task SpamMemberAsync()
    {
        var google = Chat("google-direct:pat", "Google Messages", 5, unread: 1);
        var other = Chat("messenger:pat", "Messenger", 10, unread: 1) with { IsMarkedUnread = true };
        foreach (var hidden in new[] { false, true })
            foreach (var shown in new[] { true, false })
            {
                await using var f = await Fixture.CreateAsync([google, other], hidden);
                if (!shown) f.Rows.Histories[other.Id] = [];
                await f.MergeAndReadAsync(() => f.Include(other with { IsSpam = true }));
                var what = $"{(hidden ? "private" : "told")} {(shown ? "on" : "off")} the page";
                Check(!f.Service.Asks.Contains(other.Id) && f.Service.Marks.All(m => m.Chat != other.Id), what);
                Check(f.Marks.Through(other.Id) is null && f.List.Inbox.FindLoaded(other.Id) is { UnreadCount: 1, IsMarkedUnread: false }, what);
                Check(f.List.Inbox.UnreadChatCount == 0, what);
                Check(f.Logged.Single(l => l.StartsWith("merged read ", StringComparison.Ordinal)) is var line &&
                    line.Contains("targets=1 unseen=0 ", StringComparison.Ordinal) && line.Contains(" spam=1 ", StringComparison.Ordinal), what);
            }
        Console.WriteLine("PASS Opening a merged conversation leaves its spam member alone: nothing asked, told or marked read here");
    }

    // The person's newest word stands: the marks end as the conversation is shown read, not when the last service answers.
    private static async Task MarkMadeMeanwhileAsync()
    {
        var google = Chat("google-direct:pat", "Google Messages", 5, unread: 1);
        var messenger = Chat("messenger:pat", "Messenger", 10, unread: 1);
        await using var f = await Fixture.CreateAsync([google, messenger], hidden: false);
        await f.MergeAsync();
        await f.Merges.SetAsync(f.DisplayId, g => g with { MarkedUnread = true });
        await f.OpenMergedAsync();
        var marking = Task.CompletedTask;
        f.Service.During = () => { if (f.Service.Marks.Count == 2) marking = f.Merges.SetAsync(f.DisplayId, g => g with { MarkedUnread = true }); };
        await f.Read.ScheduleAsync();
        await marking;
        Check(f.Service.Marks.Count == 2 && f.Merges.Find(f.DisplayId) is { MarkedUnread: true });
        Console.WriteLine("PASS Mark unread made while the last member's service answers stays");
    }

    // ---- Send read receipt ----

    private static async Task ReceiptAsync()
    {
        var google = Chat("google-direct:pat", "Google Messages", 30, unread: 1);
        var messenger = Chat("messenger:pat", "Messenger", 20, unread: 1);
        await using (var f = await Fixture.CreateAsync([messenger], hidden: true))
        {
            await f.OpenAndReadAsync(messenger);
            var offered = f.List.Inbox.ReadHereOnly(f.Row(messenger.Id));
            Check(offered.SequenceEqual([messenger.Id]));
            f.Include(Next(messenger));
            Check(f.List.Inbox.ReadHereOnly(f.Row(messenger.Id)).Count == 0, "not offered while something newer waits");
            // It arrived with the menu already open.
            Check(await f.SendReceiptAsync(messenger.Id, offered) == ReadOutcome.Unavailable);
            Check(f.Service.Asks.Count == 0 && f.Service.Marks.Count == 0 && f.List.Inbox.UnreadChatCount == 1);
        }
        await using (var f = await Fixture.CreateAsync([google, messenger], hidden: true))
        {
            var id = await f.MergeAndReadAsync();
            var offered = f.List.Inbox.ReadHereOnly(f.Row(id));
            Check(offered.ToHashSet().SetEquals([google.Id, messenger.Id]));
            f.Include(Next(messenger));
            Check(f.List.Inbox.ReadHereOnly(f.Row(id)).SequenceEqual([google.Id]));
            Check(await f.SendReceiptAsync(id, offered) == ReadOutcome.Complete);
            Check(f.Service.Marks.SequenceEqual([(google.Id, google.Preview!.Id)]) && f.Service.Asks.SequenceEqual([google.Id]));
        }
        Console.WriteLine("PASS Send read receipt tells only what was read here: not offered, and nothing sent, for a conversation with something newer waiting");
    }

    // ---- /read of a merged conversation ----

    private static async Task ExplicitMergeAsync()
    {
        var google = Chat("google-direct:pat", "Google Messages", 30, unread: 1);
        var messenger = Chat("messenger:pat", "Messenger", 20, unread: 1);
        await using (var f = await Fixture.CreateAsync([google, messenger], hidden: false))
        {
            var id = await f.MergeAsync(() => f.Include(messenger with { IsSpam = true }));
            await f.Merges.SetAsync(id, g => g with { MarkedUnread = true, SnoozedUntil = DateTimeOffset.UtcNow.AddHours(1) });
            Check(await f.Explicit.MarkAsync(Target(id, [.. f.Merges.Members(id)]), _ => null) == ReadOutcome.Complete);
            Check(f.Service.Marks.Count(m => m.Chat == messenger.Id) == 1 && f.Service.Marks.Count == 2);
            Check(f.Merges.Find(id) is { MarkedUnread: false, SnoozedUntil: null } && f.Unsnoozed.Contains(id));
        }
        await using (var f = await Fixture.CreateAsync([google, messenger with { IsMarkedUnread = true }], hidden: false))
        {
            f.Service.Unavailable.Add(messenger.Id);
            var id = await f.MergeAsync();
            Check(await f.Explicit.MarkAsync(Target(id, [.. f.Merges.Members(id)]), _ => null) == ReadOutcome.Complete);
            Check(f.List.Inbox.FindLoaded(messenger.Id) is { IsMarkedUnread: true, UnreadCount: 1 } && f.Unmarked.Count == 0);
        }
        Console.WriteLine("PASS /read reaches a spam member once, ends the merge's own mark and reminder, and leaves an unavailable member marked");
    }

    // ---- Fixtures ----

    private const string Profile = "synthetic-read-reach-profile";

    private sealed class Fixture : IAsyncDisposable
    {
        public readonly Service Service = new();
        public readonly Rows Rows = new();
        public readonly MergedConversations Merges;
        public readonly ReadHereMarks Marks;
        public readonly PrivateReadingGate Gate;
        public readonly ChatListViewModel List;
        public readonly ConversationViewModel History;
        public readonly VisibleRead Read;
        public readonly ExplicitRead Explicit;
        public readonly List<string> Unmarked = [], Unsnoozed = [], Logged = [];
        public string DisplayId = "";
        public Action? InSettle;
        private readonly Screen screen = new();
        private readonly List<Task> settledCalls = [];
        private int looks;

        private Fixture(ChatSummary[] rows, bool hidden)
        {
            Rows.Chats = rows;
            foreach (var row in rows) Rows.Histories[row.Id] = [row.Preview!];
            var reading = new PrivateReading(hidden ? PrivateReading.All : null);
            Gate = new(Service, Service, reading);
            var state = new PrivateState(new MemoryState(), new FakeTokens(Profile));
            Merges = new(state);
            Marks = new(state, reading);
            List = new(new InboxState(Rows, state, Merges, readHere: Marks));
            List.Inbox.MarkedUnreadCleared += (_, id) => Unmarked.Add(id);
            List.Inbox.SnoozeCleared += (_, id) => Unsnoozed.Add(id);
            // As the window and mlink do.
            Merges.Changed += (_, _) => List.Inbox.Publish();
            Merges.CallRecordsSettled += (_, calls) => settledCalls.AddRange(calls.Select(TellSettledAsync));
            History = new(new MergedChatReader(Rows, Merges), new(), merges: Merges);
            Read = new(History, List.Inbox, new FakeTokens(Profile), screen, new VisibleReadPorts(
                Reads: () => Gate,
                ServiceConnected: _ => true,
                ScopeOf: ProviderScopes.OfChat,
                GoogleScope: ProviderScopes.Google,
                Merges: () => Merges,
                PrivateReading: () => reading,
                Present: Look,
                Log: Logged.Add))
            { Settle = TimeSpan.Zero };
            Explicit = new(Gate.Explicit, List.Inbox, Merges);
        }

        public static async Task<Fixture> CreateAsync(ChatSummary[] rows, bool hidden)
        {
            var f = new Fixture(rows, hidden);
            await f.Merges.EnsureLoadedAsync();
            await f.Marks.EnsureLoadedAsync();
            await f.List.RefreshCommand.ExecuteAsync(null);
            return f;
        }

        // The first look schedules the read, and the second is the one after it settles.
        private bool Look()
        {
            if (++looks % 2 == 0 && InSettle is { } act) { InSettle = null; act(); }
            return true;
        }

        // As the window tells Voice of a call read past (MainWindow.ChatMenu.cs).
        private async Task TellSettledAsync(ChatSummary call)
        {
            if (await Gate.CanMarkReadAsync(call.Id)) await Gate.MarkReadAsync(call.Id, call.Preview!.Id);
        }

        public ChatSummary Row(string id) => List.Inbox.Snapshot.Rows.Single(r => r.Id == id);
        public void Include(ChatSummary row) => List.Inbox.Include(row);

        public async Task OpenAsync(ChatSummary chat)
        {
            await History.OpenAsync(chat);
            Check(History.ActiveChatId == chat.Id && !History.IsBusy && History.Messages.Count > 0);
        }
        public async Task OpenAndReadAsync(ChatSummary chat) { await OpenAsync(chat); await Read.ScheduleAsync(); }

        // Merged from the rows as they are, then changed: only an ordinary conversation can be merged, and one can be filed as spam later.
        public async Task<string> MergeAsync(Action? then = null, bool listed = true)
        {
            var members = List.Inbox.AllLoadedChats.ToArray();
            if (!listed) then?.Invoke();
            DisplayId = await Merges.MergeAsync("Pat", members);
            if (listed) then?.Invoke();
            List.Inbox.Publish();
            await Task.WhenAll(settledCalls);
            return DisplayId;
        }
        // A refresh that no longer lists it. Its service still answers for it by name when `answer` is given.
        public async Task DropAsync(string id, ChatSummary? answer = null)
        {
            Rows.Chats = [.. Rows.Chats.Where(c => c.Id != id)];
            if (answer is not null) Rows.Unlisted = [answer];
            await List.RefreshCommand.ExecuteAsync(null);
            Check(List.Inbox.AllLoadedChats.All(c => c.Id != id) && Merges.LastListed(id) is { UnreadCount: 1, IsMarkedUnread: true }, "off the list, its copy marked");
        }
        public async Task OpenMergedAsync()
        {
            await History.OpenAsync(Merges.Summary(DisplayId));
            Check(History.IsMerged && !History.IsBusy);
        }
        public async Task<string> MergeAndReadAsync(Action? then = null)
        {
            await MergeAsync(then);
            await OpenMergedAsync();
            await Read.ScheduleAsync();
            return DisplayId;
        }

        public Task<ReadOutcome> SendReceiptAsync(string id, IReadOnlyList<string>? offered = null)
        {
            var row = Row(id);
            return Explicit.SendReceiptAsync(row, offered ?? List.Inbox.ReadHereOnly(row));
        }

        public async Task MarkReadFromNotificationAsync(ChatSummary chat)
        {
            var tokens = new FakeTokens(Profile);
            var id = new string('A', 64);
            var store = new Store
            {
                Record = new(id, (await NotificationIdentity.ProfileAsync(tokens))!, chat.Id, chat.Preview!.Id, DateTimeOffset.UtcNow, true, true, SourceScope: "synthetic"),
            };
            var router = new NotificationActionRouter(store, tokens, new NoSender(), Gate.Explicit, new Presenter(), new Snoozes(), Merges, new Preferences());
            await router.HandleAsync(id, "read", null);
            Check(store.Record!.ReadState == NotificationActionState.Complete);
        }

        public ValueTask DisposeAsync() { screen.Closed = true; History.Dispose(); List.Dispose(); return ValueTask.CompletedTask; }
    }

    private sealed class Screen : IVisibleReadScreen
    {
        public bool Closed { get; set; }
        public bool OpeningSearchResult => false;
        public bool Active => true;
        public bool Obscured => false;
        public bool Hidden => false;
        public bool AtNewest => true;
    }

    // What would have reached a service, behind the gate.
    private sealed class Service : IReadStateWriter, ITypingService
    {
        public readonly HashSet<string> Unavailable = [];
        public readonly List<string> Asks = [];
        public readonly List<(string Chat, string Message)> Marks = [];
        public Action? During;
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default)
        { Asks.Add(chatId); return Task.FromResult(!Unavailable.Contains(chatId)); }
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        { Marks.Add((chatId, messageId)); During?.Invoke(); return Task.CompletedTask; }
        public bool CanReceive => false;
        public bool CanSend => false;
        public async IAsyncEnumerable<TypingUpdate> WatchAsync([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        { await Task.CompletedTask; yield break; }
        public Task SetTypingAsync(string chatId, bool isTyping, CancellationToken cancellationToken = default) => throw new InvalidOperationException("Nothing here types.");
    }

    // The rows a service lists, and apart from them each conversation's messages, which can be ahead of its row.
    private sealed class Rows : IChatReader
    {
        public ChatSummary[] Chats = [], Unlisted = [];
        public readonly Dictionary<string, ChatMessage[]> Histories = new(StringComparer.Ordinal);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>(Chats, false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Chats.Concat(Unlisted).Single(c => c.Id == chatId));
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(Histories.GetValueOrDefault(chatId) ?? [], false, null, null));
    }

    private sealed class Snoozes : IChatSnoozes
    {
        public Task<DateTimeOffset?> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);
        public Task SetAsync(string profile, string chatId, DateTimeOffset? until, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<ChatSnooze>> ListAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ChatSnooze>>([]);
    }

    private sealed class Preferences : ILocalChatPreferences
    {
        public Task<LocalChatPreferences> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new LocalChatPreferences());
        public Task SetAsync(string profile, string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class Store : INotificationStore
    {
        public NotificationRecord? Record;
        public Task<T> UpdateAsync<T>(string id, Func<NotificationRecord?, (NotificationRecord? Record, T Result)> mutation, CancellationToken cancellationToken = default)
        { var (record, result) = mutation(Record); Record = record; return Task.FromResult(result); }
    }

    private sealed class Presenter : INotificationPresenter
    {
        public Task ShowMessageAsync(NotificationContent content) => Task.CompletedTask;
        public Task ShowResultAsync(NotificationRecord record, string status) => throw new InvalidOperationException(status);
        public Task RemoveAsync(string id) => Task.CompletedTask;
    }

    private static ChatTarget Target(string id, params ChatSummary[] members) =>
        new(id, "Pat", "Pat", false, members, [.. members.Select(m => m.Network).Distinct()], members.Max(m => m.LastActivity), true);

    // Another message from them, a minute after the last, that nothing here has shown.
    private static ChatSummary Next(ChatSummary chat) => chat with
    {
        LastActivity = chat.LastActivity!.Value.AddMinutes(1), UnreadCount = chat.UnreadCount + 1,
        Preview = chat.Preview! with { Id = chat.Preview.Id + "-next", Timestamp = chat.LastActivity.Value.AddMinutes(1) },
    };

    // The row as it was one message earlier.
    private static ChatSummary Behind(ChatSummary chat) => chat with
    {
        LastActivity = chat.LastActivity!.Value.AddMinutes(-4),
        Preview = chat.Preview! with { Id = chat.Preview.Id + "-before", Timestamp = chat.LastActivity.Value.AddMinutes(-4) },
    };

    private static ChatMessage Said(string chatId, string id, int minutesAgo) =>
        new(id, chatId, "them", null, At.AddMinutes(-minutesAgo), id, "Synthetic", "text", false,
            false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    private static ChatSummary Chat(string id, string network, int minutesAgo, int unread = 0) =>
        new(id, "account:" + network, id, network, "single", At.AddMinutes(-minutesAgo), unread, false, false, false, false, null,
            Said(id, id[(id.LastIndexOf(':') + 1)..] + "-newest", minutesAgo), [], null, null, ChatCapabilities.Unknown,
            [new("me", "Me", IsSelf: true), new(id + ":person", id, null, false, null)], 2);

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Read reach assertion failed at ReadReachChecks.cs:{line}{(what is null ? "" : " (" + what + ")")}");
    }
}
