using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Helpers;
using MessageLink.Core.Services;

// What a saved Google Voice number does when it can't connect, through the real accounts over synthetic helpers and
// browser (VoiceAccountsRig) on a clock the checks move: it keeps reconnecting at a stopped helper's pauses while the
// cause may pass, and asks for a sign-in only once Google refused the number and the kept profile can't renew it. A
// sign-in Google refused is never sent again, and a renewal that loaded the browser is not repeated within fifteen
// minutes.
internal static class VoiceReconnectChecks
{
    private static readonly AccountHealth SignIn = AccountHealth.WaitsOnSignIn(AccountHealthReasons.SignedOut);
    // The browser's answers that say nothing about the sign-in, then those that say it needs the person.
    private static readonly string[] Passing = ["gate_timeout", "browser_slow", "load_failed"];
    private static readonly string[] Refused = ["sign_in_needed", "missing_cookies", "incomplete", "new_window", "no_profile"];
    // A helper gone from the install, kept from running, not started for another reason, or from another version.
    private static readonly (string Code, Action<VoiceAccountsRig> Breaks)[] Unstartable =
    [
        (HelperStartFailure.Missing, rig => rig.Helpers.IsInstalled = false),
        (HelperStartFailure.Blocked, rig => rig.Helpers.Starting = () => throw new System.ComponentModel.Win32Exception(5)),
        (HelperStartFailure.Failed, rig => rig.Helpers.Starting = () => throw new System.ComponentModel.Win32Exception(1455)),
        ("unsupported_protocol", rig => rig.Protocol = 2),
    ];

    public static async Task RunAsync()
    {
        await OutageAtStartAsync();
        await EndedWhileWaitingAsync();
        await NotTriedAgainAsync();
        await ProfileAfterOutageAsync();
        await RefusedAtStartAsync();
        await RunningHelperAsync();
        await StoppedHelperAsync();
        await StoppedWhileRenewingAsync();
    }

    // No network as the server starts: the number is listed as reconnecting and tried again after 15 s, 30 s, 1 min,
    // 2 min, 5 min and then every 5 min, never sooner, with the browser never asked, until it connects.
    private static async Task OutageAtStartAsync()
    {
        await using var rig = new Rig("+15550211") { Login = _ => throw new InvalidOperationException("network_unavailable") };
        Check((await rig.RestoreAsync()).SequenceEqual(["network_unavailable"]), "the failed start was not said");
        Check(rig.Listed is { IsConnected: false } listed && listed.Health == AccountHealth.Reconnecting && listed.Number == rig.Number, "health " + rig.Health);
        Check(rig.Health == AccountHealth.Reconnecting && rig.Voice.Port.Accounts.Single().State == "Reconnecting…", "health " + rig.Health);
        Check(rig.Voice.Accounts.RestartTarget(rig.Key).Refusal() == HelperSlot.Reconnecting, "a restart was not told it is reconnecting");
        int[] pauses = [15, 30, 60, 120, 300, 300, 300];
        for (var attempt = 1; attempt <= pauses.Length; attempt++)
        {
            await rig.WaitsAsync(pauses[attempt - 1]);
            Check(rig.Logins == attempt, $"logins={rig.Logins} before attempt {attempt}");
            if (attempt == pauses.Length) rig.Login = _ => { };
            rig.Clock.Advance(TimeSpan.FromSeconds(pauses[attempt - 1]));
        }
        await Until(() => rig.Listed is { IsConnected: true }, "the number connected");
        await Until(() => rig.Clock.Pending == 0, "nothing left waiting");
        Check(rig.Logins == pauses.Length + 1 && rig.Voice.Browser.Refreshes == 0 && rig.Health == AccountHealth.Connected && rig.Voice.Accounts.RefusedAtRestore.Count == 0);
        Console.WriteLine("PASS A saved Voice number the server couldn't reach at its start stays reconnecting, tried after 15 s, 30 s, 1, 2 and then every 5 minutes until it connects");
    }

