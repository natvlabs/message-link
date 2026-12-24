using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// A merged conversation opened on one service while a draft waits under another: the list says "Draft", so the box shows those words, still to go by the
// service the box is on. Looking at them writes nothing; writing in them, or sending them, moves them. Invented conversations, over the memory store.
internal static partial class MergedConversationChecks
{
    private sealed record Kept(string Text, string? ReplyId, string? ReplyPreview);

    // The window's part of a merged conversation: a history, a composer, and the lines between them (ConversationView).
    private sealed class Window : IDisposable
    {
        private readonly Fixture f;
        private readonly Outbox outbox;
        private Task selection = Task.CompletedTask, settled = Task.CompletedTask;
        public ConversationViewModel History { get; }
        public ComposerViewModel Composer { get; }
        public Window(Fixture f, ComposerDrafts drafts)
        {
            this.f = f;
            outbox = new(f.Backend, []);
            History = new(f.Reader, new(), merges: f.Merges);
            Composer = new(f.Backend, outbox, f.Backend, f.State, draftIndex: drafts) { IsLive = true };
            History.SendChatChanged += (_, id) => selection = Composer.SelectAsync(id);
            History.CanChangeAutomaticRoute = () => ConversationViewModel.AutomaticRouteMayMove(Composer.IsReady, Composer.Text.Length > 0 || Composer.IsEditing, Composer.HasReply, false, false);
            History.RouteSettled += (_, _) => settled = History.ShowWaitingDraftAsync(Composer, () => selection);
            Composer.PrepareReplyRouteAsync = async id =>
            {
                if (!History.SelectSendRoute(id)) return false;
                await selection;
                return Composer.ChatId == id;
            };
        }
        public async Task OpenAsync(ChatSummary chat) { await History.OpenAsync(chat); await settled; await selection; }
        public async Task ChooseAsync(string id) { await History.OpenMemberAsync(History.Members.Single(member => member.Id == id)); await selection; }
        // Somewhere else: the draft left is saved as the switch does.
        public async Task LeaveAsync() { await History.OpenAsync(Elsewhere); await Composer.SelectAsync(Elsewhere.Id); }
        public async Task HearAsync(ChatMessage message)
        {
            f.Backend.Rows[message.ChatId].Add(message);
            await History.ApplyEventsAsync(f.Backend, [new(RealtimeKind.MessageChanged, message.ChatId, [message.Id], true)], false, default);
            await selection;
        }
        public void Dispose() { Composer.Dispose(); History.Dispose(); outbox.Dispose(); }
    }

    private static readonly ChatSummary Elsewhere = Chat("google-direct:elsewhere", "Google Messages");

    // Two services of one person, the newest message through Messenger, and a draft saved under each named one by an earlier run.
    private static async Task<(Fixture F, ChatSummary Google, ChatSummary Messenger)> WaitingAsync(string? google, string? messenger = null, string? answers = null)
    {
        var f = new Fixture();
        var a = Chat("google-direct:waits", "Google Messages");
        var b = Chat("messenger:answers", "Messenger");
        f.Backend.Chats = [a, b, Elsewhere];
        f.Backend.Rows[a.Id] = [Message(a.Id, "older", 1)];
        f.Backend.Rows[b.Id] = [Message(b.Id, "newer", 5)];
        f.Backend.Rows[Elsewhere.Id] = [];
        await f.Merges.MergeAsync("Waiting", [a, b]);
        if (google is not null) await f.State.WriteAsync(await ProfileAsync(f), "draft", a.Id, new Kept(google, answers, null));
        if (messenger is not null) await f.State.WriteAsync(await ProfileAsync(f), "draft", b.Id, new Kept(messenger, null, null));
        return (f, a, b);
    }
    private static async Task<string> ProfileAsync(Fixture f) => (await f.State.ProfileAsync())!;
    private static async Task<string?> SavedAsync(Fixture f, ChatSummary chat) => (await f.State.ReadAsync<Kept>(await ProfileAsync(f), "draft", chat.Id))?.Text;

    private static async Task WaitingDraftsAsync()
    {
        await WaitingDraftShowsAsync();
        await WaitingDraftMovesAsync();
        await WaitingDraftGivesWayAsync();
    }

