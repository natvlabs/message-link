using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using MessageLink.App.Services.Move;
using MessageLink.App.Services.Tailnet;

namespace MessageLink.App.Views;

/// <summary>What a Settings card that goes somewhere looks like (<see cref="ServerScreen"/> and MainWindow's cards share it).</summary>
internal static class SettingsCards
{
    /// <summary>To another screen of Settings, and out to a page in the browser.</summary>
    public const string ToScreen = "", ToBrowser = "";

    /// <summary>
    /// The button that lies over a card's first line, out to the card's edges, with <paramref name="glyph"/> at its right: all of the card lights up and takes the click, as a row
    /// that goes somewhere does in Windows' own Settings. Made once per line; the text beside it leaves room for the mark, so a column of them still reads down the page.
    /// </summary>
    public static Button LinkOver(Grid line, ResourceDictionary styles, string glyph, RoutedEventHandler open)
    {
        if (line.Children.OfType<Button>().FirstOrDefault() is { } made) return made;
        var link = new Button { Style = (Style)styles["SettingsCardLink"], Content = new FontIcon { Glyph = glyph, FontSize = glyph == ToScreen ? 12 : 14 } };
        Grid.SetColumnSpan(link, 3);
        Grid.SetRowSpan(link, 2);
        link.Click += open;
        line.Children.Add(link);
        return link;
    }

    /// <summary>A button that copies <paramref name="text"/> and then says so; it says Copy when the clipboard refused it.</summary>
    public static Button CopyButton(Func<string> text, Func<string, bool> copy)
    {
        var button = new Button { Content = ServerWords.Copy };
        button.Click += (_, _) => button.Content = copy(text()) ? ServerWords.Copied : ServerWords.Copy;
        return button;
    }
}

/// <summary>What <see cref="ServerScreen"/> asks of the window, which holds the server's stores.</summary>
/// <param name="Connect">Pairs and checks the server (address, fingerprint, pairing code), as <see cref="ServerSetup.ConnectAsync"/> does.</param>
/// <param name="Join">Asks to join (address; the code to show is handed to the callback once known, and the finish code is asked for once approved), as <see cref="ServerSetup.JoinAsync"/> does.</param>
/// <param name="ChangeAddress">Tries a new address for the saved server, as <see cref="ServerSetup.ChangeAddressAsync"/> does.</param>
/// <param name="PairAgain">A new pairing code for the saved server.</param>
/// <param name="Connected">A server was joined or connected to from here: the next state follows.</param>
/// <param name="OpenJoinPage">Opens the page a request to join this address is approved on, where there is one (<see cref="ServerSetup.WhileJoining"/>).</param>
/// <param name="Copy">Copies the code to match; false when the clipboard refused it.</param>
internal sealed record ServerScreenActions(
    Func<string, string, string, CancellationToken, Task<ConnectResult>> Connect,
    Func<string, Action<string>, Func<bool, CancellationToken, Task<string?>>, CancellationToken, Task<JoinResult>> Join,
    Func<string, Task<AddressOutcome>> ChangeAddress,
    Func<string, CancellationToken, Task<ConnectResult>> PairAgain,
    Action Connected, Action OpenPage, Action Restart, Action Forget, Action AddressChanged, Action<string> OpenJoinPage, Func<string, bool> Copy)
{
    /// <summary>The Tailscale card, when this PC may run Tailscale for this server; none for a server the environment names.</summary>
    public TailnetScreenActions? Tailnet { get; init; }

    /// <summary>A line or link was pasted into the address (what it filled in), or the address no longer is the pasted one (null).</summary>
    public Action<PastedServer?>? Pasted { get; init; }
}

/// <summary>What the Tailscale card asks of the window.</summary>
/// <param name="Read">The card as it stands now.</param>
/// <param name="Open">Opens a page in the browser (the sign-in page, the admin console).</param>
/// <param name="Copy">Copies the Tailnet Lock command; false when the clipboard refused it.</param>
/// <param name="SignOut">Asks first, then signs this PC out of Tailscale.</param>
/// <param name="FindAgain">Looks for the joined server through Tailscale, by its certificate.</param>
/// <param name="FindServer">Looks for a server that isn't joined yet, by its name there.</param>
/// <param name="OpenServerPage">Opens the joined server's page, once its certificate has answered there.</param>
internal sealed record TailnetScreenActions(Func<TailnetCard> Read, Action SignIn, Action<Uri> Open, Func<string, bool> Copy, Action UseAnother, Action SignOut, Action FindAgain,
    Func<string, CancellationToken, Task<TailnetServer?>> FindServer, Action OpenServerPage);

