using System.Runtime.CompilerServices;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;

// What a server's start tidies of old Google browser profiles, the one call the Windows and Linux servers share. Google
// Messages' half here, over invented accounts in a scratch data folder; Voice's saved sessions are VoiceServerChecks'
// and VoiceSignOutChecks'. The profiles are empty folders in the harness's own data folder.
internal static class GoogleProfileSweepChecks
{
    private const string Service = GoogleSignInProfile.MessagesService;

    public static async Task RunAsync()
    {
        await ShapeAsync();
        await EveryAccountAsync();
        await UnreadableAsync();
        await UnpairedAsync();
        Linked();
        await AtStartAsync();
    }

    // Only what is shaped as a profile goes, and the log has counts only.
    private static async Task ShapeAsync()
    {
        var service = GoogleSignInProfile.VoiceService;
        var before = Profiles(service);
        var keep = GoogleSignInProfile.CreateAttempt(service);
        var stale = new[] { GoogleSignInProfile.CreateAttempt(service), GoogleSignInProfile.CreateAttempt(service) };
        var stray = Path.Combine(AppPaths.Combine(service, "WebViewProfiles"), "not-a-profile.txt");
        File.WriteAllText(stray, "synthetic");
        try
        {
            var lines = new List<string>();
            GoogleProfileSweep.Sweep(service, new HashSet<string> { keep.Id }, lines.Add);
            Check(GoogleSignInProfile.TryOpen(keep.Id, out _, service) && stale.All(profile => !GoogleSignInProfile.TryOpen(profile.Id, out _, service)) && File.Exists(stray));
            Check(lines.SequenceEqual([$"server google profiles service={service} kept=1 removed={2 + before.Count} left=0 other=1"]), string.Join(" | ", lines));
        }
        finally
        {
            await keep.DeleteAsync();
            File.Delete(stray);
        }
        Console.WriteLine("PASS A server's start deletes every Google profile nothing names, leaves anything not shaped as a profile, and logs counts only");
    }

    // The first account's profile, each added account's and that of a folder the registry may not know stay; one a
    // stopped sign-in left goes.
    private static async Task EveryAccountAsync()
    {
        await using var set = new Accounts();
        var (first, second, third, unknown, orphan) = (set.Profile(), set.Profile(), set.Profile(), set.Profile(), set.Profile());
        set.SignIn(set.Root, first);
        set.SignIn(set.Slot(), second);
        set.SignIn(set.Slot(), third);
        set.SignIn(set.Slot("kept-by-another-version"), unknown);
        // An added account of another service, and what else is beside the accounts' folders, say nothing.
        Write(Path.Combine(set.Slot(), "Messenger", "session.protected"), "synthetic");
        Write(Path.Combine(set.Root, "ProviderAccounts", "registry.protected"), "synthetic");
        var lines = set.Sweep();
        Check(new[] { first, second, third, unknown }.All(Alive) && !Alive(orphan), "the sweep took a signed-in account's profile, or kept one nothing names: " + string.Join(" | ", lines));
        Check(lines.SequenceEqual([$"server google profiles service={Service} kept=4 removed={1 + set.Before} left=0 other=0"]), string.Join(" | ", lines));
        // With no added account ever made, the first one's is the only one there is.
        await using var alone = new Accounts();
        var (only, other) = (alone.Profile(), alone.Profile());
        alone.SignIn(alone.Root, only);
        alone.Sweep();
        Check(Alive(only) && !Alive(other) && !Directory.Exists(Path.Combine(alone.Root, "ProviderAccounts")), "the only account's profile went, or the other stayed");
        Console.WriteLine("PASS A server's start keeps the Google Messages profile of the first account, every added one and a folder it doesn't know, and deletes one a stopped sign-in left");
    }

