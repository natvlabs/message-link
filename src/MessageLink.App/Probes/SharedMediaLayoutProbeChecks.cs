using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MessageLink.App.Views;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

namespace MessageLink.App;

// Shared content on its Media tab, in the real dialog, over a long synthetic history whose pages come back at once, as a
// conversation's held history does: opened, scrolled to its end page after page, sorted, switched between tabs and
// resized. The history holds one picture twice. A cell WinUI cannot place ends the app from its layout pass, so finishing is
// part of the check.
internal static class SharedMediaLayoutProbeChecks
{
    internal static async Task RunAsync(Grid root, Window window, System.Text.StringBuilder report)
    {
        root.Children.Clear();
        window.AppWindow.Resize(new Windows.Graphics.SizeInt32(1200, 900));
        await Task.Delay(150);
        var picture = await InstagramCardLayoutProbeChecks.MakeImageAsync(1600, 1200);
        var history = new LongHistory();
        var media = new CountedPictures(picture);
        var merges = new MergedConversations(new PrivateState(new SharedLinksLayoutProbeChecks.NoState(), new SharedLinksLayoutProbeChecks.NoTokens()));
        await PhotoGalleryDialog.ProbeAsync(history.Chat, root.XamlRoot, history, media, merges, ElementTheme.Dark, SharedContentKind.Media,
            _ => true, async gallery =>
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var before = GC.GetTotalAllocatedBytes();
                await Task.Delay(1000);
                var content = gallery.ProbeContent!;
                var surface = Descendants(gallery.ProbeDialog!).OfType<Border>().First(border => border.Name == "BackgroundElement");
                content.UpdateLayout();
                var opened = Tiles(content);
                report.AppendLine($"MEASURE gallery open pages={history.Pages} reads={media.Reads} tiles={opened} alloc_mb={(GC.GetTotalAllocatedBytes() - before) / 1048576}");
                await InstagramCardLayoutProbeChecks.SaveAsync(surface, "shared-media-dark.png");
                var earlier = Descendants(content).OfType<Button>().Single(button => button.Content as string == "Load earlier");
                var edge = earlier.TransformToVisual(surface).TransformBounds(new(0, 0, earlier.ActualWidth, earlier.ActualHeight));
                Check(earlier.ActualHeight > 0 && edge.Bottom <= surface.ActualHeight - 12, $"Load earlier was cut off by its dialog: ends at {edge.Bottom:0} of {surface.ActualHeight:0}.");
                var scroller = Descendants(gallery.ProbePhotos).OfType<ScrollViewer>().First();
                await ScrollToTheEndAsync(scroller, history);
                content.UpdateLayout();
                report.AppendLine($"MEASURE gallery scrolled pages={history.Pages} reads={media.Reads} tiles={Tiles(content)} alloc_mb={(GC.GetTotalAllocatedBytes() - before) / 1048576} ms={clock.ElapsedMilliseconds}");
                var wanted = SharedMedia.Collect(history.Messages);
                SharedMediaItem[] Listed() => ListedIn(gallery);
                Check(history.Pages == LongHistory.PageCount, $"Scrolling to the end stopped at page {history.Pages} of {LongHistory.PageCount}.");
                Check(Listed().Select(item => item.Key).SequenceEqual(wanted.Select(item => item.Key)), "Media did not list every picture once, newest first.");
                Check(Tiles(content) <= Math.Max(120, 3 * opened), $"Media drew {Tiles(content)} tiles for one screen.");

                // Oldest first turns the wall over, and back.
                gallery.ProbeSort(true);
                await Task.Delay(120); content.UpdateLayout();
                Check(Listed().Select(item => item.Key).SequenceEqual(wanted.Reverse().Select(item => item.Key)), "Oldest first did not turn Media over.");
                Check(!gallery.ProbeStatus.Text.Contains("scroll", StringComparison.Ordinal), "Oldest first asked for a scroll that loads nothing.");
                gallery.ProbeSort(false);
                await Task.Delay(120); content.UpdateLayout();

                foreach (var kind in new[] { SharedContentKind.Files, SharedContentKind.Audio, SharedContentKind.Links, SharedContentKind.Media, SharedContentKind.Files })
                {
                    gallery.ProbeShow(kind);
                    await Task.Delay(120); content.UpdateLayout();
                    Check(gallery.ProbeTabs.SelectedItem?.Text == kind.ToString() && gallery.ProbePhotos.Visibility == (kind == SharedContentKind.Media ? Visibility.Visible : Visibility.Collapsed),
                        $"Choosing {kind} did not show it.");
                    // As Ctrl+click on the selected tab does.
                    gallery.ProbeTabs.SelectedItem = null;
                    await Task.Delay(60); content.UpdateLayout();
                    Check(gallery.ProbeTabs.SelectedItem?.Text == kind.ToString(), $"Clearing the {kind} tab left none selected.");
                    if (kind is not (SharedContentKind.Files or SharedContentKind.Audio)) continue;
                    var list = gallery.ProbeFiles;
                    var rows = SharedContent.Collect(history.Messages, kind);
                    Check(list.Items.Count == rows.Count && gallery.ProbeStatus.Text.StartsWith(rows.Count + (kind == SharedContentKind.Files ? " files" : " audio files"), StringComparison.Ordinal),
                        $"{kind} did not list and count every row.");
                    await InstagramCardLayoutProbeChecks.SaveAsync(surface, $"shared-{kind.ToString().ToLowerInvariant()}-dark.png");
                    // Down and up again: a cell is reused for another row, and a row comes back into another cell.
                    foreach (var at in new[] { rows.Count - 1, rows.Count / 2, 0 })
                    {
                        list.ScrollIntoView(list.Items[at]);
                        await Task.Delay(80); content.UpdateLayout();
                        Check(list.ContainerFromIndex(at) is ListViewItem { ContentTemplateRoot: Grid { Children.Count: 1 } }, $"{kind} left row {at} empty.");
                    }
                    Check(Enumerable.Range(0, rows.Count).Count(at => list.ContainerFromIndex(at) is not null) < rows.Count, $"{kind} drew every row at once.");
                }
                // A recording stops as its row leaves the screen, so another tab must take the rows off it at once.
                gallery.ProbeShow(SharedContentKind.Audio);
                await Task.Delay(120); content.UpdateLayout();
                var recordings = Descendants(gallery.ProbeFiles).OfType<AudioAttachment>().Where(recording => recording.IsLoaded).ToArray();
                Check(recordings.Length > 0, "Audio drew no recordings.");
                gallery.ProbeSort(true); gallery.ProbeSort(false);
                await Task.Delay(120); content.UpdateLayout();
                Check(Descendants(gallery.ProbeFiles).OfType<AudioAttachment>().Contains(recordings[0]), "Sorting made a recording's row again.");
                gallery.ProbeShow(SharedContentKind.Links);
                await Task.Delay(120); content.UpdateLayout();
                Check(recordings.All(recording => !recording.IsLoaded), "A recording stayed loaded, and could play on, behind the Links tab.");
                gallery.ProbeShow(SharedContentKind.Media);
                foreach (var width in new[] { 560, 1200 })
                {
                    window.AppWindow.Resize(new Windows.Graphics.SizeInt32(width, 900));
                    await Task.Delay(250); content.UpdateLayout();
                }
                Check(Tiles(content) > 0 && Listed().Length == wanted.Count, "Media lost its pictures when the window changed size.");
            });
        report.AppendLine("PASS native Shared content media: a picture in two messages, paging to the end, sorting, tabs, files, audio and relayout");

