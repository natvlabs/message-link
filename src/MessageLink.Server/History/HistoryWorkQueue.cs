namespace MessageLink.Server;

/// <summary>A background read of a conversation, most urgent first. Open is the only one someone asked for.</summary>
internal enum HistoryWork { Open = 0, Arrival = 1, Check = 2, Refresh = 3, CatchUp = 4, Initial = 5, Mirror = 6 }

/// <summary>Why the copy changed, for its log lines.</summary>
internal enum HistoryReason { Open, Event, Arrival, Check, Refresh, CatchUp, Initial, Older, Mutation, Mirror, Receipt }

/// <summary>
/// The background's work, each conversation at the most urgent of what it was asked for, and work put off until a time.
/// A conversation holds at most one read someone asked for (Open, read whatever the budget), one of the server's own
/// (which waits for the budget) and one check (which reads only when the list moved), so the queue is bounded by three
/// times the number of conversations.
/// </summary>
internal sealed class HistoryWorkQueue
{
    // Order: when it was asked for, so work of one urgency goes first come first served (the walk asks for the most
    // recently active first).
    public sealed record Item(string ChatId, HistoryWork Work, int Tries, long NotBefore, long Order = 0);
    private enum Slot { Asked, Own, Check }
    private readonly object gate = new();
    private readonly Dictionary<(string ChatId, Slot Slot), Item> items = new();
    private TaskCompletionSource signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool completed;
    private long order;

    public int Count { get { lock (gate) return items.Count; } }

    public void Add(string chatId, HistoryWork work) => Put(new Item(chatId, work, 0, 0));
    public void Later(string chatId, HistoryWork work, TimeSpan after, int tries = 0) => Put(new Item(chatId, work, tries, Environment.TickCount64 + (long)after.TotalMilliseconds));

    private void Put(Item item)
    {
        TaskCompletionSource wake;
        lock (gate)
        {
            if (completed) return;
            // An asked read takes the place of the server's own read and of a check due no sooner, since it reads the
            // conversation for them. The server's own read due sooner stays apart: merged, it would take the asked
            // read's class and skip the budget, or take the asked read's later time.
            var asked = item.Work == HistoryWork.Open;
            if (asked)
                foreach (var slot in new[] { Slot.Own, Slot.Check })
                {
                    if (items.TryGetValue((item.ChatId, slot), out var other) && other.NotBefore >= item.NotBefore) items.Remove((item.ChatId, slot));
                }
            else if (items.TryGetValue((item.ChatId, Slot.Asked), out var open) && open.NotBefore <= item.NotBefore) return;
            // A check may read nothing, so it never stands in for a read: where the read is due no later, the two are
            // that read, as urgent as one the walk found moved. A read put off past the check keeps its time beside it.
            else if (item.Work == HistoryWork.Check)
            {
                if (items.TryGetValue((item.ChatId, Slot.Own), out var own) && own.NotBefore <= item.NotBefore) item = item with { Work = HistoryWork.Refresh };
            }
            else if (items.TryGetValue((item.ChatId, Slot.Check), out var check) && check.NotBefore >= item.NotBefore)
            {
                items.Remove((item.ChatId, Slot.Check));
                item = WithCheck(item);
            }
            var key = (item.ChatId, SlotOf(item.Work));
            if (items.TryGetValue(key, out var was) && was.Work <= item.Work && was.NotBefore <= item.NotBefore) return;
            // Merged, the work is the more urgent and the time the sooner, with that side's tries: a backed-off retry
            // of more urgent work does not put off work that was due now (it reads the conversation once either way),
            // nor gives it the retry's count.
            var sooner = was is null || item.NotBefore < was.NotBefore ? item : was.NotBefore < item.NotBefore ? was : item with { Tries = Math.Max(was.Tries, item.Tries) };
            items[key] = was is null ? item with { Order = ++order }
                : sooner with { Work = (HistoryWork)Math.Min((int)was.Work, (int)item.Work), Order = was.Order };
            wake = signal;
        }
        wake.TrySetResult();
    }

    private static Slot SlotOf(HistoryWork work) => work switch { HistoryWork.Open => Slot.Asked, HistoryWork.Check => Slot.Check, _ => Slot.Own };

    // The server's own read, taking a check of the same conversation with it.
    private static Item WithCheck(Item own) => own with { Work = (HistoryWork)Math.Min((int)own.Work, (int)HistoryWork.Refresh) };

    /// <summary>Takes away what the conversation still has put off until later, now that it was read: a retry, or a
    /// read the budget did not allow. Work asked for anew is due at once, also merged into one put off, and stays.</summary>
    public void RetirePutOff(string chatId)
    {
        lock (gate)
            foreach (var slot in new[] { Slot.Asked, Slot.Own })
            {
                if (items.TryGetValue((chatId, slot), out var item) && item.NotBefore > 0) items.Remove((chatId, slot));
            }
    }

    public void Complete()
    {
        lock (gate) completed = true;
        signal.TrySetResult();
    }

    public async Task<Item?> TakeAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Task wait;
            lock (gate)
            {
                if (completed) return null;
                var now = Environment.TickCount64;
                var due = items.Values.Where(item => item.NotBefore <= now).OrderBy(item => item.Work).ThenBy(item => item.Order).FirstOrDefault();
                if (due is not null)
                {
                    items.Remove((due.ChatId, SlotOf(due.Work)));
                    // What else the conversation has due is done by this one, the most urgent. Only a check does no
                    // read for another: a read put off that came due meanwhile takes its place.
                    foreach (var slot in new[] { Slot.Own, Slot.Check })
                    {
                        if (!items.TryGetValue((due.ChatId, slot), out var other) || other.NotBefore > now) continue;
                        items.Remove((due.ChatId, slot));
                        if (due.Work == HistoryWork.Check) due = WithCheck(other);
                    }
                    return due;
                }
                if (signal.Task.IsCompleted) signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
                var soonest = items.Count == 0 ? (long?)null : items.Values.Min(item => item.NotBefore) - now;
                wait = soonest is { } delay ? Task.WhenAny(signal.Task, Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, delay)), cancellationToken)) : signal.Task;
            }
            try { await wait.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException) { return null; }
        }
    }
}
