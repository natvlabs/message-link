using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.Core.Services;

namespace MessageLink.App;

/// <summary>
/// At a server's start, before anything opens a profile: the kept Google browser profiles nothing names any more are
/// deleted. They are left by a sign-in the server stopped in the middle of, or by one replaced or removed while its
/// folder was held. Only what is positively known to be unreferenced goes; a list of what is named that can't be read
/// deletes nothing. A profile last used before <c>since</c>, when the data folder first met the place the profiles are
/// in, stays too: another data folder's sign-in is not known here, only not named here. The Linux and Windows servers
/// both make the one call here (<see cref="AtStartAsync"/>). Counts only.
/// </summary>
internal static class GoogleProfileSweep
{
    /// <summary>
    /// Both services' profiles swept, and those that stay cleared of typed text (<see cref="Clear"/>; a WebView2
    /// profile, on a PC, has none of it where that looks). A service whose sweep fails is left for the next start.
    /// </summary>
    internal static async Task AtStartAsync(IStateProtector protector, Action<string> log, DateTime since = default)
    {
        foreach (var service in new[] { GoogleSignInProfile.MessagesService, GoogleSignInProfile.VoiceService })
            try
            {
                if (service == GoogleSignInProfile.MessagesService) SweepMessages(AppPaths.DataRoot, log, since);
                else await SweepVoiceAsync(protector, log, since).ConfigureAwait(false);
                Clear(service, log);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { log($"browser sweep failed reason={failure.GetType().Name} service={service}"); }
    }

    /// <summary>
    /// Google Messages' profiles: each account of <paramref name="dataRoot"/>, the first and every added one, keeps the
    /// one its pointer names while its pairing is saved (a removal deletes the pairing first, and the profile then
    /// renews nothing). An account's pointer or pairing that is there but can't be read, or a list of accounts that
    /// can't, is not "nothing kept": every profile stays, and the log says which it was.
    /// </summary>
    internal static void SweepMessages(string dataRoot, Action<string> log, DateTime since = default)
    {
        var service = GoogleSignInProfile.MessagesService;
        void Skipped(string reason) => log($"browser sweep skipped reason={reason} service={service}");
        var slots = Path.Combine(dataRoot, "ProviderAccounts");
        string[] roots = [dataRoot];
        // Every folder there, whether or not the registry names it: what it does not know may still be in use.
        try { if (Presence(slots) is not { } added) { Skipped("accounts_unreadable"); return; } else if (added) roots = [dataRoot, .. Directory.GetDirectories(slots)]; }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { Skipped("accounts_unreadable"); return; }
        var named = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            if (Presence(GoogleSessionProfile.SessionFileIn(root)) is not { } paired) { Skipped("session_unreadable"); return; }
            if (!ReadPointer(new GoogleAccountBrowserProfile(root).PointerPath, out var id)) { Skipped("pointer_unreadable"); return; }
            if (paired && id is not null) named.Add(id);
        }
        Sweep(service, named, log, since);
    }

    /// <summary>
    /// Google Voice's profiles: those no saved Voice session names go. Sessions that can't all be read keep every
    /// profile (<see cref="GoogleVoiceAccounts.SavedProfileIdsAsync"/>), and a number removed while its session
    /// couldn't be read leaves its profile for the next start that can.
    /// </summary>
    internal static async Task SweepVoiceAsync(IStateProtector protector, Action<string> log, DateTime since = default)
    {
        if (await GoogleVoiceAccounts.SavedProfileIdsAsync(protector).ConfigureAwait(false) is { } named) Sweep(GoogleSignInProfile.VoiceService, named, log, since);
        else log($"browser sweep skipped reason=sessions_unreadable service={GoogleSignInProfile.VoiceService}");
    }

    internal static void Sweep(string service, IReadOnlySet<string> keep, Action<string> log, DateTime since = default)
    {
        if (GoogleSignInProfile.RootIsLink(service)) { log($"browser sweep skipped reason=linked service={service}"); return; }
        int kept = 0, removed = 0, left = 0, other = 0;
        foreach (var name in GoogleSignInProfile.Names(service))
        {
            if (keep.Contains(name)) { kept++; continue; }
            // Only what is shaped as a profile is ever deleted (TryOpen's rules: an opaque id, a real folder, never a
            // link).
            if (!GoogleSignInProfile.TryOpen(name, out var profile, service)) { other++; continue; }
            if (Directory.GetLastWriteTimeUtc(profile!.Path) < since) { kept++; continue; }
            // One try: one held open (a browser not yet let go) waits for the next start rather than holding this one
            // up.
            GoogleSignInProfile.DeleteAsync(name, service, attempts: 1).GetAwaiter().GetResult();
            if (GoogleSignInProfile.TryOpen(name, out _, service)) left++;
            else removed++;
        }
        if (kept + removed + left + other > 0) log($"server google profiles service={service} kept={kept} removed={removed} left={left} other={other}");
    }

    /// <summary>
    /// Takes the typed text out of every profile there is (<see cref="GoogleSignInProfile.ReadyToKeep()"/>), for those
    /// kept before keeping one did. At the server's start, before any browser runs on them. One it can't be taken out of
    /// stays, since it is still the account's sign-in, and is tried again at the next start.
    /// </summary>
    internal static void Clear(string service, Action<string> log)
    {
        if (GoogleSignInProfile.RootIsLink(service)) return;
        var left = GoogleSignInProfile.Names(service).Count(name => !GoogleSignInProfile.ReadyToKeep(name, service));
        if (left > 0) log($"server google profiles service={service} not_scrubbed={left}");
    }

    // Whether the file is there: true, false, or null when that cannot be told. File.Exists says false for a file it is
    // not allowed to see, which is not the same as absent, so the folder is listed instead, and a folder that cannot be
    // listed (or whose own presence cannot be told) is unknown.
    internal static bool? Presence(string path)
    {
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
            if (!Directory.Exists(folder))
            {
                var parent = Path.GetDirectoryName(folder);
                if (parent is null) return null;
                var name = Path.GetFileName(folder);
                // The parent lists without it: really absent. The parent lists it, yet it did not show as a folder:
                // something stands in the way.
                return Directory.EnumerateFileSystemEntries(parent).Any(entry => Named(entry, name)) ? null : false;
            }
            var file = Path.GetFileName(path);
            return Directory.EnumerateFileSystemEntries(folder).Any(entry => Named(entry, file));
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    // The pointer's id: true with null when there is no pointer, true with the id when it holds one, false when it
    // exists and cannot be read or does not hold an id (the profile it meant cannot be told from the others).
    internal static bool ReadPointer(string path, out string? id)
    {
        id = null;
        switch (Presence(path))
        {
            case null: return false;
            case false: return true;
        }
        try
        {
            var text = File.ReadAllText(path).Trim();
            if (!Guid.TryParseExact(text, "N", out var parsed) || parsed.ToString("N") != text) return false;
            id = text;
            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    // As the file system compares names.
    private static bool Named(string entry, string name) =>
        string.Equals(Path.GetFileName(entry), name, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
