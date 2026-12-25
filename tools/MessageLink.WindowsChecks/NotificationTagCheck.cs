using MessageLink.Presentation.Services;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

// The tags and groups notifications are shown with, set on one that is never shown. Windows takes a 64-character one
// and then fails to give it back, so a notification shown with it can't be found again.
internal static class NotificationTagCheck
{
    public static void Run()
    {
        var id = NotificationIdentity.Hash("fixture");
        var content = new XmlDocument();
        content.LoadXml("<toast/>");
        // The one-time tray note's own pair (MainWindow.FirstRun) is the last.
        foreach (var (tag, group) in new[] { (NotificationIdentity.ToastTag(id), NotificationIdentity.ToastGroup(id)),
            (NotificationIdentity.ToastTag(id), NotificationIdentity.ToastGroup(null)), ("tray-hint", "app") })
        {
            string? keptTag, keptGroup;
            try { var toast = new ToastNotification(content) { Tag = tag, Group = group }; (keptTag, keptGroup) = (toast.Tag, toast.Group); }
            catch (Exception failure) { throw new Exception($"Windows refused a tag of {tag.Length} characters with a group of {group.Length}: 0x{failure.HResult:X8}"); }
            if (keptTag != tag || keptGroup != group) throw new Exception($"Windows changed a tag of {tag.Length} characters or a group of {group.Length}");
        }
        Console.WriteLine("PASS Windows keeps the tag and group of every notification that is shown");
    }
}
