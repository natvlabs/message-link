using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MessageLink.Protocol;
using MessageLink.Server.Backup;
using MessageLink.Server.Network;

// Every step of the page that asks for the password, each sent by a browser with the sign-in's cookie and form token
// alone: it is refused and nothing changes. The steps come from the page's own table, and one with no form here fails,
// so a handler that declares its rule and forgets to ask is caught here. Each form is then sent with the password and
// does something, so a refusal is never a form that couldn't have worked. A path with several steps does nothing for a
// form that doesn't name exactly one of them.
internal static partial class ServerPageChecks
{
    // One step's form as the page sends it. Sent is what a right password brings back that State doesn't show.
    private sealed record StepForm(string At, (string Name, string Value)[] Fields, string Query = "", string? Shows = null, Dictionary<string, string>? Files = null)
    {
        public string Path => At.Split(':')[0];
        public string Button => At.Contains(':') ? At.Split(':')[1] : "";
    }

    private static string StepName((string Path, string Button, PasswordRule Rule) step) => step.Path + (step.Button.Length > 0 ? ":" + step.Button : "");

    private static async Task EveryStepAsync()
    {
        var broken = new List<string>();
        void Hold(bool held, string what) { if (!held) broken.Add(what); }
        var walked = new List<string>();
        walked.AddRange(await ServerStepsAsync(Hold));
        walked.AddRange(await HermesStepsAsync(Hold));
        // Signing in is asked by every other check: there is no cookie before it.
        var asking = ServerPage.StepRules.Where(step => step.Rule.Asked != PasswordRule.When.Never && step.Path != "/login").Select(StepName).ToArray();
        Hold(asking.All(walked.Contains), "no form here for " + string.Join(", ", asking.Except(walked)));
        Hold(walked.All(asking.Contains), "a step that asks for nothing: " + string.Join(", ", walked.Except(asking)));
        Check(broken.Count == 0, string.Join(" | ", broken));
        Console.WriteLine($"PASS Each of the {asking.Length} steps that ask for the password is refused to a sign-in's cookie alone and changes nothing, and goes ahead with the password; a form that names no step of its path, or more than one, does nothing");
    }

    // Each form without the password, then each with it, in their order (what ends the server's data goes last).
    private static async Task WalkAsync(StepForm[] forms, Func<StepForm, string?, Task<(HttpResponseMessage Response, string Body)>> send, Func<string> state, Action<bool, string> hold)
    {
        foreach (var form in forms)
        {
            var before = state();
            var (refused, body) = await send(form, null);
            hold(refused.StatusCode == HttpStatusCode.Unauthorized && AsksServerPassword(body), form.At + " answered a cookie: " + refused.StatusCode + " " + refused.Headers.Location);
            hold(state() == before, form.At + " changed something for a cookie: " + before + " -> " + state());
            hold(form.Shows is null || !body.Contains(form.Shows, StringComparison.Ordinal), form.At + " showed a cookie what it asks for");
        }
        foreach (var form in forms)
        {
            var before = state();
            var (taken, body) = await send(form, Password);
            var to = taken.Headers.Location?.OriginalString ?? "";
            hold(taken.StatusCode is HttpStatusCode.OK or HttpStatusCode.SeeOther && to != "/", form.At + " refused the password: " + taken.StatusCode + " " + to);
            hold(state() != before || form.Shows is { } shows && (body + to).Contains(shows, StringComparison.Ordinal), form.At + " did nothing with the password: " + to);
        }
    }

