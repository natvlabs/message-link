using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.Presentation.Services;

public enum ReadOutcome { Complete, NothingUnread, Unavailable, Failed }

/// <summary>What marking several conversations read came to, one count per <see cref="ReadOutcome"/>.</summary>
public sealed record ReadCounts(int Complete, int NothingUnread, int Unavailable, int Failed);

/// <summary>
/// Marks a conversation read without opening it, only because the user asked (the console's /read). Each member is
/// marked through its newest incoming message the way a notification's Mark read and an open merged conversation do:
/// through the read router's own <see cref="IReadStateWriter.CanMarkReadAsync"/>, so every backend rule (Instagram
/// spam, an account that is not connected) still holds, with the conversation list shown read while the marker is
/// written and put back if it fails. Nothing is ever retried: a failed or uncertain marker is reported, and the user
/// can ask again.
/// </summary>
/// <remarks>Runs on the interface thread: the list's read bookkeeping is interface state, and every await here
/// resumes on the context it started on.</remarks>
public sealed class ExplicitRead(IReadStateWriter reads, InboxState chats, MergedConversations merges)
{
    /// <summary>
    /// Send read receipt from a row's menu: tells the services of what was read here without them. <paramref name="offered"/> is what
    /// <see cref="InboxState.ReadHereOnly"/> gave as the menu opened, asked again now: one with a newer message since is left out, as the receipt
    /// would say that was read too.
    /// </summary>
    public async Task<ReadOutcome> SendReceiptAsync(ChatSummary row, IReadOnlyList<string> offered, CancellationToken ct = default)
    {
        var ids = chats.ReadHereOnly(row).Intersect(offered, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        if (ids.Count == 0) return ReadOutcome.Unavailable;
        // Only the conversations read here privately: a merged row's other members are not read by this.
        ChatSummary[] members = [.. chats.AllLoadedChats.Where(c => ids.Contains(c.Id)),
            .. merges.UnlistedCalls(row.Id).Where(p => ids.Contains(p.Chat)).Select(p => p.Summary())];
        return await MarkAsync(new ChatTarget(row.Id, row.Title, row.Title, row.Type == "group", members,
            [.. members.Select(m => m.Network).Distinct()], row.LastActivity, false), _ => null, ct);
    }

    // The list's own copy of each conversation, where it has one: a member snapshot can be older than the row the user is looking at.
    private Dictionary<string, ChatSummary> Current()
    {
        var current = new Dictionary<string, ChatSummary>(StringComparer.Ordinal);
        foreach (var chat in chats.AllLoadedChats) current.TryAdd(chat.Id, chat);
        return current;
    }
    private static ChatSummary[] Members(ChatTarget target, Dictionary<string, ChatSummary> current) =>
        [.. target.Members.Select(m => current.GetValueOrDefault(m.Id) ?? m).DistinctBy(m => m.Id).Where(m => !MergedConversations.IsMerged(m.Id))];
    private static bool IsUnread(ChatSummary member) => member.UnreadCount > 0 || member.IsMarkedUnread;

    /// <summary>The services <see cref="MarkAsync"/> would tell if it marked this read now, for a question to name. None when all there is to clear is
    /// kept here: a merged conversation's own Mark unread, or one on a conversation with nothing incoming to mark through.</summary>
    public IReadOnlyList<string> Tells(ChatTarget target, Func<string, ChatMessage?> newestIncoming) =>
        [.. Members(target, Current()).Where(m => IsUnread(m) && Through(m, newestIncoming(m.Id)) is not null).Select(m => m.Network).Distinct(StringComparer.Ordinal)];

    public async Task<ReadOutcome> MarkAsync(ChatTarget target, Func<string, ChatMessage?> newestIncoming, CancellationToken ct = default)
    {
        var current = Current();
        var members = Members(target, current);
        var group = MergedConversations.IsMerged(target.DisplayId) ? merges.Find(target.DisplayId) : null;
        var unread = members.Where(IsUnread).ToArray();
        if (unread.Length == 0 && group?.MarkedUnread != true) return ReadOutcome.NothingUnread;

        int done = 0, unavailable = 0;
        var failed = false;
        foreach (var member in unread)
        {
            ct.ThrowIfCancellationRequested();
            if (Through(member, newestIncoming(member.Id)) is not { } message)
            {
                // Nothing incoming to mark through. A Mark unread set on this PC is still undone here, as reading does.
                if (member.IsMarkedUnread) { chats.ApplyPendingRead(member.Id, null); done++; }
                else unavailable++;
                continue;
            }
            // The row is shown read only up to the activity this marker covers; anything newer stays unread.
            var boundary = ShownUnread.Reach(message, member);
            long attempt = 0;
            var confirmed = false;
            try
            {
                if (!await reads.CanMarkReadAsync(member.Id, ct)) { unavailable++; continue; }
                attempt = chats.ApplyPendingRead(member.Id, boundary);
                await reads.MarkReadAsync(member.Id, message.Id, ct);
                chats.ApplyAcknowledgedRead(member.Id, boundary, attempt);
                confirmed = true; done++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            // One unavailable account does not stop the others being read; the outcome still says it failed.
            catch (Exception) { failed = true; }
            finally { if (!confirmed && attempt != 0) chats.CancelPendingRead(member.Id, boundary, attempt); }
        }

        // A merged conversation's own Mark unread and snooze live in the merge, and end when it is read, as they do when
        // it is read in its window. Only when it is all read, though: a target narrowed to some members (/read all
        // @messenger) leaves them while another member is still unread.
        var marked = members.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var restRead = group is null || group.Members.Where(m => !marked.Contains(m.Id))
            .All(m => (current.GetValueOrDefault(m.Id) ?? m) is { UnreadCount: <= 0, IsMarkedUnread: false });
        if (group is not null && restRead && (done > 0 || unread.Length == 0) && (group.MarkedUnread || group.SnoozedUntil is not null))
        {
            try
            {
                await chats.ApplyMergeSeenAsync(group.Id, members: false);
                if (unread.Length == 0) done++;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { failed = true; }
        }
        return failed ? ReadOutcome.Failed : done > 0 ? ReadOutcome.Complete : ReadOutcome.Unavailable;
    }

    /// <summary>
    /// Marks each conversation read as <see cref="MarkAsync"/> does, one after another: the services' own pacing and
    /// read budgets apply per call, and a burst of markers at once is what they exist to stop. One that fails does not
    /// stop the rest, and none is retried.
    /// </summary>
    public async Task<ReadCounts> MarkAllAsync(IEnumerable<ChatTarget> targets, Func<string, ChatMessage?> newestIncoming, CancellationToken ct = default)
    {
        int complete = 0, nothing = 0, unavailable = 0, failed = 0;
        foreach (var target in targets)
        {
            ct.ThrowIfCancellationRequested();
            ReadOutcome outcome;
            try { outcome = await MarkAsync(target, newestIncoming, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { outcome = ReadOutcome.Failed; }
            switch (outcome)
            {
                case ReadOutcome.Complete: complete++; break;
                case ReadOutcome.NothingUnread: nothing++; break;
                case ReadOutcome.Unavailable: unavailable++; break;
                default: failed++; break;
            }
        }
        return new ReadCounts(complete, nothing, unavailable, failed);
    }

    // The newest incoming message this member can be marked through: what the console has seen, or the list's own last
    // line when that is incoming. A message still being sent from here has no provider id to mark through.
    public static ChatMessage? Through(ChatSummary member, ChatMessage? seen)
    {
        static bool Usable(ChatMessage? m) => m is { IsOutgoing: false, IsHidden: false } &&
            !string.IsNullOrEmpty(m.Id) && !m.Id.StartsWith("local:", StringComparison.Ordinal);
        // A message seen elsewhere must be this member's own; the row's preview is by definition.
        var a = Usable(seen) && seen!.ChatId == member.Id ? seen : null;
        var b = Usable(member.Preview) ? member.Preview : null;
        if (a is null) return b;
        if (b is null) return a;
        return b.Timestamp > a.Timestamp ? b : a;
    }
}
