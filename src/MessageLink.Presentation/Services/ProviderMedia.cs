using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

// One place a provider says how its media is named and what can be done with it.
//
// A provider left out of a hand-written list of prefixes fails silently and looks like something else: an empty grey
// play button where a video's still belongs, or avatars that download again at every launch. So the video-still test in
// MessageBubble and the avatar cache test in ProviderAvatarReader read from this table. A provider added here is added
// everywhere; a provider missing from here is missing visibly, because the contract harness says so.
public sealed record ProviderMedia(
    // What the app calls this provider in a diagnostic line. Never anything drawn.
    string Diagnostic,
    // How every media identifier from this provider begins.
    string MediaPrefix,
    // How a still to draw behind a video's play button is named, where the provider supplies one at all. Google names
    // its stills separately from its media; the others reuse the media prefix. A provider with none here draws the
    // plain play button rather than an empty one.
    string? StillPrefix,
    // Whether this provider's media id means the same picture in every helper session, so the bytes are worth keeping
    // on disk. Instagram's avatar id is a digest of the address, which is stable while the picture is unchanged and
    // simply becomes a different id when it changes. A provider that says no downloads every avatar at every launch.
    bool AvatarsKeepTheirId,
    // Whether an avatar read has to carry the identifier as well as the source. Messenger's helper tells an avatar
    // from a photo by a null id; Voice needs its account-qualified id to route the read back to the right account.
    bool AvatarNeedsItsId,
    // Whether a recording is fetched only when it is played, never ahead of it as the message comes on screen. Instagram's
    // are: every download is a request of the user's real account, and the length it gives shows before one.
    bool RecordingsWaitForPlay = false,
    // Whether a still is made from the video itself when the provider sends none (VideoStills). Google Messages often sends
    // no thumbnail for a video and Google Voice never does; Messenger and Instagram name theirs in the attachment.
    bool StillFromVideo = false,
    // Whether photos and videos sent together in one message are left alone until their conversation is opened, rather
    // than prepared as the message arrives (IncomingPhotos). Instagram's are, for the same reason its recordings wait:
    // one message can hold many, and every download is a request of the user's real account.
    bool MixedWaitsForOpening = false)
{
    public static readonly IReadOnlyList<ProviderMedia> All =
    [
        new("google", "google-media:", "google-preview:", AvatarsKeepTheirId: false, AvatarNeedsItsId: false, StillFromVideo: true),
        new("messenger", "messenger-media:", "messenger-media:", AvatarsKeepTheirId: true, AvatarNeedsItsId: false),
        new("voice", "gvoice-media:", null, AvatarsKeepTheirId: true, AvatarNeedsItsId: true, StillFromVideo: true),
        new("instagram", "instagram-media:", "instagram-media:", AvatarsKeepTheirId: true, AvatarNeedsItsId: false,
            RecordingsWaitForPlay: true, MixedWaitsForOpening: true),
    ];

    private static bool Starts(string? value, string prefix) =>
        value is not null && value.StartsWith(prefix, StringComparison.Ordinal);

    // The provider a media identifier belongs to, or null where nothing claims it.
    public static ProviderMedia? For(string? mediaId) =>
        All.FirstOrDefault(provider => Starts(mediaId, provider.MediaPrefix));

    // What a diagnostic line calls the provider behind this identifier. Never an identifier itself.
    public static string DiagnosticFor(string? mediaId) => For(mediaId)?.Diagnostic ?? "other";

    // Whether an avatar from this source keeps the same identifier between sessions, so it belongs on disk.
    public static bool AvatarIsCacheable(string source) => For(source) is { AvatarsKeepTheirId: true };

    // Whether an avatar read from this source has to carry its identifier as well.
    public static bool AvatarCarriesItsId(string source) => For(source) is { AvatarNeedsItsId: true };

    // Whether a recording from this source is left alone until it is played.
    public static bool RecordingWaitsForPlay(string? mediaId) => For(mediaId) is { RecordingsWaitForPlay: true };

    // Whether nothing of this message is fetched before its conversation is opened. "media" is the type of a message of
    // photos and videos together; a photo or a video sent alone has its own.
    public static bool WaitsForOpening(MessageAttachment attachment, string? messageType) =>
        messageType == "media" && For(attachment.Id) is { MixedWaitsForOpening: true };

    // Whether this source names a still that can be drawn behind a video's play button.
    public static bool IsVideoStill(string? source) =>
        All.Any(provider => provider.StillPrefix is { } still && Starts(source, still));

    // Whether this video has no still of its own but one can be made from the clip: its provider sends none and makes
    // them from the video. A GIF delivered as a clip loops by itself and has no use for one.
    public static bool DerivesVideoStill(MessageAttachment video) =>
        !video.IsGif && !IsVideoStill(video.SourceUrl) && For(video.Id) is { StillFromVideo: true } &&
        BubbleMedia.IsVideo(video);

    // How much preparing this picture ahead would download, where that is known: not the video's size when its provider
    // sends the still as a file of its own (Google), whose size nobody gives. A provider that names its stills as it names
    // its media keeps the video's size here, so no more is asked of Messenger and Instagram than before.
    public static long? AheadSize(MessageAttachment picture) =>
        BubbleMedia.IsVideo(picture) && For(picture.Id) is { StillPrefix: { } still } provider && still != provider.MediaPrefix && Starts(picture.SourceUrl, still)
            ? null : picture.Size;
}
