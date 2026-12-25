using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// A reminder whose moment passed while Message Link couldn't show it: Windows showed it, or dropped it because the PC was off or
// asleep. It is never lost, a second one is silent at worst, and a snoozed conversation that can't be read yet is waited for.
internal static partial class ReminderScheduleChecks
{
    private const string Instagram = "instagram:reminder-schedule-thread";
    private static readonly DateTimeOffset Moment = Start.AddHours(1);

    private static async Task MissedAsync()
    {
        // Every check runs, so one run says all that is wrong.
        var failed = new List<string>();
        async Task Try(string name, Func<Task> check)
        {
            try { await check(); Console.WriteLine("PASS " + name); }
            catch (Exception failure) { failed.Add(name + ": " + failure.Message); }
        }
        async Task Both(string name, Func<Missed, Task> check)
        {
            await Try("Message reminder: " + name, async () => { using var pc = new Missed(message: true); await check(pc); });
            await Snooze(name, check);
        }
        Task Snooze(string name, Func<Missed, Task> check) =>
            Try("Snooze reminder: " + name, async () => { using var pc = new Missed(message: false); await check(pc); });

        await Both("one Windows showed with the app closed is only ended while it is still in Notification Center", async pc =>
        {
            await pc.HoldAsync();
            pc.Quit();
            pc.Away(TimeSpan.FromHours(1), windows: pc.Windows.DeliverDue);
            pc.Away(TimeSpan.FromHours(2));
            await pc.StartAsync();
            await pc.AwakeAsync(TimeSpan.FromMinutes(10));
            Check(pc.Shown.Count == 0 && pc.Windows.Shown.Count == 1 && await pc.EndedAsync());
            Check(pc.Logged("reminder delivered_by=windows", "evidence=notification_center") == 1);
        });
        await Both("one no more than 5 minutes late is Windows' to have shown", async pc =>
        {
            await pc.HoldAsync();
            pc.Quit();
            pc.Away(TimeSpan.FromHours(1), windows: pc.Windows.DeliverDue);
            pc.Windows.Listed.Clear();
            pc.Away(TimeSpan.FromMinutes(4));
            await pc.StartAsync();
            Check(await pc.EndedAsync());
            await pc.AwakeAsync(TimeSpan.FromMinutes(10));
            Check(pc.Shown.Count == 0 && pc.Logged("reminder delivered_by=windows", "evidence=in_time") == 1);
        });
        await Both("one Windows dropped while the PC was off is shown once, silently, after a wait and not again at the next start", async pc =>
        {
            await pc.HoldAsync();
            pc.Quit();
            pc.Away(TimeSpan.FromHours(1.5), windows: pc.Windows.DropDue);
            await pc.StartAsync();
            await pc.AwakeAsync(TimeSpan.FromMinutes(1));
            Check(pc.Shown.Count == 0 && !await pc.EndedAsync(), "raised or ended at the first looks");
            await pc.AwakeAsync(TimeSpan.FromMinutes(1));
            Check(pc.Shown is [{ Silent: true }] && await pc.EndedAsync(), $"{pc.Shown.Count} shown");
            // Windows' own identity, and nothing for a read of the conversation to clear it by.
            Check(pc.Shown[0].Record.Id == pc.Id && pc.Shown[0].Record.MessageAt is null, "another identity than Windows' copy, or cleared by a read");
            await pc.AwakeAsync(TimeSpan.FromMinutes(10));
            // As if the end had never been saved: the same moment is due again.
            pc.Quit();
            await pc.SetAsync(Moment);
            await pc.StartAsync();
            await pc.AwakeAsync(TimeSpan.FromMinutes(10));
            Check(pc.Shown.Count == 1 && await pc.EndedAsync(), $"{pc.Shown.Count} shown after the next start");
            Check(pc.Logged("reminder unconfirmed") == 1 && pc.Logged("reason=not_shown") == 1 && pc.Logged("reminder delivered_by=app") == 1 && pc.Logged("reminder delivered_by=windows") == 0);
            pc.CheckLogPrivate();
        });
        await Both("one Windows dropped while the PC slept with the app running is shown once, silently", async pc =>
        {
            await pc.HoldAsync();
            pc.Away(TimeSpan.FromHours(1.5), windows: pc.Windows.DropDue);
            await pc.AwakeAsync(TimeSpan.FromMinutes(1));
            Check(pc.Shown.Count == 0 && !await pc.EndedAsync(), "raised or ended at the first looks");
            await pc.AwakeAsync(TimeSpan.FromMinutes(10));
            Check(pc.Shown is [{ Silent: true }] && await pc.EndedAsync(), $"{pc.Shown.Count} shown");
        });
        await Both("one Windows still holds on waking is taken from it, then waited for like a dropped one", async pc =>
        {
            await pc.HoldAsync();
            pc.Away(TimeSpan.FromHours(1.5));
            await pc.AwakeAsync(TimeSpan.FromMinutes(1));
            Check(pc.Windows.Held.Count == 0 && pc.Shown.Count == 0 && !await pc.EndedAsync());
            await pc.AwakeAsync(TimeSpan.FromMinutes(10));
            Check(pc.Shown is [{ Silent: true }] && pc.Windows.Shown.Count == 0 && await pc.EndedAsync());
        });
        await Both("one Windows showed that is no longer listed, or can't be asked about, comes a second time only silently", async pc =>
        {
            foreach (var fails in new[] { false, true })
            {
                using var other = new Missed(pc.Message);
                await other.HoldAsync();
                other.Quit();
                other.Away(TimeSpan.FromHours(1), windows: other.Windows.DeliverDue);
                if (fails) other.Windows.HistoryFails = true; else other.Windows.Listed.Clear();
                other.Away(TimeSpan.FromHours(1));
                await other.StartAsync();
                await other.AwakeAsync(TimeSpan.FromMinutes(10));
                Check(other.Shown is [{ Silent: true }] && await other.EndedAsync(), $"fails={fails}: {other.Shown.Count} shown");
            }
        });
        await Both("the wait starts over when the PC sleeps during it", async pc =>
        {
            await pc.HoldAsync();
            pc.Away(TimeSpan.FromHours(1.5), windows: pc.Windows.DropDue);
            await pc.AwakeAsync(TimeSpan.FromMinutes(1));
            pc.Away(TimeSpan.FromMinutes(20));
            await pc.AwakeAsync(TimeSpan.FromMinutes(1));
            Check(pc.Shown.Count == 0 && !await pc.EndedAsync(), "the time asleep was counted");
            await pc.AwakeAsync(TimeSpan.FromMinutes(2));
            Check(pc.Shown.Count == 1 && await pc.EndedAsync());
        });
        await Both("one ended on another device during the wait isn't shown here", async pc =>
        {
            await pc.HoldAsync();
            pc.Away(TimeSpan.FromHours(1.5), windows: pc.Windows.DropDue);
            await pc.AwakeAsync(TimeSpan.FromMinutes(1));
            await pc.EndElsewhereAsync();
            await pc.AwakeAsync(TimeSpan.FromMinutes(10));
            Check(pc.Shown.Count == 0 && await pc.EndedAsync());
        });
        await Both("a click on Windows' copy ends it, even before the account is known", async pc =>
        {
            foreach (var known in new[] { true, false })
            {
                using var other = new Missed(pc.Message);
                await other.HoldAsync();
                other.Quit();
                other.Away(TimeSpan.FromHours(1), windows: other.Windows.DeliverDue);
                other.Away(TimeSpan.FromHours(1));
                other.Windows.Listed.Clear();
                Check(await other.Router(known).OpenAsync(other.Id) is not null == known);
                await other.StartAsync();
                await other.AwakeAsync(TimeSpan.FromMinutes(10));
                Check(other.Shown.Count == 0 && await other.EndedAsync() && other.Reads.Chats == 0, $"known={known}: {other.Shown.Count} shown, {other.Reads.Chats} reads");
            }
        });
        await Both("a click saved while the app is deciding stops its own", async pc =>
        {
            await pc.HoldAsync();
            pc.Quit();
            pc.Away(TimeSpan.FromHours(1), windows: pc.Windows.DeliverDue);
            pc.Away(TimeSpan.FromHours(1));
            pc.Windows.Listed.Clear();
            var asked = 0;
            pc.Windows.OnListed = () => { if (++asked >= 3) pc.Router(true).OpenAsync(pc.Id).GetAwaiter().GetResult(); };
            await pc.StartAsync();
            await pc.AwakeAsync(TimeSpan.FromMinutes(10));
            Check(asked >= 3 && pc.Shown.Count == 0 && await pc.EndedAsync(), $"asked {asked}, {pc.Shown.Count} shown");
        });
        await Both("without Windows' schedule this run, one it held is left alone and a later run shows it", async pc =>
        {
            await pc.HoldAsync();
            pc.Quit();
            pc.Away(TimeSpan.FromHours(1.5), windows: pc.Windows.DropDue);
            pc.Windows.Available = false;
            await pc.StartAsync();
            await pc.AwakeAsync(TimeSpan.FromMinutes(45));
            Check(pc.Shown.Count == 0 && !await pc.EndedAsync() && pc.Pc.Records.Get(pc.Id) is { ScheduledFor: not null, TakenBack: false }, "claimed or ended");
            pc.Quit();
            pc.Windows.Available = true;
            await pc.StartAsync();
            await pc.AwakeAsync(TimeSpan.FromMinutes(10));
            Check(pc.Shown is [{ Silent: true }] && await pc.EndedAsync());
        });
        await Snooze("Mute on Windows' copy leaves nothing to raise", async pc =>
        {
            await pc.HoldAsync();
            pc.Quit();
            pc.Away(TimeSpan.FromHours(1), windows: pc.Windows.DeliverDue);
            pc.Away(TimeSpan.FromHours(1));
            pc.Windows.Listed.Clear();
            // A button older than a week does nothing, by this PC's own clock, so its record is dated now.
            await pc.Pc.Records.UpdateAsync(pc.Id, prior => (prior! with { CreatedAt = DateTimeOffset.UtcNow }, true));
            await pc.Router(true).HandleAsync(pc.Id, "mute", null);
            Check(pc.Muted && !await pc.EndedAsync());
            await pc.StartAsync();
            await pc.AwakeAsync(TimeSpan.FromMinutes(10));
            Check(pc.Shown.Count == 0 && await pc.EndedAsync());
        });

        await Snooze("a late one is shown silently with a window in front, and one on time isn't shown", async pc =>
        {
            foreach (var late in new[] { true, false })
            {
                using var other = new Missed(message: false);
                await other.HoldAsync();
                other.Pc.Preferences.WindowFocused = true;
                if (late) other.Away(TimeSpan.FromHours(1.5), windows: other.Windows.DropDue);
                await other.AwakeAsync(TimeSpan.FromHours(late ? 0.5 : 1.5));
                Check(await other.EndedAsync() && (late ? other.Shown is [{ Silent: true }] : other.Shown.Count == 0), $"late={late}: {other.Shown.Count} shown");
            }
        });
        await Snooze("more than 30 minutes late, a conversation that can't be read yet is waited for and shown once, silently", async pc =>
        {
            pc.Connected = false;
            pc.Reads.Fails = true;
            pc.Clock.Advance(TimeSpan.FromHours(3));
            await pc.SetAsync(Moment);
            await pc.StartAsync();
            await pc.AwakeAsync(TimeSpan.FromMinutes(10));
            Check(pc.Shown.Count == 0 && !await pc.EndedAsync(), "ended while it couldn't be read");
            pc.Connected = true;
            pc.Reads.Fails = false;
            await pc.AwakeAsync(TimeSpan.FromMinutes(5));
            Check(pc.Shown is [{ Silent: true }] && await pc.EndedAsync());
        });
        await Snooze("a conversation that never loads ends after half an hour, and the PC's sleep isn't part of it", async pc =>
        {
            pc.Connected = false;
            pc.Reads.Fails = true;
            pc.Clock.Advance(TimeSpan.FromHours(3));
            await pc.SetAsync(Moment);
            await pc.StartAsync();
            await pc.AwakeAsync(TimeSpan.FromMinutes(5));
            pc.Away(TimeSpan.FromHours(10));
            await pc.AwakeAsync(TimeSpan.FromMinutes(5));
            Check(!await pc.EndedAsync(), "a failure in the evening and one in the morning ended it");
            await pc.AwakeAsync(TimeSpan.FromMinutes(30));
            Check(pc.Shown.Count == 0 && await pc.EndedAsync(), "it never ended");
        });
        await Snooze("a connected service that keeps refusing is asked three times, then it ends", async pc =>
        {
            pc.Reads.Fails = true;
            pc.Clock.Advance(TimeSpan.FromHours(3));
            await pc.SetAsync(Moment);
            await pc.StartAsync();
            await pc.AwakeAsync(TimeSpan.FromMinutes(20));
            Check(pc.Reads.Chats == 3 && await pc.EndedAsync() && pc.Shown.Count == 0, $"{pc.Reads.Chats} reads");
        });
        await Snooze("the passes other snoozes ask for don't use up its tries", async pc =>
        {
            pc.Reads.Fails = true;
            pc.Clock.Advance(TimeSpan.FromHours(3));
            await pc.SetAsync(Moment);
            await pc.StartAsync();
            // Connected long enough to be asked, and others end meanwhile, each with a pass at once.
            await pc.AwakeAsync(TimeSpan.FromMinutes(1.5));
            for (var pass = 0; pass < 10; pass++) await pc.AwakeAsync(TimeSpan.Zero);
            pc.Clock.Advance(TimeSpan.FromSeconds(20));
            await pc.AwakeAsync(TimeSpan.Zero);
            Check(pc.Reads.Chats == 1 && !await pc.EndedAsync(), $"{pc.Reads.Chats} reads within half a minute");
            pc.Reads.Fails = false;
            await pc.AwakeAsync(TimeSpan.FromMinutes(1));
            Check(pc.Shown is [{ Silent: true }] && await pc.EndedAsync());
        });
        await Snooze("a merged one with Instagram, no copy and another service away is read once, at the end of the wait", async pc =>
        {
            foreach (var unread in new[] { 0, 1 })
            {
                using var other = new Missed(message: false, Instagram);
                other.Reads.Chat = other.Reads.Chat with { UnreadCount = unread };
                await other.MergeAsync(other.Reads.Chat, Summary("google-direct:7") with { Network = "Google Messages", AccountId = "google:me" });
                other.Copy = null;
                other.Down = "google-direct:7";
                other.Clock.Advance(TimeSpan.FromHours(3));
                await other.SetAsync(Moment);
                await other.StartAsync();
                await other.AwakeAsync(TimeSpan.FromMinutes(25));
                Check(other.Reads.Chats == 0 && !await other.EndedAsync(), $"unread={unread}: {other.Reads.Chats} reads while it waits");
                await other.AwakeAsync(TimeSpan.FromMinutes(10));
                // Two members, each read once.
                Check(other.Reads.Chats == 2 && other.Shown.Count == unread && await other.EndedAsync(), $"unread={unread}: {other.Reads.Chats} reads, {other.Shown.Count} shown");
            }
        });
        await Snooze("nothing unread is believed only of a service connected for a while, not the moment it is back", async pc =>
        {
            pc.Connected = false;
            pc.Reads.Chat = pc.Reads.Chat with { UnreadCount = 0 };
            pc.Clock.Advance(TimeSpan.FromHours(3));
            await pc.SetAsync(Moment);
            await pc.StartAsync();
            await pc.AwakeAsync(TimeSpan.FromMinutes(5));
            Check(!await pc.EndedAsync(), "an old copy's nothing unread ended it while its service was away");
            // Back, with what arrived meanwhile still to come: a pass is asked for at once.
            pc.Connected = true;
            await pc.AwakeAsync(TimeSpan.Zero);
            await pc.AwakeAsync(TimeSpan.FromSeconds(30));
            Check(!await pc.EndedAsync(), "an old copy's nothing unread ended it as its service came back");
            pc.Reads.Chat = pc.Reads.Chat with { UnreadCount = 2 };
            await pc.AwakeAsync(TimeSpan.FromMinutes(5));
            Check(pc.Shown is [{ Silent: true, Attribution: "Snoozed reminder · 2 unread" }] && await pc.EndedAsync());
            // Nothing arrived: it ends quietly once the service has been back for a while.
            pc.Connected = true;
            pc.Reads.Chat = pc.Reads.Chat with { UnreadCount = 0 };
            await pc.SetAsync(Moment.AddMinutes(1));
            await pc.AwakeAsync(TimeSpan.FromMinutes(5));
            Check(pc.Shown.Count == 1 && await pc.EndedAsync());
        });
        await Snooze("a merged conversation whose members can't be read waits, then is shown", async pc =>
        {
            var merged = await pc.MergeAsync(Summary(Chat), Summary("google-direct:7") with { Network = "Google Messages", AccountId = "google:me" });
            pc.Connected = false;
            pc.Reads.Fails = true;
            pc.Clock.Advance(TimeSpan.FromHours(3));
            await pc.SetAsync(Moment);
            await pc.StartAsync();
            await pc.AwakeAsync(TimeSpan.FromMinutes(5));
            Check(!await pc.EndedAsync(), "ended by the copies from before");
            pc.Connected = true;
            pc.Reads.Fails = false;
            await pc.AwakeAsync(TimeSpan.FromMinutes(5));
            Check(pc.Shown is [{ Silent: true }] && await pc.EndedAsync() && pc.Shown[0].Title == "Synthetic merged person", $"{pc.Shown.Count} shown for {merged}");
        });
        await Snooze("a late Instagram one is judged from this PC's copy, and read only without one", async pc =>
        {
            foreach (var copied in new[] { true, false })
            {
                using var other = new Missed(message: false, Instagram);
                if (!copied) other.Copy = null;
                other.Clock.Advance(TimeSpan.FromHours(3));
                await other.SetAsync(Moment);
                await other.StartAsync();
                await other.AwakeAsync(TimeSpan.FromMinutes(5));
                Check(other.Shown is [{ Silent: true }] && await other.EndedAsync() && other.Reads.Chats == (copied ? 0 : 1) && other.Reads.Histories == 0,
                    $"copied={copied}: {other.Shown.Count} shown, {other.Reads.Chats} reads");
            }
        });
        await Snooze("Instagram is asked once when it refuses, then only this PC's copy is waited for", async pc =>
        {
            foreach (var (late, listed) in new[] { (3.0, true), (3.0, false), (1.2, true), (1.2, false) })
            {
                using var other = new Missed(message: false, Instagram);
                var copy = other.Copy;
                other.Copy = null;
                other.Reads.Fails = true;
                other.Clock.Advance(TimeSpan.FromHours(late));
                await other.SetAsync(Moment);
                await other.StartAsync();
                await other.AwakeAsync(TimeSpan.FromMinutes(10));
                Check(other.Reads.Chats == 1 && !await other.EndedAsync(), $"late={late}: {other.Reads.Chats} reads");
                if (listed) other.Copy = copy;
                await other.AwakeAsync(TimeSpan.FromMinutes(30));
                Check(other.Reads is { Chats: 1, Histories: 0 } && other.Shown.Count == (listed ? 1 : 0) && await other.EndedAsync(),
                    $"late={late} listed={listed}: {other.Shown.Count} shown, {other.Reads.Chats}+{other.Reads.Histories} reads");
            }
        });
        await Snooze("Instagram's history is asked for once when its copy can't say what is unread", async pc =>
        {
            foreach (var (merged, refuses) in new[] { (false, true), (true, true), (true, false) })
            {
                using var other = new Missed(message: false, Instagram);
                // Something is unread, below a line of this account's own.
                other.Copy = other.Reads.Chat = other.Reads.Chat with { Preview = Message("mine", Instagram, Start.AddMinutes(5), "synthetic answer", true) };
                other.Reads.NoHistory = !refuses;
                if (merged)
                {
                    await other.MergeAsync(other.Reads.Chat, Summary("google-direct:7") with { Network = "Google Messages", AccountId = "google:me" });
                    await other.CopiedAsync();
                    other.Down = "google-direct:7";
                }
                other.Clock.Advance(TimeSpan.FromHours(3));
                await other.SetAsync(Moment);
                await other.StartAsync();
                await other.AwakeAsync(TimeSpan.FromMinutes(40));
                Check(other.Reads.Chats == 0 && other.Reads.InstagramHistories == 1 && other.Shown.Count == 0 && await other.EndedAsync(),
                    $"merged={merged} refuses={refuses}: {other.Reads.InstagramHistories} histories, {other.Shown.Count} shown");
            }
            // A copy with nothing unread asks nothing, so the one time is still to come when the service beside it is back.
            using var later = new Missed(message: false, Instagram);
            later.Reads.Chat = later.Reads.Chat with { UnreadCount = 0, Preview = Message("mine", Instagram, Start.AddMinutes(5), "synthetic answer", true) };
            await later.MergeAsync(later.Reads.Chat, Summary("google-direct:7") with { Network = "Google Messages", AccountId = "google:me", Preview = null });
            await later.CopiedAsync();
            later.Down = "google-direct:7";
            later.Clock.Advance(TimeSpan.FromHours(3));
            await later.SetAsync(Moment);
            await later.StartAsync();
            await later.AwakeAsync(TimeSpan.FromMinutes(5));
            Check(later.Reads.Histories == 0 && !await later.EndedAsync(), $"{later.Reads.Histories} histories with nothing unread");
            later.Copy = later.Copy! with { UnreadCount = 1 };
            await later.AwakeAsync(TimeSpan.FromMinutes(1));
            Check(later.Reads.InstagramHistories == 1, $"{later.Reads.InstagramHistories} histories once something is unread");
        });
        await Snooze("a late merged one with Instagram is shown for the member that is unread, without a read", async pc =>
        {
            // The newest line is this account's own, on Instagram; what is unread is below it, on another service.
            var mine = Summary(Instagram) with { Network = "Instagram", AccountId = "instagram:me", LastActivity = Start.AddMinutes(5), Preview = Message("mine", Instagram, Start.AddMinutes(5), "synthetic answer", true) };
            var unread = Summary(Chat) with { UnreadCount = 1, Preview = Message("incoming-9", Chat, Start.AddMinutes(-1), Words, false) };
            await pc.MergeAsync(unread, mine);
            await pc.CopiedAsync();
            pc.Clock.Advance(TimeSpan.FromHours(3));
            await pc.SetAsync(Moment);
            await pc.StartAsync();
            await pc.AwakeAsync(TimeSpan.FromMinutes(5));
            Check(pc.Shown is [{ Silent: true, Preview: Words }] && await pc.EndedAsync() && pc.Reads is { Chats: 0, Histories: 0 },
                $"{pc.Shown.Count} shown, {pc.Reads.Chats}+{pc.Reads.Histories} reads");
        });
        await Snooze("a conversation read privately after its moment ends quietly, and one marked unread still counts", async pc =>
        {
            foreach (var (merged, marked) in new[] { (false, false), (true, false), (false, true) })
            {
                using var other = new Missed(message: false);
                other.Reads.Chat = other.Reads.Chat with { IsMarkedUnread = marked };
                if (merged) await other.MergeAsync(other.Reads.Chat, Summary("google-direct:7") with { Network = "Google Messages", AccountId = "google:me" });
                other.ReadHere.Mark(Chat, other.Reads.Chat.LastActivity!.Value);
                other.Clock.Advance(TimeSpan.FromHours(3));
                await other.SetAsync(Moment);
                await other.StartAsync();
                await other.AwakeAsync(TimeSpan.FromMinutes(5));
                Check(other.Shown.Count == (marked ? 1 : 0) && await other.EndedAsync(), $"merged={merged} marked={marked}: {other.Shown.Count} shown");
            }
        });
        if (failed.Count > 0) throw new Exception($"{failed.Count} missed-reminder checks failed:\n  " + string.Join("\n  ", failed));
    }

