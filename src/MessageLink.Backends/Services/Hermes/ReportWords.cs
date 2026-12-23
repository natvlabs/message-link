using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services.Hermes;

/// <summary>
/// What a turn tells Hermes of a report's words: only what a bubble draws of them. A report is Markdown, and the clients
/// draw nothing of some of it: a link's definition or title, the address of one that doesn't open or whose words name
/// another site, what follows a code fence, a table row's cells past its heading's. The person answering the report never saw those, so Hermes isn't told them either. The bubble
/// keeps the words as posted.
/// </summary>
/// <remarks>Read a line at a time, without telling whether a line is inside a code block: where the clients and this
/// could disagree about that, words would reach Hermes unseen. So a piece of code written like one of these loses that
/// piece here, and nothing unseen is kept. For the same reason each of these is looked for on the text as written, from
/// every place it could start, and all that any of them covers goes: a client that cuts a row in the middle of one link
/// reads the next from its own start. A table past what a message draws is shown as written, and its extra cells are left
/// out here all the same.</remarks>
internal static partial class ReportWords
{
    // What a line can start with before its own words: indents, quote marks, and list bullets and numbers.
    private const string Start = @"^(?:[ \t>]|[-*+][ \t]|\d{1,9}[.)][ \t])*";

    [GeneratedRegex(@"&#(?:[0-9]{1,7}|[xX][0-9a-fA-F]{1,6});")]
    private static partial Regex Numbered();
    [GeneratedRegex(Start + @"(?:`{3,}(?=[^`\n]*$)|~{3,})(?<unseen>[^\n]*)$", RegexOptions.Multiline)]
    private static partial Regex Fence();
    [GeneratedRegex(Start + @"(?=(?<label>\[(?:[^\[\]\\]|\\[\s\S]){1,999}\]:))", RegexOptions.Multiline)]
    private static partial Regex Label();
    [GeneratedRegex(@"\](?=(?<unseen>\[(?:[^\[\]\\]|\\[\s\S]){0,999}\]))")]
    private static partial Regex Reference();
    [GeneratedRegex(@"\n[ \t]*(?=\n)")]
    private static partial Regex BlankLine();
    [GeneratedRegex(@"&[a-zA-Z][a-zA-Z0-9]*;")]
    private static partial Regex Named();
    [GeneratedRegex(@"^[ \t>]*(?:[-*+][ \t]+|\d{1,9}[.)][ \t]+)*\|?[ \t]*:?-+:?[ \t]*(?:\|[ \t]*:?-+:?[ \t]*)*\|?[ \t]*$")]
    private static partial Regex Ruled();
    // What a table's heading can start with before its first cell.
    [GeneratedRegex(@"^(?:[\s>]|[-*+]\s|\d{1,9}[.)]\s)*")]
    private static partial Regex Lead();

    public static string Shown(string text)
    {
        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        // A report kept by an earlier version may still hold characters nobody can see. They stay in place while it is
        // read, since a client may take one for a space, and go at the end. The PC takes some out before it reads the
        // Markdown, so such a report is read both ways.
        var unseen = Undrawn(text);
        var spoken = MessageText.Spoken(text);
        if (spoken.Length < text.Length)
        {
            var window = Undrawn(spoken);
            for (int i = 0, m = 0; m < spoken.Length; i++)
                if (text[i] == spoken[m]) unseen[i] |= window[m++];
        }
        var told = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
            if (!unseen[i]) told.Append(text[i]);
        return AgentReportRules.Clean(told.ToString());
    }

