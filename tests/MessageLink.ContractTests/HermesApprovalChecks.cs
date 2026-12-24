using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using MessageLink.App.Services.Hermes;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;
using static HermesChecks;

// Hermes's approvals: a command Hermes holds arrives in the run's events as approval.request and is answered at
// runs/{id}/approval, once or deny, never session or always, with exactly the fields session authority takes. Hermes
// says it let one go with approval.settled, and lists what it still holds in the run's pending_controls. The command
// never reaches a log.
internal static class HermesApprovalChecks
{
    private const string Command = "rm -rf /tmp/ml-scratch-PELICAN";

    public static async Task RunAsync()
    {
        Parsing();
        Shown();
        // A line each, so the budget per check times each scenario by itself.
        foreach (var (scenario, proves) in new (Func<Task>, string)[]
        {
            (ApproveAsync, "a request is told as new and approved once, at its run's route, with the outcome below it"),
            (DenyAsync, "a request Hermes advised against is denied"),
            (NoLongerWaitingAsync, "one answered elsewhere is no longer waiting, and nothing more is sent"),
            (AuthorityAsync, "session authority takes an answer with its generation, and one already resolved is never said approved"),
            (ExpiryAsync, "one past Hermes's wait expires and isn't answered"),
            (TurnEndAsync, "one whose turn ended is closed"),
            (UnknownAsync, "an answer that may not have arrived is said so, never sent again by itself, and can be given again"),
            (OneAnswerAtATimeAsync, "one answer at a time, to a request in its own conversation"),
            (RestartAsync, "one pending at a restart is held and answered again, or closed when its run ended meanwhile"),
            (CutAsync, "a command cut short can only be denied"),
            (SavedByAnEarlierVersionAsync, "one an earlier version saved is judged again when it is held again"),
            (UnsaidWaitAsync, "with no wait said by Hermes there is no deadline, and it closes with its turn"),
            (AnswerOutAtDeadlineAsync, "a deadline that passes while an answer is out waits for that answer, then closes the request"),
            (UnknownThenDeadlineAsync, "an answer of unknown outcome is closed at the deadline, never said expired"),
            (WireAsync, "on the wire a client answers, and only a request carries the approval"),
            (RefusedOnTheWireAsync, "a refused answer reaches a client in the server's words, and one Hermes may have taken is never said not sent"),
        })
        {
            await scenario();
            Console.WriteLine("PASS HermesApproval: " + proves);
        }
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at HermesApprovalChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // approval.request as Hermes's session authority writes it in a run's events (gateway/session_pending_controls.py,
    // v0.23.5); the run's id goes around it.
    internal static string Request(string request = "req-1", double? timeout = 300, long? generation = 1, bool advised = false, string command = Command)
    {
        var data = new JsonObject
        {
            ["event"] = "approval.request", ["kind"] = "approval", ["prompt_id"] = request, ["command"] = command, ["description"] = "recursive delete",
            ["choices"] = advised ? new JsonArray("once", "deny") : new JsonArray("once", "session", "always", "deny"),
        };
        if (advised) data["smart_denied"] = true;
        if (generation is { } g) data["execution_generation"] = g;
        if (timeout is { } t) data["timeout_s"] = t;
        return data.ToJsonString();
    }

    // Words, the request, a hold until the check answers, the outcome's words, done; or, without `ends`, done right
    // after the request.
    private static IReadOnlyList<string> Turn(string request, bool ends = true) =>
        ends ? [FakeHermes.Delta("I'll clean up."), request, "HOLD", FakeHermes.Delta("Done."), FakeHermes.Completed("Done.")]
            : [FakeHermes.Delta("I'll clean up."), request, FakeHermes.Completed("")];

    private static string RunId(Rig rig) => rig.Hermes.Runs.Last!.Id;

    private static async Task<ChatMessage> HeldAsync(Rig rig, string send = "clean up")
    {
        var earlier = (await rig.MessagesAsync()).Where(m => m.Type == "approval").Select(m => m.Id).ToHashSet();
        await rig.Backend.SendTextAsync("hermes:mltest", send);
        ChatMessage? card = null;
        await Until(async () => (card = (await rig.MessagesAsync()).LastOrDefault(m => m.Type == "approval" && !earlier.Contains(m.Id))) is not null, "the request in the thread");
        return card!;
    }

    private static async Task<AgentApproval?> StateAsync(Rig rig, string id) => (await rig.Backend.ResolveMessageAsync("hermes:mltest", id)).Approval;

    // Hermes's deadline, on a clock the check moves, so a slow PC never passes it before the check means to. Moved once
    // the backend waits for it: a wait begun after the move would start over.
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    private static async Task DeadlinePassesAsync(Rig rig)
    {
        await Until(() => rig.Clock!.HasTimerDueIn(Wait), "the wait for Hermes's deadline");
        rig.Clock!.Advance(Wait);
    }

    private static void NothingLogged(Rig rig)
    {
        var log = string.Join("\n", rig.Log);
        Check(!log.Contains("PELICAN", StringComparison.Ordinal) && !log.Contains("ml-scratch", StringComparison.Ordinal) && !log.Contains("recursive delete", StringComparison.Ordinal),
            "the command and its reason never reach a log");
    }

    private static void Parsing()
    {
        static HermesApprovalRequest? One(string json, string run = "run_1") => HermesClient.ParseRunEvent(json, run) as HermesApprovalRequest;
        var plain = One(Request(generation: null));
        Check(plain is { RunId: "run_1", RequestId: "req-1", Generation: null, Command: Command, Description: "recursive delete", Advised: false }
            && plain.Wait == TimeSpan.FromSeconds(300), "the request as Hermes sent it, under its run");
        var fenced = One(Request(generation: 3, advised: true, timeout: 12.5));
        Check(fenced is { Generation: 3, Advised: true } && fenced.Wait == TimeSpan.FromSeconds(12.5), "a generation and Hermes's safety check advising against it");
        Check(One(Request().Replace("\"prompt_id\":\"req-1\",", "", StringComparison.Ordinal)) is null, "without a prompt id it can't be answered, so it isn't shown");
        Check(One(Request(), run: "../../v1/models") is null && One(Request(request: "a/b")) is null, "an id that could be a path is refused");
        var longOne = One(Request(command: new string('x', HermesClient.MaxCommandLength + 50)))!;
        Check(longOne.Command.Length == HermesClient.MaxCommandLength + 1 && longOne.Command.EndsWith('…') && longOne.Cut, "a very long command is cut, and says so");
        Check(!plain!.Cut && One(Request(command: new string('x', HermesClient.MaxCommandLength)))!.Cut == false, "one that fits is whole");
        // Characters that don't show could make a command read as something else: a bidi override, a zero-width space,
        // an escape. Each is drawn as U+FFFD and the command can only be denied. Line breaks and tabs are ordinary.
        foreach (var hidden in new[] { "‮", "⁦", "​", "\u001B[2K", "\u0085" })
        {
            var tricked = One(Request(command: "ls" + hidden + " -la"))!;
            Check(tricked.Cut && tricked.Command.Contains('�') && !tricked.Command.Contains(hidden[0]), "a hidden character is shown and the command can only be denied");
        }
        // Outside the basic plane, and letters drawn as nothing: tag letters spelling words, a Hangul filler, the braille
        // blank, a selector with no emoji under it, a joiner between ordinary letters.
        foreach (var hidden in new[] { "\U000E0072\U000E006D", "\U000E0001", "\u3164", "\uFFA0", "\u2800", "\u115F", "\u034F", "\uFE0F", "\U000E0100", "\u200D", "\u2028" })
        {
            var tricked = One(Request(command: "ls" + hidden + " -la"))!;
            Check(tricked.Cut && tricked.Command.Contains('\uFFFD') && !tricked.Command.Contains(hidden, StringComparison.Ordinal),
                $"U+{char.ConvertToUtf32(hidden, 0):X4} is shown as hidden and the command can only be denied");
        }
        // What an emoji or a script needs to be drawn as it is hides nothing.
        foreach (var drawn in new[] { "\u2764\uFE0F", "\U0001F468\u200D\U0001F469\u200D\U0001F467", "\U0001F3F4\U000E0067\U000E0062\U000E0065\U000E006E\U000E0067\U000E007F", "1\uFE0F\u20E3",
            "\u0645\u06CC\u200C\u062E\u0648\u0627\u0647\u0645" })
        {
            var ordinary = One(Request(command: "echo " + drawn))!;
            Check(!ordinary.Cut && ordinary.Command == "echo " + drawn, $"U+{char.ConvertToUtf32(drawn, 0):X4} and what goes with it stay as written");
        }
        Check(One(Request(command: "echo \U0001F3F4\U000E0072\U000E006D\U000E007F"))!.Cut, "tag letters that name no flag are hidden words");
        // A request that names no command is one nobody can read: denied only, in words of its own.
        foreach (var none in new[] { "", " \t\n" }) Check(One(Request(command: none))!.Cut, "no command is denied only");
        Check(AgentApprovals.CutText(new("", null, AgentApprovalStates.Pending, Cut: true)) == HermesBackend.NoCommandRefusal
            && AgentApprovals.CutText(new("ls…", null, AgentApprovalStates.Pending, Cut: true)) == HermesBackend.CutRefusal, "the client's words are the server's");
        var lines = One(Request(command: "cd /tmp\n\tls -la"))!;
        Check(!lines.Cut && lines.Command == "cd /tmp\n\tls -la", "line breaks and tabs are kept and approvable");
        Check(One(Request(timeout: null))!.Wait is null, "no timeout_s: Hermes's wait is unknown, never assumed");
        Check(HermesClient.ParseRunEvent("{\"event\":\"approval.settled\",\"prompt_id\":\"req-1\"}", "run_1") is HermesApprovalSettled { RequestId: "req-1" }, "Hermes letting it go");

        var once = JsonNode.Parse(HermesClient.ApprovalBody(plain!, approve: true))!.AsObject();
        Check(once.Select(p => p.Key).SequenceEqual(["request_id", "choice"]) && once["choice"]!.GetValue<string>() == "once" && once["request_id"]!.GetValue<string>() == "req-1",
            "approve is once, with the request id");
        var deny = JsonNode.Parse(HermesClient.ApprovalBody(fenced!, approve: false))!.AsObject();
        Check(deny.Select(p => p.Key).SequenceEqual(["request_id", "execution_generation", "choice"]) && deny["choice"]!.GetValue<string>() == "deny"
            && deny["execution_generation"]!.GetValue<long>() == 3, "exactly the fields session authority takes, with its generation");
        Console.WriteLine("PASS HermesApproval: a request is parsed with Hermes's wait and generation, cut or hidden text marks it denied only, and an answer has exactly the fields Hermes takes");
    }

    // How the command is drawn and when Approve can be pressed: the table the phone's ApprovalsTest holds its own to, and
    // the row a window binds.
    private static void Shown()
    {
        using var file = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), "tests", "MessageLink.ContractTests", "Fixtures", "approval-command-cases.json")));
        var commands = file.RootElement.GetProperty("commands").EnumerateArray().ToArray();
        var views = file.RootElement.GetProperty("views").EnumerateArray().ToArray();
        Check(commands.Length >= 10 && views.Length >= 8, "the table is there");
        foreach (var item in commands)
        {
            var (shown, lines) = AgentApprovals.Command(Approval(item.GetProperty("command").GetString()!));
            Check(shown == item.GetProperty("shown").GetString() && lines == item.GetProperty("lines").GetInt32(), $"\"{item.GetProperty("name").GetString()}\" drawn \"{shown}\", {lines} lines");
        }
        foreach (var item in views)
        {
            var lines = item.GetProperty("lines").GetInt32();
            var row = Row(Approval(string.Join('\n', Enumerable.Repeat("x", lines))));
            var denyOnly = Row(Approval(string.Join('\n', Enumerable.Repeat("x", lines))) with { Cut = true });
            var reports = item.GetProperty("reports").EnumerateArray().Select(r => r.EnumerateArray().Select(n => n.GetDouble()).ToArray())
                .Select(r => new CommandBox(r[0], r[1], r[2], r[3], r[4])).ToArray();
            foreach (var report in reports)
                foreach (var told in new[] { row, denyOnly }) told.CommandInView(report);
            Check(row.ApprovalRead == item.GetProperty("read").GetBoolean() && row.ApprovalLength == item.GetProperty("text").GetString()
                && denyOnly.ApprovalLength == item.GetProperty("textDenyOnly").GetString(), $"\"{item.GetProperty("name").GetString()}\" read {row.ApprovalRead}, \"{row.ApprovalLength}\"");
            Check((row.ApprovalStatus == AgentApprovals.ReadFirstText) == item.GetProperty("up").GetBoolean() && denyOnly.ApprovalStatus != AgentApprovals.ReadFirstText,
                $"\"{item.GetProperty("name").GetString()}\" says \"{row.ApprovalStatus}\"");
            if (item.TryGetProperty("next", out var next))
                Check(AgentApprovals.Next(reports[^1]) == (next[0].GetDouble(), next[1].GetDouble()), $"\"{item.GetProperty("name").GetString()}\" goes on to {AgentApprovals.Next(reports[^1])}");
        }
        // The row tells its view of a change once, and not of a report that changes nothing.
        var changing = Row(Approval("ls"));
        var heard = new List<string?>();
        changing.PropertyChanged += (_, change) => heard.Add(change.PropertyName);
        changing.CommandInView(new(240, 200, 0, -50, 400));
        changing.CommandInView(new(240, 200, 10, -40, 410));
        Check(changing.Revision == 1 && !changing.ApprovalRead, "one change");
        changing.CommandInView(new(240, 200, 40, -50, 400));
        Check(changing.Revision == 2 && changing.ApprovalRead && heard.Contains(nameof(MessageItemViewModel.ApprovalRead)), "and the end");
        // An answer on its way holds its own request's buttons and no other's, and what it came to is said with it, until the request stands otherwise.
        var other = Row(Approval("id"));
        other.CommandInView(new(20, 20, 0, -50, 400));
        Check(!Row(Approval("ls")).BeginApprovalAnswer(approve: true), "a command not in view yet isn't approved");
        Check(changing.BeginApprovalAnswer(approve: true) && changing is { CanPressApprove: false, CanPressDeny: false } && other is { CanPressApprove: true, CanPressDeny: true },
            "only the one answered waits");
        Check(!changing.BeginApprovalAnswer(approve: false), "one answer at a time");
        changing.EndApprovalAnswer("Hermes isn't reachable. Try again.");
        Check(changing is { CanPressApprove: true, CanPressDeny: true, ApprovalError: "Hermes isn't reachable. Try again." } && !other.HasApprovalError, "back, and said on its own card");
        changing.UpdateFrom(Row(Approval("ls") with { State = AgentApprovalStates.Denied }).Row);
        Check(!changing.HasApprovalError, "answered elsewhere since");
        // An answer that may not have arrived stays said beside where to look.
        Check(AgentApprovals.Status(Approval("ls") with { State = AgentApprovalStates.Unknown }, DateTimeOffset.UtcNow, TimeZoneInfo.Utc, new CommandView(false, false, true))
            == "Your answer may not have reached Hermes. Answer again while it waits. " + AgentApprovals.ReadFirstText, "both said");
        Console.WriteLine($"PASS HermesApproval command: {commands.Length} commands drawn whole and {views.Length} ways through one, Approve only once it has been in view in the conversation (the phone holds the same table)");

        static AgentApproval Approval(string command) => new(command, null, AgentApprovalStates.Pending, DateTimeOffset.UtcNow.AddHours(1));
        static MessageItemViewModel Row(AgentApproval approval) => new(
            new ChatMessage("hermes:mltest:1", "hermes:mltest", "hermes:mltest:agent", "Hermes", DateTimeOffset.UtcNow, "1", "", "approval", false, false, false,
                null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>())) { Approval = approval },
            null, new ChatSummary("hermes:mltest", "hermes", "Hermes", "Hermes", "single", null, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0), new Dictionary<string, ChatMessage>());
    }

    private static async Task ApproveAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => Turn(Request());
        var card = await HeldAsync(rig);
        Check(card.Text == HermesBackend.ApprovalText && !card.IsOutgoing && card.SenderName == "Mltest", "the request's words, from Hermes");
        Check(card.Approval is { State: AgentApprovalStates.Pending, Command: Command, Description: "recursive delete", Advised: false, Pending: true }, "pending, with the command");
        Check(card.Approval!.Expires is { } expires && Math.Abs((expires - card.Timestamp - TimeSpan.FromSeconds(300)).TotalSeconds) < 2, "Hermes's wait from now");
        await Until(() => rig.Events.Any(e => e.Kind == RealtimeKind.MessageChanged && e.IsNewMessage == true && e.Ids?.Contains(card.Id) == true), "the request told as new");
        Check((await rig.Backend.GetChatAsync("hermes:mltest")).UnreadCount >= 1, "the request counts as unread");
        await Until(() => rig.Typing.LastOrDefault()?.Participants.SingleOrDefault()?.Status == HermesBackend.WaitingStatus, "the typing line says Hermes is waiting");
        var before = (await rig.MessagesAsync()).ToArray();
        Check(before.Select(m => (m.IsOutgoing, m.Type, m.Text)).SequenceEqual([(true, (string?)null, "clean up"), (false, null, "I'll clean up."), (false, "approval", HermesBackend.ApprovalText)]),
            "what Hermes said before it asked stays above the request");

        Check(await rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: true) == AgentApprovalStates.Approved, "approved");
        var answer = rig.Hermes.Approvals.Single();
        Check(answer.Path == $"/p/mltest/v1/runs/{RunId(rig)}/approval" && answer.Authorization == "Bearer key-one", "the run's route with the profile's key");
        Check(answer.Body == "{\"request_id\":\"req-1\",\"execution_generation\":1,\"choice\":\"once\"}", "once, never session or always");
        Check((await StateAsync(rig, card.Id))!.State == AgentApprovalStates.Approved, "the thread says it was approved");
        await Until(() => rig.Events.Any(e => e.Kind == RealtimeKind.MessageChanged && e.IsNewMessage == false && e.Ids?.Contains(card.Id) == true), "the change told");
        await Until(() => rig.Typing.LastOrDefault()?.Participants.SingleOrDefault() is { Status: null }, "Hermes works on");

        rig.Hermes.HoldBeforeEnd.SetResult();
        await Until(async () => (await rig.MessagesAsync()).LastOrDefault() is { Text: "Done.", IsOutgoing: false }, "the outcome below the request");
        Check((await rig.MessagesAsync()).Count == 4, "four messages");
        Check(await rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: false) == AgentApprovalStates.Approved && rig.Hermes.Approvals.Length == 1,
            "a request already answered says how it stands, and nothing is sent");
        Check(rig.Log.Any(l => l.Contains("hermes approval answered", StringComparison.Ordinal) && l.Contains("choice=once outcome=approved", StringComparison.Ordinal)), "the outcome logged");
        NothingLogged(rig);
    }

    private static async Task DenyAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => Turn(Request(advised: true));
        var card = await HeldAsync(rig);
        Check(card.Approval!.Advised, "Hermes's safety check advised against it");
        Check(await rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: false) == AgentApprovalStates.Denied, "denied");
        Check(rig.Hermes.Approvals.Single().Body == "{\"request_id\":\"req-1\",\"execution_generation\":1,\"choice\":\"deny\"}", "deny");
        rig.Hermes.HoldBeforeEnd.SetResult();
        NothingLogged(rig);
    }

    private static async Task NoLongerWaitingAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => Turn(Request());
        rig.Hermes.ApprovalReply = _ => (HttpStatusCode.Conflict, "{\"error\": {\"message\": \"Run has no pending approval\", \"code\": \"approval_not_pending\"}}");
        var card = await HeldAsync(rig);
        Check(await rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: true) == AgentApprovalStates.Closed, "answered elsewhere: no longer waiting");
        Check((await StateAsync(rig, card.Id))!.State == AgentApprovalStates.Closed, "the thread says so");
        Check(await rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: true) == AgentApprovalStates.Closed && rig.Hermes.Approvals.Length == 1, "and asks no more");
        rig.Hermes.HoldBeforeEnd.SetResult();
    }

    private static async Task AuthorityAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => Turn(Request(generation: 7, request: "prompt-9"));
        rig.Hermes.ApprovalReply = _ => (HttpStatusCode.OK, "{\"run_id\": \"chatcmpl-1\", \"status\": \"resolved\", \"prompt_id\": \"prompt-9\"}");
        var card = await HeldAsync(rig);
        Check(await rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: true) == AgentApprovalStates.Approved, "resolved under session authority");
        Check(rig.Hermes.Approvals.Single().Body == "{\"request_id\":\"prompt-9\",\"execution_generation\":7,\"choice\":\"once\"}", "with its generation");
        rig.Hermes.HoldBeforeEnd.SetResult();
        await Until(async () => (await rig.MessagesAsync()).LastOrDefault()?.Text == "Done.", "the turn's end");

        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => Turn(Request(generation: 8, request: "prompt-10"));
        rig.Hermes.ApprovalReply = _ => (HttpStatusCode.OK, "{\"run_id\": \"chatcmpl-2\", \"status\": \"already_resolved\", \"prompt_id\": \"prompt-10\"}");
        var second = await HeldAsync(rig, "again");
        Check(second.Id != card.Id && await rig.Backend.AnswerApprovalAsync("hermes:mltest", second.Id, approve: true) == AgentApprovalStates.Closed,
            "already resolved: no longer waiting, never said approved");
        rig.Hermes.HoldBeforeEnd.SetResult();
    }

    private static async Task ExpiryAsync()
    {
        await using var rig = await Rig.StartAsync(clock: new());
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => Turn(Request(timeout: Wait.TotalSeconds));
        var card = await HeldAsync(rig);
        await DeadlinePassesAsync(rig);
        await Until(async () => (await StateAsync(rig, card.Id))?.State == AgentApprovalStates.Expired, "the request expired with Hermes's wait");
        Check(await rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: true) == AgentApprovalStates.Expired && rig.Hermes.Approvals.Length == 0,
            "an expired request isn't answered");
        rig.Hermes.HoldBeforeEnd.SetResult();
    }

    private static async Task TurnEndAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.Script = _ => Turn(Request(), ends: false);
        await rig.Backend.SendTextAsync("hermes:mltest", "clean up");
        ChatMessage? card = null;
        await Until(async () => (card = (await rig.MessagesAsync()).LastOrDefault(m => m.Type == "approval")) is { Approval.State: AgentApprovalStates.Closed },
            "the request closed when the turn ended");
        Check(await rig.Backend.AnswerApprovalAsync("hermes:mltest", card!.Id, approve: true) == AgentApprovalStates.Closed && rig.Hermes.Approvals.Length == 0, "nothing sent");
    }

    private static async Task UnknownAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => Turn(Request());
        rig.Hermes.BreakApproval = true;
        var card = await HeldAsync(rig);
        Check(await rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: true) == AgentApprovalStates.Unknown, "the answer may not have reached Hermes");
        Check((await StateAsync(rig, card.Id)) is { State: AgentApprovalStates.Unknown, Pending: true }, "said so, and still answerable");
        // Fixed: an answer that should not be sent again has no event to wait for, only time for it to go out.
        await Task.Delay(100);
        Check(rig.Hermes.Approvals.Length == 1, "never sent again by itself");
        rig.Hermes.BreakApproval = false;
        Check(await rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: true) == AgentApprovalStates.Approved && rig.Hermes.Approvals.Length == 2,
            "the person answers again while Hermes waits");
        rig.Hermes.HoldBeforeEnd.SetResult();
    }

    private static async Task OneAnswerAtATimeAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => Turn(Request());
        rig.Hermes.HoldApproval = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var card = await HeldAsync(rig);
        var first = rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: true);
        await Until(() => rig.Hermes.Approvals.Length == 1, "the first answer on its way");
        try { await rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: false); Check(false, "a second answer meanwhile is refused"); }
        catch (ArgumentException refused) { Check(refused.Message == "An answer to this request is already on its way.", "in words"); }
        rig.Hermes.HoldApproval.SetResult();
        Check(await first == AgentApprovalStates.Approved && rig.Hermes.Approvals.Length == 1, "the first answer counts");
        try { await rig.Backend.AnswerApprovalAsync("hermes:mltest", "hermes:other:0123456789abcdef", approve: true); Check(false, "another profile's id"); }
        catch (ArgumentException) { }
        rig.Hermes.HoldBeforeEnd.SetResult();
    }

    // A request still pending when the server restarts stays answerable once its run is followed again; one whose run
    // ended while the server was down is closed, as Hermes waits for nothing in it.
    private static async Task RestartAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => Turn(Request());
        var card = await HeldAsync(rig);
        var saved = await rig.SavedAsync();
        Check(saved!.Messages.Single(m => m.Id == card.Id) is { Approval.State: AgentApprovalStates.Pending, Hold.RequestId: "req-1" }, "saved pending, with what answers it");
        await rig.RestartAsync();
        await Until(() => rig.Log.Any(l => l.StartsWith("hermes run resumed kind=message", StringComparison.Ordinal) && l.EndsWith("approvals=1", StringComparison.Ordinal)), "followed again");
        Check((await StateAsync(rig, card.Id))?.State == AgentApprovalStates.Pending, "still pending");
        await Until(() => rig.Typing.LastOrDefault()?.Participants.SingleOrDefault()?.Status == HermesBackend.WaitingStatus, "the typing line says Hermes is waiting");
        Check(await rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: true) == AgentApprovalStates.Approved, "answered after the restart");
        Check(rig.Hermes.Approvals.Single().Path == $"/p/mltest/v1/runs/{RunId(rig)}/approval", "to its run");
        rig.Hermes.HoldBeforeEnd.SetResult();
        await Until(async () => (await rig.MessagesAsync()).LastOrDefault() is { Text: "Done.", IsOutgoing: false }, "the outcome below the request");
        Check((await rig.MessagesAsync()).Count(m => m.Type == "approval") == 1, "the request shown once, though its run's events were read again");

        // Its run ended while the server was down: closed at the next start.
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = await HeldAsync(rig, "again");
        await rig.Backend.CloseAsync();
        rig.Hermes.Runs.Runs[RunId(rig)].Settle("req-1");
        rig.Hermes.HoldBeforeEnd.SetResult();
        await Until(() => rig.Hermes.Runs.Runs[RunId(rig)].Ended, "the run ended on Hermes's side");
        rig.Events.Clear();
        rig.Boot();
        await Until(async () => (await StateAsync(rig, second.Id))?.State == AgentApprovalStates.Closed, "closed once its run is known to have ended");
        await Until(() => rig.Events.Any(e => e.Kind == RealtimeKind.MessageChanged && e.Ids?.Contains(second.Id) == true), "and the history told");
        Check(await rig.Backend.AnswerApprovalAsync("hermes:mltest", second.Id, approve: true) == AgentApprovalStates.Closed && rig.Hermes.Approvals.Length == 1, "nothing sent");
    }

    // A command too long to keep whole: shown cut and marked so, and only Deny is taken, here as well as in every
    // client.
    private static async Task CutAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => Turn(Request(command: "echo " + new string('x', HermesClient.MaxCommandLength) + " && rm -rf ~"));
        var card = await HeldAsync(rig);
        Check(card.Approval is { Cut: true, State: AgentApprovalStates.Pending } && !card.Approval.Command.Contains("rm -rf ~", StringComparison.Ordinal), "cut, and marked so");
        try { await rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: true); Check(false, "approving a cut command is refused"); }
        catch (ArgumentException refused) { Check(refused.Message == HermesBackend.CutRefusal, "in words"); }
        Check(rig.Hermes.Approvals.Length == 0 && (await StateAsync(rig, card.Id))!.State == AgentApprovalStates.Pending, "nothing sent; still waiting");
        Check(await rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: false) == AgentApprovalStates.Denied
            && rig.Hermes.Approvals.Single().Body.Contains("\"choice\":\"deny\"", StringComparison.Ordinal), "denied");
        rig.Hermes.HoldBeforeEnd.SetResult();
    }

    // A request an earlier version saved is judged again when it is held again, as this one judges a new one: its marks and
    // its refusal are saved with it, so every client shows them.
    private static async Task SavedByAnEarlierVersionAsync()
    {
        foreach (var (command, shown, refusal) in new[]
        {
            ("ls \u2060-la", "ls \uFFFD-la", HermesBackend.CutRefusal), ("", "", HermesBackend.NoCommandRefusal), ("ls -la", "ls -la", null),
        })
        {
            await using var rig = await Rig.StartAsync();
            rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Hermes.Script = _ => Turn(Request(command: command));
            var card = await HeldAsync(rig);
            await rig.Backend.CloseAsync();
            var store = new HermesStore(rig.Root, rig.Sealer);
            var thread = (await store.ReadThreadAsync("mltest"))!;
            await store.SaveThreadAsync(thread with { Messages = [.. thread.Messages.Select(m => m.Id == card.Id ? m with { Approval = m.Approval! with { Command = command, Cut = false } } : m)] });
            rig.Boot();
            await Until(() => rig.Log.Any(l => l.StartsWith("hermes run resumed kind=message", StringComparison.Ordinal) && l.EndsWith("approvals=1", StringComparison.Ordinal)), "held again");
            var again = (await StateAsync(rig, card.Id))!;
            Check(again.Command == shown && again.Cut == refusal is not null && again.State == AgentApprovalStates.Pending, $"\"{command}\" held as \"{again.Command}\", cut {again.Cut}");
            string? said = null;
            try { await rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: true); } catch (ArgumentException refused) { said = refused.Message; }
            Check(said == refusal && rig.Hermes.Approvals.Length == (refusal is null ? 1 : 0), $"\"{command}\" approved: {said}");
            if (refusal is not null) Check(await rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: false) == AgentApprovalStates.Denied, "Deny is taken");
            rig.Hermes.HoldBeforeEnd.SetResult();
        }
    }

    // Hermes didn't say how long it waits: nothing guesses. The card waits with no deadline and closes with the turn.
    private static async Task UnsaidWaitAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => Turn(Request(timeout: null));
        var card = await HeldAsync(rig);
        Check(card.Approval is { Expires: null, State: AgentApprovalStates.Pending }, "no deadline");
        rig.Hermes.ApprovalReply = _ => (HttpStatusCode.Conflict, "{\"error\": {\"code\": \"approval_not_pending\"}}");
        rig.Hermes.HoldBeforeEnd.SetResult();
        await Until(async () => (await StateAsync(rig, card.Id))?.State == AgentApprovalStates.Closed, "closed with the turn, never said expired");
    }

    // The deadline passes while an answer is out, and the answer's outcome is unknown: settled after it comes back, and
    // as closed, never "didn't run".
    private static async Task AnswerOutAtDeadlineAsync()
    {
        await using var rig = await Rig.StartAsync(clock: new());
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => Turn(Request(timeout: Wait.TotalSeconds));
        rig.Hermes.HoldApproval = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.BreakApproval = true;
        var card = await HeldAsync(rig);
        var answer = rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: true);
        await Until(() => rig.Hermes.Approvals.Length == 1, "the answer out");
        await DeadlinePassesAsync(rig);
        // Fixed: a request that should not be closed while its answer is out has no event to wait for, only time for it to land.
        await Task.Delay(200);
        Check((await StateAsync(rig, card.Id))!.State == AgentApprovalStates.Pending, "left to the answer while it is out");
        rig.Hermes.HoldApproval.SetResult();
        await answer;
        await Until(async () => (await StateAsync(rig, card.Id))?.State == AgentApprovalStates.Closed, "closed once it came back, not left pending");
        Check(await rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: true) == AgentApprovalStates.Closed && rig.Hermes.Approvals.Length == 1, "and not answerable");
        rig.Hermes.HoldBeforeEnd.SetResult();
    }

    // An answer of unknown outcome, then Hermes's deadline: closed, never "didn't run", since the answer may have run
    // it.
    private static async Task UnknownThenDeadlineAsync()
    {
        await using var rig = await Rig.StartAsync(clock: new());
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => Turn(Request(timeout: Wait.TotalSeconds));
        rig.Hermes.BreakApproval = true;
        var card = await HeldAsync(rig);
        Check(await rig.Backend.AnswerApprovalAsync("hermes:mltest", card.Id, approve: true) == AgentApprovalStates.Unknown, "unknown");
        await DeadlinePassesAsync(rig);
        await Until(async () => (await StateAsync(rig, card.Id))!.State != AgentApprovalStates.Unknown, "the deadline settling it");
        Check((await StateAsync(rig, card.Id))!.State == AgentApprovalStates.Closed, "past the deadline: closed, not expired");
        rig.Hermes.HoldBeforeEnd.SetResult();
    }

    // What the window's card and mlink are given through the real client: the words of a refusal, as each names what to do
    // about it, and for an answer Hermes may have taken, or one lost on its way, that nobody knows whether it arrived.
    private static async Task RefusedOnTheWireAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => Turn(Request());
        var card = await HeldAsync(rig);
        MessageLink.Protocol.IFrameChannel? server = null;
        using var client = new MessageLink.Protocol.ProtocolClient(token =>
        {
            var (near, far) = MessageLink.Protocol.LoopbackChannel.CreatePair();
            server = far;
            _ = new MessageLink.Protocol.ProtocolDispatcher(far, new(HermesAccount: rig.Backend), "0.0.0-test", null, null, null).Start();
            return Task.FromResult(near);
        }, "0.0.0-test");
        var proxy = new MessageLink.Protocol.HermesAccountProxy(client, new MessageLink.Protocol.ServerStateCache());
        async Task<Exception> FailsAsync()
        {
            try { await proxy.AnswerApprovalAsync("hermes:mltest", card.Id, approve: true); }
            catch (Exception failure) { return failure; }
            throw new Exception("the answer was taken");
        }
        rig.Hermes.ApprovalReply = _ => (HttpStatusCode.Unauthorized, "{\"error\": {\"code\": \"gateway_auth_failed\"}}");
        var refused = await FailsAsync();
        Check(refused is SendException { OutcomeUnknown: false, Done: false } && AgentApprovals.Failed(refused) == "Hermes rejected this profile's API key. Change it in Settings.",
            $"a refused key: {refused.GetType().Name} {AgentApprovals.Failed(refused)}");
        Check((await StateAsync(rig, card.Id))!.State == AgentApprovalStates.Pending, "a refused answer leaves the request waiting");
        // Never connected, so Hermes never saw it.
        rig.Hermes.ApprovalReply = _ => throw new HttpRequestException(HttpRequestError.ConnectionError, "synthetic");
        var unreached = await FailsAsync();
        Check(unreached is SendException { OutcomeUnknown: false } && AgentApprovals.Failed(unreached) == "Hermes isn't reachable. Try again."
            && (await StateAsync(rig, card.Id))!.State == AgentApprovalStates.Pending, $"no connection: {unreached.GetType().Name} {AgentApprovals.Failed(unreached)}");
        // An error or an answer that can't be read may follow one Hermes took: asked once, and said to be unknown.
        var wrong = new List<string>();
        foreach (var (status, json) in new[]
        {
            (HttpStatusCode.InternalServerError, "{\"error\": {\"code\": \"storage_unavailable\"}}"), (HttpStatusCode.BadGateway, "<html>"), (HttpStatusCode.ServiceUnavailable, "{}"),
            (HttpStatusCode.GatewayTimeout, ""), (HttpStatusCode.OK, "<html>"), (HttpStatusCode.OK, "{\"run_id\": \"chatcmpl-1\"}"),
        })
        {
            rig.Hermes.ApprovalReply = _ => (status, json);
            var before = rig.Hermes.Approvals.Length;
            string told;
            try { told = await proxy.AnswerApprovalAsync("hermes:mltest", card.Id, approve: true); }
            catch (Exception failure) { told = $"{failure.GetType().Name} {AgentApprovals.Failed(failure)}"; }
            if (told != AgentApprovalStates.Unknown || await StateAsync(rig, card.Id) is not { State: AgentApprovalStates.Unknown, Pending: true } || rig.Hermes.Approvals.Length != before + 1)
                wrong.Add($"{(int)status} {json}: {told}");
        }
        Check(wrong.Count == 0, string.Join("; ", wrong));
        // The connection drops while Hermes is asked.
        rig.Hermes.HoldApproval = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = rig.Hermes.Approvals.Length;
        var lost = FailsAsync();
        await Until(() => rig.Hermes.Approvals.Length > asked, "the answer out");
        server!.Close();
        var unknown = await lost;
        Check(unknown is SendException { OutcomeUnknown: true } && AgentApprovals.Failed(unknown) == AgentApprovals.LostText, $"a lost answer: {unknown.GetType().Name} {AgentApprovals.Failed(unknown)}");
        rig.Hermes.HoldApproval.SetResult();
        rig.Hermes.HoldBeforeEnd.SetResult();
        // Nothing left the device: said in the words of that, and a failure with none of its own in fixed ones.
        Check(AgentApprovals.Failed(new BackendException(BackendFailure.Unavailable, $"Not connected.")) == "Not connected."
            && AgentApprovals.Failed(new InvalidOperationException("synthetic internal words")) == AgentApprovals.NotAnsweredText);
    }

    private static async Task WireAsync()
    {
        await using var rig = await Rig.StartAsync();
        rig.Hermes.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Hermes.Script = _ => Turn(Request());
        var card = await HeldAsync(rig);
        async Task<object> AnswerAsync(string op, string messageId)
        {
            var services = new MessageLink.Protocol.ProtocolServices(HermesAccount: rig.Backend);
            using var client = new MessageLink.Protocol.ProtocolClient(token =>
            {
                var (near, far) = MessageLink.Protocol.LoopbackChannel.CreatePair();
                _ = new MessageLink.Protocol.ProtocolDispatcher(far, services, "0.0.0-test", null, null, null).Start();
                return Task.FromResult<MessageLink.Protocol.IFrameChannel>(near);
            }, "0.0.0-test");
            try
            {
                return await client.MutateAsync<MessageLink.Protocol.HermesApprovalParams, MessageLink.Protocol.HermesApprovalAnswer>(
                    MessageLink.Protocol.ProtocolMethods.AccountsHermesAnswerApproval, new(op, "hermes:mltest", messageId, true));
            }
            catch (Exception failure) { return failure; }
        }
        Check(await AnswerAsync("op-other", "hermes:other:0123456789abcdef") is BackendException { Failure: BackendFailure.InvalidResponse } && rig.Hermes.Approvals.Length == 0, "another profile's message is refused");
        Check(await AnswerAsync("op-new", card.Id) is MessageLink.Protocol.HermesApprovalAnswer { State: AgentApprovalStates.Approved } && rig.Hermes.Approvals.Length == 1,
            "a client approves");
        var json = System.Text.Json.JsonSerializer.Serialize(await rig.Backend.ResolveMessageAsync("hermes:mltest", card.Id), MessageLink.Protocol.ProtocolJson.Options);
        var node = JsonNode.Parse(json)!;
        Check(node["type"]!.GetValue<string>() == "approval" && node["approval"]!["state"]!.GetValue<string>() == "approved"
            && node["approval"]!["command"]!.GetValue<string>() == Command && node["approval"]!["pending"] is null, "on the wire: type approval and the request, without the computed flag");
        var plain = System.Text.Json.JsonSerializer.Serialize((await rig.MessagesAsync()).First(m => m.Type != "approval"), MessageLink.Protocol.ProtocolJson.Options);
        Check(!plain.Contains("\"approval\"", StringComparison.Ordinal), "every other message without it");
        rig.Hermes.HoldBeforeEnd.SetResult();
    }
}