    private static async Task<string[]> ServerStepsAsync(Action<bool, string> hold)
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-page-steps-" + Guid.NewGuid().ToString("N"));
        var paths = new ServerBackupPaths(Path.Combine(root, "server-data"), Path.Combine(root, "server-keys"));
        var (first, second) = (Path.Combine(root, "first"), Path.Combine(root, "second"));
        foreach (var folder in new[] { paths.Data, first, second }) Directory.CreateDirectory(folder);
        var fileServer = new MadeUpFileServer { Answers = true };
        var service = new ServerBackupService(paths, new StateImportChecks.Protector(), null, null, "9.9.9", _ => { }) { FileServer = fileServer };
        var (signedOut, restarts, left) = (0, 0, 0);
        var turned = new List<bool>();
        var board = new TailnetBoard(false);
        board.Turn = on => { turned.Add(on); board.SetEnabled(on); board.Set(on ? new TailnetView("NeedsLogin", Login: TailnetLogin) : null); return true; };
        board.SignOut = () => { left++; return true; };
        var admin = new Admin { Removal = (_, _) => new AccountRemoved(true) };
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        try
        {
            // A backup to restore, sealed with a password of its own, and a share in use, whose sign-in is kept.
            Check(service.ChooseFolder(first) == "chosen");
            await service.SetPasswordAsync("backup password", default);
            Check((await service.BackUpNowAsync()).Succeeded, "no backup to restore");
            await using var site = await Site.StartAsync(Password, passwordGrace: Grace, tailnet: board, google: new GoogleStandIn(), admin: admin,
                services: new ProtocolServices(MessengerAccount: new ServerPageSignInChecks.Messenger(), MetaRemoteSignIn: new ServerPageSignInChecks.Browser()),
                backups: new ServerPageBackups(service, _ => Task.FromResult(0), () => { signedOut++; return Task.FromResult((1, 0, false)); }, _ => { restarts++; return true; }),
                parts: parts => parts with { Setup = new ServerPageSetup(null, new TailscaleAdmin(parts.KeysFolder, new XorProtector(), _ => { })) });
            var (cookie, token) = await SignedInAsync(site);
            Task<(HttpResponseMessage Response, string Body)> Post(string path, params (string Name, string Value)[] fields) =>
                site.PostAsync(path, fields.Append(("form", token)).ToDictionary(field => field.Item1, field => field.Item2), cookie);

            // What the steps below are about: notifications on, or no phone could be added, then each got with no
            // password, a sign-in to a file server held inside the grace, a backup read, a device and one asking to
            // join.
            var firebase = new Dictionary<string, string> { ["settings"] = FirebaseSettings(), ["account"] = FirebaseKey(rsa) };
            var (on, _) = await site.PostFilesAsync("/push", new Dictionary<string, string> { ["form"] = token, ["password"] = Password }, firebase, cookie);
            Check(on.StatusCode == HttpStatusCode.SeeOther, "notifications: " + on.StatusCode);
            site.Clock.Now += Grace - TimeSpan.FromSeconds(5);
            var held = Regex.Match((await Post("/backups/connect", ("do", "sign_in"), ("server", "127.0.0.1"), ("user", "me"), ("domain", ""), ("share_password", "share secret"))).Response.Headers.Location?.OriginalString ?? "",
                "id=([0-9a-f]{64})").Groups[1].Value;
            // The file read, then the share in use, whose saved sign-in is browsed again.
            var choice = Regex.Match((await Post("/restore", ("file", service.Settings.LastName!), ("backup", "backup password"), ("off", "yes"))).Body, "name=\"choice\" value=\"([0-9a-f]{64})\"").Groups[1].Value;
            Check(await service.ChooseSmbAsync("127.0.0.1", "backups", "", "me", "", "share secret", default) == "chosen", "no share in use");
            var device = (await site.Host.Devices.AddAsync("Office PC"))!.Value.Id;
            site.Clock.Now += TimeSpan.FromSeconds(10);
            using var stop = new CancellationTokenSource();
            var shown = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var joining = NetworkEndpoint.JoinAsync(new Uri($"wss://127.0.0.1:{site.Host.Port}{NetworkEndpoint.Target}"), "Laptop", "0.0.0-test", code => shown.TrySetResult(code), stop.Token,
                finishCode: async (_, ended) => { await Task.Delay(Timeout.Infinite, ended); return null; });
            await Until(() => site.Host.Joins.Waiting().Count > 0, "the request to reach the page");
            var asking = site.Host.Joins.Waiting().Single().Id;
            hold(held.Length == 64 && choice.Length == 64, "nothing to choose");

            string State() => string.Join(";", service.Folder, service.Settings.Enabled, File.Exists(Path.Combine(second, "made")) || Directory.Exists(Path.Combine(second, "made")), fileServer.Opened, fileServer.Made.Count,
                fileServer.Asked.Count, ServerRestore.Pending(paths), signedOut, restarts, left, string.Join(",", turned), admin.Removed.Count, site.Host.Devices.Count, site.Host.Joins.Waiting().Count, site.Host.Pairing.Open,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(paths.BackupPassword))),
                string.Join(",", Directory.GetFiles(site.Keys, "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order(StringComparer.Ordinal)),
                string.Join(",", Directory.GetFiles(Path.Combine(site.Keys, "push"), "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal).Select(file => File.GetLastWriteTimeUtc(file).Ticks)),
                // Whatever a step does it logs; the password's own tries aren't a step's.
                site.Lines.All.Count(line => line.StartsWith("server page ", StringComparison.Ordinal) && !line.StartsWith("server page password outcome=", StringComparison.Ordinal)));
            async Task<(HttpResponseMessage Response, string Body)> Send(StepForm form, string? password)
            {
                var fields = form.Fields.Append(("form", token));
                if (form.Button.Length > 0) fields = fields.Append(("do", form.Button));
                if (password is not null) fields = fields.Append(("password", password));
                var sent = fields.ToDictionary(field => field.Item1, field => field.Item2);
                return form.Files is { } files ? await site.PostFilesAsync(form.Path, sent, files, cookie) : await site.PostAsync(form.Path + form.Query, sent, cookie);
            }
            (string, string)[] share = [("server", "127.0.0.1"), ("user", "me"), ("domain", ""), ("share_password", "share secret")];
            StepForm[] forms =
            [
                new("/backups/share", [("id", held), ("share", "backups"), ("path", ""), ("name", "made")]),
                new("/backups:share_held", [("choice", held), ("share", "backups"), ("subfolder", "")]),
                new("/backups/connect:saved", [], Shows: "/backups/share?id="),
                new("/backups/connect:sign_in", share, Shows: "/backups/share?id="),
                new("/backups/browse", [("path", second), ("name", "made")]),
                new("/backups:folder", [("folder", second)]),
                new("/backups/password", [("backup", "another password"), ("again", "another password")]),
                new("/backups:off", []),
                new("/tailnet/turn:on", []),
                new("/tailnet/link", [], Shows: "?link="),
                new("/tailnet/signout", []),
                new("/tailnet/turn:off", []),
                new("/tailnet/oauth", [("client", "kFAKEFAKEFAKECNTRL"), ("secret", "tskey-client-kFAKEFAKEFAKECNTRL-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]),
                new("/sign-in", [], "?service=messenger", Shows: "data-grant=\""),
                new("/push", [], Shows: "done=push_on", Files: firebase),
                new("/pair", []),
                new("/phone", []),
                new("/joins/approve", [("id", asking), ("code", await shown.Task)]),
                new("/devices/remove", [("id", device)]),
                new("/accounts/remove", [("id", ServerAccountProviders.Instagram)]),
                new("/restore/review", [("choice", choice)]),
                new("/reset", [("word", "RESET")]),
            ];
            // A path with several steps does the one its form names, once. No value, an empty or unknown one, or two
            // of them (the server and a browser can differ on which counts) do nothing, whatever the password.
            foreach (var path in ServerPage.StepRules.Where(step => step.Button.Length > 0).GroupBy(step => step.Path, step => step.Button))
            {
                var buttons = path.ToArray();
                var named = new List<string[]> { Array.Empty<string>(), new[] { "" }, new[] { "made-up" }, new[] { buttons[0].ToUpperInvariant() } };
                foreach (var one in buttons)
                {
                    named.AddRange(buttons.Select(other => new[] { one, other }));
                    named.AddRange([["", one], [one, ""]]);
                }
                var others = forms.Where(form => form.Path == path.Key).SelectMany(form => form.Fields).DistinctBy(field => field.Name).Append(("form", token)).Append(("password", Password)).ToArray();
                foreach (var values in named)
                {
                    var before = State();
                    var body = string.Join("&", others.Concat(values.Select(value => ("do", value))).Select(field => field.Item1 + "=" + Uri.EscapeDataString(field.Item2)));
                    var (answer, _) = await site.PostAsync(path.Key, new Dictionary<string, string>(), cookie, body: body);
                    var what = path.Key + " with do=[" + string.Join("|", values) + "]";
                    hold(answer.StatusCode == HttpStatusCode.SeeOther && answer.Headers.Location?.OriginalString == "/", what + " went on: " + answer.StatusCode + " " + answer.Headers.Location);
                    hold(State() == before, what + " changed something: " + before + " -> " + State());
                }
            }
            await WalkAsync(forms, Send, State, hold);
            stop.Cancel();
            try { await joining; } catch (Exception) { }
            return [.. forms.Select(form => form.At)];
        }
        finally { try { Directory.Delete(root, true); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { } }
    }

    private static async Task<string[]> HermesStepsAsync(Action<bool, string> hold)
    {
        await using var rig = await HermesReportChecks.Rig.StartAsync();
        await using var door = await HermesReportChecks.Door.StartAsync(rig, page: true);
        door.PageClock.Now += PairingCodes.LongestWait;
        var (signed, _) = await HermesReportChecks.PostFormAsync(door, "/login", new() { ["password"] = HermesReportChecks.Password }, null);
        var cookie = HermesReportChecks.CookieOf(signed) ?? throw new Exception("No cookie: " + signed.StatusCode);
        var token = TokenOf((await HermesReportChecks.GetAsync(door, "/", cookie)).Body);
        var picture = new byte[] { 0x89, 0x50, 0x4e, 0x47, 1 };
        await rig.Backend.SendAsync("hermes:mltest", new MessageLink.Core.Services.AttachmentFile("kept.png", "image/png", picture.Length, _ => Task.FromResult<Stream>(new MemoryStream(picture))));
        await Until(() => rig.Backend.Threads.ListFiles().Count == 1 && rig.Hermes.Turns == 1, "the file kept");
        string State() => string.Join(";", rig.Backend.State.Address, string.Join(",", rig.Backend.State.Agents.Select(agent => agent.Name)), rig.Backend.Threads.FilesLimit, rig.Backend.Threads.ListFiles().Count,
            string.Join(",", rig.Backend.ReportsState.Select(state => state.On)),
            door.Log.Count(line => line.StartsWith("server page ", StringComparison.Ordinal) && !line.StartsWith("server page password outcome=", StringComparison.Ordinal)));
        StepForm[] forms =
        [
            new("/hermes/files/limit", [("limit", "0.5")]),
            new("/hermes/files/delete", [("id", rig.Backend.Threads.ListFiles().Single().Id), ("sure", "yes")]),
            new("/hermes/reports", [("profile", "mltest"), ("system", "unix")]),
            new("/hermes/reports/code", [("profile", "mltest"), ("address", "192.168.1.20:8787")]),
            new("/hermes/add", [("system", "unix")]),
            new("/hermes", [("address", "http://hermes.test:8642"), ("name-0", "mltest"), ("key-0", ""), ("name-1", "another"), ("key-1", "key-two")]),
        ];
        await WalkAsync(forms, (form, password) => HermesReportChecks.PostFormAsync(door, form.Path,
            form.Fields.Append(("form", token)).Concat(password is null ? [] : new[] { ("password", HermesReportChecks.Password) }).ToDictionary(field => field.Item1, field => field.Item2), cookie), State, hold);
        return [.. forms.Select(form => form.At)];
    }
}
