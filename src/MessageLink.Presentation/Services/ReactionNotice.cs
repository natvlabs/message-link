using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

public sealed record ReactionNotice(ChatMessage Target, ChatParticipant Actor, string Preview)
{
    // A replay keeps the event time. Changing back to a previous emoji is a different event.
    public static string Identity(ReactionAddition addition, DateTimeOffset? received) =>
        NotificationIdentity.Hash($"reaction\n{addition.MessageId}\n{addition.ParticipantId}\n{addition.Key}\n{(addition.OccurredAt ?? received)?.UtcTicks}");

    public static bool Timely(ReactionAddition addition, DateTimeOffset now, TimeSpan window, DateTimeOffset? since = null) =>
        addition.OccurredAt is not { } time ||
        time >= now - window && time <= now.AddMinutes(1) && (since is null || time >= since);

    public static async Task<ChatSummary> ChatAsync(RealtimeEvent change, IChatReader reader, CancellationToken token)
    {
        if (change.ReactionChat is { } row && row.Id == change.ChatId)
            return reader is LocalPreferenceChatReader local ? await local.AppliedAsync(row, token) : row;
        return await reader.GetChatAsync(change.ChatId!, token);
    }

    public static async Task<ReactionNotice?> FindAsync(ChatSummary chat, ReactionAddition addition, IMessageSender messages, CancellationToken token)
    {
        if (!ReactionKey.IsEmoji(addition.Key) || string.IsNullOrEmpty(addition.ParticipantId) ||
            chat.Participants.FirstOrDefault(p => p.Id == addition.ParticipantId) is not { IsSelf: false } actor) return null;
        var message = messages is IMessagePeek peek ? await peek.PeekAsync(chat.Id, addition.MessageId, token)
            : LocalPreferenceChatReader.ArchivesHere(chat.Id) ? null : await messages.ResolveMessageAsync(chat.Id, addition.MessageId, token);
        if (message is not { IsOutgoing: true, IsHidden: false, IsDeleted: false } || message.Type is "system" or "scheduled" ||
            message.ChatId != chat.Id || message.Id != addition.MessageId || message.SenderId == actor.Id) return null;
        var about = message.Type != "text" || message.Attachments.Count != 0 || string.IsNullOrWhiteSpace(message.Text)
            ? "your message" : $"“{NotificationObserver.Clip(MessageText.Readable(message), 180)}”";
        return new(message, actor, $"Reacted {addition.Key} to {about}");
    }
}
