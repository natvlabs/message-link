using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

public sealed record MessageTextRun(string Text, Uri? Link = null, bool Bold = false, bool Italic = false, bool Code = false, bool Strike = false);

// What a message's words show. Every service hands over plain words, so a tag or an entity in them is something a person typed and is shown as typed: read as
// markup, "<a href=…>" would let any sender put a link under words of their choosing. Only Google's own notes come as markup, and they are read as words alone.
public static class MessageText
{
    // Bare domains need a path or www prefix so dotted prose and file names stay plain text.
    // Capture the separator rather than using lookbehind, keeping the non-backtracking matcher.
    private const string Host = @"(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}";
    // An email address opens a new mail to it, as Messages for Web links one; it is never a web link.
    private static readonly Regex Urls = new(
        "(?<url>https?://[^\\s<>\"']+)|(?:^|[\\s(\\[{:;,!?])(?:(?<mail>[a-z0-9][a-z0-9._%+-]{0,63}@" + Host + ")|(?<url>(?:www\\." + Host + "(?:/[^\\s<>\"']*)?|" + Host + "/[^\\s<>\"']*)))",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    // The host must be a name or an address Windows takes too: .NET accepts "http://…:65001" (a model's elided address) with "…" as its
    // host, Windows' own Uri refuses it, and a Hyperlink given it throws, leaving the rest of a Hermes reply undrawn.
    public static Uri? WebLink(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme is "http" or "https" && RealHost(uri) && string.IsNullOrEmpty(uri.UserInfo) ? uri : null;
    // IdnHost itself throws on a server IDN refuses.
    private static bool RealHost(Uri uri)
    {
        try { return Uri.CheckHostName(uri.IdnHost) != UriHostNameType.Unknown; }
        catch (UriFormatException) { return false; }
    }
    public static bool IsWeb(Uri link) => link.Scheme is "http" or "https";
    private static Uri? MailLink(string address) =>
        Uri.TryCreate("mailto:" + address, UriKind.Absolute, out var uri) && uri.Scheme == "mailto" ? uri : null;
    private static readonly Regex Entity = new("&(?:#[0-9]+|#x[0-9a-f]+|[a-z][a-z0-9]*);", RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    // A control character or a bidi override, embedding or isolate (which turns "Invoice[RLO]fdp.exe" round to read as a PDF) is nothing anyone types: it never
    // reaches the bubble, search, a copy or a notification. The marks and joiners right-to-left words and emoji are written with stay.
    public static string Spoken(string words) => words.Any(Unspoken) ? string.Concat(words.Where(c => !Unspoken(c))) : words;
    private static bool Unspoken(char c) =>
        char.IsControl(c) && c is not ('\t' or '\n' or '\r') || (int)c is >= 0x202A and <= 0x202E || (int)c is >= 0x2066 and <= 0x2069;

    // A note Google writes into a conversation: "Link previews are off.<br />Learn more or turn on in <u>Settings</u>."
    private static bool IsMarkupNote(ChatMessage message) => message.Type == "system" && message.ChatId.StartsWith("google-direct:", StringComparison.Ordinal);
    private static string NoteWords(string markup)
    {
        var document = new HtmlDocument();
        document.LoadHtml(Cut(markup));
        var words = new StringBuilder();
        Read(document.DocumentNode, 0);
        return words.ToString();

        void Read(HtmlNode node, int depth)
        {
            if (depth > 64) return;
            if (node is HtmlTextNode text) { words.Append(Entity.Replace(text.Text, entity => WebUtility.HtmlDecode(entity.Value))); return; }
            var name = node.Name.ToLowerInvariant();
            if (node.NodeType == HtmlNodeType.Comment || name is "script" or "style") return;
            if (name == "br") { words.Append('\n'); return; }
            var block = name is "p" or "div" or "li";
            void Break() { if (block && words.Length > 0 && words[^1] != '\n') words.Append('\n'); }
            Break();
            foreach (var child in node.ChildNodes) Read(child, depth + 1);
            Break();
        }
    }
    private static string Cut(string text) => text.Length > 65536 ? text[..65536] + "…" : text;

    /// <summary>
    /// Builds the patterns before a row needs them. They are made, and their matchers built, on first use, which would be the first
    /// conversation's first row on the interface thread; the app calls this off it as it starts.
    /// </summary>
    public static void Warm() => _ = Parse("Warm https://example.com/a www.example.com/b example.com/c mail@example.com");

    /// <summary>Words a message shows (<see cref="PlainText(ChatMessage)"/>) as the bubble draws them: each address and mail address in them a link to itself.</summary>
    public static IReadOnlyList<MessageTextRun> Parse(string words)
    {
        var runs = new List<MessageTextRun>();
        Linked(PlainText(words), runs, bold: false, italic: false, code: false, strike: false);
        return runs;
    }
    // Words as runs in one style, each address and mail address in them a link of its own (Parse, HermesMarkdown).
    internal static void Linked(string value, List<MessageTextRun> runs, bool bold, bool italic, bool code, bool strike)
    {
        var position = 0;
        foreach (Match match in Urls.Matches(value))
        {
            if (match.Groups["mail"] is { Success: true } mail)
            {
                // Followed by a path it is not an address anyone writes to; it stays plain.
                if (mail.Index + mail.Length < value.Length && value[mail.Index + mail.Length] == '/') continue;
                var mailbox = mail.Value.TrimEnd('.');
                if (mail.Index > position) runs.Add(new(value[position..mail.Index], null, bold, italic, code, strike));
                runs.Add(new(mailbox, MailLink(mailbox), bold, italic, code, strike));
                position = mail.Index + mailbox.Length;
                continue;
            }
            var address = match.Groups["url"];
            var explicitScheme = address.Value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                address.Value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
            // Do not turn a suffix inside another URI scheme into a separate web link.
            if (!explicitScheme && address.Index > 0 && value[address.Index - 1] == ':')
            {
                var start = address.Index - 2;
                while (start >= 0 && char.IsLetter(value[start])) start--;
                var prefix = value[(start + 1)..(address.Index - 1)].ToLowerInvariant();
                if (prefix is "javascript" or "data" or "mailto" or "file" or "ftp" or "tel") continue;
            }
            var target = value[address.Index..new WrittenAddress(value, address.Index).End(address.Index + address.Length)];
            if (address.Index > position) runs.Add(new(value[position..address.Index], null, bold, italic, code, strike));
            runs.Add(new(target, WebLink(explicitScheme ? target : "https://" + target), bold, italic, code, strike));
            position = address.Index + target.Length;
        }
        if (position < value.Length) runs.Add(new(value[position..], null, bold, italic, code, strike));
    }
    // An address written in [text] from [from] on, and where it ends: the punctuation after one, and the brackets closed after it that it never opened, belong to
    // the sentence around it. Asked again further on, it counts only the brackets since, so a line of many pieces is read in one pass.
    internal sealed class WrittenAddress(string text, int from)
    {
        private readonly int from = from;
        private int read = from, round, square;

        // Where the address ends if nothing after [to] is part of it; [to] never goes back.
        public int End(int to)
        {
            for (; read < to; read++)
                switch (text[read]) { case ')': round++; break; case '(': round--; break; case ']': square++; break; case '[': square--; break; }
            while (to > from && text[to - 1] is '.' or ',' or ';' or ':' or '!' or '?') to--;
            for (var extra = round; extra > 0 && to > from && text[to - 1] == ')'; extra--) to--;
            for (var extra = square; extra > 0 && to > from && text[to - 1] == ']'; extra--) to--;
            return to;
        }
    }
    /// <summary>Words that are no message's own (a caption, a transcript, a label), as they are shown.</summary>
    public static string PlainText(string words) => Spoken(Cut(words)).TrimEnd('\n');
    /// <summary>A message's words as its bubble, a copy, a search result, a notification and the console show them.</summary>
    public static string PlainText(ChatMessage message) => message.Text is not { } text ? "" : PlainText(IsMarkupNote(message) ? NoteWords(text) : text);
    /// <summary>A message's words for what sends them again (Edit, Forward): as they came, with the characters its bubble leaves undrawn. A note's are read.</summary>
    public static string OwnText(ChatMessage message) => IsMarkupNote(message) ? PlainText(message) : message.Text ?? "";
    /// <summary>A reply Hermes wrote, which the bubble draws from its Markdown (HermesMarkdown).</summary>
    public static bool IsMarkdown(ChatMessage message) =>
        !message.IsOutgoing && !message.IsDeleted && !message.IsHidden && HermesIds.Owns(message.ChatId) && !string.IsNullOrWhiteSpace(message.Text);
    /// <summary>
    /// A message's words to read at a glance, in the list's preview line and a notification: a Hermes reply without its Markdown marks.
    /// A copy, search and mlink keep the words as written (PlainText).
    /// </summary>
    public static string Readable(ChatMessage message) => IsMarkdown(message) ? HermesMarkdown.PlainText(message.Text) : PlainText(message);
}
