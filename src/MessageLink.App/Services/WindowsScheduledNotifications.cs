using MessageLink.Core.Services;
using Windows.UI.Notifications;

namespace MessageLink.App.Services;

// Reminders Windows holds and shows at their moment, while Message Link is closed as much as while it runs (ReminderSchedule
// decides which). The Windows App SDK's notification manager has no schedule, so this is the older Windows toast notifier,
// under the same identity, the Store package's: a scheduled one shows as Message Link, with its name, icon and settings,
// and clicking it starts Message Link through the same activator with the same arguments as any other notification
// (WindowsNotifications.Payload builds both). Not registered (a development build never is) or refused by Windows means
// unavailable: every reminder is then raised by the app.
internal sealed class WindowsScheduledNotifications(WindowsNotifications notifications) : IScheduledNotifications
{
    private readonly Lock gate = new();
    private ToastNotifier? notifier;
    private bool looked;

    public bool IsAvailable => Notifier() is not null;

    public IReadOnlyList<ScheduledNotification> Pending()
    {
        if (Notifier() is not { } toasts) return [];
        return [.. toasts.GetScheduledToastNotifications().Where(toast => !string.IsNullOrEmpty(toast.Tag))
            .Select(toast => new ScheduledNotification(toast.Tag, toast.DeliveryTime))];
    }

    public void Add(NotificationContent content, DateTimeOffset at)
    {
        var toasts = Notifier() ?? throw new InvalidOperationException("Windows cannot hold notifications for this app.");
        var xml = new Windows.Data.Xml.Dom.XmlDocument();
        xml.LoadXml(notifications.Payload(content));
        // Kept in Notification Center for a day once shown, as every notification here is.
        toasts.AddToSchedule(new ScheduledToastNotification(xml, at)
        {
            Tag = content.Record.Id, Group = content.Record.GroupId ?? "messages",
            ExpirationTime = at.AddDays(1), SuppressPopup = content.Silent,
        });
    }

    public bool Remove(string id)
    {
        if (Notifier() is not { } toasts) return false;
        var removed = false;
        foreach (var toast in toasts.GetScheduledToastNotifications().Where(toast => toast.Tag == id).ToArray())
        {
            toasts.RemoveFromSchedule(toast);
            removed = true;
        }
        return removed;
    }

    private ToastNotifier? Notifier()
    {
        lock (gate)
        {
            if (notifier is not null || looked) return notifier;
            // Asked again later while not registered yet; only the package ever is.
            if (!notifications.IsReady) return null;
            looked = true;
            try { notifier = ToastNotificationManager.CreateToastNotifier(); }
            catch (Exception failure) { AppLog.Write($"reminder schedule unavailable reason=notifier error={failure.GetType().Name}"); return null; }
            AppLog.Write("reminder schedule ready packaged=yes");
            return notifier;
        }
    }
}
