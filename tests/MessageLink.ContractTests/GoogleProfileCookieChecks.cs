using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Services;

// The Google cookies the sign-in window takes from its browser when it is asked, and only for a server. The wire and the
// journal are checked in ProtocolAccountChecks (the member round trip; no value in any log, frame, answer or journal
// entry). Every cookie here is synthetic.
internal static class GoogleProfileCookieChecks
{
    public static Task RunAsync()
    {
        ClientTakesOnlyGoogle();
        ClientCaps();
        ClientSourceRules();
        SignInIsNeverBoundOff();
        return Task.CompletedTask;
    }

    private static GoogleProfileCookie? Browser(string name, string domain, string value = "v-synthetic", string path = "/", bool secure = true, bool httpOnly = false, string? sameSite = null,
        long? expires = null) => GoogleProfileCookieRules.FromBrowser(name, value, domain, path, secure, httpOnly, sameSite, expires);

    // What WebView2's cookie jar reports for a signed-in Google profile: accounts.google.com's own cookies without a
    // dot (that host alone), the account's on ".google.com".
    private static GoogleProfileCookie?[] Jar() =>
    [
        Browser("LSID", "accounts.google.com", httpOnly: true, sameSite: "None", expires: 1_900_000_000),
        Browser("__Host-1PLSID", "accounts.google.com", httpOnly: true, sameSite: "None"),
        Browser("__Host-GAPS", ".accounts.google.com", httpOnly: true, sameSite: "Lax"),
        Browser("ACCOUNT_CHOOSER", "accounts.google.com"),
        Browser("SID", ".google.com", sameSite: "None"),
        Browser("HSID", ".google.com", httpOnly: true),
        Browser("__Secure-1PSIDTS", ".google.com", httpOnly: true, sameSite: "None"),
        Browser("OSID", "messages.google.com"),
        // Not Google's: the browser's profile can hold other sites' cookies, and none of them travels.
        Browser("NID_YT", ".youtube.com"),
        Browser("tracker", ".evil.example"),
        Browser("lookalike", ".notgoogle.com"),
        Browser("lookalike2", "google.com.evil.example"),
        Browser("lookalike3", "evilgoogle.com"),
        Browser("scheme", "https://google.com"),
        Browser("empty", ".google.com", value: ""),
    ];

