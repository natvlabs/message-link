using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using Windows.Storage;

namespace MessageLink.App.Services;

// One window's attachments: picking, pasting, staging, sending and saving. What is staged is shared by every window (StagedAttachments); each window has one
// of these over it (ForAnotherWindow).
public sealed partial class AttachmentTransfers : ObservableObject, MessageLink.Presentation.ViewModels.INoticeSource, IDisposable
{
    private readonly IAttachmentBackend backend;
    private readonly IAccessTokenStore tokens;
    private readonly Outbox outbox;
    private readonly IMessageSender textSender;
    private readonly AttachmentSend sender;
    private readonly StagedAttachments<Photo> staged;
    // This window's own operations under way, whatever conversation they are for.
    private readonly AttachmentHolds holds = new();

    public AttachmentTransfers(IAttachmentBackend backend, IAccessTokenStore tokens, Outbox outbox, IMessageSender textSender, DraftOwners? owners = null)
        : this(backend, tokens, outbox, textSender, new StagedAttachments<Photo>(owners)) { }

    private AttachmentTransfers(IAttachmentBackend backend, IAccessTokenStore tokens, Outbox outbox, IMessageSender textSender, StagedAttachments<Photo> staged)
    {
        this.backend = backend; this.tokens = tokens; this.outbox = outbox; this.textSender = textSender; this.staged = staged;
        sender = new(backend, tokens, outbox, textSender, AppLog.Write);
        staged.Changed += Staged_Changed;
        holds.Changed += (_, _) => NotifyBusy();
    }

    /// <summary>The attachments of another window, over what is staged here. Disposed with that window; what is staged stays.</summary>
    public AttachmentTransfers ForAnotherWindow() => new(backend, tokens, outbox, textSender, staged);

    public void Dispose() => staged.Changed -= Staged_Changed;

    private Window? owner;
    private bool allowed, live;
    private string status = "";
    private long selection;
    /// <summary>This window has an attachment operation under way: it stays open for it.</summary>
    public bool IsWorking => holds.IsBusy;
    /// <summary>Nothing can be staged or sent here now: this window is working, or what is staged in its conversation is on its way from any window.</summary>
    public bool IsBusy => IsWorking || staged.IsLeaving(currentChat);
    // Said only when it changed: it closes the notice bar (ConversationView.Notices), which would take away what an operation said as it ended.
    private bool wasBusy;
    private void NotifyBusy()
    {
        if (IsBusy == wasBusy) return;
        wasBusy = !wasBusy;
        OnPropertyChanged(nameof(IsBusy)); OnPropertyChanged(nameof(CanSend)); OnPropertyChanged(nameof(CanSendPhoto)); OnPropertyChanged(nameof(CanArrangePhotos));
    }
    public bool CanSend => allowed && live && !IsBusy;
    // Raised on every write, the same text included: a notice is said each time it is set. A refusal repeated after its bar closed (its X, a
    // conversation switch, an operation starting) would otherwise raise nothing and show nothing.
    public string Status { get => status; private set { if (!markingAdvisory) StatusIsAdvisory = false; status = value; OnPropertyChanged(); } }
    // See INoticeSource: shown unless it is progress or success, which the conversation itself already reports.
    public bool StatusIsAdvisory { get; private set; }
    private bool markingAdvisory;
    private void Advisory(string text)
    {
        markingAdvisory = true; StatusIsAdvisory = true;
        try { Status = text; } finally { markingAdvisory = false; }
    }
    public void Initialize(Window window) => owner = window;
    public void SetLive(bool value) { live = value; OnPropertyChanged(nameof(CanSend)); OnPropertyChanged(nameof(CanSendPhoto)); }
    public async Task SelectAsync(string? chatId)
    {
        currentChat = chatId; UpdatePhoto();
        var revision = ++selection; allowed = false; OnPropertyChanged(nameof(CanSend));
        if (chatId is null) return;
        try
        {
            var permission = await backend.GetPermissionAsync(chatId);
            if (revision != selection) return;
            allowed = permission.Allowed;
        }
        catch (Exception) { }
        finally { if (revision == selection) { OnPropertyChanged(nameof(CanSend)); OnPropertyChanged(nameof(CanSendPhoto)); } }
    }

    public async Task ChooseAndSendAsync(string chatId, string chatTitle, XamlRoot root, bool gifOnly = false)
    {
        if (!CanSend || owner is null || RefusedWhileRecording()) return;
        using var hold = holds.Begin();
        var place = staged.PlaceFor(chatId);
        try
        {
            var at = await ProfileEpochs.ReadAsync(tokens);
            var picker = new FileOpenPicker(owner.AppWindow.Id);
            picker.FileTypeFilter.Add(gifOnly ? ".gif" : "*");
            var chosen = await picker.PickMultipleFilesAsync();
            if (chosen.Count == 0) return;
            var files = new List<StorageFile>();
            foreach (var item in chosen) files.Add(await StorageFile.GetFileFromPathAsync(item.Path));
            await StageFilesAsync(place, files, at);
        }
        catch (Exception) { Status = "Could not prepare the attachment. Check the file and connection, then try again."; }
    }

