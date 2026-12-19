using MessageLink.Core.Backend;
using System.Text.Json;
using MessageLink.Presentation.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.App.Services.Helpers;

namespace MessageLink.App.Services.GoogleMessages;

internal sealed partial class GoogleMediaBackend : IMediaReader, IAttachmentBackend
{
    private readonly GoogleMessagesBackend backend;
    private readonly IAccessTokenStore tokens;
    private readonly MessageLink.Storage.MediaDiskCache disk;
    private readonly MediaDownloads shared;

    public GoogleMediaBackend(GoogleMessagesBackend backend, [Microsoft.Extensions.DependencyInjection.FromKeyedServices(BackendServices.ServerTokensKey)] IAccessTokenStore tokens, MessageLink.Storage.MediaDiskCache disk)
    {
        this.backend = backend;
        this.tokens = tokens;
        this.disk = disk;
        shared = MediaDownloads.Of(disk);
        videos = new("google:" + backend.Slot.Key);
        backend.AttachMedia(EnqueueWarm, ForgetVideosAsync);
    }
    private VideoSession videos;
    private VideoSession Videos
    {
        get
        {
            var current = Volatile.Read(ref videos);
            current.Ended.Token.ThrowIfCancellationRequested();
            return current;
        }
    }

    private async Task ForgetVideosAsync()
    {
        // Fence reads, downloads and open connections before waiting for an ongoing write.
        var old = Volatile.Read(ref videos);
        await old.Ended.CancelAsync();
        await disk.Videos.ClearAsync(old.Account);
        Interlocked.CompareExchange(ref videos, new VideoSession(old.Account), old);
    }

