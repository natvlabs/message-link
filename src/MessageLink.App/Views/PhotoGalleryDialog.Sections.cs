using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

internal sealed partial class PhotoGalleryDialog
{
    private SharedContentKind section;
    // Links in one list, files and recordings in the other: a list's cells are reused for its own kind of row.
    private readonly ObservableCollection<SharedContentItem> links = [], files = [];
    private readonly ListView linkList = new() { SelectionMode = ListViewSelectionMode.None, IsItemClickEnabled = true };
    private readonly ListView fileList = new() { SelectionMode = ListViewSelectionMode.None };
    // The row a file or recording was first drawn with, kept while it is listed: it knows a download under way, and a
    // recording that could not be read is not asked for again each time it is scrolled past.
    private readonly Dictionary<SharedContentItem, FrameworkElement> fileRows = new(ReferenceEqualityComparer.Instance);
    private readonly Button earlier = new() { Content = "Load earlier", HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) };
    // Its items' own padding reaches past the edge, so the first word starts where the title does.
    private readonly SelectorBar tabs = new() { Margin = new Thickness(-12, -8, 0, 4) };

    private void AddSections(Grid content)
    {
        foreach (var kind in Enum.GetValues<SharedContentKind>())
        {
            var tab = new SelectorBarItem { Text = kind.ToString(), Tag = kind };
            tabs.Items.Add(tab);
            if (kind == section) tabs.SelectedItem = tab;
        }
        AutomationProperties.SetName(tabs, "Shared content");
        tabs.SelectionChanged += (_, _) =>
        {
            // Ctrl+click on the selected tab clears it, and its content is still what shows.
            if (tabs.SelectedItem is not { Tag: SharedContentKind kind }) tabs.SelectedItem = tabs.Items.First(tab => (SharedContentKind)tab.Tag == section);
            else if (kind != section) Show(kind);
        };
        earlier.Click += async (_, _) => await LoadEarlierAsync();
        linkList.ItemTemplate = LinkTemplate;
        linkList.ItemsSource = links;
        linkList.ContainerContentChanging += (_, args) => DrawLink(args);
        // A link row opens its link, by click, tap, Enter or Space. A file or recording row holds its own buttons.
        linkList.ItemClick += async (_, args) => { if (args.ClickedItem is SharedContentItem { Link: { } link }) await OpenLinkAsync(link); };
        fileList.ItemTemplate = Host;
        fileList.ItemsSource = files;
        fileList.ContainerContentChanging += (_, args) => DrawFile(args);
        foreach (var list in new[] { linkList, fileList }) { Grid.SetRow(list, 2); content.Children.Add(list); }
        // Another tab, another order or an earlier page is simply there: animated, the rows it replaces fade over it.
        foreach (ListViewBase list in new ListViewBase[] { photos, linkList, fileList }) list.ItemContainerTransitions = [];
        Grid.SetRow(earlier, 3);
        // First, as they are on screen: the Tab key goes through a dialog in the order its parts were added.
        content.Children.Insert(0, tabs); content.Children.Add(earlier);
        AutomationProperties.SetName(linkList, "Shared links");
        MarkSection();
    }

    private void Show(SharedContentKind kind)
    {
        // Out of the list at once, not only out of sight: a recording stops when its row leaves the screen (AudioAttachment).
        files.Clear(); LetFileRowsGo();
        section = kind;
        MarkSection();
        Rebuild();
        relayout?.Invoke();
        if (kind == SharedContentKind.Media) { photos.UpdateLayout(); _ = FillAsync(); }
    }

    private void MarkSection()
    {
        static Visibility When(bool shows) => shows ? Visibility.Visible : Visibility.Collapsed;
        photos.Visibility = When(section == SharedContentKind.Media);
        linkList.Visibility = When(section == SharedContentKind.Links);
        fileList.Visibility = When(section is SharedContentKind.Files or SharedContentKind.Audio);
        if (section is SharedContentKind.Files or SharedContentKind.Audio) AutomationProperties.SetName(fileList, "Shared " + section.ToString().ToLowerInvariant());
    }

    private void RebuildEntries(string? failure)
    {
        var items = SharedContent.Collect(messages.Values, section);
        if (oldestFirst) items = items.Reverse().ToArray();
        var listed = section == SharedContentKind.Links ? links : files;
        CollectionReordering.Match(listed, items, row => row.Drawn, wants => wants.Drawn, wants => wants);
        LetFileRowsGo();
        kinds.Visibility = Visibility.Collapsed;
        earlier.Visibility = pages.HasMore ? Visibility.Visible : Visibility.Collapsed;
        status.Text = failure ?? PhotoGalleryStatus.Describe(items.Count, 0, pages.HasMore,
            section switch { SharedContentKind.Links => "link", SharedContentKind.Audio => "audio file", _ => "file" }, scrolls: false);
    }

    // The rows of files and recordings no longer listed.
    private void LetFileRowsGo()
    {
        foreach (var gone in fileRows.Keys.Except(files, ReferenceEqualityComparer.Instance).Cast<SharedContentItem>().ToArray())
        {
            (fileRows[gone].Parent as Grid)?.Children.Clear();
            fileRows.Remove(gone);
        }
    }

    private void DrawFile(ContainerContentChangingEventArgs args)
    {
        args.Handled = true;
        if (args.ItemContainer.ContentTemplateRoot is not Grid cell) return;
        cell.Children.Clear();
        if (args.InRecycleQueue || args.Item is not SharedContentItem { Attachment: { } attachment } item) return;
        var detail = SharedLinkPresentation.Detail(item.Message.Timestamp, ServiceOf(item.Message.ChatId));
        if (!fileRows.TryGetValue(item, out var row))
        {
            var stack = new StackPanel { Spacing = 4, Margin = new Thickness(0, 6, 0, 10) };
            // Every card as wide as the next, on the left, and narrower where the dialog is.
            var card = new Grid();
            card.ColumnDefinitions.Add(new ColumnDefinition { MaxWidth = 360 });
            card.Children.Add(SharedContent.IsAudio(attachment) ? new AudioAttachment(attachment, item.Message) : new AttachmentCard(attachment));
            stack.Children.Add(card);
            stack.Children.Add(new TextBlock { Text = detail, FontSize = 12, Foreground = ThemeResources.Brush("TextFillColorSecondaryBrush") });
            fileRows[item] = row = stack;
        }
        // A cell that has not been told yet that it was let go still holds it.
        (row.Parent as Grid)?.Children.Clear();
        cell.Children.Add(row);
        args.ItemContainer.Padding = new Thickness(12, 0, 12, 0);
        // Named as its card names it.
        var name = SharedContent.IsAudio(attachment) ? RecordingLabel.Describe(attachment.Name, attachment.IsVoiceNote)
            : ReceivedFiles.Shown(attachment.Name, attachment.MimeType);
        AutomationProperties.SetName(args.ItemContainer, $"{name}, {detail}");
    }
}
