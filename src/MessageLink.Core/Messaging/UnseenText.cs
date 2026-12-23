using System.Globalization;
using System.Text;

namespace MessageLink.Core.Messaging;

/// <summary>
/// The characters a person cannot see in a text: controls, format characters (bidirectional marks, zero-width marks, tag
/// letters), variation selectors and letters drawn as nothing. The one owner of the question, so a command shown for
/// approval and a report handed to an agent never say something the screen doesn't. Line breaks and tabs are seen, and so
/// is what an emoji or a script needs to be drawn as it is: a joiner or selector inside an emoji, the three flags spelled
/// in tag letters, and the joiners between letters of the scripts that use them.
/// </summary>
public static class UnseenText
{
    // England, Scotland and Wales: the only flags spelled in tag letters. Any other spelling draws a black flag and
    // hides its words.
    private static readonly string[] TagFlags = [.. new[] { "gbeng", "gbsct", "gbwls" }.Select(name => string.Concat(name.Select(c => char.ConvertFromUtf32(0xE0000 + c))) + char.ConvertFromUtf32(0xE007F))];

    /// <summary>Whether <paramref name="text"/> has a character nobody can see.</summary>
    public static bool Any(string text) => Replace(text, "\uFFFD") != text;

    /// <summary><paramref name="text"/> with <paramref name="mark"/> in place of each character nobody can see.</summary>
    public static string Replace(string text, string mark)
    {
        var kept = new StringBuilder(text.Length);
        // The rune drawn before this one, as kept; default at the start.
        Rune last = default;
        for (var i = 0; i < text.Length;)
        {
            if (Rune.DecodeFromUtf16(text.AsSpan(i), out var rune, out var length) != System.Buffers.OperationStatus.Done)
            {
                kept.Append(text, i, length);
                (last, i) = (default, i + length);
                continue;
            }
            if (rune.Value == 0x1F3F4 && TagFlags.FirstOrDefault(tags => string.CompareOrdinal(text, i + length, tags, 0, tags.Length) == 0) is { } flag) length += flag.Length;
            else if (IsUnseen(rune) && !Joins(last, rune, i + length < text.Length && Rune.TryGetRuneAt(text, i + length, out var next) ? next : default))
            {
                kept.Append(mark);
                i += length;
                continue;
            }
            kept.Append(text, i, length);
            (last, i) = (rune, i + length);
        }
        return kept.ToString();
    }

    /// <summary>Whether <paramref name="rune"/> draws nothing of its own, whatever is around it.</summary>
    public static bool IsUnseen(Rune rune) => rune.Value is not ('\n' or '\r' or '\t') && (Rune.IsControl(rune)
        // Arabic's and Kaithi's number signs are format characters that are drawn.
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format && rune.Value is not ((>= 0x0600 and <= 0x0605) or 0x06DD or 0x070F or 0x0890 or 0x0891 or 0x08E2 or 0x110BD or 0x110CD)
        || Rune.GetUnicodeCategory(rune) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
        // Outside those categories: the combining grapheme joiner, the Hangul fillers, Khmer's inherent vowels, the
        // Mongolian and other variation selectors, the braille blank, and the planes' unassigned ignorable characters.
        || rune.Value is 0x034F or 0x115F or 0x1160 or 0x17B4 or 0x17B5 or (>= 0x180B and <= 0x180F) or 0x2065 or 0x2800 or 0x3164
            or (>= 0xFE00 and <= 0xFE0F) or 0xFFA0 or (>= 0xFFF0 and <= 0xFFF8) or (>= 0xE0000 and <= 0xE0FFF));

    // A selector or joiner that changes how the characters beside it are drawn.
    private static bool Joins(Rune before, Rune rune, Rune after) => rune.Value switch
    {
        0xFE0E or 0xFE0F => Symbol(before) || after.Value == 0x20E3 && before.Value is (>= '0' and <= '9') or '#' or '*',
        0x200D => (Symbol(before) || before.Value == 0xFE0F) && Symbol(after) || Joining(before) && Joining(after),
        0x200C => Joining(before) && Joining(after),
        _ => false,
    };

    private static bool Symbol(Rune rune) => rune.Value >= 0xA9 && !IsUnseen(rune)
        && (rune.Value is 0x203C or 0x2049 or 0x3030 or (>= 0x1F000 and <= 0x1FAFF)
            || Rune.GetUnicodeCategory(rune) is UnicodeCategory.OtherSymbol or UnicodeCategory.MathSymbol or UnicodeCategory.ModifierSymbol);

    // Letters and marks of the scripts written with joiners: Arabic, Syriac and their neighbours, and the Indic ones.
    private static bool Joining(Rune rune) => rune.Value is >= 0x0600 and <= 0x0DFF && !IsUnseen(rune)
        && (Rune.IsLetter(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark);
}
