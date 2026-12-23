using System.Globalization;
using System.Text;
using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>
/// The sites the words of one drawn line name, and so which links may stand in it. Words like "Learn more" stand for any link; words with a site's name in
/// them stand only for that site, or the reader is sent somewhere the words deny. The whole line is read, as links that touch read as one name to the eye
/// whatever each one's own words are. The phone holds the same rule (LinkWords.kt), and both read Fixtures/link-words-cases.json.
/// </summary>
internal sealed class LinkWords
{
    // Endings of common files that are no top-level domain: "report.pdf" can't be a site. One that is both ("md", "py", "sh", "zip") reads as a site,
    // unless it is the very file the link opens (FileOf).
    private static readonly HashSet<string> FileEndings = new(StringComparer.Ordinal)
    {
        "pdf", "doc", "docx", "xls", "xlsx", "ppt", "pptx", "csv", "txt", "rtf", "odt", "ods", "epub", "png", "jpg", "jpeg", "gif", "webp", "heic", "svg",
        "wav", "avi", "mkv", "webm", "ics", "vcf", "log", "ini", "cfg", "conf", "yaml", "yml", "toml", "json", "xml", "html", "htm", "css", "js", "jsx", "ts", "tsx",
        "cs", "kt", "go", "rb", "php", "cpp", "sql", "bat", "cmd", "exe", "msi", "dll", "apk", "iso", "tar", "gz", "rar", "bak", "tmp", "db", "ipynb",
    };
    // Source and text files Hermes links by name whose endings are small countries' domains too.
    private static readonly string[] FileDomains = [".md", ".py", ".rs", ".sh"];
    private static readonly string[] Schemes = ["https://", "http://"];
    private static readonly IdnMapping Idn = new();

    // A site named in the characters [From, To) of the line, its path included; no Site: an address no link would open as written.
    private readonly record struct Named(int From, int To, string? Site);
    private readonly string line;
    private readonly int[] pieces;
    private readonly List<Named> names;

    /// <param name="pieces">Where each piece of the line starts, in order: a style, a link, an address the link finder found (MessageText.Linked).</param>
    public LinkWords(string line, int[] pieces)
    {
        this.line = line;
        this.pieces = pieces;
        names = Names(0, line.Length);
    }

    /// <summary>Whether the characters [<paramref name="from"/>, <paramref name="to"/>) may be a link to <paramref name="link"/>, by their own words and by what they read as in the line.</summary>
    public bool StandFor(int from, int to, Uri link)
    {
        if (Site(link.IdnHost) is not { } target) return false;
        var words = line[from..to];
        // The link's own address, or the file it opens, with nothing touching it.
        var itself = words == link.OriginalString || words == FileOf(link);
        bool Agrees(Named name) => name.Site is { } site && site == target || itself && name.From == from && name.To == to;
        if (!Names(from, to).TrueForAll(Agrees)) return false;
        // The first name that ends past the link's start: they are in order and never overlap.
        int low = 0, high = names.Count;
        while (low < high) { var middle = (low + high) / 2; if (names[middle].To <= from) low = middle + 1; else high = middle; }
        for (; low < names.Count && names[low].From < to; low++) if (!Agrees(names[low])) return false;
        return true;
    }

    private static string? FileOf(Uri link)
    {
        var name = link.AbsolutePath[(link.AbsolutePath.LastIndexOf('/') + 1)..];
        return FileDomains.Any(ending => name.EndsWith(ending, StringComparison.OrdinalIgnoreCase)) ? name : null;
    }

    // The sites named in the characters [first, last) of the line, read as if they stood alone.
    private List<Named> Names(int first, int last)
    {
        var found = new List<Named>();
        var (text, at) = Read(line[first..last]);
        // Where the address before was drawn as ending, in what was read and in the line: a name that starts in it counts only when it goes on past there.
        var (cut, cutAt) = (0, first);
        for (var i = 0; i < text.Length;)
        {
            var start = i;
            if (Schemes.FirstOrDefault(scheme => string.CompareOrdinal(text, start, scheme, 0, scheme.Length) == 0) is { } scheme)
            {
                var from = i + scheme.Length;
                var (end, to) = AddressEnd(start, from);
                var authority = text[from..end];
                if (authority.IndexOfAny(['/', '\\', '?', '#']) is var path and >= 0) authority = authority[..path];
                authority = authority.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']');
                // Credentials in it, or a host that is no name: no link opens it as written.
                if (authority.Length > 0) Add(start, to, authority.Contains('@') ? null : Site(WithoutPort(authority)));
                i = After(from, end, to);
                continue;
            }
            if (!InName(text, i)) { i++; continue; }
            while (i < text.Length && (InName(text, i) || text[i] == '.' && i + 1 < text.Length && InName(text, i + 1))) i++;
            var name = text[start..i].Trim('-', '_');
            if (i <= cut || !IsSite(name)) continue;
            // The address's own path may hold a dotted name of its own.
            if (i < text.Length && text[i] == ':') while (++i < text.Length && char.IsAsciiDigit(text[i])) { }
            var rest = i;
            var (ended, until) = i < text.Length && text[i] is '/' or '?' or '#' ? AddressEnd(start, i) : (i, first + at[i]);
            Add(start, until, Site(name));
            i = After(rest, ended, until);
        }
        return found;

        void Add(int start, int to, string? site) => found.Add(new(Math.Max(first + at[start], cutAt), to, site));

