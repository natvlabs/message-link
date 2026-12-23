using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using MessageLink.Protocol;

namespace MessageLink.Server.Network;

// The page's paths. Each section declares its own once (Route): the methods it takes, how large a signed-in browser's
// form may be, whether each step it does asks for the password again (PasswordRule), what answers it, whether the part of
// the server it needs is there, and which entry of the page's list it lights. What the door serves, the 405s, the form's
// size, the password drawn on a form and checked on what it sends, and the dispatch all come from that one table;
// ServerPageChecks holds every path's facts.
internal sealed partial class ServerPage
{
    [Flags]
    internal enum Verbs { Get = 1, Post = 2, Both = Get | Post }

    // When a path is answered: a picture or the font before anything else, needing no sign-in (Asset); before the
    // sign-in is asked for (Open); or signed in.
    internal enum Stage { Asset, Open, SignedIn }

    /// <summary>One request on its way to its route's answer: the form (a POST's, else null), the sign-in's form token
    /// (empty before a sign-in) and the section a link asked to go to.</summary>
    private readonly record struct Call(HttpContext Context, string Path, IFormCollection? Form, string Token, string? Session, string? Section)
    {
        public HttpRequest Request => Context.Request;
        public HttpResponse Response => Context.Response;
        public bool Post => Form is not null;
        /// <summary>What a POST's form does, found once by the dispatch: what answers it goes by this, never by the
        /// form's button.</summary>
        public PageStep Step => StepOf(Context);
        // A value from the form on a POST, from the query on a GET.
        public string Field(string name) => (Post ? Form![name] : Request.Query[name]).ToString();
    }

    /// <summary>One thing a path's form does: its button's word (<c>do</c>; "" on a path that does one thing) and what
    /// it asks for.</summary>
    private sealed record PageStep(string Button, PasswordRule Rule);

    /// <summary>One path of the page. It takes a form only when made with what that form's steps ask for, so no step can
    /// be added without saying so.</summary>
    private sealed record Route
    {
        /// <summary>A path that only shows something.</summary>
        public Route(string path, Func<ServerPage, Call, Task> answer) => (Path, Answer) = (path, answer);

        /// <summary>A path whose form does one thing.</summary>
        public Route(string path, PasswordRule step, Func<ServerPage, Call, Task> answer) : this(path, answer) => Steps = Table([new("", step)]);

        /// <summary>A path whose form does what its button says (<c>do</c>): any other button does nothing.</summary>
        public Route(string path, IReadOnlyDictionary<string, PasswordRule> steps, Func<ServerPage, Call, Task> answer) : this(path, answer) => Steps = Table(steps.Select(step => new PageStep(step.Key, step.Value)));

        private static FrozenDictionary<string, PageStep> Table(IEnumerable<PageStep> steps) => steps.ToFrozenDictionary(step => step.Button, StringComparer.Ordinal);

        public string Path { get; }
        /// <summary>What answers it, once the method, the form and the sign-in are through.</summary>
        public Func<ServerPage, Call, Task> Answer { get; }
        /// <summary>What its form can do, by its button (`do`; "" when it does one thing); null for one that takes no
        /// form.</summary>
        public FrozenDictionary<string, PageStep>? Steps { get; }
        /// <summary>It takes a form alone, with nothing to show at its address.</summary>
        public bool PostOnly { get; init; }
        /// <summary>The methods it takes; any other is answered 405 before a form is read.</summary>
        public Verbs Verbs => Steps is null ? Verbs.Get : PostOnly ? Verbs.Post : Verbs.Both;
        public Stage Stage { get; init; } = Stage.SignedIn;
        /// <summary>The most a signed-in browser's form may send here; anyone else's is held to
        /// <see cref="MaxBody"/>.</summary>
        public int Body { get; init; } = MaxBody;
        /// <summary>Whether the part of the server it needs is there; when not, it goes to the front page.</summary>
        public Func<ServerPage, bool>? Present { get; init; }
        /// <summary>The entry of the page's list it keeps lit.</summary>
        public string Place { get; init; } = "/";

