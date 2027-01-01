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
    IVideoFrameExtractor? frames = null, PrivateReading? reading = null)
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

    // Asked before anything is kept of it, so nothing here stands in for it.
    public async Task<byte[]?> ReadToKeepAsync(MessageAttachment attachment, CancellationToken cancellationToken)
    {
        if (DraftMediaStore.TryRead(attachment.SourceUrl, out _) || PlanOf(attachment, MediaUse.Whole) is not { InMemory: false } plan)
            return await ReadImageAsync(attachment, cancellationToken);
        var answer = await AnswerAsync(plan, attachment, true, (into, token) => owners.OfMedia(attachment).CopyImageToAsync(attachment, false, into, token),
            MediaAsk.Person, cancellationToken);
        return answer.Expires ? null : answer.Bytes;
    }

    public Task<byte[]> PrefetchLinkImageAsync(MessageAttachment attachment, CancellationToken cancellationToken)
    {
        if (!MessengerModels.IsGeneratedLinkPicture(attachment)) throw new NotSupportedException();
        return SharedAsync(PlanOf(attachment, MediaUse.Inline)!, attachment, true,
            async (into, token) => await into.WriteAsync(owners.OfMedia(attachment) is MessengerBackend messenger
                ? await messenger.PrefetchLinkImageAsync(attachment, token) : throw new NotSupportedException(), token), MediaAsk.Ahead(), cancellationToken);
    }

    // Prepared ahead (PrepareImageAsync) unless the caller says a person asked. Google Messages' backend looks in its
    // memory first and counts every read that reaches it as a person's.
    private Task<byte[]> ReadProviderImageAsync(MessageAttachment attachment, CancellationToken cancellationToken, bool inline, MediaAsk? ask = null)
    {
        if (DraftMediaStore.TryRead(attachment.SourceUrl, out var bytes)) return Task.FromResult(bytes);
        if (inline && stills is not null && ProviderMedia.DerivesVideoStill(attachment)) return ReadDerivedStillAsync(attachment, cancellationToken);
        return PlanOf(attachment, inline ? MediaUse.Inline : MediaUse.Whole) is { InMemory: false } plan
            ? SharedAsync(plan, attachment, true, (into, token) => owners.OfMedia(attachment).CopyImageToAsync(attachment, inline, into, token), ask ?? MediaAsk.Ahead(), cancellationToken)
            : owners.OfMedia(attachment).ReadImageAsync(attachment, inline, shelf, cancellationToken);
    }

    // A video whose network sent no still (Google Messages often sends none; Google Voice never does) shows a frame
    // made from the video itself. The video is read the way playing it reads it, so it is in the provider's cache when
    // play is pressed, and the frame is kept apart from it (VideoStills). Only for the tile that is drawing: not for a
    // copy that is opened.
    private Task<byte[]> ReadDerivedStillAsync(MessageAttachment video, CancellationToken cancellationToken) =>
        stills!.ReadAsync(video, VideoOf(video), cancellationToken);
    private Func<CancellationToken, Task<byte[]>> VideoOf(MessageAttachment video) => async token =>
    {
        var backend = owners.OfMedia(video);
        if (Original(backend, video) is not { } original) return await backend.ReadVideoAsync(video, shelf, token);
        var cached = await OriginalAsync(backend, video, original, 0, int.MaxValue, token);
        return cached.Range?.Bytes ?? (await cached.Fetch!(token)).Bytes; // A still never completes a download.
    };

    private MediaPlan? PlanOf(MessageAttachment attachment, MediaUse use) => owners.MediaOwner(attachment).Plan(attachment, use);

    // From the disk cache, or downloaded once for everyone who wants it now (MediaDownloads).
    private async Task<MediaAnswer> AnswerAsync(MediaPlan plan, MessageAttachment attachment, bool picture, MediaFetch fetch, MediaAsk ask, CancellationToken cancellationToken)
    {
        var at = await MessageLink.Presentation.Services.ProfileEpochs.ReadAsync(tokens, cancellationToken);
        return await MediaDownloads.Of(disk).ReadAsync(at, new(plan, MediaItem.KindOf(attachment, picture), fetch), ask, cancellationToken);
    }
    private async Task<byte[]> SharedAsync(MediaPlan plan, MessageAttachment attachment, bool picture, MediaFetch fetch, MediaAsk ask, CancellationToken cancellationToken) =>
        (await AnswerAsync(plan, attachment, picture, fetch, ask, cancellationToken)).Bytes;

    // What a service is lent for reading (IMediaShelf): the cache above, and the note of a still its provider sent.
    private IMediaShelf shelf => field ??= new Shelf(this);
    private sealed class Shelf(MediaRouter router) : IMediaShelf
    {
        public Task<byte[]> KeptAsync(MediaPlan plan, MessageAttachment attachment, MediaFetch fetch, CancellationToken cancellationToken) =>
            router.SharedAsync(plan, attachment, false, fetch, MediaAsk.Person, cancellationToken);
        public void NoteProviderStill(MessageAttachment video) => router.stills?.NoteProvider(video);
    }

    // A GIF that Facebook or Instagram delivers as a short clip plays every time its message comes on screen, so it is
    // kept like a photo: without this each scroll past one would download it again, a request of the user's real
    // account every time (Instagram), and after each launch Messenger's would be blank until it had connected. Null for
    // a service whose clips are not kept here.
    private MediaPlan? ClipPlanOf(MessageAttachment attachment) =>
        MessageLink.Presentation.Services.IncomingPhotos.IsClip(attachment) ? PlanOf(attachment, MediaUse.Clip) : null;

    private Task<byte[]> ReadClipAsync(MessageAttachment attachment, MediaPlan plan, MediaAsk ask, CancellationToken cancellationToken) =>
        SharedAsync(plan, attachment, false, (into, token) => owners.OfMedia(attachment).CopyToAsync(attachment, into, token), ask, cancellationToken);

    /// <summary>
    /// A GIF clip's bytes kept on disk ahead of its conversation opening (IncomingPhotos), so it plays at once, before
    /// its provider has reconnected. Only a clip a provider here keeps, only one not already kept, and never
    /// more than <paramref name="limit"/> bytes: a clip whose size says more is left alone, and one that turns out
    /// larger is abandoned part way. Never a video: only what a conversation would play by itself. Whether anything was
    /// fetched.
    /// </summary>
    public async Task<bool> PrepareClipAsync(MessageAttachment clip, long limit, CancellationToken cancellationToken = default)
    {
        if (ClipPlanOf(clip) is not { Ahead: true } plan || clip.Size > limit) return false;
        if (await MessageLink.Presentation.Services.NotificationIdentity.ProfileAsync(tokens, cancellationToken) is not { } profile ||
            await disk.HoldsAsync(profile, plan.Key, cancellationToken)) return false;
        await ReadClipAsync(clip, plan, MediaAsk.Ahead(limit), cancellationToken);
        return true;
    }

    /// <summary>
    /// A picture already in a conversation, put in the media cache ahead of its opening (RecentPhotos): the smaller
    /// copy a conversation draws, read exactly as drawing it reads it. How many bytes were downloaded; 0 when the cache
    /// already holds it, so nothing was asked; null for a picture not warmed here: Instagram's (every request is the
    /// user's real account), one sent from this PC, a Messenger photo that vanishes, and any other whose copy the cache does not keep. For a video that has no
    /// still of its own, its frame is made and kept; null where none can be made.
    /// </summary>
    public async Task<long?> PrepareImageAsync(MessageAttachment picture, CancellationToken cancellationToken = default)
    {
        if (DraftMediaStore.TryRead(picture.SourceUrl, out _)) return null;
        if (ProviderMedia.DerivesVideoStill(picture))
            return stills is null ? null : await stills.PrepareAsync(picture, VideoOf(picture), cancellationToken);
        if (PlanOf(picture, MediaUse.Inline) is not { Ahead: true } plan ||
            await MessageLink.Presentation.Services.NotificationIdentity.ProfileAsync(tokens, cancellationToken) is not { } profile) return null;
        if (await disk.HoldsAsync(profile, plan.Whole ?? plan.Key, cancellationToken)) return 0;
        try
        {
            var bytes = MessengerModels.IsGeneratedLinkPicture(picture)
                ? await PrefetchLinkImageAsync(picture, cancellationToken)
                : await ReadProviderImageAsync(picture, cancellationToken, inline: true);
            return bytes.LongLength;
        }
        // Nothing of it may be kept, so preparing it would download it again each time. Refused before Facebook is asked.
        catch (InvalidOperationException failure) when (failure.Message == "media_expiring") { return null; }
    }

    // The client chooses what to open. Only the helper can authorize retaining the result.
    public async Task<CachedMedia?> ReadCachedVideoAsync(MessageAttachment attachment, long offset, int count, CancellationToken cancellationToken)
    {
        if (attachment.Id is not { Length: > 0 } || DraftMediaStore.TryRead(attachment.SourceUrl, out _)) return null;
        var video = BubbleMedia.IsVideo(attachment);
        if (!video && attachment.Type != "file") return null;
        var backend = owners.OfMedia(attachment);
        if (Original(backend, attachment) is { } original)
            return await OriginalAsync(backend, attachment, original, offset, count, cancellationToken);
        return video && backend is IMediaReader reader
            ? await reader.ReadCachedVideoAsync(attachment, offset, count, cancellationToken) : null;
    }

    private static MediaOriginal? Original(IMediaService backend, MessageAttachment attachment) =>
        attachment.Availability is null && !attachment.IsGif && !attachment.StillOnly ? backend.Original(attachment) : null;

    private async Task<CachedMedia> OriginalAsync(IMediaService backend, MessageAttachment attachment, MediaOriginal original,
        long offset, int count, CancellationToken cancellationToken)
    {
        var (account, plan, active) = original;
        var session = disk.Videos.Session(account);
        // An account can be unlisted between routing and acquiring its session.
        if (active?.Invoke() == false) throw new OperationCanceledException();
        var at = await ProfileEpochs.ReadAsync(tokens, cancellationToken);
        var part = at.Profile is { } profile ? await disk.Videos.ReadAsync(account, profile, plan.Key, offset, count, cancellationToken) : null;
        session.Ended.ThrowIfCancellationRequested();
        if (!await at.StillAsync(cancellationToken)) throw new OperationCanceledException();
        return new($"{session.Id:N}/{at.Profile}", session.Ended, part, FetchAsync);

        async Task<MediaDownload> FetchAsync(CancellationToken token)
        {
            var item = new MediaItem(plan, MediaItem.KindOf(attachment, false), (into, ct) => backend.CopyToAsync(attachment, into, ct), Video: session);
            var answer = await MediaDownloads.Of(disk).ReadAsync(at, item, MediaAsk.Person, token);
            return new(answer.Bytes, answer.Verified ? CompleteAsync : null);

            async Task CompleteAsync(CancellationToken completed)
            {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(completed, session.Ended);
                try
                {
                    if (at.Profile is { } profile && await at.StillAsync(lifetime.Token))
                        await disk.Videos.WriteAsync(account, profile, plan.Key, answer.Bytes, lifetime.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* The download still succeeded. */ }
            }
        }
    }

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
        if (ClipPlanOf(attachment) is { } clip)
            await destination.WriteAsync(await ReadClipAsync(attachment, clip, MediaAsk.Person, cancellationToken), cancellationToken);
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
        => owners.MediaOf(chatId).SendAsync(chatId, file, caption, PrivateReadingGate.SendMarksRead(reading, chatId), cancellationToken);

    public bool CanSendBatch(string chatId, IReadOnlyList<AttachmentFile> files)
        => owners.MediaOf(chatId).CanSendBatch(chatId, files);

    public Task<SendReceipt> SendBatchAsync(string chatId, IReadOnlyList<AttachmentFile> files, CancellationToken cancellationToken = default)
        => owners.MediaOf(chatId).SendBatchAsync(chatId, files, PrivateReadingGate.SendMarksRead(reading, chatId), cancellationToken);

    // Whether every photo can be drawn when Send is pressed: Google Messages' alone (its copies carry their receipts).
    public bool DrawsPhotosAtOnce(string chatId, IReadOnlyList<AttachmentFile> files)
        => owners.MediaOf(chatId).DrawsPhotosAtOnce(chatId, files);
}
