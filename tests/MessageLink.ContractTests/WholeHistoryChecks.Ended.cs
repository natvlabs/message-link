using Microsoft.Data.Sqlite;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using MessageLink.Server;
using MessageLink.Storage;

// An account signed out or removed while its rows are being read: what was read before it ended stays out of the list,
// and every other account's rows, and its own once it is signed in again, stay in.
internal static partial class WholeHistoryChecks
{
    private const string EndedKey = "0123456789abcdef0123456789abcdef";

    /// <summary>
    /// The rows of an account that ends while a read of them is under way are not in the list once the read lands: the
    /// server's first read of the list, before any of them is stored, and a client's read of one.
    /// </summary>
    public static async Task RowsOfEndedAccountAsync()
    {
        await EndedDuringFirstListAsync();
        await EndedDuringClientReadAsync();
        await SignedInAgainAsync();
        Console.WriteLine("PASS An ended account's rows read before it ended and landing after are not in the list, the other accounts' are, and so are its own once it is signed in again");
    }

    private static async Task EndedDuringFirstListAsync()
    {
        string[] added = [.. new[] { "1", "2", "3" }.Select(id => new AccountNamespace(EndedKey).Qualify("messenger:" + id))];
        string[] others = ["messenger:1", new AccountNamespace(new string('f', 32)).Qualify("messenger:1"), "svc:o"];
        await using var rig = EndedRig.Make([.. added, .. others]);
        rig.Reader.HoldList = true;
        rig.History.Start();
        await Within(rig.Reader.Holding.Task, "the first list read, answered and not yet stored");
        foreach (var chat in added) rig.Service.Drop(chat);
        var ended = rig.History.Ended("account-slot", EndedKey);
        // Fixed: nothing signals that the forget is waiting behind the read.
        await Task.Delay(200);
        rig.Reader.Release();
        await Within(ended, "the account's rows forgotten");
        await rig.HoldsAsync(others, "the first list read");
    }

    private static async Task EndedDuringClientReadAsync()
    {
        var chat = new AccountNamespace(EndedKey).Qualify("messenger:1");
        await using var rig = EndedRig.Make([chat, "messenger:1"]);
        rig.History.Start();
        await rig.HoldsAsync([chat, "messenger:1"], "before the account ends");
        rig.Reader.HoldRows = true;
        var asked = rig.History.GetChatAsync(chat);
        await Within(rig.Reader.Holding.Task, "the client's read, answered and not yet kept");
        rig.Service.Drop(chat);
        await Within(rig.History.Ended("account-slot", EndedKey), "the account's rows forgotten");
        rig.Reader.Release();
        await Within(asked, "the client's read");
        await rig.HoldsAsync(["messenger:1"], "a client's read");
    }

    // Signed in again while the forget still waits for a conversation being read: a row listed since is the new
    // sign-in's, and stays; one not listed again goes.
    private static async Task SignedInAgainAsync()
    {
        await using var rig = EndedRig.Make(["messenger:1", "messenger:2", "svc:o"], walkEvery: TimeSpan.FromMilliseconds(50));
        // Listed and never filled, so the forget has one copy to wait for: with two, which goes first is anyone's guess.
        rig.Service.Spam.Add("messenger:1");
        rig.History.Start();
        await rig.HoldsAsync(["messenger:1", "messenger:2", "svc:o"], "before the account ends");
        // The walk has every conversation read again (its mirror check), and which is next depends on when this is set.
        // Only this one's read is held: the forget waits for reads of the account's own conversations, never svc:o's.
        rig.Reader.HoldMessagesOf = "messenger:2";
        await Within(rig.Reader.Holding.Task, "a read of the conversation");
        rig.Service.Drop("messenger:2");
        var ended = rig.History.Ended("messenger", null);
        await rig.ListedAgainAsync();
        // Out of every later read, so the row is there at the end only if the forget left it.
        rig.Service.Drop("messenger:1");
        await rig.ListedAgainAsync();
        Check(!ended.IsCompleted, "the forget did not wait for the conversation's read: " + rig.Log);
        rig.Reader.Release();
        await Within(ended, "the account's rows forgotten");
        await rig.HoldsAsync(["messenger:1", "svc:o"], "signed in again");
    }

    private sealed class EndedRig : IAsyncDisposable
    {
        private readonly string folder = Path.Combine(Path.GetTempPath(), "messages-history-ended-" + Guid.NewGuid().ToString("N"));
        public Service Service { get; } = new();
        public AnsweredReader Reader { get; }
        public ConversationHistory History { get; }
        private readonly List<string> lines = [];
        /// <summary>What the history has logged so far.</summary>
        public string Log { get { lock (lines) return string.Join(" | ", lines); } }

        private EndedRig(IEnumerable<string> chats, TimeSpan walkEvery)
        {
            foreach (var chat in chats) Service.Thread(chat, 2);
            Reader = new(Service);
            History = new(new HistoryDatabase(Path.Combine(folder, "history.db"), new AesProtector()), Reader, Service, null, null, Service, Service, line => { lock (lines) lines.Add(line); }, new Facts(_ => true))
            {
                WalkDelay = walkEvery, WalkEvery = walkEvery, Pace = TimeSpan.Zero, ConfirmAfter = [], AbsenceGrace = TimeSpan.Zero,
            };
        }

        public static EndedRig Make(IEnumerable<string> chats, TimeSpan? walkEvery = null) => new(chats, walkEvery ?? TimeSpan.FromHours(1));

        // A read of the list begun from now has been stored: the third to begin finds the second's rows written.
        public async Task ListedAgainAsync()
        {
            var lists = Reader.Lists;
            await Until(() => Reader.Lists >= lists + 3, "the list read again");
        }

        // The list as a client that starts over is handed it.
        public async Task HoldsAsync(string[] chats, string when)
        {
            // Fixed: nothing signals that no row pass will store a row late.
            await Task.Delay(400);
            var held = (await Within(History.FeedAsync(new()), "the feed")).Rows.Select(row => row.Id).Order(StringComparer.Ordinal).ToArray();
            Check(held.SequenceEqual(chats.Order(StringComparer.Ordinal)), $"{when}: the list holds {held.Length} rows, not the {chats.Length} expected: {string.Join(" ", held)}");
        }

        public async ValueTask DisposeAsync()
        {
            Reader.Release();
            History.Dispose();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { }
            await Task.CompletedTask;
        }
    }

    // The service's reader, whose list pages (HoldList), rows (HoldRows) or one conversation's messages
    // (HoldMessagesOf) wait, already answered, until Release.
    private sealed class AnsweredReader(IChatReader inner) : IChatReader
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool holdList, holdRows;
        private volatile string? holdMessagesOf;
        private int lists;
        public bool HoldList { set => holdList = value; }
        public bool HoldRows { set => holdRows = value; }
        public string? HoldMessagesOf { set => holdMessagesOf = value; }
        /// <summary>How many list pages have been asked for.</summary>
        public int Lists => Volatile.Read(ref lists);
        public TaskCompletionSource Holding { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => released.TrySetResult();

        public async Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref lists);
            var answer = await inner.GetChatsAsync(olderThan, cancellationToken);
            if (holdList) await WaitAsync();
            return answer;
        }

        public async Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            var answer = await inner.GetChatAsync(chatId, cancellationToken);
            if (holdRows) await WaitAsync();
            return answer;
        }

        public async Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            var answer = await inner.GetMessagesAsync(chatId, olderThan, cancellationToken);
            if (chatId == holdMessagesOf) await WaitAsync();
            return answer;
        }

        private Task WaitAsync()
        {
            Holding.TrySetResult();
            return released.Task;
        }
    }
}
