using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>A picture or clip somebody shared, and the message it came in. <see cref="Key"/> names the picture itself.</summary>
public sealed record SharedMediaItem(string Key, MessageAttachment Attachment, ChatMessage Message, bool IsVideo)
{
    /// <summary>Whether the other draws the same tile. A reaction or a receipt changes the message and not its picture.</summary>
    public bool Draws(SharedMediaItem other) =>
        Key == other.Key && Attachment == other.Attachment && MessageIdentity.Key(Message) == MessageIdentity.Key(other.Message);
}

/// <summary>The items under one heading of the gallery, in the order given.</summary>
public sealed record SharedMediaGroup(string Heading, IReadOnlyList<SharedMediaItem> Items);

/// <summary>What the Media tab of Shared content shows, from the messages read so far.</summary>
public static class SharedMedia
{
    /// <summary>Newest first, each picture once: one sent again, or held twice by a merged conversation, belongs to the
    /// newest message that carries it. A picture nothing identifies can't be asked for, so it is left out.</summary>
    public static IReadOnlyList<SharedMediaItem> Collect(IEnumerable<ChatMessage> messages) =>
        [.. SharedContent.Collect(messages, SharedContentKind.Media)
            .Where(item => Key(item.Attachment!) is not null)
            .DistinctBy(item => Key(item.Attachment!), StringComparer.Ordinal)
            .Select(item => new SharedMediaItem(Key(item.Attachment!)!, item.Attachment!, item.Message, ThreadPhotos.IsVideo(item.Attachment!)))];

    /// <summary>The items under their days' headings, keeping their order.</summary>
    public static IReadOnlyList<SharedMediaGroup> Group(IEnumerable<SharedMediaItem> items, DateTimeOffset now)
    {
        var groups = new List<(string Heading, List<SharedMediaItem> Items)>();
        foreach (var item in items)
        {
            var heading = PhotoGalleryGrouping.Heading(item.Message.Timestamp, now);
            if (groups.Count == 0 || groups[^1].Heading != heading) groups.Add((heading, []));
            groups[^1].Items.Add(item);
        }
        return [.. groups.Select(group => new SharedMediaGroup(group.Heading, group.Items))];
    }

    private static string? Key(MessageAttachment attachment) =>
        !string.IsNullOrWhiteSpace(attachment.Id) ? attachment.Id
            : !string.IsNullOrWhiteSpace(attachment.SourceUrl) ? attachment.SourceUrl : null;
}
