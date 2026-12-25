using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>
/// Takes a message's notification away once its conversation is read, here or on another device. A reminder, a reaction and what a reply or another
/// action came to stay: only a record with <see cref="NotificationRecord.MessageAt"/> is ever cleared.
/// </summary>
/// <remarks>
/// <para>It asks no messaging service anything and marks nothing read. The list this PC already holds is the only evidence, looked at each time it is
/// published, and a notification it says nothing about stays: one cleared for a message nobody has seen is the worse mistake.</para>
/// <para>What is showing is kept in memory from the moment it is shown. Windows is asked once in a run, for the notifications an earlier run left.</para>
/// <para>The list is read on the interface thread, which owns it. Records and Windows wait their turn on the thread pool.</para>
/// </remarks>
public sealed class NotificationClearService : IDisposable
{
    // One read at once elsewhere still has its time on the screen.
    private static readonly TimeSpan Shown = TimeSpan.FromSeconds(10);
    // As long as Windows keeps one.
    private static readonly TimeSpan Kept = TimeSpan.FromDays(1);

    // A notification showing now. Shown again, it is another one, so a removal under way for the first leaves it.
    private sealed class Held(NotificationRecord record, DateTimeOffset sent, long since)
    {
        public string Id => record.Id;
        public string ChatId => record.ChatId;
        public DateTimeOffset Sent => sent;
        public long Since => since;
    }
    private enum Earlier { Unknown, Asking, Known }

    private readonly NotificationObserver observer;
    private readonly NotificationRepeatService repeats;
    private readonly InboxState inbox;
    private readonly ReadHereMarks? readHere;
    private readonly IAccessTokenStore tokens;
    private readonly INotificationStore store;
    private readonly INotificationPresenter presenter;
    private readonly IUiDispatcher ui;
    private readonly Func<Task<IReadOnlyCollection<string>?>> liveIds;
    private readonly TimeProvider clock;
    private readonly Action<string>? log;
    private readonly LocalAlarm look;
    private readonly Lock gate = new();
    private readonly Dictionary<string, Held> held = new(StringComparer.Ordinal);
    private Earlier earlier;
    private Task work = Task.CompletedTask;
    private bool stopped;

    /// <param name="liveIds">The record ids of the notifications Windows holds for this app; null when it can't say yet.</param>
    /// <param name="log">Given counts and an error's type, never which conversation.</param>
    public NotificationClearService(NotificationObserver observer, NotificationRepeatService repeats, InboxState inbox, ReadHereMarks? readHere,
        IAccessTokenStore tokens, INotificationStore store, INotificationPresenter presenter, IUiDispatcher ui,
        Func<Task<IReadOnlyCollection<string>?>> liveIds, TimeProvider? clock = null, Action<string>? log = null)
    {
        this.observer = observer; this.repeats = repeats; this.inbox = inbox; this.readHere = readHere;
        this.tokens = tokens; this.store = store; this.presenter = presenter; this.ui = ui;
        this.liveIds = liveIds; this.clock = clock ?? TimeProvider.System; this.log = log;
        look = new(this.clock, JudgeAsync, ui);
    }

    /// <summary>Follows what is shown and what is read from here on, and looks for what an earlier run left showing.</summary>
    public void Start()
    {
        observer.Published += Showed;
        repeats.Repeated += Showed;
        inbox.Published += Listed;
        FindEarlier();
    }

    /// <summary>The notification was clicked or taken away: it is no longer this one's to clear.</summary>
    public void Forget(string id) { lock (gate) held.Remove(id); }

    /// <summary>Completes once everything asked for so far is done, a look at ten seconds that has come due included.</summary>
    public Task Settled => SettledAsync();
    private async Task SettledAsync()
    {
        while (true)
        {
            Task now;
            lock (gate) now = work;
            await look.Idle;
            await now;
            lock (gate) if (now == work) return;
        }
    }

    private void Showed(object? sender, NotificationContent content)
    {
        if (content.Record is not { MessageAt: { } sent } record || !NotificationIdentity.IsValidId(record.Id)) return;
        lock (gate) held[record.Id] = new(record, sent, clock.GetTimestamp());
    }

    private void Listed(object? sender, InboxSnapshot snapshot)
    {
        FindEarlier();
        Judge();
    }

    private Task JudgeAsync() { Judge(); return Task.CompletedTask; }