        // From the conversation itself, open behind the dialog: what it holds is what is shown, further pages are read
        // through it, and it draws none of them.
        var behind = new LongHistory();
        using var open = new ConversationViewModel(behind, new ConversationCache(), merges: merges) { LinkPreviewsEnabled = false };
        await open.OpenAsync(behind.Chat);
        var drawn = open.Messages.Count;
        await PhotoGalleryDialog.ProbeAsync(behind.Chat, root.XamlRoot, behind, media, merges, ElementTheme.Dark, SharedContentKind.Media,
            _ => true, async gallery =>
            {
                await Task.Delay(400);
                await ScrollToTheEndAsync(Descendants(gallery.ProbePhotos).OfType<ScrollViewer>().First(), behind);
                Check(behind.Pages == LongHistory.PageCount && ListedIn(gallery).Select(item => item.Key).SequenceEqual(SharedMedia.Collect(behind.Messages).Select(item => item.Key)),
                    $"Media over an open conversation listed {ListedIn(gallery).Length} pictures from {behind.Pages} pages.");
                Check(drawn > 0 && open.Messages.Count == drawn, $"Shared content drew rows behind itself: {drawn} became {open.Messages.Count}.");
            }, open);
        report.AppendLine("PASS native Shared content media over an open conversation: every page read through it and no row drawn behind the dialog");
        root.Children.Clear();
    }

    private static SharedMediaItem[] ListedIn(PhotoGalleryDialog gallery) => [.. gallery.ProbePhotos.Items.OfType<SharedMediaItem>()];
    private static async Task ScrollToTheEndAsync(ScrollViewer scroller, LongHistory history)
    {
        for (var step = 0; step < 60 && history.Pages < LongHistory.PageCount; step++)
        {
            scroller.ChangeView(null, scroller.ScrollableHeight, null, true);
            await Task.Delay(80);
            if (step % 10 != 9) continue;
            scroller.ChangeView(null, 0, null, true);
            await Task.Delay(80);
        }
        await Task.Delay(150);
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static int Tiles(DependencyObject from) => Descendants(from).OfType<AttachmentImage>().Count();
    private static IEnumerable<DependencyObject> Descendants(DependencyObject item)
    {
        yield return item;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
            foreach (var descendant in Descendants(VisualTreeHelper.GetChild(item, i))) yield return descendant;
    }

    // 1,000 messages in pages of 40 over a year and a half: photos in one of eight, and files, recordings and a few clips.
    private sealed class LongHistory : IChatReader
    {
        private const int PageSize = 40;
        public const int PageCount = 25;
        private readonly ChatMessage[] all;
        public int Pages;
        public IReadOnlyList<ChatMessage> Messages => all;
        public ChatSummary Chat { get; } = new("synthetic:media", "work", "Alex Morgan", "Messenger", "single", null, 0, false, false,
            false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 1);

        public LongHistory()
        {
            var now = DateTimeOffset.Now;
            all = [.. Enumerable.Range(0, PageSize * PageCount).Select(i => new ChatMessage("media-" + i, Chat.Id, "person", "Alex", now.AddHours(-13 * i), (1000 - i).ToString("D4"),
                "A synthetic message", "text", false, false, false, null, null, Attachments(i), [],
                new(null, null, null, null, new Dictionary<string, bool?>())))];
        }
        private static MessageAttachment[] Attachments(int i) => (i % 8, i % 24) switch
        {
            (0, _) => [.. Enumerable.Range(0, 1 + i % 3).Select(part => Item($"photo-{i}-{part}.png", "img", "image/png", PhotoId(i, part)))],
            (_, 3) => [Item($"A synthetic report {i}.pdf", "file", "application/pdf", "file-" + i)],
            (_, 5) => [Item($"recording-{i}.m4a", "audio", "audio/mp4", "audio-" + i)],
            (_, 7) => [Item($"clip-{i}.mp4", "video", "video/mp4", "clip-" + i)],
            _ => [],
        };
        // The same picture in two messages, as when it is sent again, or a merged conversation holds it twice.
        private static string PhotoId(int i, int part) => i == 328 ? $"photo-240-{part}" : $"photo-{i}-{part}";
        private static MessageAttachment Item(string name, string type, string mime, string id) => new(name, type, mime, 48_000, false, false, false, id);

        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<ChatSummary>([Chat], false, null, null));
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chat);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default)
        {
            Pages++;
            var from = olderThan is null ? 0 : int.Parse(olderThan, System.Globalization.CultureInfo.InvariantCulture);
            var to = Math.Min(all.Length, from + PageSize);
            return Task.FromResult(new Page<ChatMessage>(all[from..to], to < all.Length, to < all.Length ? to.ToString(System.Globalization.CultureInfo.InvariantCulture) : null, null));
        }
    }

    // Each read hands over its own copy, as the protocol does.
    private sealed class CountedPictures(byte[] picture) : IMediaReader
    {
        public int Reads;
        public Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false)
        { Reads++; return Task.FromResult((byte[])picture.Clone()); }
    }
}
