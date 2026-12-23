using System.Runtime.InteropServices;

namespace MessageLink.Storage;

/// <summary>The free space where a folder is, a volume mounted below a drive's root included.</summary>
public static class DiskSpace
{
    /// <summary>Bytes this process may still write there, or null when it can't be told.</summary>
    public static long? Free(string folder)
    {
        if (OperatingSystem.IsWindows()) return GetDiskFreeSpaceExW(folder, out var bytes, out _, out _) ? bytes : null;
        try { return new DriveInfo(folder).AvailableFreeSpace; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetDiskFreeSpaceExW(string path, out long available, out long total, out long free);
}
