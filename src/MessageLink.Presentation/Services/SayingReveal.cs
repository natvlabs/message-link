namespace MessageLink.Presentation.Services;

/// <summary>
/// The line beside the dots (<see cref="HermesThreads.Saying"/>) as it is drawn: its words come out a few at a time at an even pace rather than in the
/// server's lumps, which come about every 100 ms. Words that carry on from those showing go on from there; another sentence starts over. The first word is
/// there at once, and words always show whole. The phone's SayingReveal (HermesWords.kt) is held to the same cases.
/// </summary>
public sealed class SayingReveal
{
    /// <summary>How long what has just come takes to be drawn: a little longer than the time between lumps, so the line moves without stopping.</summary>
    public static readonly TimeSpan Lead = TimeSpan.FromMilliseconds(150);

    private string words = "";
    private double shown, perSecond;

    public string Shown
    {
        get
        {
            if (words.Length == 0) return "";
            var end = Math.Max(1, (int)shown);
            while (end < words.Length && !(char.IsWhiteSpace(words[end - 1]) || char.IsWhiteSpace(words[end]))) end++;
            return words[..end];
        }
    }

    /// <summary>Whether some words are still to come out: frames are wanted.</summary>
    public bool Moving => shown < words.Length;

    public void Take(string? text)
    {
        var next = text ?? "";
        if (next == words) return;
        shown = Math.Min(shown, words.AsSpan().CommonPrefixLength(next));
        words = next;
        perSecond = (words.Length - shown) / Lead.TotalSeconds;
    }

    public void Advance(TimeSpan elapsed) => shown = Math.Min(words.Length, shown + perSecond * elapsed.TotalSeconds);

    /// <summary>Every word at once: animation effects are off, or the line isn't on screen.</summary>
    public void Finish() => shown = words.Length;
}
