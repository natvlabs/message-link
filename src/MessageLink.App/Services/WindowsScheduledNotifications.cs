using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace MessageLink.App.Services;

// Reminders Windows holds and shows at their moment, while Message Link is closed as much as while it runs (ReminderSchedule
// decides which). Windows drops one it could not show within five minutes, the PC being off or asleep, and tells nobody. The
// Windows App SDK's notification manager has no schedule, so this is the older Windows toast notifier, under the same identity, the
// Store package's: a scheduled one shows as Message Link, with its name, icon and settings, and clicking it starts Message Link
// through the same activator with the same arguments as any other notification (WindowsNotifications.Payload builds both). Not
// registered (a development build never is) or refused by Windows means unavailable: every reminder is then raised by the app. Each is
// recognized by the record id in its own arguments, never by its tag, which an older version may have made another way.
internal sealed class WindowsScheduledNotifications(Func<NotificationContent, string> payload, Func<bool> ready, Action<string> log) : IScheduledNotifications
{
    private readonly Lock gate = new();
    private ToastNotifier? notifier;
    private bool looked;

    public bool IsAvailable => Notifier() is not null;

    public IReadOnlyList<ScheduledNotification> Pending()
    {
        if (Notifier() is not { } toasts) return [];
        return [.. from toast in toasts.GetScheduledToastNotifications()
                   let id = IdOf(toast.Content)
                   where id is not null
                   select new ScheduledNotification(id, toast.DeliveryTime)];
    }

    public void Add(NotificationContent content, DateTimeOffset at)
    {
        var toasts = Notifier() ?? throw new InvalidOperationException("Windows cannot hold notifications for this app.");
        toasts.AddToSchedule(Toast(payload(content), content, at));
    }

    // Windows refuses a scheduled one whose tag or group is over 63 characters (Windows 11 build 26300, December 2026), and an id has 64.
    internal static ScheduledToastNotification Toast(string payload, NotificationContent content, DateTimeOffset at)
    {
        var xml = new XmlDocument();
        xml.LoadXml(payload);
        // Kept in Notification Center for a day once shown, as every notification here is.
        return new(xml, at)
        {
            Tag = NotificationIdentity.ToastTag(content.Record.Id), Group = NotificationIdentity.ToastGroup(content.Record.GroupId),
            ExpirationTime = at.AddDays(1), SuppressPopup = content.Silent,
        };
    }

    internal static string? IdOf(XmlDocument toast) => NotificationActivationArguments.ShownId(toast.GetXml());

    public bool Remove(string id)
    {
        if (Notifier() is not { } toasts) return false;
        var removed = false;
        foreach (var toast in toasts.GetScheduledToastNotifications().Where(toast => IdOf(toast.Content) == id).ToArray())
        {
            toasts.RemoveFromSchedule(toast);
            removed = true;
        }
        return removed;
    }

    public bool IsListed(string id) => Notifier() is not null && ToastNotificationManager.History.GetHistory().Any(toast => IdOf(toast.Content) == id);

    private ToastNotifier? Notifier()
    {
        lock (gate)
        {
            if (notifier is not null || looked) return notifier;
            // Asked again later while not registered yet; only the package ever is.
            if (!ready()) return null;
            looked = true;
            try { notifier = ToastNotificationManager.CreateToastNotifier(); }
            catch (Exception failure) { log($"reminder schedule unavailable reason=notifier error={failure.GetType().Name}"); return null; }
            log("reminder schedule ready packaged=yes");
            return notifier;
        }
    }
}
