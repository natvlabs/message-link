using System.Text.RegularExpressions;

// Whether Google gives a sign-in browser the timestamp cookie Google Messages needs. The browser is WebView2, so what is
// read is how the windows create it.
internal static class GoogleProfileCookieChecks
{
    public static void Run() => SignInIsNeverBoundOff();

    // No sign-in browser is created with Device Bound Session Credentials off (Google then issues no timestamp cookie).
    private static void SignInIsNeverBoundOff()
    {
        var root = RepositoryRoot();
        string Read(string name) => File.ReadAllText(Path.Combine(root, "src", "MessageLink.App", name));
        Check(Regex.Matches(Read("GoogleSignInWindow.cs"), Regex.Escape("CoreWebView2Environment.CreateWithOptionsAsync(null, profile.Path, new CoreWebView2EnvironmentOptions())")).Count == 1,
            "the environment is not the plain one");
        foreach (var name in new[] { "GoogleSignInWindow.cs", "GoogleVoiceSignInWindow.cs", "MessengerSignInWindow.cs" })
            Check(!Read(name).Contains("AdditionalBrowserArguments", StringComparison.Ordinal) && !Read(name).Contains("disable-features", StringComparison.Ordinal), name);
        Console.WriteLine("PASS No sign-in browser is created with Device Bound Session Credentials off: every sign-in window has the plain environment");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at GoogleProfileCookieChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