    // Signed out, or shut down, while it waits: nothing more is started.
    private static async Task EndedWhileWaitingAsync()
    {
        foreach (var how in new[] { "signed_out", "shut_down" })
        {
            await using var rig = new Rig("+15550212") { Login = _ => throw new InvalidOperationException("network_unavailable") };
            await rig.RestoreAsync();
            await rig.WaitsAsync(15);
            await Within(how == "signed_out" ? rig.Voice.Accounts.SignOutAsync(rig.Key) : rig.Voice.Accounts.DisposeAsync().AsTask());
            await Until(() => rig.Clock.Pending == 0, how);
            rig.Clock.Advance(TimeSpan.FromHours(1));
            Check(rig.Logins == 1 && rig.Voice.Accounts.Accounts.Count == 0 && rig.Voice.Helpers.Started.Count == 1, how);
            Check(how != "signed_out" || rig.Health == AccountHealth.NotSetUp, "health " + rig.Health);
        }
        Console.WriteLine("PASS A Voice number signed out or shut down while it waits to reconnect is not tried again");
    }

    // What another attempt can't change is not tried again: Google answers for another number, or for one without a
    // Voice number; or the helper itself can't start, which no sign-in mends either, so none is asked for.
    private static async Task NotTriedAgainAsync()
    {
        foreach (var (answers, code) in new[] { ("+15550299", "account_mismatch"), ("", "no_voice_number") })
        {
            await using var rig = new Rig("+15550213") { Answers = answers };
            Check((await rig.RestoreAsync()).SequenceEqual([code]), code);
            Check(rig.Voice.Accounts.Accounts.Count == 0 && rig.Clock.Pending == 0 && rig.Health == AccountHealth.GaveUp, $"{code}: {rig.Health}");
        }
        foreach (var (code, breaks) in Unstartable)
        {
            await using (var rig = new Rig("+15550221"))
            {
                breaks(rig.Voice);
                Check((await rig.RestoreAsync()).SequenceEqual([code]), code);
                Check(rig.Voice.Accounts.Accounts.Count == 0 && rig.Clock.Pending == 0 && rig.Health == AccountHealth.GaveUp && rig.Voice.Accounts.RefusedAtRestore.Count == 0, $"{code}: {rig.Health}");
            }
            // It stopped starting while the number waited for the network: stopped then, until a restart finds it mended.
            await using (var rig = new Rig("+15550222") { Login = _ => throw new InvalidOperationException("network_unavailable") })
            {
                await rig.RestoreAsync();
                await rig.WaitsAsync(15);
                breaks(rig.Voice);
                rig.Clock.Advance(TimeSpan.FromSeconds(15));
                await Until(() => rig.Health != AccountHealth.Reconnecting, code + " stopped it");
                await Until(() => rig.Clock.Pending == 0 && !rig.Listed!.Helper.Recovery.IsRunning, "nothing left waiting");
                Check(rig.Health == AccountHealth.GaveUp && rig.Listed is { NeedsSignIn: false } && !rig.Voice.Heard(RealtimeKind.AuthenticationRequired, rig.Key), $"{code}: {rig.Health}");
                (rig.Voice.Protocol, rig.Voice.Helpers.IsInstalled, rig.Voice.Helpers.Starting) = (1, true, null);
                rig.Login = _ => { };
                Check(await Within(rig.Voice.Accounts.RestartTarget(rig.Key).RestartAsync(false)) is null && rig.Listed is { IsConnected: true }, code + " restart");
            }
        }
        Console.WriteLine("PASS A saved Voice number Google answers with another number for, or with none, or whose helper can't start, is not tried again");
    }

    // A number with no kept profile gets one once it connects, as at a start: here on the retry that first connected it.
    // Only then, so one the browser couldn't make waits for the next start, as before.
    private static async Task ProfileAfterOutageAsync()
    {
        foreach (var made in new[] { true, false })
        {
            await using var rig = new Rig("+15550223") { Login = _ => throw new InvalidOperationException("network_unavailable") };
            rig.Voice.Browser.Create = cookies => made ? rig.Voice.NewProfile(cookies) : null;
            await rig.RestoreAsync(profile: false);
            await rig.WaitsAsync(15);
            Check(rig.Voice.Browser.Created == 0, "a profile was asked for before the number connected");
            rig.Login = _ => { };
            rig.Clock.Advance(TimeSpan.FromSeconds(15));
            await Until(() => rig.Voice.Browser.Created == 1, "the profile was asked for");
            await Until(() => rig.Listed is { IsConnected: true } listed && listed.ProfileId is null != made, "the number connected with it");
            Check(rig.Voice.Browser.Refreshes == 0 && rig.Logins == (made ? 3 : 2), $"logins={rig.Logins}");
            // Its helper ends later: started again, with no profile made then.
            rig.Voice.Helpers.Started[^1].Kill();
            await rig.WaitsAsync(15);
            rig.Clock.Advance(TimeSpan.FromSeconds(15));
            await Until(() => rig.Listed is { IsConnected: true } && rig.Logins == (made ? 4 : 3), "the number connected again");
            Check(rig.Voice.Browser.Created == 1 && rig.Listed!.ProfileId is null != made, "a profile was asked for again");
        }
        Console.WriteLine("PASS A Voice number first connected by a retry gets its kept profile then, and only then");
    }

