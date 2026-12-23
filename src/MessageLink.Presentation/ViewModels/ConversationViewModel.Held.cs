using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.ViewModels;

/// <summary>The messages a conversation holds, oldest first, whether drawn or not, and whether more can be read before them.</summary>
public sealed record HeldMessages(IReadOnlyList<ChatMessage> Messages, bool HasMore);

// The conversation's history for something shown beside it (Shared content). That wants every message there is and none of
// them drawn: paging the conversation itself would build forty rows of bubbles behind the dialog for each page looked at.
public sealed partial class ConversationViewModel
{
    /// <summary>What is held for the conversation as it is shown: its service filter applies, a window of older history
    /// stands for itself, and a drawn row's own copy (a send still on its way) wins over the history's.</summary>
    public HeldMessages Held
    {
        get
        {
            var drawn = Messages.Select(row => row.Message);
            if (window is { } shown) return new([.. drawn], shown.MoreOlder);
            if (current is not { } snapshot) return new([], false);
            var from = ShownChatIds();
            return new([.. snapshot.Messages.Where(m => !m.IsHidden && (from is null || from.Contains(m.ChatId))).Concat(drawn)
                .GroupBy(MessageLink.Presentation.Services.MessageIdentity.Key, StringComparer.Ordinal).Select(copies => copies.Last())], snapshot.HasMore);
        }
    }

    /// <summary>
    /// Reads the page before everything held, drawing none of it: the rows on screen stay as they are, and Load earlier
    /// draws what this read as it does any other held row. A window of older history has nothing undrawn, so there the page
    /// is drawn. Shares a load already on its way.
    /// </summary>
    public Task ReadEarlierAsync() => ReadOlderAsync(draws: false);

    // Every row drawn now stays the last one drawn, so a page read before it is held below the floor.
    private void KeepDrawnRows()
    {
        if (drawnFloor is not null || current is not { } snapshot || Drawable(snapshot) is not [var oldest, ..]) return;
        floorPending = false;
        drawnFloor = oldest;
    }
}
