using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using Windows.System;
using Windows.UI.Core;

namespace MessageLink.App.Views;

internal sealed partial class PhotoGalleryDialog
{
    // One cell of the list of links. The list reuses its cells as it scrolls, so what a row does is attached once, to
    // whichever link the cell shows then.
    private sealed class LinkRow
    {
        // A row narrower than this gives its text the room Copy's word would take.
        private const double NarrowRow = 480;
        private readonly PhotoGalleryDialog gallery;
        private readonly ListViewItem row;
        private readonly TextBlock title, address, detail, copyLabel;
        private readonly Border thumbnail;
        private readonly Image picture;
        private readonly FontIcon noPicture, copyGlyph;
        private readonly Button copy;
        private readonly MenuFlyoutItem open;
        private SharedContentItem? item;
        private Uri? link;
        private MediaTile<BitmapImage>? tile;
        private bool pointerOver;
        // Which press of Copy the row still says Copied for; none once it shows another link.
        private object? copied;

        public LinkRow(PhotoGalleryDialog gallery, ListViewItem row, Grid layout)
        {
            this.gallery = gallery; this.row = row;
            T Part<T>(string name) => (T)layout.FindName(name);
            title = Part<TextBlock>("TitleText"); address = Part<TextBlock>("AddressText"); detail = Part<TextBlock>("DetailText");
            thumbnail = Part<Border>("Thumbnail"); picture = Part<Image>("ThumbnailImage"); noPicture = Part<FontIcon>("ThumbnailGlyph");
            copy = Part<Button>("CopyButton"); copyLabel = Part<TextBlock>("CopyLabel"); copyGlyph = Part<FontIcon>("CopyGlyph");
            row.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            row.Padding = new Thickness(12, 8, 12, 8);
            // The address is text to read and select, so a right-click on it is the row's menu like anywhere else on the row.
            address.ContextFlyout = null;
            AutomationProperties.SetAccessibilityView(thumbnail, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
            AutomationProperties.SetName(copy, "Copy link");
            ToolTipService.SetToolTip(copy, "Copy link (Ctrl+C)");
            // In a narrow row Copy keeps only its symbol, so the address and the line under it keep the room. It is as wide
            // saying Copied as saying Copy, so nothing beside it moves when it changes.
            layout.SizeChanged += (_, e) =>
            {
                var narrow = e.NewSize.Width < NarrowRow;
                copyLabel.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
                copy.MinWidth = narrow ? 0 : 88;
                copy.Margin = new Thickness(narrow ? 8 : 12, 0, 0, 0);
            };
            // Only a hovering pointer reveals Copy. A finger, or a pen already touching, arrives in the same moment as its
            // tap, and revealing Copy then would put the button under a tap meant to open the link.
            row.PointerEntered += (_, e) =>
            {
                if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse && e.Pointer.IsInContact) return;
                pointerOver = true; Reveal();
            };
            row.PointerExited += (_, _) => { pointerOver = false; Reveal(); };
            row.PointerCanceled += (_, _) => { pointerOver = false; Reveal(); };
            row.GotFocus += (_, _) => Reveal();
            row.LostFocus += (_, _) => Reveal();
            copy.Click += async (_, _) => await CopyAsync("button");
            // Ctrl+C on the row itself. Text selected in the address copies itself: it has focus then, not the row.
            row.KeyDown += async (_, key) =>
            {
                if (key.Key != VirtualKey.C || !ReferenceEquals(key.OriginalSource, row) ||
                    (Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) == 0) return;
                key.Handled = true;
                await CopyAsync("keys");
            };

            var menu = new MenuFlyout();
            open = new MenuFlyoutItem { Icon = new FontIcon { Glyph = "\uE8A7" } };
            open.Click += async (_, _) => { if (link is { } target) await OpenLinkAsync(target); };
            var copyItem = new MenuFlyoutItem { Text = "Copy link", Icon = new FontIcon { Glyph = "\uE8C8" }, KeyboardAcceleratorTextOverride = "Ctrl+C" };
            copyItem.Click += async (_, _) => await CopyAsync("menu");
            var message = new MenuFlyoutItem { Text = "Go to message", Icon = new FontIcon { Glyph = "\uE8BD" } };
            message.Click += (_, _) => { gallery.goTo = item?.Message; gallery.dialog?.Hide(); };
            menu.Items.Add(open); menu.Items.Add(copyItem); menu.Items.Add(message);
            row.ContextFlyout = menu;
            // Only rows that are actually on screen ask for their picture. WinUI raises Unloaded while re-parenting a row that
            // stays on screen; only a real one hides the tile (as AttachmentImage does).
            thumbnail.Loaded += (_, _) => tile?.Shown();
            thumbnail.Unloaded += (_, _) => { if (!thumbnail.IsLoaded) tile?.Hidden(); };
        }

