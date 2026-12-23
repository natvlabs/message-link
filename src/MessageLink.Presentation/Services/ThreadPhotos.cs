using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

public readonly record struct DatedPhoto(MessageAttachment Attachment, DateTimeOffset At);

public static class ThreadPhotos
{
    public static int IndexOf(IReadOnlyList<MessageAttachment> photos, MessageAttachment selected)
    {
        for (var i = 0; i < photos.Count; i++) if (ReferenceEquals(photos[i], selected)) return i;
        for (var i = 0; i < photos.Count; i++) if (AttachmentIdentity.SameMedia(photos[i], selected)) return i;
        return -1;
    }
    public static MessageAttachment[] Collect(IEnumerable<ChatMessage> messages) =>
        [.. Dated(messages).Select(photo => photo.Attachment)];

    // The same photos, each with the time of the message that carried it: an attachment has no time of its own. Photographs
    // only, because the viewer walks a set of them with arrow keys and a clip is not a thing to page past; what a
    // conversation shared, videos included, is SharedMedia's.
    public static DatedPhoto[] Dated(IEnumerable<ChatMessage> messages) => messages
        .Where(m => !m.IsDeleted && !m.IsHidden)
        .SelectMany(m => m.Attachments
            .Where(a => a.Link is null && !a.IsSticker && !a.IsVoiceNote && PhotoPresentation.IsPhoto(a) && !IsVideo(a))
            .Select(a => new DatedPhoto(a, m.Timestamp)))
        .ToArray();

    public static bool IsVideo(MessageAttachment a) =>
        a.Type == "video" || a.MimeType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true;
}
