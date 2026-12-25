using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Http;
using MessageLink.Protocol;

namespace MessageLink.Server.Network;

// Tailscale on the server's page: the door set up from here rather than from the container's log. Signing the server in
// (a button and the same link as a QR code, for signing in on a phone), signing in again when Tailscale signed it out,
// approving it, and a checklist of what is left, each line in plain words with a link to the exact page of Tailscale's
// admin console and a tick once the server sees it done: key expiry off for the server and each Message Link phone and
// PC, only the server's owner's devices reaching it, and Tailnet Lock when the tailnet uses it. "Fix it for me" does what
// the API can with an OAuth client the server's owner gives once (TailscaleAdmin); "Use another Tailscale account"
// signs the door out and forgets it. Whoever opens the sign-in link decides whose Tailscale network the server joins, so
// it shows only once the password was typed for it (TailnetChoice), and here and nowhere else.
internal sealed partial class ServerPage
{
    private const string TailscaleMachines = "https://login.tailscale.com/admin/machines";
    private const string TailscaleAccessControls = "https://login.tailscale.com/admin/acls/file";
    private const string TailscaleLock = "https://login.tailscale.com/admin/settings/tailnet-lock";
    private const string TailscaleDns = "https://login.tailscale.com/admin/dns";

    private const string TailnetLinkPath = "/tailnet/link";

    private static IEnumerable<Route> TailnetRoutes =>
    [
        new("/tailnet/turn", new Dictionary<string, PasswordRule>
        {
            ["on"] = PasswordRule.EveryTimeAfterSetup("tailnet_on"),
            ["off"] = PasswordRule.UnlessRecent("tailnet_off"),
        }, AnswerTailnet) { Place = "/manage/tailscale" },
        .. new[]
        {
            (Path: TailnetLinkPath, Step: PasswordRule.EveryTimeAfterSetup("tailnet_link")),
            (Path: "/tailnet/signout", Step: PasswordRule.EveryTimeAfterSetup("tailnet_sign_out")),
            (Path: "/tailnet/oauth", Step: PasswordRule.EveryTime("tailnet_oauth")),
            (Path: "/tailnet/oauth/remove", Step: PasswordRule.None("takes away what the client gave")),
            (Path: "/tailnet/fix", Step: PasswordRule.None("does only what the checklist names, with the client the password saved")),
        }.Select(route => new Route(route.Path, route.Step, AnswerTailnet) { Place = "/manage/tailscale" }),
    ];

    private static Task AnswerTailnet(ServerPage page, Call call) => page.TailnetAsync(call);

    // Signing the server in to Tailscale, as a choice over several pages (PasswordAgain.Pass): the password typed to
    // turn Tailscale on, sign it out or see the link shows the link on the card that follows and as that looks again.
    private const string TailnetChoice = "tailnet";

    // The pass this address of the card carries, while it stands: until the server is signed in, or Tailscale is turned
    // off meanwhile. The next sign-in asks again.
    private string? TailnetPass(HttpRequest request)
    {
        if (request.Query["link"].ToString() is not { Length: > 0 } pass || !passwordAgain.Passed(TailnetChoice, Session(request), pass)) return null;
        if (tailnet is { Enabled: true } board && board.Latest is not ({ Running: true } or { NeedsApproval: true })) return pass;
        passwordAgain.Spend(pass);
        return null;
    }

    // The card's address: in setup its screen there, with the pass the password gave when it was typed.
    private static string TailnetAt(string? pass, bool walkthrough = false, string? done = null) => walkthrough
        ? Address("/welcome", ("step", "tailscale"), ("done", done), ("link", pass))
        : Address("/manage/tailscale", ("done", done), ("link", pass));

    // Whether the page should look again soon: the door is starting, or waits to be signed in or approved.
    private bool TailnetWaiting => tailnet is { Enabled: true } board && board.Latest is not { Running: true };

