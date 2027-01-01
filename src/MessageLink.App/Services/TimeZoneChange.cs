namespace MessageLink.App.Services;

// .NET reads Windows' time zone once and keeps it for as long as the process runs, which in the tray is days. Without
// this, a PC that changed zone goes on working out Send later, Remind me and a pause until morning in the old one.
internal static class TimeZoneChange
{
    public const uint WM_TIMECHANGE = 0x001E;

    // Windows sends this to hidden windows too, and can for a mere clock sync, so it only drops what .NET kept: the next
    // time worked out reads the zone again. Moments already stored are absolute and don't move.
    public static void Follow(WindowMessages messages) => messages.Add(WM_TIMECHANGE, (_, _) =>
    {
        TimeZoneInfo.ClearCachedData();
        return null;
    });
}
