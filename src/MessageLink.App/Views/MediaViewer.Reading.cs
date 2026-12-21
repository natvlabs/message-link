using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Storage.Streams;

namespace MessageLink.App.Views;

// What the viewer draws and where it comes from; ViewerMedia decides when.
public sealed partial class MediaViewer
{
    // Shape: the photo's own size, whose proportions the window takes. None for the thumbnail a photo grows out of, whose window is
    // already placed.
    private sealed record ViewerPhoto(BitmapImage Bitmap, (uint Width, uint Height)? Shape = null);

    private sealed class ViewerClip(IRandomAccessStream stream, string mimeType) : IDisposable
    {
        public MediaSource Source { get; } = MediaSource.CreateFromStream(stream, mimeType);
        public void Dispose() { Source.Dispose(); stream.Dispose(); }
    }

    private sealed class Reading(MediaViewer viewer) : IViewerSource<ViewerPhoto, ViewerClip>
    {
        public async Task<ViewerPhoto?> HeldAsync(MessageAttachment media, CancellationToken token)
        {
            var previews = AttachmentPreviews.For(App.Ports.MediaReader);
            await previews.CheckScopeAsync(token);
            return previews.Sharpest(media) is { } copy
                ? new(copy, PhotoOpenTransition.ShapeOf(media.Width, media.Height, copy.DecodePixelWidth, copy.DecodePixelHeight)) : null;
        }

