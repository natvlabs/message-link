using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services.GoogleMessages;

// Google Messages' media for MediaRouter (IMediaService). The reads are made here rather than by the router: each account
// holds its latest pictures in memory, and its videos have a session of their own.
internal sealed partial class GoogleMediaBackend : IMediaService
{
    // Not asked by the lookup, which gives Google every attachment nothing else claims (ConversationOwners.OfMedia).
    internal static bool OwnsMedia(MessageAttachment attachment) => Named(attachment.Id) || Named(attachment.SourceUrl);
    private static bool Named(string? value) => value is not null && (value.StartsWith("google-media:", StringComparison.Ordinal) || value.StartsWith("google-preview:", StringComparison.Ordinal));

    // Google Messages sends each photo as its own message, and each copy carries its receipt's transaction id, so all
    // of them can be drawn when Send is pressed. Still photos only, as chosen together in the composer.
    bool IMediaService.DrawsPhotosAtOnce(string chatId, IReadOnlyList<AttachmentFile> files)
        => files.Count is >= 2 and <= AttachmentBatchRules.ItemLimit &&
            files.All(file => file.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) &&
                !file.MimeType.Equals("image/gif", StringComparison.OrdinalIgnoreCase));

    // A drawn video still that Google sent itself is noted, so the log says how often it sends none.
    async Task<byte[]> IMediaService.ReadImageAsync(MessageAttachment attachment, bool inline, IMediaShelf shelf, CancellationToken cancellationToken)
    {
        var bytes = await ReadImageAsync(attachment, cancellationToken, inline);
        if (inline && attachment.Type == "video" && !attachment.IsGif && ProviderMedia.IsVideoStill(attachment.SourceUrl)) shelf.NoteProviderStill(attachment);
        return bytes;
    }

    // Under its id, a video's still under ":thumbnail". A preview is another thing from the photo it stands for: it is
    // never kept on disk nor answered from it, and nobody asking for the photo is given it, so reaching the helper lets
    // it ask the phone for the full size.
    internal static MediaPlan? PlanOf(MessageAttachment attachment, MediaUse use)
    {
        if (use == MediaUse.Clip || !Downloadable(attachment)) return null;
        var picture = use != MediaUse.File;
        var preview = attachment.Availability == "preview" || !picture && BubbleMedia.IsVideo(attachment) && attachment.Availability is not null;
        var card = attachment.Id!.StartsWith("google-media:link-preview:", StringComparison.Ordinal);
        var whole = attachment.Id + (picture && attachment.Type == "video" ? ":thumbnail" : "");
        return new(whole + (preview ? ":preview" : ""), new(ServiceTags.GoogleMessages, AccountNamespace.KeyOf(attachment.Id), card ? 2 : 4, card),
            preview ? MediaKeep.Never : MediaKeep.Always, Ahead: picture, Whole: preview ? whole : null, InMemory: picture);
    }
    private static bool Downloadable(MessageAttachment attachment) => attachment.Id?.StartsWith("google-media:", StringComparison.Ordinal) == true;
}