    private static void ClientTakesOnlyGoogle()
    {
        var taken = GoogleProfileCookieRules.Select(Jar());
        var names = taken.Select(cookie => cookie.Name).ToArray();
        Check(names.Length == 8 && names.SequenceEqual(["SID", "HSID", "__Secure-1PSIDTS", "OSID", "LSID", "__Host-1PLSID", "__Host-GAPS", "ACCOUNT_CHOOSER"]), string.Join(",", names));
        // Host-only exactly where the browser said so: no leading dot, and every __Host- cookie whatever it said.
        var lsid = taken.Single(cookie => cookie.Name == "LSID");
        Check(lsid is { Domain: "accounts.google.com", HostOnly: true, Path: "/", Secure: true, HttpOnly: true, SameSite: "None", Expires: 1_900_000_000 }, "LSID is not as the browser had it");
        Check(taken.Single(cookie => cookie.Name == "__Host-GAPS") is { Domain: "accounts.google.com", HostOnly: true, Secure: true, Path: "/" }, "a __Host- cookie reported with a dot is not host-only");
        Check(taken.Single(cookie => cookie.Name == "SID") is { Domain: "google.com", HostOnly: false, HttpOnly: false, SameSite: "None" });
        Check(taken.Single(cookie => cookie.Name == "OSID") is { Domain: "messages.google.com", HostOnly: true });
        Check(taken.Count(cookie => cookie.HostOnly) == 5);
        // Nothing outside Google's domains, and nothing empty.
        Check(!taken.Any(cookie => cookie.Domain.Contains("youtube", StringComparison.Ordinal) || cookie.Domain.Contains("evil", StringComparison.Ordinal) || cookie.Name is "empty" or "scheme"));
        Check(!GoogleProfileCookieRules.IsGoogleHost("notgoogle.com") && !GoogleProfileCookieRules.IsGoogleHost("google.com.evil.example") && !GoogleProfileCookieRules.IsGoogleHost("google.com/x")
            && GoogleProfileCookieRules.IsGoogleHost("accounts.google.com") && GoogleProfileCookieRules.IsGoogleHost("google.com"));
        // The rules mend what a browser would refuse, never widen: a __Secure- cookie is secure, a bad path or a name
        // that cannot be a cookie's is dropped.
        Check(Browser("__Secure-3PSID", ".google.com", secure: false)!.Secure && Browser("__Host-x", ".google.com", path: "/a")!.Path == "/");
        Check(Browser("SID", ".google.com", path: "relative") is null && Browser("a b", ".google.com") is null && Browser("a=b", ".google.com") is null && Browser("x", ".google.com", value: "a;b") is null
            && Browser("x", ".google.com", value: "a\nb") is null && Browser("x", ".google.com", value: new string('v', 5000)) is null);
        Check(Browser("SID", ".google.com", sameSite: "lax")!.SameSite == "Lax" && Browser("SID", ".google.com", sameSite: "Unspecified")!.SameSite is null);
        // The server takes the same list through the same rules: a peer that sends more than it should gets no further.
        Check(GoogleProfileCookieRules.Select([new GoogleProfileCookie("tracker", "v", "evil.example", false, "/", true, false), new GoogleProfileCookie("SID", "v", ".GOOGLE.com", false, "/", true, false), null]) is [{ Name: "SID", Domain: "google.com" }]);
        Console.WriteLine("PASS The client takes the sign-in browser's Google cookies as it holds them (accounts.google.com's own and every __Host- cookie host-only, the account's on the domain, flags and expiry kept) and drops every other domain and every cookie a browser would refuse");
    }

    private static void ClientCaps()
    {
        // 300 cookies, the helper's SID last: a cap costs the sign-in nothing it needs.
        var many = Enumerable.Range(0, 300).Select(i => Browser("junk" + i, ".google.com", value: "x")).Append(Browser("SID", ".google.com", value: "keep")).ToArray();
        var capped = GoogleProfileCookieRules.Select(many);
        Check(capped.Count == GoogleProfileCookieRules.MaxCount && capped[0].Name == "SID", $"{capped.Count} cookies, first {capped[0].Name}");
        // 30 cookies of 4000 bytes: no more than 64 KiB goes, and the one that no longer fits is skipped, not the rest.
        var heavy = Enumerable.Range(0, 30).Select(i => Browser("heavy" + i, ".google.com", value: new string('h', 4000))).Append(Browser("SID", ".google.com", value: "keep")).ToArray();
        var weighed = GoogleProfileCookieRules.Select(heavy);
        Check(weighed.Sum(cookie => cookie.Name.Length + cookie.Value.Length + cookie.Domain.Length + cookie.Path.Length) <= GoogleProfileCookieRules.MaxBytes && weighed.Count is > 10 and < 30 && weighed[0].Name == "SID");
        // The same cookie twice is one, the later standing.
        Check(GoogleProfileCookieRules.Select([Browser("SID", ".google.com", value: "old"), Browser("SID", ".google.com", value: "new")]) is [{ Value: "new" }]);
        Check(GoogleProfileCookieRules.Select(null).Count == 0);
        Console.WriteLine("PASS The client sends at most 200 cookies and 64 KiB of them, the helper's own cookies first, each once");
    }