        public async Task<ViewerPhoto> ReadPhotoAsync(MessageAttachment photo, IProgress<CopyProgress> progress, CancellationToken token)
        {
            var bytes = await App.Ports.MediaReader.ReadImageAsync(photo, token);
            progress.Report(new(bytes.LongLength, bytes.LongLength));
            token.ThrowIfCancellationRequested();
            using var stream = new InMemoryRandomAccessStream();
            await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                using var writer = new DataWriter(stream.GetOutputStreamAt(0));
                writer.WriteBytes(bytes); await writer.StoreAsync();
            }, token);
            await viewer.WaitForGrowthAsync(token);
            token.ThrowIfCancellationRequested();
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 || (ulong)decoder.PixelWidth * decoder.PixelHeight > 80_000_000)
                throw new InvalidOperationException("Image too large.");
            // As shown, after its EXIF turn: BitmapImage turns the picture before scaling it to these (AttachmentPreviews).
            var (width, height) = (decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
            var scale = Math.Min(1, Math.Min(3840.0 / width, 3840.0 / height));
            var bitmap = new BitmapImage { DecodePixelWidth = Math.Max(1, (int)(width * scale)), DecodePixelHeight = Math.Max(1, (int)(height * scale)) };
            stream.Seek(0); await bitmap.SetSourceAsync(stream);
            return new(bitmap, (width, height));
        }

        // Authenticated, bounded download stays in memory; no plaintext temporary media file.
        public async Task<ViewerClip> ReadVideoAsync(MessageAttachment video, IProgress<CopyProgress> progress, CancellationToken token)
        {
            using var stream = new InMemoryRandomAccessStream();
            using var output = stream.AsStreamForWrite();
            await App.Ports.AttachmentBackend.CopyToAsync(video, output, progress, token);
            await output.FlushAsync(token);
            token.ThrowIfCancellationRequested();
            // The clone keeps the bytes after the stream they were written through is disposed.
            var clip = stream.CloneStream();
            clip.Seek(0);
            try { return new(clip, video.MimeType ?? "video/mp4"); }
            catch { clip.Dispose(); throw; }
        }
    }

    private readonly ViewerMedia<ViewerPhoto, ViewerClip> media;
    // The photo or video the viewer is on, whatever is on screen yet: its counter, Save and Copy are this one's.
    private MessageAttachment? Asked => media.State.Asked;
    private ViewerPhoto? drawnPhoto;
    private ViewerClip? playing;
    private ViewerShowing drawnAs;

    private void Draw()
    {
        var state = media.State;
        var isVideo = state.Asked is { } asked && ThreadPhotos.IsVideo(asked);
        DrawVideo(state.Clip, isVideo ? state.Picture : null);
        // The photo asked for, sharper: only its own copy gives way to it in place. Anything else is another photo.
        DrawPhoto(isVideo ? null : state.Picture, state.Showing, sharpens: drawnAs == ViewerShowing.Copy && state.Showing == ViewerShowing.Original);
        drawnAs = state.Showing;
        // The previous photo, still up while this one is read, is not this one to zoom or to copy.
        ZoomSlider.IsEnabled = copyImage.IsEnabled = state.ShowsAsked;
        PhotoScroll.ZoomMode = state.ShowsAsked ? ZoomMode.Enabled : ZoomMode.Disabled; // A pinch, which never comes through Zoom.
        // There is no photo to land on, so a growth still in flight goes rather than sitting under an explanation of why.
        if (state.Notice == ViewerNotice.NotOpened) EndOpen(fade: false);
        DrawWords();
    }

    private void DrawPhoto(ViewerPhoto? photo, ViewerShowing showing, bool sharpens)
    {
        if (ReferenceEquals(drawnPhoto, photo)) return;
        HideSoftPhoto();
        // Resizing the window takes the zoom back to the whole photo. One already zoomed into its copy keeps the window the copy gave it,
        // which is the original's to within a rounded pixel.
        var keepsZoom = sharpens && drawnPhoto?.Shape is not null && PhotoScroll.ZoomFactor > 1.001f;
        drawnPhoto = photo;
        if (photo is null) { Photo.Source = null; Photo.Visibility = Visibility.Collapsed; return; }
        // A growth in flight is smaller than the photo, so showing the photo now would put it at full size around a small copy of itself. It
        // waits behind the stand-in and is revealed as that lands.
        if (HoldsPhotoBack)
        {
            Photo.Source = photo.Bitmap;
            if (showing == ViewerShowing.Original) OpenPhotoReady();
        }
        else
        {
            if (sharpens) FadeSoftPhoto(Photo.Source);
            else PhotoScroll.ChangeView(0, 0, 1, true);
            Photo.Source = photo.Bitmap;
            Photo.Visibility = Visibility.Visible;
        }
        if (photo.Shape is { } shape && !keepsZoom) ImageDimensionsChanged?.Invoke(shape.Width, shape.Height);
    }

    // The copy stays over the original for a moment and fades, so the photo comes into focus rather than changing in one frame.
    private void FadeSoftPhoto(ImageSource copy)
    {
        SoftPhoto.Source = copy;
        Motion.SetOpacity(SoftPhoto, 1);
        SoftPhoto.Visibility = Visibility.Visible;
        Motion.FadeOut(SoftPhoto, PhotoOpenTransition.LandingFadeMilliseconds, () => DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(SoftPhoto.Source, copy)) HideSoftPhoto();
        }));
    }

    private void HideSoftPhoto()
    {
        SoftPhoto.Visibility = Visibility.Collapsed;
        SoftPhoto.Source = null;
    }

    // The player shows the still as its poster until the first frame, and its controls once there is something to play.
    private void DrawVideo(ViewerClip? clip, ViewerPhoto? still)
    {
        if (!ReferenceEquals(Video.PosterSource, still?.Bitmap)) Video.PosterSource = still?.Bitmap;
        Video.Visibility = clip is null && still is null ? Visibility.Collapsed : Visibility.Visible;
        if (ReferenceEquals(playing, clip)) return;
        if (Video.MediaPlayer is { } player)
        {
            player.MediaFailed -= VideoFailed; player.Pause();
            // The element never disposes the player it made, and Windows then keeps the video's decoded frames after the window
            // closes: about 250 MB for a 4K clip, against 30 MB disposed (WindowsAppSDK 2.7.2). The next Source makes another.
            Video.Source = null;
            Video.SetMediaPlayer(null);
            player.Dispose();
        }
        playing = clip;
        Video.AreTransportControlsEnabled = clip is not null;
        if (clip is null) return;
        Video.Source = clip.Source;
        Video.MediaPlayer.MediaFailed += VideoFailed;
        // A GIF clip read whole saves from the host's copy from here on (MediaProxy), whatever its account's scope said at opening.
        SaveButton.IsEnabled = Asked is { } video && App.Ports.Attachments.CanSave(video);
    }

    // Nothing is said over a photo still growing out of its thumbnail.
    private void DrawWords()
    {
        // A count that changes with every part is not read out each time.
        AutomationProperties.SetLiveSetting(Status, media.State.Notice == ViewerNotice.Downloading
            ? AutomationLiveSetting.Off : AutomationLiveSetting.Polite);
        Say(openGrowing ? "" : media.State.Words);
    }

    private void Say(string words)
    {
        Status.Text = words;
        Status.Visibility = words.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // Why a photo or video would not open: the line gives the provider, the kind of failure and how far it got.
    private static void GaveUp(ViewerFailure gone) =>
        MessageLink.App.Services.AppLog.Write(MessageLink.App.Services.MediaViewerFailure.Line(gone.IsVideo, gone.Media.Id, gone.Failure, gone.Received,
            gone.Media.Size, (long)gone.Took.TotalMilliseconds, gone.Tries));
}