/// <summary>
/// Settings → Connections › Server (<see cref="ServerWords"/> has every sentence), a screen rather than a dialog. With no server named: its address and Ask to
/// join, which waits here for the server's owner to approve this PC, showing the code to match; or, behind a link, the fingerprint and a pairing code. With one named: its
/// address, which can change at any time; a new pairing code, for a PC the server removed; and its page. Everything that can go wrong is said in place.
/// </summary>
internal sealed class ServerScreen
{
    private readonly ResourceDictionary styles;
    private readonly ServerScreenActions actions;
    private readonly CancellationTokenSource leaving = new();
    // How this PC stands with the server, beside its address; only on a screen that has one.
    private StackPanel? stateRow;
    private Ellipse? stateDot;
    private TextBlock? stateWord;
    // Pair this PC again: only for a PC the server no longer lets in, so it stays out of the way while the server answers.
    private Border? pairCard;

    public StackPanel Content { get; } = new() { Spacing = 8 };

    public ServerScreen(ServerView view, ResourceDictionary styles, ServerScreenActions actions)
    {
        this.styles = styles;
        this.actions = actions;
        switch (view.Page)
        {
            // A new copy already runs its own server (ServerSetup.ForNewCopy), where its accounts are most likely to go: that comes first, with its page one click away, and
            // joining a server elsewhere waits behind an expander.
            case ServerPage.NewCopy:
                Content.Children.Add(Card(OwnServerFirst()));
                Content.Children.Add(Elsewhere());
                break;
            case ServerPage.NotSetUp or ServerPage.NewCopyJoining:
                Content.Children.Add(Card(JoinForm(first: true)));
                break;
            case ServerPage.Connected or ServerPage.Joined:
                Content.Children.Add(Card(AddressCard(view.Server ?? "", view.FromEnvironment)));
                if (!view.FromEnvironment && actions.Tailnet is not null) Content.Children.Add(Card(TailscaleCard()));
                if (!view.FromEnvironment) Content.Children.Add(pairCard = Card(PairCard()));
                Content.Children.Add(PageLink());
                if (view.CanForget) Content.Children.Add(Card(ForgetCard()));
                break;
            case ServerPage.OwnServer:
                Content.Children.Add(Card(Body(ServerWords.RowOwnServer(view.Server))));
                Content.Children.Add(PageLink(here: true));
                break;
        }
    }

    /// <summary>The person left the screen: a request still waiting is withdrawn, and a pairing under way stops.</summary>
    public void Leave() => leaving.Cancel();

    /// <summary>
    /// Where this PC's connection to the server stands, in the words and colours of an account's row, and by which route (<c>home</c> or <c>tailnet</c>, when
    /// there was a choice); null when it isn't a client of one.
    /// </summary>
    public void ShowState(MessageLink.Protocol.ServerConnectionState? state, string? route = null)
    {
        if (pairCard is not null) pairCard.Visibility = state is { IsConnected: true } ? Visibility.Collapsed : Visibility.Visible;
        if (stateRow is null || stateWord is null || stateDot is null) return;
        stateRow.Visibility = state is null ? Visibility.Collapsed : Visibility.Visible;
        if (state is null) return;
        var now = state.IsConnected;
        stateWord.Text = Services.Tailnet.TailnetCard.StateWords(state, route);
        stateDot.Visibility = now ? Visibility.Collapsed : Visibility.Visible;
        if (now) stateWord.ClearValue(TextBlock.ForegroundProperty);
        else
        {
            var caution = ThemeResources.Brush("SystemFillColorCautionBrush");
            stateDot.Fill = caution;
            stateWord.Foreground = caution;
        }
    }

    // ---- A server is named ----