    private const int Limit = 50 * 1024 * 1024;
    // What may be received and opened: the largest Google Messages sends, and the helper's own downloadLimit, so a
    // video over 50 MB opens when the server, with no copy of its own, has to fetch it. Sending stays at Limit.
    internal const int DownloadLimit = 100 * 1024 * 1024;
    // The helper answers "pending" while the phone produces a full-size file, so a download is bounded in all. A photo
    // sent from this PC can read back as zero bytes a minute after sending; cached as the photo, its tile and viewer
    // would fail on it from then on, so an empty answer is "not yet" and the next read asks Google again.
    private static readonly HelperMediaRules Rules = new(256 * 1024, DownloadLimit, Limit, EmptyMedia.NotYet, TimeSpan.FromSeconds(135));
    private readonly HelperMediaTransfer transfers = new(Rules);
    // The photos read most recently, oldest first. It is kept beside the disk cache for previews, which are never on
    // disk: without it each repaint of one would ask the phone again.
    private readonly OrderedDictionary<string, byte[]> images = [];
    private long imageBytes;
    private readonly object imageLock = new();
    internal (int Count, long Bytes) HeldImages { get { lock (imageLock) return (images.Count, imageBytes); } }
    private static async Task VerifyAsync(ProfileEpoch at, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!await at.StillAsync(token)) throw new OperationCanceledException("Media account changed.");
    }
    private async Task SaveCacheAsync(string profile, string id, byte[] bytes, TimeSpan lifetime, CancellationToken token)
    {
        try { await disk.WriteAsync(profile, id, bytes, lifetime, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch { /* Cache writes must not prevent viewing downloaded media. */ }
    }
    public Task<SendPermission> GetPermissionAsync(string chatId,CancellationToken cancellationToken=default) => backend.GetSendPermissionAsync(chatId,cancellationToken);
    public Task<SendPermission> GetFilePermissionAsync(string chatId,AttachmentFile file,CancellationToken cancellationToken=default)
        => file.Length<=0 || file.Length>Limit ? Task.FromResult(new SendPermission(false,$"Choose a file under 50 MB. Carrier limits may be lower."))
        : !(file.MimeType.StartsWith("image/") || file.MimeType.StartsWith("video/") || file.MimeType.StartsWith("audio/") || file.MimeType.StartsWith("application/") || file.MimeType.StartsWith("text/"))
        ? Task.FromResult(new SendPermission(false,$"Google Messages can't send this kind of file.")) : GetPermissionAsync(chatId,cancellationToken);
    // Photo and caption in one request (media then text, as upstream does) repeatedly left the phone with the text
    // pending and no photo. Attachments go alone and the text follows as its own tracked message.
    public Task<AttachmentCaptionSupport> GetCaptionSupportAsync(string chatId,AttachmentFile file,CancellationToken cancellationToken=default) => Task.FromResult(new AttachmentCaptionSupport(false,null));
    public bool CanSave(MessageAttachment attachment) => attachment.Id?.StartsWith("google-media:",StringComparison.Ordinal)==true;
    public async Task<byte[]> ReadImageAsync(MessageAttachment attachment,CancellationToken cancellationToken=default,bool inline=false)
    {
        if(attachment.SourceUrl?.StartsWith("google-avatar:",StringComparison.Ordinal)==true)
            return await ReadAvatarAsync(backend.Slot.Ids.Native(attachment.SourceUrl)[14..],cancellationToken);
        var at = await ProfileEpochs.ReadAsync(tokens, cancellationToken);
        if (at.Profile is null || !CanSave(attachment)) throw new BackendException(BackendFailure.Unavailable,$"This attachment isn't available right now.");
        var still = attachment.Type == "video";
        var item = Item(attachment, true, async (into, token) =>
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            TimeSpan ready;
            try { ready = await DownloadAsync(attachment, into, token, still); }
            catch (Exception ex) when (ex is not OperationCanceledException) { RecordDownloadFailure(into.Queued + System.Diagnostics.Stopwatch.GetElapsedTime(started), ex); throw; }
            RecordDownload(into.Queued, ready, System.Diagnostics.Stopwatch.GetElapsedTime(started));
        });
        var key = at.Profile + "\n" + item.Key;
        // Someone still holding the preview's message is given the whole photo when it is here.
        var whole = item.Keep == MediaKeep.Never ? RecallImage(at.Profile + "\n" + attachment.Id) : null;
        if ((whole ?? RecallImage(key)) is { } hit) { shared.NoteMemory(item, MediaAsk.Person, hit.Length); return hit; }
        var (bytes, downloaded) = await shared.ReadAsync(at, item, MediaAsk.Person, cancellationToken);
        if (downloaded) RememberImage(key, bytes);
        return bytes;
    }
    // A photo, a video's still or a whole file as the downloads know it. A preview is another thing from the photo it
    // stands for: it is never kept on disk nor answered from it, and nobody asking for the photo is given it, so
    // reaching the helper lets it ask the phone for the full size.
    private MediaItem Item(MessageAttachment attachment, bool picture, MediaFetch fetch)
    {
        var video = !picture && BubbleMedia.IsVideo(attachment) ? Videos : null;
        var preview = attachment.Availability == "preview" || video is not null && attachment.Availability is not null;
        var card = attachment.Id!.StartsWith("google-media:link-preview:", StringComparison.Ordinal);
        return new(attachment.Id + (picture && attachment.Type == "video" ? ":thumbnail" : "") + (preview ? ":preview" : ""),
            new(ServiceTags.GoogleMessages, backend.Slot.Key, card ? 2 : 4, card), MediaItem.KindOf(attachment, picture), fetch,
            preview ? MediaKeep.Never : MediaKeep.Always, backend.MediaLifetime, video);
    }
    private byte[]? RecallImage(string key)
    {
        lock (imageLock)
        {
            if (!images.Remove(key, out var held)) return null;
            images.Add(key, held);
            return held;
        }
    }
    private void RememberImage(string key, byte[] bytes)
    {
        lock (imageLock)
        {
            if (images.Remove(key, out var before)) imageBytes -= before.Length;
            while (images.Count > 0 && (images.Count >= 128 || imageBytes + bytes.Length > 128L * 1024 * 1024))
            {
                imageBytes -= images.GetAt(0).Value.Length;
                images.RemoveAt(0);
            }
            images.Add(key, bytes);
            imageBytes += bytes.Length;
        }
    }
    public async Task<CachedMedia?> ReadCachedVideoAsync(MessageAttachment attachment, long offset, int count, CancellationToken cancellationToken)
    {
        if (!CanSave(attachment) || !BubbleMedia.IsVideo(attachment)) return null;
        var session = Videos;
        var at = await ProfileEpochs.ReadAsync(tokens, cancellationToken);
        var part = attachment.Availability is null && at.Profile is { } profile
            ? await disk.Videos.ReadAsync(session.Account, profile, attachment.Id!, offset, count, cancellationToken) : null;
        await VerifyAsync(at, cancellationToken);
        session.Ended.Token.ThrowIfCancellationRequested();
        return new($"{session.Id:N}/{at.Profile}", session.Ended.Token, part);
    }

    public async Task CopyToAsync(MessageAttachment attachment,Stream destination,CancellationToken cancellationToken=default)
    {
        // Refused by the download itself, in its own words.
        if (!CanSave(attachment)) { await DownloadAsync(attachment, destination, cancellationToken); return; }
        var at = await ProfileEpochs.ReadAsync(tokens, cancellationToken);
        var answer = await shared.ReadAsync(at, Item(attachment, false, (into, token) => DownloadAsync(attachment, into, token)), MediaAsk.Person, cancellationToken);
        await destination.WriteAsync(answer.Bytes, cancellationToken);
    }
    // Returns how long the helper took to have the file ready (before the first chunk).
    private Task<TimeSpan> DownloadAsync(MessageAttachment attachment,Stream destination,CancellationToken token,bool thumbnail=false)
        => DownloadAsync(attachment with { Id = backend.Slot.Ids.Native(attachment.Id!), SourceUrl = backend.Slot.Ids.NativeMediaValue(attachment.SourceUrl) },destination,(parameters,t)=>backend.MediaCallAsync("ui.mediaRead",parameters,t),t=>backend.RelearnMediaAsync(backend.Slot.Ids.Native(attachment.Id!)[13..],t),token,thumbnail);
    internal static async Task<TimeSpan> DownloadAsync(MessageAttachment attachment,Stream destination,Func<object,CancellationToken,Task<JsonElement>> read,
        Func<CancellationToken,Task<bool>> relearn,CancellationToken token,bool thumbnail=false)
    {
        if(!(attachment.Id?.StartsWith("google-media:",StringComparison.Ordinal)==true) || attachment.Size>DownloadLimit) throw new BackendException(BackendFailure.Unsupported,$"This attachment is unavailable or exceeds the 100 MB limit.");
        var id=attachment.Id![13..];
        // The helper holds an attachment's reference only from handing its message out in this run, so after a
        // restart or its map's clear-out an old photo or video answers media_unavailable (a video sent before the
        // server existed). It is re-learned once from the saved message it came from, then read once more; a second
        // miss, or one with nothing saved, is the answer. The phone is not asked for one nobody waits for any more.
        return await HelperMediaTransfer.ReadAsync(Rules,async (method,parameters,t)=>
        {
            var chunk = await read(parameters,t);
            if (destination is MediaSink sink && chunk.TryGetProperty("data", out _))
                sink.NoteVideoProof(chunk.TryGetProperty("videoProof", out var proof) && proof.ValueKind == JsonValueKind.String ? proof.GetString() : null);
            return chunk;
        },offset=>new {id,offset,thumbnail},destination,token,
            (failure,t)=>
            {
                if (failure is not InvalidOperationException { Message: "media_unavailable" }) return Task.FromResult(false);
                (destination as MediaSink)?.EndIfLeft();
                return relearn(t);
            });
    }
    public async Task<SendReceipt> SendAsync(string chatId,AttachmentFile file,CancellationToken cancellationToken=default,string? caption=null)
    {
        await backend.ThrowIfRenumberedAsync();
        var permission=await GetFilePermissionAsync(chatId,file,cancellationToken);
        if(!permission.Allowed || caption is not null && !TextLimit.Fits(caption,TextLimit.Default)) throw new SendException(false,permission.Allowed?Sentence.Of("Caption is too long."):permission.Reason);
        var submitted=false;
        var began=System.Diagnostics.Stopwatch.GetTimestamp(); TimeSpan? staged=null; var outcome="failed before submitting";
        try
        {
            return await transfers.SendAsync(backend.MediaCallAsync,[HelperMediaFile.Of(file)],async token =>
            {
                staged=System.Diagnostics.Stopwatch.GetElapsedTime(began);
                backend.ThrowIfGoneFromList(chatId);
                submitted=true; outcome="outcome unknown";
                var result=await backend.MediaCallAsync("ui.sendMedia",new {chatId=backend.Models.Native(chatId),name=Path.GetFileName(file.Name),mime=file.MimeType,text=caption ?? ""},token);
                outcome=result.GetProperty("outcome").GetString() ?? outcome;
                // The helper call itself is logged as ok whatever Google answered (operation=send_media): this line says
                // what the answer was.
                if(outcome!="pending") GoogleMessagesLog.Write($"send media chat={GoogleMessagesLog.Tag(chatId)} outcome={(outcome is "rejected" or "unknown" ? outcome : "other")}{GoogleMessagesBackend.RefusalStatus(result)}{GoogleMessagesBackend.SendErrorClass(result)}");
                if(outcome=="rejected") throw new SendException(false,backend.NotDefaultSmsRefusal(result) ?? Sentence.Of("Google Messages couldn't send this attachment. Carrier size or format limits may apply."));
                if(outcome=="unknown") throw new SendException(true,$"Attachment outcome is unknown. Check the conversation before sending again.");
                var txn=result.GetProperty("pendingId").GetString();
                if(string.IsNullOrWhiteSpace(txn)) throw new IOException("Missing attachment transaction.");
                return new SendReceipt(chatId,backend.Models.PendingPrefix+txn);
            },cancellationToken);
        }
        catch(SendException) {throw;}
        // Until the send began nothing was sent, whatever failed (HelperStageException).
        catch(Exception) when(!submitted) {throw new SendException(false,Sentence.Of("Couldn't prepare this file. It was not sent."));}
        // The helper refuses a send only before it reaches the phone (send.go), as it does a text.
        catch(Exception failure) {throw HelperFailure.Failed(failure,backend.NotSent,_ => Sentence.Of("Attachment outcome is unknown. Check the conversation before sending again."));}
        finally {RecordUpload(file.MimeType,file.Length,staged,System.Diagnostics.Stopwatch.GetElapsedTime(began),outcome);}
    }
}
