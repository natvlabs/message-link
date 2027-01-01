using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>Delivers the one reminder each snoozed conversation is owed, once its moment arrives.</summary>
/// <remarks>
/// <para>Each snooze still to come is also handed to Windows for its moment (<see cref="ReminderSchedule"/>), so its reminder
/// comes on time while Message Link is closed, whether or not anything is still unread; a running Message Link takes it back just
/// before the moment and raises its own, which knows. Where Windows could not hold it, or dropped it because the PC was off or asleep,
/// it is still delivered once Message Link runs again: the point of snoozing is to be told later, and later has already
/// arrived. Nothing here sends, marks read or otherwise touches an account; a reminder is a local notification about messages
/// already received.</para>
/// <para>A missed one, whose moment is further past than Windows shows one, comes when what this PC knows of the conversation can be from
/// before it was off or asleep. So nothing unread is believed only once every service behind the conversation has been connected
/// for a while, and until then the snooze waits. Something unread is reminded of whatever is connected.</para>
/// <para>What Windows is handed is built from this PC's own copy of each conversation (<paramref name="localChat"/>: the
/// chat list as last shown), never by asking a service. Scheduling runs again on every snooze, Notification options change,
/// Pause, notifications on or off and change of accounts; asking a service each time would be a read per snooze per change, and on
/// Instagram a live request whose limits are undocumented. While a conversation or account is unknown, Windows can still
/// keep its reminder and hide its title. Only the reminder itself, raised by the running app, reads the
/// conversation to know what is unread. A missed one is judged by this PC's copy instead where Instagram is behind it. Only without one, or
/// when it can't say what is unread, is Instagram asked, in one try at most.</para>
/// </remarks>
/// <param name="gone">Whether the server has said it doesn't have a conversation's account
/// (<see cref="IProviderConnectionState.Lacks"/>): Windows then holds no reminder of its snoozes, which stay for when it is back.
/// Null where no server says.</param>
/// <param name="connected">Whether a conversation's service is connected (<see cref="IProviderConnectionState.IsConnected"/>). Null where nothing
/// says: every one is taken to be.</param>
public sealed class NotificationSnoozeService(IChatSnoozes snoozes, IChatReader chats, NotificationObserver observer, IAccessTokenStore tokens, MergedConversations? merges = null,
    ReminderSchedule? windows = null, TimeProvider? clock = null, Func<string, ChatSummary?>? localChat = null, Func<string, bool>? gone = null,
    Func<string, bool>? connected = null)
{
    // Close enough that a reminder lands within half a minute of its moment, cheap enough to run all day: a pass
    // reads one small directory and stops there when nothing is due.
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);
    // The timer's own passes come a little early or late.
    private static readonly TimeSpan Jitter = TimeSpan.FromSeconds(5);
    // How long, with the PC awake, a reminder keeps trying when the conversation cannot be read yet, mostly at a start that has
    // not finished connecting, or its record can't be. After that the snooze is cleared, because a conversation silenced forever
    // is worse than a reminder that never came.
    private static readonly TimeSpan Grace = ReminderSchedule.Grace;
    // How often a snooze later than that asks a connected service that refuses.
    private const int LateReads = 3;
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    // One pass at a time: the timer's, and the one a changed snooze asks for at once.
    private readonly SemaphoreSlim passes = new(1, 1);
    private readonly ReminderRefresh refresh = new();
    private volatile bool started;
    private int hooked;
    // Snoozes whose moment this PC could not show, its notifications or that service's being off (by their reminder's identity). The snooze is every
    // device's: another PC may show it and ends it, so it is not looked at again here, nor raised late when they are turned on.
    private readonly HashSet<string> leftToOthers = new(StringComparer.Ordinal);
    // The snoozes that came due and are not ended yet, by the same identity: how long each has been tried, how long the services behind it have
    // been connected, when it was last judged, how often they refused and whether Instagram has been asked.
    private sealed class Wait { public readonly AwakeTime Tried = new(), Connected = new(); public DateTimeOffset Asked; public int Refusals; public bool InstagramAsked; }
    private readonly Dictionary<string, Wait> waits = new(StringComparer.Ordinal);
    // Those whose look failed, by the same identity: each is logged once.
    private readonly HashSet<string> failed = new(StringComparer.Ordinal);

    // Raised with a conversation's id when its snooze ends, or its moment passes with nothing to show here, so the list can stop showing it as snoozed.
    public event EventHandler<string>? Cleared;

    private volatile string summary = "No conversations are snoozed.";
    // What is waiting and when it comes back; times only, no conversation named.
    public string Summary => summary;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        started = true;
        Hook();
        using var timer = new PeriodicTimer(Interval, time);
        while (!cancellationToken.IsCancellationRequested)
        {
            try { await DeliverDueAsync(cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception) { /* A snooze failure must not stop messaging, and the next pass tries again. */ }
            try { if (!await timer.WaitForNextTickAsync(cancellationToken)) break; }
            catch (OperationCanceledException) { break; }
        }
    }

    /// <summary>
    /// Something that decides what Windows holds has changed: the accounts the server has, or one of them connecting, which can
    /// bring snoozes and costs only this PC's own copies (<paramref name="rebuildAll"/> false), or what a reminder should show
    /// (true). The next pass, at once while running, schedules again.
    /// </summary>
    public void Reschedule(bool rebuildAll)
    {
        refresh.Request(rebuildAll);
        if (started) _ = PassNowAsync();
    }

    /// <summary>
    /// A snooze just made by a notification's "Remind me in 1 hour" (<paramref name="clicked"/>), handed to Windows at once
    /// when no pass will do it: in the process Windows starts only to handle that click while Message Link is closed, where this
    /// service does not run and which ends straight after. Without Windows' schedule (a development copy) it stays as it
    /// was: the reminder comes when Message Link next runs. False when nothing was handed over; while running, always (the
    /// change to the snooze already asks for a pass).
    /// </summary>
    public async Task<bool> HandOffAsync(NotificationRecord clicked, ChatSnooze snooze, CancellationToken cancellationToken = default)
    {
        if (started || windows is null || !windows.IsAvailable) return false;
        var content = await observer.ScheduledSnoozeReminderAsync(clicked, snooze.ChatId, snooze.Until, localChat?.Invoke(snooze.ChatId), cancellationToken);
        return content is not null && await windows.AddAsync(content, snooze.Until, messageReminder: false, cancellationToken);
    }

    // A snooze set or ended anywhere (ObservedChatSnoozes) is followed at once, so Windows never keeps one that was ended.
    private void Hook()
    {
        if (snoozes is not ObservedChatSnoozes observed || Interlocked.Exchange(ref hooked, 1) == 1) return;
        observed.Changed += (_, _) => Reschedule(false);
    }

    private async Task PassNowAsync()
    {
        try { await DeliverDueAsync(); }
        catch (Exception) { /* The timer's pass tries again. */ }
    }

    /// <summary>Reminds every conversation whose moment has come. Returns how many notifications were raised.</summary>
    public async Task<int> DeliverDueAsync(CancellationToken cancellationToken = default)
    {
        Hook();
        await passes.WaitAsync(cancellationToken);
        try { return await PassAsync(cancellationToken); }
        finally { passes.Release(); }
    }

    private async Task<int> PassAsync(CancellationToken cancellationToken)
    {
        var requested = refresh.TryTake(out var rebuild);
        IReadOnlyList<ChatSnooze> all;
        string? profile = null;
        try
        {
            all = await snoozes.ListAsync(cancellationToken);
            if (windows is not null && requested)
            {
                profile = await NotificationIdentity.ProfileAsync(tokens, cancellationToken);
                await ReconcileAsync(all, profile, rebuild, cancellationToken);
            }
        }
        catch
        {
            if (requested) refresh.Retry(rebuild);
            throw;
        }
        var now = time.GetUtcNow();
        var delivered = 0;
        var lead = windows is null ? TimeSpan.Zero : ReminderSchedule.Lead;
        var kept = all.Select(snooze => NotificationObserver.SnoozeReminderId(snooze.Profile, snooze.ChatId, snooze.Until)).ToHashSet(StringComparer.Ordinal);
        leftToOthers.IntersectWith(kept);
        failed.IntersectWith(kept);
        foreach (var ended in waits.Keys.Where(id => !kept.Contains(id)).ToArray()) waits.Remove(ended);
        foreach (var snooze in all)
        {
            if (snooze.Until - lead > now) continue;
            // A snooze belongs to the connection that made it. Another account's is left untouched rather than
            // delivered or deleted: signing back in should find it where it was.
            profile ??= await NotificationIdentity.ProfileAsync(tokens, cancellationToken);
            if (profile is null || snooze.Profile != profile) continue;
            var scheduledId = NotificationObserver.SnoozeReminderId(profile, snooze.ChatId, snooze.Until);
            // One that fails must not keep the others from their moment. It is looked at again at the next pass.
            try
            {
                var late = now - snooze.Until > Grace;
                if (leftToOthers.Contains(scheduledId))
                {
                    if (late) await EndAsync(snooze, cancellationToken);
                    continue;
                }
                if (!waits.TryGetValue(scheduledId, out var wait)) waits[scheduledId] = wait = new();
                // What is behind a merged one. Unreadable, it is asked again at the next pass, and reading the conversation says so too.
                try { if (merges is not null) await merges.EnsureLoadedAsync(); }
                catch (Exception) { }
                // Looked at before the schedule is asked, so its wait and this one run together.
                var current = Connected(snooze.ChatId);
                if (!current) wait.Connected.Reset();
                var settled = connected is null || current && wait.Connected.Look(now) >= ReminderSchedule.Settle;
                if (windows is not null)
                {
                    ReminderHandOff handOff;
                    try { handOff = await windows.TakeBackAsync(scheduledId, snooze.Until, messageReminder: false, token: cancellationToken); }
                    catch (Exception) when (!cancellationToken.IsCancellationRequested)
                    {
                        // Its record can't be read, so nothing says whether it was shown: given up like one that can't be judged.
                        if (snooze.Until > now || wait.Tried.Look(now) < Grace) throw;
                        await EndAsync(snooze, cancellationToken);
                        continue;
                    }
                    if (handOff is ReminderHandOff.LeftToWindows or ReminderHandOff.NotSure) continue;
                    // Shown already, by Windows while Message Link was closed mostly: the snooze is over, and nothing more is raised.
                    if (handOff == ReminderHandOff.AlreadyShown) { await EndAsync(snooze, cancellationToken); continue; }
                    // Taken back: raised here at its moment.
                    if (snooze.Until > now) continue;
                }
                var missed = now - snooze.Until > ReminderSchedule.DeliveryWindow;
                var over = wait.Tried.Look(now) >= Grace;
                ChatSummary? copy = null;
                var mayAsk = true;
                if (missed)
                {
                    var instagram = Sources(snooze.ChatId).Any(LocalPreferenceChatReader.ArchivesHere);
                    if (instagram) copy = Copy(snooze.ChatId);
                    // Instagram has said what it will: only a copy can still tell.
                    if (copy is null && wait.InstagramAsked)
                    {
                        if (over) await EndAsync(snooze, cancellationToken);
                        continue;
                    }
                    // What has just connected may still be catching up. Instagram isn't read again and again for a service beside it that is away.
                    if (!over && !settled && (current || instagram && copy is null)) continue;
                    // A pass another snooze asked for, soon after the last look at this one, isn't another try.
                    if ((now - wait.Asked).Duration() < Interval - Jitter) continue;
                    wait.Asked = now;
                    mayAsk = !wait.InstagramAsked;
                    // A copy with nothing unread is judged as it is.
                    wait.InstagramAsked |= instagram && copy is not { UnreadCount: 0 };
                }
                var judged = true;
                try
                {
                    var chat = copy ?? await chats.GetChatAsync(snooze.ChatId, cancellationToken);
                    switch (await observer.RemindAsync(chat, snooze.Until, cancellationToken, time.GetUtcNow(), mayAsk))
                    {
                        case ReminderOutcome.Shown:
                            delivered++;
                            windows?.Delivered(scheduledId, messageReminder: false);
                            break;
                        case ReminderOutcome.Off when !late:
                            leftToOthers.Add(scheduledId);
                            Cleared?.Invoke(this, snooze.ChatId);
                            continue;
                        case ReminderOutcome.Nothing: judged = !missed || current; break;
                        case ReminderOutcome.NotYet: judged = false; break;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception) { judged = false; }
                if (!judged && !over && !(late && current && ++wait.Refusals >= LateReads)) continue;
                await EndAsync(snooze, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception failure) { if (failed.Add(scheduledId)) windows?.Log($"reminder failed kind=snooze error={failure.GetType().Name}"); }
        }
        Describe(all, now);
        return delivered;
    }

    // The conversations behind a snoozed one: itself, or a merged one's members, none of them while the merges can't be read.
    private IReadOnlyList<string> Sources(string chatId) => merges?.Combined(chatId) == true ? [.. merges.Members(chatId).Select(member => member.Id)] : [chatId];

    // Whether every service behind a conversation is connected, so what is read of it now can be current. A merged one's read hides a member that failed.
    private bool Connected(string chatId) => connected is null || Sources(chatId) is { Count: > 0 } sources && sources.All(connected);

    // This PC's copy of a conversation, once the list has shown all of it: a merged one's member not shown yet has nothing unread, whatever its service says.
    private ChatSummary? Copy(string chatId) =>
        merges?.Combined(chatId) == true && Sources(chatId).Any(id => merges.LastListed(id) is null) ? null : localChat?.Invoke(chatId);

    // Only the snooze that came due. This PC may have been away while another device set the conversation's reminder for later, and then holds the old one
    // until it has heard: both of its rows are ended only where they still say the moment judged here, on the server as well.
    private async Task EndAsync(ChatSnooze snooze, CancellationToken cancellationToken)
    {
        var ended = await snoozes.EndAsync(snooze, cancellationToken);
        if (merges?.Find(snooze.ChatId) is not null) await merges.SetAsync(snooze.ChatId, g => g.SnoozedUntil == snooze.Until ? g with { SnoozedUntil = null } : g);
        if (ended) Cleared?.Invoke(this, snooze.ChatId);
    }

    // Windows' schedule made to match the snoozes of the connection signed in now, each shaped as Windows would show it.
    // An unknown conversation can still have a reminder with Windows. A missing account confirmed by
    // the server cannot. The app still raises any reminder Windows could not schedule.
    private async Task ReconcileAsync(IReadOnlyList<ChatSnooze> all, string? profile, bool rebuild, CancellationToken cancellationToken)
    {
        var wanted = new List<(NotificationContent, DateTimeOffset)>();
        var unknown = new HashSet<string>(StringComparer.Ordinal);
        if (profile is not null)
            foreach (var snooze in all.Where(snooze => snooze.Profile == profile && gone?.Invoke(snooze.ChatId) != true))
            {
                try
                {
                    // This PC's copy only (see the remarks). An unlisted conversation may still be loading.
                    if (localChat?.Invoke(snooze.ChatId) is not { } chat)
                    { unknown.Add(NotificationObserver.SnoozeReminderId(profile, snooze.ChatId, snooze.Until)); continue; }
                    var (content, undecided) = await observer.ScheduledSnoozeReminderAsync(chat, snooze.Until, cancellationToken);
                    if (content is not null) wanted.Add((content, snooze.Until));
                    else if (undecided) unknown.Add(NotificationObserver.SnoozeReminderId(profile, snooze.ChatId, snooze.Until));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception) { unknown.Add(NotificationObserver.SnoozeReminderId(profile, snooze.ChatId, snooze.Until)); }
            }
        try
        {
            var result = await windows!.ReconcileAsync(messageReminders: false, wanted, rebuild, record => unknown.Contains(record.Id), cancellationToken);
            if (unknown.Count > 0 || result != ReminderScheduleResult.Complete) refresh.Retry(rebuild && result == ReminderScheduleResult.RetryAll);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception failure) { refresh.Retry(rebuild); windows!.Log($"reminder reconcile failed kind=snooze error={failure.GetType().Name}"); }
    }

    private void Describe(IReadOnlyList<ChatSnooze> all, DateTimeOffset now)
    {
        var waiting = all.Where(s => s.Until > now).Select(s => s.Until).OrderBy(until => until).ToList();
        summary = waiting.Count == 0 ? "No conversations are snoozed."
            : waiting.Count == 1 ? $"1 conversation snoozed until {waiting[0].ToLocalTime():t}."
            : $"{waiting.Count} conversations snoozed; the next reminder is at {waiting[0].ToLocalTime():t}.";
    }
}
