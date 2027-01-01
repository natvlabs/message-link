using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

// Who raises a reminder whose moment has come. App: Message Link raises it now (or at its moment, which is near). AlreadyShown: it was
// shown, so it is only ended. LeftToWindows: Message Link can neither take it back nor show it (notifications were not registered this
// run), so it is left as it is, for Windows or a later run. NotSure: Windows may have shown it or dropped it, so it is left as it is and
// asked about again at the next pass.
public enum ReminderHandOff { App, AlreadyShown, LeftToWindows, NotSure }

public enum ReminderScheduleResult { Complete, RetryMissing, RetryAll }

// One per timer. Take the request before reading the rows, so a change during a pass belongs to the
// next pass. After the last timer retry, a change or periodic reread still owes the failed rebuild.
internal sealed class ReminderRefresh
{
    private const int RetryLimit = 20;
    private readonly Lock gate = new();
    // Windows outlives the process. A previous run may have quit before applying the latest settings.
    private bool pending = true, rebuild = true;
    private int retries;

    public bool Requested { get { lock (gate) return pending && retries == 0; } }

    public void Request(bool rebuildAll)
    {
        lock (gate) { pending = true; rebuild |= rebuildAll; retries = 0; }
    }

    public bool TryTake(out bool rebuildAll, bool periodic = false)
    {
        lock (gate)
        {
            rebuildAll = rebuild;
            if (!pending && !periodic) return false;
            pending = rebuild = false;
            return true;
        }
    }

    public void Retry(bool rebuildAll)
    {
        lock (gate)
        {
            rebuild |= rebuildAll;
            if (!pending && retries < RetryLimit) { retries++; pending = true; }
        }
    }
}

