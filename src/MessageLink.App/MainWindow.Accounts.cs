using System.Collections.Specialized;
using MessageLink.App.Services;

namespace MessageLink.App;

// Which accounts this app has (AppAccounts), for everything in the window that asks, and hearing when that changes.
public sealed partial class MainWindow
{
    // Every account as it stands now, made each time it is asked.
    private AppAccounts AllAccounts => new([.. Connection.Accounts], MessengerService.State, InstagramService.State, VoiceService.Accounts, HermesService.State,
        App.Ports.ProviderConnectionsIfAny, SignedInHere);

    // The sign-ins in this PC's own files, which are its own server's. None of them on a PC that uses a server elsewhere, whose accounts are signed in there.
    private static SavedSignIns? SignedInHere => ProtocolMode.IsLocal && !ProtocolMode.Current.OwnServer ? null : SavedSignIns.Here;

    // Calls back on this window's thread when an account may have come, gone or connected, until what it returns is called. Each service's own signal, rather
    // than a hook in every sign-in flow: a server's accounts arrive through the same ones.
    private Action WatchAccounts(Action changed)
    {
        var (messenger, instagram, voice, hermes) = (MessengerService, InstagramService, VoiceService, HermesService);
        void Changed(object? sender, EventArgs args) => DispatcherQueue.TryEnqueue(() => changed());
        void ListChanged(object? sender, NotifyCollectionChangedEventArgs args) => DispatcherQueue.TryEnqueue(() => changed());
        Connection.Accounts.CollectionChanged += ListChanged;
        messenger.Changed += Changed; instagram.Changed += Changed; voice.Changed += Changed; hermes.Changed += Changed;
        return () =>
        {
            Connection.Accounts.CollectionChanged -= ListChanged;
            messenger.Changed -= Changed; instagram.Changed -= Changed; voice.Changed -= Changed; hermes.Changed -= Changed;
        };
    }

    // The list's service filter and the merges, given the accounts anew. New chat's services follow while it is open.
    internal void UpdateAccountFilters()
    {
        var accounts = AllAccounts.Filters();
        Chats.SetAccounts(accounts);
        Merges.SetAccounts(accounts);
        if (refreshNewChatServices is { } refresh) _ = refresh();
        // A Messenger send left open by the last session can only be looked up once Messenger is connected.
        if (MessengerService.State.Connected) CheckInterruptedSends();
    }
}