    private static async Task WaitingDraftShowsAsync()
    {
        var (f, a, b) = await WaitingAsync("Words that wait");
        var drafts = new ComposerDrafts();
        await drafts.LoadAsync(f.State, await ProfileAsync(f));
        using var window = new Window(f, drafts);
        await window.OpenAsync(a);
        Check(drafts.For(a.Id) == "Words that wait" && drafts.For(b.Id) is null);
        Check(window.History.SendChatId == b.Id && window.Composer.ChatId == b.Id && window.Composer.Text == "Words that wait");
        // They hold the route they are shown under, as any words in the box do.
        await window.HearAsync(Message(a.Id, "meanwhile", 20));
        Check(window.History.SendChatId == b.Id && window.Composer.Text == "Words that wait");
        await window.HearAsync(Message(b.Id, "after", 30));
        // Looked at and left: nothing written, nothing moved.
        await window.LeaveAsync();
        await window.Composer.FlushDraftsAsync();
        Check(await SavedAsync(f, a) == "Words that wait" && await SavedAsync(f, b) is null && drafts.For(a.Id) == "Words that wait" && drafts.For(b.Id) is null);
        // The person's own choice of service shows that service's own draft.
        await window.OpenAsync(a);
        Check(window.Composer.ChatId == b.Id && window.Composer.Text == "Words that wait");
        await window.ChooseAsync(a.Id);
        Check(window.Composer.ChatId == a.Id && window.Composer.Text == "Words that wait");
        await window.ChooseAsync(b.Id);
        Check(window.Composer.ChatId == b.Id && window.Composer.Text == "" && await SavedAsync(f, a) == "Words that wait");
        // Lines written on the phone: the text box shows them with its own line ends, which is nobody typing.
        (f, a, b) = await WaitingAsync("One line\nand another");
        using (var phone = new Window(f, new ComposerDrafts()))
        {
            await phone.OpenAsync(a);
            phone.Composer.Text = phone.Composer.Text.ReplaceLineEndings("\r");
            Check(await phone.Composer.FlushDraftsAsync() && await SavedAsync(f, a) == "One line\nand another" && await SavedAsync(f, b) is null);
            // Sent, they are gone from the row they came from all the same.
            await phone.Composer.SendOrQueueAsync();
            Check(f.Backend.Sent.Single() == (b.Id, null, "One line\rand another") && await SavedAsync(f, a) is null && await SavedAsync(f, b) is null);
        }
        Console.WriteLine("PASS A merged conversation's box shows the draft its list row shows, under the service it sends with, and looking writes nothing");
    }

    private static async Task WaitingDraftMovesAsync()
    {
        var (f, a, b) = await WaitingAsync("Words that wait");
        var drafts = new ComposerDrafts();
        await drafts.LoadAsync(f.State, await ProfileAsync(f));
        using (var window = new Window(f, drafts))
        {
            await window.OpenAsync(a);
            window.Composer.Text += ", and more";
            Check(await SavedAsync(f, a) == "Words that wait");
            await window.LeaveAsync();
            Check(await SavedAsync(f, b) == "Words that wait, and more" && await SavedAsync(f, a) is null && drafts.For(a.Id) is null && drafts.For(b.Id) == "Words that wait, and more");
        }
        Console.WriteLine("PASS Words written in are the draft of the service the box sends with, and are no longer the other one's");

        // Sent as they are: they go once, by the service on show, and are nobody's draft.
        (f, a, b) = await WaitingAsync("Words that wait");
        using (var window = new Window(f, new ComposerDrafts()))
        {
            await window.OpenAsync(a);
            await window.Composer.SendOrQueueAsync();
            Check(f.Backend.Sent.Single() == (b.Id, null, "Words that wait") && window.Composer.Text == "");
            Check(await SavedAsync(f, a) is null && await SavedAsync(f, b) is null);
            await window.LeaveAsync();
            await window.OpenAsync(a);
            Check(window.Composer.Text == "");
        }
        // On their way out with a photo, or to the schedule: the words handed over are the ones shown, and refused they are the box's own draft.
        (f, a, b) = await WaitingAsync("Words that wait");
        using (var window = new Window(f, new ComposerDrafts()))
        {
            await window.OpenAsync(a);
            using (var words = window.Composer.LeaveWords()) Check(words?.Text == "Words that wait");
            await window.LeaveAsync();
            Check(await SavedAsync(f, b) == "Words that wait" && await SavedAsync(f, a) is null);
        }
        Console.WriteLine("PASS A draft shown from another service is sent or handed over once, by the service on show, and waits nowhere after");
    }

    private static async Task WaitingDraftGivesWayAsync()
    {
        // Both services have one: the box shows the one of the service it sends with, and the other stays saved.
        var (f, a, b) = await WaitingAsync("First service's", "Own words");
        using (var window = new Window(f, new ComposerDrafts()))
        {
            await window.OpenAsync(a);
            Check(window.Composer.ChatId == b.Id && window.Composer.Text == "Own words");
            window.Composer.Text = "";
            await window.LeaveAsync();
            Check(await SavedAsync(f, a) == "First service's" && await SavedAsync(f, b) is null);
            // With its own gone, the other's shows at the next opening.
            await window.OpenAsync(a);
            Check(window.Composer.ChatId == b.Id && window.Composer.Text == "First service's");
        }
        // Words that answer a message go where the message came from, as when Reply was chosen.
        (f, a, b) = await WaitingAsync("An answer", answers: "older");
        using (var window = new Window(f, new ComposerDrafts()))
        {
            await window.OpenAsync(a);
            Check(window.History.SendChatId == a.Id && window.Composer.ChatId == a.Id && window.Composer.Text == "An answer" && window.Composer.ReplyId == "older");
            await window.Composer.SendOrQueueAsync();
            Check(f.Backend.Sent.Single() == (a.Id, "older", "An answer"));
        }
        // Being written in another window: they are that window's.
        (f, a, b) = await WaitingAsync("Words that wait");
        var drafts = new ComposerDrafts();
        using (var other = new Window(f, drafts))
        using (var window = new Window(f, drafts))
        {
            await other.Composer.SelectAsync(a.Id);
            await window.OpenAsync(a);
            Check(other.Composer.Text == "Words that wait" && window.Composer.ChatId == b.Id && window.Composer.Text == "");
        }
        Console.WriteLine("PASS The service's own draft, a reply's own conversation and another window's writing come before a draft waiting elsewhere");
    }
}
