using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

// Reminders that come on time while Message Link is closed (ReminderSchedule), and the sender's photo on notifications
// (NotificationPhotos). Windows is a fake that holds scheduled notifications across "runs" of the app and shows them
// only when a check says Windows' moment has come; time moves only when a check moves it. Nothing here reaches Windows
// or a service. The one rule every check comes back to: one notification per reminder, from the app or from Windows, and a
// second only where nothing says that Windows showed it, without a banner.
internal static partial class ReminderScheduleChecks
{
    private const string Chat = "messenger:reminder-schedule-thread";
    private const string Words = "synthetic scheduled reminder words";
    private const string Title = "Synthetic scheduled person";
    private static readonly DateTimeOffset Start = new(2026, 9, 28, 10, 0, 0, TimeSpan.Zero);

    public static async Task RunAsync()
    {
        await ScheduledHeldAsync();
        await RunningAsync();
        await ClosedAsync();
        await RestartAroundAsync();
        await CrashAfterTakeBackAsync();
        await CancelAndChangeAsync();
        await OptionsAsync();
        await AccountsAsync();
        await RemovedWhileClosedAsync();
        await UnavailableAsync();
        await SnoozesAsync();
        PhotoOption();
        await PhotoFilesAsync();
        await PhotosOfGoneAccountAsync();
        await PhotoNotificationsAsync();
        await SnoozeScheduleReadsNothingAsync();
        await UnknownSnoozePrivacyAsync();
        await UnknownAccountPrivacyAsync();
        await PrivacyOnRestartAsync();
        await FailedRefreshAsync();
        await ChangeDuringRefreshAsync();
        await RefusedReplacementAsync();
        await RefusedRemovalAsync();
        await FailingMessageReminderAsync();
        await FailingSnoozeAsync();
        await LocalNotificationsOffAsync();
        await CrashWhileShowingAsync();
        await UnreadableRecordRefreshAsync();
        await SnoozeServiceOffAsync();
        await BackAfterRemovalAsync();
        await GoneByAccountAsync();
        await SnoozeFromClosedNotificationAsync();
        PhotoClearNeverThrows();
        await MissedAsync();
    }

