using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Core.Services;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace MessageLink.App.Services;

public sealed partial class AttachmentTransfers
{
    // Viewable says the photo viewer can show it (a photo or a video); Width and Height are the original's, so a tile
    // can tell whether its thumbnail has the photo's shape. Appended, as positional records here are.
    public sealed record DraftPreview(string Id, ImageSource Preview, string Name, string Detail, bool Viewable = false,
        double? Width = null, double? Height = null);
    // Seconds marks a voice message recorded here, and how long it runs. Appended, as positional records here are.
    internal sealed record Photo(string Id, byte[] Bytes, ImageSource Preview, string? Profile, bool Allowed = false, bool IsGif = false, AttachmentFile? File = null, string MimeType = "image/png", double? Width = null, double? Height = null,
        double? Seconds = null) : StagedAttachment(Id, Bytes, Profile, IsGif, File, MimeType, Width, Height, Seconds);
    private Photo[] visiblePhotos = [];
    private DraftPreview[] visiblePhotoPreviews = [];
    private string? currentChat;
    public bool IsSendingAttachment => staged.SendTo(currentChat) is not null;
    public bool IsSendingTo(string chatId) => staged.SendTo(chatId) is not null;
    private IReadOnlyList<Photo> CurrentPhotos => staged.In(currentChat);
    public bool HasPhoto => HasStaged && !IsSendingAttachment;
    /// <summary>Something is staged in this conversation, on its way or not.</summary>
    public bool HasStaged => CurrentPhotos.Count > 0;
    /// <summary>Something is staged in any conversation, in any window.</summary>
    public bool HasPhotoDrafts => staged.Any;
    public string PhotoName => visiblePhotos is [var photo] ? photo.File?.Name ?? (photo.IsGif ? "GIF" : "Photo") : visiblePhotos.Length > 1 ? $"{visiblePhotos.Length} photos" : "";
    public string PhotoDetail => visiblePhotos is [var photo] ? AttachmentLabel.Detail(photo.File?.Name, photo.File?.MimeType ?? photo.MimeType, photo.Bytes.Length)
        : visiblePhotos.Length > 1 ? $"{visiblePhotos.Sum(item => item.Bytes.LongLength) / (1024.0 * 1024):0.#} MB total" : "";
    public bool CanSendPhoto => CurrentPhotos.Count > 0 && CurrentPhotos.All(photo => photo.Allowed) && live && !IsBusy;
    public IReadOnlyList<DraftPreview> PhotoPreviews => visiblePhotoPreviews;
    // Preflight retains the draft. Submission hands its preview to the optimistic
    // history row in one UI turn; accepting the receipt then changes no viewport size.
    // A recording is reviewed in its own player rather than as a tile on the strip (see StagedRecording).
    public bool ShowPhotoPreview => visiblePhotos.Length > 0 && !IsRecordingDraft;
    public double PhotoPreviewOpacity => IsSendingAttachment ? 0.55 : 1;
    private void Staged_Changed(string? chatId) { if (chatId is null || chatId == currentChat) UpdatePhoto(); }
    private void UpdatePhoto()
    {
        OnPropertyChanged(nameof(HasPhoto)); OnPropertyChanged(nameof(HasStaged));
        NotifyBusy();
        var visible = staged.Shown(currentChat).ToArray();
        if (!visiblePhotos.SequenceEqual(visible))
        {
            visiblePhotos = visible;
            visiblePhotoPreviews = visible.Select(photo => new DraftPreview(photo.Id, photo.Preview,
                photo.File?.Name ?? (photo.IsGif ? "GIF" : "Photo"),
                AttachmentLabel.Detail(photo.File?.Name, photo.File?.MimeType ?? photo.MimeType, photo.Bytes.Length),
                IsViewable(photo), photo.Width, photo.Height)).ToArray();
            OnPropertyChanged(nameof(PhotoPreviews)); OnPropertyChanged(nameof(ShowPhotoPreview));
            OnPropertyChanged(nameof(PhotoName)); OnPropertyChanged(nameof(PhotoDetail));
            OnPropertyChanged(nameof(StagedRecording));
        }
        OnPropertyChanged(nameof(CanSendPhoto));
        OnPropertyChanged(nameof(CanArrangePhotos));
        OnPropertyChanged(nameof(IsSendingAttachment));
        OnPropertyChanged(nameof(PhotoPreviewOpacity));
    }
    public void RemovePhoto(string id) { if (!IsBusy && currentChat is not null) staged.Remove(currentChat, id); }
    public void ClearPhotos() => staged.Clear();
    // The signed-in Messenger account changed: the photos shown for a Messenger conversation are the new account's own.
    public void AccountChanged() => UpdatePhoto();