    // Which characters of a report one of the clients doesn't draw.
    private static bool[] Undrawn(string text)
    {
        var unseen = new bool[text.Length];
        void Hide(int from, int to) => Array.Fill(unseen, true, from, to - from);
        void HideAll(Regex written)
        {
            foreach (Match found in written.Matches(text))
                if (found.Groups["unseen"] is var part) Hide(part.Index, part.Index + part.Length);
        }
        // Worked out only for a text with a link that could: it is drawn twice for it.
        Func<LinkTarget, bool>? opens = null;
        void HideTarget(int from, LinkTarget? target)
        {
            if (target is not { } link) return;
            // A link that opens keeps its address between its brackets.
            if (MessageText.WebLink(Address(text, link)) is null || !(opens ??= Opening(text))(link)) { Hide(from, link.End); return; }
            Hide(from + 1, link.From);
            Hide(link.To, link.End - 1);
        }
        // A phone draws a character written as its number, so nothing of one nobody can see.
        foreach (Match number in Numbered().Matches(text))
            if (UnseenText.Replace(WebUtility.HtmlDecode(number.Value), "").Length == 0) Hide(number.Index, number.Index + number.Length);
        HideAll(Fence());
        // A link by reference shows its words alone where its definition is known.
        var defined = false;
        foreach (Match found in Label().Matches(text))
        {
            var label = found.Groups["label"];
            if (Definition(text, label.Index + label.Length) is not (>= 0 and var end)) continue;
            Hide(label.Index, end);
            defined = true;
        }
        if (defined) HideAll(Reference());
        var (phone, window) = (AddressEnds(text, phone: true), AddressEnds(text, phone: false));
        for (var at = text.IndexOf("](", StringComparison.Ordinal); at >= 0; at = text.IndexOf("](", at + 1, StringComparison.Ordinal))
        {
            HideTarget(at + 1, PhoneTarget(text, at + 1, phone));
            HideTarget(at + 1, WindowTarget(text, at + 1, window));
        }
        HideCells(text, Hide);
        return unseen;
    }

    private static string Address(string text, LinkTarget link) => text[link.From..link.To] is ['<', .. var inside, '>'] ? inside : text[link.From..link.To];

    // Tells whether a link of this text opens on every client, as the PC's own renderer draws it. A phone reads "&#46;" as
    // the dot it names and the PC as typed, which can make a name of another site, so it has to open both ways. No address
    // is told from a block where that can't be worked out: one with a character's name only the phone knows ("&period;"),
    // with a picture, of which a phone draws only the description, or with a table, in which a phone opens no link. The
    // whole block, as a phone's table takes in lines the PC draws under it.
    private static Func<LinkTarget, bool> Opening(string text)
    {
        var (typed, read) = (Links(text), Links(WebUtility.HtmlDecode(text)));
        var unsure = new bool[text.Length];
        foreach (var block in BlankLine().EnumerateSplits(text))
        {
            var words = text[block];
            if (words.Contains("![", StringComparison.Ordinal) || HasTable(words) || Named().Matches(words).Any(name => WebUtility.HtmlDecode(name.Value) == name.Value)) unsure.AsSpan(block).Fill(true);
        }
        return link =>
        {
            var address = Address(text, link);
            return !unsure[link.From] && typed.Contains(address) && read.Contains(WebUtility.HtmlDecode(address));
        };

        static HashSet<string> Links(string text) => [.. HermesMarkdown.Parse(text)
            .SelectMany(block => block.Runs.Concat((block.Rows ?? []).SelectMany(row => row.SelectMany(cell => cell))))
            .Select(run => run.Link).OfType<Uri>().Where(MessageText.IsWeb).Select(link => link.OriginalString)];
    }

    // ---- A link's parts ----
    // Read by hand: as patterns, a break and an address could both take the same quote marks, and one that didn't close
    // was tried with every way to share them out. Here each part is read once from each place a link could start.

    // What is between a link's brackets: where its address is, and where the closing bracket ends.
    private readonly record struct LinkTarget(int From, int To, int End);

    // Past a break between a link's parts, which may go on to another quoted line.
    private static int AfterBreak(string text, int at)
    {
        while (at < text.Length && Breaks(text[at])) at++;
        return at;
    }
    private static bool Breaks(char c) => c == '>' || char.IsWhiteSpace(c);

    // A phone ends an address at a plain space or a control character, and keeps a no-break space in it.
    private static bool InAddress(char c) => c != ' ' && !char.IsControl(c);

    private static int AfterBlanks(string text, int at)
    {
        while (at < text.Length && text[at] is ' ' or '\t') at++;
        return at;
    }

