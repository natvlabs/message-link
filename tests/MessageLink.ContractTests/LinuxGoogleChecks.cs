using System.Text;
using System.Text.RegularExpressions;
using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using MessageLink.Server;
using MessageLink.Server.Linux;
using static RemoteSignInFakes;

// Google Messages on the Linux server around its Chrome: whether the server runs it at all, what it does with no Chrome
// to run, where a sign-in may be offered, what the start deletes of old profiles, what is scrubbed from a kept one and
// the display's key. Chrome itself is ChromeServerChecks'. Nothing is started and nothing reaches a network; every value
// is synthetic.
internal static class LinuxGoogleChecks
{
    public static async Task RunAsync()
    {
        await HostOptInAsync();
        await NoChromeAsync();
        NetworkProof();
        KeeperLines();
        await SignInQueueAsync();
        await SweepAsync();
        await SweepMessagesAsync();
        DisplayKey();
        Scrub();
    }

    private static async Task HostOptInAsync()
    {
        static string? None(string _) => null;
        // Off unless asked for in exactly this way.
        Check(LinuxServerOptions.Parse([], None) is { Google: false, ChromiumNoSandbox: false });
        Check(!LinuxServerOptions.Parse([], name => name == "MESSAGES_GOOGLE" ? "true" : null).Google && !LinuxServerOptions.Parse(["--google"], None).Google);
        var on = LinuxServerOptions.Parse([], name => name is "MESSAGES_GOOGLE" or "MESSAGES_CHROMIUM_NO_SANDBOX" ? "1" : null);
        Check(on is { Google: true, ChromiumNoSandbox: true });
        var keys = new LinuxServerKeys(Path.GetTempPath(), "state.key", "helper.key");
        var lines = new List<string>();
        Check(LinuxGoogle.Prepare(LinuxServerOptions.Parse([], None), keys, lines.Add) is null && lines.Count == 0);
        // Without the restore nothing would renew a sign-in it took, so it is refused first.
        Check(LinuxGoogle.Prepare(on, keys, lines.Add) is null && lines.SequenceEqual(["server google refused reason=no_restore"]));

        // Restarts: Google's goes through only when Google Messages runs; Messenger's and Instagram's always; Voice's
        // is refused either way. An added account's goes as its service's first's does.
        var inner = new CountingRestarts();
        foreach (var google in new[] { false, true })
        {
            var restarts = new HostedRestarts(inner, google);
            Check((await restarts.RestartAsync(ProviderScopes.Google, false, false)).Outcome == (google ? "inner" : "refused"));
            foreach (var prefix in new[] { ProviderScopes.Google, ProviderScopes.Messenger, ProviderScopes.Instagram })
                Check((await restarts.RestartAsync(new AccountNamespace(new string('e', 32)).Qualify(prefix), false, false)).Outcome
                    == (google || prefix != ProviderScopes.Google ? "inner" : "refused"), "an added account's restart on " + prefix);
            Check((await restarts.RestartAsync("nowhere:", false, false)).Outcome == "inner");
            Check((await restarts.RestartAsync(ProviderScopes.Instagram, false, false)).Outcome == "inner");
            Check((await restarts.RestartAsync(ProviderScopes.Voice("0123456789abcdef"), false, false)).Outcome == "refused");
            Check((await restarts.RestartAsync(ProviderScopes.Messenger, false, false)).Outcome == "inner");
        }

        // In the start itself: decided after the keys and before anything is composed; Google's helper allowed, and the
        // profiles moved to the keys volume, only when it was; the keeper started only by the restore, as on the
        // Windows server.
        var folder = Path.Combine(RepositoryRoot(), "src", "MessageLink.Server.Linux");
        var program = File.ReadAllText(Path.Combine(folder, "Program.cs")).ReplaceLineEndings("\n");
        var prepare = program.IndexOf("var google = LinuxGoogle.Prepare(options, keys, AppLog.Write);", StringComparison.Ordinal);
        var widened = program.IndexOf("if (google is not null)\n        {\n            google.UseProfilesFolder();\n            LinuxGoogle.SweepProfiles(AppLog.Write, google.VoiceKept(keys));\n            HelperConnection.Allowed = name => UnavailableProviders.Runs(name) || name == LinuxGoogle.Helper;", StringComparison.Ordinal);
        Check(program.IndexOf("LinuxServerKeys.Prepare(", StringComparison.Ordinal) is >= 0 and var ready && prepare > ready && widened > prepare && program.IndexOf("new LinuxServerRun(", StringComparison.Ordinal) > widened
            // Named twice: in the widened helper rule above, and in the start's helpers line only when Google runs.
            && Regex.Matches(program, "LinuxGoogle\\.Helper").Count == 2
            && program.Contains("var helpers = google is null ? new[] { UnavailableProviders.MessengerHelper, UnavailableProviders.InstagramHelper }", StringComparison.Ordinal),
            "Google's opt-in is not decided after the keys and before the composition");
        Console.WriteLine("PASS The Linux host runs Google Messages only with MESSAGES_GOOGLE=1 and its restore, decided after the keys and before anything is composed, and passes on the restarts of the services it runs and no others");
    }