    // What can't be read, of any account, deletes nothing at all.
    private static async Task UnreadableAsync()
    {
        foreach (var added in new[] { false, true })
        {
            await using var set = new Accounts();
            var (first, second, orphan) = (set.Profile(), set.Profile(), set.Profile());
            var slot = set.Slot();
            set.SignIn(set.Root, first);
            set.SignIn(slot, second);
            var root = added ? slot : set.Root;
            var pointer = Accounts.Pointer(root);
            var pairing = GoogleSessionProfile.SessionFileIn(root);
            void Nothing(string reason, List<string> lines) => Check(Alive(first) && Alive(second) && Alive(orphan) && lines.SequenceEqual([$"browser sweep skipped reason={reason} service={Service}"]),
                $"added={added} {reason}: {string.Join(" | ", lines)}");

            // A pointer that is there but can't be read: held open by another program without sharing.
            using (new FileStream(pointer, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) Nothing("pointer_unreadable", set.Sweep());
            // Off Windows, the fault as it is reported: a pointer its owner may not read (which root reads anyway).
            if (!OperatingSystem.IsWindows() && Environment.UserName != "root")
            {
                File.SetUnixFileMode(pointer, UnixFileMode.None);
                try { Nothing("pointer_unreadable", set.Sweep()); }
                finally { File.SetUnixFileMode(pointer, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            }
            // One that holds no id can't say which profile it meant.
            var named = File.ReadAllText(pointer);
            foreach (var text in new[] { "", "not an id", named + named })
            {
                File.WriteAllText(pointer, text);
                Nothing("pointer_unreadable", set.Sweep());
            }
            File.WriteAllText(pointer, named + "\n");
            // A pairing whose presence can't be told: something else stands where its folder is.
            var folder = Path.GetDirectoryName(pairing)!;
            Directory.Move(folder, folder + "-aside");
            File.WriteAllText(folder, "synthetic");
            Nothing("session_unreadable", set.Sweep());
            File.Delete(folder);
            Directory.Move(folder + "-aside", folder);
            // Added accounts that can't be listed.
            var slots = Path.Combine(set.Root, "ProviderAccounts");
            Directory.Move(slots, slots + "-aside");
            File.WriteAllText(slots, "synthetic");
            Nothing("accounts_unreadable", set.Sweep());
            File.Delete(slots);
            Directory.Move(slots + "-aside", slots);
            // All of it read again, only the one nothing names goes.
            set.Sweep();
            Check(Alive(first) && Alive(second) && !Alive(orphan), "with everything read, the wrong profiles went");
        }
        Console.WriteLine("PASS A server's start deletes no Google Messages profile while any account's pointer, pairing or folder can't be read");
    }

    // A profile only renews its own account's pairing: with that gone (a removal the server's stop cut off) it goes,
    // and the other accounts' stay.
    private static async Task UnpairedAsync()
    {
        foreach (var added in new[] { false, true })
        {
            await using var set = new Accounts();
            var (gone, kept) = (set.Profile(), set.Profile());
            var slot = set.Slot();
            set.SignIn(added ? slot : set.Root, gone, paired: false);
            set.SignIn(added ? set.Root : slot, kept);
            var lines = set.Sweep();
            Check(!Alive(gone) && Alive(kept), $"added={added}: {string.Join(" | ", lines)}");
        }
        // Paired with a code, an account has no profile, and the others' stay.
        await using var code = new Accounts();
        var other = code.Profile();
        code.SignIn(code.Slot(), other);
        Write(GoogleSessionProfile.SessionFileIn(code.Root), "synthetic");
        code.Sweep();
        Check(Alive(other), "an account with no profile cost another its own");
        Console.WriteLine("PASS A server's start deletes the profile of an account whose pairing is gone, and only that one");
    }

    // Profiles reached through a link, at either folder above them, are another data folder's.
    private static void Linked()
    {
        const string service = GoogleSignInProfile.VoiceService;
        var at = AppPaths.Combine(service);
        var outside = Temporary();
        var profile = Directory.CreateDirectory(Path.Combine(outside, "WebViewProfiles", Guid.NewGuid().ToString("N"))).FullName;
        // The harness's own folder steps aside for the check.
        var aside = Directory.Exists(at) ? at + "-aside" : null;
        if (aside is not null) Directory.Move(at, aside);
        try
        {
            void Untouched(string link, string target)
            {
                if (OperatingSystem.IsWindows()) Check(ServerHostChecks.MakeJunction(link, target), "mklink /J failed");
                else Directory.CreateSymbolicLink(link, target);
                try
                {
                    Check(GoogleSignInProfile.Names(service).Count == 1, "the link doesn't lead to the profile");
                    var lines = new List<string>();
                    GoogleProfileSweep.Sweep(service, new HashSet<string>(), lines.Add);
                    Check(Directory.Exists(profile) && lines.SequenceEqual([$"browser sweep skipped reason=linked service={service}"]), string.Join(" | ", lines));
                }
                finally { Directory.Delete(link, false); }
            }
            Untouched(at, outside);
            Directory.CreateDirectory(at);
            Untouched(Path.Combine(at, "WebViewProfiles"), Path.Combine(outside, "WebViewProfiles"));
            // The same folder, not linked: its profile goes.
            Directory.Move(Path.Combine(outside, "WebViewProfiles"), Path.Combine(at, "WebViewProfiles"));
            GoogleProfileSweep.Sweep(service, new HashSet<string>(), _ => { });
            Check(GoogleSignInProfile.Names(service).Count == 0, "a profile nothing names was kept");
        }
        finally
        {
            if (Directory.Exists(at)) Directory.Delete(at, true);
            if (aside is not null) Directory.Move(aside, at);
            Directory.Delete(outside, true);
        }
        Console.WriteLine("PASS A server's start leaves the Google profiles alone when their folder, or the one it is in, is a link");
    }

    // The whole call, as the Windows server makes it: over the data folder the process runs with, for both services.
    private static async Task AtStartAsync()
    {
        var pointer = Accounts.Pointer(AppPaths.DataRoot);
        var pairing = GoogleSessionProfile.SessionPath;
        Check(!File.Exists(pointer) && !File.Exists(pairing), "another suite left a sign-in");
        GoogleSignInProfile[] orphans = [GoogleSignInProfile.CreateAttempt(Service), GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.VoiceService)];
        var kept = GoogleSignInProfile.CreateAttempt(Service);
        // However long ago it was used: on a PC the profiles are inside the data folder that would name them.
        foreach (var profile in orphans.Append(kept)) Directory.SetLastWriteTimeUtc(profile.Path, DateTime.UtcNow.AddYears(-1));
        try
        {
            Write(pairing, "synthetic");
            Write(pointer, kept.Id);
            var lines = new List<string>();
            await GoogleProfileSweep.AtStartAsync(new VoiceAccountsRig.VoiceProtector(), lines.Add);
            Check(orphans.All(profile => !Directory.Exists(profile.Path)), "a profile nothing names was kept: " + string.Join(" | ", lines));
            Check(Directory.Exists(kept.Path) && File.ReadAllText(pointer) == kept.Id && File.Exists(pairing), "the signed-in account lost its profile: " + string.Join(" | ", lines));
        }
        finally
        {
            File.Delete(pointer);
            File.Delete(pairing);
            foreach (var profile in orphans.Append(kept)) await profile.DeleteAsync();
        }
        Console.WriteLine("PASS A server's start tidies Google Messages' profiles and Google Voice's in the one call");
    }

    private static bool Alive(GoogleSignInProfile profile) => Directory.Exists(profile.Path);

    private static HashSet<string> Profiles(string service)
    {
        var root = AppPaths.Combine(service, "WebViewProfiles");
        return Directory.Exists(root) ? [.. Directory.EnumerateDirectories(root).Select(folder => Path.GetFileName(folder))] : [];
    }

    // A data folder with invented accounts in it, and the profiles they name.
    private sealed class Accounts : IAsyncDisposable
    {
        private readonly List<GoogleSignInProfile> profiles = [];
        public string Root { get; } = Temporary();
        /// <summary>How many profiles were there already, which nothing here names.</summary>
        public int Before { get; } = Profiles(Service).Count;

        public GoogleSignInProfile Profile()
        {
            var profile = GoogleSignInProfile.CreateAttempt(Service);
            profiles.Add(profile);
            return profile;
        }

        public string Slot(string? name = null) => Path.Combine(Root, "ProviderAccounts", name ?? Guid.NewGuid().ToString("N"));

        public static string Pointer(string root) => new GoogleAccountBrowserProfile(root).PointerPath;

        public void SignIn(string root, GoogleSignInProfile profile, bool paired = true)
        {
            Write(Pointer(root), profile.Id);
            if (paired) Write(GoogleSessionProfile.SessionFileIn(root), "synthetic");
        }

        public List<string> Sweep()
        {
            var lines = new List<string>();
            GoogleProfileSweep.SweepMessages(Root, lines.Add);
            return lines;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var profile in profiles) await profile.DeleteAsync();
            Directory.Delete(Root, true);
        }
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static string Temporary()
    {
        var root = Path.Combine(Path.GetTempPath(), "messagelink-profile-sweep-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at GoogleProfileSweepChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
