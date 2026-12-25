using Microsoft.Extensions.DependencyInjection;
using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// Send later and "Remind me about this message", where they meet the application. Both are local: a time kept in the
// protected store and a timer that runs while Message Link does. Scheduled messages go through the one outbox every
// composer uses; reminders are raised through the one notification observer, and are also handed to Windows for their
// moment so they come while Message Link is closed (ReminderSchedule), as are snoozed conversations' reminders. One missed with the
// PC off or asleep comes once Message Link runs again.
public partial class App
{
    partial void AddSchedulingServices(ServiceCollection collection)
    {
        // The scheduled sends themselves are the client composition's (SendLater); the window adds only how a conversation names its account.
        collection.AddSingleton(new ScheduledAccountOf(ScheduledScopeAsync));
        collection.AddSingleton(sp => new ScheduledHeldNotices(sp.GetRequiredService<ScheduledSends>(), sp.GetRequiredService<NotificationObserver>(), sp.GetRequiredService<IChatReader>()));
        // Reminders Windows holds for their moment, so they come on time while Message Link is closed (ReminderSchedule). The
        // snooze service picks the schedule up from the container through its optional parameter.
        collection.AddSingleton<IScheduledNotifications>(sp =>
        {
            var notifications = sp.GetRequiredService<WindowsNotifications>();
            return new WindowsScheduledNotifications(notifications.Payload, () => notifications.IsReady, AppLog.Write);
        });
        collection.AddSingleton(sp => new ReminderSchedule(sp.GetRequiredService<IScheduledNotifications>(), sp.GetRequiredService<INotificationStore>(),
            sp.GetRequiredService<NotificationPreferences>(), log: AppLog.Write));
        collection.AddSingleton(sp => new MessageReminders(sp.GetRequiredService<SavedMessages>(),
            async _ => await Ports.SavedMessageAccountsAsync(), sp.GetRequiredService<NotificationObserver>(),
            dispatcher: sp.GetRequiredService<IUiDispatcher>(), log: AppLog.Write, windows: sp.GetRequiredService<ReminderSchedule>(), gone: GoneFromServer));
    }

    // A conversation as this PC last showed it, for building what Windows holds for a snooze: the list's copy of a single
    // conversation (LocalSearchCatalog, with this PC's names and settings), and a merged one from its members' copies. Null
    // for one not shown this session. Both are safe off the interface thread, where a snooze pass can run. Never a service.
    private static Func<string, MessageLink.Core.Messaging.ChatSummary?> LocalChat(LocalSearchCatalog catalog, MergedConversations merges) => id =>
    {
        if (!MergedConversations.IsMerged(id)) return catalog.Chat(id);
        if (merges.Find(id) is null) return null;
        try { return merges.Summary(id); }
        catch (InvalidOperationException) { return null; }
    };

