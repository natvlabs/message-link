using System.Net;
using System.Text.RegularExpressions;
using MessageLink.Server.Backup;
using MessageLink.Server.Network;

// What a sign-in's cookie gives by itself. A cookie is kept to a host, not to a port, so another HTTPS service on the
// server's address is sent it: with that and the form token any page shows, but not the password, none of the steps
// that hand over the server's backups, its Tailscale sign-in or its browser may go ahead, and nothing sent without the
// password makes the last one typed count for longer. The person who typed it is asked at most once for one choice.
internal static partial class ServerPageChecks
{
    private static readonly TimeSpan Grace = TimeSpan.FromMinutes(10);
    private const string TailnetLogin = "https://login.tailscale.com/a/0123abcd";

    private static async Task CopiedCookieAsync()
    {
        // Every broken promise is said, not only the first.
        var broken = new List<string>();
        void Hold(bool held, string what) { if (!held) broken.Add(what); }
        await GraceNotRenewedAsync(Hold);
        await BackupsByCookieAsync(Hold);
        await TailnetByCookieAsync(Hold);
        Check(broken.Count == 0, string.Join(" | ", broken));
        Console.WriteLine("PASS A sign-in's cookie alone can't choose where backups go or their password, reach a file server, connect Tailscale, see its sign-in link or sign it out, and a step that needed no password doesn't make the last one count for longer; one choice asks its person once");
    }

    private static bool AsksServerPassword(string html) => html.Contains("autocomplete=\"current-password\"", StringComparison.Ordinal);

    // The hidden fields of the form on a page that posts to `action`, as its button sends them.
    private static Dictionary<string, string> FormOf(string html, string action) =>
        Regex.Matches(Regex.Match(html, "<form method=\"post\" action=\"" + Regex.Escape(action) + "\"(?: class=\"[^\"]*\")?>.*?</form>", RegexOptions.Singleline).Value, "<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\">")
            .ToDictionary(match => match.Groups[1].Value, match => WebUtility.HtmlDecode(match.Groups[2].Value));

    // A step taken as given inside the grace leaves its end where the password put it.
    private static async Task GraceNotRenewedAsync(Action<bool, string> hold)
    {
        const string voice = "/accounts/remove";
        var admin = new Admin { Removal = (_, _) => new MessageLink.Protocol.AccountRemoved(true) };
        await using var site = await Site.StartAsync(Password, passwordGrace: Grace, admin: admin);
        var (cookie, token) = await SignedInAsync(site);
        var id = MessageLink.Protocol.ServerAccountProviders.Instagram;
        site.Clock.Now += Grace - TimeSpan.FromMinutes(1);
        var (given, _) = await site.PostAsync(voice, new Dictionary<string, string> { ["form"] = token, ["id"] = id, ["password"] = "" }, cookie);
        hold(given.StatusCode == HttpStatusCode.SeeOther && admin.Removed.Count == 1, "a step inside the grace asked: " + given.StatusCode);
        site.Clock.Now += TimeSpan.FromMinutes(2);
        hold(AsksServerPassword((await site.GetAsync(voice + "?id=" + id, cookie)).Body), "a step that typed nothing made the grace longer");
    }