    private UIElement AddressCard(string current, bool fixedAddress)
    {
        var panel = new StackPanel { Spacing = 10 };
        var heading = new Grid { ColumnSpacing = 12 };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.Children.Add(Label(ServerWords.AddressHeader));
        stateRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(stateRow, 1);
        stateDot = new Ellipse { Style = (Style)styles["ServiceStateDot"], Visibility = Visibility.Collapsed };
        stateWord = Description("");
        AutomationProperties.SetLiveSetting(stateWord, AutomationLiveSetting.Polite);
        stateRow.Children.Add(stateDot);
        stateRow.Children.Add(stateWord);
        heading.Children.Add(stateRow);
        panel.Children.Add(heading);

        var box = new TextBox { Text = current, PlaceholderText = ServerWords.AddressHint, IsReadOnly = fixedAddress, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
        AutomationProperties.SetName(box, ServerWords.AddressHeader);
        if (fixedAddress)
        {
            panel.Children.Add(box);
            return panel;
        }
        panel.Children.Add(Description(ServerWords.ChangeAddressBody));
        var change = new Button { Content = ServerWords.ChangeAddressButton, IsEnabled = false, VerticalAlignment = VerticalAlignment.Top };
        panel.Children.Add(FieldAndButton(box, change));
        var said = Said();
        panel.Children.Add(said);
        var restart = new Button { Content = ServerWords.RestartNow, Visibility = Visibility.Collapsed, HorizontalAlignment = HorizontalAlignment.Left };
        restart.Click += (_, _) => actions.Restart();
        panel.Children.Add(restart);

        var saved = current;
        var busy = false;
        void Settle() => change.IsEnabled = !busy && !string.IsNullOrWhiteSpace(box.Text) && !string.Equals(box.Text.Trim(), saved, StringComparison.OrdinalIgnoreCase);
        box.TextChanged += (_, _) => { Settle(); said.Visibility = Visibility.Collapsed; };
        async void Change()
        {
            if (!change.IsEnabled) return;
            busy = true;
            Settle();
            Say(said, ServerWords.Checking);
            try
            {
                var outcome = await actions.ChangeAddress(box.Text);
                Say(said, ServerSetup.AddressSentence(outcome));
                if (outcome != AddressOutcome.Changed) return;
                saved = box.Text.Trim();
                restart.Visibility = Visibility.Visible;
                actions.AddressChanged();
            }
            catch (Exception) { Say(said, ServerSetup.AddressSentence(AddressOutcome.NotReached)); }
            finally { busy = false; Settle(); }
        }
        change.Click += (_, _) => Change();
        OnEnter(box, Change);
        return panel;
    }

    private UIElement PairCard()
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(Label(ServerWords.PairAgainTitle));
        panel.Children.Add(Description(ServerWords.PairAgainBody));
        var code = new TextBox { PlaceholderText = ServerWords.PairAgainHeader, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };
        AutomationProperties.SetName(code, ServerWords.PairAgainHeader);
        var pair = new Button { Content = ServerWords.PairAgainButton, IsEnabled = false, VerticalAlignment = VerticalAlignment.Top };
        panel.Children.Add(FieldAndButton(code, pair));
        var said = Said();
        panel.Children.Add(said);
        var busy = false;
        // TextChanged comes after the change, so the box's own clearing below would arrive after the sentence it was cleared for and hide it at once.
        var clearing = false;
        void Settle() => pair.IsEnabled = !busy && !string.IsNullOrWhiteSpace(code.Text);
        code.TextChanged += (_, _) =>
        {
            Settle();
            if (clearing && code.Text.Length == 0) { clearing = false; return; }
            clearing = false;
            said.Visibility = Visibility.Collapsed;
        };
        async void Pair()
        {
            if (!pair.IsEnabled) return;
            busy = true;
            Settle();
            said.Visibility = Visibility.Collapsed;
            try
            {
                var result = await actions.PairAgain(code.Text, leaving.Token);
                if (result.Connected && code.Text.Length > 0) { clearing = true; code.Text = ""; }
                Say(said, result.Connected ? ServerWords.PairedAgain : result.Sentence);
            }
            catch (OperationCanceledException) { }
            catch (Exception) { Say(said, ServerWords.PairAgainFailed); }
            finally { busy = false; Settle(); }
        }
        pair.Click += (_, _) => Pair();
        OnEnter(code, Pair);
        return panel;
    }

