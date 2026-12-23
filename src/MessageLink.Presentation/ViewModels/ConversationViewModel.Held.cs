using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.ViewModels;

/// <summary>The messages a conversation holds, oldest first, whether drawn or not, and whether more can be read before them.</summary>
/// <param name="UndrawnPages">How many times Load earlier would draw held rows before it read anything.</param>
/// <param name="LetsGo">A window of older history, which lets its newest go as it reads further back.</param>
public sealed record HeldMessages(IReadOnlyList<ChatMessage> Messages, bool HasMore, int UndrawnPages = 0, bool LetsGo = false);

// The conversation's history for something shown beside it (Shared content). That wants every message there is and none of
// them drawn: paging the conversation itself would build forty rows of bubbles behind the dialog for each page looked at.
public sealed partial class ConversationViewModel
{
    /// <summary>What is held for the conversation, each message as a row of it would show it: its service filter applies,
    /// this device's sends still on their way are in it, and what was deleted here is not.</summary>
    public HeldMessages Held => window is { } shown ? new(AsShown(shown.Messages), shown.MoreOlder, LetsGo: true)
        : current is { } snapshot ? new(AsShown(WithOutgoing(snapshot.Messages)), snapshot.HasMore, PagesBelowFloor(snapshot))
        : new([], false);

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