        public bool Takes(bool get) => (Verbs & (get ? Verbs.Get : Verbs.Post)) != 0;

        /// <summary>The step a form with <paramref name="buttons"/> does; null unless it names exactly one of the
        /// path's (a path with one step needs no name).</summary>
        public PageStep? Step(Microsoft.Extensions.Primitives.StringValues buttons) =>
            Steps is null ? null : Steps.GetValueOrDefault("") ?? (buttons is [{ } button] ? Steps.GetValueOrDefault(button) : null);
    }

    private static readonly Lazy<FrozenDictionary<string, Route>> Routes = new(() =>
        new[] { CoreRoutes, LogRoutes, JoinRoutes, PushRoutes, ManageRoutes, BackupRoutes, SetupRoutes, TailnetRoutes, DesktopRoutes, SignInRoutes, HermesRoutes,
            HermesFileRoutes, ReportRoutes, AddRoutes, ThemeRoutes }
        .SelectMany(section => section).ToFrozenDictionary(route => route.Path, StringComparer.Ordinal));

    /// <summary>Whether a request is one of the page's (any other path stays the door's 404).</summary>
    public static bool Serves(string? path) => path is not null && Routes.Value.ContainsKey(path);

    /// <summary>What every step of the page asks for, by its path and its form's button, for the checks.</summary>
    internal static IEnumerable<(string Path, string Button, PasswordRule Rule)> StepRules =>
        Routes.Value.Values.SelectMany(route => (route.Steps ?? FrozenDictionary<string, PageStep>.Empty).Values.Select(step => (route.Path, step.Button, step.Rule)));

    // What the form that posts to `action` (its query aside) with `button` asks for.
    private static PasswordRule RuleAt(string action, string? button)
    {
        var path = action.IndexOf('?') is var query and >= 0 ? action[..query] : action;
        return Routes.Value.GetValueOrDefault(path)?.Step(button)?.Rule ?? throw new InvalidOperationException("no_such_step");
    }

    // What the form being answered does: found once, by the dispatch, so what answers it and what checks its password
    // can't take it for another.
    private const string StepItem = "page-step";

    private static PageStep StepOf(HttpContext context) => context.Items[StepItem] as PageStep ?? throw new InvalidOperationException("no_step");

    /// <summary>Every path's facts, for the checks: its methods, stage, form size, whether it can be absent, and its
    /// entry.</summary>
    internal static IEnumerable<(string Path, Verbs Verbs, Stage Stage, int Body, bool Optional, string Place)> RouteFacts =>
        Routes.Value.Values.Select(route => (route.Path, route.Verbs, route.Stage, route.Body, route.Present is not null, route.Place));

    // For the checks: told the path of each route a request reached, before its answer runs.
    private Action<string>? Answering => parts.Answering;

    // Which entry a path belongs to: a page under one of them (the tailnet's steps, a backup's restore) keeps its entry
    // lit.
    private static string Place(string path) => Routes.Value.TryGetValue(path, out var route) ? route.Place : "/";