    // Google refuses the saved sign-in as the server starts. While the browser only fails, the number reconnects: one
    // that never had the browser asks again at the next pause, one that loaded it no sooner than fifteen minutes later,
    // and the refused sign-in is never sent again. Once the browser says it needs signing in, so does the number, with
    // nothing more tried.
    private static async Task RefusedAtStartAsync()
    {
        await using (var rig = new Rig("+15550214") { Login = Rig.RefuseSaved })
        {
            rig.Browser = "gate_timeout";
            Check((await rig.RestoreAsync()).SequenceEqual(["gate_timeout"]) && rig.Voice.Browser.Refreshes == 1);
            Check(rig.Health == AccountHealth.Reconnecting && rig.Voice.Accounts.RefusedAtRestore.Count == 0, "health " + rig.Health);
            await rig.WaitsAsync(15);
            // This one has the browser, and its page doesn't load.
            rig.Browser = "load_failed";
            rig.Clock.Advance(TimeSpan.FromSeconds(15));
            await rig.WaitsAsync(30);
            Check(rig.Voice.Browser.Refreshes == 2 && rig.Logins == 1, $"renewals={rig.Voice.Browser.Refreshes} logins={rig.Logins}");
            var loaded = rig.Clock.Elapsed;
            // 30 s, 1, 2 and 5 minutes on, then 5 more: all within fifteen minutes of that page.
            foreach (var (pause, next) in new[] { (30, 60), (60, 120), (120, 300), (300, 300), (300, 300) })
            {
                rig.Clock.Advance(TimeSpan.FromSeconds(pause));
                await rig.WaitsAsync(next);
                Check(rig.Voice.Browser.Refreshes == 2 && rig.Logins == 1 && rig.Health == AccountHealth.Reconnecting, $"after {pause} s: renewals={rig.Voice.Browser.Refreshes} logins={rig.Logins} {rig.Health}");
            }
            rig.Browser = null;
            rig.Clock.Advance(TimeSpan.FromSeconds(300));
            await Until(() => rig.Listed is { IsConnected: true }, "the renewal connected");
            Check(rig.Clock.Elapsed - loaded >= TimeSpan.FromMinutes(15) && rig.Voice.Browser.Refreshes == 3 && rig.Logins == 2 && rig.Voice.Given.Last().Cookies["SID"] == Rig.Renewed);
        }
        foreach (var refusal in Refused)
        {
            await using var rig = new Rig("+15550215") { Login = Rig.RefuseSaved, Browser = "gate_timeout" };
            await rig.RestoreAsync();
            await rig.WaitsAsync(15);
            rig.Browser = refusal;
            rig.Clock.Advance(TimeSpan.FromSeconds(15));
            await Until(() => rig.Health == SignIn, refusal);
            await Until(() => rig.Clock.Pending == 0 && !rig.Listed!.Helper.Recovery.IsRunning, "nothing left waiting");
            Check(rig.Logins == 1 && rig.Voice.Browser.Refreshes == 2, $"{refusal}: renewals={rig.Voice.Browser.Refreshes} logins={rig.Logins}");
        }
        // Asked for at once when the restore's own renewal says so.
        foreach (var refusal in Refused)
        {
            await using var rig = new Rig("+15550216") { Login = Rig.RefuseSaved, Browser = refusal };
            await rig.RestoreAsync();
            Check(rig.Health == SignIn && rig.Voice.Accounts.RefusedAtRestore.SequenceEqual([rig.Key]) && rig.Clock.Pending == 0 && rig.Voice.Browser.Refreshes == 1, $"{refusal}: {rig.Health}");
        }
        Console.WriteLine("PASS A Voice number Google refused at the start keeps reconnecting while its browser only fails, never sends that sign-in again, and asks for a sign-in once the browser says so");
    }

