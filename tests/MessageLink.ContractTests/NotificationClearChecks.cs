using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// A message's notification goes once its conversation is read, and every other one stays. Each check shows notifications
// the way the app does (NotificationObserver), publishes the list the way the window does (InboxState), and looks at what
// Notification Center would still hold.
internal static class NotificationClearChecks
{
    private const string Google = "google-direct:c", Voice = "gvoice:0123456789abcdef:c", Messenger = "messenger:c", Instagram = "instagram:c", Hermes = "hermes:c";
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    public static async Task RunAsync()
    {
        await Test("read on the phone, a message's notification goes on every service", async rig =>
        {
            foreach (var id in new[] { Google, Voice, Messenger, Instagram, Hermes })
            {
                var shown = await rig.ArriveAsync(id, "m", rig.At(0));
                await rig.ListAsync(Unread(id, rig.At(0)));
                rig.Clock.Advance(11 * Second);
                await rig.SettleAsync();
                rig.Holds("nothing said it was read", shown);
                // Google's two services say only that nothing is unread; the others say how far reading went.
                await rig.ListAsync(Read(id, rig.At(0)) with { ReadUpTo = id is Google or Voice ? null : rig.At(0) });
                rig.Holds(id + " was read on the phone");
            }
            Check(rig.Lines.Count == 5 && rig.Lines.All(line => line == "notifications cleared read=1"), "the log says how many went, and nothing else: " + string.Join(" | ", rig.Lines));
        });
        await Test("read privately on another device, it goes", async rig =>
        {
            foreach (var id in new[] { Google, Messenger })
            {
                var shown = await rig.ArriveAsync(id, "m", rig.At(0));
                rig.Clock.Advance(11 * Second);
                await rig.ListAsync(Unread(id, rig.At(0)));
                rig.Holds("only the arrival is known", shown);
                rig.Marks.Mark(id, rig.At(0).AddTicks(-1));
                await rig.PublishAsync();
                rig.Holds("read up to just before it", shown);
                rig.Marks.Mark(id, rig.At(0));
                await rig.PublishAsync();
                rig.Holds("read on another device");
            }
        });
        await Test("read in Message Link on this PC, it goes, whether or not its service is told", async rig =>
        {
            await rig.ArriveAsync(Messenger, "m", rig.At(0));
            rig.Clock.Advance(11 * Second);
            await rig.ListAsync(Unread(Messenger, rig.At(0)));
            rig.Reading.Set(ReadService.Messenger, true);
            await rig.OnUiAsync(() => rig.Inbox.ApplyAcknowledgedRead(Messenger, rig.At(0)));
            rig.Holds("read here privately");
            var told = await rig.ArriveAsync(Google, "m", rig.At(0));
            rig.Clock.Advance(11 * Second);
            await rig.ListAsync(Unread(Google, rig.At(0)));
            rig.Reading.Set(ReadService.GoogleMessages, false);
            // The row shows read at once, on this PC's word alone; the notification waits for the service's.
            await rig.OnUiAsync(() => rig.Inbox.ApplyAcknowledgedRead(Google, rig.At(0)));
            rig.Holds("the service has not said so yet", told);
            await rig.ListAsync(Read(Google, rig.At(0)));
            rig.Holds("read here, and its service knows");
        });
        await Test("a busy chat's notifications all go, and another chat's stays", async rig =>
        {
            for (var i = 0; i < 3; i++) await rig.ArriveAsync(Google, "m" + i, rig.At(i));
            var other = await rig.ArriveAsync("google-direct:other", "m", rig.At(1));
            rig.Clock.Advance(11 * Second);
            await rig.ListAsync(Read(Google, rig.At(2)), Unread("google-direct:other", rig.At(1)));
            rig.Holds("three messages in one chat were read", other);
        });
        await Test("a newer unread message's stays while the older one's goes", async rig =>
        {
            await rig.ArriveAsync(Messenger, "older", rig.At(0));
            var newer = await rig.ArriveAsync(Messenger, "newer", rig.At(5));
            rig.Clock.Advance(11 * Second);
            await rig.ListAsync(Unread(Messenger, rig.At(5)) with { ReadUpTo = rig.At(0) });
            rig.Holds("read up to the older one", newer);
            var first = await rig.ArriveAsync(Google, "older", rig.At(0));
            var second = await rig.ArriveAsync(Google, "newer", rig.At(5));
            rig.Clock.Advance(11 * Second);
            await rig.ListAsync(Unread(Google, rig.At(5)));
            rig.Holds("Google can't say how far reading went", newer, first, second);
            rig.Marks.Mark(Google, rig.At(0));
            await rig.PublishAsync();
            rig.Holds("a private read says it", newer, second);
        });
        await Test("a merged chat's notifications go each by its own chat", async rig =>
        {
            ChatSummary a = Unread(Google, rig.At(0)), b = Unread(Messenger, rig.At(1));
            await rig.ListAsync(a, b);
            await rig.OnUiAsync(() => rig.Merges.MergeAsync("Alex", [a, b]));
            await rig.ArriveAsync(Google, "m", rig.At(0));
            var member = await rig.ArriveAsync(Messenger, "m", rig.At(1));
            rig.Clock.Advance(11 * Second);
            await rig.ListAsync(Read(Google, rig.At(0)), b);
            rig.Holds("only the Google Messages side was read", member);
            await rig.ListAsync(Read(Google, rig.At(0)), Read(Messenger, rig.At(1)) with { ReadUpTo = rig.At(1) });
            rig.Holds("both sides were read");
        });
        await Test("a reminder, a reaction, a scheduled message's notice and a test stay", async rig =>
        {
            var chat = rig.Backend.Chat(Messenger, rig.At(0));
            var message = rig.Backend.Message(Messenger, "m", rig.At(0));
            await rig.AskAsync(async () =>
            {
                Check(await rig.Observer.RemindAsync(chat with { Preview = message }, rig.At(0)) == ReminderOutcome.Shown, "a snoozed chat's reminder");
                Check(await rig.Observer.RemindAboutMessageAsync(chat, message, "scope", rig.At(0)) == ReminderOutcome.Shown, "Remind me about this message");
                Check(await rig.Observer.ScheduledHeldAsync(chat, "scheduled"), "a held scheduled message");
                rig.Backend.Message(Messenger, "mine", rig.At(-60), mine: true);
                await rig.Observer.ObserveAsync(new(RealtimeKind.MessageChanged, Messenger, ["mine"], false, ReactionAdds: [new("mine", "p", "👍")]), default);
                var test = new NotificationRecord(NotificationIdentity.Hash("test"), "test", "test", "test", DateTimeOffset.UtcNow, true, true, IsTest: true);
                await rig.Center.ShowMessageAsync(new(test, "Notification test", "", "Message Link"));
            });
            var shown = rig.Center.Ids;
            Check(shown.Length == 5, $"shown={shown.Length}");
            rig.Clock.Advance(11 * Second);
            var read = Read(Messenger, rig.At(30)) with { ReadUpTo = rig.At(30) };
            await rig.ListAsync(read);
            rig.Holds("the chat was read", shown);
            await rig.RestartAsync(read);
            rig.Holds("the chat was read before a start", shown);
        });
        await Test("a notification whose reply is on its way, failed or unknown stays, and so does the result shown in its place", async rig =>
        {
            foreach (var (name, failure) in new (string, Exception?)[] { ("failed", new SendException(false, Sentence.Of("no"))), ("unknown", new SendException(true, Sentence.Of("lost"))), ("on its way", null) })
            {
                var chat = "google-direct:" + name.Replace(' ', '-');
                var shown = await rig.ArriveAsync(chat, "m", rig.At(0));
                rig.Clock.Advance(11 * Second);
                await rig.ListAsync(Unread(chat, rig.At(0)));
                var held = new TaskCompletionSource();
                rig.Backend.Send = async () => { await held.Task; if (failure is not null) throw failure; };
                Task reply = Task.CompletedTask;
                await rig.AskAsync(async () => { reply = rig.Router.HandleAsync(shown, "reply", "synthetic"); await Until(() => rig.Backend.Sends > 0); rig.Backend.Sends = 0; });
                await rig.ListAsync(Read(chat, rig.At(0)));
                rig.Holds(name + ": the reply is on its way", shown);
                await rig.AskAsync(async () => { held.SetResult(); await reply; });
                if (failure is null) { rig.Holds("an accepted reply takes its own away"); continue; }
                await rig.PublishAsync();
                rig.Holds(name + ": the reply's own notice", shown);
                await rig.RestartAsync(Read(chat, rig.At(0)));
                rig.Holds(name + ": the reply's own notice, after a start", shown);
                await rig.Center.RemoveAsync(shown);
            }
        });
        await Test("a result that changes no reply or read state stays, after a start too", async rig =>
        {
            var empty = await rig.ArriveAsync(Google, "m", rig.At(0));
            rig.Clock.Advance(11 * Second);
            await rig.AskAsync(() => rig.Router.HandleAsync(empty, "reply", " "));
            // No conversation preferences to mute it in.
            var mute = await rig.ArriveAsync("google-direct:muted", "m", rig.At(0));
            await rig.AskAsync(() => rig.Router.HandleAsync(mute, "mute", null));
            var old = await rig.ArriveAsync("google-direct:old", "m", rig.At(0));
            rig.Store.Records[old] = rig.Store.Records[old] with { CreatedAt = DateTimeOffset.UtcNow.AddDays(-8) };
            await rig.AskAsync(() => rig.Router.HandleAsync(old, "reply", "synthetic"));
            Check(rig.Center.Results.Count == 3, $"results={rig.Center.Results.Count}");
            rig.Clock.Advance(11 * Second);
            ChatSummary[] read = [Read(Google, rig.At(0)), Read("google-direct:muted", rig.At(0)), Read("google-direct:old", rig.At(0))];
            await rig.ListAsync(read);
            rig.Holds("a reply problem, a mute problem and an expired action", empty, mute, old);
            await rig.RestartAsync(read);
            rig.Holds("the same after a start", empty, mute, old);
        });
        await Test("read while Message Link was closed, it goes after a start; one with no time kept and another account's stay", async rig =>
        {
            await rig.ArriveAsync(Google, "m", rig.At(0));
            // Read privately and answered on the phone: the mark is gone, nothing is unread and the newest line is the account's own.
            await rig.ArriveAsync(Messenger, "m", rig.At(0));
            var older = await rig.ArriveAsync(Hermes, "m", rig.At(0));
            var other = await rig.ArriveAsync(Instagram, "m", rig.At(0));
            rig.Store.Records[older] = rig.Store.Records[older] with { MessageAt = null };
            rig.Store.Records[other] = rig.Store.Records[other] with { Profile = "another" };
            rig.Clock.Advance(11 * Second);
            await rig.RestartAsync(Read(Google, rig.At(0)), Read(Messenger, rig.At(20), mine: true), Read(Hermes, rig.At(0)) with { ReadUpTo = rig.At(0) },
                Read(Instagram, rig.At(0)) with { ReadUpTo = rig.At(0) });
            rig.Holds("the record from before this was kept, and another account's", older, other);
            Check(rig.Asked == 1, $"Windows was asked for its notifications once, not {rig.Asked} times");
            await rig.PublishAsync();
            Check(rig.Asked == 1, "a later list asks nothing more");
        });
        await Test("one shown just before a start still has its ten seconds", async rig =>
        {
            var shown = await rig.ArriveAsync(Google, "m", rig.At(0));
            await rig.RestartAsync(Read(Google, rig.At(0)));
            rig.Holds("it was only just shown", shown);
            rig.Clock.Advance(10 * Second);
            await rig.SettleAsync();
            rig.Holds("ten seconds after it was shown");
        });
        await Test("a list published before the notifications are known still clears them, and Windows is asked again until it answers", async rig =>
        {
            var shown = await rig.ArriveAsync(Google, "m", rig.At(0));
            rig.Clock.Advance(11 * Second);
            rig.AnswersNothing = true;
            await rig.RestartAsync(Read(Google, rig.At(0)));
            rig.Holds("Windows did not say what it holds", shown);
            Check(rig.Asked == 1, $"asked={rig.Asked}");
            rig.AnswersNothing = false;
            await rig.PublishAsync();
            rig.Holds("asked again at the next list");
            Check(rig.Asked == 2, $"asked={rig.Asked}");
            rig.Tokens.Value = null;
            var signedOut = await rig.ArriveAsync(Google, "later", rig.At(1), "credential");
            rig.Clock.Advance(11 * Second);
            await rig.RestartAsync(Read(Google, rig.At(1)));
            rig.Holds("nothing is signed in yet", signedOut);
            Check(rig.Asked == 0, "nor asked for: no notification would be this account's");
            rig.Tokens.Value = "credential";
            await rig.PublishAsync();
            rig.Holds("signed in");
        });
        await Test("one notification or record that can't be read keeps none of the others", async rig =>
        {
            await rig.ArriveAsync(Google, "first", rig.At(0));
            var broken = await rig.ArriveAsync(Google, "broken", rig.At(1));
            await rig.ArriveAsync(Google, "last", rig.At(2));
            rig.Store.Broken.Add(broken);
            rig.Center.AddUnknown("<toast launch=\"action=trayhint\"/>");
            rig.Center.AddUnknown("<toast/>");
            rig.Center.AddUnknown("not a notification");
            rig.Center.AddUnknown(null);
            rig.Clock.Advance(11 * Second);
            await rig.RestartAsync(Read(Google, rig.At(2)));
            rig.Holds("the one whose record can't be read", broken);
            // The one that names no record, as a deleted conversation's notifications are looked for.
            var gone = await rig.ArriveAsync(Messenger, "m", rig.At(0));
            rig.Store.Broken.Clear();
            rig.Observer.LiveIds = rig.LiveIdsAsync;
            await rig.AskAsync(() => rig.Observer.ObserveAsync(new(RealtimeKind.ChatDeleted, Messenger), default));
            Check(!rig.Center.Ids.Contains(gone), "a deleted conversation's notification goes past the tray note's");
        });
        await Test("a first message no service said was read stays", async rig =>
        {
            foreach (var id in new[] { Messenger, Instagram, Hermes })
            {
                var shown = await rig.ArriveAsync(id, "m", rig.At(0));
                rig.Clock.Advance(11 * Second);
                // Nothing unread, as a new chat's row can say before its service counts it, and no word on how far reading went.
                await rig.ListAsync(Read(id, rig.At(0)));
                rig.Holds(id + " says nothing is unread below someone else's line", shown);
                // Hermes answers in a row still holding its question, or the read before it.
                await rig.ListAsync(Read(id, rig.At(-30)) with { ReadUpTo = rig.At(-30) });
                rig.Holds(id + " has an old row", shown);
                await rig.ListAsync(Read(id, rig.At(0)) with { ReadUpTo = rig.At(0).AddTicks(-1) });
                rig.Holds(id + " was read up to just before it", shown);
                // The row's activity is this message's, and its line still the answer before it.
                var row = Read(id, rig.At(0));
                await rig.ListAsync(row with { Preview = row.Preview! with { IsOutgoing = true, Timestamp = rig.At(-30) } });
                rig.Holds(id + " still shows the account's own earlier line", shown);
                await rig.ListAsync(Read(id, rig.At(3), mine: true));
                rig.Holds(id + " was answered elsewhere");
            }
        });
        await Test("read two seconds after it was shown, it goes at ten without another change to the list", async rig =>
        {
            var first = await rig.ArriveAsync(Google, "m", rig.At(0));
            rig.Clock.Advance(2 * Second);
            await rig.ListAsync(Read(Google, rig.At(0)));
            rig.Holds("two seconds", first);
            var second = await rig.ArriveAsync(Google, "n", rig.At(0));
            await rig.PublishAsync();
            rig.Clock.Advance(7.9 * Second);
            await rig.SettleAsync();
            rig.Holds("just under ten seconds", first, second);
            rig.Clock.Advance(0.1 * Second);
            await rig.SettleAsync();
            rig.Holds("ten seconds, and the later one eight", second);
            rig.Clock.Advance(2 * Second);
            await rig.SettleAsync();
            rig.Holds("ten seconds each");
            Check(rig.Clock.Pending == 0 || !rig.Clock.HasTimerDueIn(10 * Second), "nothing is left to look at");
        });
        await Test("at ten seconds it is judged by the list as it is then", async rig =>
        {
            // A late message, sent before the one its row already showed read.
            await rig.ListAsync(Read(Google, rig.At(5)));
            var late = await rig.ArriveAsync(Google, "late", rig.At(1));
            rig.Clock.Advance(Second);
            await rig.PublishAsync();
            rig.Clock.Advance(Second);
            await rig.ListAsync(Unread(Google, rig.At(5)));
            rig.Clock.Advance(9 * Second);
            await rig.SettleAsync();
            rig.Holds("its row says something is unread by then", late);
        });
        await Test("times Google rounds differently within one millisecond still count as read", async rig =>
        {
            var at = DateTimeOffset.FromUnixTimeMilliseconds(rig.At(1).ToUnixTimeMilliseconds());
            await rig.ArriveAsync(Google, "m", at.AddMicroseconds(700));
            rig.Clock.Advance(11 * Second);
            await rig.ListAsync(Read(Google, at.AddMicroseconds(300)));
            rig.Holds("the row's time is 400 microseconds earlier");
            var next = await rig.ArriveAsync(Google, "n", at.AddMilliseconds(1));
            rig.Clock.Advance(11 * Second);
            await rig.PublishAsync();
            rig.Holds("a millisecond later is another message", next);
        });
        await Test("a repeat never brings back one that was read, and a repeated one has its own ten seconds", async rig =>
        {
            rig.Preferences.RepeatInterval = TimeSpan.FromMinutes(15);
            await rig.ArriveAsync(Messenger, "a", rig.At(0));
            var b = await rig.ArriveAsync(Google, "b", rig.At(0));
            rig.Clock.Advance(11 * Second);
            await rig.ListAsync(Unread(Messenger, rig.At(0)) with { ReadUpTo = rig.At(0) }, Unread(Google, rig.At(0)));
            rig.Holds("the first chat was read", b);
            // The service counts something newer that was never shown, so only the removal says this one is done with.
            var newer = await rig.ArriveAsync("messenger:d", "newer", rig.At(1));
            rig.Clock.Advance(TimeSpan.FromMinutes(15));
            var shows = rig.Center.Shows;
            await rig.AskAsync(async () => await rig.Repeats.DeliverDueAsync());
            rig.Holds("the read one is not shown again", b, newer);
            Check(rig.Center.Shows == shows + 2, "the others are");
            await rig.ListAsync(Read(Google, rig.At(0)), Unread("messenger:d", rig.At(1)));
            rig.Holds("the repeat was only just shown", b, newer);
            rig.Clock.Advance(10 * Second);
            await rig.SettleAsync();
            rig.Holds("ten seconds after the repeat", newer);
        });
        await Test("a repeat waiting for a newer message is kept when the older one's notification goes", async rig =>
        {
            rig.Preferences.RepeatInterval = TimeSpan.FromMinutes(15);
            await rig.ArriveAsync(Messenger, "older", rig.At(0));
            var newer = await rig.ArriveAsync(Messenger, "newer", rig.At(5));
            rig.Clock.Advance(11 * Second);
            await rig.ListAsync(Unread(Messenger, rig.At(5)) with { ReadUpTo = rig.At(0) });
            rig.Clock.Advance(TimeSpan.FromMinutes(15));
            await rig.AskAsync(async () => Check(await rig.Repeats.DeliverDueAsync() == 1, "the newer one repeats"));
            rig.Holds("the newer one", newer);
        });
        await Test("a click ends it, whatever is read later", async rig =>
        {
            var shown = await rig.ArriveAsync(Google, "m", rig.At(0));
            rig.Clock.Advance(11 * Second);
            rig.Clear.Forget(shown);
            await rig.ListAsync(Read(Google, rig.At(0)));
            rig.Holds("nothing is taken away for a clicked one", shown);
        });
        await Test("one Windows won't take away stays, and nothing else suffers", async rig =>
        {
            var stuck = await rig.ArriveAsync(Google, "m", rig.At(0));
            await rig.ArriveAsync(Messenger, "m", rig.At(0));
            rig.Center.Stuck.Add(stuck);
            rig.Clock.Advance(11 * Second);
            var badge = 0;
            rig.Inbox.UnreadChatsChanged += (_, _) => badge++;
            await rig.ListAsync(Read(Google, rig.At(0)), Unread(Messenger, rig.At(0)) with { ReadUpTo = rig.At(0) });
            rig.Holds("the one Windows refused to remove", stuck);
            Check(badge > 0 && rig.Inbox.UnreadChatCount == 1, "the badge follows the list");
            Check(rig.Lines.SequenceEqual(["notifications cleared read=1 failed=1 error=IOException"]), string.Join(" | ", rig.Lines));
            // An unreadable record, and one gone, the same.
            var broken = await rig.ArriveAsync("google-direct:broken", "m", rig.At(0));
            rig.Store.Broken.Add(broken);
            var next = await rig.ArriveAsync(Google, "next", rig.At(1));
            rig.Clock.Advance(11 * Second);
            await rig.ListAsync(Unread(Google, rig.At(1)), Read("google-direct:broken", rig.At(0)));
            rig.Holds("later messages still notify", stuck, broken, next);
            await rig.ListAsync(Read(Google, rig.At(1)), Read("google-direct:broken", rig.At(0)));
            rig.Holds("and still go", stuck, broken);
        });
        await Test("a day later nothing is kept to look for", async rig =>
        {
            var shown = await rig.ArriveAsync(Google, "m", rig.At(0));
            rig.Clock.Advance(TimeSpan.FromDays(1) + Second);
            await rig.ListAsync(Read(Google, rig.At(0)));
            rig.Holds("Windows ends it by itself", shown);
        });
    }