    // Staged photos can be put in another order while nothing is being prepared or sent. The order shown is the order
    // sent: SendPhotoAsync reads this same list front to back for the batch and for the one-by-one path alike.
    public bool CanArrangePhotos => !IsBusy && CurrentPhotos.Count > 1;
    public bool MovePhoto(string id, int index) => CanArrangePhotos && currentChat is not null && staged.Move(currentChat, id, index);

    // The staged photos as the photo viewer takes them, and the one to open first. They carry the same local bytes the
    // send will read, under the ids the send will use, so looking at them copies, fetches and sends nothing, and the
    // draft is left exactly as it was. Null when that photo is not one the viewer shows (a document, say).
    public (MessageAttachment Selected, IReadOnlyList<MessageAttachment> Photos)? StagedForViewing(string id)
    {
        var viewable = visiblePhotos.Where(IsViewable).ToArray();
        var index = Array.FindIndex(viewable, photo => photo.Id == id);
        if (index < 0) return null;
        var attachments = viewable.Select(photo => photo.IsImage ? photo.PendingPicture() : ViewingVideo(photo)).ToArray();
        return (attachments[index], attachments);
    }
    private static bool IsViewable(Photo photo) =>
        photo.IsImage || photo.Type.StartsWith("video/", StringComparison.OrdinalIgnoreCase);
    private static MessageAttachment ViewingVideo(Photo photo)
    {
        var mime = photo.File?.MimeType ?? photo.MimeType;
        return new(photo.File?.Name ?? "Video", "video", mime, photo.Bytes.LongLength, false, false, false, photo.Id,
            DraftMediaStore.Put(photo.Id, photo.Bytes, mime), Width: photo.Width, Height: photo.Height);
    }

    public async Task PastePhotoAsync(DataPackageView clipboard)
    {
        if (IsBusy || currentChat is null || RefusedWhileRecording()) return;
        if (!staged.HasRoom(currentChat)) { Status = StagedAttachments<Photo>.NoRoom; return; }
        var place = staged.PlaceFor(currentChat);
        // A GIF copied as a file (for example from the Windows emoji panel) is staged as is, so it stays animated, and a document as attaching it would (AttachmentPaste).
        Func<Task<IReadOnlyList<StorageFile?>>>? read = clipboard.Contains(StandardDataFormats.StorageItems)
            ? async () => (await clipboard.GetStorageItemsAsync()).Select(item => item as StorageFile).ToArray() : null;
        var said = await AttachmentPaste.StageAsync(holds.Begin, read, TypeOf, clipboard.Contains(StandardDataFormats.Bitmap),
            async files =>
            {
                Advisory(files.Count > 1 ? "Preparing photos..." : TypeOf(files[0]) == "image/gif" ? "Preparing GIF..." : "Preparing file...");
                await StageFilesAsync(place, files, await ProfileEpochs.ReadAsync(tokens));
            },
            () => StagePastedPictureAsync(place, clipboard));
        if (said is not null) Status = said;
    }