    private static IEnumerable<Route> CoreRoutes =>
    [
        new(LogoPath, (page, call) => AssetAsync(call.Context, Logo.Value, "image/png", "max-age=86400")) { Stage = Stage.Asset },
        new(PicturesPath, (page, call) => AssetAsync(call.Context, Pictures.Value, "image/png", "max-age=86400")) { Stage = Stage.Asset },
        new(FontPath, (page, call) => AssetAsync(call.Context, Font.Value, "font/woff2", "max-age=31536000, immutable")) { Stage = Stage.Asset },
        new("/login", PasswordRule.EveryTime("sign_in"), (page, call) => page.LoginAsync(call)) { Stage = Stage.Open },
        new("/", (page, call) => page.HomeAsync(call)),
        new("/logout", PasswordRule.None("ends every sign-in and gives none"), (page, call) =>
        {
            var kept = page.SignOutEverywhere();
            call.Response.Cookies.Delete(CookieName, Cookie(DateTimeOffset.UnixEpoch));
            Redirect(call.Response, kept ? "/login" : "/login?signed_out=unsaved");
            return Task.CompletedTask;
        }) { PostOnly = true },
        new("/pair", PasswordRule.EveryTime("pair"), (page, call) => page.PairAsync(call)),
        new("/devices/details", (page, call) => page.DeviceDetailsAsync(call.Context, call.Request.Query["id"].ToString())),
        new("/devices/remove", PasswordRule.UnlessRecent("remove"), (page, call) => page.RemoveDeviceAsync(call.Context, call.Field("id"), call.Form, call.Token)),
        new("/devices/rename", PasswordRule.None("a new name gives nobody anything"), (page, call) => page.RenameDeviceAsync(call.Context, call.Field("id"), call.Form, call.Token)),
        new("/accounts/voice-links", PasswordRule.None("a switch for an account already here"), (page, call) => page.SetVoiceLinksAsync(call)) { PostOnly = true },
        new("/accounts/remove", PasswordRule.UnlessRecent("remove_account"), (page, call) => page.RemoveAccountAsync(call.Context, call.Field("id"), call.Form, call.Token)),
        new("/mirror", PasswordRule.None("the check the server makes by itself every half hour"), (page, call) => page.MirrorAsync(call)) { PostOnly = true, Place = "/manage/sync" },
    ];

    private static async Task AssetAsync(HttpContext context, byte[] bytes, string type, string cache)
    {
        var response = context.Response;
        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = type;
        response.Headers.CacheControl = cache;
        response.ContentLength = bytes.Length;
        await response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>Answers one request of the page, and closes its connection.</summary>
    public async Task HandleAsync(HttpContext context, bool draining)
    {
        var request = context.Request;
        var response = context.Response;
        Secure(response);
        if (draining)
        {
            await PlainAsync(context, StatusCodes.Status503ServiceUnavailable, "The server is stopping.").ConfigureAwait(false);
            return;
        }
        var path = request.Path.Value;
        var route = path is null ? null : Routes.Value.GetValueOrDefault(path);
        var get = HttpMethods.IsGet(request.Method);
        var post = HttpMethods.IsPost(request.Method);
        if (get && route is { Stage: Stage.Asset })
        {
            Answering?.Invoke(route.Path);
            await route.Answer(this, new(context, route.Path, null, "", null, null)).ConfigureAwait(false);
            return;
        }
        if (!get && !post || route is not null && !route.Takes(get))
        {
            await PlainAsync(context, StatusCodes.Status405MethodNotAllowed, "There's nothing at this address.").ConfigureAwait(false);
            return;
        }
        // A form comes from this page or not at all: its own origin (which a browser always names on a POST), and no
        // larger than a form. Read from the cookie alone, before any body: the upload's larger limit is for a signed-in
        // browser only, so nobody else can hold one of the door's places for minutes dripping 64 KiB.
        var session = Session(request);
        IFormCollection? form = null;
        if (post)
        {
            if (!SameOrigin(request))
            {
                await PlainAsync(context, StatusCodes.Status403Forbidden, "That request came from another website, so the server ignored it.").ConfigureAwait(false);
                return;
            }
            // The notifications form carries files; the restore's review of the devices, with a box for each, and the
            // Hermes forms are larger than a form of one button.
            var most = session is not null && route is not null ? route.Body : MaxBody;
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = most;
            if (!request.HasFormContentType || request.ContentLength is not { } length || length < 0 || length > most)
            {
                await PlainAsync(context, StatusCodes.Status400BadRequest, "The server couldn't read that form. Go back and try again.").ConfigureAwait(false);
                return;
            }
            try { form = await request.ReadFormAsync(context.RequestAborted).ConfigureAwait(false); }
            catch (Exception failure) when (failure is InvalidDataException or IOException or BadHttpRequestException)
            {
                await PlainAsync(context, StatusCodes.Status400BadRequest, "The server couldn't read that form. Go back and try again.").ConfigureAwait(false);
                return;
            }
        }

        // The server's first run (ServerPage.Setup.cs): until a password is chosen, the setup screen is all the page
        // shows.
        if (settingUp)
        {
            await FirstRunAsync(context, path, form).ConfigureAwait(false);
            return;
        }

        // A link to a place on the page (`/?section=storage`) goes there once signed in; the sign-in form carries the
        // section along, so it survives it.
        var section = Section((post ? form!["section"] : request.Query["section"]).ToString());
        if (route is { Stage: Stage.Open })
        {
            if (post) context.Items[StepItem] = route.Step(form!["do"]);
            Answering?.Invoke(route.Path);
            await route.Answer(this, new(context, route.Path, form, "", session, section)).ConfigureAwait(false);
            return;
        }
        if (session is null)
        {
            // A form without a sign-in does nothing; a page asks for one.
            if (post) await PlainAsync(context, StatusCodes.Status403Forbidden, "Sign in first.").ConfigureAwait(false);
            else Redirect(response, path == "/" && section is not null ? "/login?section=" + section : "/login");
            return;
        }
        if (get && path == "/" && section is not null)
        {
            Redirect(response, SectionPath(section));
            return;
        }
        if (post && !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(form!["form"].ToString()), Encoding.ASCII.GetBytes(FormToken(session))))
        {
            await PlainAsync(context, StatusCodes.Status403Forbidden, "That form is out of date. Go back, reload the page and try again.").ConfigureAwait(false);
            return;
        }
        var token = FormToken(session);
        context.Items[NavItem] = Nav(path ?? "/", token);
        var call = new Call(context, path ?? "/", form, token, session, section);
        if (route is null)
        {
            await HomeAsync(call).ConfigureAwait(false);
            return;
        }
        Answering?.Invoke(route.Path);
        if (route.Present?.Invoke(this) == false)
        {
            Redirect(response, "/");
            return;
        }
        // A place of the page's list, opened: setup is finished, or was left for it. What setup leads through is none
        // of them.
        if (get && route.Path == route.Place) passwordAgain.SetupOver(session);
        if (post)
        {
            // A form that names none of its path's steps, or more than one, does nothing.
            if (route.Step(form!["do"]) is not { } step)
            {
                Redirect(response, "/");
                return;
            }
            context.Items[StepItem] = step;
        }
        await route.Answer(this, call).ConfigureAwait(false);
    }