    // Where a line that has only blanks left ends, as a phone counts them; -1 when it has more.
    private static int LineEnd(string text, int at)
    {
        while (at < text.Length && text[at] is ' ' or '\t' or '\v' or '\f') at++;
        return at == text.Length || text[at] == '\n' ? at : -1;
    }

    // Past the title that starts here; -1 when none does, or it doesn't close.
    private static int AfterTitle(string text, int at)
    {
        if (at >= text.Length || text[at] is not ('"' or '\'' or '(')) return -1;
        var close = text[at] == '(' ? ')' : text[at];
        for (var i = at + 1; i < text.Length; i++)
            if (text[i] == close) return i + 1;
            else if (text[i] == '\\') i++;
            else if (text[i] == '(' && close == ')') return -1;
        return -1;
    }

    // Past the address between < and > that starts here; -1 when none does.
    private static int AfterAngled(string text, int at)
    {
        if (at >= text.Length || text[at] != '<') return -1;
        for (var i = at + 1; i < text.Length && text[i] is not ('<' or '\n'); i++)
            if (text[i] == '>') return i + 1;
            else if (text[i] == '\\' && ++i < text.Length && text[i] == '\n') return -1;
        return -1;
    }

    // Where a definition ends, from past its label's colon; -1 when it isn't one.
    private static int Definition(string text, int at)
    {
        var from = AfterBreak(text, at);
        var end = -1;
        if (AfterAngled(text, from) is >= 0 and var angled)
        {
            end = Titled(AfterBreak(text, angled), angled);
            if (end < 0) end = LineEnd(text, angled);
            if (end >= 0) return end;
        }
        // The address may end after any of its characters, or be a quote mark of the break itself: the last that can.
        // All that end inside one break share the title after it.
        var (title, titled) = (-1, -1);
        for (var i = at; i < text.Length && (i < from || InAddress(text[i])); i++)
        {
            if (!InAddress(text[i])) continue;
            var to = i + 1;
            if (LineEnd(text, to) is >= 0 and var line) end = line;
            if (to == text.Length || !Breaks(text[to])) continue;
            if (to >= title) titled = Titled(title = AfterBreak(text, to), to);
            if (titled >= 0) end = titled;
        }
        return end;

        int Titled(int start, int address) => start > address && AfterTitle(text, start) is >= 0 and var close ? LineEnd(text, close) : -1;
    }

    // Where an address that starts at each place of the text ends: at a space, or a closing bracket with no opening one
    // before it. Its brackets have to pair on a phone (-1 when they don't), which leaves out one after a backslash.
    private static int[] AddressEnds(string text, bool phone)
    {
        var ends = new int[text.Length + 1];
        ends[text.Length] = text.Length;
        for (var i = text.Length - 1; i >= 0; i--)
            if (text[i] == ')' || (phone ? !InAddress(text[i]) : char.IsWhiteSpace(text[i]))) ends[i] = i;
            else if (text[i] == '(') ends[i] = ends[i + 1] is >= 0 and var close && close < text.Length && text[close] == ')' ? ends[close + 1] : phone ? -1 : ends[i + 1];
            else ends[i] = ends[phone && text[i] == '\\' && i + 1 < text.Length && InAddress(text[i + 1]) ? i + 2 : i + 1];
        return ends;
    }

    // What a phone reads from a link's opening bracket.
    private static LinkTarget? PhoneTarget(string text, int at, int[] ends)
    {
        var from = AfterBreak(text, at + 1);
        if (AfterAngled(text, from) is >= 0 and var angled && Close(angled) is >= 0 and var end) return new(from, angled, end);
        if (ends[from] is >= 0 and var to && Close(to) is >= 0 and var closed) return new(from, to, closed);
        // No address, or a quote mark of the break.
        return Close(at + 1) is >= 0 and var none ? new(at + 1, at + 1, none) : null;

        int Close(int address)
        {
            var i = AfterBreak(text, address);
            if (i > address && AfterTitle(text, i) is >= 0 and var titled) i = AfterBreak(text, titled);
            return i < text.Length && text[i] == ')' ? i + 1 : -1;
        }
    }

