using Microsoft.UI.Xaml;
using MessageLink.App.Services.Messenger;

namespace MessageLink.App;

// Messenger's Settings card: its account and encrypted conversations, which are signed in and turned on on the server's page.
public sealed partial class MainWindow
{
    private MessageLink.Core.Services.IMessengerAccount MessengerService => App.Ports.MessengerAccount;

    // The encrypted connection's state for the Settings card (MessengerEncryptedStatus). Asked of the server,
    // throttled by its backend; the card is redrawn only when the answer changed, so this cannot loop.
    private async Task RefreshMessengerEncryptedAsync()
    {
        try
        {
            if (await MessengerService.RefreshEncryptedStateAsync() && !closed) UpdateSettingsStatus();
        }
        catch (Exception) { /* The card keeps what it last knew. */ }
    }
    // The card follows the account as it changes. The encrypted connection comes up a second or two after sign-in, and
    // once the helper's own event has told the account, the card's ask above finds nothing new, so without this the card
    // would keep saying Connecting until Settings was opened again. The account's Changed
    // also fires for every chat change, so only a state other than the one last drawn redraws.
    private MessageLink.Core.Services.MessengerAccountState? drawnMessengerState;
    private void InitializeMessengerSettings()
    {
        var messenger = MessengerService;
        messenger.Changed += MessengerAccount_Changed;
        Closed += (_, _) => messenger.Changed -= MessengerAccount_Changed;
    }

    private void MessengerAccount_Changed(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() =>
    {
        var state = MessengerService.State;
        if (closed || state == drawnMessengerState) return;
        var shown = SettingsLoaded && SettingsHost.Visibility == Visibility.Visible;
        UpdateSettingsStatus();
        if (shown) MessageLink.App.Services.AppLog.Write($"settings messenger followed connected={state.Connected} encrypted={state.Encrypted}");
    });
    private MessageLink.Core.Services.IInstagramAccount InstagramService => App.Ports.InstagramLifecycle;

    // Sends still open when the app last closed: loaded once, then each looked up (never resent) as providers connect.
    private async void CheckInterruptedSends()
    {
        try { await App.Ports.InterruptedSends.CheckAsync(); }
        catch { /* Best effort: a send that cannot be looked up stays explained until dismissed. */ }
    }
}