    // The copied picture, re-encoded. Runs under the paste's hold (AttachmentPaste).
    private async Task StagePastedPictureAsync(StagingPlace place, DataPackageView clipboard)
    {
        Advisory("Preparing clipboard photo...");
        var at = await ProfileEpochs.ReadAsync(tokens);
        using var source = await OpenClipboardImageAsync(clipboard);
        var (bytes, mimeType) = await ClipboardPhotoEncoder.EncodeAsync(source);
        using var encoded = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(encoded.GetOutputStreamAt(0)))
        { writer.WriteBytes(bytes); await writer.StoreAsync(); }
        var dimensions = await ReadPhotoDimensionsAsync(encoded);
        // Decoded in the photo's own shape, so its tile crops it the way the viewer will show it and it can grow
        // into the viewer without changing shape on the way.
        var decode = StagedPhotoOrder.PreviewDecode(dimensions.Width, dimensions.Height);
        var preview = new BitmapImage { DecodePixelWidth = decode.Width, DecodePixelHeight = decode.Height };
        encoded.Seek(0); await preview.SetSourceAsync(encoded);
        if (!await at.StillAsync()) { Status = "Connection changed. Paste the photo again."; return; }
        var permission = await backend.GetFilePermissionAsync(place.ChatId, StagedAttachment.Picture(bytes, mimeType));
        if (!permission.Allowed) { Status = permission.Reason; return; }
        if (!TryAdd(place, [new(Guid.NewGuid().ToString("N"), bytes, preview, at.Profile, true, MimeType: mimeType, Width: dimensions.Width, Height: dimensions.Height)])) return;
        // The photo appearing in the composer says it is ready.
        Advisory("Photo ready. Add text if you like, then press Enter to send.");
    }
    private static async Task<IRandomAccessStream> OpenClipboardImageAsync(DataPackageView clipboard)
    {
        if (clipboard.Contains(StandardDataFormats.Bitmap)) return await (await clipboard.GetBitmapAsync()).OpenReadAsync();
        var items = await clipboard.GetStorageItemsAsync();
        if (items.Count != 1 || items[0] is not StorageFile file || !TypeOf(file).StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException();
        return await file.OpenReadAsync();
    }
    private bool TryAdd(StagingPlace place, IReadOnlyList<Photo> additions)
    {
        if (staged.Add(place, additions) is not { } refused) return true;
        Status = refused;
        return false;
    }
    // The pending tile must reserve the same aspect ratio as the eventual provider copy. A decoded thumbnail's
    // dimensions are not the original dimensions, and clipboard previews may request both width and height.
    private static async Task<(double? Width, double? Height)> ReadPhotoDimensionsAsync(IRandomAccessStream source)
    {
        try
        {
            source.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(source);
            return decoder.OrientedPixelWidth > 0 && decoder.OrientedPixelHeight > 0 &&
                (ulong)decoder.OrientedPixelWidth * decoder.OrientedPixelHeight <= 80_000_000
                ? (decoder.OrientedPixelWidth, decoder.OrientedPixelHeight) : (null, null);
        }
        catch (Exception) { return (null, null); }
    }

    // The send's rules are AttachmentSend's (Presentation, run by the harness); this keeps the draft in step with it.
    public async Task<bool> SendPhotoAsync(string text, Action<Func<bool>?>? textLeaving = null, Action? textReturned = null)
    {
        if (!CanSendPhoto || currentChat is null) return false;
        var target = currentChat;
        using var hold = holds.Begin();
        // Every submitted photo leaves the draft (a refused one is on its row, with Retry); only an unsubmitted remainder is shown again at the end.
        using var departure = staged.Leave(target);
        if (departure is null) return false;
        // The gate words queued during this upload wait on is in place before the send first calls the composer back.
        var sending = sender.Prepare(target, departure.Files, text, new SendView(this, departure, textLeaving, textReturned));
        departure.Tail = sending.Accepted;
        return await sending.RunAsync();
    }

    // The draft's side of a send: its notices, the strips handing tiles to their rows, and the photos leaving the draft.
    private sealed class SendView(AttachmentTransfers transfers, StagedAttachments<Photo>.Departure departure, Action<Func<bool>?>? textLeaving, Action? textReturned) : IAttachmentSendView
    {
        public void Notice(string text) => transfers.Status = text;
        public void Advise(string text) => transfers.Advisory(text);
        public void Drawn(IReadOnlyCollection<string> ids) => departure.Drawn(ids);
        public void Submitted(IReadOnlyCollection<string> ids) => departure.Taken(ids);
        public void TextLeaving(Func<bool>? withhold) => textLeaving?.Invoke(withhold);
        public void TextReturned() => textReturned?.Invoke();
    }

    /// <summary>
    /// Enter during an upload (AttachmentBatchRules.WhileUploading), from any window.
    /// Words to send after the attachment uploading to <paramref name="chatId"/> now: drawn under it at once, submitted
    /// once it and everything queued before were accepted, and withheld otherwise (After then says false, and the caller
    /// gives the words back). Withhold stops them while they wait (WordsLeaving.Take). Null when nothing is uploading there.
    /// Throws, before anything is added, when a hundred sends are already pending. Nothing here sends by itself: the words
    /// are what the user pressed Enter on.
    /// </summary>
    public (Task<bool> After, Func<bool> Withhold)? QueueAfterUpload(string chatId, string text)
    {
        if (staged.SendTo(chatId) is not { Tail: { } after } upload) return null;
        var (localId, accepted) = outbox.SendAfter(chatId, text, after);
        upload.Tail = accepted;
        return (after, () => outbox.Withhold(localId));
    }
}
