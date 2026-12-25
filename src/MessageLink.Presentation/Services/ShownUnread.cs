using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>
/// Whether a conversation is shown unread, and how: the one rule the list's rows, every count (taskbar, tray, the Services menu, mlink's header, /top and
/// per-service columns) and the "Still unread" repeats ask, so a read made here, on another device or privately is read in every one of them at once. The
/// Android app keeps the same rule (<c>live/ShownUnread.kt</c>), held to the same table of cases (<c>Fixtures/shown-unread-cases.json</c>).
/// </summary>
/// <param name="Count">The unread count shown: the service's, none once a read here or a read in flight covers the newest activity or the newest message
/// is this account's own, and at least one while marked unread.</param>
/// <param name="Marked">Marked unread (by the service, or by the person on a device).</param>
/// <param name="Counted">Counted among the unread conversations: something shown unread that is not a call record with nothing to do, nor spam unless
/// the view counts spam (mlink counts everything). Muted and archived conversations count.</param>
/// <param name="MayNotify">Something unread besides a mark, in a conversation neither muted, archived nor spam (its merged conversation's mute and archive
/// when it has one): a repeat may say "Still unread". Snoozing is the notifier's own, as it depends on the moment.</param>
/// <param name="Silenced">Muted, archived or spam, so nothing new is announced whatever is unread.</param>
public readonly record struct ShownUnread(int Count, bool Marked, bool Counted, bool MayNotify, bool Silenced)
{
    /// <summary>
    /// The verdict on one conversation.
    /// </summary>
    /// <param name="chat">The service's row, the person's own settings (mute, archive, Mark unread) already laid over it. Calling this again on a row
    /// <see cref="Present"/> made gives the same count; counting a shown row is <see cref="CountsShown"/>.</param>
    /// <param name="readHere">How far the conversation was read privately (<see cref="ReadHereMarks"/>), on any device.</param>
    /// <param name="readLocally">How far a read made here and on its way to the service covers.</param>
    /// <param name="parent">The merged conversation the row belongs to, whose mute and archive are the row's.</param>
    /// <param name="countsSpam">The view counts spam too (mlink's).</param>
    public static ShownUnread Of(ChatSummary chat, DateTimeOffset? readHere = null, DateTimeOffset? readLocally = null, ChatSummary? parent = null,
        bool countsSpam = false)
    {
        // Each read covers everything up to the newest activity it was made at; anything newer is unread as usual. An activity not known is not covered.
        var read = Covers(chat.LastActivity, readHere) || Covers(chat.LastActivity, readLocally);
        var unread = read ? 0 : Math.Max(0, chat.UnreadCount);
        // This account's own newest message shows the row read, but a service that still says unread (Instagram can) keeps its pending repeat.
        var shown = chat.Preview?.IsOutgoing == true ? 0 : unread;
        // Marked unread counts as one unread conversation everywhere until it is read, whatever the service or the newest message says.
        var count = chat.IsMarkedUnread ? Math.Max(1, shown) : shown;
        var silenced = (parent?.IsMuted ?? chat.IsMuted) || chat.IsArchived || parent?.IsArchived == true || chat.IsSpam;
        return new(count, chat.IsMarkedUnread, Counts(count, chat, countsSpam), unread > 0 && !silenced, silenced);
    }

    /// <summary>
    /// Whether a row as shown (<see cref="Present"/>'s, or a merged conversation's, whose count is its members' together) is counted among the unread
    /// conversations. Nothing is worked out again: a merged row's newest message can be this account's own while a member is still unread.
    /// </summary>
    public static bool CountsShown(ChatSummary shown, bool countsSpam = false) => Counts(WithMark(shown), shown, countsSpam);

    /// <summary>The unread a row carries, and at least one while it, or a member of its merged conversation, is marked unread: what a snooze reminder
    /// is owed for (<see cref="NotificationObserver.RemindAsync"/>).</summary>
    public static int WithMark(ChatSummary chat) => Math.Max(chat.UnreadCount, chat.IsMarkedUnread ? 1 : 0);

    private static bool Counts(int count, ChatSummary chat, bool countsSpam) => count > 0 && !IsQuietCall(chat) && (countsSpam || !chat.IsSpam);

    /// <summary>
    /// The row as shown: its unread count the verdict's, and the read watermark (where "New messages" goes) moved up to the read-here mark where the
    /// service says how far reading went.
    /// </summary>
    public static ChatSummary Present(ChatSummary chat, DateTimeOffset? readHere, DateTimeOffset? readLocally)
    {
        var count = Of(chat, readHere, readLocally).Count;
        var readUpTo = chat.ReadUpTo is { } upTo && readHere is { } through && upTo < through ? through : chat.ReadUpTo;
        return count == chat.UnreadCount && readUpTo == chat.ReadUpTo ? chat : chat with { UnreadCount = count, ReadUpTo = readUpTo };
    }

    /// <summary>
    /// How far reading <paramref name="message"/> reaches: through the message itself when the row has yet to name it (history can show a message before
    /// the list does, and the row must not turn unread as it catches up), or null when the row holds newer activity, which waits.
    /// Null for Hermes too: its read state is the server's own, so its row says at once what is read. A reply keeps its first words' time to its end, and
    /// a read shown here through that time would hide the finished reply.
    /// </summary>
    /// <param name="row">The row as it was when the message was picked, so one that arrives meanwhile, unseen, is not covered; null for one not listed.</param>
    /// <param name="newerToo">Take the row's newer activity too, where nothing later would settle it: a reaction, an edit or a hidden line has no message
    /// to be read through.</param>
    public static DateTimeOffset? Reach(ChatMessage message, ChatSummary? row, bool newerToo = false) =>
        HermesThreads.Is(message.ChatId) ? null : row is null || row.LastActivity <= message.Timestamp ? message.Timestamp : newerToo ? row.LastActivity : null;

    /// <summary>Whether a read made at <paramref name="through"/> covers a conversation whose newest activity is <paramref name="activity"/>.</summary>
    public static bool Covers(DateTimeOffset? activity, DateTimeOffset? through) => activity is { } last && through is { } at && last <= at;

    /// <summary>A Voice call record that leaves nothing to do (every call but a missed one; a voicemail is its own kind): listed under Calls alone, never counted.</summary>
    public static bool IsQuietCall(ChatSummary chat) => chat.IsCallHistory && chat.Preview?.CallKind is "incoming" or "outgoing" or "unanswered";
}