    private static string? TailnetNotice(string done) => done switch
    {
        "tailnet_signed_out" => "The server signed out of Tailscale and forgot its machine there. Sign it in below with the account you want. The old machine stays in Tailscale's list until you remove it.",
        "tailnet_no_door" => "Tailscale isn't running on the server just now, so nothing was signed out. Try again in a minute.",
        "tailnet_oauth_saved" => "OAuth client saved. Choose Fix it for me to use it.",
        "tailnet_oauth_removed" => "The OAuth client was removed from the server. Delete it in Tailscale too if you no longer need it.",
        "tailnet_turn_failed" => "Tailscale couldn't be turned on or off just now, so nothing changed. Try again in a minute.",
        _ => null,
    };

    // The machine's own page in Tailscale's console, by its address.
    private static string MachinePage(string? address) => TailscaleMachines + (address is { Length: > 0 } ip ? "/" + Uri.EscapeDataString(ip) : "");

    // The card: how to turn the door on, its sign-in while it needs one, then what is done and what is left.
    // walkthrough: the setup's own screen, which shows only the account and what is left, and keeps its links inside
    // setup.
    private void TailnetCard(StringBuilder body, TailnetBoard board, string token, HttpContext context, bool walkthrough = false)
    {
        TailnetCardBody(body, board, token, context, walkthrough);
        // The page is the switch on every server: turning it off is offered under the card once it is on.
        if (board.Enabled && !walkthrough)
            body.Append("<p class=\"quiet\">").Append(Html(DesktopTrust ? "Tailscale runs inside Message Link Server on this PC." : "Tailscale runs inside this server.")).Append("</p>")
                .Append(TailnetTurnForm(token, on: false, walkthrough: false));
        // What Tailscale is and what it can see, on a screen of its own: this page reloads while it waits, which would
        // fold a <details> shut mid-read.
        body.Append("<section><div class=\"box\">").Append(Go("How remote access works", "What Tailscale is, and who can reach the server.", null,
            walkthrough ? "/manage/tailscale/about?from=welcome" : "/manage/tailscale/about", "How remote access works")).Append("</div></section>");
    }

    // For someone who has never heard of Tailscale: what it is, what it can and can't see, and who gets in. Plain
    // facts; the setup steps are the card's. Words like tailnet and WireGuard are left to Learn more. Built into
    // Message Link on the phone and on Windows alike.
    private static void TailnetAbout(StringBuilder body, bool walkthrough)
    {
        body.Append("<section>")
            .Append(Para("Tailscale joins your own devices into a private network, so your phone reaches this server from anywhere as if it were at home. Nothing on your home network is opened to the internet."))
            .Append(Para("Your devices encrypt everything they send each other, with keys that never leave them. Tailscale's servers only help them find each other and can't read what passes between them."))
            .Append(Para("Only devices signed in to your Tailscale account can reach the server, and each one still has to be added to the server before it sees your conversations."))
            .Append(Para("Tailscale is built into Message Link, so there's nothing else to install."))
            .Append("<p><a href=\"https://tailscale.com/kb/1151/what-is-tailscale\" target=\"_blank\" rel=\"noopener noreferrer\">Learn more</a></p>")
            .Append(TailnetBack(walkthrough)).Append("</section>");
    }

    // The way back to the card from a page of its own.
    private static string TailnetBack(bool walkthrough) =>
        "<p><a href=\"" + Html(TailnetAt(null, walkthrough)) + "\">" + (walkthrough ? "Back to setup" : "Back to Remote access") + "</a></p>";

    private static string TailnetTurnForm(string token, bool on, bool walkthrough) =>
        "<form method=\"post\" action=\"/tailnet/turn\"><input type=\"hidden\" name=\"form\" value=\"" + Html(token) + "\">" + (walkthrough ? FromSetupField : "") + "<button type=\"submit\" name=\"do\" value=\""
        + (on ? "on\">Turn on Tailscale" : "off\" class=\"quiet\">Turn off Tailscale") + "</button></form>";

