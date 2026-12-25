using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

// Whether Windows takes what a reminder is scheduled with. Objects in memory only: nothing is scheduled or shown.
internal static class ScheduledToastCheck
{
    public static void Run()
    {
        var id = NotificationIdentity.Hash("synthetic reminder");
        var at = DateTimeOffset.UtcNow.AddHours(1);
        var record = new NotificationRecord(id, "fixture", "fixture-chat", "", at, false, false, GroupId: NotificationIdentity.Hash("synthetic group"), ScheduledFor: at);
        var payload = $"<toast launch=\"action=open;id={id}\"><visual><binding template=\"ToastGeneric\"><text>Synthetic</text></binding></visual></toast>";
        // Its tag and group are Windows' own to refuse, which it does as they are set.
        var toast = WindowsScheduledNotifications.Toast(payload, new(record, "Synthetic", "Snoozed reminder", "Messenger", Silent: true), at);
        if (toast.Tag.Length == 0 || toast.Group.Length == 0 || toast.Tag == toast.Group || !toast.SuppressPopup) throw new Exception("Windows did not keep the reminder's tag and group");
        if (WindowsScheduledNotifications.IdOf(toast.Content) != id) throw new Exception("The reminder's id was not read back");
        // One an older version scheduled carries another tag and the same arguments.
        if (WindowsScheduledNotifications.IdOf(new ScheduledToastNotification(toast.Content, at) { Tag = id[..60] }.Content) != id) throw new Exception("An older reminder was not recognized");
        var other = new XmlDocument();
        other.LoadXml("<toast launch=\"action=trayhint\"><visual/></toast>");
        if (WindowsScheduledNotifications.IdOf(other) is not null) throw new Exception("Another notification was taken for a reminder");
        Console.WriteLine("PASS Windows takes a scheduled reminder's tag and group, and its id is read back from its own arguments");
    }
}