    // Dropped photos are staged in their original order and sent with Enter. Multiple non-image files remain refused.
    // read gives what was dropped; it runs under the drop's hold (AttachmentDrop), so the window stays open until the files are staged.
    public async Task StageDroppedAsync(StagingPlace place, Func<Task<IReadOnlyList<IStorageItem>>> read)
    {
        var chatId = place.ChatId;
        if (!CanSend || currentChat != chatId || RefusedWhileRecording()) return;
        var said = await AttachmentDrop.StageAsync<StorageFile>(holds.Begin,
            async () => (await read()).Select(item => item as StorageFile).ToArray(),
            () => currentChat == chatId,
            async files => await StageFilesAsync(place, files, await ProfileEpochs.ReadAsync(tokens)));
        if (said is not null) Status = said;
    }

    private static string TypeOf(StorageFile file) => FileTypes.Sent(file.Name, file.ContentType);

    // Full size, turned the way it is shown, and with no metadata (the re-encoder writes none, so no location goes).
    // Null when Windows cannot read it (no HEIF codec) or it is past 64 megapixels.
    private static async Task<byte[]?> ToJpegAsync(byte[] original, long limit)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            using var photo = await new MessageLink.WindowsPlatform.WindowsPhotoReencoder().DecodeAsync(original, 64_000_000, CancellationToken.None);
            if (photo is null) { AppLog.Write("attachment heic converted=no reason=too_large"); return null; }
            var jpeg = await photo.EncodeJpegAsync(Math.Max(photo.Width, photo.Height), 0.92f);
            AppLog.Write($"attachment heic converted=yes kb_in={original.Length / 1024} kb_out={jpeg.Length / 1024} ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds}");
            return jpeg.Length <= limit ? jpeg : null;
        }
        catch (Exception failure) { AppLog.Write($"attachment heic converted=no reason={failure.GetType().Name}"); return null; }
    }

    private async Task StageFilesAsync(StagingPlace place, IReadOnlyList<StorageFile> files, ProfileEpoch at)
    {
        if (files.Count == 0) return;
        var chatId = place.ChatId;
        var described = new List<(StorageFile File, long Size)>();
        foreach (var file in files)
        {
            var size = checked((long)(await file.GetBasicPropertiesAsync()).Size);
            described.Add((file, size));
        }
        if (staged.Refusal(chatId, [.. described.Select(item => new AttachmentBatchItem(TypeOf(item.File), item.Size))]) is { } refused) { Status = refused; return; }
        var prepared = new List<Photo>();
        foreach (var (file, size) in described)
        {
            var attachment = new AttachmentFile(file.Name, TypeOf(file),
                size, async ct =>
                {
                    ct.ThrowIfCancellationRequested();
                    return string.IsNullOrEmpty(file.Path) ? await file.OpenStreamForReadAsync()
                        : new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                });
            var permission = await backend.GetFilePermissionAsync(chatId, attachment);
            if (!permission.Allowed) { Status = permission.Reason; return; }
            await using var source = await attachment.OpenRead(CancellationToken.None);
            var limit = AttachmentBatchRules.FileBytesLimit(chatId);
            if (await ReadStagedAsync(source, size, limit) is not { } bytes) { Status = AttachmentBatchRules.FileTooLarge(chatId); return; }
            var (name, mimeType) = (attachment.Name, attachment.MimeType);
            if (AttachmentBatchRules.ConvertsToJpeg(mimeType))
            {
                if (await ToJpegAsync(bytes, limit) is not { } jpeg) { Status = "Could not read this photo. Save it as a JPEG and try again."; return; }
                (bytes, name, mimeType) = (jpeg, Path.ChangeExtension(name, ".jpg"), "image/jpeg");
            }
            var preview = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 240 };
            using var thumbnail = await file.GetThumbnailAsync(Windows.Storage.FileProperties.ThumbnailMode.SingleItem, 240);
            if (thumbnail is not null) await preview.SetSourceAsync(thumbnail);
            (double? Width, double? Height) dimensions = (null, null);
            if (mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                using var original = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
                dimensions = await ReadPhotoDimensionsAsync(original);
            }
            var content = bytes;
            var ready = new AttachmentFile(name, mimeType, content.Length,
                ct => { ct.ThrowIfCancellationRequested(); return Task.FromResult<Stream>(new MemoryStream(content, false)); });
            prepared.Add(new(Guid.NewGuid().ToString("N"), content, preview, at.Profile, true, mimeType == "image/gif", ready,
                Width: dimensions.Width, Height: dimensions.Height));
        }
        if (!await at.StillAsync()) { Status = "Connection changed. Choose the file again."; return; }
        if (TryAdd(place, prepared)) Status = "";
    }

    // The whole file, or null past the conversation's limit (AttachmentBatchRules.FileBytesLimit). The buffer starts at
    // the size the file reported, so a large video is read into one allocation and handed over as it is, where growing
    // from nothing would reallocate it on the large-object heap up to 64 MB and then copy it once more. A size that turns
    // out wrong (a cloud placeholder, a file still growing) falls back to growing and copying. Read off the
    // interface thread; the caller resumes there for the preview.
    private static async Task<byte[]?> ReadStagedAsync(Stream source, long size, long limit)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        using var memory = new MemoryStream((int)Math.Clamp(size, 0, limit));
        var buffer = new byte[65536];
        int read;
        while ((read = await source.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            if (memory.Length + read > limit) return null;
            memory.Write(buffer, 0, read);
        }
        var exact = memory.Length == memory.Capacity;
        var bytes = exact ? memory.GetBuffer() : memory.ToArray();
        AppLog.Write($"attachment staged kb={bytes.Length / 1024} exact={exact} ms={(long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds}");
        return bytes;
    }

    public bool CanSave(MessageAttachment attachment) => backend.CanSave(attachment);

    // A small file read into memory to show what it holds, such as a shared contact card. Nothing is written to disk,
    // and a file that runs past the limit is abandoned partway rather than read to the end.
    public async Task<byte[]> ReadAsync(MessageAttachment attachment, long limit, CancellationToken cancellationToken = default)
    {
        using var buffer = new BoundedBuffer(limit);
        await backend.CopyToAsync(attachment, buffer, cancellationToken);
        return buffer.ToArray();
    }
    private sealed class BoundedBuffer(long limit) : Stream
    {
        private readonly MemoryStream bytes = new();
        public byte[] ToArray() => bytes.ToArray();
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => bytes.Length;
        public override long Position { get => bytes.Length; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (bytes.Length + buffer.Length > limit) throw new InvalidDataException("The file is larger than a preview reads.");
            bytes.Write(buffer);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        { Write(buffer.Span); return ValueTask.CompletedTask; }
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        { Write(buffer.AsSpan(offset, count)); return Task.CompletedTask; }
        protected override void Dispose(bool disposing) { if (disposing) bytes.Dispose(); base.Dispose(disposing); }
    }

    // message: the one it came in, which names a saved voicemail.
    public async Task SaveAsync(MessageAttachment attachment, ChatMessage? message = null)
    {
        if (IsBusy || owner is null || !CanSave(attachment)) return;
        using var hold = holds.Begin(); string? temporary = null;
        Advisory("");
        try
        {
            var name = ReceivedFiles.SaveName(attachment, message, TimeZoneInfo.Local);
            var picker = new FileSavePicker(owner.AppWindow.Id) { SuggestedFileName = name };
            // The file keeps the ending it has. With none (an unknown type, application/octet-stream) the dialog offers all
            // files ("*"), which adds nothing to the name, where a made-up .bin ending would leave a zip that nothing opens.
            if (ReceivedFiles.Ending(name) is { } ending) picker.FileTypeChoices.Add(ending.ToUpperInvariant() + " file", new List<string> { Path.GetExtension(name) });
            else picker.FileTypeChoices.Add("All files", new List<string> { "*" });
            var chosen = await picker.PickSaveFileAsync();
            if (chosen is null) return;
            Advisory("Saving attachment...");
            temporary = Path.Combine(Path.GetDirectoryName(chosen.Path)!, ".messages-" + Guid.NewGuid().ToString("N") + ".partial");
            await using (var destination = await Task.Run(() => new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous)))
            { await backend.CopyToAsync(attachment, destination); await destination.FlushAsync(); }
            // Marked as from the internet before the move, so the file never stands under its own name without the mark.
            await Task.Run(() => { ReceivedFiles.MarkFromInternet(temporary); File.Move(temporary, chosen.Path, true); }); temporary = null;
            Advisory("Attachment saved.");
        }
        catch (MessageLink.Core.Backend.BackendException ex) { Status = ex.Message; }
        catch (Exception) { Status = "Could not save the attachment. Check the connection, size limit and destination."; }
        finally
        {
            if (temporary is not null) { try { await Task.Run(() => File.Delete(temporary)); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }
    }
}