    private void TailnetCardBody(StringBuilder body, TailnetBoard board, string token, HttpContext context, bool walkthrough)
    {
        if (!board.Enabled)
        {
            // A switch, here and now, on every server; Tailscale runs inside the server, with nothing else to install.
            body.Append("<section id=\"tailnet\"><h2>Away from home</h2>")
                .Append(Para(DesktopTrust
                    ? "Message Link on a phone or laptop reaches this PC's Message Link Server through Tailscale, so it works anywhere without opening this PC to the internet. "
                        + "Tailscale runs inside Message Link Server: there is nothing else to install. Once it is on, this page walks you through signing it in."
                    : "Message Link on a phone or laptop reaches this server through Tailscale, so it works anywhere without opening the server to the internet. "
                        + "Tailscale runs inside the server: there is nothing else to install. Once it is on, this page walks you through signing it in."))
                .Append(TailnetTurnForm(token, on: true, walkthrough))
                .Append("</section>");
            return;
        }
        var view = board.Latest;
        if (view is null)
        {
            body.Append("<section id=\"tailnet\"><h2>Tailscale</h2>").Append(Para("Starting Tailscale…")).Append("</section>");
            return;
        }
        body.Append(view.NeedsAttention ? "<section class=\"attention\" id=\"tailnet\">" : "<section id=\"tailnet\">").Append("<h2>Tailscale</h2>");
        if (view.State == "NeedsLogin")
        {
            SignInPart(body, view, !AsksPassword(context, TailnetLinkPath) || TailnetPass(context.Request) is not null, walkthrough);
            body.Append("</section>");
            return;
        }
        if (view.NeedsApproval)
        {
            body.Append("<div class=\"box\">").Append(Line(false, "Approve the server", "Your Tailscale network asks for each new machine to be approved. Open it in Tailscale and choose Approve.",
                Link(MachinePage(view.Address), "Open in Tailscale"))).Append("</div>");
            FixPart(body, token, walkthrough);
            body.Append("</section>");
            return;
        }
        if (!view.Running)
        {
            body.Append(Para(view.State == "Starting" ? "Connecting to Tailscale…" : "Tailscale isn't connected just now. The server keeps trying.")).Append("</section>");
            return;
        }
        var owned = !view.Tagged && view.Owner is { Length: > 0 } owner ? owner : null;
        // Signing in as someone else sits in the account's own line.
        var change = "<a class=\"button quiet\" href=\"/tailnet/signout" + (walkthrough ? "?from=welcome" : "") + "\" aria-label=\"Use another Tailscale account\">Change…</a>";
        if (walkthrough)
            // Setup shows only who it's signed in as; the name and address are for troubleshooting, on Remote access.
            body.Append("<div class=\"box\">").Append(Row(owned is null ? "Signed in" : "Signed in as " + owned, null, null, change)).Append("</div>");
        else
        {
            var name = view.Name is { Length: > 0 } n ? n : "messagelink-server";
            body.Append("<div class=\"sh\"><h2>This server</h2></div><div class=\"box\">").Append(CopyRow("Tailscale name", board.Port == NetworkEndpoint.DefaultPort ? name : $"{name}:{board.Port}"));
            // Labeled as Tailscale's console labels it, so a 100.x address isn't taken for one on the home network.
            if (view.Address is { Length: > 0 } address) body.Append(CopyRow("Tailscale IP", address));
            // The page on the tailnet's own name with Tailscale's certificate (the door's 443): no warning, and a
            // sign-in that name alone is sent.
            if (view.SecureAddress is { } secure)
                body.Append(Row("Secure address", "Opens this page with no certificate warning.", null, "<a class=\"button quiet\" href=\"" + Html(secure) + "\">Open</a>"));
            body.Append(Row("Tailscale account", owned, null, change));
            body.Append("</div>");
        }
        // Setup lists only what is left: a check that needs nothing is noise there.
        if (walkthrough && view.AllDone) { body.Append("</section>"); return; }

        var lines = new StringBuilder();
        void Done(string title) { if (!walkthrough) lines.Append(Line(true, title, null, null)); }
        if (view.Tagged) lines.Append(Line(false, "Tagged", "The server has a tag in Tailscale, so it can't tell which devices are yours. Your Tailscale access rules alone decide who can reach it.", null));

        // Tailscale's own advice for a server is key expiry off, so the button names that, and the page ticks it by
        // itself once Tailscale says so.
        if (view.ExpiryOff) Done("Server stays signed in");
        else if (view.Expiry is { } expiry)
            lines.Append(Line(false, "Keep the server signed in", $"Tailscale signs the server out{Until(expiry)} unless you turn that off. On the page that opens, choose Machine settings, then Disable key expiry. This page notices by itself.",
                Link(MachinePage(view.Address), "Open in Tailscale")));

        foreach (var phone in view.Phones ?? [])
        {
            if (phone.ExpiryOff) Done($"{phone.Name} stays signed in");
            else
                lines.Append(Line(false, $"Keep {phone.Name} signed in", $"Tailscale signs this {(phone.Pc ? "PC" : "phone")} out{Until(phone.Expiry)} unless you turn that off. On the page that opens, choose Machine settings, then Disable key expiry.",
                    Link(MachinePage(phone.Address), "Open in Tailscale")));
        }

        var rule = Html($"\"grants\": [\n  {{ \"src\": [\"{view.Owner ?? "you@example.com"}\"], \"dst\": [\"{view.Address ?? "100.x.y.z"}\"], \"ip\": [\"tcp:{board.Port}\", \"tcp:443\"] }}\n]");
        var pre = "<pre class=\"copy\">" + rule + "</pre>";
        var shown = "<details><summary>Show the rule</summary>" + pre + "</details>" + Link(TailscaleAccessControls, "Open access controls");
        switch (view.Rules)
        {
            case "yours": Done("Only your devices reach it"); break;
            case "open" when view.OnlyYours && walkthrough: break;
            case "open" when view.OnlyYours:
                // Nothing to do unless the network is ever shared, so the words wait behind the rule that would be
                // needed then.
                lines.Append(Line(true, "Only your devices reach it", null, "<details><summary>If you ever share your network</summary><p>Only your own devices are on your Tailscale network, so they're the only ones that can reach the server. "
                    + "If you ever share your network with someone, swap Tailscale's allow-everyone rule for this one.</p>" + pre + Link(TailscaleAccessControls, "Open access controls") + "</details>"));
                break;
            case "open":
                // The server's own check is the fence that matters; the rule is a second one.
                var who = view.Everyone ? "every device on your Tailscale network" : view.Others == 1 ? "1 device that isn't yours" : $"{view.Others} devices that aren't yours";
                lines.Append(Line(false, "Keep other devices out", $"The server already turns away devices that aren't yours, but your Tailscale access rules still let {who} reach it. For a second lock, swap the allow-everyone rule for the one below.", shown));
                break;
            case "none":
                lines.Append(Line(false, "Let your devices reach it", "Your access rules let no device reach the server, your phone included. Add this rule to your access controls.", shown));
                break;
            default: Done("Only your devices reach it"); break;
        }

        switch (view.Lock)
        {
            case "signed": Done("Trusted by Tailnet Lock"); break;
            case "unsigned":
                lines.Append(Line(false, "Sign it for Tailnet Lock", "Your network uses Tailnet Lock, so your devices can't reach the server until one of your signing devices signs it.",
                    view.NodeKey is { Length: > 0 } key
                        ? "<details><summary>Show the command</summary><span class=\"copy block\">tailscale lock sign " + Html(key) + "</span></details>" + Link(TailscaleLock, "Open Tailnet Lock")
                        : Link(TailscaleLock, "Open Tailnet Lock")));
                break;
        }
        // A certificate browsers trust, on the server's Tailscale name: optional, since it puts that name in public
        // certificate logs.
        if (view.Https == "off" && !walkthrough)
            lines.Append(Line(false, "Open this page without a warning", "Turn on HTTPS Certificates in Tailscale's DNS settings. Tailscale then lists this server's Tailscale name in public certificate logs.",
                Link(TailscaleDns, "Open DNS settings"), word: "Optional", warn: false));
        else if (view.Https == "on" && view.PageRules == "none" && !walkthrough)
            lines.Append(Line(false, "Let your browser reach the secure address", "Your access rules let no device reach the server's secure address. Add 443 to the rule's ports.",
                Link(TailscaleAccessControls, "Open access controls")));

        if (lines.Length > 0) body.Append(walkthrough ? "<div class=\"box\">" : "<div class=\"sh\"><h2>Checks</h2></div><div class=\"box\">").Append(lines).Append("</div>");
        if (walkthrough)
        {
            // Going on without it is fine; where it waits is said, so it isn't lost.
            if (!view.ExpiryOff && view.Expiry is not null) body.Append("<p class=\"quiet\">You can turn it off later from the server's page. It's on your list there.</p>");
        }
        // "Fix it for me" is offered on Remote access and with a phone's code, where it saves a step per device; not in
        // setup's first look at Tailscale. Fix it for me opens 443 too, so the secure address that only the rules keep
        // closed offers it as well.
        else if (!view.AllDone || view.Https == "on" && view.PageRules == "none") FixPart(body, token, walkthrough);
        body.Append("</section>");
    }