/// <summary>
/// Reminders ("Remind me" on a message, and the reminder a snoozed conversation is owed) handed to Windows for their time,
/// so they come on time while Message Link is closed. One Windows may have dropped is raised late by the app, and a second
/// notification for one is silent.
/// </summary>
/// <remarks>
/// <para>The rule. While a reminder is more than <see cref="Lead"/> away, Windows holds it, scheduled under the reminder's
/// record id, and the record says so (<see cref="NotificationRecord.ScheduledFor"/>): that record is the claim-once record
/// every notification already has, so while Windows holds it the app's own delivery finds it claimed and stands down.
/// Within <see cref="Lead"/> of the moment a running Message Link takes it back — removes it from Windows' schedule, marks the
/// record TakenBack — and raises it itself at the moment, with everything the running app knows (the words when they may be
/// shown, Pause, whether a snoozed conversation still has anything unread).</para>
/// <para>A moment that passed while Windows held it. Windows shows a reminder up to <see cref="DeliveryWindow"/> late and drops it
/// after that, as when the PC was off or asleep, and tells nobody which. So Windows is believed to have shown one only on evidence:
/// it is no later than that, it is still in Notification Center, it was clicked (<see cref="Clicked"/>), or another device raised
/// it. Without any, <see cref="TakeBackAsync"/> says NotSure until this PC has been awake for <see cref="Settle"/>, long enough
/// for a click to be saved or another device's word to arrive, and then the app raises it, without a banner as for anything that late
/// (<see cref="NotificationObserver.LiveWindow"/>). One that Windows showed and that was dismissed, or has expired, before Message
/// Link opened more than <see cref="DeliveryWindow"/> late is therefore shown again, silently: a second one is the safer
/// mistake.</para>
/// <para>What that means around a restart. Closed at the moment: Windows shows it; the next start ends it. Started just
/// before it: the first pass takes it back. Started just after: Windows has shown it. Quit inside the last
/// <see cref="Lead"/>, after the app took it back: it comes at the next start, late —
/// nothing is handed back to Windows at quit, because a quit (or a Windows sign-out) is no place for more work, and handing
/// it back would need the record rewritten on the way out. A crash is the same.</para>
/// <para>What Windows shows. Windows keeps a scheduled notification in its own store until it is shown, possibly for days,
/// so a scheduled one never carries the message's words: at most the conversation's name and "Reminder". It follows
/// "Show in notifications" and Pause as they are when it is scheduled, and every change to either (or to notifications
/// being on, or a service being off) builds them again (<see cref="ReconcileAsync"/> with rebuild).</para>
/// <para>Accounts. Signing out of a service removes that service's reminders from Windows; signing back in schedules them
/// again. While an account reconnects, Windows keeps its reminders, with titles hidden under No details. If one comes
/// while that account is still unknown, Windows shows it and the app settles it
/// once the account is back, as any other. Clicking one whose account has changed (signed out while Message Link was closed) goes through the
/// same record checks as every notification, which refuse another connection's record and open nothing of it.</para>
/// </remarks>
public sealed class ReminderSchedule(IScheduledNotifications windows, INotificationStore store, NotificationPreferences preferences,
    TimeProvider? clock = null, Action<string>? log = null)
{
    /// <summary>How long before its moment a running Message Link takes a reminder back from Windows.</summary>
    /// <remarks>Longer than the snooze service's 30-second pass, so a pass always lands inside it.</remarks>
    public static readonly TimeSpan Lead = TimeSpan.FromSeconds(45);
    /// <summary>How late Windows still shows a scheduled notification, as its documentation has it. Later than this it drops it.</summary>
    public static readonly TimeSpan DeliveryWindow = TimeSpan.FromMinutes(5);
    /// <summary>How long this PC has to be awake before what it knows is believed, after being off or asleep.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(90);
    /// <summary>How long a reminder of either kind that this PC can't show is left for another device before it is ended, and how long, with the PC
    /// awake, a snooze that can't be judged keeps trying.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(30);
    private readonly TimeProvider clock = clock ?? TimeProvider.System;
    // Message reminders and snooze reminders reconcile and take back from their own timers; one at a time here.
    private readonly SemaphoreSlim gate = new(1, 1);
    // The reminders NotSure is said of, by id, inside the gate.
    private readonly Dictionary<string, AwakeTime> unsure = new(StringComparer.Ordinal);
    // A settings change reached these while their chat or account was unknown. Rebuild just those
    // when their content becomes available, even on an ordinary reconnect after retries have stopped.
    private readonly HashSet<string> deferred = new(StringComparer.Ordinal);

    public bool IsAvailable => Available();

    public void Log(string line) => log?.Invoke(line);

    // One-way, short and different from the scheduled-send tags, for app.log.
    public static string Tag(string id) => NotificationIdentity.Hash("reminder\n" + id)[..10].ToLowerInvariant();

    /// <summary>
    /// Makes Windows' schedule hold exactly the reminders of one kind that are wanted: every one more than <see cref="Lead"/>
    /// away is scheduled, and a scheduled one of that kind that is no longer wanted (cancelled, changed, delivered, its
    /// account signed out) is removed. <paramref name="rebuild"/> replaces those already scheduled, for a change in what
    /// they should show.
    /// </summary>
    /// <param name="messageReminders">True for "Remind me" reminders, false for snooze reminders. Each kind reconciles only its own.</param>
    /// <param name="wanted">Every reminder of the kind that is still to come, near or far, with what Windows should show.</param>
    /// <param name="owed">
    /// For one not in <paramref name="wanted"/>: whether it is still owed all the same, because the account it belongs to
    /// is not known yet (a service still connecting at a start) rather than signed out. The record still lets us
    /// hide the title or remove a snooze for a service whose notifications were turned off.
    /// </param>
    /// <returns>When Windows refuses an addition, retry only what is missing. When unavailable, retry the whole request.</returns>
    public async Task<ReminderScheduleResult> ReconcileAsync(bool messageReminders, IReadOnlyList<(NotificationContent Content, DateTimeOffset At)> wanted, bool rebuild,
        Func<NotificationRecord, bool>? owed = null, CancellationToken token = default)
    {
        if (!Available()) return ReminderScheduleResult.RetryAll;
        await gate.WaitAsync(token);
        try
        {
            var now = clock.GetUtcNow();
            var pending = windows.Pending().Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            var result = ReminderScheduleResult.Complete;
            // Windows can refuse to remove one reminder, and a record can be unreadable. Leave that one
            // and retry the rebuild, but still apply the privacy change to every other reminder in this pass.
            void Failed(Exception failure)
            {
                result = ReminderScheduleResult.RetryAll;
                log?.Invoke($"reminder reconcile failed kind={Kind(messageReminders)} error={failure.GetType().Name}");
            }
            async Task<bool> ScheduleAsync(NotificationContent content, DateTimeOffset at, bool held)
            {
                try
                {
                    if (await HandOverAsync(content, at, held, messageReminders, now, token)) return true;
                    if (result == ReminderScheduleResult.Complete) result = ReminderScheduleResult.RetryMissing;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception failure) { Failed(failure); }
                return false;
            }
            var ids = wanted.Select(item => item.Content.Record.Id).ToHashSet(StringComparer.Ordinal);
            var enabled = preferences.Enabled;
            // A replacement can fail after removal. Its record still holds the time, even if Windows
            // no longer lists it. Check that it is still owed before trying to hand it back.
            foreach (var id in pending.Union(deferred).ToArray())
            {
                if (enabled && ids.Contains(id)) continue;
                // A reminder of the other kind is the other reconcile's; one with no record can only say it has expired.
                NotificationRecord? record;
                try { record = await ReadAsync(id, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception failure) { Failed(failure); continue; }
                if (record is not null && record.IsReminder != messageReminders) continue;
                var held = pending.Contains(id);
                if (enabled && record is not null && owed?.Invoke(record) == true &&
                    (record.IsReminder || preferences.Options.IsOn(NotificationObserver.ServiceKey(record))))
                {
                    if (record.ScheduledFor is not { } at || at <= now) { deferred.Remove(id); continue; }
                    if (rebuild) deferred.Add(id);
                    // Windows can show this before the account or chat is known again. The record alone is
                    // enough to replace a title without changing the reminder's identity or delivery time.
                    if (!held || rebuild && preferences.Options.Detail == NotificationDetail.None)
                    {
                        var content = NotificationObserver.PrivateReminder(record, at, preferences);
                        await ScheduleAsync(content, at, held);
                    }
                    continue;
                }
                deferred.Remove(id);
                try { if (!held || !windows.Remove(id)) continue; }
                catch (Exception failure) { Failed(failure); continue; }
                try { await ReleaseAsync(id, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception failure) { Failed(failure); continue; }
                log?.Invoke($"reminder unscheduled kind={Kind(messageReminders)} id={Tag(id)} reason={(enabled ? "gone" : "notifications_off")}");
            }
            if (!enabled) return result;
            foreach (var (content, at) in wanted)
            {
                // Near enough that the running app takes it back at its next pass; nothing to hand over now.
                if (at - now <= Lead) continue;
                var held = pending.Contains(content.Record.Id);
                if (held && !rebuild && !deferred.Contains(content.Record.Id)) continue;
                if (await ScheduleAsync(content, at, held)) deferred.Remove(content.Record.Id);
            }
            return result;
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Hands one reminder to Windows now and leaves every other one as it is. For a snooze made where nothing runs the
    /// passes: "Remind me in 1 hour" clicked on a notification while Message Link is closed, in the process Windows starts only
    /// to handle that click and which ends straight after. A running Message Link's next pass reconciles it with the rest. False
    /// when Windows cannot hold reminders here, notifications are off, the moment is too near, or it was shown already.
    /// </summary>
    public async Task<bool> AddAsync(NotificationContent content, DateTimeOffset at, bool messageReminder, CancellationToken token = default)
    {
        if (!Available() || !preferences.Enabled) return false;
        await gate.WaitAsync(token);
        try
        {
            var now = clock.GetUtcNow();
            if (at - now <= Lead) return false;
            var held = windows.Pending().Any(item => item.Id == content.Record.Id);
            return await HandOverAsync(content, at, held, messageReminder, now, token);
        }
        finally { gate.Release(); }
    }

    // Claims the record for Windows and gives Windows the notification, inside the gate. True when Windows holds it.
    private async Task<bool> HandOverAsync(NotificationContent content, DateTimeOffset at, bool held, bool messageReminder, DateTimeOffset now,
        CancellationToken token)
    {
        var id = content.Record.Id;
        if (!await ClaimAsync(content.Record, at, token))
        {
            // Raised by the app already: Windows must not show it a second time.
            if (held && windows.Remove(id)) log?.Invoke($"reminder unscheduled kind={Kind(messageReminder)} id={Tag(id)} reason=already_shown");
            return false;
        }
        // If removal throws, Windows may still hold the original. Keep its claim until we can check.
        if (held) windows.Remove(id);
        try
        {
            windows.Add(content with { Record = content.Record with { ScheduledFor = at, TakenBack = false, CreatedAt = at } }, at);
            if (!held) log?.Invoke($"reminder scheduled kind={Kind(messageReminder)} id={Tag(id)} in_min={(long)(at - now).TotalMinutes}");
            return true;
        }
        catch (Exception failure)
        {
            // Not held by Windows after all, so the app raises it at its moment.
            await ReleaseAsync(id, token);
            log?.Invoke($"reminder schedule failed kind={Kind(messageReminder)} id={Tag(id)} error={failure.GetType().Name}");
            return false;
        }
    }

    /// <summary>
    /// Called by the running app within <see cref="Lead"/> of a reminder's moment, or once it has passed: who raises it.
    /// App means the app does, once, at the moment (its claim-once record now lets it); otherwise it is ended or left.
    /// </summary>
    /// <param name="raisedElsewhere">Another device says it raised this reminder.</param>
    public async Task<ReminderHandOff> TakeBackAsync(string id, DateTimeOffset at, bool messageReminder, bool raisedElsewhere = false, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            if (!NotificationIdentity.IsValidId(id)) return ReminderHandOff.App;
            deferred.Remove(id);
            var record = await ReadAsync(id, token);
            if (Unclaimed(record)) return ReminderHandOff.App;
            if (record is { ScheduledFor: null }) return ReminderHandOff.AlreadyShown;
            // Raising it now would spend its one claim with nothing shown.
            if (!Available()) return ReminderHandOff.LeftToWindows;
            var now = clock.GetUtcNow();
            var late = now - at;
            var held = windows.Remove(id);
            // Still held on time: nobody has shown it, and now only the app will. Gone before its moment: Windows' schedule was cleared.
            var reason = held ? "app_running" : "missing";
            if (late > DeliveryWindow || !held && late >= TimeSpan.Zero)
            {
                if ((late <= DeliveryWindow ? "in_time" : Listed(id) ? "notification_center" : raisedElsewhere ? "other_device" : null) is { } evidence)
                {
                    log?.Invoke($"reminder delivered_by=windows kind={Kind(messageReminder)} id={Tag(id)} late_min={(long)late.TotalMinutes} evidence={evidence}");
                    return Decided(ReminderHandOff.AlreadyShown);
                }
                if (!unsure.TryGetValue(id, out var awake))
                {
                    unsure[id] = awake = new();
                    log?.Invoke($"reminder unconfirmed kind={Kind(messageReminder)} id={Tag(id)} late_min={(long)late.TotalMinutes}");
                }
                if (awake.Look(now) < Settle) return ReminderHandOff.NotSure;
                reason = "not_shown";
            }
            // A click saved since the record was read: it was shown after all.
            if (!await ReleaseAsync(id, token)) return Decided(ReminderHandOff.AlreadyShown);
            log?.Invoke($"reminder unscheduled kind={Kind(messageReminder)} id={Tag(id)} reason={reason}");
            return Decided(ReminderHandOff.App);
        }
        finally { gate.Release(); }

        ReminderHandOff Decided(ReminderHandOff answer) { unsure.Remove(id); return answer; }
    }

    /// <summary>Whether the app may raise the reminder this record is for: nobody has claimed it, or it was taken back from Windows.</summary>
    internal static bool Unclaimed(NotificationRecord? record) => record is null or { ScheduledFor: not null, TakenBack: true };

    /// <summary>The app's claim given back after Windows refused to show the reminder: nothing was shown, so it may be raised again.</summary>
    internal static NotificationRecord? Refused(NotificationRecord? record, DateTimeOffset at) =>
        record is { ScheduledFor: null } ? record with { ScheduledFor = at, TakenBack = true } : record;

    /// <summary>The record after its notification was clicked: one Windows held was shown, so nobody raises it again.</summary>
    internal static NotificationRecord? Clicked(NotificationRecord? record) =>
        record is { ScheduledFor: not null } ? record with { ScheduledFor = null, TakenBack = false } : record;

    public void Delivered(string id, bool messageReminder) =>
        log?.Invoke($"reminder delivered_by=app kind={Kind(messageReminder)} id={Tag(id)}");

    private static string Kind(bool messageReminder) => messageReminder ? "message" : "snooze";

    private bool Available()
    {
        try { return windows.IsAvailable; }
        catch (Exception) { return false; }
    }

    // Not being told is no evidence that Windows showed it.
    private bool Listed(string id)
    {
        try { return windows.IsListed(id); }
        catch (Exception) { return false; }
    }

    private Task<NotificationRecord?> ReadAsync(string id, CancellationToken token) =>
        store.UpdateAsync(id, prior => (prior, prior), token);

    // Windows' claim on the record, made before Windows is given the notification. False when the app has shown it already.
    private Task<bool> ClaimAsync(NotificationRecord record, DateTimeOffset at, CancellationToken token) =>
        store.UpdateAsync(record.Id, prior => prior switch
        {
            null => (record with { ScheduledFor = at, TakenBack = false, CreatedAt = at }, true),
            { ScheduledFor: null } => (prior, false),
            { TakenBack: false } when prior.ScheduledFor == at => (prior, true),
            _ => (prior with { ScheduledFor = at, TakenBack = false, CreatedAt = at }, true),
        }, token);

    // The claim goes back to the app: it raises this reminder itself, once, if its moment comes while it is wanted. False when it was
    // no longer Windows' to give back.
    private Task<bool> ReleaseAsync(string id, CancellationToken token) =>
        store.UpdateAsync(id, prior => prior is { ScheduledFor: not null, TakenBack: false } ? (prior with { TakenBack = true }, true) : (prior, false), token);
}
