using System.Globalization;
using System.Text;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>
/// The words for a command an agent holds for approval (Hermes: a message of type <c>approval</c> carrying <see cref="ChatMessage.Approval"/>), shared by the
/// window's card, mlink and the phone's wording. Approve runs it once; Deny refuses it. Nothing broader is ever offered.
/// </summary>
public static class AgentApprovals
{
    public const string ApproveLabel = "Approve";
    public const string DenyLabel = "Deny";

    public static bool IsRequest(ChatMessage message) => message.Type == "approval" && message.Approval is not null;

    /// <summary>"Hermes wants to run a command", named after the thread's own sender.</summary>
    public static string Title(ChatMessage message) => (message.SenderName is { Length: > 0 } name ? name : "Hermes") + " wants to run a command";

    /// <summary>Why the agent held it, as a label line; null when it gave no reason.</summary>
    public static string? Reason(AgentApproval approval) => approval.Description is { Length: > 0 } why ? "Reason: " + why : null;

    public const string AdvisedText = "Hermes's safety check advised against running it.";
    /// <summary>On a command that can only be denied here (AgentApproval.Cut), why: Hermes named none, or what is shown isn't all of it.</summary>
    public static string CutText(AgentApproval approval) => string.IsNullOrWhiteSpace(approval.Command)
        ? "Hermes didn't say what this command is, so it can only be denied. To run it, approve it in Hermes."
        : "This command can't be shown in full here, so it can only be denied. To run it, approve it in Hermes.";

    /// <summary>Whether Approve is offered: answerable, and the whole command is shown.</summary>
    public static bool Approvable(AgentApproval approval, DateTimeOffset now) => Answerable(approval, now) && !approval.Cut;

    // The longest runs left as they are. A longer one would put what follows it out of sight, so it is said in words.
    private const int MostBlankLines = 2, MostSpaces = 40;

    /// <summary>The command as every client draws it, and how many lines it has: whole, with each long run of blank lines
    /// or spaces said in words ("⋯ 12 blank lines ⋯"), so nothing after one goes unnoticed.</summary>
    public static (string Shown, int Lines) Command(AgentApproval approval)
    {
        var lines = approval.Command.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n') is var command && command.EndsWith('\n') ? command[..^1].Split('\n') : command.Split('\n');
        var shown = new List<string>();
        for (var i = 0; i < lines.Length;)
        {
            var blank = i;
            while (blank < lines.Length && lines[blank].All(char.IsWhiteSpace)) blank++;
            if (blank - i > MostBlankLines) shown.Add($"⋯ {blank - i} blank lines ⋯");
            else shown.AddRange(Enumerable.Repeat("", blank - i));
            if (blank < lines.Length) shown.Add(Spaced(lines[blank]));
            i = blank + 1;
        }
        return (string.Join('\n', shown), lines.Length);
    }

    private static string Spaced(string line)
    {
        var shown = new StringBuilder(line.Length);
        for (var i = 0; i < line.Length;)
        {
            var end = i;
            while (end < line.Length && char.IsWhiteSpace(line[end])) end++;
            if (end - i > MostSpaces) shown.Append($" ⋯ {end - i} spaces ⋯ ");
            else shown.Append(line, i, end - i);
            if (end < line.Length) shown.Append(line[end]);
            i = end + 1;
        }
        return shown.ToString();
    }

    // How much of the command's first or last line has to show for it to count, and how much of what was in view stays
    // in view when the next part comes.
    private const double Line = 24, Kept = 20;

    // The part of the command in view now: what its box shows of it, and the conversation of the box. Empty when the box
    // is scrolled out of the conversation.
    private static (double Top, double Bottom) InView(CommandBox box)
    {
        var top = box.Offset + Math.Max(0, box.VisibleTop);
        return (top, Math.Max(top, box.Offset + Math.Min(box.Height, box.VisibleBottom)));
    }

    /// <summary>What of the command has been in view, given what the box holding it reports now. What has been seen
    /// stays seen.</summary>
    public static CommandView Seen(CommandView? before, CommandBox box)
    {
        var (top, bottom) = InView(box);
        var line = Math.Min(Line, box.Extent);
        return new(box.Extent - box.Height > 1,
            before is { Start: true } || top <= 1 && bottom >= line - 1,
            before is { End: true } || AtEnd(box) && top <= box.Extent - line + 1);
    }

    /// <summary>Whether Approve can be pressed where it is offered: only once the command's start and end have been in
    /// view.</summary>
    public static bool Read(CommandView? view) => view is { Start: true, End: true };

    /// <summary>Whether the command's end is in view now: the button beside it then goes back to its start.</summary>
    public static bool AtEnd(CommandBox box) => InView(box) is var (top, bottom) && bottom > top && bottom >= box.Extent - 1;

