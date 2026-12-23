using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using Windows.ApplicationModel.DataTransfer;

namespace MessageLink.App.Views;

// The Links tab. Every link is readable where it sits: its title when it has a real one, then the whole address, then
// when and where it was shared. The row opens the link; Copy, and a menu with Go to message, sit on the row itself.
internal sealed partial class PhotoGalleryDialog
{
    // Which service each conversation is, by its id, named once per dialog. The merged conversations know every
    // conversation in the list and every member of a merged one, and which account each is on; the visible history
    // adds the conversation each of its rows came from.
    private readonly MergedConversations? merges;
    private readonly Dictionary<string, ChatSummary> sources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> services = new(StringComparer.Ordinal);
    private IMediaReader? media;
    private IMediaReader Media => media ??= App.Ports.MediaReader;
    // The message Go to message chose. The dialog closes first, and whoever opened it takes the conversation there.
    private ChatMessage? goTo;

    // Parsed once. ThemeResource inside markup follows the dialog's own theme, including a change while it is open;
    // a brush looked up in code would keep the ink of whichever theme was current when the row was made.
    private static DataTemplate? linkTemplate;
    private static DataTemplate LinkTemplate => linkTemplate ??= (DataTemplate)XamlReader.Load(
        """
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                      xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Grid>
            <Grid.ColumnDefinitions>
              <ColumnDefinition Width="Auto"/>
              <ColumnDefinition Width="*"/>
              <ColumnDefinition Width="Auto"/>
            </Grid.ColumnDefinitions>
            <Border x:Name="Thumbnail" Width="56" Height="56" CornerRadius="6" VerticalAlignment="Top" Margin="0,2,12,0"
                    Background="{ThemeResource SubtleFillColorSecondaryBrush}" Visibility="Collapsed">
              <Grid>
                <FontIcon x:Name="ThumbnailGlyph" Glyph="&#xE71B;" FontSize="20" Visibility="Collapsed"
                          Foreground="{ThemeResource TextFillColorSecondaryBrush}"/>
                <Image x:Name="ThumbnailImage" Width="56" Height="56" Stretch="UniformToFill"/>
              </Grid>
            </Border>
            <StackPanel Grid.Column="1" Spacing="2" VerticalAlignment="Center">
              <TextBlock x:Name="TitleText" FontSize="14" FontWeight="SemiBold" TextWrapping="NoWrap" TextTrimming="CharacterEllipsis"/>
              <TextBlock x:Name="AddressText" FontSize="13" TextWrapping="Wrap" MaxLines="3" TextTrimming="CharacterEllipsis"
                         IsTextSelectionEnabled="True"><Run FontWeight="SemiBold"/><Run Foreground="{ThemeResource TextFillColorSecondaryBrush}"/></TextBlock>
              <TextBlock x:Name="DetailText" FontSize="12" TextWrapping="Wrap" MaxLines="2" TextTrimming="CharacterEllipsis"
                         Foreground="{ThemeResource TextFillColorSecondaryBrush}"/>
            </StackPanel>
            <Button x:Name="CopyButton" Grid.Column="2" VerticalAlignment="Center" MinWidth="88" Padding="10,5,10,5" Margin="12,0,0,0" Opacity="0"
                    IsHitTestVisible="False">
              <StackPanel Orientation="Horizontal" Spacing="6">
                <FontIcon x:Name="CopyGlyph" Glyph="&#xE8C8;" FontSize="13"/>
                <TextBlock x:Name="CopyLabel" Text="Copy" FontSize="12"/>
              </StackPanel>
            </Button>
          </Grid>
        </DataTemplate>
        """);

    private void DrawLink(ContainerContentChangingEventArgs args)
    {
        args.Handled = true;
        if (args.ItemContainer is not ListViewItem { ContentTemplateRoot: Grid layout } container) return;
        var row = layout.Tag as LinkRow;
        if (row is null) layout.Tag = row = new LinkRow(this, container, layout);
        if (args.InRecycleQueue || args.Item is not SharedContentItem { Link: { } link } item) row.Clear();
        else row.Show(item, link);
    }

    private static Task OpenLinkAsync(Uri link) => Windows.System.Launcher.LaunchUriAsync(link).AsTask();

    private bool CopyText(string text)
    {
#if DEBUG
        if (ProbeClipboard is { } capture) return capture(text);
#endif
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            return true;
        }
        catch (Exception) { return false; }
    }

    // The service a message came through, from its own conversation rather than its id wherever that can be found.
    private string? ServiceOf(string chatId)
    {
        if (!services.TryGetValue(chatId, out var name))
            services[chatId] = name = SharedLinkPresentation.ServiceFor(chatId, sources.GetValueOrDefault(chatId) ?? chat, merges);
        return name;
    }
}