    // The way out to the server's page: a card of its own that goes to the browser, or for this PC's own server to Message Link's window of the page.
    private Border PageLink(bool here = false)
    {
        var line = new Grid { ColumnSpacing = 12 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var words = new StackPanel { Spacing = 3, Margin = new Thickness(0, 0, 24, 0) };
        words.Children.Add(Label(ServerWords.ManageTitle));
        words.Children.Add(Description(here ? ServerWords.ManageBodyHere : ServerWords.ManageBody));
        line.Children.Add(words);
        var link = SettingsCards.LinkOver(line, styles, SettingsCards.ToBrowser, (_, _) => actions.OpenPage());
        AutomationProperties.SetName(link, here ? ServerWords.OpenServerPageHere : ServerWords.OpenServerPage);
        return Card(line);
    }

    // ---- A new copy, which runs its own server already ----

    private StackPanel OwnServerFirst()
    {
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(Label(ServerWords.OwnServerTitle));
        panel.Children.Add(Body(ServerWords.OwnServerBody));
        panel.Children.Add(Act(ServerWords.OpenPageButton, actions.OpenPage, accent: true));
        return panel;
    }

    // Closed until asked for: the join form.
    // Opened again by an approval that arrives while it is closed: the finish code has only minutes.
    private Expander? elsewhereBox;

    private Expander Elsewhere()
    {
        var header = new StackPanel { Spacing = 3, Padding = new Thickness(0, 12, 0, 12) };
        header.Children.Add(Label(ServerWords.ElsewhereTitle));
        header.Children.Add(Description(ServerWords.ElsewhereBody));
        var expander = new Expander
        {
            Header = header, Content = JoinForm(first: false),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(expander, ServerWords.ElsewhereTitle);
        elsewhereBox = expander;
        return expander;
    }

    private UIElement ForgetCard()
    {
        var line = new Grid { ColumnSpacing = 12 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var words = new StackPanel { Spacing = 3 };
        words.Children.Add(Label(ServerWords.Forget));
        words.Children.Add(Description(ServerWords.ForgetBody));
        line.Children.Add(words);
        var forget = new Button { Content = ServerWords.ForgetButton, VerticalAlignment = VerticalAlignment.Center };
        forget.Click += (_, _) => actions.Forget();
        Grid.SetColumn(forget, 1);
        line.Children.Add(forget);
        return line;
    }

    // ---- Tailscale on this PC ----

    private StackPanel? tailnetPanel;
    private TailnetCard? tailnetShown;

    // The card, drawn again whenever what it shows changes (ShowTailnet): the node's state, the server's lookup, the connection's route.
    private StackPanel TailscaleCard()
    {
        tailnetPanel = new StackPanel { Spacing = 10 };
        if (actions.Tailnet is { } tailnet) ShowTailnet(tailnet.Read());
        return tailnetPanel;
    }

    /// <summary>Draws the Tailscale card, or what joining through Tailscale waits for, as <paramref name="card"/> says, unless it shows that already.</summary>
    public void ShowTailnet(TailnetCard card)
    {
        showTailscaleFirst?.Invoke(card);
        if (tailnetPanel is not { } panel || actions.Tailnet is not { } tailnet || card == tailnetShown) return;
        tailnetShown = card;
        panel.Children.Clear();
        panel.Children.Add(Label(ServerWords.TailscaleTitle));
        if (card.Phase == TailnetPhase.Running) Running(panel, card, tailnet);
        else SigningIn(panel, card, tailnet, Description(ServerWords.TailscaleIntro));
    }

    // What this PC's Tailscale waits for until it runs. intro: what the sign-in is for, above its button.
    private static void SigningIn(StackPanel panel, TailnetCard card, TailnetScreenActions tailnet, TextBlock intro)
    {
        void SignIn()
        {
            panel.Children.Add(intro);
            panel.Children.Add(Act(ServerWords.TailscaleSignIn, tailnet.SignIn, accent: true));
        }
        switch (card.Phase)
        {
            case TailnetPhase.Off:
                SignIn();
                break;
            case TailnetPhase.CouldNotStart:
                panel.Children.Add(Body(ServerWords.TailscaleCouldNotStart));
                // A state this Windows user cannot read is only ever left by starting anew; a helper that could not run may run next time.
                panel.Children.Add(card.Unreadable ? Act(ServerWords.TailscaleUseAnother, tailnet.UseAnother) : Act(ServerWords.TailscaleSignIn, tailnet.SignIn));
                break;
            case TailnetPhase.Starting:
                panel.Children.Add(Waiting(ServerWords.TailscaleStarting));
                break;
            case TailnetPhase.NeedsLogin when card.Status?.SignInPage is { } signIn:
                panel.Children.Add(Body(ServerWords.TailscaleFinishSignIn));
                panel.Children.Add(Link(ServerWords.TailscaleOpenSignIn, () => tailnet.Open(signIn)));
                break;
            case TailnetPhase.NeedsLogin:
                // Signed out while it ran (its key expired): Tailscale gives a sign-in page only when asked, which Sign in does.
                SignIn();
                break;
            case TailnetPhase.NeedsApproval:
                panel.Children.Add(Body(ServerWords.TailscaleApprove));
                panel.Children.Add(Link(ServerWords.TailscaleOpenAdmin, () => tailnet.Open(new Uri(ServerWords.TailscaleAdminConsole))));
                break;
            case TailnetPhase.Locked:
                panel.Children.Add(Body(ServerWords.TailscaleLock));
                if (card.LockCommand is { } command)
                {
                    var text = new TextBlock { Text = command, FontFamily = new FontFamily("Consolas"), IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
                    var copy = SettingsCards.CopyButton(() => command, tailnet.Copy);
                    copy.VerticalAlignment = VerticalAlignment.Top;
                    var line = new Grid { ColumnSpacing = 8 };
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    line.Children.Add(text);
                    Grid.SetColumn(copy, 1);
                    line.Children.Add(copy);
                    panel.Children.Add(line);
                }
                break;
        }
    }

    private void Running(StackPanel panel, TailnetCard card, TailnetScreenActions tailnet)
    {
        var rows = new Grid { ColumnSpacing = 24, RowSpacing = 6 };
        rows.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rows.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        void Row(string name, string? value, UIElement? below = null)
        {
            if (value is null) return;
            var at = rows.RowDefinitions.Count;
            rows.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = Body(name);
            Grid.SetRow(label, at);
            rows.Children.Add(label);
            var said = new StackPanel { Spacing = 2 };
            said.Children.Add(Description(value));
            if (below is not null) said.Children.Add(below);
            Grid.SetRow(said, at);
            Grid.SetColumn(said, 1);
            rows.Children.Add(said);
        }
        Row(ServerWords.TailscaleAccount, card.Status?.User);
        Row(ServerWords.TailscaleThisPc, card.Status?.Name);
        Row(ServerWords.TailscaleConnection, card.Connection);
        Row(ServerWords.TailscaleStaySignedIn, card.StaySignedIn(System.Globalization.CultureInfo.CurrentCulture),
            card.ExpiryDate is not null && card.MachinePage is { } machine ? TurnOffExpiry(() => tailnet.Open(machine)) : null);
        panel.Children.Add(rows);
        if (card.ServerSaved)
        {
            switch (card.Find)
            {
                case TailnetFind.Looking:
                    panel.Children.Add(Waiting(ServerWords.TailscaleLooking));
                    break;
                case TailnetFind.Found when card.FoundName is { } name:
                    panel.Children.Add(Description(ServerWords.TailscaleFound(name)));
                    break;
                case TailnetFind.NotFound:
                    panel.Children.Add(Body(ServerWords.TailscaleNotFound));
                    panel.Children.Add(Link(ServerWords.TailscaleLookAgain, tailnet.FindAgain));
                    break;
                default:
                    panel.Children.Add(Link(ServerWords.TailscaleFindAgain, tailnet.FindAgain));
                    break;
            }
        }
        if (card.OtherAccount is { } other) panel.Children.Add(Body(other));
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(Act(ServerWords.TailscaleUseAnother, tailnet.UseAnother));
        buttons.Children.Add(Act(ServerWords.TailscaleSignOut, tailnet.SignOut));
        panel.Children.Add(buttons);
    }

    private static Button Act(string text, Action act, bool accent = false)
    {
        var button = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left };
        if (accent) button.Style = ThemeResources.Style("AccentButtonStyle");
        button.Click += (_, _) => act();
        return button;
    }

    // The link to this PC in Tailscale's admin console, and what to choose there, drawn as the console draws it.
    private static StackPanel TurnOffExpiry(Action open)
    {
        var both = new StackPanel { Spacing = 6 };
        both.Children.Add(Link(ServerWords.TailscaleOpenMachine, open));
        both.Children.Add(TailscaleConsoleHint.Create(12));
        return both;
    }

    private static HyperlinkButton Link(string text, Action act)
    {
        var link = new HyperlinkButton { Content = text, Padding = new Thickness(0) };
        link.Click += (_, _) => act();
        return link;
    }

    private static StackPanel Waiting(string text)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        line.Children.Add(new ProgressRing { IsActive = true, Width = 16, Height = 16 });
        var words = Body(text);
        words.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetLiveSetting(words, AutomationLiveSetting.Polite);
        line.Children.Add(words);
        return line;
    }

    // ---- No server is named ----

    // Ask to join by default; a pairing code behind a link. Either stays on the screen until it has connected, saying what went wrong in place. While a request waits, the fields
    // give way to the code to match; Cancel, or leaving the screen, stops asking. first: this is what the screen is for, so it introduces itself and Connect is the accent
    // button; not under the expander, whose own words come first. A person away from home signs this PC in to Tailscale instead, which finds the server (TailscaleFirst).
    private UIElement JoinForm(bool first)
    {
        var content = new StackPanel { Spacing = 12 };
        var address = Field(ServerWords.AddressHeader, ServerWords.AddressHint);
        var codeNote = Description(ServerWords.CodeNote);
        var fingerprint = Field(ServerWords.FingerprintHeader, "");
        var code = Field(ServerWords.CodeHeader, "");
        var codeFields = new StackPanel { Spacing = 12, Visibility = Visibility.Collapsed };
        codeFields.Children.Add(codeNote); codeFields.Children.Add(fingerprint); codeFields.Children.Add(code);
        var switcher = new HyperlinkButton { Content = ServerWords.UseCode, Padding = new Thickness(0) };
        var said = Said();
        var primary = new Button { Content = ServerWords.AskToJoin, HorizontalAlignment = HorizontalAlignment.Left };
        if (first) primary.Style = ThemeResources.Style("AccentButtonStyle");
        var fields = new StackPanel { Spacing = 12 };
        if (first) fields.Children.Add(Label(ServerWords.JoinTitle));
        fields.Children.Add(Body(ServerWords.JoinBody));
        fields.Children.Add(address); fields.Children.Add(codeFields); fields.Children.Add(said); fields.Children.Add(primary);
        var links = new StackPanel { Spacing = 8 };
        var awayLink = new HyperlinkButton { Content = ServerWords.AwayFromHome, Padding = new Thickness(0) };
        if (actions.Tailnet is not null) links.Children.Add(awayLink);
        links.Children.Add(switcher);
        fields.Children.Add(links);

        // What shows while a request waits: a ring until the code is known, then the code to match.
        var ring = new ProgressRing { IsActive = true, Width = 18, Height = 18 };
        var waitingTitle = new TextBlock { Text = ServerWords.Asking, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        heading.Children.Add(ring); heading.Children.Add(waitingTitle);
        var matchCode = new TextBlock { FontFamily = new FontFamily("Consolas"), FontSize = 30, CharacterSpacing = 150, IsTextSelectionEnabled = true, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetLiveSetting(matchCode, AutomationLiveSetting.Polite);
        var copyCode = SettingsCards.CopyButton(() => matchCode.Text, actions.Copy);
        var codeLine = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        codeLine.Children.Add(matchCode); codeLine.Children.Add(copyCode);
        var match = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        // Shown where there is a page to open (ServerPageAccess). For a server on this PC the browser also opens by itself once the request is on the server.
        var openJoinPage = new HyperlinkButton { Content = ServerWords.OpenJoinPage, Padding = new Thickness(0) };
        openJoinPage.Click += (_, _) => actions.OpenJoinPage(address.Text);
        var pageNote = Description("");
        match.Children.Add(Body(ServerWords.Approve)); match.Children.Add(codeLine); match.Children.Add(openJoinPage); match.Children.Add(pageNote); match.Children.Add(Description(ServerWords.WaitingNote));
        // Once approved: the finish code the server's owner sees, typed here, with a word when the last one did not match.
        var finishBox = new TextBox
        {
            Header = ServerWords.FinishHeader, MaxLength = 12, CharacterCasing = CharacterCasing.Upper, FontFamily = new FontFamily("Consolas"), FontSize = 20,
            HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 200, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
        };
        var finishWrong = Body(ServerWords.FinishWrong);
        finishWrong.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(finishWrong, AutomationLiveSetting.Assertive);
        var finishButton = new Button { Content = ServerWords.FinishButton, Style = ThemeResources.Style("AccentButtonStyle"), Visibility = Visibility.Collapsed };
        var finish = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
        finish.Children.Add(Body(ServerWords.FinishBody)); finish.Children.Add(finishBox); finish.Children.Add(finishWrong);
        finish.Children.Add(Description(ServerWords.FinishNote));
        var cancel = new Button { Content = ServerWords.Cancel };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(finishButton); buttons.Children.Add(cancel);
        var waiting = new StackPanel { Spacing = 12, Visibility = Visibility.Collapsed };
        waiting.Children.Add(heading); waiting.Children.Add(match); waiting.Children.Add(finish); waiting.Children.Add(buttons);
        content.Children.Add(fields); content.Children.Add(waiting);
        // Where the request was made from, which it comes back to: the address, or the server found on Tailscale.
        var start = fields;
        StackPanel? away = null;
        var awaySaid = Said();
        void ShowTailscaleFirst()
        {
            if (actions.Tailnet is not { } tailnet) return;
            if (away is null)
            {
                away = new StackPanel { Spacing = 12 };
                away.Children.Add(TailscaleFirst(tailnet, server => { address.Text = server; UseCode(false); Go(); }, () =>
                {
                    // The address found is no use typed at home, and the person asked to type one.
                    address.Text = "";
                    start = fields;
                    ShowStart();
                    address.Focus(FocusState.Programmatic);
                }));
                away.Children.Add(awaySaid);
                content.Children.Add(away);
            }
            start = away;
            ShowStart();
            showTailscaleFirst?.Invoke(tailnet.Read());
        }
        void ShowStart()
        {
            fields.Visibility = start == fields ? Visibility.Visible : Visibility.Collapsed;
            if (away is not null) away.Visibility = start == away ? Visibility.Visible : Visibility.Collapsed;
            waiting.Visibility = Visibility.Collapsed;
        }
        void SayWhy(string sentence) => Say(start == fields ? said : awaySaid, sentence);

        var usingCode = false;
        void UseCode(bool on)
        {
            usingCode = on;
            codeFields.Visibility = usingCode ? Visibility.Visible : Visibility.Collapsed;
            switcher.Content = usingCode ? ServerWords.UseJoin : ServerWords.UseCode;
            primary.Content = usingCode ? ServerWords.Connect : ServerWords.AskToJoin;
            said.Visibility = Visibility.Collapsed;
        }
        switcher.Click += (_, _) => UseCode(!usingCode);
        // The line from the server's Add a PC (or a phone's join link) pasted into the address fills in all three, and the screen connects with the code.
        string? pastedAddress = null;
        address.TextChanged += (_, _) =>
        {
            if (ServerSetup.Pasted(address.Text) is not { } pasted)
            {
                // Typed over: what the link said about the server's Tailscale no longer goes with this address.
                if (pastedAddress is not null && !string.Equals(address.Text.Trim(), pastedAddress, StringComparison.OrdinalIgnoreCase))
                {
                    pastedAddress = null;
                    actions.Pasted?.Invoke(null);
                }
                return;
            }
            pastedAddress = pasted.Address;
            actions.Pasted?.Invoke(pasted);
            address.Text = pasted.Address;
            address.SelectionStart = address.Text.Length;
            fingerprint.Text = pasted.Fingerprint;
            code.Text = pasted.Code;
            UseCode(true);
            codeNote.Text = ServerWords.PastedNote;
        };
        CancellationTokenSource? asking = null;
        TaskCompletionSource<string?>? typing = null;
        void Finished() => typing?.TrySetResult(finishBox.Text);
        // A pasted code is whole, so it goes by itself; one being typed waits for Finish, as a slip there costs one of its three tries.
        var pasted = false;
        finishBox.Paste += (_, _) => pasted = true;
        finishBox.TextChanged += (_, _) =>
        {
            if (!pasted) return;
            pasted = false;
            if (ServerSetup.WholeFinishCode(finishBox.Text)) Finished();
        };
        finishButton.Click += (_, _) => Finished();
        OnEnter(finishBox, Finished);
        cancel.Click += (_, _) => asking?.Cancel();
        var queue = content.DispatcherQueue;
        // While a pairing code is being used the form stays up, and there is no other way in to start beside it: a code that works saves its server and starts Message Link again.
        void Pairing(bool on)
        {
            address.IsReadOnly = fingerprint.IsReadOnly = code.IsReadOnly = on;
            switcher.IsEnabled = awayLink.IsEnabled = !on;
        }
        async void Go()
        {
            if (!primary.IsEnabled) return;
            primary.IsEnabled = false;
            said.Visibility = awaySaid.Visibility = Visibility.Collapsed;
            try
            {
                if (usingCode)
                {
                    Pairing(true);
                    var result = await actions.Connect(address.Text, fingerprint.Text, code.Text, leaving.Token);
                    if (result.Connected) actions.Connected();
                    else Say(said, result.Sentence);
                    return;
                }
                using var stop = asking = CancellationTokenSource.CreateLinkedTokenSource(leaving.Token);
                start.Visibility = Visibility.Collapsed;
                waiting.Visibility = Visibility.Visible;
                match.Visibility = Visibility.Collapsed;
                ring.IsActive = true;
                waitingTitle.Text = ServerWords.Asking;
                finish.Visibility = finishButton.Visibility = Visibility.Collapsed;
                // Asked from whatever thread the approval came on: shown here, and answered by Finish or Enter.
                Task<string?> AskFinish(bool again, CancellationToken token)
                {
                    var asked = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                    queue.TryEnqueue(() =>
                    {
                        typing = asked;
                        ring.IsActive = false;
                        waitingTitle.Text = ServerWords.Approved;
                        if (elsewhereBox is { } box) box.IsExpanded = true;
                        match.Visibility = Visibility.Collapsed;
                        finish.Visibility = finishButton.Visibility = Visibility.Visible;
                        finishWrong.Visibility = again ? Visibility.Visible : Visibility.Collapsed;
                        finishBox.Text = "";
                        finishBox.Focus(FocusState.Programmatic);
                    });
                    return asked.Task.WaitAsync(token);
                }
                var joined = await actions.Join(address.Text, shown => queue.TryEnqueue(() =>
                {
                    matchCode.Text = shown;
                    copyCode.Content = ServerWords.Copy;
                    waitingTitle.Text = ServerWords.Waiting;
                    match.Visibility = Visibility.Visible;
                    var approval = ServerSetup.WhileJoining(address.Text);
                    pageNote.Text = approval?.Note ?? "";
                    pageNote.Visibility = approval?.Note is null ? Visibility.Collapsed : Visibility.Visible;
                    openJoinPage.Visibility = approval?.Page is null ? Visibility.Collapsed : Visibility.Visible;
                    if (approval is { OpensItself: true }) actions.OpenJoinPage(address.Text);
                }), AskFinish, stop.Token);
                typing = null;
                asking = null;
                if (joined.Connected) { actions.Connected(); return; }
                ShowStart();
                if (joined.Outcome != JoinOutcome.Cancelled) SayWhy(joined.Sentence);
            }
            catch (OperationCanceledException) { ShowStart(); }
            catch (Exception)
            {
                ShowStart();
                SayWhy(new ConnectResult(ConnectOutcome.NotReached).Sentence);
            }
            finally { primary.IsEnabled = true; Pairing(false); }
        }
        primary.Click += (_, _) => Go();
        awayLink.Click += (_, _) => ShowTailscaleFirst();
        OnEnter(address, Go);
        OnEnter(code, Go);
        return content;
    }

    // Draws what joining through Tailscale waits for; set once the person chose it (TailscaleFirst).
    private Action<TailnetCard>? showTailscaleFirst;

    // Joining away from home: this PC signs in to Tailscale, then the server is looked for by its name there, which the person can change. connect asks the server at the
    // address found to let this PC in; useAddress goes back to typing one.
    private StackPanel TailscaleFirst(TailnetScreenActions tailnet, Action<string> connect, Action useAddress)
    {
        var panel = new StackPanel { Spacing = 12 };
        var name = TailnetFinder.DefaultServerName;
        // Null while it is still looked for, or before Tailscale runs.
        (TailnetServer? Server, bool Done) look = default;
        // The one found isn't theirs, so another name is asked for.
        var another = false;
        CancellationTokenSource? looking = null;
        object? drawn = null;
        void Stop()
        {
            looking?.Cancel();
            looking = null;
            look = default;
            another = false;
        }
        async void Look()
        {
            Stop();
            var mine = looking = CancellationTokenSource.CreateLinkedTokenSource(leaving.Token);
            Draw(tailnet.Read());
            TailnetServer? found = null;
            try { found = await tailnet.FindServer(name, mine.Token); }
            catch (OperationCanceledException) { return; }
            catch (Exception) { }
            if (looking != mine) return;
            look = (found, true);
            Draw(tailnet.Read());
        }
        void Draw(TailnetCard card)
        {
            // Only what shows here: a status that changed nothing else leaves the box being typed in alone.
            object now = (card.Phase, card.Status?.SignInPage, card.LockCommand, card.Unreadable, look, another);
            if (now.Equals(drawn)) return;
            drawn = now;
            panel.Children.Clear();
            if (card.Phase != TailnetPhase.Running)
            {
                panel.Children.Add(Label(ServerWords.TailscaleSignIn));
                SigningIn(panel, card, tailnet, Body(ServerWords.TailscaleSameAccount));
            }
            else if (!look.Done) panel.Children.Add(Waiting(ServerWords.TailscaleLooking));
            else if (look.Server is { Online: true } server && !another)
            {
                panel.Children.Add(Said(Label(ServerWords.TailscaleFound(server.Name))));
                panel.Children.Add(Act(ServerWords.Connect, () => connect(server.Address), accent: true));
                panel.Children.Add(Link(ServerWords.TailscaleOtherServer, () => { another = true; Draw(tailnet.Read()); }));
            }
            else
            {
                if (!another) panel.Children.Add(Said(Label(look.Server is { } offline ? ServerWords.TailscaleOffline(offline.Name) : ServerWords.TailscaleNotFoundNamed(name))));
                if (look.Server is null) panel.Children.Add(Body(ServerWords.TailscaleRenamed));
                var box = Field(ServerWords.TailscaleServerName, TailnetFinder.DefaultServerName);
                box.Text = name;
                void Again()
                {
                    if (string.IsNullOrWhiteSpace(box.Text)) return;
                    name = box.Text.Trim();
                    Look();
                }
                OnEnter(box, Again);
                panel.Children.Add(box);
                panel.Children.Add(Act(ServerWords.TailscaleLookAgain, Again, accent: true));
                if (another) box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
            }
            panel.Children.Add(Link(ServerWords.TailscaleUseAddress, useAddress));
            if (card.Phase != TailnetPhase.Running) return;
            // The server may be on another account, and a person who doesn't join after all can take this PC off their Tailscale network again.
            var account = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 16 };
            account.Children.Add(Link(ServerWords.TailscaleUseAnother, tailnet.UseAnother));
            account.Children.Add(Link(ServerWords.TailscaleSignOut, tailnet.SignOut));
            panel.Children.Add(account);
        }
        showTailscaleFirst = card =>
        {
            if (card.Phase != TailnetPhase.Running) Stop();
            else if (looking is null) { Look(); return; }
            Draw(card);
        };
        return panel;
    }

    // Said to a screen reader as it appears.
    private static TextBlock Said(TextBlock words)
    {
        AutomationProperties.SetLiveSetting(words, AutomationLiveSetting.Polite);
        return words;
    }

    // ---- The parts ----

    private Border Card(UIElement child) => new() { Style = (Style)styles["SettingsCard"], Child = child };

    private static Grid FieldAndButton(TextBox box, Button button)
    {
        var line = new Grid { ColumnSpacing = 8 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.Children.Add(box);
        Grid.SetColumn(button, 1);
        line.Children.Add(button);
        return line;
    }

    private static void OnEnter(TextBox box, Action act) =>
        box.KeyDown += (_, args) => { if (args.Key == Windows.System.VirtualKey.Enter) { args.Handled = true; act(); } };

    private static TextBox Field(string header, string hint) =>
        new() { Header = header, PlaceholderText = hint, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false };

    private TextBlock Label(string text) => new() { Text = text, Style = (Style)styles["SettingsLabel"] };

    private TextBlock Description(string text) => new() { Text = text, Style = (Style)styles["SettingsDescription"] };

    private static TextBlock Body(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private TextBlock Said()
    {
        var said = Description("");
        said.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(said, AutomationLiveSetting.Assertive);
        return said;
    }

    private static void Say(TextBlock said, string sentence)
    {
        said.Text = sentence;
        said.Visibility = Visibility.Visible;
    }
}
