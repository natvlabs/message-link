using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

// Independent of any window, conversation selection or UI outbox. One persisted claim per action.
public sealed class NotificationActionRouter(INotificationStore store, IAccessTokenStore tokens,
    IMessageSender sender, IReadStateWriter reads, INotificationPresenter presenter, IChatSnoozes snoozes, MergedConversations? merges = null,
    ILocalChatPreferences? localPreferences = null, INotificationAccountScope? accountScopes = null,
    // Hands a snooze made here to Windows when Message Link is closed (NotificationSnoozeService.HandOffAsync). Appended.
    NotificationSnoozeService? snoozeReminders = null, IChatReader? chats = null)
{
    /// <summary>
    /// Puts the words of a reply certainly not sent in their conversation's draft, answering whether they are there: otherwise typing them again is the only way back. Set
    /// by a window; null in a process started only for this action. Never for an uncertain outcome: words in a draft read as unsent, and could go twice.
    /// </summary>
    public Func<string, string, Task<bool>>? KeepNotSentWords { get; set; }

    public async Task<NotificationRecord?> OpenAsync(string id)
    {
        if (!NotificationIdentity.IsValidId(id)) return null;
        // Saved before anything below can refuse it: a reminder Windows showed was seen, whatever its click comes to.
        var record = await store.UpdateAsync(id, item => { var clicked = ReminderSchedule.Clicked(item); return (clicked, clicked); });
        if (record is null || record.Version != 1) return null;
        if (!await AccountCurrentAsync(record)) return null;
        var recheckAccount = false;
        // A record saved by an older build may still hold failed reply text, which is cleared here. Notification actions keep
        // their persisted state to prevent duplicate submission, but never the text itself.
        if (record.ReplyText is not null)
        {
            record = await store.UpdateAsync(id, prior =>
            {
                var updated = prior! with { ReplyText = null };
                return (updated, updated);
            });
            recheckAccount = true;
        }
        if (!record.IsTest && record.ReplyState == NotificationActionState.Accepted && record.PendingId is not null)
        {
            try
            {
                var message = await sender.ResolveMessageAsync(record.ChatId, record.PendingId);
                var state = message.Delivery.SendState switch
                { "SUCCESS" => NotificationActionState.Complete, "FAIL_RETRIABLE" or "FAIL_PERMANENT" => NotificationActionState.Failed, _ => NotificationActionState.Accepted };
                record = await store.UpdateAsync(id, prior =>
                {
                    var updated = prior! with { ReplyState = state, ReplyText = null };
                    return (updated, updated);
                });
            }
            catch (Exception) { /* Accepted remains pending when lookup cannot resolve it. */ }
            recheckAccount = true;
        }
        return !recheckAccount || await AccountCurrentAsync(record) ? record : null;
    }
    // One hour, the same from every notification. A snooze button that asked how long would be slower than
    // opening the conversation; choosing the moment is the conversation menu's job.
    public static readonly TimeSpan SnoozeDuration = TimeSpan.FromHours(1);
    // Raised when a notification's Snooze button quiets a conversation, so an open window can show it without
    // waiting for the conversation list to be read again.
    public event EventHandler<ChatSnooze>? Snoozed;
    public event EventHandler<string>? Muted;
    // Raised with each conversation whose own Mark unread a notification's Mark read cleared.
    public event EventHandler<string>? MarkedUnreadCleared;
    public async Task HandleAsync(string id, string action, string? text)
    {
        if (action is not ("reply" or "read" or "snooze" or "mute") || !NotificationIdentity.IsValidId(id)) return;
        var record = await OpenAsync(id);
        if (record is null) return;
        if (DateTimeOffset.UtcNow - record.CreatedAt > TimeSpan.FromDays(7))
        { await ShowUnchangedAsync(record, "This notification action has expired. Open the conversation to continue."); return; }
        if (action == "mute")
        {
            if (record.IsTest) { await presenter.ShowResultAsync(record, "Test mute received. No conversation was changed."); return; }
            var target = await ActionTargetAsync(record.ChatId);
            if (!await AccountCurrentAsync(record)) return;
            // Until turned off, as for one conversation, replacing a timed mute still running.
            if (MergedConversations.IsMerged(target)) await merges!.SetMutedAsync(target, true, null);
            else if (localPreferences is not null) await localPreferences.SetAsync(record.Profile, target, ChatSetting.Muted, true);
            else { await ShowUnchangedAsync(record, "Open the conversation to mute its notifications."); return; }
            Muted?.Invoke(this, target);
            await presenter.RemoveAsync(record.Id);
            return;
        }
        if (action == "snooze")
        {
            // Nothing is sent, read or changed on the account: the conversation is held quiet here, and one
            // reminder is raised when the hour is up.
            if (record.IsTest)
            {
                await presenter.RemoveAsync(record.Id);
                await presenter.ShowResultAsync(record, "Test snooze received. No conversation was changed.");
                return;
            }
            var until = DateTimeOffset.UtcNow + SnoozeDuration;
            var target = await ActionTargetAsync(record.ChatId);
            if (!await AccountCurrentAsync(record)) return;
            await snoozes.SetAsync(record.Profile, target, until);
            if (MergedConversations.IsMerged(target)) await merges!.SetAsync(target, g => g with { SnoozedUntil = until });
            await presenter.RemoveAsync(record.Id);
            Snoozed?.Invoke(this, new(record.Profile, target, until));
            // With Message Link closed nothing else would hand its reminder to Windows before this process ends. The snooze is
            // made whatever happens here; a reminder Windows could not take comes when Message Link next runs.
            if (snoozeReminders is not null)
            {
                try { await snoozeReminders.HandOffAsync(record, new(record.Profile, target, until)); }
                catch (Exception) { /* Left to the next run, as before. */ }
            }
            return;
        }
        if (action == "reply" && (!record.CanReply || string.IsNullOrWhiteSpace(text) || text.Length > 65536))
        { await ShowUnchangedAsync(record, "Reply not sent. Open the conversation to review the message."); return; }
        if (action == "read" && !record.CanRead) return;
        var claimed = await store.UpdateAsync(id, prior =>
        {
            if (prior is null) return (prior, false);
            var state = action == "reply" ? prior.ReplyState : prior.ReadState;
            if (state != NotificationActionState.None) return (prior, false);
            return (action == "reply" ? prior with { ReplyState = NotificationActionState.Working, ReplyText = null }
                : prior with { ReadState = NotificationActionState.Working }, true);
        });
        if (!claimed) return; // A prior process may have dispatched already. Never resubmit.
        record = (await store.UpdateAsync(id, prior => (prior, prior)))!;
        var stateAfter = NotificationActionState.Unknown;
        string result;
        string? pendingId = null;
        var shownAs = record.ChatId;
        try
        {
            // A cold activation must not operate on a newly replaced connection.
            if (!await AccountCurrentAsync(record)) throw new InvalidOperationException("Connection changed.");
            if (record.IsTest)
            {
                stateAfter = NotificationActionState.Complete;
                result = action == "reply" ? "Test reply received. No message was sent." : "Test Mark read received. No chat was changed.";
            }
            else if (action == "read")
            {
                if (!await reads.CanMarkReadAsync(record.ChatId)) throw new InvalidOperationException("Mark read is unavailable.");
                // Found before the read, which can leave the server without its copy of a call: looked up after it, the call would be asked of its service.
                try { shownAs = await ActionTargetAsync(record.ChatId); }
                catch (Exception) { /* The read is the service's own, whatever shows the conversation here. */ }
                if (!await AccountCurrentAsync(record)) throw new InvalidOperationException("Connection changed.");
                await reads.MarkReadAsync(record.ChatId, record.MessageId);
                stateAfter = NotificationActionState.Complete; result = "Marked read through this message.";
            }
            else (stateAfter, result, pendingId) = await SendReplyAsync(record, text!);
        }
        catch (Exception) when (action == "read")
        { result = "Could not confirm Mark read. Open the conversation to check its state."; }
        // Before the send was asked: SendReplyAsync answers for everything from there on.
        catch (Exception)
        { stateAfter = NotificationActionState.Failed; result = await NotSentAsync(record, text); }
        // If this write fails, the Working claim remains. A repeated activation still cannot resend it.
        record = await store.UpdateAsync(id, prior =>
        {
            var updated = action == "reply" ? prior! with { ReplyState = stateAfter, PendingId = pendingId, ReplyText = null }
                : prior! with { ReadState = stateAfter };
            return (updated, updated);
        });
        if (action == "read" && !record.IsTest && stateAfter == NotificationActionState.Complete) await ClearMarkedUnreadAsync(record, shownAs);
        // Success needs no second notification: an accepted reply shows its delivery in the conversation, and a
        // "delivery pending" toast could arrive even after the message had been delivered. Tests and problems still report.
        if (!record.IsTest && stateAfter is NotificationActionState.Accepted or NotificationActionState.Complete)
        { await presenter.RemoveAsync(record.Id); return; }
        await presenter.ShowResultAsync(record, result);
    }
    // A result that leaves the record's states as they were. It stands in the message's place, so reading the conversation must not take it away: the record
    // no longer says it is about a message (NotificationClearService).
    private async Task ShowUnchangedAsync(NotificationRecord record, string status)
    {
        try { await store.UpdateAsync(record.Id, prior => (prior is null ? null : prior with { MessageAt = null }, true)); }
        catch (Exception) { /* The result is shown all the same. A record that can't be written can't be read to clear it either. */ }
        await presenter.ShowResultAsync(record, status);
    }
    // Read as every send's answer is (SendAnswer): one that went with no receipt to read is accepted, one the server or its service never took is not sent, and one whose
    // answer was lost may have gone.
    private async Task<(NotificationActionState State, string Said, string? PendingId)> SendReplyAsync(NotificationRecord record, string words)
    {
        SendAnswer answer;
        try { answer = SendAnswer.Of(record.ChatId, await sender.SendTextAsync(record.ChatId, words), single: true); }
        catch (Exception failure) { answer = SendAnswer.Of(failure); }
        return answer.Kind switch
        {
            SendAnswerKind.Receipt or SendAnswerKind.Accepted => (NotificationActionState.Accepted, "Reply accepted. Delivery is pending.", answer.Receipt?.PendingMessageId),
            SendAnswerKind.Refused => (NotificationActionState.Failed, await NotSentAsync(record, words), null),
            _ => (NotificationActionState.Unknown, "Reply outcome unknown. Open the conversation and check history before sending again.", null),
        };
    }
    private async Task<string> NotSentAsync(NotificationRecord record, string? words) =>
        await KeptAsDraftAsync(record, words) ? "Reply not sent. Your words are in its draft." : "Reply not sent. Open the conversation to try again.";

    // Reading a conversation undoes the person's own Mark unread, as reading it in a window does: the merge's, when one shows it, and that of
    // every conversation shown with it. No conversation is looked up again: from a cold start that can be another request to its service.
    private async Task ClearMarkedUnreadAsync(NotificationRecord record, string shownAs)
    {
        try
        {
            if (record.Profile != await NotificationIdentity.ProfileAsync(tokens)) return;
            if (merges?.Find(shownAs) is { MarkedUnread: true }) await merges.SetAsync(shownAs, g => g with { MarkedUnread = false });
            if (localPreferences is null) return;
            string[] shown = [shownAs, record.ChatId, .. merges?.Members(shownAs).Select(member => member.Id) ?? []];
            await foreach (var id in ConversationPreferences.ClearMarkedUnreadAsync(localPreferences, record.Profile, shown.Distinct(StringComparer.Ordinal)))
                MarkedUnreadCleared?.Invoke(this, id);
        }
        catch (Exception) { /* The service took the read, which stands. The mark stays until the conversation is next read. */ }
    }
    private async Task<string> ActionTargetAsync(string id)
    {
        if (merges is null) return id;
        await merges.EnsureLoadedAsync();
        var display = merges.DisplayId(id);
        if (display != id || chats is null || !merges.MayLinkCall(id)) return display;
        // A notification can start the app before the inbox has loaded either row.
        var call = merges.Source(id) ?? await chats.GetChatAsync(id);
        return merges.VoiceOwner(call) ?? id;
    }

    private async Task<bool> KeptAsDraftAsync(NotificationRecord record, string? words)
    {
        if (KeepNotSentWords is not { } keep || string.IsNullOrWhiteSpace(words)) return false;
        // The draft is filed under the account signed in now: another account's words aren't its to find, in a thread with one id under each.
        try { return await AccountCurrentAsync(record) && await keep(record.ChatId, words); }
        catch (Exception) { return false; }
    }
    private async Task<bool> AccountCurrentAsync(NotificationRecord record) => record.IsTest ||
        record.Profile == await NotificationIdentity.ProfileAsync(tokens) &&
        (accountScopes is null || record.SourceScope is not null && record.SourceScope == await accountScopes.ForChatAsync(record.ChatId));
}