    // One PC with one reminder of either kind, set for Moment. AwakeAsync looks every half minute, as the running app does;
    // Away moves the time with nothing looking: the app closed, or the PC asleep.
    private sealed class Missed(bool message, string chat = Chat) : IDisposable
    {
        public readonly Pc Pc = new();
        public readonly Answers Reads = new(Summary(chat) with { UnreadCount = 1, Preview = Message("incoming-1", chat, Start.AddMinutes(-3), Words, false) });
        public readonly ReadHereMarks ReadHere = new();
        public bool Message => message;
        public bool Connected = true;
        // One conversation whose service alone isn't connected.
        public string? Down;
        public ChatSummary? Copy = Summary(chat) with { UnreadCount = 1, Preview = Message("incoming-1", chat, Start.AddMinutes(-3), Words, false) };
        private readonly Snoozes snoozes = new();
        private readonly Preferences preferences = new();
        private MergedConversations? merges;
        private readonly string own = chat;
        private string target = chat;
        private Run? run;
        private NotificationSnoozeService? service;

        public ManualClock Clock => Pc.Clock;
        public FakeWindows Windows => Pc.Windows;
        public List<NotificationContent> Shown => Pc.Presenter.Shown;
        public bool Muted => preferences.Muted;
        public string Id { get; private set; } = "";
        public int Logged(params string[] parts) => Pc.Logged(parts);
        public void CheckLogPrivate() => Pc.CheckLogPrivate();