    /// <summary>The part of the command to bring into view next: the one after what shows, or from its end its start.</summary>
    public static (double Top, double Bottom) Next(CommandBox box)
    {
        var (top, bottom) = InView(box);
        if (bottom <= top) return (0, box.Height);
        var page = Math.Max(bottom - top, 2 * Kept);
        return AtEnd(box) ? (0, Math.Min(box.Extent, page)) : (bottom - Kept, Math.Min(box.Extent, bottom - Kept + page));
    }

    /// <summary>Beside a command longer than its box: how many lines it has and, until its end has been in view, what to
    /// do; empty for one that fits.</summary>
    public static string LengthText(CommandView? view, int lines, bool approvable)
    {
        if (view is not { Overflows: true } seen) return "";
        var length = lines == 1 ? "This command is one long line." : $"This command has {lines.ToString(CultureInfo.InvariantCulture)} lines.";
        return seen.End ? length : length + (approvable ? " Scroll to the end to approve it." : " Scroll to see the rest.");
    }

    public const string ReadFirstText = "Scroll up to read the whole command.";

    public const string ShowMoreLabel = "Show more";
    public const string BackToTopLabel = "Back to top";

    /// <summary>How the request stands on a card that has shown <paramref name="view"/> of the command. While Approve waits for a part that
    /// <see cref="LengthText"/> says nothing about, this says where it is: in place of the deadline, so the buttons below don't move once it has been seen.</summary>
    public static string Status(AgentApproval approval, DateTimeOffset now, TimeZoneInfo zone, CommandView? view) =>
        !Approvable(approval, now) || view is not { } seen || Read(seen) || seen is { Overflows: true, End: false } ? Status(approval, now, zone)
        : approval.State == AgentApprovalStates.Unknown ? Status(approval, now, zone) + " " + ReadFirstText : ReadFirstText;

    /// <summary>How the request stands, in one sentence. <paramref name="now"/> and <paramref name="zone"/> place a pending request's deadline.</summary>
    public static string Status(AgentApproval approval, DateTimeOffset now, TimeZoneInfo zone) => approval.State switch
    {
        AgentApprovalStates.Pending when approval.Expires is { } until && until > now =>
            "Hermes waits until " + TimeZoneInfo.ConvertTime(until, zone).ToString("t", CultureInfo.CurrentCulture) + ", then denies it.",
        AgentApprovalStates.Pending => "Hermes is waiting for your answer.",
        AgentApprovalStates.Unknown => "Your answer may not have reached Hermes. Answer again while it waits.",
        AgentApprovalStates.Approved => "Approved to run once.",
        AgentApprovalStates.Denied => "Denied. Hermes didn't run it.",
        AgentApprovalStates.Expired => "No answer in time. Hermes didn't run it.",
        _ => "Hermes is no longer waiting for an answer.",
    };

    /// <summary>Whether Approve and Deny are offered: the request still waits, and its deadline hasn't passed.</summary>
    public static bool Answerable(AgentApproval approval, DateTimeOffset now) => approval.Pending && (approval.Expires is not { } until || until > now);

    /// <summary>For an answer whose own answer was lost: it may have reached Hermes, so nothing here offers to send it again.</summary>
    public const string LostText = "Message Link Server didn't say whether your answer reached Hermes. The request shows how it stands.";
    public const string NotAnsweredText = "Couldn't send your answer. Try again.";

    /// <summary>What to say of an answer that failed: the refusal's own words, or the connection's, where they are written to be shown.</summary>
    public static string Failed(Exception failure) => SendAnswer.Of(failure).Kind != SendAnswerKind.Refused ? LostText
        : failure is SendException or BackendException ? failure.Message : NotAnsweredText;

    /// <summary>What an answer came to, said after it: the state the server reported.</summary>
    public static string Outcome(string state) => state switch
    {
        AgentApprovalStates.Approved => "Approved. Hermes runs it once.",
        AgentApprovalStates.Denied => "Denied. Hermes won't run it.",
        AgentApprovalStates.Expired => "Too late: Hermes had stopped waiting and didn't run it.",
        AgentApprovalStates.Unknown => "Your answer may not have reached Hermes. Answer again while it waits.",
        _ => "Hermes was no longer waiting for an answer.",
    };
}

/// <summary>What a box holding a command reports, in one unit: the command's height, the box's own, how far the command is
/// scrolled in it, and the part of the box inside the visible conversation (from its top; past its edges when all of it is).</summary>
public readonly record struct CommandBox(double Extent, double Height, double Offset, double VisibleTop, double VisibleBottom);

/// <summary>What of a command waiting for approval has been in view: whether it is longer than its box, and whether its
/// start and its end have been. None yet: nothing measured.</summary>
public readonly record struct CommandView(bool Overflows, bool Start, bool End);
