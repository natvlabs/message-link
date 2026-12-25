using MessageLink.App;
using MessageLink.App.Services;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Services;

namespace MessageLink.Server.Linux;

/// <summary>
/// Google Messages on the Linux server, on only with the hidden <c>MESSAGES_GOOGLE=1</c>. Decided once at start, before
/// anything is composed: a host asked for it that has no helper (or no restore) says so in one line and runs without
/// it, refused rather than taking sign-ins it could not keep. Only the server's own Chrome signs in and renews; a
/// server where that Chrome cannot run says so and still runs Google Messages, since a saved session needs no browser
/// until Google refuses it.
/// <para>
/// The profiles go to <c>&lt;keys&gt;/Google</c>: a profile is a working sign-in, unsealed (Chrome's cookie store on
/// Linux without a keyring is protected by its folder alone), so it sits with the other secrets on the keys volume,
/// private to the server's account, never on the data folder.
/// </para>
/// </summary>
internal sealed record LinuxGoogle(string ProfilesRoot, ChromeGoogle? Chrome = null)
{
    /// <summary>What the keeper renews through: the server's own Chrome, or without one a browser that says it
    /// cannot.</summary>
    public IGoogleBrowser KeeperBrowser => Chrome is not null ? Chrome.Browser : new UnavailableGoogleBrowser();

    /// <summary>The one guard every Google sign-in on this server runs under.</summary>
    public SignInGuard Guard { get; init; } = new();

    /// <summary>The server's own Chrome's sandbox as last read (<see cref="ChromeSandboxReading"/>); null when it runs
    /// no Chrome of its own.</summary>
    public ChromeSandboxReading? Sandbox { get; init; }

    /// <summary>The helper this adds to the one the server starts.</summary>
    public const string Helper = "gmessages-helper";
    /// <summary>Google Voice's helper, which the host starts only beside its own Chrome (Google Voice on the server):
    /// Voice's sign-in and renewal need that browser.</summary>
    public const string VoiceHelper = "gvoice-helper";
    public const string ProfilesFolder = "Google";

    /// <summary>Whether Google Voice runs on this host: only with the server's own Chrome, which signs it in and renews
    /// it on a profile of each account's own.</summary>
    public bool VoiceRuns => Chrome is not null;

    /// <param name="findXvfb">Where Xvfb is, or null; the harness gives its own answer. The real one looks in the
    /// browser's own folders.</param>
    /// <param name="interfaces">The network interfaces in view, or the real list; the harness gives its own.</param>
    public static LinuxGoogle? Prepare(LinuxServerOptions options, LinuxServerKeys keys, Action<string> log, Func<string?>? findXvfb = null, Func<IReadOnlyList<string>>? interfaces = null)
    {
        if (!options.Google) return null;
        // Only the restore starts the keeper, and a sign-in nobody renews does not last: a host that would take one
        // without ever renewing it is refused instead.
        if (!options.Restore) { log("server google refused reason=no_restore"); return null; }
        // Chrome has refusals of its own (no_browser, no_xvfb, no_policy, sandbox_unavailable): it is never started
        // without its policy, and no other browser stands in for it.
        if (options.GoogleChrome && PrepareChrome(options, keys, log, findXvfb, interfaces) is { } chrome) return chrome;
        if (!File.Exists(HelperExecutables.PathFor(Helper))) { log("server google refused reason=no_helper"); return null; }
        log("server google enabled browser=none");
        return new(Path.Combine(keys.Folder, ProfilesFolder));
    }

    /// <summary>
    /// Whether the sign-in's browser may be shown from this container: the server's owner's say-so, else positive proof
    /// of a network namespace of its own. Chrome has no debugging port, but its display and its profile are as secret
    /// as one, so the same rule holds: the sign-in is offered only where the container is isolated.
    /// </summary>
    internal static bool NetworkAllowsSignIn(LinuxServerOptions options, Func<IReadOnlyList<string>>? interfaces, Action<string> log)
    {
        // The server's owner's explicit say-so, whatever the network looks like.
        if (options.RemoteSignInOnHostNetwork) return true;
        var names = (interfaces ?? HostNetwork.Interfaces)();
        if (HostNetwork.Looks(names))
        {
            log("server google remote_signin refused reason=host_network");
            return false;
        }
        // Fails closed: offered only with positive evidence of a namespace of its own, which is the install script's
        // word AND interfaces that could be read and agree. Nothing readable, or nothing said, proves nothing.
        if (!options.NetworkIsolated || names.Count == 0)
        {
            log("server google remote_signin refused reason=network_unproven");
            return false;
        }
        return true;
    }

