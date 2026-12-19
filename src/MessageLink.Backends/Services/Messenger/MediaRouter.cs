using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services.Messenger;

// Media follows its owner (ConversationOwners): an attachment goes to the account its media name says, a send to the
// account that owns the conversation. What every service shares stays here: drafts, saved originals, the disk cache,
// clips kept ahead, pictures warmed ahead and stills made from videos.
internal sealed class MediaRouter(ConversationOwners owners,
    [Microsoft.Extensions.DependencyInjection.FromKeyedServices(BackendServices.ServerTokensKey)] IAccessTokenStore tokens,
    MessageLink.Storage.MediaDiskCache disk, MessageLink.Presentation.Services.SavedPhotos? kept = null,
    IVideoFrameExtractor? frames = null)
    : IMediaReader, IAttachmentBackend, IAttachmentBatchBackend, IMediaPreparer
{
    internal ProviderAccounts? Accounts { get => owners.Accounts; set => owners.Accounts = value; }
    // Null where the server cannot make a frame from a video: a video that came with no still then draws without one.
    private readonly VideoStills? stills = frames is null ? null : new(frames, disk, tokens);

    // A saved message's photo has its original kept on this PC (SavedPhotos). Opening it (not inline) reads that first,
    // so it opens whether or not the cache or the service still has it. Drawn in a conversation, the smaller copy is
    // read as usual, and the kept original stands in only when that read fails: the cache let it go and the service has
    // dropped it, or the service is not connected.
    public async Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
    {
        if (DraftMediaStore.TryRead(attachment.SourceUrl, out var draft)) return draft;
        if (!inline && kept is not null && await kept.ReadAsync(attachment, cancellationToken) is { } original) return original;
        try { return await ReadProviderImageAsync(attachment, cancellationToken, inline, MediaAsk.Person); }
        catch (Exception failure) when (failure is not OperationCanceledException && kept is not null)
        {
            if (await kept.ReadAsync(attachment, cancellationToken) is { } standIn) return standIn;
            throw;
        }
    }

    public Task<byte[]> PrefetchLinkImageAsync(MessageAttachment attachment, CancellationToken cancellationToken)
    {
        if (!MessengerModels.IsGeneratedLinkPicture(attachment)) throw new NotSupportedException();
        return SharedAsync(owners.MediaOwner(attachment).ImageKey(attachment, true)!, LaneOf(attachment), attachment, true,
            async (into, token) => await into.WriteAsync(owners.OfMedia(attachment) is MessengerBackend messenger
                ? await messenger.PrefetchLinkImageAsync(attachment, token) : throw new NotSupportedException(), token), MediaAsk.Ahead(), cancellationToken);
    }

    // Prepared ahead (PrepareImageAsync) unless the caller says a person asked. Google Messages' backend shares its own
    // downloads and counts every read that reaches it as a person's.
    private Task<byte[]> ReadProviderImageAsync(MessageAttachment attachment, CancellationToken cancellationToken, bool inline, MediaAsk? ask = null)
    {
        if (DraftMediaStore.TryRead(attachment.SourceUrl, out var bytes)) return Task.FromResult(bytes);
        if (inline && stills is not null && ProviderMedia.DerivesVideoStill(attachment)) return ReadDerivedStillAsync(attachment, cancellationToken);
        var service = owners.MediaOwner(attachment);
        var key = service.ImageKey(attachment, inline);
        return key is not null && service.Lane(attachment) is { } lane
            ? SharedAsync(key, lane, attachment, true, (into, token) => owners.OfMedia(attachment).CopyImageToAsync(attachment, inline, into, token), ask ?? MediaAsk.Ahead(), cancellationToken)
            : OwnAsync(key, token => owners.OfMedia(attachment).ReadImageAsync(attachment, inline, shelf, token), cancellationToken);
    }

    // A video whose network sent no still (Google Messages often sends none; Google Voice never does) shows a frame
    // made from the video itself. The video is read the way playing it reads it, so it is in the provider's cache when
    // play is pressed, and the frame is kept apart from it (VideoStills). Only for the tile that is drawing: not for a
    // copy that is opened.
    private Task<byte[]> ReadDerivedStillAsync(MessageAttachment video, CancellationToken cancellationToken) =>
        stills!.ReadAsync(video, VideoOf(video), cancellationToken);
    private Func<CancellationToken, Task<byte[]>> VideoOf(MessageAttachment video) => token => owners.OfMedia(video).ReadVideoAsync(video, shelf, token);

    // How long a picture, clip or recording is kept on disk, and how far each read pushes that out again
    // (MediaDiskCache: renewed at most once a day), so one somebody keeps looking at is not fetched again thirty days
    // after it was saved.
    private static readonly TimeSpan Kept = TimeSpan.FromDays(30);

    // From the disk cache, or downloaded once for everyone who wants it now (MediaDownloads): Messenger's and Voice's.
    private async Task<byte[]> SharedAsync(string key, MediaLane lane, MessageAttachment attachment, bool picture, MediaFetch fetch, MediaAsk ask,
        CancellationToken cancellationToken, MediaKeep keep = MediaKeep.Always)
    {
        var at = await MessageLink.Presentation.Services.ProfileEpochs.ReadAsync(tokens, cancellationToken);
        return (await MediaDownloads.Of(disk).ReadAsync(at, new(key, lane, MediaItem.KindOf(attachment, picture), fetch, keep), ask, cancellationToken)).Bytes;
    }

    // The reader's own read, for a service whose downloads are not shared: from the disk cache when it holds the bytes,
    // otherwise from the provider and then kept. A failed write costs only the next launch's copy: the picture still
    // draws and the clip still plays.
    private async Task<byte[]> OwnAsync(string? key, Func<CancellationToken, Task<byte[]>> fetch, CancellationToken cancellationToken)
    {
        var profile = key is null ? null : await MessageLink.Presentation.Services.NotificationIdentity.ProfileAsync(tokens, cancellationToken);
        if (profile is not null && await disk.ReadAsync(profile, key!, cancellationToken, renewFor: Kept) is { } saved) return saved;
        var bytes = await fetch(cancellationToken);
        if (profile is not null)
        {
            try { await disk.WriteAsync(profile, key!, bytes, Kept, cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* Only the next launch misses. */ }
        }
        return bytes;
    }

    private MediaLane LaneOf(MessageAttachment attachment) => owners.MediaOwner(attachment).Lane(attachment) ?? throw new NotSupportedException();

    // What a service is lent for reading (IMediaShelf): the cache above, and the note of a still its provider sent.
    private IMediaShelf shelf => field ??= new Shelf(this);
    private sealed class Shelf(MediaRouter router) : IMediaShelf
    {
        public Task<byte[]> KeptAsync(string key, MessageAttachment attachment, MediaFetch fetch, CancellationToken cancellationToken, MediaKeep keep) =>
            router.SharedAsync(key, router.LaneOf(attachment), attachment, false, fetch, MediaAsk.Person, cancellationToken, keep);
        public void NoteProviderStill(MessageAttachment video) => router.stills?.NoteProvider(video);
    }

    // A GIF that Facebook or Instagram delivers as a short clip plays every time its message comes on screen, so it is
    // kept like a photo: without this each scroll past one would download it again, a request of the user's real
    // account every time (Instagram), and after each launch Messenger's would be blank until it had connected. Keyed as
    // its service says; null for a service whose clips are not kept here.
    private string? ClipKey(MessageAttachment attachment) =>
        MessageLink.Presentation.Services.IncomingPhotos.IsClip(attachment) ? owners.MediaOwner(attachment).ClipKey(attachment) : null;

    private Task<byte[]> ReadClipAsync(MessageAttachment attachment, string key, CancellationToken cancellationToken, long? aheadLimit = null) =>
        owners.MediaOwner(attachment).Lane(attachment) is { } lane
            ? SharedAsync(key, lane, attachment, false, (into, token) => owners.OfMedia(attachment).CopyToAsync(attachment, into, token),
                aheadLimit is { } most ? MediaAsk.Ahead(most) : MediaAsk.Person, cancellationToken)
            : OwnAsync(key, async token =>
            {
                using var memory = new CappedStream(aheadLimit ?? long.MaxValue);
                await owners.OfMedia(attachment).CopyToAsync(attachment, memory, shelf, token);
                return memory.ToArray();
            }, cancellationToken);

    /// <summary>
    /// A GIF clip's bytes kept on disk ahead of its conversation opening (IncomingPhotos), so it plays at once, before
    /// its provider has reconnected. Only a clip a provider here keeps (ClipKey), only one not already kept, and never
    /// more than <paramref name="limit"/> bytes: a clip whose size says more is left alone, and one that turns out
    /// larger is abandoned part way. Never a video: only what a conversation would play by itself. Whether anything was
    /// fetched.
    /// </summary>
    public async Task<bool> PrepareClipAsync(MessageAttachment clip, long limit, CancellationToken cancellationToken = default)
    {
        if (ClipKey(clip) is not { } key || clip.Size > limit) return false;
        if (await MessageLink.Presentation.Services.NotificationIdentity.ProfileAsync(tokens, cancellationToken) is not { } profile ||
            await disk.HoldsAsync(profile, key, cancellationToken)) return false;
        await ReadClipAsync(clip, key, cancellationToken, limit);
        return true;
    }

    /// <summary>
    /// A picture already in a conversation, put in the media cache ahead of its opening (RecentPhotos): the smaller
    /// copy a conversation draws, read exactly as drawing it reads it. How many bytes were downloaded; 0 when the cache
    /// already holds it, so nothing was asked; null for a picture not warmed here: Instagram's (every request is the
    /// user's real account), one sent from this PC, and any whose copy the cache does not keep. For a video that has no
    /// still of its own, its frame is made and kept; null where none can be made.
    /// </summary>
    public async Task<long?> PrepareImageAsync(MessageAttachment picture, CancellationToken cancellationToken = default)
    {
        if (DraftMediaStore.TryRead(picture.SourceUrl, out _)) return null;
        if (ProviderMedia.DerivesVideoStill(picture))
            return stills is null ? null : await stills.PrepareAsync(picture, VideoOf(picture), cancellationToken);
        // The key each service's read keeps the picture under (WarmKey); none for a service that is not warmed.
        var key = owners.MediaOwner(picture).WarmKey(picture);
        if (string.IsNullOrEmpty(key) ||
            await MessageLink.Presentation.Services.NotificationIdentity.ProfileAsync(tokens, cancellationToken) is not { } profile) return null;
        if (await disk.HoldsAsync(profile, key, cancellationToken)) return 0;
        var bytes = MessengerModels.IsGeneratedLinkPicture(picture)
            ? await PrefetchLinkImageAsync(picture, cancellationToken)
            : await ReadProviderImageAsync(picture, cancellationToken, inline: true);
        return bytes.LongLength;
    }

    // A memory stream that refuses to grow past its limit, so a clip prepared ahead can never become a large download.
    private sealed class CappedStream(long limit) : MemoryStream
    {
        private void Check(long count) { if (Length + count > limit) throw new IOException("The clip is larger than may be prepared ahead."); }
        public override void Write(byte[] buffer, int offset, int count) { Check(count); base.Write(buffer, offset, count); }
        public override void Write(ReadOnlySpan<byte> buffer) { Check(buffer.Length); base.Write(buffer); }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        { Check(count); return base.WriteAsync(buffer, offset, count, cancellationToken); }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { Check(buffer.Length); return base.WriteAsync(buffer, cancellationToken); }
        public override void WriteByte(byte value) { Check(1); base.WriteByte(value); }
    }

    public Task<CachedMedia?> ReadCachedVideoAsync(MessageAttachment attachment, long offset, int count, CancellationToken cancellationToken) =>
        BubbleMedia.IsVideo(attachment) && owners.OfMedia(attachment) is IMediaReader reader
            ? reader.ReadCachedVideoAsync(attachment, offset, count, cancellationToken)
            : Task.FromResult<CachedMedia?>(null);

    public async Task CopyToAsync(MessageAttachment attachment, Stream destination, CancellationToken cancellationToken = default)
    {
        if (DraftMediaStore.TryRead(attachment.SourceUrl, out var bytes))
        {
            await destination.WriteAsync(bytes, cancellationToken);
            return;
        }
        // A saved message's photo is saved from its kept original, as it opens from it.
        if (kept is not null && await kept.ReadAsync(attachment, cancellationToken) is { } original)
        {
            await destination.WriteAsync(original, cancellationToken);
            return;
        }
        // A clip already played is saved from the cache instead of downloaded again. So is a Voice recording or photo
        // already played or seen, which Voice's own copy decides.
        if (ClipKey(attachment) is { } clip)
            await destination.WriteAsync(await ReadClipAsync(attachment, clip, cancellationToken), cancellationToken);
        else await owners.OfMedia(attachment).CopyToAsync(attachment, destination, shelf, cancellationToken);
    }

    public bool CanSave(MessageAttachment attachment)
        => DraftMediaStore.TryRead(attachment.SourceUrl, out _) || owners.OfMedia(attachment).CanSave(attachment);

    public Task<SendPermission> GetPermissionAsync(string chatId, CancellationToken cancellationToken = default)
        => owners.MediaOf(chatId).GetPermissionAsync(chatId, cancellationToken);

    public Task<SendPermission> GetFilePermissionAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default)
        => owners.MediaOf(chatId).GetFilePermissionAsync(chatId, file, cancellationToken);

    public Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default)
        => owners.MediaOf(chatId).GetCaptionSupportAsync(chatId, file, cancellationToken);

    public Task<SendReceipt> SendAsync(string chatId, AttachmentFile file, CancellationToken cancellationToken = default, string? caption = null)
        => owners.MediaOf(chatId).SendAsync(chatId, file, cancellationToken, caption);

    public bool CanSendBatch(string chatId, IReadOnlyList<AttachmentFile> files)
        => owners.MediaOf(chatId).CanSendBatch(chatId, files);

    public Task<SendReceipt> SendBatchAsync(string chatId, IReadOnlyList<AttachmentFile> files, CancellationToken cancellationToken = default)
        => owners.MediaOf(chatId).SendBatchAsync(chatId, files, cancellationToken);

    // Whether every photo can be drawn when Send is pressed: Google Messages' alone (its copies carry their receipts).
    public bool DrawsPhotosAtOnce(string chatId, IReadOnlyList<AttachmentFile> files)
        => owners.MediaOf(chatId).DrawsPhotosAtOnce(chatId, files);
}