    // A server asked for Google Messages with no Chrome it can run (missing, or its switch never set): the saved session
    // is connected as it is, a sign-in handed up from a client is refused, and no other browser stands in, also when a
    // saved setting still names one.
    private static async Task NoChromeAsync()
    {
        var folder = Temporary();
        var keysRoot = Temporary();
        var original = GoogleSignInClock.MadeAt;
        ComposedServer? composed = null;
        try
        {
            var (keys, _) = LinuxServerKeys.Prepare(folder, keysRoot, _ => { });
            var chromium = Path.Combine(folder, "chromium");
            File.WriteAllText(chromium, "synthetic");
            foreach (var asked in new[] { true, false })
            {
                var options = LinuxServerOptions.Parse(["--restore"], name => name switch
                {
                    "MESSAGES_GOOGLE" or "MESSAGES_CHROMIUM_HEADED" or "MESSAGES_NETWORK_ISOLATED" => "1",
                    "MESSAGES_GOOGLE_CHROME" => asked ? "1" : null,
                    "MESSAGES_CHROME" => Path.Combine(folder, "missing"),
                    "MESSAGES_CHROMIUM" => chromium,
                    _ => null,
                });
                var lines = new List<string>();
                var prepared = LinuxGoogle.Prepare(options, keys!, lines.Add, () => "/usr/bin/Xvfb", () => ["lo", "eth0"]);
                // Google's helper is beside the harness only when it was built.
                var helper = File.Exists(HelperExecutables.PathFor(LinuxGoogle.Helper));
                Check(lines.SequenceEqual([.. asked ? new[] { "server google refused reason=no_browser" } : [], helper ? "server google enabled browser=none" : "server google refused reason=no_helper"]), string.Join(" | ", lines));
                Check((prepared is not null) == helper && prepared?.Chrome is null, "a Chrome that is not there was given to the server");
            }
            Check(!Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", "MessageLink.Server.Linux"), "*.cs", SearchOption.AllDirectories)
                .Any(file => File.ReadAllText(file).Contains("bin/chromium", StringComparison.Ordinal)), "the server still names a Chromium to start");

            // Composed: the connect, restore and Instagram are the real ones, no sign-in is offered, and the hand-over is
            // refused before the account sees it.
            var google = new LinuxGoogle(Path.Combine(keysRoot, LinuxGoogle.ProfilesFolder));
            composed = LinuxServerStartup.Compose(folder, keys!, _ => { }, restore: true, google);
            var services = composed.Host.Services;
            Check(services.Backend is not UnavailableGoogleBackend && services.RemoteSignIn is null && services.VoiceAccounts is UnavailableVoiceAccounts
                && (services.InstagramAccount as LockedInstagramAccount)?.Inner is MessageLink.App.Services.Instagram.InstagramAccountLifecycle, "the host without Chrome is not composed as Google Messages, Messenger and Instagram alone");
            Check(services.Restores is { } owned && owned.Owns(RestoreOnce.Google) && owned.Owns(RestoreOnce.Messenger) && owned.Owns(RestoreOnce.Instagram) && !owned.Owns(RestoreOnce.Voice));
            var cookies = new Dictionary<string, string> { ["SID"] = "synthetic" };
            Check(await Catch(() => services.GoogleAccount!.SignInAsync(cookies, new Emoji(), CancellationToken.None, false, [new GoogleProfileCookie("LSID", "synthetic", "accounts.google.com", true, "/", true, true)])) is InvalidOperationException { Message: "sign_in_use_server" }, "the host without Chrome takes a client's hand-over");
            var inner = new PairingAccount();
            Check(await Catch(() => new ServerSignInGoogleAccount(inner).SignInAsync(cookies, new Emoji(), CancellationToken.None, asNewDevice: true)) is InvalidOperationException { Message: "sign_in_use_server" }
                && inner.SignIns.Count == 0, "a refused hand-over reached the account");
            composed.EndRestores();

            // The keeper, on a four-day-old sign-in with a profile a Chrome once kept: the saved session is not presumed
            // expired, so it is connected; once Google refuses it, the person is asked at once.
            var browser = google.KeeperBrowser;
            Check(browser is UnavailableGoogleBrowser && composed.Services.GetService(typeof(IGoogleBrowser)) is UnavailableGoogleBrowser, "the keeper renews through something else");
            await GoogleMessagesBrowserProfile.KeepAsync(new([], GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService)));
            await GoogleSignInClock.RecordAsync(DateTimeOffset.UtcNow.AddDays(-4));
            using var backend = new GoogleMessagesBackend(null!, null!, null!, null!);
            var host = new ChromeServerChecks.StartupHost();
            using var keeper = new GoogleSignInKeeper(backend, browser, null!);
            keeper.Start(host);
            object? Run(string name, params object?[] arguments) => typeof(GoogleMessagesBackend).GetMethod(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(backend, arguments);
            Check(!(bool)Run("PresumeExpired")! && !backend.SignInExpired && host.Posted.Count == 0, "a saved session was held back for a renewal nothing can make");
            Run("MarkSignInExpired", "connect", false);
            Check(backend.SignInExpired && backend.SignInHeld && host.Posted.Count == 1);
            host.Posted[0]();
            Check(backend.SignInExpired && !backend.SignInHeld, "the person was not asked for a sign-in");
            // Counted by the keeper as one the profile cannot renew, so it stops asking instead of trying for good.
            Check((await browser.RefreshAsync(GoogleSignInProfile.MessagesService, GoogleMessagesBrowserProfile.Id!, CancellationToken.None)).SignInNeeded, "a renewal that can never work does not count as a failed one");
        }
        finally
        {
            if (composed is not null) await HarnessServer.DisposeComposedAsync(composed);
            if (original is { } made) await GoogleSignInClock.RecordAsync(made); else await GoogleSignInClock.ClearAsync();
            await CleanUpAsync();
            Directory.Delete(folder, true);
            Directory.Delete(keysRoot, true);
        }
        Console.WriteLine("PASS A Linux server with no Chrome it can run says so and still runs Google Messages: an old saved session is connected as it is, a hand-over from a client is refused before the account sees it, a refusal by Google asks the person at once, and no other browser is started even when a saved setting names one");
    }