    private static async Task Test(string name, Func<Rig, Task> check)
    {
        using var rig = await Rig.CreateAsync();
        await check(rig);
        Check(rig.Backend.Stray == 0, $"{rig.Backend.Stray} questions to a service while nothing was shown or answered");
        Check(rig.Backend.Reads == 0, "a read marker went to a service");
        Console.WriteLine("PASS Notification clearing: " + name);
    }
    private static void Check(bool value, string what) { if (!value) throw new Exception("Notification clearing: " + what); }

    private static ChatSummary Row(string id, DateTimeOffset at, int unread, bool mine) => new(id, "a", "Alex", ServiceTags.Of(id)!.Name, "single", at, unread,
        false, false, false, false, null, Line(id, "newest", at, mine), [], null, null, ChatCapabilities.Unknown, [new("p", "Alex", IsSelf: false)], 2);
    private static ChatSummary Unread(string id, DateTimeOffset at) => Row(id, at, 1, false);
    private static ChatSummary Read(string id, DateTimeOffset at, bool mine = false) => Row(id, at, 0, mine);
    private static ChatMessage Line(string chat, string id, DateTimeOffset at, bool mine) => new(id, chat, mine ? "me" : "p", "Alex", at, id, "Synthetic words", "text",
        mine, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));

    // The app's own parts put together as App.NotificationOptions does, over a Windows and services made up here.
    private sealed class Rig : IDisposable
    {
        private readonly UiThread ui = new();
        private readonly ListedChats list = new();
        private readonly DateTimeOffset start = DateTimeOffset.UtcNow;
        public ManualClock Clock { get; } = new(DateTimeOffset.UtcNow);
        public FakeTokens Tokens { get; } = new("credential");
        public Store Store { get; } = new();
        public Center Center { get; } = new();
        public Backend Backend { get; } = new();
        public PrivateReading Reading { get; } = new();
        public NotificationPreferences Preferences { get; } = new() { RequireUnreadSnapshot = false };
        public List<string> Lines { get; } = [];
        public ReadHereMarks Marks { get; private set; } = null!;
        public MergedConversations Merges { get; private set; } = null!;
        public InboxState Inbox { get; private set; } = null!;
        public NotificationObserver Observer { get; private set; } = null!;
        public NotificationRepeatService Repeats { get; private set; } = null!;
        public NotificationClearService Clear { get; private set; } = null!;
        public NotificationActionRouter Router => new(Store, Tokens, Backend, Backend, Center, new NoSnoozes());
        /// <summary>How often Windows was asked what it holds since the last start, and whether it answers.</summary>
        public int Asked;
        public bool AnswersNothing;

        // Message times are near the real one: a message from before the connection, or from the future, notifies nobody.
        public DateTimeOffset At(double seconds) => start.AddSeconds(seconds);

        public static async Task<Rig> CreateAsync()
        {
            var rig = new Rig();
            await rig.StartAsync();
            return rig;
        }

        private async Task StartAsync()
        {
            Asked = 0;
            Marks = new ReadHereMarks(reading: Reading);
            await ui.Run(() =>
            {
                var state = new PrivateState(new MemoryState(), new FakeTokens("credential"));
                Merges = new MergedConversations(state);
                Inbox = new InboxState(list, state, Merges, readHere: Marks);
                return Task.FromResult(true);
            });
            Observer = new NotificationObserver(Backend, Backend, Backend, Tokens, Store, Center, Preferences, Merges, readHere: Marks);
            await Observer.ObserveAsync(new(RealtimeKind.Connected, ReceivedAt: At(-120)), default);
            Repeats = new NotificationRepeatService(Observer, Backend, Backend, Tokens, Store, Center, Preferences, Merges, Clock, readHere: Marks);
            await ui.Run(async () => { await Inbox.RefreshAsync(announce: false); return true; });
            Clear = new NotificationClearService(Observer, Repeats, Inbox, Marks, Tokens, Store, Center, ui, LiveIdsAsync, Clock, Lines.Add);
            Center.Removed = id => { Clear.Forget(id); Repeats.Forget(id); };
            await ui.Run(() => { Clear.Start(); return Task.FromResult(true); });
            await SettleAsync();
        }

        /// <summary>Message Link closed and started again, its list read before its notifications are looked for.</summary>
        public async Task RestartAsync(params ChatSummary[] rows)
        {
            Stop();
            list.Chats = rows;
            await StartAsync();
        }

        public Task<IReadOnlyCollection<string>?> LiveIdsAsync()
        {
            Interlocked.Increment(ref Asked);
            return Task.FromResult(AnswersNothing ? null : NotificationActivationArguments.ShownIds(Center.Payloads));
        }

        /// <summary>A message arrives and is shown; its record's id.</summary>
        public async Task<string> ArriveAsync(string chat, string message, DateTimeOffset at, string? signedIn = null)
        {
            Backend.Chat(chat, at);
            Backend.Message(chat, message, at);
            var before = Center.Ids;
            var tokens = Tokens.Value;
            if (signedIn is not null) Tokens.Value = signedIn;
            await AskAsync(() => Observer.ObserveAsync(new(RealtimeKind.MessageChanged, chat, [message], true), default));
            Tokens.Value = tokens;
            return Center.Ids.Except(before).Single();
        }

        /// <summary>Something that may ask a service: a message shown, a repeat, an action. Everything else may not.</summary>
        public async Task AskAsync(Func<Task> work)
        {
            Backend.Open = true;
            try { await work(); }
            finally { Backend.Open = false; }
            await SettleAsync();
        }

        public Task ListAsync(params ChatSummary[] rows)
        {
            list.Chats = rows;
            return OnUiAsync(() => Inbox.RefreshAsync(announce: false));
        }
        public Task PublishAsync() => OnUiAsync(Inbox.Publish);
        public Task OnUiAsync(Action work) => OnUiAsync(() => { work(); return Task.CompletedTask; });
        public async Task OnUiAsync(Func<Task> work)
        {
            await Within(ui.Run(async () => { await work(); return true; }));
            await SettleAsync();
        }
        /// <summary>Everything the last change set off is done.</summary>
        public async Task SettleAsync() { await ui.Drain(); await Within(Clear.Settled); }

        public void Holds(string when, params string[] ids)
        {
            var held = Center.Ids;
            Check(held.ToHashSet().SetEquals(ids), $"{when}: {held.Length} notifications are left, {ids.Length} should be ({held.Except(ids).Count()} stayed, {ids.Except(held).Count()} went)");
        }

        private void Stop() { Clear.Dispose(); Repeats.Dispose(); Inbox.Dispose(); }
        public void Dispose() { Stop(); ui.Dispose(); }
    }

    // Notification Center: one notification per record, the latest shown with it.
    private sealed class Center : INotificationPresenter
    {
        private readonly Dictionary<string, string> held = new(StringComparer.Ordinal);
        private readonly List<string?> unknown = [];
        public Action<string>? Removed;
        public HashSet<string> Stuck { get; } = [];
        public List<string> Results { get; } = [];
        public int Shows;
        public string[] Ids { get { lock (held) return [.. held.Keys]; } }
        // The ones that name no record come first, so one that stopped the look would leave every record's.
        public string?[] Payloads { get { lock (held) return [.. unknown, .. held.Values]; } }
        public void AddUnknown(string? payload) { lock (held) unknown.Add(payload); }
        public Task ShowMessageAsync(NotificationContent content) { Shows++; Put(content.Record.Id); return Task.CompletedTask; }
        public Task ShowResultAsync(NotificationRecord record, string status) { Results.Add(status); Put(record.Id); return Task.CompletedTask; }
        public Task RemoveAsync(string id)
        {
            Removed?.Invoke(id);
            lock (held) if (Stuck.Contains(id)) throw new IOException("synthetic"); else held.Remove(id);
            return Task.CompletedTask;
        }
        private void Put(string id)
        {
            lock (held) held[id] = $"<toast launch=\"action=open;id={id}\"><visual><binding template=\"ToastGeneric\"><text>Synthetic &amp; words</text></binding></visual></toast>";
        }
    }

    // Records as the protected files keep them: only under a whole id, and one can fail to open.
    private sealed class Store : INotificationStore
    {
        public Dictionary<string, NotificationRecord> Records { get; } = [];
        public HashSet<string> Broken { get; } = [];
        public async Task<T> UpdateAsync<T>(string id, Func<NotificationRecord?, (NotificationRecord? Record, T Result)> mutation, CancellationToken cancellationToken = default)
        {
            if (!NotificationIdentity.IsValidId(id)) throw new ArgumentException("Not a record's id.");
            await Task.Yield();
            lock (Records)
            {
                if (Broken.Contains(id)) throw new InvalidDataException("synthetic");
                var (record, result) = mutation(Records.GetValueOrDefault(id));
                if (record is null) Records.Remove(id); else Records[id] = record;
                return result;
            }
        }
    }

    // The services, which only a message being shown, a repeat or an action may ask anything.
    private sealed class Backend : IMessageSender, IReadStateWriter, IChatReader
    {
        private readonly Dictionary<string, ChatSummary> chats = [];
        private readonly Dictionary<(string, string), ChatMessage> messages = [];
        public bool Open;
        public int Stray, Reads, Sends;
        public Func<Task> Send { get; set; } = () => Task.CompletedTask;
        public ChatSummary Chat(string id, DateTimeOffset at) => chats[id] = Unread(id, at);
        public ChatMessage Message(string chat, string id, DateTimeOffset at, bool mine = false) => messages[(chat, id)] = Line(chat, id, at, mine);
        private T Answer<T>(T answer) { if (!Open) Interlocked.Increment(ref Stray); return answer; }
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Answer(new SendPermission(true, $"")));
        public async Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) { Sends++; await Send(); return new(chatId, "pending"); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => Task.FromResult(Answer(messages[(chatId, messageId)]));
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Answer(true));
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) { Reads++; return Task.CompletedTask; }
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Answer(chats[chatId]));
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
    private sealed class NoSnoozes : IChatSnoozes
    {
        public Task<DateTimeOffset?> GetAsync(string profile, string chatId, CancellationToken cancellationToken = default) => Task.FromResult<DateTimeOffset?>(null);
        public Task SetAsync(string profile, string chatId, DateTimeOffset? until, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<ChatSnooze>> ListAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<ChatSnooze>>([]);
    }
}