    // One check of the card: done says only that; to do says why, in amber, with what fixes it under it.
    private static string Line(bool done, string title, string? text, string? then, string word = "To do", bool warn = true)
    {
        var row = done ? Row(title, null, "Done", null) : Row(title, text, word, null, warn: warn);
        return then is null ? row : "<div class=\"line\">" + row + "<div class=\"more flat\">" + then + "</div></div>";
    }

    private static string CopyRow(string name, string value) => "<div class=\"row\"><div class=\"g\">" + Html(name) + "</div><span class=\"v copy\">" + Html(value) + "</span></div>";

    private static string Until(string? expiry) =>
        DateTimeOffset.TryParse(expiry, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? " on " + at.ToString("d MMM yyyy", CultureInfo.InvariantCulture) : "";

    // Signing in, or in again: the button, the same link as a QR code for a phone, and the word that it moves on by
    // itself. Without the password (`shown` false), the button leads to where it is typed.
    private static void SignInPart(StringBuilder body, TailnetView view, bool shown, bool walkthrough)
    {
        if (!view.NeedsLogin)
        {
            body.Append(Para(view.SignedOut ? "Tailscale signed the server out. Asking Tailscale for a new sign-in link…" : "Asking Tailscale for a sign-in link…"));
            return;
        }
        if (shown) body.Append("<div class=\"qr-card\"><div class=\"qr small\">").Append(QrCode.Encode(view.Login!).ToSvg(label: "The sign-in link as a QR code")).Append("</div><div class=\"grow\">");
        body.Append(view.SignedOut
            ? Para("Tailscale signed the server out, so your phone and laptop can't reach it away from home. Sign it in again with your Tailscale account.")
            // The phone and the PC sign in with "the Tailscale account your server uses" (android JoinScreen, the
            // Windows app's Server screen), so a second account here is the likeliest way to get it wrong.
            : Para("Sign the server in to Tailscale. Use the same Tailscale account you'll use on your phone and laptop. If you don't have one, signing in makes a free one."));
        if (!shown)
        {
            body.Append("<div class=\"btns\"><form method=\"get\" action=\"" + TailnetLinkPath + "\">").Append(walkthrough ? FromSetupField : "")
                .Append("<button type=\"submit\">").Append(view.SignedOut ? "Sign in again…" : "Sign in to Tailscale…").Append("</button></form></div>");
            return;
        }
        body.Append("<p><a class=\"button\" href=\"").Append(Html(view.Login)).Append("\" target=\"_blank\" rel=\"noopener noreferrer\">")
            .Append(view.SignedOut ? "Sign in again" : "Sign in to Tailscale").Append("</a></p>")
            .Append("<p class=\"quiet\">Or scan the code to sign in on your phone. This page moves on by itself once you're signed in. If Tailscale says your session expired, open Sign in to Tailscale in a private window.</p></div></div>");
    }

    // "Fix it for me": the OAuth client asked for once, then a button that does every step the API can.
    private void FixPart(StringBuilder body, string token, bool walkthrough)
    {
        if (tailscale is null) return;
        var before = walkthrough ? FromSetupField : "";
        body.Append("<div class=\"sh\"><h2>Fix it for me</h2></div><div class=\"box\">");
        if (!tailscale.Has)
            body.Append(Row("OAuth client", "Give the server one and it does the steps above for you: it keeps itself, your phones and your PCs signed in, approves them if your network asks, and adds the access rule. Signing for Tailnet Lock stays with you.", "Not added", null))
                .Append("</div><div class=\"btns\"><form method=\"get\" action=\"/tailnet/oauth\">" + before + "<button type=\"submit\" class=\"quiet\">Add an OAuth client…</button></form></div>");
        else
            body.Append(Row("OAuth client", null, "Saved", null))
                .Append("</div><div class=\"btns\">").Append(Form("/tailnet/fix", token, "Fix it for me", before: before)).Append(Form("/tailnet/oauth/remove", token, "Remove the OAuth client", quiet: true, before: before)).Append("</div>");
    }

    private async Task TailnetAsync(Call call)
    {
        var (context, form, token) = (call.Context, call.Form, call.Token);
        var post = form is not null;
        // Opened from setup, a step goes back there.
        var walkthrough = FromSetup(context.Request, form);
        var before = walkthrough ? FromSetupField : "";
        switch (call.Path)
        {
            // The server's switch (TailnetBoard.Turn): kept for the next start and applied now. A form of this page,
            // from a signed-in browser.
            case "/tailnet/turn" when post && tailnet?.Turn is { } turn:
            {
                var on = call.Step.Button == "on";
                var title = on ? "Turn on Tailscale" : "Turn off Tailscale";
                string Ask(string? problem) => AskBody(context, "/tailnet/turn", token,
                    on ? "Whoever signs the server in to Tailscale decides which devices can reach it" + AskedAgain(context, "/tailnet/turn", "on")
                        : "Turn off Tailscale? Your phones and laptops can't reach the server through it until it's on again.",
                    title, problem, before: before, does: call.Step.Button, cancel: TailnetAt(null, walkthrough));
                if (await PasswordAgainAsync(context, form!, title, Ask).ConfigureAwait(false) is not { } approval) return;
                var made = turn(on);
                log($"server page tailnet turn on={(on ? "yes" : "no")} outcome={(made ? "done" : "failed")}");
                Redirect(context.Response, made ? TailnetAt(on ? passwordAgain.Pass(TailnetChoice, approval) : null, walkthrough) : TailnetAt(null, walkthrough, "tailnet_turn_failed"));
                return;
            }
            case "/tailnet/turn":
                Redirect(context.Response, "/");
                return;
            // The sign-in link, asked for from the card: the password, then the card with it.
            case TailnetLinkPath:
            {
                if (!post && !AsksPassword(context, TailnetLinkPath))
                {
                    Redirect(context.Response, TailnetAt(null, walkthrough));
                    return;
                }
                const string title = "Sign in to Tailscale";
                string Ask(string? problem) => AskBody(context, TailnetLinkPath, token,
                    "Whoever signs the server in to Tailscale decides which devices can reach it" + AskedAgain(context, TailnetLinkPath),
                    "Continue", problem, before: before, cancel: TailnetAt(null, walkthrough));
                if (!post)
                {
                    await PageAsync(context, StatusCodes.Status200OK, title, Ask(null)).ConfigureAwait(false);
                    return;
                }
                if (await PasswordAgainAsync(context, form!, title, Ask).ConfigureAwait(false) is { } approval)
                    Redirect(context.Response, TailnetAt(passwordAgain.Pass(TailnetChoice, approval), walkthrough));
                return;
            }
            case "/tailnet/signout":
            {
                string Ask(string? problem) => AskBody(context, "/tailnet/signout", token,
                    "Sign the server out of Tailscale and forget its machine? Your phones and laptops can't reach it away from home until it's signed in again, with this account or another. "
                    + "Nothing else on the server changes.", "Sign out of Tailscale", problem, danger: true, before: before, cancel: walkthrough ? TailnetAt(null, walkthrough) : "/");
                if (!post)
                {
                    await PageAsync(context, StatusCodes.Status200OK, "Use another Tailscale account", Ask(null)).ConfigureAwait(false);
                    return;
                }
                // The sign-in that follows is what this is for, so the password typed here shows its link too.
                if (await PasswordAgainAsync(context, form!, "Use another Tailscale account", Ask).ConfigureAwait(false) is not { } approval) return;
                var asked = tailnet?.SignOut?.Invoke() == true;
                log($"server page tailnet sign_out outcome={(asked ? "asked" : "no_door")}");
                Redirect(context.Response, asked ? TailnetAt(passwordAgain.Pass(TailnetChoice, approval), walkthrough, "tailnet_signed_out") : TailnetAt(null, walkthrough, "tailnet_no_door"));
                return;
            }
            case "/tailnet/oauth" when tailscale is not null:
            {
                string Ask(string? problem)
                {
                    var page = new StringBuilder("<section>");
                    if (problem is not null) page.Append(Notice(problem));
                    page.Append(Para("Make an OAuth client in Tailscale and paste its ID and secret here once. The server keeps them sealed with its own keys, never in a backup, and you can remove them here at any time."))
                        .Append("<ol class=\"steps\"><li><a href=\"").Append(TailscaleAdmin.OAuthPage).Append("\" target=\"_blank\" rel=\"noopener noreferrer\">Open OAuth clients in Tailscale</a> and choose Generate OAuth client.</li>")
                        .Append("<li>Give it two scopes, both with Write: <strong>Devices: Core</strong> (to turn off key expiry and approve machines) and <strong>Policy File</strong> (to add the access rule).</li>")
                        .Append("<li>Choose Generate client, then copy the client ID and the secret. Tailscale shows the secret only once.</li></ol>")
                        .Append("<form method=\"post\" action=\"/tailnet/oauth\"><input type=\"hidden\" name=\"form\" value=\"").Append(Html(token)).Append("\">").Append(before)
                        .Append("<label for=\"client\">Client ID</label><input id=\"client\" name=\"client\" type=\"text\" autocomplete=\"off\" spellcheck=\"false\" required>")
                        .Append("<label for=\"secret\">Client secret</label><input id=\"secret\" name=\"secret\" type=\"password\" autocomplete=\"off\" required>")
                        .Append(PasswordAgainField(context, "/tailnet/oauth"))
                        .Append("<button type=\"submit\">Save</button><a class=\"cancel\" href=\"").Append(walkthrough ? Html(TailnetAt(null, walkthrough)) : "/").Append("\">Cancel</a></form>");
                    return page.Append("</section>").ToString();
                }
                const string title = "Tailscale OAuth client";
                if (!post)
                {
                    await PageAsync(context, StatusCodes.Status200OK, title, Ask(null)).ConfigureAwait(false);
                    return;
                }
                if (await PasswordAgainAsync(context, form!, title, Ask).ConfigureAwait(false) is null) return;
                var (client, secret) = (form!["client"].ToString(), form["secret"].ToString());
                if (!TailscaleAdmin.LooksRight(client, secret))
                {
                    await PageAsync(context, StatusCodes.Status400BadRequest, title, Ask("That doesn't look like an OAuth client. The secret begins with tskey-client-.")).ConfigureAwait(false);
                    return;
                }
                if (!await tailscale.SaveAsync(client, secret).ConfigureAwait(false))
                {
                    await PageAsync(context, StatusCodes.Status500InternalServerError, title, Ask("The server couldn't save it. Try again.")).ConfigureAwait(false);
                    return;
                }
                Redirect(context.Response, TailnetAt(null, walkthrough, "tailnet_oauth_saved"));
                return;
            }
            case "/tailnet/oauth/remove" when tailscale is not null && post:
                tailscale.Remove();
                Redirect(context.Response, TailnetAt(null, walkthrough, "tailnet_oauth_removed"));
                return;
            case "/tailnet/fix" when tailscale is not null && post && tailnet?.Latest is { } view:
            {
                var report = await tailscale.FixAsync(view, tailnet.Port, context.RequestAborted).ConfigureAwait(false);
                var page = new StringBuilder("<section>");
                if (report.Problem is not null) page.Append(Notice(report.Problem));
                if (report.Changed.Count + report.Unchanged.Count > 0)
                {
                    page.Append("<ul class=\"rows\">");
                    foreach (var line in report.Changed) Step(page, true, "Changed", line);
                    foreach (var line in report.Unchanged) Step(page, true, "Already so", line, word: "Nothing to do");
                    page.Append("</ul>");
                }
                else if (report.Problem is null) page.Append(Para("There was nothing to change."));
                page.Append(Para("Tailscale's own settings take a minute to reach the server; the checklist then ticks by itself."))
                    .Append(TailnetBack(walkthrough)).Append("</section>");
                await PageAsync(context, StatusCodes.Status200OK, "Fix it for me", page.ToString()).ConfigureAwait(false);
                return;
            }
            default:
                Redirect(context.Response, "/");
                return;
        }
    }
}
