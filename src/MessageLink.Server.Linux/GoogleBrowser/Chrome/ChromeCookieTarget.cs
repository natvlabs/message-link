using MessageLink.App;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;

namespace MessageLink.Server.Linux;

/// <summary>
/// One service's cookies in Chrome's cookie store, from the same rules as the Windows app's: which cookies they may be,
/// the host each is accepted from, and what makes them a whole sign-in.
/// </summary>
internal sealed record ChromeCookieTarget(string Service, Func<string, string, string, string?> ReadCookie,
    Func<IReadOnlyDictionary<string, string>, bool> IsComplete, Func<string, string?> CookieDomain)
{
    /// <summary>
    /// The hosts Chrome's cookie store may hold this service's cookies under (<c>host_key</c>, each with and without
    /// the leading dot). Voice's two cookies that are not Google's own sit on the Voice page's host (<c>OSID</c>) and
    /// its API host (<c>COMPASS</c>).
    /// </summary>
    public string[] StoreHosts { get; init; } = ["google.com"];

    public static readonly ChromeCookieTarget Voice = new(GoogleSignInProfile.VoiceService, GoogleVoiceSignInRules.ReadCookie, GoogleVoiceSignInRules.IsComplete, GoogleVoiceSignInRules.CookieDomain)
    { StoreHosts = ["google.com", "voice.google.com", "clients6.google.com"] };

    public static readonly ChromeCookieTarget Messages = new(GoogleSignInProfile.MessagesService, GoogleSignInRules.ReadCookie,
        cookies => GoogleSignInRules.RequiredCookies.All(cookies.ContainsKey), MessagesCookieDomain)
    { StoreHosts = ["google.com", "messages.google.com"] };

    // The domain GoogleSignInRules.ReadCookie accepts each Messages cookie from.
    private static string? MessagesCookieDomain(string name) => GoogleSignInRules.CookieNames.Contains(name, StringComparer.Ordinal)
        ? name == "OSID" ? "messages.google.com" : "google.com"
        : null;
}
