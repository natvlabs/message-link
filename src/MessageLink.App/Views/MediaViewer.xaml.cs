using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

public sealed partial class MediaViewer : UserControl
{
    private IReadOnlyList<MessageAttachment> gallery = [];
    private int photoIndex;
    private bool syncingZoom, fetchingEarlier;
    private readonly MenuFlyoutItem copyImage = new() { Text = "Copy image", Icon = new SymbolIcon(Symbol.Copy) };
    private uint? panPointerId;
    private Windows.Foundation.Point panOrigin;
    private double panHorizontalOffset, panVerticalOffset;
    private bool fullScreen;
    private Microsoft.UI.Composition.CompositionRoundedRectangleGeometry? surfaceClip;
    internal event Action<uint, uint>? ImageDimensionsChanged;
    internal void SetFullScreen(bool value) { EndOpen(fade: false); fullScreen = value; UpdateClip(); }
    private void UpdateClip()
    {
        if (Visibility == Visibility.Collapsed) return;
        var visual = Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(Surface);
        if (surfaceClip is null)
        {
            surfaceClip = visual.Compositor.CreateRoundedRectangleGeometry();
            visual.Clip = visual.Compositor.CreateGeometricClip(surfaceClip);
        }
        surfaceClip.CornerRadius = new System.Numerics.Vector2(fullScreen ? 0 : 8);
        surfaceClip.Size = new System.Numerics.Vector2((float)ActualWidth, (float)ActualHeight);
    }
    internal MessageLink.App.Services.AttachmentTransfers? TransferOwner { get; set; }
    internal Func<Task<(MessageAttachment[] Photos, bool HasMore)>>? EarlierPhotos { get; set; }
    internal bool HasEarlierPhotos { get; set; }
    public event EventHandler? Dismissed;
    internal FrameworkElement TitleRegion => DragHandle;
    public event EventHandler? FullScreenRequested;
    internal void RestoreInputFocus() => CloseButton.Focus(FocusState.Programmatic);
    public MediaViewer()
    {
        // Before the XAML is read, which can already raise the zoom slider's handler.
        media = new(new Reading(this), TimeProvider.System, GaveUp);
        media.Changed += Draw;
        InitializeComponent();
        InitializeIdleControls();
        Photo.DoubleTapped += (_, args) => { args.Handled = true; FullScreenRequested?.Invoke(this, EventArgs.Empty); };
        PhotoScroll.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(PhotoScroll_PointerWheelChanged), true);
        PhotoScroll.ViewChanged += (_, _) =>
        {
            syncingZoom = true; ZoomSlider.Value = PhotoScroll.ZoomFactor; syncingZoom = false;
        };
        SizeChanged += (_, _) =>
        {
            ZoomSlider.Width = Math.Clamp(ActualWidth - 240, 60, 140);
            PhotoCounter.Visibility = ActualWidth < 380 ? Visibility.Collapsed : Visibility.Visible;
            DragHandle.Width = ActualWidth < 360 ? 20 : 68;
            UpdateClip();
        };
        KeyDown += async (_, args) =>
        {
            if (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) is Slider) return;
            if (args.Key is Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right)
            { args.Handled = true; await NavigateAsync(args.Key == Windows.System.VirtualKey.Left ? -1 : 1); }
        };
        var menu = new MenuFlyout();
        copyImage.Click += async (_, _) =>
        {
            if (Asked is not { } photo || !PhotoPresentation.IsPhoto(photo)) return;
            var transfers = TransferOwner ?? App.Ports.AttachmentsFor(XamlRoot);
            await transfers.CopyImageAsync(photo);
            if (Asked == photo && !transfers.StatusIsAdvisory)
            { SaveStatus.Text = transfers.Status; SaveStatus.Visibility = Visibility.Visible; }
        };
        menu.Items.Add(copyImage); Photo.ContextFlyout = menu;
        Unloaded += (_, _) => { EndOpen(fade: false); Release(); };
    }
    public async Task ShowAsync(MessageAttachment attachment, IReadOnlyList<MessageAttachment>? photos = null, int? selectedIndex = null,
        PhotoOpenOrigin? openFrom = null, PhotoOpenPlan? openPlan = null)
    {
        var needsFocus = Asked is null;
        // Stepping through the gallery abandons an open still in flight: the growing stand-in belongs to the photo
        // being left behind, not to the one arriving.
        if (!needsFocus) { EndOpen(fade: false); PlanClose = null; }
        gallery = photos ?? [attachment];
        photoIndex = selectedIndex ?? Math.Max(0, ThreadPhotos.IndexOf(gallery, attachment));
        EndPan();
        Visibility = Visibility.Visible;
        SaveStatus.Text = ""; SaveStatus.Visibility = Visibility.Collapsed;
        var isVideo = ThreadPhotos.IsVideo(attachment);
        PhotoScroll.Visibility = ZoomControls.Visibility = isVideo ? Visibility.Collapsed : Visibility.Visible;
        PreviousButton.Visibility = NextButton.Visibility = isVideo ? Visibility.Collapsed : Visibility.Visible;
        PhotoScroll.ChangeView(0, 0, 1, true);
        FitPhoto();
        // Only the first photo of a viewer session grows out of a thumbnail, and only when the window could work out
        // exactly where that thumbnail was. Everything else opens without the growth.
        var opening = needsFocus && !isVideo && openFrom is { } from && openPlan is { } growth && BeginOpen(from, growth);
        // Held before the read starts: with the server out of reach it fails at once, which ends the opening and gives the controls back.
        if (opening) HoldControlsForOpen();
        else TransitionHidden?.Invoke(false);
        // The thumbnail already stands for the photo while the full-size copy decodes.
        var showing = media.ShowAsync(attachment, opening ? new(openFrom!.Thumbnail) : null);
        SaveButton.IsEnabled = App.Ports.Attachments.CanSave(attachment);
        UpdateNavigation();
        if (!opening) RevealControls();
        Focus(FocusState.Programmatic);
        if (needsFocus) DispatcherQueue.TryEnqueue(() => { if (Asked == attachment && Visibility == Visibility.Visible) CloseButton.Focus(FocusState.Programmatic); });
        await showing;
    }
    private void Release()
    {
        EndPan();
        idleTimer.Stop();
        media.Clear();
    }
    // Leaving as the user asked: the photo shrinks back to its thumbnail where that is still possible, and the
    // window closes when it gets there. Otherwise it closes at once.
    public void Dismiss()
    {
        if (BeginClose()) return;
        Close();
    }
    public void Close()
    {
        EndOpen(fade: false);
        Release(); gallery = []; EarlierPhotos = null; HasEarlierPhotos = false;
        Microsoft.UI.Xaml.Hosting.ElementCompositionPreview.GetElementVisual(Surface).Clip = null;
        surfaceClip?.Dispose(); surfaceClip = null; ImageDimensionsChanged = null;
        TransferOwner = null; Visibility = Visibility.Collapsed; Dismissed?.Invoke(this, EventArgs.Empty);
    }
    private void VideoFailed(Windows.Media.Playback.MediaPlayer sender, Windows.Media.Playback.MediaPlayerFailedEventArgs args)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(sender, Video.MediaPlayer) && playing is { } clip) media.NotPlayed(clip);
        });
    }
    private void Close_Click(object sender, RoutedEventArgs args) => Dismiss();
    private void Escape_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) { args.Handled = true; Dismiss(); }
    private async void Save_Click(object sender, RoutedEventArgs args)
    {
        if (Asked is not { } attachment) return;
        var transfers = TransferOwner ?? App.Ports.AttachmentsFor(XamlRoot);
        if (transfers.IsBusy) return;
        SaveButton.IsEnabled = false;
        SaveStatus.Text = ""; SaveStatus.Visibility = Visibility.Collapsed;
        try
        {
            await transfers.SaveAsync(attachment);
            if (Asked == attachment && !transfers.StatusIsAdvisory)
            { SaveStatus.Text = transfers.Status; SaveStatus.Visibility = Visibility.Visible; }
        }
        finally { if (Asked == attachment) SaveButton.IsEnabled = transfers.CanSave(attachment); }
    }
    private void FitPhoto()
    {
        PhotoFrame.Width = Math.Max(1, PhotoScroll.ActualWidth);
        PhotoFrame.Height = Math.Max(1, PhotoScroll.ActualHeight);
    }
    private void PhotoScroll_SizeChanged(object sender, SizeChangedEventArgs args)
    { FitPhoto(); PhotoScroll.ChangeView(0, 0, 1, true); }
    private void ZoomSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs args)
    { if (!syncingZoom && PhotoScroll is not null) Zoom((float)args.NewValue / PhotoScroll.ZoomFactor, true); }
    private void Zoom(float factor, bool instant = false)
    {
        if (!media.State.ShowsAsked) return;
        var next = Math.Clamp(PhotoScroll.ZoomFactor * factor, 1, 8);
        var ratio = next / PhotoScroll.ZoomFactor;
        PhotoScroll.ChangeView((PhotoScroll.HorizontalOffset + PhotoScroll.ViewportWidth / 2) * ratio - PhotoScroll.ViewportWidth / 2,
            (PhotoScroll.VerticalOffset + PhotoScroll.ViewportHeight / 2) * ratio - PhotoScroll.ViewportHeight / 2, next, instant);
    }
    private void PhotoScroll_PointerWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        args.Handled = true;
        Zoom(args.GetCurrentPoint(PhotoScroll).Properties.MouseWheelDelta > 0 ? 1.25f : 0.8f);
    }
    private void PhotoScroll_PointerPressed(object sender, PointerRoutedEventArgs args)
    {
        var point = args.GetCurrentPoint(PhotoScroll);
        if (panPointerId is not null || args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse ||
            !point.Properties.IsLeftButtonPressed || PhotoScroll.ZoomFactor <= 1.001f) return;
        panPointerId = args.Pointer.PointerId;
        panOrigin = point.Position;
        panHorizontalOffset = PhotoScroll.HorizontalOffset;
        panVerticalOffset = PhotoScroll.VerticalOffset;
        PhotoScroll.CapturePointer(args.Pointer);
        args.Handled = true;
    }
    private void PhotoScroll_PointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (panPointerId != args.Pointer.PointerId) return;
        var point = args.GetCurrentPoint(PhotoScroll);
        if (!point.Properties.IsLeftButtonPressed) { EndPan(args.Pointer); return; }
        PhotoScroll.ChangeView(panHorizontalOffset - (point.Position.X - panOrigin.X),
            panVerticalOffset - (point.Position.Y - panOrigin.Y), null, true);
        args.Handled = true;
    }
    private void PhotoScroll_PointerReleased(object sender, PointerRoutedEventArgs args)
    { if (panPointerId == args.Pointer.PointerId) { EndPan(args.Pointer); args.Handled = true; } }
    private void PhotoScroll_PointerCanceled(object sender, PointerRoutedEventArgs args)
    { if (panPointerId == args.Pointer.PointerId) EndPan(args.Pointer); }
    private void PhotoScroll_PointerCaptureLost(object sender, PointerRoutedEventArgs args)
    { if (panPointerId == args.Pointer.PointerId) panPointerId = null; }
    private void EndPan(Microsoft.UI.Xaml.Input.Pointer? pointer)
    {
        if (pointer is not null) PhotoScroll.ReleasePointerCapture(pointer);
        panPointerId = null;
    }
    private void EndPan()
    {
        if (panPointerId is null) return;
        PhotoScroll.ReleasePointerCaptures();
        panPointerId = null;
    }
    private void UpdateNavigation()
    {
        PreviousButton.IsEnabled = !fetchingEarlier && (photoIndex > 0 || HasEarlierPhotos);
        NextButton.IsEnabled = photoIndex + 1 < gallery.Count;
        PhotoCounter.Text = gallery.Count > 0 ? $"{photoIndex + 1} / {gallery.Count}" : "";
    }
    private async Task NavigateAsync(int direction)
    {
        if (fetchingEarlier || Asked is not { } selected) return;
        if (direction < 0 && photoIndex == 0 && HasEarlierPhotos && EarlierPhotos is { } fetch)
        {
            fetchingEarlier = true; UpdateNavigation();
            try
            {
                var earlier = await fetch();
                if (Asked != selected || Visibility != Visibility.Visible) return;
                HasEarlierPhotos = earlier.HasMore;
                gallery = earlier.Photos;
                photoIndex = ThreadPhotos.IndexOf(gallery, selected);
                if (photoIndex < 0) { gallery = [selected]; photoIndex = 0; HasEarlierPhotos = false; }
                if (photoIndex == 0) Say(HasEarlierPhotos ? "No photos in this page. Check earlier messages with the left arrow." : "No earlier photos are available.");
            }
            catch (Exception) { if (Asked == selected) Say("Earlier photos could not be loaded. Try again."); }
            finally { fetchingEarlier = false; UpdateNavigation(); }
        }
        if (Asked != selected) return;
        var next = photoIndex + direction;
        if (next >= 0 && next < gallery.Count) await ShowAsync(gallery[next], gallery, next);
    }
    private async void Previous_Click(object sender, RoutedEventArgs args) => await NavigateAsync(-1);
    private async void Next_Click(object sender, RoutedEventArgs args) => await NavigateAsync(1);
    private void FullScreen_Click(object sender, RoutedEventArgs args) => FullScreenRequested?.Invoke(this, EventArgs.Empty);
    private void FullScreen_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    { args.Handled = true; FullScreenRequested?.Invoke(this, EventArgs.Empty); }
}