    private static async Task BackupsByCookieAsync(Action<bool, string> hold)
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-page-cookie-" + Guid.NewGuid().ToString("N"));
        var paths = new ServerBackupPaths(Path.Combine(root, "server-data"), Path.Combine(root, "server-keys"));
        var chosen = Path.Combine(root, "chosen");
        Directory.CreateDirectory(paths.Data);
        Directory.CreateDirectory(chosen);
        // Its own clock, so a share that didn't answer never makes the next sign-in wait here.
        var serviceClock = new ManualClock(new(2026, 10, 13, 12, 0, 0, TimeSpan.Zero));
        var fileServer = new MadeUpFileServer();
        var service = new ServerBackupService(paths, new StateImportChecks.Protector(), null, null, "9.9.9", _ => { }, serviceClock) { FileServer = fileServer };
        try
        {
            await using var site = await Site.StartAsync(Password, passwordGrace: Grace, backups: new ServerPageBackups(service, _ => Task.FromResult(0), () => Task.FromResult((0, 0, false)), _ => false));
            var (cookie, token) = await SignedInAsync(site);
            async Task<(HttpResponseMessage Response, string Body, string To)> Post(string path, params (string Name, string Value)[] fields)
            {
                var (response, body) = await site.PostAsync(path, fields.Append(("form", token)).ToDictionary(field => field.Item1, field => field.Item2), cookie);
                return (response, body, response.Headers.Location?.OriginalString ?? "");
            }
            var signIn = new[] { ("do", "sign_in"), ("server", "127.0.0.1"), ("user", "me"), ("domain", ""), ("share_password", "share secret") };

            // Inside the grace: the password is asked all the same, and nothing changes without it.
            var folder = await Post("/backups", ("do", "folder"), ("folder", chosen));
            hold(folder.Response.StatusCode == HttpStatusCode.Unauthorized && service.Folder is null, "backups moved to a folder: " + folder.Response.StatusCode);
            hold(AsksServerPassword(folder.Body) && !folder.Body.Contains("Enter the server password.", StringComparison.Ordinal) && FormOf(folder.Body, "/backups") is { } kept
                && kept.GetValueOrDefault("do") == "folder" && kept.GetValueOrDefault("folder") == chosen, "the question about a folder doesn't carry the choice");
            var password = await Post("/backups/password", ("backup", "backup password"), ("again", "backup password"), ("password", ""));
            hold(password.Response.StatusCode == HttpStatusCode.Unauthorized && !service.HasPassword, "the backups' password was set: " + password.Response.StatusCode);
            // Connect takes the grace, and the choice made with it asks: once, however often the choice is tried.
            var connected = await Post("/backups/connect", signIn);
            var id = Regex.Match(connected.To, "id=([0-9a-f]{64})").Groups[1].Value;
            hold(id.Length == 64, "Connect inside the grace asked: " + connected.Response.StatusCode);
            var share = new[] { ("do", "share_held"), ("choice", id), ("share", "backups"), ("subfolder", "") };
            var moved = await Post("/backups", share);
            hold(moved.Response.StatusCode == HttpStatusCode.Unauthorized && fileServer.Opened == 0, "backups moved to a share: " + moved.Response.StatusCode);
            hold(FormOf(moved.Body, "/backups") is { } keptShare && share.All(field => keptShare.GetValueOrDefault(field.Item1) == field.Item2), "the question about a share doesn't carry the choice");
            var typedAt = site.Clock.Now;
            var typed = await Post("/backups", [.. share, ("password", Password)]);
            hold(typed.To.Contains("done=unavailable", StringComparison.Ordinal) && fileServer.Opened == 1, "the password typed didn't choose the share: " + typed.Response.StatusCode + " " + typed.To);
            serviceClock.Now += TimeSpan.FromSeconds(31);
            var retried = await Post("/backups", share);
            hold(retried.To.Contains("done=unavailable", StringComparison.Ordinal) && fileServer.Opened == 2, "trying the same share again asked again: " + retried.Response.StatusCode);

            // Past the grace: no file server is reached, no folder made and no schedule changed. A sign-in to a file
            // server held since inside it makes no folder there either.
            site.Clock.Now += Grace - TimeSpan.FromMinutes(2);
            var inside = Regex.Match((await Post("/backups/connect", signIn)).To, "id=([0-9a-f]{64})").Groups[1].Value;
            site.Clock.Now += TimeSpan.FromMinutes(3);
            var onShare = await Post("/backups/share", ("id", inside), ("share", "backups"), ("path", ""), ("name", "by cookie"));
            hold(inside.Length == 64 && onShare.Response.StatusCode == HttpStatusCode.Unauthorized && fileServer.Opened == 2, "a cookie made a folder on a share: " + onShare.Response.StatusCode + " " + onShare.To);
            serviceClock.Now += TimeSpan.FromSeconds(31);
            hold((await Post("/backups/connect", signIn)).Response.StatusCode == HttpStatusCode.Unauthorized, "a cookie signed in to a file server");
            var newFolder = await Post("/backups/browse", ("path", chosen), ("name", "by cookie"));
            hold(newFolder.Response.StatusCode == HttpStatusCode.Unauthorized && !Directory.Exists(Path.Combine(chosen, "by cookie")), "a cookie made a folder: " + newFolder.Response.StatusCode);
            var off = await Post("/backups", ("do", "off"));
            hold(off.Response.StatusCode == HttpStatusCode.Unauthorized && service.Settings.Enabled, "a cookie turned backups off: " + off.Response.StatusCode);
            hold((await Post("/backups", ("do", "made-up"))).To == "/", "a button the page doesn't have did something");
            foreach (var free in new[] { "now", "check", "cancel", "on", "test" })
                hold((await Post("/backups", ("do", free))).Response.StatusCode == HttpStatusCode.SeeOther, "asked for the password to " + free);
            // A grace that ends (or starts, in another tab) while a form is answered: a step let through without the
            // password never says it was typed.
            var ends = typedAt + Grace;
            for (var after = 0; after < 16; after++)
            {
                var reads = 0;
                site.Clock.OnRead = () => site.Clock.Now = ends + TimeSpan.FromMinutes(Interlocked.Increment(ref reads) <= after ? 1 : -1);
                var given = await Post("/backups/browse", ("path", chosen), ("name", "between"));
                site.Clock.OnRead = null;
                hold(!given.To.Contains("pass=", StringComparison.Ordinal), "a new folder made without the password said it was typed");
            }
            site.Clock.Now = ends + TimeSpan.FromMinutes(1);
            // A network path names a file server by itself, so opening one is reaching it.
            if (OperatingSystem.IsWindows())
                hold((await site.GetAsync("/backups/browse?path=" + Uri.EscapeDataString(@"\\127.0.0.1\made-up"), cookie)).Body.Contains("choose Network share", StringComparison.Ordinal), "a cookie opened a network path");

            // The password at Connect stands for the choice that follows, for the browser it was typed in.
            var fields = FormOf((await Post("/backups/connect", signIn)).Body, "/backups/connect");
            hold(!fields.ContainsValue("share secret") && !(await Post("/backups/connect", signIn)).Body.Contains("share secret", StringComparison.Ordinal), "the file server's password was put on a page");
            var again = await Post("/backups/connect", [.. signIn, ("password", Password)]);
            id = Regex.Match(again.To, "id=([0-9a-f]{64})").Groups[1].Value;
            site.Clock.Now += TimeSpan.FromMinutes(1);
            var once = await Post("/backups", ("do", "share_held"), ("choice", id), ("share", "backups"), ("subfolder", ""));
            hold(id.Length == 64 && once.To.Contains("done=unavailable", StringComparison.Ordinal), "choosing a share asked twice: " + once.Response.StatusCode);

            // It stands for that file server alone: not for another under the same id, and after a refusal only for the
            // same sign-in typed again.
            site.Clock.Now += TimeSpan.FromMinutes(5);
            serviceClock.Now += TimeSpan.FromSeconds(31);
            hold((await site.GetAsync("/backups/share?id=" + id, cookie)).Response.StatusCode == HttpStatusCode.OK, "the sign-in held was gone");
            site.Clock.Now += TimeSpan.FromMinutes(5);
            (string, string)[] elsewhere = [("id", id), ("do", "sign_in"), ("server", "192.0.2.1"), ("user", "me"), ("domain", ""), ("share_password", "share secret")];
            hold((await Post("/backups/connect", elsewhere)).Response.StatusCode == HttpStatusCode.Unauthorized, "the password typed for one file server opened another");
            async Task<string> RefusedAsync()
            {
                serviceClock.Now += TimeSpan.FromSeconds(31);
                var wrong = await Post("/backups/connect", ("do", "sign_in"), ("server", "127.0.0.1"), ("user", "me"), ("domain", ""), ("share_password", "wrong"), ("password", Password));
                site.Clock.Now += TimeSpan.FromMinutes(1);
                var back = (await site.GetAsync(wrong.To.Length > 0 ? wrong.To : "/", cookie)).Response.Headers.Location?.OriginalString ?? "";
                hold(back.Contains("done=auth", StringComparison.Ordinal), "a refused sign-in: " + back);
                site.Clock.Now += Grace - TimeSpan.FromSeconds(30);
                serviceClock.Now += TimeSpan.FromSeconds(31);
                return Regex.Match(back, "id=([0-9a-f]{64})").Groups[1].Value;
            }
            elsewhere[0] = ("id", await RefusedAsync());
            hold((await Post("/backups/connect", elsewhere)).Response.StatusCode == HttpStatusCode.Unauthorized, "the password typed for a refused file server opened another");
            var retry = await Post("/backups/connect", [("id", await RefusedAsync()), .. signIn]);
            id = Regex.Match(retry.To, "id=([0-9a-f]{64})").Groups[1].Value;
            hold(id.Length == 64 && (await Post("/backups", ("do", "share_held"), ("choice", id), ("share", "backups"), ("subfolder", ""))).To.Contains("done=unavailable", StringComparison.Ordinal), "the same sign-in typed again was asked again: " + retry.Response.StatusCode);

            // So does the password typed for a new folder, for the folder chosen next.
            site.Clock.Now += Grace + TimeSpan.FromMinutes(1);
            serviceClock.Now += TimeSpan.FromSeconds(31);
            var made = await Post("/backups/browse", ("path", chosen), ("name", "typed"), ("password", Password));
            var opened = (await site.GetAsync(made.To.Length > 0 ? made.To : "/", cookie)).Body;
            var use = FormOf(opened, "/backups");
            hold(Directory.Exists(Path.Combine(chosen, "typed")) && use.GetValueOrDefault("folder") == Path.Combine(chosen, "typed"), "the new folder didn't open");
            var used = await Post("/backups", [.. use.Where(field => field.Key != "form").Select(field => (field.Key, field.Value)), ("do", "folder")]);
            hold(used.To.Contains("done=backup_folder#", StringComparison.Ordinal) && service.Folder == Path.Combine(chosen, "typed"), "choosing a folder asked twice: " + used.Response.StatusCode + " " + used.To);
            // Chosen, it's done with: Back to that page, or a second tab of it, asks again.
            use["folder"] = chosen;
            hold((await Post("/backups", [.. use.Where(field => field.Key != "form").Select(field => (field.Key, field.Value)), ("do", "folder")])).Response.StatusCode == HttpStatusCode.Unauthorized && service.Folder != chosen,
                "the password typed for one choice made another");
            use = FormOf((await site.GetAsync((await Post("/backups/browse", ("path", chosen), ("name", "typed"), ("password", Password))).To, cookie)).Body, "/backups");
            // Another sign-in with that page's fields is asked: they stand for the browser that typed it alone.
            var (other, otherToken) = await SignedInAsync(site);
            use["form"] = otherToken;
            use["folder"] = chosen;
            use["do"] = "folder";
            hold((await site.PostAsync("/backups", use, other)).Response.StatusCode == HttpStatusCode.Unauthorized && service.Folder != chosen, "another browser used the password typed in this one");
            hold(!site.Lines.All.Any(line => line.Contains("secret", StringComparison.Ordinal) || line.Contains(root, StringComparison.Ordinal)), "a sign-in or a folder was logged");
        }
        finally { try { Directory.Delete(root, true); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { } }
    }