    // What the PC reads there: a backslash is a character of the address or the title, brackets needn't pair, and an
    // address between < and > may go on to another line, whose first ones may be quote marks.
    private static LinkTarget? WindowTarget(string text, int at, int[] ends)
    {
        var from = AfterBlanks(text, at + 1);
        LinkTarget? last = null;
        var quoted = false;
        for (var i = from; i < text.Length && text[from] == '<' && text.IndexOf('>', i) is >= 0 and var mark; i = mark + 1)
        {
            if (Close(mark + 1) is >= 0 and var end) last = new(from, mark + 1, end);
            var before = text.AsSpan(i, mark - i);
            var line = before.LastIndexOf('\n');
            quoted = (quoted || line >= 0) && before[(line + 1)..].Trim(" \t").IsEmpty;
            if (!quoted) break;
        }
        if (last is not null) return last;
        if (Close(ends[from]) is >= 0 and var closed) return new(from, ends[from], closed);
        return Close(at + 1) is >= 0 and var none ? new(at + 1, at + 1, none) : null;

        int Close(int address)
        {
            var i = AfterBlanks(text, address);
            if (i < text.Length && text[i] is '"' or '\'' && text.IndexOf(text[i], i + 1) is >= 0 and var titled) i = AfterBlanks(text, titled + 1);
            return i < text.Length && text[i] == ')' ? i + 1 : -1;
        }
    }

    // Each row of a table cut to the cells its heading, or the line ruled under it, has: the fewest any client counts
    // (the PC keeps a pipe between backticks in its cell and a list's bullet as one, the phone neither). Kept until a
    // blank line. A line without a pipe ends the table on the PC and not on the phone, so what looks like another
    // heading before that may start a table on one of them only: it can lower the count, never raise it.
    private static void HideCells(string text, Action<int, int> hide)
    {
        int? columns = null;
        // How many quote marks a row has before its cells; any more are words of its first one, as is one inside a list to the PC.
        var quotes = 0;
        var above = "";
        var at = 0;
        foreach (var line in text.Split('\n'))
        {
            if (IsRuled(above, line))
            {
                var start = Lead().Match(above).Length;
                var marks = above.TakeWhile(c => c is ' ' or '\t' or '>').Count(c => c == '>');
                var cells = Math.Min(Math.Min(Cells(above, start).Count, Cells(above, start, code: true).Count), Cells(line, Unquoted(line, marks)).Count);
                (columns, quotes) = (Math.Min(columns ?? cells, cells), columns is null ? marks : Math.Min(quotes, marks));
            }
            else if (columns is { } most)
            {
                var start = Unquoted(line, quotes);
                if (line.AsSpan(start).Trim(" \t").IsEmpty) columns = null;
                else if (Cells(line, start) is var ends && ends.Count > most) hide(at + (most == 0 ? 0 : ends[most - 1]), at + line.Length);
            }
            above = line;
            at += line.Length + 1;
        }
    }

    // Whether a line is the one ruled under a table's heading.
    private static bool IsRuled(string above, string line) => line.Contains('|') && above.Contains('|') && Ruled().IsMatch(line);

    private static bool HasTable(string block)
    {
        var lines = block.Split('\n');
        return lines.Zip(lines.Skip(1)).Any(pair => IsRuled(pair.First, pair.Second));
    }

    // Where a line's words start after at most this many quote marks.
    private static int Unquoted(string line, int marks)
    {
        var start = 0;
        for (var i = 0; i < line.Length && (line[i] is ' ' or '\t' || line[i] == '>' && marks-- > 0); i++) start = i + 1;
        return start;
    }

    // Where each of a row's cells ends. A pipe after a backslash is a word, as is one between backticks when asked.
    private static List<int> Cells(string line, int start, bool code = false)
    {
        var ends = new List<int>();
        var end = line.TrimEnd().Length;
        if (start < end && line[start] == '|') start++;
        var inside = false;
        for (var i = start; i < end; i++)
        {
            if (line[i] == '\\' && i + 1 < end && line[i + 1] == '|') i++;
            else if (line[i] == '`') inside = code && !inside;
            else if (line[i] == '|' && !inside) ends.Add(i);
        }
        if (end > start && (ends.Count == 0 || ends[^1] != end - 1)) ends.Add(end);
        return ends;
    }
}
