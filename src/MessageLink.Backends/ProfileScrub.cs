namespace MessageLink.App;

/// <summary>
/// What a browser keeps of a page it has shown that a kept profile does not need. A real Chrome, measured by the smoke
/// run (<c>--chromium-signin-smoke</c>), keeps the text typed into a form field in its saved session
/// (<c>Default/Sessions</c>, for restoring the tab) even with autofill and password saving off in <c>Preferences</c>;
/// its history, autofill, saved-login, top-sites and address-prediction stores could hold an address or a typed value
/// too. A profile is kept only without them (<see cref="GoogleSignInProfile.ReadyToKeep()"/>). The cookie store,
/// <c>Local State</c> and <c>Preferences</c> (all a renewal loads) stay, so the sign-in does too. A profile of WebView2,
/// on a PC, has another layout and none of these at these places.
/// </summary>
internal static class ProfileScrub
{
    private static readonly string[] FilePrefixes =
        ["History", "Web Data", "Login Data", "Top Sites", "Visited Links", "Shortcuts", "Network Action Predictor", "Favicons", "Last Session", "Last Tabs", "Current Session", "Current Tabs", "Affiliation Database"];

    private const string Folder = "Default", Sessions = "Sessions";

    private static bool Stored(string name) => FilePrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal));

    /// <summary>Whether <paramref name="name"/>, a file or folder in the profile's folder named
    /// <paramref name="folder"/>, is one of these stores: a copy of a profile leaves them out.</summary>
    public static bool Removes(string folder, string name) => folder == Folder && (name == Sessions || Stored(name));

    /// <summary>
    /// With the browser closed: removes every store on its own (one that cannot be deleted does not stop the others),
    /// then looks again and says whether none is left. False means the profile may still hold typed form state, or that
    /// it could not be looked at to tell: the caller does not keep it. A folder that is a link is another's, so nothing
    /// is deleted through it and the profile is not kept.
    /// </summary>
    public static bool Run(string profileFolder)
    {
        var folder = Path.Combine(profileFolder, Folder);
        var sessions = Path.Combine(folder, Sessions);
        try
        {
            foreach (var holder in new[] { profileFolder, folder })
            {
                if (Look(holder) is not { } found) return true;
                if (!OwnFolder(found)) return false;
            }
            if (Look(sessions) is { } there && OwnFolder(there)) Attempt(() => Directory.Delete(sessions, true));
            foreach (var file in StoredIn(folder)) Attempt(() => File.Delete(file));
            return Look(sessions) is null && StoredIn(folder).Length == 0;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { return false; }
    }

    // What is at the path itself (a link is not followed), or null when nothing is. Throws when that can't be told, where
    // Directory.Exists would say there is nothing.
    private static FileAttributes? Look(string path)
    {
        try { return File.GetAttributes(path); }
        catch (Exception absent) when (absent is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static bool OwnFolder(FileAttributes found) => (found & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory;

    private static string[] StoredIn(string folder) => [.. Directory.EnumerateFiles(folder).Where(file => Stored(Path.GetFileName(file)))];

    private static void Attempt(Action delete)
    {
        try { delete(); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
    }
}
