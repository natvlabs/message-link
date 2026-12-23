using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using Windows.Storage.Streams;

namespace MessageLink.App.Services;

// Send later with the staged photos and files, and Edit on a scheduled message with photos or files (protocol 37): its files come
// back to this composer with its words. The server keeps nothing of a message taken back, so every file is read and made ready here first, and added only once the edit has taken the message back: a file that cannot be read, or a
// composer that could not take them, leaves the message scheduled rather than losing them.
public sealed partial class AttachmentTransfers
{
    /// <summary>
    /// Send later with the photos and files staged in this conversation, checked as Send checks them (<see cref="CanSendPhoto"/>): <paramref name="schedule"/> is handed
    /// them in the order shown, and they leave the composer only once it says the message was kept. Nothing else, in any window, can take or change them meanwhile.
    /// </summary>
    public async Task<bool> ScheduleStagedAsync(Func<IReadOnlyList<ScheduledAttachment>, Task<bool>> schedule)
    {
        if (!CanSendPhoto || currentChat is null) return false;
        using var hold = holds.Begin();
        using var departure = staged.Leave(currentChat, schedule: true);
        if (departure is null || !await schedule([.. departure.Files.Select(photo => new ScheduledAttachment(photo.SendFile, Pixels(photo.Width), Pixels(photo.Height)))])) return false;
        departure.Taken([.. departure.Files.Select(photo => photo.Id)]);
        return true;
    }

    // A held file's bytes, as staged (a staged file is already in memory, under its conversation's limit).
    private static async Task<byte[]> ReadHeldAsync(AttachmentFile file, CancellationToken cancellationToken)
    {
        await using var source = await file.OpenRead(cancellationToken);
        using var copy = new MemoryStream(checked((int)file.Length));
        await source.CopyToAsync(copy, cancellationToken);
        return copy.ToArray();
    }

    private static int? Pixels(double? measured) => measured is > 0 and <= int.MaxValue ? (int)measured.Value : null;

    /// <summary>A scheduled message's files, read and ready for this composer, waiting for its Edit to be taken.</summary>
    public sealed class TakenBack
    {
        internal TakenBack(StagingPlace place, IReadOnlyList<Photo> files) { Place = place; Files = files; }
        internal StagingPlace Place { get; }
        internal IReadOnlyList<Photo> Files { get; }
    }

    /// <summary>
    /// Reads <paramref name="files"/> (the attachments of a scheduled row, read from the server by id, or from <paramref name="held"/>: the same files as this run staged them,
    /// for a stand-in the server may never have made) and makes their tiles. Null, with the reason in Status, when one cannot be read or this composer could not take them now
    /// (another attachment is waiting in it or on its way); nothing has changed then.
    /// </summary>
    public async Task<TakenBack?> PrepareTakenBackAsync(string chatId, IReadOnlyList<MessageAttachment> files, IReadOnlyList<ScheduledAttachment>? held = null,
        CancellationToken cancellationToken = default)
    {
        if (RefusedWhileRecording()) return null;
        // Another attachment is being prepared, sent or scheduled: this waits for it, so the files read here never meet a composer still changing.
        if (IsBusy) { Status = "Wait for the attachment on its way to finish, then choose Edit again."; return null; }
        if (staged.In(chatId).Count > 0 || !staged.HasRoom(chatId))
        { Status = "Send or remove the attachment in this conversation before editing a scheduled message with files."; return null; }
        // The composer's own limits, all its conversations' drafts counted, asked before the edit: once the message is taken back these files are only here.
        if (staged.Refusal(chatId, [.. files.Select(file => new AttachmentBatchItem(file.MimeType ?? "application/octet-stream", file.Size ?? 0))]) is { } problem)
        { Status = problem; return null; }
        var place = staged.PlaceFor(chatId);
        using var hold = holds.Begin();
        var at = await ProfileEpochs.ReadAsync(tokens);
        var prepared = new List<Photo>(files.Count);
        foreach (var (attachment, index) in files.Select((attachment, index) => (attachment, index)))
        {
            byte[] bytes;
            try { bytes = held is null ? await ReadAsync(attachment, AttachmentBatchRules.FileBytesLimit(chatId), cancellationToken) : await ReadHeldAsync(held[index].File, cancellationToken); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { Status = "Couldn't edit this message: its files couldn't be read."; return null; }
            var mimeType = attachment.MimeType ?? "application/octet-stream";
            var name = attachment.Name ?? "Attachment";
            var file = new AttachmentFile(name, mimeType, bytes.Length,
                ct => { ct.ThrowIfCancellationRequested(); return Task.FromResult<Stream>(new MemoryStream(bytes, false)); }, attachment.IsVoiceNote, attachment.DurationSeconds);
            ImageSource preview = new BitmapImage();
            (double? Width, double? Height) dimensions = (attachment.Width, attachment.Height);
            if (mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                // Decoded in the photo's own shape, as a forwarded or pasted photo's tile is.
                using var encoded = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(encoded.GetOutputStreamAt(0))) { writer.WriteBytes(bytes); await writer.StoreAsync(); }
                dimensions = await ReadPhotoDimensionsAsync(encoded);
                var decode = StagedPhotoOrder.PreviewDecode(dimensions.Width, dimensions.Height);
                var picture = new BitmapImage { DecodePixelWidth = decode.Width, DecodePixelHeight = decode.Height };
                encoded.Seek(0); await picture.SetSourceAsync(encoded);
                preview = picture;
            }
            prepared.Add(new(Guid.NewGuid().ToString("N"), bytes, preview, at.Profile, true, mimeType == "image/gif", file, mimeType, dimensions.Width, dimensions.Height));
        }
        if (!await at.StillAsync()) { Status = "Connection changed. Choose Edit again."; return null; }
        return new TakenBack(place, prepared);
    }

    /// <summary>
    /// The edit took the message back with <paramref name="left"/> files still to go: the last that many of those read (a message sending while its files were read went on
    /// from the first) are staged in their conversation, shown by any window, this one still open or not. Never lost: the server holds nothing of them now, so where they
    /// would be refused (room was checked before the edit, and something was added meanwhile) they are kept all the same, and this composer says why above the box.
    /// </summary>
    public void AddTakenBack(TakenBack taken, int left)
    {
        // More left than were read (the message changed between the window's look and the server's answer): the window checks the row again just before it asks, so this
        // is a race it lost; what was read still joins, and the count says what could not.
        if (left > taken.Files.Count) AppLog.Write($"scheduled-send edit files_missing={left - taken.Files.Count}");
        var files = taken.Files.Skip(Math.Max(0, taken.Files.Count - left)).ToList();
        if (files.Count == 0 || TryAdd(taken.Place, files)) return;
        if (!staged.Keep(taken.Place, files)) AppLog.Write("scheduled-send edit files_unkept reason=account_unknown");
    }
}
