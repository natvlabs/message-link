using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

// Every emoji, to react with any of them: what Google Messages' smile+ at the end of its reaction row opens, for a
// service that takes any (MessageActionOptions.AnyReaction). The composer picker's emoji tab without its GIFs and replies: the same
// catalog, search and categories, with the recent emoji and the skin tone the composer's picker saved (a reaction joins those recents).
// Choosing one is the whole gesture.
internal sealed class ReactionEmojiPicker
{
    private readonly EmojiPreferences preferences;
    private readonly Action<string> choose;
    private readonly TextBox search = ComposerPicker.SearchBox("Search emoji");
    private readonly GridView grid;
    private readonly TextBlock status = ComposerPicker.Status();
    private readonly StackPanel categories = new() { Orientation = Orientation.Horizontal, Spacing = 2 };
    private readonly List<ToggleButton> tabs = [];
    private int category = 1;
    private bool settingCategory;

    internal FrameworkElement Content { get; }

    internal ReactionEmojiPicker(PrivateState? state, Action<string> choose)
    {
        preferences = new(state);
        this.choose = choose;
        grid = ComposerPicker.Tiles(240, """
            <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
              <TextBlock Text="{Binding Glyph}" FontSize="22" Width="32" Height="32"
                         TextAlignment="Center" VerticalAlignment="Center"
                         AutomationProperties.Name="{Binding Name}" ToolTipService.ToolTip="{Binding Name}"/>
            </DataTemplate>
            """);
        grid.ItemClick += (_, args) => { if (args.ClickedItem is EmojiChoice choice) Choose(choice.Glyph); };
        search.TextChanged += (_, _) => Refresh();
        // Enter takes the first match, as in the composer's picker.
        search.KeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Enter) return;
            args.Handled = true;
            if (grid.ItemsSource is IReadOnlyList<EmojiChoice> { Count: > 0 } choices) Choose(choices[0].Glyph);
        };
        AddTab("\U0001F551", "Recent", 0);
        for (var index = 0; index < EmojiCatalog.Groups.Count; index++) AddTab(EmojiCatalog.Groups[index].Glyph, EmojiCatalog.Groups[index].Name, index + 1);
        var strip = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Auto, VerticalScrollMode = ScrollMode.Disabled, Content = categories,
        };
        var panel = new StackPanel { Spacing = 8, Width = ComposerPicker.PanelWidth };
        panel.Children.Add(search); panel.Children.Add(strip); panel.Children.Add(grid); panel.Children.Add(status);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(panel, "More reactions");
        Content = panel;
        Refresh();
    }

    // Recents and tone from the composer's picker; the panel shows Smileys until they are read, and Recent after when there are any.
    internal async Task LoadAsync()
    {
        if (!await preferences.LoadAsync()) return;
        if (preferences.Recents.Count > 0 && (search.Text ?? "").Trim().Length == 0) category = 0;
        Refresh();
    }

    // Focus waits for the search box to be in the window: swapped into an open flyout, it is not yet.
    internal void Focus()
    {
        if (search.IsLoaded) { search.Focus(FocusState.Programmatic); return; }
        void Ready(object sender, RoutedEventArgs args) { search.Loaded -= Ready; search.Focus(FocusState.Programmatic); }
        search.Loaded += Ready;
    }

    private void AddTab(string glyph, string name, int index)
    {
        var tab = new ToggleButton { Content = new TextBlock { Text = glyph, FontSize = 16 }, Width = 34, Height = 32, Padding = new Thickness(0) };
        ToolTipService.SetToolTip(tab, name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tab, name);
        tab.Click += (_, _) =>
        {
            if (settingCategory) return;
            if (tab.IsChecked != true) { settingCategory = true; tab.IsChecked = true; settingCategory = false; return; }
            category = index;
            search.Text = "";
            Refresh();
        };
        tabs.Add(tab); categories.Children.Add(tab);
    }

    private void Refresh()
    {
        var term = (search.Text ?? "").Trim();
        List<EmojiChoice> choices = [];
        var note = "";
        if (term.Length > 0)
        {
            foreach (var emoji in EmojiCatalog.Search(term)) choices.Add(Present(emoji));
            if (choices.Count == 0) note = $"No emoji match “{term}”.";
        }
        else if (category == 0)
        {
            foreach (var glyph in preferences.Recents) choices.Add(new EmojiChoice(glyph, EmojiCatalog.Find(glyph)?.Name ?? "Recent emoji"));
            if (choices.Count == 0) note = "Emoji you use will show up here.";
        }
        else foreach (var emoji in EmojiCatalog.Groups[category - 1].Emoji) choices.Add(Present(emoji));
        status.Text = note;
        status.Visibility = note.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        grid.ItemsSource = choices;
        settingCategory = true;
        for (var index = 0; index < tabs.Count; index++) tabs[index].IsChecked = term.Length == 0 && index == category;
        settingCategory = false;
    }

    private EmojiChoice Present(CatalogEmoji emoji) => new(EmojiCatalog.WithTone(emoji, preferences.Tone), emoji.Name);

    private void Choose(string glyph)
    {
        _ = preferences.UseAsync(glyph);
        choose(glyph);
    }
}
