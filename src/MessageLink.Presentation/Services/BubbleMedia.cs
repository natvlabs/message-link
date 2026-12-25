using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

// Which of a message's attachments each kind of control in its bubble draws, in message order. The bubble builds its
// controls from these and, when a row is reused for the same message, hands each control the attachment at its place in
// the same list, so a refreshed file name or media type reaches the control that shows it.
public static class BubbleMedia
{
    public static bool IsVideo(MessageAttachment a) => a.Type == "video" || a.MimeType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true;

    // A GIF delivered as a clip loops by itself; only real videos get a play button.
    public static MessageAttachment[] Clips(IEnumerable<MessageAttachment> attachments) => attachments.Where(a => a.IsGif && IsVideo(a)).ToArray();
    public static MessageAttachment[] Videos(IEnumerable<MessageAttachment> attachments) => attachments.Where(a => !a.IsGif && IsVideo(a)).ToArray();

    // The pictures as the bubble stacks them, in message order: photos side by side make one set, and a link's card, a
    // GIF clip and a video each stand alone.
    public static MessageAttachment[][] Pictures(IEnumerable<MessageAttachment> attachments)
    {
        var stack = new List<List<MessageAttachment>>();
        var inSet = false;
        foreach (var attachment in attachments)
        {
            var photo = PhotoPresentation.IsPhoto(attachment);
            if (!photo && !IsVideo(attachment)) continue;
            var joins = photo && attachment.Link is null;
            if (joins && inSet) stack[^1].Add(attachment);
            else stack.Add([attachment]);
            inSet = joins;
        }
        return [.. stack.Select(set => set.ToArray())];
    }

    public static MessageAttachment[] Recordings(IEnumerable<MessageAttachment> attachments) => attachments.Where(a => a.Type == "audio").ToArray();

    // Whether a call's card, drawn for one message and now asked for another, has the same recording to play: the same
    // message, however it was refreshed since. Its player then stays as it is, playing or not.
    public static bool SameRecording(ChatMessage? drawn, ChatMessage? now) => drawn is not null && now is not null &&
        MessageIdentity.Key(drawn) == MessageIdentity.Key(now) &&
        Recordings(drawn.Attachments) is [var before, ..] && Recordings(now.Attachments) is [var after, ..] && AttachmentIdentity.SameMedia(before, after);

    public static MessageAttachment[] Files(IEnumerable<MessageAttachment> attachments) =>
        attachments.Where(a => a.Type != "audio" && !PhotoPresentation.IsPhoto(a) && !IsVideo(a)).ToArray();
}