    // A running helper Google refused: a browser that only fails leaves the number reconnecting, with nothing tried until
    // the helper hears the refusal again, and that later renewal can bring it back. A refusal asks for a sign-in at once.
    private static async Task RunningHelperAsync()
    {
        foreach (var passing in Passing.Append("webview_unavailable"))
        {
            await using var rig = await Rig.ConnectedAsync("+15550217");
            rig.Browser = passing;
            rig.Voice.Helpers.Started[^1].Emit("auth", null);
            await rig.SettledAsync(1);
            Check(rig.Listed is { NeedsSignIn: false } && rig.Health == AccountHealth.Reconnecting && rig.Clock.Pending == 0 && rig.Logins == 1, $"{passing}: {rig.Health}");
            Check(!rig.Voice.Heard(RealtimeKind.AuthenticationRequired, rig.Key), passing + " asked for a sign-in");
            rig.Browser = null;
            rig.Voice.Helpers.Started[^1].Emit("auth", null);
            await Until(() => rig.Listed is { IsConnected: true } && rig.Logins == 2, "the later renewal connected");
        }
        // The renewal came, and the helper started with it can't reach Google.
        await using (var rig = await Rig.ConnectedAsync("+15550217"))
        {
            rig.Login = _ => throw new InvalidOperationException("network_unavailable");
            rig.Voice.Helpers.Started[^1].Emit("auth", null);
            await rig.SettledAsync(1);
            Check(rig.Listed is { NeedsSignIn: false } && rig.Health == AccountHealth.Reconnecting, "no network: " + rig.Health);
        }
        // Or that helper can't start: a new sign-in wouldn't start it either, and the one running asks again.
        foreach (var (code, breaks) in Unstartable)
        {
            await using var rig = await Rig.ConnectedAsync("+15550217");
            breaks(rig.Voice);
            rig.Voice.Helpers.Started[^1].Emit("auth", null);
            await rig.SettledAsync(1);
            Check(rig.Listed is { NeedsSignIn: false } && rig.Health == AccountHealth.Reconnecting, $"{code}: {rig.Health}");
        }
        foreach (var refusal in Refused.Append("renewal_refused"))
        {
            await using var rig = await Rig.ConnectedAsync("+15550218");
            if (refusal == "renewal_refused") rig.Login = _ => throw new InvalidOperationException("auth_required");
            else rig.Browser = refusal;
            rig.Voice.Helpers.Started[^1].Emit("auth", null);
            await rig.SettledAsync(1);
            Check(rig.Listed is { NeedsSignIn: true } && rig.Health == SignIn, $"{refusal}: {rig.Health}");
        }
        Console.WriteLine("PASS A connected Voice number Google refuses keeps reconnecting when its browser only fails, and asks for a sign-in when Google wants one");
    }

    // A helper that ended, whose saved sign-in Google refuses: its paced restart renews from the browser, keeps going
    // while the browser only fails, and stops at a refusal.
    private static async Task StoppedHelperAsync()
    {
        await using var rig = await Rig.ConnectedAsync("+15550219");
        rig.Login = Rig.RefuseSaved;
        rig.Browser = "gate_timeout";
        rig.Voice.Helpers.Started[^1].Kill();
        await rig.WaitsAsync(15);
        rig.Clock.Advance(TimeSpan.FromSeconds(15));
        await rig.WaitsAsync(30);
        Check(rig.Logins == 2 && rig.Voice.Browser.Refreshes == 1 && rig.Health == AccountHealth.Reconnecting, $"renewals={rig.Voice.Browser.Refreshes} logins={rig.Logins} {rig.Health}");
        rig.Browser = null;
        rig.Clock.Advance(TimeSpan.FromSeconds(30));
        await Until(() => rig.Listed is { IsConnected: true }, "the renewal connected");
        Check(rig.Logins == 3 && rig.Voice.Browser.Refreshes == 2);

        // Again, on the number as it is now; the browser says it needs signing in.
        rig.Login = _ => throw new InvalidOperationException("auth_required");
        rig.Browser = "sign_in_needed";
        rig.Voice.Helpers.Started[^1].Kill();
        await rig.WaitsAsync(15);
        rig.Clock.Advance(TimeSpan.FromSeconds(15));
        await Until(() => rig.Health == SignIn, "the refusal");
        await Until(() => rig.Clock.Pending == 0 && !rig.Listed!.Helper.Recovery.IsRunning, "nothing left waiting");
        Check(rig.Logins == 4 && rig.Voice.Browser.Refreshes == 3);
        Console.WriteLine("PASS A stopped Voice helper's restart renews a refused sign-in, keeps going while the browser only fails, and stops at Sign in again once Google wants one");
    }

