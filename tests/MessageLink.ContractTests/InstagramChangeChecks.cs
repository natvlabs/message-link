using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Storage;

// An edit, a reaction or an unsend made here, from the router to the server's own copy, on a real Instagram backend
// over a stand-in helper that counts what it is asked. The server reads each change back from what the session
// remembers, so that memory must say what Instagram accepted; and no change may cost Instagram a read. Nothing here
// starts a helper or contacts Instagram.
internal static class InstagramChangeChecks
{
    private const string Account = "a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";
    private const string Self = "1234", Them = "456";

    public static async Task RunAsync()
    {
        await EditStaysAsync();
        await ReactionReachesTheCopyAsync();
        await ReadBegunBeforeAnEditAsync();
        await RefusedEditAsync();
    }

    // An edit stays as it was made through both read-backs, on the server's copy and in what the session answers.
    private static async Task EditStaysAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.OpenAsync();
        await rig.History.EditAsync(rig.Chat, rig.Id("own"), "Old words", "New words");
        await rig.ReadBackAsync();
        Check((await rig.CopyAsync("own")).Text == "New words", "the server's copy went back to the words before the edit");
        Check((await rig.CopyAsync("own")).EditedAt is not null);
        Check(rig.Backend.PeekWholeMessage(rig.Id("own")) is { Text: "New words", EditedAt: not null }, "the session still remembers the words before the edit");
        // An opening drawn from the newest page this connection holds shows them too.
        Check((await rig.Backend.ReadHeldAsync(rig.Chat, DateTimeOffset.MinValue, 50))!.Messages.Single(message => message.Id == rig.Id("own")).Text == "New words",
            "the held page still has the words before the edit");
        Check(rig.Reads == 1 && rig.Asked("ui.editMessage") == 1, $"an edit asked Instagram for {rig.Reads - 1} reads and {rig.Asked("ui.editMessage")} edits");
        // Read again later, the conversation's own page is Instagram's word.
        rig.Words = "Words from Instagram";
        await rig.Backend.GetMessagesAsync(rig.Chat);
        Check(rig.Backend.PeekWholeMessage(rig.Id("own"))!.Text == "Words from Instagram" && rig.Reads == 2);
        Console.WriteLine("PASS An Instagram message edited here keeps its new words through both read-backs, with no read of Instagram");
    }

    // A reaction made here reaches the server's copy, so every device shows it, and can be taken away again; everyone
    // else's stay. One reaction a person: another emoji replaces it.
    private static async Task ReactionReachesTheCopyAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.OpenAsync();
        async Task<string> ShownAsync() => string.Join(" ", (await rig.CopyAsync("own")).Reactions.Select(item => item.Key + (item.ParticipantId == rig.Identity.Person(Self) ? "me" : "them")));
        Check(await ShownAsync() == "👍them");
        await rig.History.ReactAsync(rig.Chat, rig.Id("own"), "❤️", remove: false);
        await rig.ReadBackAsync();
        Check(await ShownAsync() == "👍them ❤️me", "after reacting the copy holds " + await ShownAsync());
        Check((await rig.Backend.GetOptionsAsync(rig.Chat, rig.Id("own"))).RemoveReactions.SequenceEqual(["❤️"]), "the reaction just made can't be taken away");
        await rig.History.ReactAsync(rig.Chat, rig.Id("own"), "👍", remove: false);
        await rig.ReadBackAsync();
        Check(await ShownAsync() == "👍them 👍me", "after another emoji the copy holds " + await ShownAsync());
        await rig.History.ReactAsync(rig.Chat, rig.Id("own"), "👍", remove: true);
        await rig.ReadBackAsync();
        Check(await ShownAsync() == "👍them", "after taking it away the copy holds " + await ShownAsync());
        Check(rig.Reads == 1 && rig.Asked("ui.react") == 3, $"three reactions asked Instagram for {rig.Reads - 1} reads");
        Console.WriteLine("PASS An Instagram reaction made or taken away here reaches the server's copy, with no read of Instagram");
    }

    // A page Instagram was asked for before an edit, and answered after it, has the words from before: it neither
    // answers with them nor puts them back.
    private static async Task ReadBegunBeforeAnEditAsync()
    {
        await using var rig = await Rig.StartAsync();
        await rig.OpenAsync();
        var gate = rig.HoldNextRead();
        var early = rig.Backend.GetMessagesAsync(rig.Chat, rig.Identity.Chat("older"));
        await Within(gate.Asked.Task);
        await rig.Backend.EditAsync(rig.Chat, rig.Id("own"), "Old words", "New words");
        gate.Release.SetResult();
        Check((await Within(early)).Items.Single(message => message.Id == rig.Id("own")).Text == "New words", "a page asked for before the edit answered with the old words");
        Check(rig.Backend.PeekWholeMessage(rig.Id("own"))!.Text == "New words", "a page asked for before the edit put the old words back");
        Check(rig.Reads == 2);
        Console.WriteLine("PASS An Instagram page asked for before an edit and answered after it does not bring the old words back");
    }

    // Refused, or with an outcome nobody knows, an edit changes nothing the session remembers.
    private static async Task RefusedEditAsync()
    {
        foreach (var code in new[] { "chat_not_writable", "connection_failed" })
        {
            await using var rig = await Rig.StartAsync();
            await rig.OpenAsync();
            rig.Refuses = code;
            SendException? refused = null;
            try { await rig.History.EditAsync(rig.Chat, rig.Id("own"), "Old words", "New words"); }
            catch (SendException failure) { refused = failure; }
            Check(refused is not null && refused.OutcomeUnknown == (code == "connection_failed"), code);
            Check(rig.Backend.PeekWholeMessage(rig.Id("own"))!.Text == "Old words" && (await rig.CopyAsync("own")).Text == "Old words" && rig.Reads == 1, code);
        }
        Console.WriteLine("PASS An Instagram edit that was refused or whose outcome is unknown leaves the remembered words as they were");
    }

    // The server's history over the router over one Instagram account, connected to a stand-in helper that holds one
    // conversation of two messages.
    private sealed class Rig : IAsyncDisposable
    {
        internal sealed record Gate(TaskCompletionSource Asked, TaskCompletionSource Release);

        private static readonly TimeSpan[] Confirms = [TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(60)];
        private readonly string root = Path.Combine(Path.GetTempPath(), "messages-instagram-change-" + Guid.NewGuid().ToString("N"));
        private readonly FakeHelper helpers;
        private readonly CountedPeek peek;
        private Gate? held;
        private int confirmed;

        public InstagramBackend Backend { get; }
        public ConversationHistory History { get; }
        public InstagramIdentity Identity { get; } = new(Account);
        public string Chat => Identity.Chat("t1");
        public string Id(string native) => Identity.Message(native);
        // What Instagram's own copy of the message says when it is read, whatever was changed since.
        public string Words { get; set; } = "Old words";
        public string? Refuses { get; set; }
        public int Reads => Asked("ui.messages");
        public int Asked(string method) => helpers.Started.Sum(helper => helper.Asked.Count(asked => asked == method));

        private Rig()
        {
            var protector = new XorProtector();
            Backend = new(protector, new Present(), new InstagramSessionStore(Path.Combine(root, "Instagram"), protector));
            Backend.Helper.Launcher = helpers = new FakeHelper(AnswerAsync);
            var router = new MessagingRouter(new ConversationOwners(null!, null!, null!, null!, Backend, null, _ => { }));
            peek = new(router);
            History = new(new HistoryDatabase(Path.Combine(root, "history.db"), protector), router, router, peek, router, router, router, _ => { }, router)
            {
                WalkDelay = TimeSpan.FromHours(1), Pace = TimeSpan.Zero, ConfirmAfter = Confirms, AbsenceGrace = TimeSpan.Zero,
            };
        }

        public static async Task<Rig> StartAsync()
        {
            var rig = new Rig();
            await rig.Backend.ConnectAsync(new() { ["ds_user_id"] = "101", ["sessionid"] = "synthetic" });
            Check(rig.Backend.IsConnected);
            rig.History.Start();
            await rig.History.Opened;
            return rig;
        }

        private async Task<object?> AnswerAsync(string method, JsonElement parameters, CancellationToken cancellationToken)
        {
            switch (method)
            {
                case "hello": return new { protocol = 2 };
                case "session": return new { accountKey = Account, seqID = 1 };
                case "ui.chats":
                    return new[] { new InstagramChat("t1", "Synthetic", [new(Self, "Me", Self: true), new(Them, "Ann")], null, 2000, false, false, false, false, "inbox") };
                case "ui.messages":
                    // Taken as it was when Instagram was asked, however long the answer waits.
                    var page = new InstagramMessagePage([
                        new("theirs", "t1", Them, "Ann", "Synthetic", 1000, false, Kind: "text"),
                        new("own", "t1", Self, "Me", Words, 2000, true, Reactions: [new("👍", Them)], Kind: "text")], false, null);
                    if (Interlocked.Exchange(ref held, null) is { } gate) { gate.Asked.SetResult(); await gate.Release.Task.WaitAsync(cancellationToken); }
                    return page;
                case "ui.editMessage" or "ui.react" when Refuses is { } code: throw new InvalidOperationException(code);
                default: return new { };
            }
        }

        /// <summary>The next page asked for is answered only once released.</summary>
        public Gate HoldNextRead() => held = new(new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously));

        /// <summary>Opens the conversation, which fills the server's copy with Instagram's newest page.</summary>
        public async Task OpenAsync()
        {
            Check((await History.GetMessagesAsync(Chat)).Items.Count == 2 && Reads == 1, $"the opening read Instagram {Reads} times");
        }

        /// <summary>Waits until a change's read-backs have all been made and written.</summary>
        public async Task ReadBackAsync()
        {
            confirmed += Confirms.Length;
            await Until(() => peek.Whole >= confirmed, "the change's read-backs");
            // Fixed: a read-back is put in the conversation's order a moment after its question is answered, and nothing says so.
            await Task.Delay(20);
            await Within(History.SettledAsync());
        }

        public async Task<ChatMessage> CopyAsync(string native) => (await History.GetMessagesAsync(Chat)).Items.Single(message => message.Id == Id(native));

        public async ValueTask DisposeAsync()
        {
            History.Dispose();
            await Backend.DisposeAsync();
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // The session's memory as the history asks it, each question for a whole copy counted.
    private sealed class CountedPeek(IMessagePeek inner) : IMessagePeek
    {
        private int whole;
        public int Whole => Volatile.Read(ref whole);
        public ValueTask<ChatMessage?> PeekAsync(string chatId, string messageId, CancellationToken cancellationToken = default) => inner.PeekAsync(chatId, messageId, cancellationToken);
        public async ValueTask<ChatMessage?> PeekWholeAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        {
            var found = await inner.PeekWholeAsync(chatId, messageId, cancellationToken);
            Interlocked.Increment(ref whole);
            return found;
        }
        public bool HoldsPartialCopies(string chatId) => inner.HoldsPartialCopies(chatId);
    }

    private sealed class Present : IAppPresence
    {
        bool IAppPresence.Present => true;
        public event Action<bool>? Changed { add { } remove { } }
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at InstagramChangeChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