    // What Windows holds for reminders follows what they should show: notifications on or off, Notification options (the
    // detail shown, a service off, its sound) and Pause each build them again. An account added or removed changes which
    // reminders are wanted at all (AccountsChanged). Hooked once, with the reminders; the settings live as long as the app.
    private bool reminderSettingsHooked;
    private void HookReminderSettings()
    {
        if (reminderSettingsHooked || services?.GetService<NotificationSettings>() is not { } settings) return;
        reminderSettingsHooked = true;
        settings.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName is nameof(NotificationSettings.Options) or nameof(NotificationSettings.Enabled)) RescheduleReminders(rebuild: true);
        };
        settings.PauseChanged += (_, _) => RescheduleReminders(rebuild: true);
    }

    private void RescheduleReminders(bool rebuild)
    {
        services?.GetService<MessageReminders>()?.Reschedule(rebuild);
        services?.GetService<NotificationSnoozeService>()?.Reschedule(rebuild);
    }

    // Whether the server has said it doesn't have this conversation's account. Not while nothing is known, nor for an account
    // that is signed out, down or out of reach (IProviderConnectionState.Lacks): what this PC keeps of those stays.
    private static bool GoneFromServer(string chatId) => Ports.ProviderConnectionsIfAny?.Lacks(chatId) == true;

    // Whether a conversation's service is connected, for a snooze that was missed (NotificationSnoozeService). Without a server to say, it is.
    private static bool ServiceConnected(string chatId) => Ports.ProviderConnectionsIfAny?.IsConnected(chatId) != false;

    // The server said which accounts it has, for the first time in this run or because one came or went (ServerAccounts).
    // Windows stops holding the reminders of an account that is gone (they stay on this PC for when it is back) and holds an
    // added one's, and the senders' photos of a gone account's notifications go. Each looks at what this PC holds rather than
    // at what changed, so an account removed while Message Link was closed is caught at the next start. Search drops its rows by
    // itself (ComposedClient), and the server ends what always sent with it (SharedMergeMembership).
    private void AccountsChanged(IReadOnlyList<string> left)
    {
        Step("reminders", () => RescheduleReminders(rebuild: false));
        Step("photos", () => _ = ReleaseGonePhotosAsync());
        // Drawn again from the list; one drawn at a start holds only what the list shows.
        if (left.Count > 0) Step("jump list pictures", () => services?.GetService<JumpListIcons>()?.Clear("account_removed"));
    }

    private async Task ReleaseGonePhotosAsync()
    {
        try
        {
            if (services?.GetService<NotificationPhotos>() is { } photos && services.GetService<WindowsNotifications>() is { } toasts && await toasts.LiveIdsAsync() is { } live)
                await photos.ReleaseGoneAsync(live, services.GetRequiredService<INotificationStore>(), GoneFromServer);
        }
        catch (Exception failure) { AppLog.Write($"notification photos release failed error={failure.GetType().Name}"); }
    }

    // Google Messages' local data was reset: the service stays signed in, so its reminders are not set aside as a removed
    // account's are (the reset ends Google's snoozes and reminders itself, and Windows lets them go as they end); only the photos go,
    // the senders' and the originals kept for its saved messages.
    internal void AccountDataReset()
    {
        Step("photos", () => services?.GetService<NotificationPhotos>()?.Clear("reset"));
        Step("jump list pictures", () => services?.GetService<JumpListIcons>()?.Clear("reset"));
        Step("saved photos", () => ForgetSavedPhotos("google-direct:", "reset"));
    }

    // The originals kept for saved messages from that account's conversations (SavedPhotos). The saved messages stay, as
    // they do through a sign-out; their photos are read from the service again once it is back. In the background: a
    // database delete must not hold up the sign-out's interface, and a failure is a line in the log, never a notice.
    private void ForgetSavedPhotos(string chatPrefix, string reason)
    {
        if (services?.GetService<SavedPhotos>() is not { } kept) return;
        _ = Task.Run(async () =>
        {
            try { await kept.ForgetAsync(chatPrefix, reason); }
            catch (Exception failure) { AppLog.Write($"saved photos forget failed reason={reason} error={failure.GetType().Name}"); }
        });
    }

    private static void Step(string what, Action step)
    {
        try { step(); }
        catch (Exception failure) { AppLog.Write($"account change step failed step={what} error={failure.GetType().Name}"); }
    }

    // Which Messenger account a conversation belongs to now, from the list this PC shows (never a service request); null for
    // any other service, whose ids already name their account or are cleared by their own reset, and for a conversation
    // not listed yet. On the interface thread, where the schedule runs.
    private Task<string?> ScheduledScopeAsync(string chatId) =>
        chatId.StartsWith("messenger:", StringComparison.Ordinal) && window?.Chats.Inbox.AllLoadedChats.FirstOrDefault(chat => chat.Id == chatId) is { } source
            ? Ports.SavedMessageScopeAsync(source) : Task.FromResult<string?>(null);

    // With the window, after notifications are registered: overdue scheduled messages are judged against this moment
    // (held rather than sent when long past), and reminders that came due while Message Link was closed are looked at once the
    // start-up quiet period has passed, so they do not arrive among the start's own catching up. One Windows held may have been
    // shown, and is raised a little later (ReminderSchedule).
    private void StartScheduling()
    {
        if (services?.GetService<ScheduledSends>() is { } scheduled)
            _ = StartScheduledSendsAsync(scheduled);
        services?.GetService<MessageReminders>()?.Start(ProgressIndicator.QuietRemaining(ProgressIndicator.StartupQuiet) + TimeSpan.FromSeconds(5));
        HookReminderSettings();
        HookAccounts();
    }

    // Once, with the reminders, each brought to the interface thread, where the reminders' account lookups belong. A service
    // that has just connected can bring snoozes of its own, looked at again from this PC's copies; one that only dropped, or
    // is still connecting, changes nothing here.
    private bool accountsHooked;
    private void HookAccounts()
    {
        if (accountsHooked) return;
        accountsHooked = true;
        Ports.ConnectionHealth.Connected += _ => OnInterface(() => Step("snoozes", () => services?.GetService<NotificationSnoozeService>()?.Reschedule(false)));
        if (services?.GetService<MessageLink.Client.ServerAccounts>() is not { } accounts) return;
        accounts.Changed += left => OnInterface(() => AccountsChanged(left));
        AccountsChanged([]);
    }

    private void OnInterface(Action act)
    {
        try { _ = dispatcher?.InvokeAsync(() => { act(); return Task.CompletedTask; }); }
        catch (Exception) { /* Shutting down: nothing to look at again. */ }
    }

    private static async Task StartScheduledSendsAsync(ScheduledSends scheduled)
    {
        try { await scheduled.StartAsync(); }
        catch (Exception failure) { AppLog.Write($"scheduled-send load failed error={failure.GetType().Name}"); }
    }

    // First thing at quit: nothing scheduled starts sending once the app is closing. A message only waiting stays for the
    // next run, and is not sent at quit (nor is an Undo send's held message: that goes back to its draft).
    private void StopScheduling()
    {
        services?.GetService<ScheduledSends>()?.Stop();
        services?.GetService<MessageReminders>()?.Stop();
    }
}