    // The window collects only when it is asked, and only through this one call; the main window opens no Google
    // sign-in of its own (accounts sign in on the server's page), and Voice's window is untouched.
    private static void ClientSourceRules()
    {
        var root = RepositoryRoot();
        string Read(string path) => File.ReadAllText(Path.Combine(root, path));
        var window = Read("src/MessageLink.App/GoogleSignInWindow.cs");
        Check(!File.Exists(Path.Combine(root, "src/MessageLink.App/MainWindow.GoogleSignIn.cs")), "the main window opens a Google sign-in again");
        Check(window.Contains("collectProfileCookies ? await CollectProfileCookiesAsync(sender) : null", StringComparison.Ordinal)
            && window.Contains("bool collectProfileCookies = false", StringComparison.Ordinal) && Regex.Matches(window, "CookieManager\\.GetCookiesAsync\\(\"\"\\)").Count == 1
            && Regex.Matches(window, "CollectProfileCookiesAsync\\(").Count == 2, "the jar is read somewhere else, or without being asked");
        // Only counts and fixed words are logged from it.
        Check(Regex.Matches(window, "GoogleMessagesLog\\.Write\\(\\$?\"sign_in profile_cookies[^\"]*\"\\)").Count == 2 && !window.Contains("ProfileCookies.Value", StringComparison.Ordinal));
        Check(!Read("src/MessageLink.App/GoogleVoiceSignInWindow.cs").Contains("ProfileCookies", StringComparison.Ordinal));
        // ProtocolMode.IsLocal is every run with a server: only the invented conversations have none.
        Check(ProtocolMode.Choose(null, Path.GetTempPath(), sample: true).Mode != HostingMode.Local && ProtocolMode.Choose("local", Path.GetTempPath(), isRealData: _ => false).Mode == HostingMode.Local);
        Console.WriteLine("PASS The sign-in window collects the browser's other Google cookies only when it is asked, and the main window asks only as a client of a server, never for invented conversations");
    }

    // No sign-in browser is created with Device Bound Session Credentials off (Google then issues no timestamp
    // cookie); the rts word stays as a log aid.
    private static void SignInIsNeverBoundOff()
    {
        var withRts = GoogleProfileCookieRules.Select(Jar().Append(Browser("__Secure-1PSIDRTS", ".google.com", value: "rts-synthetic-secret")));
        var without = GoogleProfileCookieRules.Select(Jar());
        Check(GoogleSignInBinding.RtsWord(withRts) == "rts=yes" && GoogleSignInBinding.RtsWord(without) == "rts=no" && !GoogleSignInBinding.RtsWord(withRts).Contains("secret"), "the rts word");
        var root = RepositoryRoot();
        string Read(string path) => File.ReadAllText(Path.Combine(root, path));
        var window = Read("src/MessageLink.App/GoogleSignInWindow.cs");
        Check(!window.Contains("AdditionalBrowserArguments", StringComparison.Ordinal) && Regex.Matches(window, Regex.Escape("CoreWebView2Environment.CreateWithOptionsAsync(null, profile.Path, new CoreWebView2EnvironmentOptions())")).Count == 1,
            "the environment is not the plain one");
        var binding = Read("src/MessageLink.Backends/Services/GoogleMessages/GoogleSignInBinding.cs");
        Check(!binding.Contains("disable-features", StringComparison.Ordinal) && !binding.Contains("DisabledFeatures", StringComparison.Ordinal) && !binding.Contains("binding=off", StringComparison.Ordinal), "the binding class carries the switches");
        Check(window.Contains("GoogleMessagesLog.Write(\"sign_in \" + GoogleSignInBinding.RtsWord(taken));", StringComparison.Ordinal), "the rts word is not logged");
        foreach (var other in new[] { "GoogleVoiceSignInWindow.cs", "MessengerSignInWindow.cs" })
            Check(!Read("src/MessageLink.App/" + other).Contains("AdditionalBrowserArguments", StringComparison.Ordinal), other);
        Console.WriteLine("PASS No sign-in browser is created with Device Bound Session Credentials off: every sign-in window, a hand-over to a server included, has the plain environment; the rts word is still logged");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at GoogleProfileCookieChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
