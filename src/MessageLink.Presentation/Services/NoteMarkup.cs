using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace MessageLink.Presentation.Services;

/// <summary>
/// The notes Google writes into a conversation, which it sends with a little HTML: "Link previews are off.&lt;br /&gt;Learn more or turn on in
/// &lt;u&gt;Settings&lt;/u&gt;." The phone reads them alike (its NoteMarkup, held to Fixtures/note-words-cases.json).
/// </summary>
public static partial class NoteMarkup
{
    // What may follow a tag's name: name=value, or one of the few that stand alone. No tag has more than a handful.
    private const string Attribute =
        """(?:[a-z][a-z0-9:_-]*[ \t\r\n]*=[ \t\r\n]*(?:"[^"]*"|'[^']*'|[^ \t\r\n"'<>=]+)|async|compact|defer|hidden|nowrap|reversed)""";
    // Only HTML's own styling is markup. Anything else in angle brackets is a name someone gave a group, which a note repeats ("<3 Family", "<Family>",
    // "<b sides>").
    [GeneratedRegex("<(?<end>/?)(?<name>a|b|big|br|div|em|font|i|li|ol|p|script|small|span|strong|style|sub|sup|u|ul)(?:[ \\t\\r\\n]+" + Attribute + "){0,20}[ \\t\\r\\n]*/?>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Tag();
    [GeneratedRegex("&(?:#[0-9]+|#x[0-9a-f]+|[a-z][a-z0-9]*);", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Entity();
    // What an app from before this reader, whose HTML parser knows no names, takes for the start of a tag or a comment.
    [GeneratedRegex(@"<[\p{L}/!?]", RegexOptions.CultureInvariant)]
    private static partial Regex ReadsAsTag();

    /// <summary>What a note says: its words, a new line for a break or a paragraph, and no tag, link or character nobody types.</summary>
    public static string Words(string markup)
    {
        var words = new StringBuilder();
        var tags = Tag().Matches(markup);
        var from = 0;
        for (var i = 0; i < tags.Count; i++)
        {
            Say(tags[i].Index);
            var name = Name(tags[i]);
            // What a script or a style holds is nothing the note says.
            if (name is "script" or "style" && !Ends(tags[i]))
                for (var close = i + 1; close < tags.Count; close++)
                    if (Ends(tags[close]) && Name(tags[close]) == name) { i = close; break; }
            if (name == "br" || name is "p" or "div" or "li" && words.Length > 0 && words[^1] != '\n') words.Append('\n');
            from = tags[i].Index + tags[i].Length;
        }
        Say(markup.Length);
        return MessageText.Spoken(words.ToString()).TrimEnd('\n');

        void Say(int to) => words.Append(Entity().Replace(markup[from..to], entity => WebUtility.HtmlDecode(entity.Value)));
        static string Name(Match tag) => tag.Groups["name"].Value.ToLowerInvariant();
        static bool Ends(Match tag) => tag.Groups["end"].Length > 0;
    }

    /// <summary>
    /// The note as the server passes it on: its words, or as it came when those would be read as markup again (a group someone named "&lt;b&gt;", or
    /// "&lt;Family&gt;" by an older app). Every reader reads a note once more, for the rows saved before the server did.
    /// </summary>
    public static string Kept(string markup) => Words(markup) is var words && Words(words) == words && !ReadsAsTag().IsMatch(words) ? words : markup;
}