    private static async Task TailnetByCookieAsync(Action<bool, string> hold)
    {
        var board = new TailnetBoard(false);
        var turned = new List<bool>();
        var signedOut = 0;
        board.Turn = on => { turned.Add(on); board.SetEnabled(on); board.Set(new TailnetView("NeedsLogin", Login: TailnetLogin)); return true; };
        board.SignOut = () => { signedOut++; return true; };
        await using var site = await Site.StartAsync(Password, passwordGrace: Grace, tailnet: board);
        var (other, _) = await SignedInAsync(site);
        var (cookie, token) = await SignedInAsync(site);
        async Task<(HttpResponseMessage Response, string Body, string To)> Post(string path, params (string Name, string Value)[] fields)
        {
            var (response, body) = await site.PostAsync(path, fields.Append(("form", token)).ToDictionary(field => field.Item1, field => field.Item2), cookie);
            return (response, body, response.Headers.Location?.OriginalString ?? "");
        }
        static bool Shows(string body) => body.Contains(TailnetLogin, StringComparison.Ordinal) || body.Contains("aria-label=\"The sign-in link as a QR code\"", StringComparison.Ordinal);

        var on = await Post("/tailnet/turn", ("do", "on"));
        hold(on.Response.StatusCode == HttpStatusCode.Unauthorized && turned.Count == 0, "a cookie turned Tailscale on: " + on.Response.StatusCode);
        // Typed to turn it on, the password shows the sign-in link that follows too, and keeps showing it as the page
        // looks again; the same address in another browser shows none.
        turned.Clear();
        board.SetEnabled(false);
        var typed = await Post("/tailnet/turn", ("do", "on"), ("password", Password));
        var (_, waiting) = await site.GetAsync(typed.To.Length > 0 ? typed.To : "/", cookie);
        hold(turned.SequenceEqual([true]) && Shows(waiting), "the password typed to turn Tailscale on didn't show its sign-in link");
        hold(typed.To != "/manage/tailscale" && waiting.Contains("content=\"5;url=" + typed.To + "\"", StringComparison.Ordinal), "the page looks again without the link it showed");
        hold(!Shows((await site.GetAsync(typed.To, other)).Body), "another browser saw the link by its address");
        foreach (var path in new[] { "/manage/tailscale", "/welcome?step=tailscale", "/" })
            hold(!Shows((await site.GetAsync(path, cookie)).Body), "a cookie saw the sign-in link on " + path);
        // The page looking again doesn't make the password last: ten minutes after it was typed the link is gone.
        static string Next(string body) => WebUtility.HtmlDecode(Regex.Match(body, "content=\"\\d+;url=([^\"]+)\"").Groups[1].Value);
        var looking = typed.To;
        for (var i = 0; i < 4; i++)
        {
            site.Clock.Now += TimeSpan.FromMinutes(3);
            waiting = (await site.GetAsync(looking, cookie)).Body;
            hold(i == 3 || Shows(waiting), "the link went before its ten minutes");
            looking = Next(waiting);
        }
        hold(!Shows(waiting) && looking == "/manage/tailscale", "a page left open kept the sign-in link: " + looking);
        // Signed in, or turned off meanwhile, that sign-in is over: the address no longer carries the password, and a
        // later one shows nothing.
        foreach (var over in new Action[] { () => board.Set(new TailnetView("Running", Name: "messages-server", Address: "100.64.0.10")), () => board.Set(new TailnetView("NeedsMachineAuth")), () => board.SetEnabled(false) })
        {
            var given = await Post("/tailnet/link", ("password", Password));
            hold(Shows((await site.GetAsync(given.To, cookie)).Body), "the password didn't show the sign-in link");
            board.Set(new TailnetView("Starting"));
            hold(Next((await site.GetAsync(given.To, cookie)).Body) == given.To, "the link went while Tailscale was still starting");
            over();
            hold(!(await site.GetAsync(given.To, cookie)).Body.Contains("link=", StringComparison.Ordinal), "a finished sign-in left its password in the address");
            board.SetEnabled(true);
            board.Set(new TailnetView("NeedsLogin", Login: TailnetLogin));
            hold(!Shows((await site.GetAsync(given.To, cookie)).Body), "the password typed for one sign-in showed the next");
        }
        // Asked for by itself, from the card and from setup, which it goes back to.
        hold((await site.GetAsync("/manage/tailscale", cookie)).Body.Contains("action=\"/tailnet/link\"", StringComparison.Ordinal), "no way to the sign-in link");
        var link = await Post("/tailnet/link");
        hold(link.Response.StatusCode == HttpStatusCode.Unauthorized && !Shows(link.Body), "a cookie was given the sign-in link: " + link.Response.StatusCode);
        site.Clock.Now += PairingCodes.LongestWait;
        var shown = await Post("/tailnet/link", ("password", Password), ("from", "welcome"));
        hold(shown.To.StartsWith("/welcome?step=tailscale&link=", StringComparison.Ordinal) && Shows((await site.GetAsync(shown.To.Length > 0 ? shown.To : "/", cookie)).Body), "the password didn't show the sign-in link in setup");
        var leave = await Post("/tailnet/signout", ("password", ""));
        hold(leave.Response.StatusCode == HttpStatusCode.Unauthorized && signedOut == 0, "a cookie signed the server out of Tailscale: " + leave.Response.StatusCode);
        site.Clock.Now += Grace + TimeSpan.FromMinutes(1);
        turned.Clear();
        var off = await Post("/tailnet/turn", ("do", "off"));
        hold(off.Response.StatusCode == HttpStatusCode.Unauthorized && turned.Count == 0, "a cookie turned Tailscale off: " + off.Response.StatusCode);
        hold((await Post("/tailnet/turn", ("do", "made-up"))).To == "/" && turned.Count == 0, "a button the page doesn't have turned Tailscale off");
    }
}