    /// <summary>
    /// Google Messages through the server's own Chrome (<c>MESSAGES_GOOGLE_CHROME=1</c>): refused, with a fixed word,
    /// without Chrome, Xvfb, its policy file or the helper.
    /// </summary>
    internal static LinuxGoogle? PrepareChrome(LinuxServerOptions options, LinuxServerKeys keys, Action<string> log, Func<string?>? findXvfb, Func<IReadOnlyList<string>>? interfaces,
        IChromeLauncher? launcher = null, IXConnector? connector = null, IChromeCookieSource? cookies = null, IFrameEncoder? encoder = null, ChromeBuild? build = null,
        Func<string?>? sandboxProbe = null)
    {
        if (launcher is null && !File.Exists(options.Chrome)) { log("server google refused reason=no_browser"); return null; }
        if ((findXvfb ?? (() => ChromeLauncher.FindXvfb()))() is null) { log("server google refused reason=no_xvfb"); return null; }
        if (!ChromePolicy.Present(options.ChromePolicy)) { log("server google refused reason=no_policy"); return null; }
        // Chrome with its own sandbox on (the default; MESSAGES_CHROMIUM_NO_SANDBOX=1 is the server's owner's word that
        // it cannot be) is started only where a user namespace can be made, which is what that sandbox is built from.
        // Otherwise it would be started to fail, or tempt someone to switch the sandbox off to make it start. The
        // harness's fake launcher skips the real probe.
        var real = launcher is null;
        if (!options.ChromiumNoSandbox && (real || sandboxProbe is not null))
        {
            var problem = (sandboxProbe ?? (() => ChromeSandbox.Preflight(ChromeSandbox.ReadFirstLine, ChromeSandbox.UnshareWorks)))();
            if (problem is not null) { log($"server google refused reason=sandbox_unavailable detail={problem}"); return null; }
        }
        if (!File.Exists(HelperExecutables.PathFor(Helper))) { log("server google refused reason=no_helper"); return null; }
        build ??= ChromeBuild.ReadAsync(options.Chrome, options.ChromeBuilt, ChromeBuild.ProgramFile, CancellationToken.None).GetAwaiter().GetResult();
        log($"server google enabled browser=chrome sandbox={(options.ChromiumNoSandbox ? "off" : "on")}");
        log(build.Line(DateTimeOffset.UtcNow));
        // What host.status says of the sandbox: off when the server's owner started Chrome without it, else what the
        // inspection below logs.
        var sandbox = new ChromeSandboxReading(options.ChromiumNoSandbox ? MessageLink.Protocol.ChromeSandboxWords.Off : MessageLink.Protocol.ChromeSandboxWords.Unknown);
        var persistent = new PersistentChrome(launcher ?? new ChromeLauncher(options.Chrome, options.ChromiumNoSandbox), connector ?? new XcbConnector(), log,
            real && !options.ChromiumNoSandbox ? (running, stop) => ChromeSandbox.InspectAsync(running, sandbox.Tee(log), stop) : null);
        // A pairing that replaces the kept profile's sign-in (QR) forgets the profile, and a sign-in moves the pointer:
        // Chrome is closed before either, never left running on a folder that goes. Only a Chrome on a Messages
        // profile: one running Google Voice's sign-in or renewal is left alone.
        GoogleMessagesBrowserProfile.BeforeChange = () => persistent.Profile is { } running && GoogleSignInProfile.IsUnder(running, GoogleSignInProfile.MessagesService)
            ? persistent.StopAsync() : Task.CompletedTask;
        var store = cookies ?? new ChromeCookieStore();
        var chrome = new ChromeGoogle(persistent, new ChromeKeptBrowser(persistent, store, log), store, encoder ?? new SkiaFrameEncoder(), build, NetworkAllowsSignIn(options, interfaces, log));
        return new(Path.Combine(keys.Folder, ProfilesFolder), chrome) { Sandbox = sandbox };
    }

    /// <summary>Where every Google profile goes from now on; once, before anything is composed (it is
    /// process-wide).</summary>
    public void UseProfilesFolder() => GoogleSignInProfile.UseRoot(ProfilesRoot);

    /// <summary>Where Messenger's and Instagram's throwaway sign-in profiles go (<see cref="ThrowawayChromeProfile"/>):
    /// beside the Google profiles on the keys volume.</summary>
    public string SignInProfilesRoot => Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(ProfilesRoot))!, ThrowawayChromeProfile.FolderName);

    /// <summary>
    /// At start, before anything can open a profile: the tidying both servers make (<see cref="GoogleProfileSweep"/>),
    /// whether or not the server's Chrome can run, since a start without it says nothing about which sign-ins the next
    /// one needs. Here the profiles are on the keys volume, which can be given to a new, empty data folder: those an
    /// earlier data folder left stay, as that folder may still name them.
    /// </summary>
    public static void SweepProfiles(IStateProtector protector, Action<string> log) =>
        // Written once, when this data folder first met these keys. A folder without it says nothing.
        GoogleProfileSweep.AtStartAsync(protector, log, since: File.GetLastWriteTimeUtc(Path.Combine(AppPaths.DataRoot, LinuxServerKeys.MarkerFile))).GetAwaiter().GetResult();
}