    private async Task HomeAsync(Call call)
    {
        var home = await HomeBodyAsync(call.Request, call.Token, call.Request.Query["done"].ToString(), call.Context.RequestAborted).ConfigureAwait(false);
        await PageAsync(call.Context, StatusCodes.Status200OK, SiteName, home.Body, home.Refresh, home.RefreshTo).ConfigureAwait(false);
    }

    private async Task LoginAsync(Call call)
    {
        var (context, section) = (call.Context, call.Section);
        if (call.Session is not null)
        {
            // Message Link opening the page again in a window already signed in: its new code is spent all the same, so
            // the address left in the window's history is dead.
            SpendOnce(context);
            Redirect(call.Response, SectionPath(section));
            return;
        }
        if (!call.Post)
        {
            // Message Link opening its own server's page on this PC (ServerPage.Desktop.cs).
            if (TryOnceSignIn(context)) return;
            // A sign-out the server could not keep is said, so the server's owner knows a restart would undo it.
            var unsaved = call.Request.Query["signed_out"] == "unsaved" ? "Signed out, but the server couldn't save it, so starting the server again would undo it." + (OnceSignIn is null ? " Change the password to sign every browser out for good." : "") : null;
            await PageAsync(context, StatusCodes.Status200OK, "Sign in", SignInBody(context, unsaved, section)).ConfigureAwait(false);
            return;
        }
        await SignInAsync(context, call.Form!, section).ConfigureAwait(false);
    }

    private async Task MirrorAsync(Call call)
    {
        // Reads each service's most recently active conversations again, as the walk does every half hour: nothing is
        // sent or marked read.
        if (history is not null)
            try { await history.MirrorAsync(new HistoryMirrorParams(Start: true), call.Context.RequestAborted).ConfigureAwait(false); }
            catch (Exception failure) when (failure is not OperationCanceledException) { log($"server page mirror failed type={failure.GetType().Name}"); }
        Redirect(call.Response, "/manage/sync?done=mirror");
    }
}