        // Set, and handed to Windows by a running app.
        public async Task HoldAsync()
        {
            await StartAsync();
            await SetAsync(Moment);
            await LookAsync(TimeSpan.FromSeconds(1));
            Check(Windows.Held.Count == 1, "Windows holds nothing");
            Id = Windows.Held.Keys.Single();
        }

        public async Task<string> MergeAsync(params ChatSummary[] members)
        {
            var saved = new PrivateState(new MemoryState(), Pc.Tokens);
            target = await new MergedConversations(saved).MergeAsync("Synthetic merged person", members);
            // As at a start: known only once they are read.
            merges = new(saved);
            foreach (var member in members) Reads.Members[member.Id] = member.Id == Reads.Chat.Id ? Reads.Chat : member;
            return target;
        }

        // The list has shown each member this run, and the merge's row is made of those copies.
        public async Task CopiedAsync() { await merges!.EnsureLoadedAsync(); merges.Observe(Reads.Members.Values); Copy = merges.Summary(target); }

        // A snooze set or ended anywhere asks for a new schedule, as ObservedChatSnoozes does.
        public async Task SetAsync(DateTimeOffset? at)
        {
            if (message) { await Pc.SetAsync(at); return; }
            await snoozes.SetAsync((await NotificationIdentity.ProfileAsync(Pc.Tokens))!, target, at);
            service?.Reschedule(false);
        }
        public Task EndElsewhereAsync() => message ? Pc.Saved.MarkRemindedAsync("scope-a", own, "incoming-1", Moment) : SetAsync(null);
        public async Task<bool> EndedAsync() => message ? await Pc.Saved.GetAsync("scope-a", own, "incoming-1") is { RemindAt: null } : (await snoozes.ListAsync()).Count == 0;