        public void Show(SharedContentItem wanted, Uri target)
        {
            if (ReferenceEquals(item, wanted)) return;
            Clear();
            item = wanted; link = target;
            var heading = SharedLinkPresentation.Title(wanted.Title, target);
            var (host, rest) = SharedLinkPresentation.Address(target);
            title.Text = heading ?? "";
            title.Visibility = heading is null ? Visibility.Collapsed : Visibility.Visible;
            ((Run)address.Inlines[0]).Text = host;
            ((Run)address.Inlines[1]).Text = rest;
            detail.Text = SharedLinkPresentation.Detail(wanted.Message.Timestamp, gallery.ServiceOf(wanted.Message.ChatId));
            open.Text = SharedLinkPresentation.OpenLabel(target);
            AutomationProperties.SetName(row, string.Join(", ", new[] { heading, host + rest, detail.Text }.OfType<string>()));
            // The address as the link itself spells it, scheme and escapes included.
            ToolTipService.SetToolTip(row, target.AbsoluteUri);
            var preview = wanted.Attachment is { } attachment && !string.IsNullOrWhiteSpace(attachment.Id ?? attachment.SourceUrl) ? attachment : null;
            thumbnail.Visibility = preview is null ? Visibility.Collapsed : Visibility.Visible;
            if (preview is not null) ShowThumbnail(preview, wanted.Message);
        }

        // The cell let its link go: nothing it began may finish on the next one.
        public void Clear()
        {
            var last = tile;
            item = null; link = null; tile = null; copied = null;
            last?.Hidden();
            picture.Source = null;
            SayCopied(false);
        }

        // Copy shows while the pointer is on the row, while focus is anywhere in it, and while it says Copied. Hidden, it
        // takes no clicks or taps: those belong to the row, which opens the link. It stays focusable and in the
        // accessibility tree, and focus reaching it is what shows it.
        private void Reveal()
        {
            DependencyObject? focused = row.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as UIElement : null;
            while (focused is not null && !ReferenceEquals(focused, row)) focused = VisualTreeHelper.GetParent(focused);
            var shown = pointerOver || focused is not null || copied is not null;
            copy.Opacity = shown ? 1 : 0;
            copy.IsHitTestVisible = shown;
        }

        private void SayCopied(bool value)
        {
            copyLabel.Text = value ? "Copied" : "Copy";
            copyGlyph.Glyph = value ? "\uE73E" : "\uE8C8";
            Reveal();
        }

        private async Task CopyAsync(string via)
        {
            if (link is not { } target) return;
            if (!gallery.CopyText(target.AbsoluteUri)) { gallery.status.Text = "Could not copy this link. Try again."; return; }
            MessageLink.App.Services.AppLog.Write($"shared link copied via={via}");
            var press = copied = new object();
            SayCopied(true);
            await Task.Delay(1500);
            if (!ReferenceEquals(copied, press)) return;
            copied = null;
            SayCopied(false);
        }

        // A fixed square, cropped to fill, over the preview's media tile (MediaTile): when to ask, wait and ask again is the
        // tile's, as for every other picture, and the pixels are the app's shared cache, so a picture the conversation already
        // decoded is here at once and one found gone folds the conversation's card too. The square is part of the row from the
        // start so nothing moves when the picture arrives; what it shows meanwhile is SharedLinkPresentation.Thumbnail's.
        private void ShowThumbnail(MessageAttachment preview, ChatMessage message)
        {
            var made = tile = new MediaTile<BitmapImage>(preview, () => (message.ChatId, [message.Id]), App.Ports.MediaNews, false,
                AttachmentPreviews.For(gallery.Media), TimeProvider.System, ProgressIndicator.Launched, MessageLink.App.Services.AppLog.Write);
            void Draw()
            {
                if (!ReferenceEquals(tile, made)) return;
                var shows = SharedLinkPresentation.Thumbnail(made.State.Kind);
                picture.Source = shows == LinkThumbnail.Picture ? made.Picture : null;
                noPicture.Visibility = shows == LinkThumbnail.LinkSymbol ? Visibility.Visible : Visibility.Collapsed;
            }
            made.Changed += (_, _) => Draw();
            made.PictureChanged += (_, _) => Draw();
            Draw();
            if (thumbnail.IsLoaded) made.Shown();
        }
    }
}