    // The helper ends while its number's renewal has the browser, and the renewal then only fails: the recovery a
    // stopped helper gets takes over, so the number doesn't stop with nothing coming. It goes on from what that renewal
    // knew: the sign-in Google refused is not sent again, and the browser is asked no sooner than fifteen minutes after
    // it loaded, or at the next pause when it never had it.
    private static async Task StoppedWhileRenewingAsync()
    {
        foreach (var reason in new[] { "load_failed", "browser_slow", "gate_timeout" })
        {
            await using var rig = await Rig.ConnectedAsync("+15550220");
            rig.Login = Rig.RefuseSaved;
            using var held = new ManualResetEventSlim();
            rig.Voice.Browser.Refresh = () => { held.Wait(Waits.Patience); return new(null, reason); };
            var helper = rig.Voice.Helpers.Started[^1];
            helper.Emit("auth", null);
            await Until(() => rig.Voice.Browser.Refreshes == 1, "the renewal");
            helper.Kill();
            await Until(() => !rig.Listed!.Helper.Running, "the stop");
            held.Set();
            await rig.WaitsAsync(15);
            Check(rig.Health == AccountHealth.Reconnecting, "health " + rig.Health);
            // 15 and 30 seconds, 1, 2 and 5 minutes, then 5 more: all within fifteen minutes of that renewal.
            if (reason != "gate_timeout")
                foreach (var (pause, next) in new[] { (15, 30), (30, 60), (60, 120), (120, 300), (300, 300), (300, 300) })
                {
                    rig.Clock.Advance(TimeSpan.FromSeconds(pause));
                    await rig.WaitsAsync(next);
                    Check(rig.Logins == 1 && rig.Voice.Browser.Refreshes == 1 && rig.Health == AccountHealth.Reconnecting, $"{reason}, {rig.Clock.Elapsed} on: renewals={rig.Voice.Browser.Refreshes} logins={rig.Logins} {rig.Health}");
                }
            rig.Browser = null;
            rig.Clock.Advance(TimeSpan.FromSeconds(reason == "gate_timeout" ? 15 : 300));
            await Until(() => rig.Listed is { IsConnected: true }, "the recovery connected");
            Check(rig.Logins == 2 && rig.Voice.Browser.Refreshes == 2 && rig.Voice.Given.Last().Cookies["SID"] == Rig.Renewed, $"{reason}: renewals={rig.Voice.Browser.Refreshes} logins={rig.Logins}");
            Check(reason == "gate_timeout" || rig.Clock.Elapsed >= TimeSpan.FromMinutes(15), "renewed after " + rig.Clock.Elapsed);
        }
        // A renewal that loaded the browser, then ten minutes on one that never had it: the fifteen minutes still count
        // from the first.
        await using (var rig = await Rig.ConnectedAsync("+15550220"))
        {
            rig.Login = Rig.RefuseSaved;
            var helper = rig.Voice.Helpers.Started[^1];
            rig.Browser = "load_failed";
            helper.Emit("auth", null);
            await rig.SettledAsync(1);
            rig.Clock.Advance(TimeSpan.FromMinutes(10));
            rig.Browser = "gate_timeout";
            helper.Emit("auth", null);
            await rig.SettledAsync(2);
            helper.Kill();
            await rig.WaitsAsync(15);
            foreach (var (pause, next) in new[] { (15, 30), (30, 60), (60, 120), (120, 300) })
            {
                rig.Clock.Advance(TimeSpan.FromSeconds(pause));
                await rig.WaitsAsync(next);
                Check(rig.Logins == 1 && rig.Voice.Browser.Refreshes == 2, $"{rig.Clock.Elapsed} after the page: renewals={rig.Voice.Browser.Refreshes} logins={rig.Logins}");
            }
            rig.Browser = null;
            rig.Clock.Advance(TimeSpan.FromSeconds(300));
            await Until(() => rig.Listed is { IsConnected: true }, "the recovery connected");
            Check(rig.Logins == 2 && rig.Voice.Browser.Refreshes == 3 && rig.Clock.Elapsed >= TimeSpan.FromMinutes(15));
        }
        // The helper connects again while its renewal waits for the browser: Google takes the sign-in after all, so a
        // later stop starts from it and asks the browser nothing.
        await using (var rig = await Rig.ConnectedAsync("+15550220"))
        {
            using var held = new ManualResetEventSlim();
            rig.Voice.Browser.Refresh = () => { held.Wait(Waits.Patience); return new(null, "gate_timeout"); };
            var helper = rig.Voice.Helpers.Started[^1];
            helper.Emit("auth", null);
            await Until(() => rig.Voice.Browser.Refreshes == 1, "the renewal");
            helper.Emit("connected", null);
            await Until(() => rig.Listed is { IsConnected: true }, "connected again");
            held.Set();
            await Until(() => !rig.Listed!.Helper.Recovery.IsOwned, "the renewal's end");
            helper.Kill();
            await rig.WaitsAsync(15);
            rig.Clock.Advance(TimeSpan.FromSeconds(15));
            await Until(() => rig.Listed is { IsConnected: true } && rig.Logins == 2, "the recovery connected");
            Check(rig.Voice.Browser.Refreshes == 1 && rig.Voice.Given.Last().Cookies["SID"] == rig.Number);
        }
        Console.WriteLine("PASS A Voice helper that ends while its number's renewal runs is started again when that renewal only fails, without the refused sign-in and with fifteen minutes between browser loads");
    }