        public async Task StartAsync()
        {
            if (message) run = Pc.Launch();
            else
            {
                IChatReader reader = merges is null ? Reads : new MergedChatReader(Reads, merges);
                var observer = new NotificationObserver(reader, null!, null!, Pc.Tokens, Pc.Records, Pc.Presenter, Pc.Preferences, merges, readHere: ReadHere);
                service = new(snoozes, reader, observer, Pc.Tokens, merges, Pc.Schedule(), Clock, localChat: _ => Copy, gone: Pc.IsGone, connected: id => Connected && id != Down);
            }
            await LookAsync(TimeSpan.Zero);
        }

        // A quit or a crash: nothing is handed back on the way out.
        public void Quit() { run?.Dispose(); run = null; service = null; }

        public void Away(TimeSpan time, Action? windows = null)
        {
            // Nothing looks while the clock moves: the alarm that comes due meanwhile finds the time already past.
            Clock.Now += time;
            windows?.Invoke();
        }

        public async Task AwakeAsync(TimeSpan time)
        {
            await LookAsync(TimeSpan.Zero);
            for (var left = time; left > TimeSpan.Zero; left -= TimeSpan.FromSeconds(30)) await LookAsync(TimeSpan.FromSeconds(30));
        }

        private async Task LookAsync(TimeSpan by)
        {
            if (run is not null) await Pc.MoveAsync(run, by);
            else { Clock.Advance(by); if (service is not null) await service.DeliverDueAsync(); }
        }

