namespace MessageLink.App.Services;

// A small file of the person's own choices (AppPreferences, NotificationOptionsStore), some of them about privacy: one that
// is there but can't be read must never pass for choices never made, and must never be replaced without a copy.
internal static class SettingsFile
{
    /// <summary>The file's text, or null when nothing was ever saved. Anything else that keeps it from being read is thrown.</summary>
    /// <remarks>
    /// Read, not looked for: File.Exists is false for a file whose existence cannot be determined (the folder denied, a filesystem error) as much as
    /// for one that is not there, and that would load the defaults, the least private choices, for a file that is there. Only an absence the read
    /// itself confirms is "no file". A transient lock (a backup or a scanner reading the file as Message Link starts) is not damage, and neither is a
    /// file that is momentarily denied while another program replaces it (UnauthorizedAccessException): a second of trying costs only a launch that
    /// would otherwise treat a healthy file as lost.
    /// </remarks>
    internal static string? Read(string path, Func<string, string> readText)
    {
        for (var attempt = 1; ; attempt++)
        {
            // A missing file or folder is an answer, not a lock: waiting a second for it would only slow every first run.
            try { return readText(path); }
            catch (FileNotFoundException) { return null; }
            // The data folder itself is not there (a first run): nothing was ever chosen. Any other path failure is not that.
            catch (DirectoryNotFoundException) when (!Directory.Exists(Path.GetDirectoryName(path))) { return null; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && e is not DirectoryNotFoundException && attempt < 10) { Thread.Sleep(100); }
        }
    }

    /// <summary>Whether a copy <see cref="KeepUnreadableCopy"/> made is still there; true as well when that can't be told.</summary>
    internal static bool HasUnreadableCopy(string path)
    {
        try { return Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".unreadable*").Any(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>The damaged file kept beside the original, with ".unreadable" after its name, before anything replaces it; false when it couldn't be.</summary>
    /// <param name="what">What the file holds, for the log.</param>
    internal static bool KeepUnreadableCopy(string path, string what)
    {
        try
        {
            var copy = path + ".unreadable";
            if (File.Exists(copy)) copy += "." + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            // Copied rather than looked for, as Read reads: a file whose existence cannot be told is not one that may be replaced unkept.
            try { File.Copy(path, copy, true); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return true; }
            AppLog.Write($"{what} unreadable copy kept");
            return true;
        }
        catch (Exception e)
        {
            AppLog.Write($"{what} save failed error={e.GetType().Name}");
            return false;
        }
    }
}