    // The sign-in is offered only on proof of an isolated network, or on the server's owner's word.
    private static void NetworkProof()
    {
        // The interfaces of a container on a bridge are lo and eth0; the host's namespace has the runtime's bridges and
        // pairs.
        Check(!HostNetwork.Looks(["lo", "eth0"]) && !HostNetwork.Looks([]) && HostNetwork.Looks(["lo", "eth0", "docker0"]) && HostNetwork.Looks(["lo", "br0", "eth0"]) && HostNetwork.Looks(["lo", "veth1a2b"])
            && HostNetwork.Looks(["br-0123abcd"]) && HostNetwork.Looks(["virbr0"]));
        static LinuxServerOptions Options(params string[] set) => LinuxServerOptions.Parse([], name => set.Contains(name) ? "1" : null);
        var lines = new List<string>();
        bool Offered(LinuxServerOptions options, params string[] interfaces) { lines.Clear(); return LinuxGoogle.NetworkAllowsSignIn(options, () => interfaces, lines.Add); }

        // Positive evidence only: the install script says the network is isolated, and the interfaces in view agree.
        Check(Offered(Options("MESSAGES_NETWORK_ISOLATED"), "lo", "eth0") && lines.Count == 0, "an isolated network with proof was refused");
        // lo and eth0 are what a bare server with one network card shows too: without the install script's word, that
        // proves nothing.
        Check(!Offered(Options(), "lo", "eth0") && lines.SequenceEqual(["server google remote_signin refused reason=network_unproven"]), "unproven: " + string.Join("|", lines));
        // The proof alone is not enough against interfaces that show the host's namespace.
        Check(!Offered(Options("MESSAGES_NETWORK_ISOLATED"), "lo", "eth0", "docker0") && lines.SequenceEqual(["server google remote_signin refused reason=host_network"]), string.Join("|", lines));
        Check(!Offered(Options(), "lo", "br0") && lines.Count == 1 && lines[0].EndsWith("reason=host_network", StringComparison.Ordinal));
        // Interfaces that cannot be read prove nothing, even with the install script's word.
        Check(!Offered(Options("MESSAGES_NETWORK_ISOLATED")) && lines.SequenceEqual(["server google remote_signin refused reason=network_unproven"]), string.Join("|", lines));
        // An explicit override by the server's owner offers it anyway, set in exactly this way.
        Check(Offered(Options("MESSAGES_REMOTE_SIGNIN_HOST_NETWORK"), "lo", "docker0") && lines.Count == 0 && Offered(Options("MESSAGES_REMOTE_SIGNIN_HOST_NETWORK")) && lines.Count == 0);
        Check(!LinuxServerOptions.Parse([], name => name == "MESSAGES_REMOTE_SIGNIN_HOST_NETWORK" ? "true" : null).RemoteSignInOnHostNetwork);
        // The install script says it, for the Google image only (it publishes with -p on the bridge).
        var script = File.ReadAllText(Path.Combine(RepositoryRoot(), "docker", "messages-server", "install-unraid.sh")).ReplaceLineEndings("\n");
        Check(Regex.IsMatch(script, @"extra_env=\([^)]*-e MESSAGES_GOOGLE=1[^)]*-e MESSAGES_NETWORK_ISOLATED=1[^)]*\)") && !Regex.IsMatch(script, @"extra_env=\(\)[^\n]*MESSAGES_NETWORK_ISOLATED") && script.Contains("-p \"$publish\"", StringComparison.Ordinal)
            && !script.Contains("--network host", StringComparison.Ordinal), "the install script does not say the network is isolated");
        Console.WriteLine("PASS The Linux sign-in is offered only where the install script says the network is isolated and the interfaces in view agree, or on the server's owner's own switch; refused, the log says which");
    }