        public NotificationActionRouter Router(bool accountKnown) => new(Pc.Records, Pc.Tokens, null!, null!, Pc.Presenter, snoozes, localPreferences: preferences,
            accountScopes: accountKnown ? null : new UnknownAccount());

        public void Dispose() => Quit();
    }

    // The server not reached yet: whose conversation it is can't be said.
    private sealed class UnknownAccount : INotificationAccountScope
    {
        public Task<string?> ForSourceAsync(ChatSummary source, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
        public Task<string?> ForChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
    }

    private sealed class Preferences : ILocalChatPreferences
    {
        public bool Muted;
        public Task<LocalChatPreferences> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new LocalChatPreferences(Muted: Muted));
        public Task SetAsync(string profile, string chatId, ChatSetting setting, bool value, CancellationToken cancellationToken = default) { Muted = value; return Task.CompletedTask; }
    }

    // The server's answers: a conversation, or its merged members', or a failure. Counts what it is asked.
    private sealed class Answers(ChatSummary chat) : IChatReader
    {
        public ChatSummary Chat = chat;
        public readonly Dictionary<string, ChatSummary> Members = new(StringComparer.Ordinal);
        // Fails: a conversation is refused. A history is too, unless NoHistory: then it has nothing in it.
        public bool Fails, NoHistory;
        public int Chats, Histories, InstagramHistories;
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Chats);
            return Fails ? Task.FromException<ChatSummary>(new IOException("synthetic")) : Task.FromResult(Members.GetValueOrDefault(chatId) ?? Chat);
        }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Histories);
            if (chatId == Instagram) Interlocked.Increment(ref InstagramHistories);
            return NoHistory ? Task.FromResult(new Page<ChatMessage>([], false, null, null)) : Task.FromException<Page<ChatMessage>>(new IOException("synthetic"));
        }
    }
}
