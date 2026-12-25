using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Protocol;

/// <summary>
/// What of a conversation fits one answer or event (<see cref="WholeHistoryLimits.MaxAnswerBytes"/>). Message counts say
/// nothing about size, and a client closes the connection over a frame it won't read, comes back and asks the same
/// again. A page a client can go on from by position is cut to the newest that fit. Where none can be left for another
/// answer, everything stays and long texts are shortened, each ending with <see cref="ShortenedText.Mark"/>.
/// </summary>
/// <remarks>Only for what leaves for a client. Inside the server, conversations are read whole: a message left out or cut
/// there is one the server decides without.</remarks>
public static class HistoryBudget
{
    // The most of one message's words, in characters, once it is too big for an answer by itself: at the six bytes
    // JSON's longest escape takes for one, still inside the budget.
    private const int LoneText = WholeHistoryLimits.MaxAnswerBytes / 6 - 50_000;

    // A search answer's room: a whole frame, less what is written around its matches.
    private const int SearchBytes = WebSocketFrameChannel.MaxMessageBytes - 64 * 1024;

    private static int Size<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, ProtocolJson.Options).Length;

    public static bool Fits(IEnumerable<ChatMessage> messages)
    {
        long left = WholeHistoryLimits.MaxAnswerBytes;
        return messages.All(message => (left -= Size(message)) >= 0);
    }

    /// <summary>A message as every answer has it: whole, unless it alone is more than an answer carries. Then
    /// its words are cut, and only they: one that is as long without them goes as it is, and past a frame fails the
    /// request that asked for it rather than lose what hangs on it with nothing to say so.</summary>
    public static ChatMessage Fit(ChatMessage message) =>
        message.Text?.Length > LoneText && Size(message) > WholeHistoryLimits.MaxAnswerBytes ? message with { Text = Cut(message.Text, LoneText) } : message;

    /// <summary>The newest of a page, oldest first, that fit one answer: at least one.</summary>
    public static IReadOnlyList<ChatMessage> Newest(IReadOnlyList<ChatMessage> messages)
    {
        var page = messages.Select(Fit).ToArray();
        var from = page.Length;
        for (long left = WholeHistoryLimits.MaxAnswerBytes; from > 0 && ((left -= Size(page[from - 1])) >= 0 || from == page.Length);) from--;
        return page[from..];
    }

    /// <summary>The same for what is held after a moment, which is no longer all of it once cut.</summary>
    public static HeldHistory Newest(HeldHistory held)
    {
        var page = Newest(held.Messages);
        return new(page, held.Complete && page.Count == held.Messages.Count);
    }

    /// <summary>A search's matches, newest first: as many as one frame holds, saying there are more once any is left out.
    /// They get a frame's room rather than a page's, as there is no next page to ask for.</summary>
    public static Page<SearchHit> Newest(Page<SearchHit> matches)
    {
        var fitting = new List<SearchHit>();
        long left = SearchBytes;
        foreach (var match in matches.Items)
        {
            var hit = match.Message is { } message ? match with { Message = Fit(message) } : match;
            if ((left -= Size(hit) + 1) < 0) return matches with { Items = fitting, HasMore = true };
            fitting.Add(hit);
        }
        return matches with { Items = fitting };
    }

    /// <summary>Messages none of which can be left for another answer: all of them, the longest texts shortened no more
    /// than it takes to fit. A service's own page, whose cursor is for what is past all of it, and a window, which a
    /// client joins with those of a merged conversation's other members and takes to hold as many as it asked for: one
    /// left out would be missing with nothing to say so.</summary>
    public static IReadOnlyList<ChatMessage> Shorten(IReadOnlyList<ChatMessage> messages) => Shorten(messages, message => message, (_, message) => message);

    /// <summary>The same for a page of the list, each row with its last message.</summary>
    public static IReadOnlyList<ChatSummary> Shorten(IReadOnlyList<ChatSummary> rows) => Shorten(rows, row => row.Preview, (row, preview) => row with { Preview = preview });

    private static IReadOnlyList<T> Shorten<T>(IReadOnlyList<T> items, Func<T, ChatMessage?> of, Func<T, ChatMessage, T> with)
    {
        for (var limit = LoneText; limit > 0 && !Fits(items.Select(of).OfType<ChatMessage>()); limit /= 2)
            items = items.Select(item => of(item) is { Text: { } text } message && text.Length > limit ? with(item, message with { Text = Cut(text, limit) }) : item).ToArray();
        return items;
    }

    // Never through a character written as two.
    private static string? Cut(string? text, int limit) =>
        text is null || text.Length <= limit ? text : text[..(char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit)] + "\n\n" + ShortenedText.Mark;
}