    // On the interface thread. Judged from the rows and marks as they are now, never from what one said before: a service can take a read back.
    private void Judge()
    {
        Held[] showing;
        lock (gate)
        {
            if (stopped || held.Count == 0) return;
            foreach (var old in held.Values.Where(item => clock.GetElapsedTime(item.Since) > Kept).ToArray()) held.Remove(old.Id);
            showing = [.. held.Values];
        }
        var read = new List<Held>();
        TimeSpan? next = null;
        foreach (var chat in showing.GroupBy(item => item.ChatId, StringComparer.Ordinal))
        {
            var row = inbox.FindLoaded(chat.Key);
            var mark = readHere?.Through(chat.Key);
            foreach (var item in chat.Where(item => WasRead(row, mark, item.Sent)))
                if (Shown - clock.GetElapsedTime(item.Since) is var left && left <= TimeSpan.Zero) read.Add(item);
                else if (next is null || left < next) next = left;
        }
        if (next is { } wait) look.WakeAt(clock.GetUtcNow() + wait);
        if (read.Count > 0) Queue(() => ClearAsync(read));
    }

    // Whether the message sent at this time was read: by the shared mark a private read leaves, by how far its service says reading went, or by a row with
    // nothing unread that is at least as new as the message. Google's two services count a message with its row. Elsewhere a row can come before its count, so
    // there the account's own later line has to say it. Google rounds a conversation's time and its message's apart within a millisecond.
    private static bool WasRead(ChatSummary? row, DateTimeOffset? mark, DateTimeOffset sent)
    {
        if (mark >= sent || row?.ReadUpTo >= sent) return true;
        if (row is not { UnreadCount: 0, LastActivity: { } last } || !Reaches(last)) return false;
        return ServiceTags.GoogleMessages.Owns(row.Id) || ServiceTags.GoogleVoice.Owns(row.Id) ||
            row.Preview is { IsOutgoing: true } answer && Reaches(answer.Timestamp);
        bool Reaches(DateTimeOffset at) => at.ToUnixTimeMilliseconds() >= sent.ToUnixTimeMilliseconds();
    }

    // A reply on its way, failed or unknown is the person's to see, whatever is read.
    private static bool Clears(NotificationRecord? record, string? profile) => profile is not null && record is
        { MessageAt: not null, ReplyState: NotificationActionState.None, ReadState: NotificationActionState.None } && record.Profile == profile;

    private async Task ClearAsync(IReadOnlyList<Held> read)
    {
        var profile = await NotificationIdentity.ProfileAsync(tokens);
        int cleared = 0, failed = 0;
        string? error = null;
        foreach (var item in read)
        {
            try
            {
                var record = await store.UpdateAsync(item.Id, prior => (prior, prior));
                // Clicked, or shown again, since it was judged.
                if (!LetGo(item) || !Clears(record, profile)) continue;
                await presenter.RemoveAsync(item.Id);
                cleared++;
            }
            // It stays until Windows ends it, or the next run looks again.
            catch (Exception failure) { LetGo(item); failed++; error = failure.GetType().Name; }
        }
        if (cleared + failed > 0) log?.Invoke($"notifications cleared read={cleared}" + (failed == 0 ? "" : $" failed={failed} error={error}"));
    }
    private bool LetGo(Held item)
    {
        lock (gate) return held.TryGetValue(item.Id, out var current) && current == item && held.Remove(item.Id);
    }

    // The notifications an earlier run left showing, once a run: asked for again only when nothing is signed in yet or Windows could not say.
    private void FindEarlier()
    {
        lock (gate)
        {
            if (earlier != Earlier.Unknown) return;
            earlier = Earlier.Asking;
        }
        Queue(async () =>
        {
            var known = false;
            try { known = await TakeEarlierAsync(); }
            finally { lock (gate) earlier = known ? Earlier.Known : Earlier.Unknown; }
            if (known) await ui.InvokeAsync(JudgeAsync);
        });
    }
    private async Task<bool> TakeEarlierAsync()
    {
        if (await NotificationIdentity.ProfileAsync(tokens) is not { } profile || await liveIds() is not { } live) return false;
        foreach (var id in live.Where(NotificationIdentity.IsValidId))
        {
            try
            {
                var record = await store.UpdateAsync(id, prior => (prior, prior));
                if (!Clears(record, profile)) continue;
                // One shown moments ago, before this started, has its ten seconds too.
                var age = clock.GetUtcNow() - record!.CreatedAt;
                var since = clock.GetTimestamp() - (long)(Math.Clamp(age.TotalSeconds, 0, Shown.TotalSeconds) * clock.TimestampFrequency);
                lock (gate) held.TryAdd(id, new(record, record.MessageAt!.Value, since));
            }
            catch (Exception) { /* Its record can't be read, so nothing says what it is about. The others still go. */ }
        }
        return true;
    }

    private void Queue(Func<Task> step)
    {
        lock (gate)
        {
            if (stopped) return;
            var before = work;
            work = Task.Run(async () =>
            {
                await before;
                try { await step(); }
                catch (Exception failure) { log?.Invoke($"notifications clearing failed error={failure.GetType().Name}"); }
            });
        }
    }

    public void Dispose()
    {
        observer.Published -= Showed;
        repeats.Repeated -= Showed;
        inbox.Published -= Listed;
        look.Dispose();
        lock (gate) { stopped = true; held.Clear(); }
    }
}
