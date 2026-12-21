using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using CommunityToolkit.Mvvm.Input;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Views;

// The body of the merge dialog, for merging a conversation and for adding to a merged one: which loaded conversations to
// link, the likeliest first. A suggestion is only a hint, so nothing starts checked and the dialog's button stays off
// until the user checks one. The merged layout probe draws it without a dialog. Merging a plain conversation also lists the
// merged conversations it could join (MergeJoins), each as one row: choosing one adds it there, and the merge keeps its
// name, so the name box is off while one is chosen.
internal sealed class MergePickerContent : StackPanel, IDisposable
{
    private static readonly string[] Numbers = ["one", "two", "three", "four", "five", "six", "seven"];
    private const double HintOpacity = .75;
    private readonly List<Row> rows = [];
    private readonly Dictionary<string, MergeJoins.Target> joins = new(StringComparer.Ordinal);
    private readonly IReadOnlyList<MergeJoins.Target> joinOrder;
    private readonly IReadOnlyCollection<ChatSummary> anchors;
    private readonly TextBlock hint, cautionText;
    private readonly Grid caution;
    // Only the rows on screen are drawn. A check box each for some 700 conversations held the window for 1.4 s, and Windows
    // kept about 370 MB and 8,850 handles of them after the dialog closed (WindowsAppSDK 2.7.2).
    // Tab goes from row to row, as it did when each was a child of a panel: a repeater alone is one stop.
    private readonly ItemsRepeater choices = new() { Layout = new StackLayout { Spacing = 4 }, TabFocusNavigation = KeyboardNavigationMode.Local };
    private readonly Func<ChatSummary, string> serviceLabel, routeLabel;
    internal TextBox Filter { get; }
    internal Button OlderButton { get; } = new() { Content = "Load older conversations", Visibility = Visibility.Collapsed };
    private readonly TextBlock loadStatus = new() { FontSize = 12, Opacity = HintOpacity, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private IAsyncRelayCommand? loadOlder;
    private Func<(IReadOnlyList<ChatSummary> Candidates, IReadOnlyList<MergeSuggestion> Suggestions, string? Warning)>? readChoices;
    private bool loadingOlder, disposed;

    public MergePickerContent(string intro, string anchor, IReadOnlyCollection<ChatSummary> anchors, IReadOnlyList<ChatSummary> candidates,
        IReadOnlyList<MergeSuggestion> suggestions, Func<ChatSummary, string> serviceLabel, Func<ChatSummary, string> routeLabel, int maxChoices, string? title,
        IReadOnlySet<string>? preselected = null, IReadOnlyList<MergeJoins.Target>? joinable = null)
    {
        Spacing = 8; MinWidth = 300; MaxWidth = 440;
        MaxChoices = maxChoices;
        this.anchors = anchors;
        joinOrder = joinable ?? [];
        foreach (var target in joinOrder) joins[target.Row.Id] = target;
        JoinRooms = joinOrder.ToDictionary(t => t.Row.Id, t => t.Room, StringComparer.Ordinal);
        this.serviceLabel = serviceLabel; this.routeLabel = routeLabel;
        Children.Add(new TextBlock { Text = intro, TextWrapping = TextWrapping.Wrap });
        Children.Add(new TextBlock { Text = anchor, TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        if (title is not null)
        {
            TitleBox = new TextBox { Header = "Conversation name", Text = title, MaxLength = 100 };
            TitleBox.TextChanged += (_, _) => SelectionChanged?.Invoke(this, EventArgs.Empty);
            Children.Add(TitleBox);
        }
        choices.ItemTemplate = new RowFactory();
        Filter = new TextBox { PlaceholderText = "Find a conversation", Margin = new Thickness(0, 10, 0, 6) };
        AutomationProperties.SetName(Filter, title is null ? "Find a conversation to add" : "Find a conversation to merge");
        Children.Add(Filter);
        Children.Add(List = new ScrollViewer { Content = choices, MaxHeight = 300, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Children.Add(OlderButton); Children.Add(loadStatus);
        // The hint and the caution share one slot, both laid out and only one seen, so the dialog keeps its height when the
        // caution takes the hint's place: the slot is as tall as the taller of the two, which is the hint.
        hint = new TextBlock { Text = (maxChoices == 1 ? "Choose one more chat." : $"Choose up to {Number(maxChoices)} more chats.") +
            " Matching Google Voice calls and voicemail are included. Older Google Messages conversations Message Link has saved are also listed." +
            (joinOrder.Count > 0 ? " Choose a merged conversation to add this chat to it." : ""),
            FontSize = 12, Opacity = HintOpacity, TextWrapping = TextWrapping.Wrap };
        var glyph = (FontIcon)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<FontIcon xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" FontSize=\"12\" VerticalAlignment=\"Top\" " +
            "Margin=\"0,2,0,0\" Foreground=\"{ThemeResource SystemFillColorCautionBrush}\"/>");
        glyph.Glyph = ((char)0xE7BA).ToString();
        AutomationProperties.SetAccessibilityView(glyph, AccessibilityView.Raw);
        cautionText = new TextBlock { FontSize = 12, Opacity = HintOpacity, TextWrapping = TextWrapping.Wrap,
            Text = title is null ? "These conversations use different phone numbers. Add it only if it's the same person."
                : "These conversations use different phone numbers. Merge them only if they're the same person." };
        AutomationProperties.SetLiveSetting(cautionText, AutomationLiveSetting.Polite);
        AutomationProperties.SetAccessibilityView(cautionText, AccessibilityView.Raw);
        caution = new Grid { ColumnSpacing = 6, Opacity = 0, IsHitTestVisible = false };
        caution.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        caution.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(cautionText, 1);
        caution.Children.Add(glyph); caution.Children.Add(cautionText);
        Footer = new Grid();
        Footer.Children.Add(hint); Footer.Children.Add(caution);
        Children.Add(Footer);
        Filter.TextChanged += (_, _) => ApplyFilter();
        OlderButton.Click += async (_, _) => await LoadOlderAsync();
        SetCandidates(candidates, suggestions);
        // Details' "Also on" names the conversation it offered, so the dialog opens with that one checked; the user still
        // chooses Add, and can uncheck it. Only what is offered here, and no more than there is room for. Older loads keep it
        // checked, as they keep every choice (SetCandidates).
        if (preselected is not null)
            foreach (var row in rows.Where(r => preselected.Contains(r.Chat.Id)).Take(maxChoices)) row.IsChecked = true;
    }

    internal void SetCandidates(IReadOnlyList<ChatSummary> candidates, IReadOnlyList<MergeSuggestion> suggestions)
    {
        var selected = Selected.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        rows.Clear();
        // A merged conversation the starting one looks like goes first: joining the history already made is likelier what
        // the user wants than making a second one beside it.
        var joinSuggestions = MergeJoins.Suggest(anchors, joinOrder);
        foreach (var suggestion in joinSuggestions)
            Add(suggestion.Chat, Reason(suggestion.Kind) + " · " + MergeJoins.Detail(joins[suggestion.Chat.Id]), Reason(suggestion.Kind), Section.Suggested);
        foreach (var suggestion in suggestions)
            Add(suggestion.Chat, Reason(suggestion.Kind) + " · " + routeLabel(suggestion.Chat) + Calls(suggestion.Chat), Reason(suggestion.Kind), Section.Suggested);
        var offered = joinSuggestions.Select(s => s.Chat.Id).Concat(suggestions.Select(s => s.Chat.Id)).ToHashSet(StringComparer.Ordinal);
        foreach (var target in joinOrder.Where(t => !offered.Contains(t.Row.Id)))
            Add(target.Row, MergeJoins.Detail(target), null, Section.Merged);
        foreach (var candidate in candidates.Where(c => !offered.Contains(c.Id)))
            Add(candidate, serviceLabel(candidate) + Calls(candidate), null, Section.All);
        foreach (var row in rows) if (selected.Contains(row.Chat.Id)) row.IsChecked = true;
        ApplyFilter(); Changed();
    }

    private void ApplyFilter()
    {
        // A heading stands over its section's first shown row. With nothing suggested and no merged conversation offered the
        // list is one section and needs none.
        var headed = rows.Any(r => r.Section != Section.All);
        var shown = new List<object>(rows.Count + 3);
        Section? section = null;
        foreach (var row in rows)
        {
            if (!Shows(row)) continue;
            if (headed && section != row.Section) shown.Add(Heading(row.Section));
            section = row.Section;
            shown.Add(row);
        }
        choices.ItemsSource = shown;
    }

    // A merged conversation is found by any of its members' names too: the conversation the user is looking for may be
    // in it, and is never listed on its own.
    private bool Shows(Row row) =>
        (joins.TryGetValue(row.Chat.Id, out var target) ? MergeJoins.SearchText(target) : row.Chat.Title + " " + row.Chat.Network)
            .Contains(Filter.Text, StringComparison.CurrentCultureIgnoreCase);

    internal void EnableOlderLoading(IAsyncRelayCommand command,
        Func<(IReadOnlyList<ChatSummary> Candidates, IReadOnlyList<MergeSuggestion> Suggestions, string? Warning)> current)
    {
        if (loadOlder is not null) loadOlder.CanExecuteChanged -= OlderAvailabilityChanged;
        loadOlder = command; readChoices = current;
        OlderButton.Visibility = Visibility.Visible;
        command.CanExecuteChanged += OlderAvailabilityChanged;
        OlderAvailabilityChanged(null, EventArgs.Empty);
    }

    private void OlderAvailabilityChanged(object? sender, EventArgs args) => OlderButton.IsEnabled =
        !disposed && !loadingOlder && loadOlder?.CanExecute(null) == true;

    internal async Task LoadOlderAsync()
    {
        if (disposed || loadingOlder || loadOlder?.CanExecute(null) != true || readChoices is null) return;
        loadingOlder = true; OlderButton.IsEnabled = false; OlderButton.Content = "Loading older conversations…";
        loadStatus.Visibility = Visibility.Collapsed;
        try
        {
            await loadOlder.ExecuteAsync(null);
            if (disposed) return;
            var next = readChoices();
            SetCandidates(next.Candidates, next.Suggestions);
            if (next.Warning is { } warning) ShowLoadStatus(warning);
            else if (!loadOlder.CanExecute(null)) ShowLoadStatus("All available conversations are listed.");
        }
        catch (Exception) { if (!disposed) ShowLoadStatus("Could not load older conversations. Try again."); }
        finally
        {
            loadingOlder = false;
            if (!disposed) { OlderButton.Content = "Load older conversations"; OlderAvailabilityChanged(null, EventArgs.Empty); }
        }
    }

    private void ShowLoadStatus(string text) { loadStatus.Text = text; loadStatus.Visibility = Visibility.Visible; }

    public void Dispose()
    {
        disposed = true;
        if (loadOlder is not null) loadOlder.CanExecuteChanged -= OlderAvailabilityChanged;
        readChoices = null;
    }

    public TextBox? TitleBox { get; }
    public int MaxChoices { get; }
    public event EventHandler? SelectionChanged;
    public IReadOnlyList<ChatSummary> Selected => [.. rows.Where(r => r.IsChecked).Select(r => r.Chat)];
    public int SuggestedChosen => rows.Count(r => r.Suggested && r.IsChecked);
    public int OtherChosen => rows.Count(r => !r.Suggested && r.IsChecked);
    // A join keeps the merged conversation's name, so the name box only counts for a new merge.
    public bool IsValid => Choice is { } choice && (choice.JoinId is not null || TitleBox is null || !string.IsNullOrWhiteSpace(TitleBox.Text));
    /// <summary>What the checked rows mean (MergeJoins.Choose); null when they mean nothing that can be done.</summary>
    public MergeJoins.Choice? Choice => MergeJoins.Choose(anchors, Selected, JoinRooms, MaxChoices);
    /// <summary>Whether a merged conversation is among the checked rows, valid or not: the dialog says Add, not Merge.</summary>
    public bool JoinChosen => rows.Any(r => r.IsChecked && joins.ContainsKey(r.Chat.Id));
    /// <summary>The room each merged conversation offered here has left.</summary>
    public IReadOnlyDictionary<string, int> JoinRooms { get; }
    internal int JoinCount => rows.Count(r => joins.ContainsKey(r.Chat.Id));
    /// <summary>Whether the different-phone caution is showing in the hint's place.</summary>
    internal bool CautionShown { get; private set; }
    /// <summary>Every row in order, on screen or not.</summary>
    internal IReadOnlyList<Row> Rows => rows;
    /// <summary>The rows the filter leaves, on screen or not.</summary>
    internal IReadOnlyList<Row> ShownRows => [.. rows.Where(Shows)];
    internal int SuggestedCount => rows.Count(r => r.Suggested);
    internal ScrollViewer List { get; }
    internal Grid Footer { get; }

    private void Add(ChatSummary chat, string detail, string? reason, Section section) =>
        rows.Add(new(this, chat, detail, chat.Title + " · " + chat.Network + (reason is null ? "" : " · " + reason), section));

    internal enum Section { Suggested, Merged, All }

    // A conversation offered here. Its choice is kept on the row: the check box that draws it comes and goes with scrolling.
    internal sealed class Row(MergePickerContent picker, ChatSummary chat, string detail, string name, Section section)
    {
        private bool isChecked;
        public ChatSummary Chat => chat;
        public string Detail => detail;
        /// <summary>What a screen reader calls it.</summary>
        public string Name => name;
        public Section Section => section;
        public bool Suggested => section == Section.Suggested;
        /// <summary>The box drawing this row, or null while it is off screen.</summary>
        public CheckBox? Box { get; set; }
        public bool IsChecked
        {
            get => isChecked;
            set
            {
                if (isChecked == value) return;
                isChecked = value;
                if (Box is { } box) box.IsChecked = value;
                picker.Changed();
            }
        }
    }

    // Draws a row or a heading as the list brings it on screen, and keeps the check boxes it is done with for the next rows.
    private sealed partial class RowFactory : IElementFactory
    {
        private readonly Stack<CheckBox> spare = new();

        public UIElement GetElement(ElementFactoryGetArgs args)
        {
            if (args.Data is not Row row) return new TextBlock { Text = (string)args.Data, FontSize = 12,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 0) };
            var box = spare.Count > 0 ? spare.Pop() : New();
            var label = (StackPanel)box.Content;
            ((TextBlock)label.Children[0]).Text = row.Chat.Title;
            ((TextBlock)label.Children[1]).Text = row.Detail;
            AutomationProperties.SetName(box, row.Name);
            box.IsChecked = row.IsChecked;
            // Last, so drawing the row's choice is not taken for the user making it.
            box.Tag = row; row.Box = box;
            return box;
        }

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
            if (args.Element is not CheckBox box) return;
            if (box.Tag is Row row) row.Box = null;
            box.Tag = null;
            spare.Push(box);
        }

        private static CheckBox New()
        {
            var label = new StackPanel { Spacing = 2 };
            label.Children.Add(new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis });
            label.Children.Add(new TextBlock { FontSize = 12, Opacity = .7, TextTrimming = TextTrimming.CharacterEllipsis });
            var box = new CheckBox { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch };
            void Chosen(object sender, RoutedEventArgs args) { if (box.Tag is Row row) row.IsChecked = box.IsChecked == true; }
            box.Checked += Chosen;
            box.Unchecked += Chosen;
            return box;
        }
    }
    private void Changed()
    {
        UpdateCaution();
        if (TitleBox is not null) TitleBox.IsEnabled = !JoinChosen;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }
    // Only a choice raises it, so nothing shows before a box is checked (MergeSuggestions.PhonesCaution owns the rule).
    // Joining a merged conversation, what is new to it is the starting conversation and any plain ones chosen, held
    // against its members.
    private void UpdateCaution()
    {
        var selected = Selected;
        var plain = selected.Where(c => !joins.ContainsKey(c.Id)).ToArray();
        var joined = selected.Where(c => joins.ContainsKey(c.Id)).SelectMany(c => joins[c.Id].Members).ToArray();
        var shown = plain.Length == selected.Count
            ? MergeSuggestions.PhonesCaution(anchors, plain)
            : MergeSuggestions.PhonesCaution(joined, anchors.Concat(plain));
        if (shown == CautionShown) return;
        CautionShown = shown;
        hint.Opacity = shown ? 0 : HintOpacity;
        caution.Opacity = shown ? 1 : 0;
        AutomationProperties.SetAccessibilityView(hint, shown ? AccessibilityView.Raw : AccessibilityView.Content);
        AutomationProperties.SetAccessibilityView(cautionText, shown ? AccessibilityView.Content : AccessibilityView.Raw);
        if (shown) FrameworkElementAutomationPeer.FromElement(cautionText)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
    private static string Heading(Section section) => section switch
    {
        Section.Suggested => "Suggested",
        Section.Merged => "Merged conversations",
        _ => "All conversations",
    };
    private static string Reason(MergeMatchKind kind) => MergeSuggestions.Reason(kind);
    private static string Calls(ChatSummary chat) => MergedConversations.IsCall(chat) ? " · Calls and voicemail" : "";
    private static string Number(int count) => count >= 1 && count <= Numbers.Length ? Numbers[count - 1] : count.ToString();
}
