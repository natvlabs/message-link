namespace MessageLink.Presentation.Services;

// Which photos changed, and in what order, so an avatar that was off the screen can tell on its return whether one of its
// own did. By id rather than one count for all, so another conversation's new photo makes nothing ask for its picture again.
public sealed class PhotoChanges
{
    private readonly Dictionary<string, long> changed = new(StringComparer.Ordinal);

    /// <summary>The mark to keep when a picture is read.</summary>
    public long Now { get; private set; }

    /// <summary>The photo filed under <paramref name="id"/> (a conversation, a member or an address) changed.</summary>
    public void Note(string id) => changed[id] = ++Now;

    /// <summary>Whether a photo filed under one of <paramref name="ids"/> changed after <paramref name="mark"/>.</summary>
    public bool Since(long mark, IEnumerable<string?> ids) => mark < Now && ids.Any(id => id is not null && changed.TryGetValue(id, out var at) && at > mark);
}