    // The keeper's renewal lines, which the sign-in history keeps in a file inside the container, also reach the server's
    // standard output, timed as the server's own lines are, with the same words.
    private static void KeeperLines()
    {
        var mirrored = new List<string>();
        Check(GoogleMessagesLog.HistoryMirror is null, "the mirror is set outside the server");
        GoogleMessagesLog.HistoryMirror = line => { lock (mirrored) mirrored.Add(line); };
        try
        {
            const string renewed = "browser early=renewed changed=[__Secure-1PSIDTS,__Secure-3PSIDTS] sidts_lifetime_min=525599 mirror-check";
            GoogleMessagesLog.Write("browser early=starting age_min=110 mirror-check");
            GoogleMessagesLog.Write(renewed);
            GoogleMessagesLog.Write("sign_in saved minted=yes changed=[SID] mirror-check");
            // Not history: a conversation's own line stays out of the sign-in history, and so out of the mirror.
            GoogleMessagesLog.Write("history chat=abc returned=50 mirror-check");
            GoogleMessagesLog.Flush();
            string[] ours;
            lock (mirrored) ours = mirrored.Where(line => line.Contains("mirror-check", StringComparison.Ordinal)).ToArray();
            Check(ours.Length == 3 && ours.All(line => Regex.IsMatch(line, "^\\d\\d:\\d\\d:\\d\\d\\.\\d{3} (browser early=|sign_in ).*\n$")), string.Join(" | ", ours));
            Check(ours[1][13..] == renewed + "\n" && !ours.Any(line => line.Contains("history chat", StringComparison.Ordinal)), string.Join(" | ", ours));
            // The file inside the container keeps them too.
            Check(File.ReadAllLines(GoogleMessagesLog.HistoryFile).Count(line => line.EndsWith(renewed, StringComparison.Ordinal)) == 1);
        }
        finally { GoogleMessagesLog.HistoryMirror = null; }
        // Only the Linux server sets it, and before its first line, beside the server log's own mirror; the window does
        // not.
        var program = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "MessageLink.Server.Linux", "Program.cs")).ReplaceLineEndings("\n");
        Check(InOrder(program, "AppLog.Mirror = Console.Out.Write;", "GoogleMessagesLog.HistoryMirror = Console.Out.Write;", "LinuxServerKeys.Prepare("));
        Check(!new[] { "MessageLink.App", "MessageLink.Client" }.SelectMany(project => Directory.EnumerateFiles(Path.Combine(RepositoryRoot(), "src", project), "*.cs", SearchOption.AllDirectories))
            .Any(file => File.ReadAllText(file).Contains("GoogleMessagesLog.HistoryMirror", StringComparison.Ordinal)), "the window sets the mirror");
        Console.WriteLine("PASS The keeper's renewal and the other sign-in history lines are mirrored to the server's standard output with their time and the same words, only on the Linux server");
    }

    // The keeper's decisions are a single thread's: the queue runs work in order, and an await inside it comes back to
    // it.
    private static async Task SignInQueueAsync()
    {
        var lines = new List<string>();
        using var queue = new SerialQueue("sign-in check", lines.Add);
        var order = new List<int>();
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Check(queue.TryEnqueue(() => order.Add(1)) && queue.TryEnqueue(() => throw new InvalidOperationException("synthetic")));
        Check(queue.TryEnqueue(async () =>
        {
            order.Add(2);
            await Task.Delay(20);
            done.TrySetResult(queue.OnThread);
        }));
        Check(await Within(done.Task) && order.SequenceEqual([1, 2]) && !queue.OnThread, "an await left the queue's thread");
        Check(lines.SequenceEqual(["server sign-in queue failed type=InvalidOperationException"]), string.Join(" | ", lines));
        queue.Dispose();
        Check(!queue.TryEnqueue(() => { }), "a closed queue took work");
        // The Google helper follows the server's death on Linux, as Messenger's does.
        var watch = File.ReadAllText(Path.Combine(RepositoryRoot(), "helpers", "GoogleMessages", "helper", "parentwatch_linux.go"));
        Check(watch.StartsWith("//go:build linux", StringComparison.Ordinal) && watch.Contains("PR_SET_PDEATHSIG", StringComparison.Ordinal) && watch.Contains("MESSAGES_HELPER_PARENT_PID", StringComparison.Ordinal));
        Console.WriteLine("PASS The Linux sign-in keeper's queue runs work in order on one thread, brings awaits back to it, survives a failing item with its type logged, refuses work once closed; and the Google helper ends with the server");
    }

    // At start, every profile nothing names is deleted, and only what is shaped as a profile; counts only.
    private static async Task SweepAsync()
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
            GoogleProfileSweep.Sweep(service, keep.Id, lines.Add);
            Check(GoogleSignInProfile.TryOpen(keep.Id, out _, service) && stale.All(profile => !GoogleSignInProfile.TryOpen(profile.Id, out _, service)) && File.Exists(stray));
            Check(lines.SequenceEqual([$"server google profiles service={service} kept=1 removed={2 + before.Count} left=0 other=1"]), string.Join(" | ", lines));
        }
        finally
        {
            await keep.DeleteAsync();
            File.Delete(stray);
        }
        Console.WriteLine("PASS At start the Linux host deletes every Google profile nothing names, leaves anything not shaped as a profile, and logs counts only");
    }

    // Google Messages' sweep deletes only what it positively knows nothing names: a pointer (or pairing) it cannot read
    // deletes nothing.
    private static async Task SweepMessagesAsync()
    {
        var service = GoogleSignInProfile.MessagesService;
        var folder = Temporary();
        var session = Path.Combine(folder, "session.protected");
        var pointer = Path.Combine(folder, "browser-profile");
        File.WriteAllText(session, "synthetic");
        var before = Profiles(service);
        var kept = GoogleSignInProfile.CreateAttempt(service);
        var other = GoogleSignInProfile.CreateAttempt(service);
        bool Alive(GoogleSignInProfile profile) => GoogleSignInProfile.TryOpen(profile.Id, out _, service);
        try
        {
            var lines = new List<string>();
            File.WriteAllText(pointer, kept.Id + "\n");
            // A pointer that is there but cannot be read (held open by another without sharing, as a permission or disk
            // fault would refuse it).
            using (new FileStream(pointer, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Check(!LinuxGoogle.ReadPointer(pointer, out _));
                LinuxGoogle.SweepMessages(session, pointer, lines.Add);
            }
            Check(Alive(kept) && Alive(other) && lines.SequenceEqual([$"browser sweep skipped reason=pointer_unreadable service={service}"]), string.Join(" | ", lines));
            // Off Windows, the fault as it is reported: a pointer its owner may not read.
            if (!OperatingSystem.IsWindows())
            {
                lines.Clear();
                File.SetUnixFileMode(pointer, UnixFileMode.None);
                try { LinuxGoogle.SweepMessages(session, pointer, lines.Add); }
                finally { File.SetUnixFileMode(pointer, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
                // Root reads it anyway; then the sweep may go on, and keeps the profile it names.
                Check(Alive(kept) && (Alive(other) || Environment.UserName == "root"), string.Join(" | ", lines));
                if (!Alive(other)) other = GoogleSignInProfile.CreateAttempt(service);
            }
            // A pointer that does not hold an id cannot say which profile it meant: nothing is deleted either.
            lines.Clear();
            File.WriteAllText(pointer, "not an id");
            LinuxGoogle.SweepMessages(session, pointer, lines.Add);
            Check(Alive(kept) && Alive(other) && lines.Single().StartsWith("browser sweep skipped reason=pointer_unreadable", StringComparison.Ordinal));
            // A pairing whose presence cannot be told (its folder stands where a file is expected to be listed from)
            // deletes nothing.
            lines.Clear();
            File.WriteAllText(pointer, kept.Id);
            Check(LinuxGoogle.Presence(Path.Combine(session, "inside")) is null);
            LinuxGoogle.SweepMessages(Path.Combine(session, "inside"), pointer, lines.Add);
            Check(Alive(kept) && Alive(other) && lines.SequenceEqual([$"browser sweep skipped reason=session_unreadable service={service}"]), string.Join(" | ", lines));
            // Read, with the pairing there: only what it does not name goes.
            lines.Clear();
            LinuxGoogle.SweepMessages(session, pointer, lines.Add);
            Check(Alive(kept) && !Alive(other) && lines.SequenceEqual([$"server google profiles service={service} kept=1 removed={1 + before.Count} left=0 other=0"]), string.Join(" | ", lines));
            // No pointer at all, or no pairing: positively nothing kept.
            File.Delete(pointer);
            Check(LinuxGoogle.ReadPointer(pointer, out var none) && none is null && LinuxGoogle.Presence(pointer) == false);
            lines.Clear();
            LinuxGoogle.SweepMessages(session, pointer, lines.Add);
            Check(!Alive(kept) && lines.SequenceEqual([$"server google profiles service={service} kept=0 removed=1 left=0 other=0"]), string.Join(" | ", lines));
        }
        finally
        {
            await kept.DeleteAsync();
            await other.DeleteAsync();
            Directory.Delete(folder, true);
        }
        Console.WriteLine("PASS Google Messages' start-time sweep deletes nothing when its pointer or pairing exists but cannot be read, and with them read deletes only the profiles the pointer does not name");
    }

    // The sign-in's display is closed to every client without its key.
    private static void DisplayKey()
    {
        var cookie = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var entry = XAuthority.Entry(cookie);
        Check(entry.Length == 44 && entry[..8].SequenceEqual(new byte[] { 0xFF, 0xFF, 0, 0, 0, 0, 0, 18 }) && Encoding.ASCII.GetString(entry, 8, 18) == "MIT-MAGIC-COOKIE-1"
            && entry[26] == 0 && entry[27] == 16 && entry[28..].SequenceEqual(cookie), Convert.ToHexString(entry));
        var folder = Path.Combine(Path.GetTempPath(), "xauth-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var first = Path.Combine(folder, ".xauth");
            var second = Path.Combine(folder, ".xauth2");
            XAuthority.Write(first);
            XAuthority.Write(second);
            var one = File.ReadAllBytes(first);
            Check(one.Length == 44 && !one[28..].SequenceEqual(File.ReadAllBytes(second)[28..]) && !one[28..].All(value => value == 0), "the key is not new for each run");
            if (!OperatingSystem.IsWindows()) Check(File.GetUnixFileMode(first) == (UnixFileMode.UserRead | UnixFileMode.UserWrite), "the key file is readable by others");
            XAuthority.Delete(first);
            XAuthority.Delete(first);
            Check(!File.Exists(first));
        }
        finally { Directory.Delete(folder, true); }
        Console.WriteLine("PASS The sign-in display's key is new for each run, in a file only the server's account can read, and deleted at the end");
    }

    private static void Scrub()
    {
        var folder = Temporary();
        try
        {
            // A kept profile loses what the browser saved of the page (a saved session holds typed text) and keeps what
            // a renewal loads.
            var profile = Path.Combine(folder, "profile");
            Directory.CreateDirectory(Path.Combine(profile, "Default", "Sessions"));
            Directory.CreateDirectory(Path.Combine(profile, "Default", "Network"));
            foreach (var name in new[] { "Sessions/Session_1", "History", "History-journal", "Web Data", "Login Data", "Login Data For Account", "Top Sites", "Visited Links", "Favicons", "Network Action Predictor" })
                File.WriteAllText(Path.Combine(profile, "Default", name), "typed-synthetic");
            foreach (var name in new[] { "Network/Cookies", "Preferences", "Cookies" }) File.WriteAllText(Path.Combine(profile, "Default", name), "kept");
            File.WriteAllText(Path.Combine(profile, "Local State"), "kept");
            ProfileScrub.Run(profile);
            Check(Directory.EnumerateFiles(profile, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(profile, file).Replace('\\', '/')).Order(StringComparer.Ordinal)
                .SequenceEqual(new[] { "Default/Cookies", "Default/Network/Cookies", "Default/Preferences", "Local State" }), "the scrub removed or kept the wrong files");
            // Only a confirmed absence is clean, and nothing is deleted through a link.
            Check(ProfileScrub.Run(Path.Combine(folder, "nothing")), "a profile that is not there is not clean");
            var outside = Path.Combine(folder, "outside");
            Directory.CreateDirectory(Path.Combine(outside, "Sessions"));
            foreach (var name in new[] { "Sessions/Session_1", "History" }) File.WriteAllText(Path.Combine(outside, name), "another folder's");
            void Linked(string name, string link, string target)
            {
                var given = Path.Combine(folder, name);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(given, link))!);
                if (OperatingSystem.IsWindows()) Check(ServerHostChecks.MakeJunction(Path.Combine(given, link), target), "mklink /J failed");
                else Directory.CreateSymbolicLink(Path.Combine(given, link), target);
                try
                {
                    Check(!ProfileScrub.Run(given), $"a profile with a linked {link} was kept");
                    Check(File.Exists(Path.Combine(outside, "Sessions", "Session_1")) && File.Exists(Path.Combine(outside, "History")), $"the scrub deleted through a linked {link}");
                }
                finally { if (Directory.Exists(Path.Combine(given, link))) Directory.Delete(Path.Combine(given, link)); }
            }
            Linked("linked-default", "Default", outside);
            Linked("linked-sessions", Path.Combine("Default", "Sessions"), Path.Combine(outside, "Sessions"));
            Linked("linked-nowhere", Path.Combine("Default", "Sessions"), Directory.CreateDirectory(Path.Combine(folder, "empty")).FullName);
            var inTheWay = Path.Combine(folder, "in-the-way");
            Directory.CreateDirectory(inTheWay);
            File.WriteAllText(Path.Combine(inTheWay, "Default"), "not a folder");
            Check(!ProfileScrub.Run(inTheWay), "a profile that can't be looked at was kept");
            if (!OperatingSystem.IsWindows() && Environment.UserName != "root")
            {
                File.SetUnixFileMode(profile, UnixFileMode.None);
                try { Check(!ProfileScrub.Run(profile), "a profile that can't be looked at was kept"); }
                finally { File.SetUnixFileMode(profile, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
            }
        }
        finally { Directory.Delete(folder, true); }
        Console.WriteLine("PASS A kept profile loses the browser's saved session and history stores and keeps its cookies, one that can't be looked at or holds a link is not clean, and nothing is deleted through a link");
    }

    private static HashSet<string> Profiles(string service)
    {
        var root = AppPaths.Combine(service, "WebViewProfiles");
        return Directory.Exists(root) ? [.. Directory.EnumerateDirectories(root).Select(folder => Path.GetFileName(folder))] : [];
    }

    private sealed class CountingRestarts : IHelperRestarter
    {
        public Task<HelperRestartResult> RestartAsync(string scope, bool signingIn, bool force, string? token = null, bool settle = false) =>
            Task.FromResult(new HelperRestartResult("inner", null, 0));
    }

    private static string Temporary()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-linux-google-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at LinuxGoogleChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