    // What Windows is handed for a snooze is built from this PC's copy of the conversation: scheduling again and again
    // (a snooze, Notification options, Pause, an account removed) never asks a service, which on Instagram is a live request. One
    // this PC has not shown yet keeps what Windows holds, and is looked for again until it is.
    private static async Task SnoozeScheduleReadsNothingAsync()
    {
        var pc = new Pc();
        var reads = new Chats(Summary(Chat) with { UnreadCount = 1 });
        var snoozes = new ObservedChatSnoozes(new Snoozes());
        var profile = (await NotificationIdentity.ProfileAsync(pc.Tokens))!;
        ChatSummary? shown = null;
        var service = new NotificationSnoozeService(snoozes, reads, pc.Observer(), pc.Tokens, null, pc.Schedule(), pc.Clock, localChat: _ => shown, gone: pc.IsGone);
        var until = Start.AddHours(1);
        await snoozes.SetAsync(profile, Chat, until);
        await service.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 0 && reads.Reads == 0);
        // Shown in the list now: the next pass, with nothing else changed, hands it over.
        shown = Summary(Chat);
        await service.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 1 && pc.Windows.Held.Values.Single().Content.Title == Title);
        for (var change = 0; change < 5; change++)
        {
            service.Reschedule(rebuildAll: change % 2 == 0);
            await service.DeliverDueAsync();
        }
        pc.Gone.Add("instagram:");
        service.Reschedule(rebuildAll: false);
        await service.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 1 && reads.Reads == 0);
        // Gone from the list again (a start still loading it): Windows keeps what it holds.
        shown = null;
        service.Reschedule(rebuildAll: true);
        await service.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 1 && reads.Reads == 0);
        Console.WriteLine("PASS Reminder schedule: a snooze is handed to Windows from this PC's copy of the conversation; scheduling again never reads a service");
    }

    private static async Task UnknownSnoozePrivacyAsync()
    {
        var pc = new Pc();
        var snoozes = new Snoozes();
        var reads = new Chats(Summary(Chat));
        ChatSummary? shown = Summary(Chat);
        var service = new NotificationSnoozeService(snoozes, reads, pc.Observer(), pc.Tokens, windows: pc.Schedule(),
            clock: pc.Clock, localChat: _ => shown);
        var at = Start.AddHours(1);
        await snoozes.SetAsync((await NotificationIdentity.ProfileAsync(pc.Tokens))!, Chat, at);
        await service.DeliverDueAsync();
        var held = pc.Windows.Held.Single();
        Check(held.Value.Content.Title == Title);

        shown = null;
        pc.Preferences.Options = NotificationOptions.Default with { Detail = NotificationDetail.None };
        service.Reschedule(rebuildAll: true);
        await service.DeliverDueAsync();
        Check(pc.Windows.Held[held.Key].Content.Title == "Message Link", "No details while the chat is unknown");
        shown = Summary(Chat);
        await service.DeliverDueAsync();
        Check(pc.Windows.Held.Single().Value.At == at && reads.Reads == 0);
        pc.Clock.Advance(TimeSpan.FromHours(1));
        pc.Windows.DeliverDue();
        Check(pc.Windows.Shown.Single().Title == "Message Link");
        Console.WriteLine("PASS No details hides a scheduled snooze title even while the chat is unknown");
    }

    private static async Task UnknownAccountPrivacyAsync()
    {
        var pc = new Pc();
        using var run = pc.Launch();
        var at = Start.AddHours(1);
        await pc.SetAsync(at);
        await pc.MoveAsync(run, TimeSpan.Zero);
        var id = pc.Windows.Held.Single().Key;
        Check(pc.Windows.Held[id].Content.Title.Contains(Title, StringComparison.Ordinal));

        lock (pc.Accounts) pc.Accounts.Clear();
        pc.Preferences.Options = NotificationOptions.Default with { Detail = NotificationDetail.None };
        run.Reminders.Reschedule(rebuildAll: true);
        await pc.MoveAsync(run, TimeSpan.Zero);
        Check(pc.Windows.Held[id].Content is { Title: "Message Link", Preview: "Reminder" });
        pc.Preferences.Options = NotificationOptions.Default;
        run.Reminders.Reschedule(rebuildAll: true);
        await pc.MoveAsync(run, TimeSpan.Zero);
        lock (pc.Accounts) pc.Accounts["messenger:me"] = "scope-a";
        run.Reminders.Reschedule(rebuildAll: false);
        await pc.MoveAsync(run, TimeSpan.Zero);
        Check(pc.Windows.Held[id].Content.Title.Contains(Title, StringComparison.Ordinal), "refresh on reconnect");
        Check(pc.Windows.Held.Single().Value.At == at);
        Console.WriteLine("PASS A saved message reminder hides its title while the account is unknown and follows later changes on reconnect");
    }

    private static async Task PrivacyOnRestartAsync()
    {
        var pc = new Pc();
        var at = Start.AddHours(1);
        using (var first = pc.Launch())
        {
            await pc.SetAsync(at);
            await pc.MoveAsync(first, TimeSpan.Zero);
        }
        var held = pc.Windows.Held.Single();
        Check(held.Value.Content.Title.Contains(Title, StringComparison.Ordinal));
        // The previous run quit after saving the option but before replacing the reminder.
        pc.Preferences.Options = NotificationOptions.Default with { Detail = NotificationDetail.None };
        using var next = pc.Launch();
        await pc.MoveAsync(next, TimeSpan.Zero);
        Check(pc.Windows.Held[held.Key].Content.Title == "Message Link" && pc.Windows.Held.Single().Value.At == at, "restart");
        Console.WriteLine("PASS A restart applies No details to a reminder left by the previous run");
    }

    private static async Task FailedRefreshAsync()
    {
        foreach (var message in new[] { true, false })
        {
            var pc = new Pc();
            using var run = message ? pc.Launch() : null;
            var snoozes = new Snoozes();
            var service = new NotificationSnoozeService(snoozes, new Chats(Summary(Chat)), pc.Observer(), pc.Tokens,
                windows: pc.Schedule(), clock: pc.Clock, localChat: Summary);
            var at = Start.AddHours(2);
            if (message) await pc.SetAsync(at);
            else await snoozes.SetAsync((await NotificationIdentity.ProfileAsync(pc.Tokens))!, Chat, at);
            async Task PassAsync()
            {
                if (run is not null) await pc.MoveAsync(run, TimeSpan.FromMinutes(1));
                else await service.DeliverDueAsync();
            }
            void Refresh(bool rebuild)
            {
                if (run is not null) run.Reminders.Reschedule(rebuild);
                else service.Reschedule(rebuild);
            }
            await PassAsync();
            var id = pc.Windows.Held.Single().Key;
            pc.Preferences.Options = NotificationOptions.Default with { Detail = NotificationDetail.None };
            pc.Windows.FailPending = true;
            Refresh(true);
            await PassAsync();
            Check(pc.Windows.Held[id].Content.Title.Contains(Title, StringComparison.Ordinal));
            pc.Windows.FailPending = false;
            await PassAsync();
            Check(pc.Windows.Held[id].Content.Title == "Message Link", $"retry after schedule failure (message={message})");

            pc.Preferences.Options = NotificationOptions.Default;
            if (message) pc.FailAccounts = true;
            else snoozes.FailList = true;
            Refresh(true);
            try { await PassAsync(); }
            catch (IOException) when (!message) { } // The snooze timer normally catches this.
            Check(pc.Windows.Held[id].Content.Title == "Message Link");
            pc.FailAccounts = snoozes.FailList = false;
            await PassAsync();
            Check(pc.Windows.Held[id].Content.Title.Contains(Title, StringComparison.Ordinal), $"retry after read failure (message={message})");

            pc.Preferences.Options = NotificationOptions.Default with { Detail = NotificationDetail.None };
            pc.Windows.FailPending = true;
            Refresh(true);
            for (var i = 0; i < 25; i++) await PassAsync();
            var attempts = pc.Windows.PendingCalls;
            await PassAsync();
            Check(pc.Windows.PendingCalls == attempts, "bounded retries");
            pc.Windows.FailPending = false;
            Refresh(false);
            await PassAsync();
            Check(pc.Windows.Held[id].Content.Title == "Message Link", "refresh after retry limit");
            Check(pc.Windows.Held.Single().Value.At == at);
        }
        Console.WriteLine("PASS A failed reminder refresh retries on the timer, stops and resumes on a later change");
    }

    private static async Task ChangeDuringRefreshAsync()
    {
        var pc = new Pc();
        using var run = pc.Launch();
        await pc.SetAsync(Start.AddHours(1));
        await pc.MoveAsync(run, TimeSpan.Zero);
        pc.Windows.OnPending = () =>
        {
            pc.Windows.OnPending = null;
            pc.Preferences.Options = NotificationOptions.Default with { Detail = NotificationDetail.None };
            run.Reminders.Reschedule(rebuildAll: true);
            run.Reminders.Reschedule(rebuildAll: false);
        };
        run.Reminders.Reschedule(rebuildAll: false);
        await pc.MoveAsync(run, TimeSpan.Zero);
        Check(pc.Windows.Held.Single().Value.Content.Title == "Message Link", "refresh requested during an earlier pass");
        Console.WriteLine("PASS A change during a schedule refresh takes effect without waiting for the next minute");
    }

    private static async Task RefusedReplacementAsync()
    {
        var pc = new Pc();
        using var run = pc.Launch();
        var at = Start.AddHours(1);
        await pc.SetAsync(at);
        await pc.MoveAsync(run, TimeSpan.Zero);
        var id = pc.Windows.Held.Single().Key;
        lock (pc.Accounts) pc.Accounts.Clear();
        pc.Preferences.Options = NotificationOptions.Default with { Detail = NotificationDetail.None };
        pc.Windows.FailAdd = true;
        run.Reminders.Reschedule(rebuildAll: true);
        await pc.MoveAsync(run, TimeSpan.Zero);
        Check(pc.Windows.Held.Count == 0);
        pc.Windows.FailAdd = false;
        await pc.MoveAsync(run, TimeSpan.FromMinutes(1));
        Check(pc.Windows.Held.ContainsKey(id), "restore a refused replacement before reconnect");
        pc.Clock.Advance(at - pc.Clock.GetUtcNow());
        pc.Windows.DeliverDue();
        Check(pc.Windows.Shown.Single().Title == "Message Link");
        lock (pc.Accounts) pc.Accounts["messenger:me"] = "scope-a";
        run.Reminders.Reschedule(rebuildAll: false);
        await pc.MoveAsync(run, TimeSpan.Zero);
        Check(pc.Presenter.Shown.Count == 0);
        Console.WriteLine("PASS Windows can retry a refused replacement while the account is unknown and deliver it once");
    }

    private static async Task RefusedRemovalAsync()
    {
        var pc = new Pc();
        using var run = pc.Launch();
        await pc.SetAsync(Start.AddHours(1));
        await pc.SetAsync(Start.AddHours(2), "messenger:later");
        await pc.MoveAsync(run, TimeSpan.Zero);
        var first = pc.Windows.Held.Single(pair => pair.Value.At == Start.AddHours(1)).Key;
        pc.Windows.RefuseRemoval = first;
        pc.Preferences.Options = NotificationOptions.Default with { Detail = NotificationDetail.None };
        run.Reminders.Reschedule(rebuildAll: true);
        await pc.MoveAsync(run, TimeSpan.Zero);
        Check(pc.Windows.Held[first].Content.Title.Contains(Title, StringComparison.Ordinal));
        Check(pc.Windows.Held.Single(pair => pair.Key != first).Value.Content.Title == "Message Link", "refresh after refused removal");
        pc.Windows.RefuseRemoval = null;
        await pc.MoveAsync(run, TimeSpan.FromMinutes(1));
        Check(pc.Windows.Held.Count == 2 && pc.Windows.Held[first].Content.Title == "Message Link");
        Console.WriteLine("PASS A refused removal leaves other reminders free to refresh and retries the failed one");
    }

    private const string LaterChat = "messenger:reminder-schedule-later";

    // One reminder's record can't be read: the later one still comes and is ended. The first is asked about again, and once it can be read it is
    // only ended, since Windows showed it.
    private static async Task FailingMessageReminderAsync()
    {
        var pc = new Pc();
        using var run = pc.Launch();
        await pc.SetAsync(Moment);
        await pc.SetAsync(Moment.AddMinutes(1), LaterChat);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        var unreadable = pc.Windows.Held.Single(held => held.Value.Content.Record.ChatId == Chat).Key;
        pc.Records.Unreadable.Add(unreadable);
        await pc.MoveAsync(run, TimeSpan.FromMinutes(59));
        for (var pass = 0; pass < 6; pass++) await pc.MoveAsync(run, TimeSpan.FromSeconds(30));
        pc.Windows.DeliverDue();
        async Task<SavedMessage> SavedAsync(string chat) => (await pc.Saved.GetAsync("scope-a", chat, "incoming-1"))!;
        Check(pc.Presenter.Shown.Count == 1 && pc.Presenter.Shown[0].Record.ChatId == LaterChat && await SavedAsync(LaterChat) is { RemindAt: null },
            $"{pc.Presenter.Shown.Count} shown behind a reminder whose record can't be read");
        Check(await SavedAsync(Chat) is { RemindAt: not null } && pc.Windows.Shown.Count == 1);
        Check(pc.Logged("reminder failed kind=message error=InvalidDataException") == 1, "the failure isn't logged once");
        pc.Records.Unreadable.Clear();
        for (var pass = 0; pass < 4; pass++) await pc.MoveAsync(run, TimeSpan.FromSeconds(30));
        Check(await SavedAsync(Chat) is { RemindAt: null } && pc.Presenter.Shown.Count == 1 && pc.Windows.Shown.Count == 1);
        pc.CheckLogPrivate();
        Console.WriteLine("PASS Message reminders: one whose record can't be read doesn't hold back the next, and is ended once it can be read, not shown twice");
    }

    // The same for snoozes, whether the record can't be read or the snooze can't be ended. One whose record never can be is given up after
    // half an hour like one whose conversation can't be read, and its service isn't asked.
    private static async Task FailingSnoozeAsync()
    {
        foreach (var unreadable in new[] { true, false })
        {
            var pc = new Pc();
            var reads = new Answers(Summary(Chat) with { UnreadCount = 1, Preview = Message("incoming-1", Chat, Start.AddMinutes(-3), Words, false) });
            reads.Members[LaterChat] = Summary(LaterChat) with { UnreadCount = 1, Preview = Message("incoming-2", LaterChat, Start.AddMinutes(-3), Words, false) };
            var snoozes = new Snoozes();
            var profile = (await NotificationIdentity.ProfileAsync(pc.Tokens))!;
            await snoozes.SetAsync(profile, Chat, Moment);
            await snoozes.SetAsync(profile, LaterChat, Moment.AddMinutes(1));
            var service = new NotificationSnoozeService(snoozes, reads, pc.Observer(), pc.Tokens, null, pc.Schedule(), pc.Clock,
                localChat: id => reads.Members.GetValueOrDefault(id) ?? reads.Chat);
            await service.DeliverDueAsync();
            Check(pc.Windows.Held.Count == 2);
            if (unreadable) pc.Records.Unreadable.Add(NotificationObserver.SnoozeReminderId(profile, Chat, Moment)); else snoozes.Stuck = Chat;
            pc.Clock.Advance(Moment - pc.Clock.GetUtcNow());
            async Task LookAsync(int passes) { for (var pass = 0; pass < passes; pass++) { await service.DeliverDueAsync(); pc.Clock.Advance(TimeSpan.FromSeconds(30)); } }
            await LookAsync(8);
            var shown = pc.Presenter.Shown.Select(content => content.Record.ChatId).ToArray();
            Check(shown.SequenceEqual(unreadable ? [LaterChat] : [Chat, LaterChat]) && (await snoozes.ListAsync()).Single().ChatId == Chat,
                $"unreadable={unreadable}: {shown.Length} shown behind a snooze that fails");
            Check(reads.Chats == shown.Length && pc.Logged("reminder failed kind=snooze error=" + (unreadable ? "InvalidDataException" : "IOException")) == 1,
                $"unreadable={unreadable}: {reads.Chats} reads, or the failure isn't logged once");
            snoozes.Stuck = null;
            await LookAsync(50);
            Check((await snoozes.ListAsync()).Count == (unreadable ? 1 : 0), $"unreadable={unreadable}: given up too early, or never ended");
            await LookAsync(6);
            Check((await snoozes.ListAsync()).Count == 0 && pc.Presenter.Shown.Count == shown.Length && reads.Chats == shown.Length);
            pc.CheckLogPrivate();
        }
        Console.WriteLine("PASS Snooze reminders: one that fails doesn't hold back the next, isn't shown twice, and one whose record can never be read is ended after half an hour");
    }

    // This PC's own reminders, shared with no other device: nothing else can show one, so it ends at its time.
    private static async Task LocalNotificationsOffAsync()
    {
        var pc = new Pc();
        pc.Preferences.Enabled = false;
        using var run = pc.Launch();
        await pc.SetAsync(Moment);
        await pc.MoveAsync(run, Moment - pc.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
        Check(pc.Presenter.Shown.Count == 0 && await pc.Saved.GetAsync("scope-a", Chat, "incoming-1") is { RemindAt: null, RemindedAt: not null } && pc.Logged("message-reminder not_shown") == 1);
        Console.WriteLine("PASS Message reminders: with notifications off, one shared with no other device ends at its time");
    }

    // Claimed and handed to Windows, with no answer yet when the run ends: it may have been shown, so the next run only ends it.
    private static async Task CrashWhileShowingAsync()
    {
        var pc = new Pc();
        await pc.SetAsync(Moment);
        pc.Clock.Advance(Moment - pc.Clock.GetUtcNow());
        pc.Presenter.Hangs = true;
        var reminder = (await pc.Saved.GetAsync("scope-a", Chat, "incoming-1"))!;
        var showing = pc.Observer().RemindAboutMessageAsync(reminder.Chat, reminder.Message, "scope-a", Moment);
        Check(!showing.IsCompleted && pc.Presenter.Shown.Count == 0);
        pc.Presenter.Hangs = false;
        using var run = pc.Launch();
        for (var pass = 0; pass < 6; pass++) await pc.MoveAsync(run, TimeSpan.FromSeconds(30));
        Check(pc.Presenter.Shown.Count == 0 && await pc.Saved.GetAsync("scope-a", Chat, "incoming-1") is { RemindAt: null });
        Console.WriteLine("PASS Message reminders: a run that ends while Windows is being asked to show one doesn't show it again at the next start");
    }

    // A settings change reaches every other reminder Windows holds when one's record can't be read, or can't be released once Windows let it go.
    private static async Task UnreadableRecordRefreshAsync()
    {
        foreach (var unwritable in new[] { false, true })
        foreach (var off in new[] { true, false })
        {
            var pc = new Pc();
            using var run = pc.Launch();
            await pc.SetAsync(Moment);
            await pc.SetAsync(Moment.AddMinutes(1), LaterChat);
            await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
            string IdOf(string chat) => pc.Windows.Held.Single(held => held.Value.Content.Record.ChatId == chat).Key;
            string first = IdOf(Chat), later = IdOf(LaterChat);
            (unwritable ? pc.Records.Unwritable : pc.Records.Unreadable).Add(first);
            // Off: none is wanted. Otherwise only the first is cancelled, and the later one has to hide its title.
            if (off) pc.Preferences.Enabled = false;
            else
            {
                pc.Preferences.Options = NotificationOptions.Default with { Detail = NotificationDetail.None };
                await pc.SetAsync(null);
            }
            run.Reminders.Reschedule(rebuildAll: true);
            await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
            Check(off ? !pc.Windows.Held.ContainsKey(later) : pc.Windows.Held[later].Content.Title == "Message Link",
                $"unwritable={unwritable} off={off}: the settings change didn't reach the reminder behind one that fails");
            Check(pc.Logged("reminder reconcile failed kind=message error=" + (unwritable ? "IOException" : "InvalidDataException")) >= 1);
            pc.CheckLogPrivate();
        }
        Console.WriteLine("PASS Reminder schedule: a settings change reaches the other reminders Windows holds when one's record can't be read or changed");
    }

    private static async Task SnoozeServiceOffAsync()
    {
        var pc = new Pc();
        var snoozes = new Snoozes();
        ChatSummary? shown = Summary(Chat);
        var service = new NotificationSnoozeService(snoozes, new Chats(Summary(Chat)), pc.Observer(), pc.Tokens,
            windows: pc.Schedule(), clock: pc.Clock, localChat: _ => shown);
        await snoozes.SetAsync((await NotificationIdentity.ProfileAsync(pc.Tokens))!, Chat, Start.AddHours(1));
        await service.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 1);
        shown = null;
        pc.Windows.FailAdd = true;
        pc.Preferences.Options = NotificationOptions.Default with { Detail = NotificationDetail.None };
        service.Reschedule(rebuildAll: true);
        await service.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 0);
        pc.Windows.FailAdd = false;
        pc.Preferences.Options = pc.Preferences.Options.WithService("Messenger", false);
        service.Reschedule(rebuildAll: true);
        await service.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 0 && (await snoozes.ListAsync()).Count == 1, "service off during retry");
        Console.WriteLine("PASS A retry leaves a snooze off Windows when its service was turned off");
    }

    // An account removed on the server and added again: its reminders are with Windows again, and a later moment when it is only
    // not known (a helper restarting) keeps them there rather than treating it as still gone.
    private static async Task BackAfterRemovalAsync()
    {
        var pc = new Pc();
        using var run = pc.Launch();
        var at = Start.AddHours(1);
        await pc.SetAsync(at);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 1);
        lock (pc.Accounts) pc.Accounts.Clear();
        pc.Gone.Add("messenger:");
        run.Reminders.Reschedule(rebuildAll: false);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 0);
        lock (pc.Accounts) pc.Accounts["messenger:me"] = "scope-a";
        pc.Gone.Clear();
        run.Reminders.Reschedule(rebuildAll: false);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 1);
        // The helper restarts: for a moment the account is not known. Unknown is not gone.
        lock (pc.Accounts) pc.Accounts.Clear();
        run.Reminders.Reschedule(rebuildAll: false);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 1);

        // Snoozes, the same way.
        var snoozePc = new Pc();
        var snoozes = new ObservedChatSnoozes(new Snoozes());
        var profile = (await NotificationIdentity.ProfileAsync(snoozePc.Tokens))!;
        ChatSummary? shown = Summary(Chat);
        var service = new NotificationSnoozeService(snoozes, new Chats(Summary(Chat)), snoozePc.Observer(), snoozePc.Tokens, null, snoozePc.Schedule(),
            snoozePc.Clock, localChat: _ => shown, gone: snoozePc.IsGone);
        await snoozes.SetAsync(profile, Chat, Start.AddHours(2));
        await service.DeliverDueAsync();
        Check(snoozePc.Windows.Held.Count == 1);
        // The list may still show it for a moment.
        snoozePc.Gone.Add("messenger:");
        service.Reschedule(rebuildAll: false);
        await service.DeliverDueAsync();
        Check(snoozePc.Windows.Held.Count == 0);
        snoozePc.Gone.Clear();
        service.Reschedule(rebuildAll: false);
        await service.DeliverDueAsync();
        Check(snoozePc.Windows.Held.Count == 1);
        shown = null;
        service.Reschedule(rebuildAll: false);
        await service.DeliverDueAsync();
        Check(snoozePc.Windows.Held.Count == 1);
        Console.WriteLine("PASS Reminder schedule: an account added again has its reminders and snoozes with Windows again, and a restart's unknown account keeps them");
    }

    // Two accounts of one service, whose ids share a prefix, judged by the server's own state: one that is only signed out loses nothing, one that is gone
    // loses its own reminders and snoozes and never the other's while the other is only not known, and the other connecting never brings it back.
    private static async Task GoneByAccountAsync()
    {
        const string first = "messenger:", added = "messenger:account:0123456789abcdef0123456789abcdef:";
        const string theirs = added + "reminder-schedule-thread";
        string[] both = [Chat, theirs];
        var signedOut = AccountHealth.WaitsOnSignIn(AccountHealthReasons.SignedOut);
        // The first account always has a row, not set up once it is gone; an added one has none then.
        static ServerState Says(AccountHealth firstNow, AccountHealth? addedNow) => new([ScopeState.For(first, firstNow), .. addedNow is { } now ? new[] { ScopeState.For(added, now) } : []],
            new(false, false, false, MessengerEncryption.Unknown), new(false, false, null, null), new(false, false, false, false, null, null, false), [], [], new(), new(), new());
        var cases = new[]
        {
            (What: "the first account", Kept: theirs, Down: Says(signedOut, AccountHealth.Reconnecting), Gone: Says(AccountHealth.NotSetUp, AccountHealth.Reconnecting), Other: Says(AccountHealth.NotSetUp, AccountHealth.Connected)),
            (What: "the added account", Kept: Chat, Down: Says(AccountHealth.Reconnecting, signedOut), Gone: Says(AccountHealth.Reconnecting, null), Other: Says(AccountHealth.Connected, null)),
        };
        foreach (var (what, kept, down, gone, other) in cases)
        {
            var pc = new Pc { Server = new() };
            pc.Accounts[added + "me"] = "scope-b";
            using var run = pc.Launch();
            await pc.SetAsync(Start.AddHours(1));
            await pc.Saved.SetReminderAsync("scope-b", Summary(theirs) with { AccountId = added + "me" }, Message("incoming-2", theirs, Start.AddMinutes(-3), Words, false), Start.AddHours(1));
            async Task HoldsAsync(string when, ServerState said, params string[] chats)
            {
                pc.Server.Apply(said);
                run.Reminders.Reschedule(rebuildAll: false);
                await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
                Check(pc.Windows.HeldChats().SetEquals(chats), $"reminders, {what} {when}: " + string.Join(", ", pc.Windows.HeldChats()));
            }
            await HoldsAsync("connected", Says(AccountHealth.Connected, AccountHealth.Connected), both);
            // Neither is known to this PC now, as at a start or while both are down.
            lock (pc.Accounts) pc.Accounts.Clear();
            await HoldsAsync("signed out", down, both);
            await HoldsAsync("gone", gone, kept);
            await HoldsAsync("gone, the other connected", other, kept);
            lock (pc.Accounts) { pc.Accounts["messenger:me"] = "scope-a"; pc.Accounts[added + "me"] = "scope-b"; }
            await HoldsAsync("back", Says(AccountHealth.Connected, AccountHealth.Connected), both);
        }
        foreach (var (what, kept, down, gone, other) in cases)
        {
            var pc = new Pc { Server = new() };
            var snoozes = new ObservedChatSnoozes(new Snoozes());
            var profile = (await NotificationIdentity.ProfileAsync(pc.Tokens))!;
            var listed = true;
            var service = new NotificationSnoozeService(snoozes, new Chats(Summary(Chat)), pc.Observer(), pc.Tokens, null, pc.Schedule(), pc.Clock, localChat: id => listed ? Summary(id) : null, gone: pc.IsGone);
            foreach (var id in both) await snoozes.SetAsync(profile, id, Start.AddHours(2));
            async Task HoldsAsync(string when, ServerState said, params string[] chats)
            {
                pc.Server.Apply(said);
                service.Reschedule(rebuildAll: false);
                await service.DeliverDueAsync();
                Check(pc.Windows.HeldChats().SetEquals(chats), $"snoozes, {what} {when}: " + string.Join(", ", pc.Windows.HeldChats()));
            }
            await HoldsAsync("connected", Says(AccountHealth.Connected, AccountHealth.Connected), both);
            listed = false;
            await HoldsAsync("signed out", down, both);
            await HoldsAsync("gone", gone, kept);
            await HoldsAsync("gone, the other connected", other, kept);
            listed = true;
            await HoldsAsync("back", Says(AccountHealth.Connected, AccountHealth.Connected), both);
        }
        Console.WriteLine("PASS Reminder schedule: of two accounts of one service, one the server says is gone loses only its own reminders and snoozes, and one only signed out loses none");
    }

    // "Remind me in 1 hour" on a notification while Message Link is closed: the process Windows starts for the click
    // hands that snooze's reminder to Windows itself, since nothing else will before it ends; without Windows' schedule
    // it waits for the app's own run.
    private static async Task SnoozeFromClosedNotificationAsync()
    {
        foreach (var available in new[] { true, false })
        {
            var pc = new Pc();
            pc.Windows.Available = available;
            var snoozes = new ObservedChatSnoozes(new Snoozes());
            var profile = (await NotificationIdentity.ProfileAsync(pc.Tokens))!;
            var reads = new Chats(Summary(Chat));
            // Not started: the notification-only process never runs the snooze passes.
            var service = new NotificationSnoozeService(snoozes, reads, pc.Observer(), pc.Tokens, null, pc.Schedule(), pc.Clock, localChat: _ => null);
            var router = new NotificationActionRouter(pc.Records, pc.Tokens, null!, null!, pc.Presenter, snoozes, snoozeReminders: service);
            var clicked = new NotificationRecord(NotificationIdentity.Hash("synthetic-clicked"), profile, Chat, "incoming-1", DateTimeOffset.UtcNow, true, true,
                GroupId: NotificationIdentity.Hash(profile + "\n" + Chat));
            await pc.Records.UpdateAsync(clicked.Id, _ => (clicked, true));
            await router.HandleAsync(clicked.Id, "snooze", null);
            var snoozed = (await snoozes.ListAsync()).Single();
            Check(snoozed.ChatId == Chat && reads.Reads == 0);
            if (!available) { Check(pc.Windows.Held.Count == 0); continue; }
            var held = pc.Windows.Held.Values.Single();
            Check(held.At == snoozed.Until && held.Content.Record.Id == NotificationObserver.SnoozeReminderId(profile, Chat, snoozed.Until) &&
                held.Content.Title == "Message Link" && held.Content.Preview == "Snoozed reminder" && held.Content.Record.ChatId == Chat);
            // The next full run finds it already held, and neither adds a second nor raises its own.
            var next = new NotificationSnoozeService(snoozes, reads, pc.Observer(), pc.Tokens, null, pc.Schedule(), pc.Clock, localChat: _ => Summary(Chat));
            await next.DeliverDueAsync();
            Check(pc.Windows.Held.Count == 1 && pc.Presenter.Shown.Count == 0);
            pc.CheckLogPrivate();
        }
        Console.WriteLine("PASS Reminder schedule: a snooze clicked on a notification while Message Link is closed is handed to Windows in that process, without a service read");
    }

    // Clearing the senders' photos runs after a sign-out has worked; a folder that cannot be read must not throw back
    // into it.
    private static void PhotoClearNeverThrows()
    {
        if (!OperatingSystem.IsWindows()) return;
        var folder = Path.Combine(HarnessIsolation.DataRoot, "photos-locked-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "a.png"), [1]);
        var lines = new List<string>();
        var photos = new NotificationPhotos(folder, new PhotoSource(), log: lines.Add);
        var info = new DirectoryInfo(folder);
        var user = System.Security.Principal.WindowsIdentity.GetCurrent().User!;
        var deny = new System.Security.AccessControl.FileSystemAccessRule(user, System.Security.AccessControl.FileSystemRights.ListDirectory,
            System.Security.AccessControl.AccessControlType.Deny);
        var security = info.GetAccessControl();
        security.AddAccessRule(deny);
        info.SetAccessControl(security);
        try
        {
            var removed = photos.Clear("signed_out");
            Check(removed == 0 && lines.Any(line => line.StartsWith("notification photos clear failed reason=signed_out error=", StringComparison.Ordinal)));
        }
        finally
        {
            security = info.GetAccessControl();
            security.RemoveAccessRule(deny);
            info.SetAccessControl(security);
        }
        Check(photos.Clear("signed_out") == 1);
        Console.WriteLine("PASS Sender's photo: clearing a folder that cannot be read says so in the log and never throws into the sign-out that asked");
    }

    // Running throughout: Windows holds it until just before its moment, the app takes it back and raises it, once.
    private static async Task RunningAsync()
    {
        var pc = new Pc();
        using var run = pc.Launch();
        var at = Start.AddHours(1);
        await pc.SetAsync(at);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        var held = pc.Windows.Held.Values.Single();
        Check(held.At == at && held.Content.Title == "Reminder · " + Title && held.Content.Preview == "A message you saved" && !held.Content.Silent);
        Check(held.Content.Record is { IsReminder: true, TakenBack: false } && held.Content.Record.ScheduledFor == at);
        Check(pc.Records.Get(held.Content.Record.Id) is { ScheduledFor: not null, TakenBack: false });
        await pc.MoveAsync(run, at - TimeSpan.FromSeconds(40) - pc.Clock.GetUtcNow());
        Check(pc.Windows.Held.Count == 0 && pc.Presenter.Shown.Count == 0 && pc.Records.Get(held.Content.Record.Id) is { TakenBack: true });
        await pc.MoveAsync(run, TimeSpan.FromSeconds(40));
        pc.Windows.DeliverDue();
        Check(pc.Presenter.Shown.Count == 1 && pc.Windows.Shown.Count == 0 && pc.Presenter.Shown[0].Preview == Words);
        for (var pass = 0; pass < 3; pass++) await pc.MoveAsync(run, TimeSpan.FromMinutes(5));
        pc.Windows.DeliverDue();
        Check(pc.Presenter.Shown.Count + pc.Windows.Shown.Count == 1);
        Check(pc.Logged("reminder scheduled kind=message") == 1 && pc.Logged("reminder unscheduled", "reason=app_running") == 1 && pc.Logged("reminder delivered_by=app kind=message") == 1);
        pc.CheckLogPrivate();
        Console.WriteLine("PASS Reminder schedule: while Message Link runs, Windows holds a reminder until just before its moment, then the app takes it back and raises it once");
    }

    // Closed at the moment: Windows shows it on time, and the next start only ends it. Clicking it opens through the
    // record checks, which refuse it once another account is signed in.
    private static async Task ClosedAsync()
    {
        var pc = new Pc();
        var at = Start.AddHours(1);
        string id;
        using (var first = pc.Launch())
        {
            await pc.SetAsync(at);
            await pc.MoveAsync(first, TimeSpan.FromSeconds(1));
            id = pc.Windows.Held.Keys.Single();
        }
        pc.Clock.Advance(at - pc.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
        pc.Windows.DeliverDue();
        Check(pc.Windows.Shown.Single() is { Record.IsReminder: true } shown && shown.Record.Id == id && !shown.Preview.Contains("synthetic", StringComparison.Ordinal));
        // The click, cold: the same record the app's own reminder has, and the account checks every notification has.
        var router = new NotificationActionRouter(pc.Records, pc.Tokens, null!, null!, pc.Presenter, null!);
        Check(await router.OpenAsync(id) is { IsReminder: true, ChatId: Chat } opened && opened.MessageId == "incoming-1");
        var other = new NotificationActionRouter(pc.Records, new FakeTokens("synthetic-other-account"), null!, null!, pc.Presenter, null!);
        Check(await other.OpenAsync(id) is null);
        pc.Clock.Advance(TimeSpan.FromHours(2));
        using (var second = pc.Launch(TimeSpan.FromSeconds(10)))
        {
            await pc.MoveAsync(second, TimeSpan.FromSeconds(11));
            Check(pc.Presenter.Shown.Count == 0 && (await pc.Saved.GetAsync("scope-a", Chat, "incoming-1")) is { RemindAt: null, RemindedAt: { } done } && done == at);
            await pc.MoveAsync(second, TimeSpan.FromMinutes(5));
            Check(pc.Presenter.Shown.Count == 0 && pc.Windows.Shown.Count == 1);
        }
        // The click said it was shown, so nothing is worked out about it.
        Check(pc.Logged("reminder delivered_by=") == 0 && pc.Logged("message-reminder delivered", "already=1") == 1);
        pc.CheckLogPrivate();
        Console.WriteLine("PASS Reminder schedule: with Message Link closed Windows shows it on time, the next start only ends it, and another account's click opens nothing");
    }

    // Started just before the moment: the first pass takes it back. Started just after, with Windows late: taken back
    // and raised at once. Either way one notification.
    private static async Task RestartAroundAsync()
    {
        foreach (var offset in new[] { TimeSpan.FromSeconds(-30), TimeSpan.FromSeconds(10) })
        {
            var pc = new Pc();
            var at = Start.AddHours(1);
            using (var first = pc.Launch())
            {
                await pc.SetAsync(at);
                await pc.MoveAsync(first, TimeSpan.FromSeconds(1));
                Check(pc.Windows.Held.Count == 1);
            }
            pc.Clock.Advance(at + offset - pc.Clock.GetUtcNow());
            using (var second = pc.Launch())
            {
                await pc.MoveAsync(second, TimeSpan.FromSeconds(1));
                Check(pc.Windows.Held.Count == 0);
                await pc.MoveAsync(second, TimeSpan.FromSeconds(40));
                pc.Windows.DeliverDue();
                await pc.MoveAsync(second, TimeSpan.FromMinutes(3));
                Check(pc.Presenter.Shown.Count == 1 && pc.Windows.Shown.Count == 0);
            }
        }
        Console.WriteLine("PASS Reminder schedule: started just before or just after its moment, the app takes it back from Windows and it comes once");
    }

    // A run that took it back and then ended before its moment (a crash, or a quit inside the last 45 seconds): Windows
    // no longer holds it, and the next start raises it, late, once.
    private static async Task CrashAfterTakeBackAsync()
    {
        var pc = new Pc();
        var at = Start.AddHours(1);
        using (var first = pc.Launch())
        {
            await pc.SetAsync(at);
            await pc.MoveAsync(first, TimeSpan.FromSeconds(1));
            await pc.MoveAsync(first, at - TimeSpan.FromSeconds(30) - pc.Clock.GetUtcNow());
            Check(pc.Windows.Held.Count == 0 && pc.Presenter.Shown.Count == 0);
        }
        pc.Clock.Advance(TimeSpan.FromMinutes(10));
        pc.Windows.DeliverDue();
        using (var second = pc.Launch())
        {
            await pc.MoveAsync(second, TimeSpan.FromSeconds(1));
            await pc.MoveAsync(second, TimeSpan.FromMinutes(2));
        }
        Check(pc.Presenter.Shown.Count == 1 && pc.Windows.Shown.Count == 0 && pc.Presenter.Shown[0].Attribution!.StartsWith("Reminder for ", StringComparison.Ordinal));
        Console.WriteLine("PASS Reminder schedule: a run that took a reminder back and ended before its moment leaves it for the next start, which raises it once");
    }

    // Cancelled, unsaved or moved: Windows stops holding it at once, and holds a moved one for its new moment.
    private static async Task CancelAndChangeAsync()
    {
        var pc = new Pc();
        using var run = pc.Launch();
        var at = Start.AddHours(1);
        await pc.SetAsync(at);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        await pc.SetAsync(null);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 0 && pc.Logged("reminder unscheduled", "reason=gone") == 1);
        // Set again for the same moment: held again (the record Windows gave back is Windows' once more).
        await pc.SetAsync(at);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Values.Single().At == at);
        await pc.SetAsync(at.AddHours(1));
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Values.Single().At == at.AddHours(1));
        await pc.Saved.RemoveAsync("scope-a", Chat, "incoming-1");
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 0);
        pc.Clock.Advance(TimeSpan.FromHours(3));
        pc.Windows.DeliverDue();
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Shown.Count == 0 && pc.Presenter.Shown.Count == 0);
        Console.WriteLine("PASS Reminder schedule: a cancelled, unsaved or moved reminder is taken from Windows at once, and a moved one is held for its new moment");
    }

    // What Windows holds follows the options: never the words, No details, Pause at its moment, notifications off and
    // on.
    private static async Task OptionsAsync()
    {
        var pc = new Pc();
        using var run = pc.Launch();
        var at = Start.AddHours(1);
        await pc.SetAsync(at);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        NotificationContent Held() => pc.Windows.Held.Values.Single().Content;
        Check(!Held().Title.Contains("synthetic scheduled reminder", StringComparison.Ordinal) && !Held().Preview.Contains("synthetic", StringComparison.Ordinal));
        async Task ChangeAsync(Action change)
        {
            change();
            run.Reminders.Reschedule(rebuildAll: true);
            await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        }
        await ChangeAsync(() => pc.Preferences.Options = NotificationOptions.Default with { Detail = NotificationDetail.None });
        Check(Held() is { Title: "Message Link", Preview: "Reminder" });
        await ChangeAsync(() => pc.Preferences.Options = NotificationOptions.Default with { Detail = NotificationDetail.SenderOnly });
        Check(Held().Title == "Reminder · " + Title && Held().Preview == "A message you saved");
        await ChangeAsync(() => pc.Preferences.PausedUntil = () => at.AddMinutes(30));
        Check(Held().Silent);
        await ChangeAsync(() => pc.Preferences.PausedUntil = () => at.AddMinutes(-30));
        Check(!Held().Silent);
        await ChangeAsync(() => pc.Preferences.Enabled = false);
        Check(pc.Windows.Held.Count == 0 && pc.Logged("reason=notifications_off") == 1);
        await ChangeAsync(() => pc.Preferences.Enabled = true);
        Check(pc.Windows.Held.Count == 1);
        // Rebuilt in place: still one scheduled, still one notification in the end.
        await pc.MoveAsync(run, at - pc.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
        pc.Windows.DeliverDue();
        Check(pc.Presenter.Shown.Count + pc.Windows.Shown.Count == 1);
        pc.CheckLogPrivate();
        Console.WriteLine("PASS Reminder schedule: Windows never holds the words, and No details, Pause and notifications off rebuild or remove what it holds");
    }

    // Gone from the server: Windows stops holding it. Not known yet (a start still connecting): kept. Back: held again.
    private static async Task AccountsAsync()
    {
        var pc = new Pc();
        using var run = pc.Launch();
        var at = Start.AddHours(1);
        await pc.SetAsync(at);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        lock (pc.Accounts) pc.Accounts.Clear();
        run.Reminders.Reschedule(rebuildAll: false);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 1);
        pc.Gone.Add("messenger:");
        run.Reminders.Reschedule(rebuildAll: false);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 0);
        lock (pc.Accounts) pc.Accounts["messenger:me"] = "scope-a";
        pc.Gone.Clear();
        run.Reminders.Reschedule(rebuildAll: false);
        await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
        Check(pc.Windows.Held.Count == 1);
        await pc.MoveAsync(run, at - pc.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
        pc.Windows.DeliverDue();
        Check(pc.Presenter.Shown.Count + pc.Windows.Shown.Count == 1);
        Console.WriteLine("PASS Reminder schedule: an account gone from the server takes its reminders from Windows, one not known yet keeps them, one added again has them held again");
    }

    // Removed on the server while Message Link was closed: nothing told this PC at the time, and the next start takes the first account's reminder
    // and snooze from Windows. An added account of the same service keeps its own, though its ids begin with the first one's.
    private static async Task RemovedWhileClosedAsync()
    {
        var added = new AccountNamespace(new string('c', 32)).Qualify(Chat);
        var pc = new Pc();
        var snoozes = new ObservedChatSnoozes(new Snoozes());
        var profile = (await NotificationIdentity.ProfileAsync(pc.Tokens))!;
        ChatSummary? Shown(string id) => pc.Accounts.Count > 0 ? Summary(id) : null;
        NotificationSnoozeService Service() => new(snoozes, new Chats(Summary(Chat)), pc.Observer(), pc.Tokens, null, pc.Schedule(), pc.Clock, localChat: Shown, gone: pc.IsGone);
        var at = Start.AddHours(1);
        using (var run = pc.Launch())
        {
            await pc.SetAsync(at);
            await pc.SetAsync(at, added);
            await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
            await snoozes.SetAsync(profile, Chat, at.AddHours(1));
            await snoozes.SetAsync(profile, added, at.AddHours(1));
            await Service().DeliverDueAsync();
        }
        string Held() => string.Join(" ", pc.Windows.Held.Values.Select(item => (item.Content.Record.IsReminder ? "message" : "chat") + (item.Content.Record.ChatId == added ? "-added" : "-first")).Order());
        Check(Held() == "chat-added chat-first message-added message-first", Held());

        lock (pc.Accounts) pc.Accounts.Clear();
        // A start that has not heard from its server yet keeps every one.
        using (var unheard = pc.Launch()) { await pc.MoveAsync(unheard, TimeSpan.FromSeconds(1)); await Service().DeliverDueAsync(); }
        Check(pc.Windows.Held.Count == 4, Held());
        pc.Gone.Add("messenger:");
        using var next = pc.Launch();
        await pc.MoveAsync(next, TimeSpan.FromSeconds(1));
        await Service().DeliverDueAsync();
        Check(Held() == "chat-added message-added", Held());
        // The saved message and the snooze stay, for when the account is back.
        Check((await pc.Saved.ListAsync(["scope-a"])).Count(item => item.RemindAt == at) == 2 && (await snoozes.ListAsync()).Count == 2);
        Console.WriteLine("PASS Reminder schedule: an account removed while Message Link was closed has its reminders and snoozes taken from Windows at the next start, an added account's stay");
    }

    // A notification's photo goes when the server no longer has its account, as its record says, and the other photos stay.
    private static async Task PhotosOfGoneAccountAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "nb-photo-gone-" + Guid.NewGuid().ToString("N"));
        try
        {
            var pc = new Pc();
            var photos = new NotificationPhotos(directory, new PhotoSource(), pc.Clock);
            var added = new AccountNamespace(new string('c', 32)).Qualify(Chat);
            async Task<string> ShownAsync(string chat)
            {
                var id = NotificationIdentity.Hash("shown " + chat);
                await pc.Records.UpdateAsync(id, _ => (new NotificationRecord(id, "profile", chat, "message", Start, true, true), true));
                await photos.PrepareAsync(id, Summary(chat), null);
                return id;
            }
            string first = await ShownAsync(Chat), other = await ShownAsync(added), text = await ShownAsync("google-direct:7");
            bool Kept(string id) => File.Exists(Path.Combine(directory, NotificationPhotos.FileName(id)));
            Check(await photos.ReleaseGoneAsync([first, other, text], pc.Records, pc.IsGone) == 0 && Kept(first) && Kept(other) && Kept(text));
            pc.Gone.Add("messenger:");
            Check(await photos.ReleaseGoneAsync([first, other, text, NotificationIdentity.Hash("no record"), "not an id"], pc.Records, pc.IsGone) == 1 && !Kept(first) && Kept(other) && Kept(text));
        }
        finally { try { Directory.Delete(directory, true); } catch (DirectoryNotFoundException) { } }
        Console.WriteLine("PASS Sender's photo: an account gone from the server takes the photos of its notifications, and no other's");
    }

    // Where Windows cannot hold one (a development copy), or refuses it, the app raises it itself.
    private static async Task UnavailableAsync()
    {
        foreach (var failing in new[] { false, true })
        {
            var pc = new Pc();
            pc.Windows.Available = failing; pc.Windows.FailAdd = failing;
            using var run = pc.Launch();
            var at = Start.AddHours(1);
            await pc.SetAsync(at);
            await pc.MoveAsync(run, TimeSpan.FromSeconds(1));
            Check(pc.Windows.Held.Count == 0 && (!failing || pc.Logged("reminder schedule failed") == 1));
            await pc.MoveAsync(run, at - pc.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
            Check(pc.Presenter.Shown.Count == 1);
        }
        Console.WriteLine("PASS Reminder schedule: without Windows' schedule, or when it refuses one, the app raises the reminder itself");
    }

    // Snoozes: held by Windows as they are set, shown by Windows while closed and then only ended, taken back while
    // running (the app's own knows what is unread), and taken away when the snooze ends early.
    private static async Task SnoozesAsync()
    {
        var pc = new Pc();
        var chats = new Chats(Summary(Chat) with
        {
            UnreadCount = 1, Preview = Message("incoming-9", Chat, Start.AddMinutes(-1), Words, false),
        });
        var snoozes = new ObservedChatSnoozes(new Snoozes());
        var profile = (await NotificationIdentity.ProfileAsync(pc.Tokens))!;
        NotificationSnoozeService Service(Pc machine) =>
            new(snoozes, chats, machine.Observer(), machine.Tokens, null, machine.Schedule(), machine.Clock, localChat: _ => chats.Summary);
        var first = Service(pc);
        await first.DeliverDueAsync();
        var until = Start.AddHours(1);
        await snoozes.SetAsync(profile, Chat, until);
        await first.DeliverDueAsync();
        var held = pc.Windows.Held.Values.Single();
        Check(held.At == until && held.Content.Record is { IsReminder: false } record && record.Id == NotificationObserver.SnoozeReminderId(profile, Chat, until));
        Check(held.Content.Title == Title && held.Content.Preview == "Snoozed reminder" && !held.Content.Preview.Contains("synthetic", StringComparison.Ordinal));
        // Closed at the moment: Windows shows it; the next start ends the snooze and raises nothing.
        pc.Clock.Advance(until - pc.Clock.GetUtcNow() + TimeSpan.FromSeconds(1));
        pc.Windows.DeliverDue();
        var second = Service(pc);
        Check(await second.DeliverDueAsync() == 0 && (await snoozes.ListAsync()).Count == 0 && pc.Presenter.Shown.Count == 0 && pc.Windows.Shown.Count == 1);
        // Running: taken back within the last 45 seconds, then raised by the app at its moment.
        var next = pc.Clock.GetUtcNow().AddHours(1);
        await snoozes.SetAsync(profile, Chat, next);
        await second.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 1);
        pc.Clock.Advance(next - TimeSpan.FromSeconds(30) - pc.Clock.GetUtcNow());
        await second.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 0 && pc.Presenter.Shown.Count == 0);
        pc.Clock.Advance(TimeSpan.FromSeconds(31));
        pc.Windows.DeliverDue();
        Check(await second.DeliverDueAsync() == 1 && pc.Presenter.Shown.Count == 1 && pc.Windows.Shown.Count == 1 && (await snoozes.ListAsync()).Count == 0);
        // Ended early (the conversation read, or unsnoozed): Windows lets it go.
        await snoozes.SetAsync(profile, Chat, pc.Clock.GetUtcNow().AddHours(2));
        await second.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 1);
        await snoozes.SetAsync(profile, Chat, null);
        await second.DeliverDueAsync();
        Check(pc.Windows.Held.Count == 0);
        pc.CheckLogPrivate();
        Console.WriteLine("PASS Reminder schedule: a snooze is held by Windows, shown by it while closed and only ended after, taken back while running, let go when it ends early");
    }

    private static void PhotoOption()
    {
        Check(NotificationOptions.Default.SenderPhoto);
        Check(NotificationOptions.FromJson("""{"detail":"sender_only"}""").SenderPhoto);
        Check(NotificationOptions.FromJson("""{"sender_photo":"false"}""").SenderPhoto);
        var off = NotificationOptions.Default with { SenderPhoto = false };
        Check(!NotificationOptions.FromJson(off.ToJson()).SenderPhoto && NotificationOptions.FromJson(NotificationOptions.Default.ToJson()).SenderPhoto);
        Console.WriteLine("PASS Sender's photo: on unless turned off, and only an explicit false in the options file turns it off");
    }

    // The files: named by a one-way tag, gone when released, when Windows no longer has the notification, after a day,
    // or all at once.
    private static async Task PhotoFilesAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var directory = Path.Combine(Path.GetTempPath(), "nb-photo-checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var source = new PhotoSource();
            var photos = new NotificationPhotos(directory, source, clock);
            var chat = Summary(Chat);
            string a = NotificationIdentity.Hash("a"), b = NotificationIdentity.Hash("b"), c = NotificationIdentity.Hash("c");
            var path = (await photos.PrepareAsync(a, chat, null))!;
            Check(File.Exists(path) && Path.GetFileName(path) == NotificationPhotos.FileName(a) && File.ReadAllBytes(path).SequenceEqual(PhotoSource.Bytes));
            Check(!path.Contains(Chat, StringComparison.Ordinal) && !path.Contains(a, StringComparison.OrdinalIgnoreCase));
            await photos.PrepareAsync(b, chat, null);
            photos.Release(a);
            Check(!File.Exists(path) && File.Exists(Path.Combine(directory, NotificationPhotos.FileName(b))));
            await photos.PrepareAsync(a, chat, null);
            await photos.PrepareAsync(c, chat, null);
            // Windows still has a; b and c are gone, but only after a moment's settling.
            clock.Advance(TimeSpan.FromMinutes(1));
            Check(photos.Sweep([a]) == 0);
            clock.Advance(TimeSpan.FromMinutes(2));
            Check(photos.Sweep([a]) == 2 && File.Exists(Path.Combine(directory, NotificationPhotos.FileName(a))));
            // Unknown what Windows has: only age decides, and a day is the most any picture lives.
            Check(photos.Sweep(null) == 0);
            clock.Advance(NotificationPhotos.Lifetime);
            Check(photos.Sweep([a]) == 1 && Directory.GetFiles(directory).Length == 0);
            await photos.PrepareAsync(a, chat, null);
            await photos.PrepareAsync(b, chat, null);
            Check(photos.Clear("option_off") == 2 && Directory.GetFiles(directory).Length == 0);
            source.Next = null;
            Check(await photos.PrepareAsync(a, chat, null) is null && Directory.GetFiles(directory).Length == 0);
        }
        finally { try { Directory.Delete(directory, true); } catch (DirectoryNotFoundException) { } }
        Console.WriteLine("PASS Sender's photo: a file named by a one-way tag, gone when released, when Windows drops the notification, after a day, or all at once");
    }

    // Which notifications get one: only with the option on, never with No details or for spam, not on a repeat once
    // turned off, and a merged conversation's own picture.
    private static async Task PhotoNotificationsAsync()
    {
        var directory = Path.Combine(Path.GetTempPath(), "nb-photo-checks-" + Guid.NewGuid().ToString("N"));
        try
        {
            var source = new PhotoSource();
            var photos = new NotificationPhotos(directory, source);
            var tokens = new FakeTokens("synthetic-photo-token");
            var state = new PrivateState(new MemoryState(), tokens);
            var merges = new MergedConversations(state);
            var preferences = new NotificationPreferences { RequireUnreadSnapshot = false };
            var presenter = new Presenter();
            var observer = new NotificationObserver(null!, null!, null!, tokens, new Records(), presenter, preferences, merges, null, photos);
            var chat = Summary(Chat);
            var at = DateTimeOffset.UtcNow;
            var index = 0;
            async Task<NotificationContent> RemindAsync(ChatSummary about)
            {
                var message = Message("incoming-" + ++index, about.Id, at, Words, false);
                Check(await observer.RemindAboutMessageAsync(about, message, "scope-a", at) == ReminderOutcome.Shown);
                return presenter.Shown[^1];
            }
            preferences.Options = NotificationOptions.Default with { SenderPhoto = false };
            Check((await RemindAsync(chat)).Photo is null && source.Asked.Count == 0);
            preferences.Options = NotificationOptions.Default with { SenderPhoto = true };
            var shown = await RemindAsync(chat);
            Check(shown.Photo is { } photo && File.Exists(photo) && Path.GetFileName(photo) == NotificationPhotos.FileName(shown.Record.Id) && source.Asked[^1] == Chat);
            Check(observer.ForRepeat(shown with { IsRepeat = true })!.Photo == shown.Photo);
            preferences.Options = NotificationOptions.Default with { SenderPhoto = true, Detail = NotificationDetail.None };
            Check((await RemindAsync(chat)).Photo is null && observer.ForRepeat(shown with { IsRepeat = true })!.Photo is null);
            preferences.Options = NotificationOptions.Default with { SenderPhoto = true };
            Check((await RemindAsync(chat with { IsSpam = true })).Photo is null);
            preferences.Options = NotificationOptions.Default with { SenderPhoto = false };
            Check(observer.ForRepeat(shown with { IsRepeat = true })!.Photo is null);
            // Merged: the conversation's own picture, as its row shows it.
            preferences.Options = NotificationOptions.Default with { SenderPhoto = true };
            var other = Summary("instagram:reminder-schedule-other") with { Network = "Instagram", AccountId = "instagram:me" };
            var merged = await merges.MergeAsync("Synthetic merged person", [chat, other]);
            var asked = source.Asked.Count;
            Check((await RemindAsync(other)).Photo is not null && source.Asked.Count == asked + 1 && source.Asked[^1] == merged);
        }
        finally { try { Directory.Delete(directory, true); } catch (DirectoryNotFoundException) { } }
        Console.WriteLine("PASS Sender's photo: only with the option on, never with No details or for spam, dropped from repeats once off, a merged conversation's own picture");
    }

    private static ChatSummary Summary(string id) => new(id, "messenger:me", Title, "Messenger",
        "single", Start, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [new("synthetic-contact", "Synthetic person")], 1);
    private static ChatMessage Message(string id, string chat, DateTimeOffset at, string text, bool outgoing) =>
        new(id, chat, outgoing ? "self" : "synthetic-contact", outgoing ? "You" : "Synthetic person", at, at.ToUnixTimeMilliseconds().ToString(), text, "text",
            outgoing, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Reminder schedule assertion failed at ReminderScheduleChecks.cs:{line} {what}"); }

    // One PC: what outlives a run of the app (the saved messages, the notification records, Windows' schedule, the
    // clock) and what each run builds again (Launch). A scheduled message held as not sent says so once, across a
    // restart, naming nothing it said; the ones worth telling are recent, and held for a reason that isn't the person's
    // own doing.
    private static async Task ScheduledHeldAsync()
    {
        var pc = new Pc();
        var chat = Summary(Chat);
        Check(await pc.Observer().ScheduledHeldAsync(chat, "local:scheduled:held-1"));
        var shown = pc.Presenter.Shown.Single();
        Check(shown.Title == chat.Title && shown.Preview.Contains("wasn't sent", StringComparison.Ordinal) && shown.Record is { ChatId: Chat, IsReminder: true, CanReply: false });
        Check(await pc.Observer().ScheduledHeldAsync(chat, "local:scheduled:held-1") && pc.Presenter.Shown.Count == 1);
        Check(await pc.Observer().ScheduledHeldAsync(chat, "local:scheduled:held-2") && pc.Presenter.Shown.Count == 2);
        pc.Preferences.Options = NotificationOptions.Default with { Detail = NotificationDetail.None };
        Check(await pc.Observer().ScheduledHeldAsync(chat, "local:scheduled:held-3") && pc.Presenter.Shown[^1].Title == "Message Link");

        var now = Start;
        ScheduledSend Row(ScheduledSendState state, ScheduledSendReason reason, TimeSpan age) => new("local:scheduled:x", Chat, "words", now - age, now - age - TimeSpan.FromDays(1), State: state, Reason: reason);
        Check(ScheduledHeldNotices.Tellable(Row(ScheduledSendState.NotSent, ScheduledSendReason.Refused, TimeSpan.FromMinutes(5)), now));
        Check(ScheduledHeldNotices.Tellable(Row(ScheduledSendState.NotSent, ScheduledSendReason.None, -TimeSpan.FromDays(3)), now));
        Check(!ScheduledHeldNotices.Tellable(Row(ScheduledSendState.NotSent, ScheduledSendReason.Closed, TimeSpan.FromDays(2)), now));
        Check(!ScheduledHeldNotices.Tellable(Row(ScheduledSendState.Waiting, ScheduledSendReason.None, TimeSpan.Zero), now));
        Check(!ScheduledHeldNotices.Tellable(Row(ScheduledSendState.NotSent, ScheduledSendReason.Moved, TimeSpan.FromMinutes(5)), now));
        Console.WriteLine("PASS A scheduled message held as not sent says so once on the PC, across a restart, and only recent ones do");
    }

    private sealed class Pc
    {
        public readonly ManualClock Clock = new(Start);
        public readonly MemoryState Store = new();
        public readonly SavedMessages Saved;
        public readonly Records Records = new();
        public readonly FakeWindows Windows;
        public readonly Presenter Presenter = new();
        public readonly NotificationPreferences Preferences = new() { RequireUnreadSnapshot = false };
        public readonly FakeTokens Tokens = new("synthetic-schedule-token");
        public readonly Dictionary<string, string> Accounts = new() { ["messenger:me"] = "scope-a" };
        public bool FailAccounts;
        // The scopes the server has said it doesn't have.
        public readonly HashSet<string> Gone = new(StringComparer.Ordinal);
        // The server's own state, for a check that goes by it instead.
        public ServerStateCache? Server { get; init; }
        public bool IsGone(string chatId) => Server?.Lacks(chatId) ?? Gone.Any(scope => ConnectionScope.Covers(scope, chatId));
        private readonly List<string> log = [];

        public Pc() { Saved = new SavedMessages(Store, Clock); Windows = new FakeWindows(Clock); }

        public NotificationObserver Observer() => new(null!, null!, null!, Tokens, Records, Presenter, Preferences);
        public ReminderSchedule Schedule() => new(Windows, Records, Preferences, Clock, Log);

        public Run Launch(TimeSpan? quiet = null)
        {
            var reminders = new MessageReminders(Saved, _ =>
            {
                if (FailAccounts) throw new IOException("Synthetic account read failure.");
                lock (Accounts) return Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(Accounts));
            }, Observer(), Clock, log: Log, windows: Schedule(), gone: IsGone);
            reminders.Start(quiet ?? TimeSpan.Zero);
            return new Run(reminders);
        }

        public Task SetAsync(DateTimeOffset? at, string chat = Chat) =>
            Saved.SetReminderAsync("scope-a", Summary(chat), Message("incoming-1", chat, Start.AddMinutes(-3), Words, false), at);

        public async Task MoveAsync(Run run, TimeSpan by)
        {
            Clock.Advance(by);
            await run.Reminders.Idle;
            // A change announced during the pass (a reminder ended) asks for one more.
            Clock.Advance(TimeSpan.Zero);
            await run.Reminders.Idle;
        }

        private void Log(string line) { lock (log) log.Add(line); }
        public int Logged(params string[] parts) { lock (log) return log.Count(line => parts.All(part => line.Contains(part, StringComparison.Ordinal))); }
        public void CheckLogPrivate()
        {
            lock (log)
                foreach (var line in log)
                    Check(!line.Contains("synthetic", StringComparison.Ordinal) && !line.Contains(Chat, StringComparison.Ordinal) &&
                        !line.Contains(Title, StringComparison.Ordinal) && !line.Contains("scope-a", StringComparison.Ordinal));
        }
    }

    private sealed class Run(MessageReminders reminders) : IDisposable
    {
        public MessageReminders Reminders { get; } = reminders;
        // A quit, or a crash: nothing is handed back to Windows on the way out.
        public void Dispose() => Reminders.Dispose();
    }

    // Windows' schedule and its Notification Center: kept across runs, refuses a moment already past, and shows or drops what is
    // due only when told to. The tags it takes are checked against Windows itself (ScheduledToastCheck in the Windows checks).
    internal sealed class FakeWindows(TimeProvider clock) : IScheduledNotifications
    {
        public bool Available = true, FailAdd;
        public readonly Dictionary<string, (NotificationContent Content, DateTimeOffset At)> Held = new(StringComparer.Ordinal);
        public readonly List<NotificationContent> Shown = [];
        // Still in Notification Center: gone once dismissed or expired. Asking fails with HistoryFails.
        public readonly HashSet<string> Listed = new(StringComparer.Ordinal);
        public bool HistoryFails;
        // Runs as Notification Center is asked: something that happens while the app decides.
        public Action? OnListed;
        public bool IsAvailable => Available;
        public bool FailPending;
        public Action? OnPending;
        public int PendingCalls;
        public IReadOnlyList<ScheduledNotification> Pending()
        {
            PendingCalls++;
            OnPending?.Invoke();
            if (FailPending) throw new InvalidOperationException("Synthetic schedule failure.");
            lock (Held) return [.. Held.Select(pair => new ScheduledNotification(pair.Key, pair.Value.At))];
        }
        public void Add(NotificationContent content, DateTimeOffset at)
        {
            if (FailAdd) throw new InvalidOperationException("Synthetic refusal.");
            if (at <= clock.GetUtcNow()) throw new ArgumentException("A moment already past.");
            lock (Held) Held[content.Record.Id] = (content, at);
        }
        public string? RefuseRemoval;
        public bool Remove(string id)
        {
            if (id == RefuseRemoval) throw new InvalidOperationException("Synthetic removal failure.");
            lock (Held) return Held.Remove(id);
        }
        public bool IsListed(string id)
        {
            OnListed?.Invoke();
            return HistoryFails ? throw new InvalidOperationException("Synthetic history failure.") : Listed.Contains(id);
        }
        public HashSet<string> HeldChats() { lock (Held) return [.. Held.Values.Select(item => item.Content.Record.ChatId)]; }
        public void DeliverDue()
        {
            lock (Held)
                foreach (var (id, item) in Held.Where(pair => pair.Value.At <= clock.GetUtcNow()).ToArray())
                { Held.Remove(id); Shown.Add(item.Content); Listed.Add(id); }
        }
        // The PC was off or asleep at the moment and for the minutes Windows still delivers in.
        public void DropDue()
        {
            lock (Held)
                foreach (var id in Held.Where(pair => pair.Value.At <= clock.GetUtcNow()).Select(pair => pair.Key).ToArray()) Held.Remove(id);
        }
    }

    private sealed class Presenter : INotificationPresenter
    {
        public readonly List<NotificationContent> Shown = [];
        // Windows hasn't answered yet.
        public bool Hangs;
        public Task ShowMessageAsync(NotificationContent content)
        {
            if (Hangs) return new TaskCompletionSource().Task;
            lock (Shown) Shown.Add(content);
            return Task.CompletedTask;
        }
        public Task ShowResultAsync(NotificationRecord record, string status) => Task.CompletedTask;
        public Task RemoveAsync(string id) => Task.CompletedTask;
    }

    private sealed class Records : INotificationStore
    {
        private readonly Dictionary<string, NotificationRecord> records = [];
        public readonly HashSet<string> Unreadable = new(StringComparer.Ordinal), Unwritable = new(StringComparer.Ordinal);
        public NotificationRecord? Get(string id) { lock (records) return records.GetValueOrDefault(id); }
        public Task<T> UpdateAsync<T>(string id, Func<NotificationRecord?, (NotificationRecord? Record, T Result)> mutation, CancellationToken cancellationToken = default)
        {
            if (Unreadable.Contains(id)) return Task.FromException<T>(new InvalidDataException("Synthetic unreadable record."));
            lock (records)
            {
                records.TryGetValue(id, out var prior);
                var (next, result) = mutation(prior);
                if (next != prior && Unwritable.Contains(id)) return Task.FromException<T>(new IOException("Synthetic record write failure."));
                if (next is not null) records[id] = next;
                return Task.FromResult(result);
            }
        }
    }

    private sealed class Snoozes : IChatSnoozes
    {
        public bool FailList;
        // A conversation whose snooze can't be changed.
        public string? Stuck;
        private readonly Dictionary<(string, string), DateTimeOffset> items = [];
        public Task<DateTimeOffset?> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default)
        { lock (items) return Task.FromResult<DateTimeOffset?>(items.TryGetValue((profile, chatId), out var until) ? until : null); }
        public Task SetAsync(string profile, string chatId, DateTimeOffset? until, CancellationToken cancellationToken = default)
        {
            if (chatId == Stuck) throw new IOException("Synthetic snooze write failure.");
            lock (items) { if (until is { } value) items[(profile, chatId)] = value; else items.Remove((profile, chatId)); }
            return Task.CompletedTask;
        }
        public Task<IReadOnlyList<ChatSnooze>> ListAsync(CancellationToken cancellationToken = default)
        {
            if (FailList) throw new IOException("Synthetic snooze read failure.");
            lock (items) return Task.FromResult<IReadOnlyList<ChatSnooze>>([.. items.Select(pair => new ChatSnooze(pair.Key.Item1, pair.Key.Item2, pair.Value))]);
        }
    }

    // Counts each conversation read, which scheduling must never make.
    private sealed class Chats(ChatSummary summary) : IChatReader
    {
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>([summary], false, null, null));
        public int Reads;
        public ChatSummary Summary => summary;
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) { Interlocked.Increment(ref Reads); return Task.FromResult(summary); }
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatMessage>(summary.Preview is { } preview ? [preview] : [], false, null, null));
    }

    // A picture this PC "keeps": fixed bytes, and which conversation each one was asked for.
    private sealed class PhotoSource : INotificationPhotoSource
    {
        public static readonly byte[] Bytes = [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4];
        public byte[]? Next = Bytes;
        public readonly List<string> Asked = [];
        public Task<byte[]?> ReadAsync(ChatSummary chat, string? senderId, CancellationToken token)
        {
            lock (Asked) Asked.Add(chat.Id);
            return Task.FromResult(Next);
        }
    }

}