        // Where the address read from [start] ends, looked for from [i] on, in what was read and in the line: where the finder would end it, or before a piece
        // of the line when the finder would leave out the end of what is drawn up to there. With nothing to leave out, the eye reads on into that piece.
        (int End, int To) AddressEnd(int start, int i)
        {
            var (address, begin) = (new MessageText.WrittenAddress(line, first + at[start]), i);
            var piece = Array.BinarySearch(pieces, first + at[i] + 1);
            // Pieces with no words start at the same place: any one of them will do.
            if (piece < 0) piece = ~piece;
            for (; i < text.Length && !EndsAddress(line[first + at[i]]); i++)
                for (; piece < pieces.Length && pieces[piece] <= first + at[i]; piece++)
                {
                    var to = address.End(pieces[piece]);
                    if (to == pieces[piece]) continue;
                    while (i > begin && first + at[i - 1] >= to) i--;
                    return (i, to);
                }
            return (i, first + at[i]);
        }

        // Where reading goes on after an address with its host or path from [begin]. Ended before a piece of the line, its last word may still go on in that
        // piece: ",bank." and a link "example" after it read as one name.
        int After(int begin, int end, int to)
        {
            if (end == text.Length || first + at[end] > to || EndsAddress(line[first + at[end]])) return end;
            (cut, cutAt) = (end, to);
            while (end > begin && (text[end - 1] == '.' || InName(text, end - 1))) end--;
            return end;
        }
    }

    // The words as the eye reads them, and where each character read stands in them: without characters that draw nothing, and with letters and dots that are
    // only another form of a plain one (full width, mathematical) made plain, a letter and its marks at a time. An ideographic full stop is a dot between
    // plain letters alone; between ideographs it ends a sentence.
    private static (string Text, int[] At) Read(string words)
    {
        var text = new StringBuilder(words.Length);
        var at = new List<int>(words.Length + 1);
        for (var i = 0; i < words.Length;)
        {
            var from = i;
            var letter = Next(words, ref i);
            if (IsUnseen(letter)) continue;
            if (letter.IsAscii && (i == words.Length || char.IsAscii(words[i]))) { text.Append(char.ToLowerInvariant((char)letter.Value)); at.Add(from); continue; }
            var whole = new StringBuilder(letter.ToString());
            for (var next = i; next < words.Length; i = next)
            {
                var mark = Next(words, ref next);
                if (IsUnseen(mark)) continue;
                if (!IsMark(mark)) break;
                whole.Append(mark.ToString());
            }
            text.Append(whole.ToString().Normalize(NormalizationForm.FormKC).ToLowerInvariant());
            while (at.Count < text.Length) at.Add(from);
        }
        at.Add(words.Length);
        for (var i = 1; i + 1 < text.Length; i++)
            if (text[i] == '\u3002' && char.IsAsciiLetterOrDigit(text[i - 1]) && char.IsAsciiLetterOrDigit(text[i + 1])) text[i] = '.';
        return (text.ToString(), [.. at]);
    }

    // Half of a character standing alone reads as the one drawn for it, and so does a code that is no character: neither has a plain form, and asking for one
    // throws.
    private static Rune Next(string words, ref int at)
    {
        Rune.DecodeFromUtf16(words.AsSpan(at), out var rune, out var length);
        at += length;
        return rune.Value is >= 0xFDD0 and <= 0xFDEF || (rune.Value & 0xFFFE) == 0xFFFE ? Rune.ReplacementChar : rune;
    }

    // A separator of lines or paragraphs draws nothing either, but parts what it stands between.
    private static bool IsUnseen(Rune rune) => UnseenText.IsUnseen(rune) && !Rune.IsWhiteSpace(rune);

    private static bool IsMark(Rune rune) =>
        Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    // Any alphabet's letters and marks, so a name spelled with a lookalike is still a name, and not the one it looks like.
    private static bool InName(string text, int at)
    {
        if (text[at] is '-' or '_') return true;
        var rune = Rune.GetRuneAt(text, char.IsLowSurrogate(text[at]) ? at - 1 : at);
        return Rune.IsLetterOrDigit(rune) || IsMark(rune);
    }

    private static bool IsSite(string name)
    {
        var labels = name.Split('.');
        if (labels.Length < 2) return false;
        if (labels.Length == 4 && labels.All(label => label.Length is >= 1 and <= 3 && label.All(char.IsAsciiDigit) && int.Parse(label, CultureInfo.InvariantCulture) <= 255)) return true;
        var last = labels[^1];
        return last.StartsWith("xn--", StringComparison.Ordinal) ||
            last.Length >= 2 && !last.Any(c => char.IsDigit(c) || c is '-' or '_') && !FileEndings.Contains(last);
    }

    private static bool EndsAddress(char c) => char.IsWhiteSpace(c) || c is '<' or '>' or '"' or '\'';

    private static string WithoutPort(string authority)
    {
        var colon = authority.LastIndexOf(':');
        return colon > authority.LastIndexOf(']') && authority[(colon + 1)..].All(char.IsAsciiDigit) ? authority[..colon] : authority;
    }

    // A host in the form it is looked up by, without "www."; null for one that is no name. No name is longer than this in its plain form, and working that
    // out for one as long as a message could take minutes.
    private const int MaxName = 253;
    private static string? Site(string host)
    {
        host = host.Trim('[', ']').TrimEnd('.').ToLowerInvariant();
        if (host.Length is 0 or > MaxName) return null;
        try { if (!host.All(char.IsAscii)) host = Idn.GetAscii(host); }
        catch (ArgumentException) { return null; }
        return host.Length > MaxName ? null : host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }
}