    // One saved number over a clock the check moves. Login decides what Google says to each login, by the SID it was
    // given: the saved sign-in's is the number, the browser's renewal's is Renewed. Browser is why a renewal brings
    // nothing, or null for one that brings Renewed.
    private sealed class Rig : IAsyncDisposable
    {
        public const string Renewed = "renewed";
        public ManualClock Clock { get; } = new();
        public VoiceAccountsRig Voice { get; }
        public string Number { get; }
        public string Key { get; }
        public Action<string> Login { get; set; } = _ => { };
        /// <summary>The number Google answers a login with, the saved one unless set.</summary>
        public string? Answers { get; init; }
        public string? Browser
        {
            set => Voice.Browser.Refresh = value switch
            {
                null => () => new(new() { ["SID"] = Renewed }, ""),
                // The browser fails outright.
                "webview_unavailable" => () => throw new InvalidOperationException(value),
                _ => () => new(null, value),
            };
        }

        public Rig(string number)
        {
            Number = number;
            Key = GoogleVoiceAccounts.KeyFor(number);
            Voice = new(sid => { Login(sid); return Task.FromResult(Answers ?? number); }, time: Clock);
            Browser = null;
        }

        public static void RefuseSaved(string sid) { if (sid != Renewed) throw new InvalidOperationException("auth_required"); }

        public static async Task<Rig> ConnectedAsync(string number)
        {
            var rig = new Rig(number);
            Check((await rig.RestoreAsync()).Count == 0 && rig.Listed is { IsConnected: true }, "not connected");
            return rig;
        }

        public async Task<IReadOnlyList<string>> RestoreAsync(bool profile = true)
        {
            await Voice.SaveAsync(Number, profile ? Voice.Profile() : null, madeAt: DateTimeOffset.UtcNow);
            return await Within(Voice.Accounts.RestoreAsync());
        }

        public GoogleVoiceAccount? Listed => Voice.Accounts.Accounts.SingleOrDefault();
        public int Logins => Voice.Given.Count(given => given.Method == "login");
        public AccountHealth Health => new GoogleVoiceBackend(Voice.Accounts, null!).Health(GoogleVoiceModels.Qualify(Key, ""));

        /// <summary>Until the number's next attempt is waiting, due after that many seconds and no sooner.</summary>
        public Task WaitsAsync(int seconds) => Until(() => Clock.Pending == 1 && Clock.HasTimerDueIn(TimeSpan.FromSeconds(seconds)), $"an attempt due in {seconds} s");

        /// <summary>Until that many renewals were asked for and the last one's recovery has ended.</summary>
        public Task SettledAsync(int renewals) => Until(() => Voice.Browser.Refreshes == renewals && Listed is { Helper.Recovery: { IsOwned: false, ReconnectExpected: false } }, "the renewal's end");

        public ValueTask DisposeAsync() => Voice.DisposeAsync();
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at VoiceReconnectChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
