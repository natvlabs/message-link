using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

// How far back the shared content dialog has read a conversation, and whether it may read on by itself. A service still
// refreshing answers with no rows, no cursor and more to come: "not yet". That page moves nothing, so the same place is
// asked again, but only when the person asks: a grid with room to fill, or scrolled to its end, waits for a page that came.
public sealed class SharedContentPages
{
    private bool notYet;

    /// <summary>Where the next older page starts; null for the newest one.</summary>
    public string? Cursor { get; private set; }
    /// <summary>Whether there is, or may be, something older to ask for.</summary>
    public bool HasMore { get; private set; }

    /// <summary>Takes the page read at <see cref="Cursor"/>. False when it was "not yet".</summary>
    public bool Take(Page<ChatMessage> page)
    {
        var next = page.OldestCursor;
        notYet = page.HasMore && next is null && page.Items.Count == 0;
        if (notYet) { HasMore = true; return false; }
        HasMore = page.HasMore && next is not null && next != Cursor;
        Cursor = next;
        return true;
    }

    /// <summary>For a conversation read by the window it is open in, which keeps the place itself.</summary>
    public void Follow(bool hasMore) => (HasMore, notYet) = (hasMore, false);

    /// <summary>Whether to read an older page now: asked by the person, or by the dialog itself.</summary>
    public bool MayRead(bool byItself) => HasMore && !(byItself && notYet);
}
