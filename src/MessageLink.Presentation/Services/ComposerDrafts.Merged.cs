using MessageLink.Protocol;

namespace MessageLink.Presentation.Services;

// A merged conversation keeps a draft for each of its conversations, and its box holds the one it sends to. When that one has none, the box shows the first of the
// others' that has words, as the list's draft line (InboxState.DraftLine) and the phone (Drafts.kt) do, still to go by the service the box is on. Shown only: opening and
// leaving write nothing. Once the person writes in them, sends them or schedules them they are the draft of the conversation the box sends to, and the row they
// came from goes when that draft is saved, unless another device has changed it since.
public sealed partial class ComposerDrafts
{
    /// <param name="Id">The conversation the box is open on.</param>
    /// <param name="From">The one whose draft it shows.</param>
    /// <param name="Words">The words as the box shows them.</param>
    private sealed record Borrowed(string Id, string From, string Words);

    // What each box shows of another conversation's, and nobody has written in yet.
    private readonly Dictionary<IDraftBox, Borrowed> borrowed = [];
    // Words that became a conversation's own, by that conversation, until it is saved and the row they came from is let go.
    private readonly Dictionary<string, Borrowed> takenOver = new(StringComparer.Ordinal);

    // The conversation's own draft is what its box shows, one that could not be read included: words typed over it would replace it.
    private bool HasOwnDraft(string id) => WordsOf(id).Length > 0 || ReplyOf(id) is not null || unreadableDrafts.Contains(id);

    /// <summary>
    /// The first of a merged conversation's <paramref name="members"/>, in the list's order, whose saved draft has words for the box open on <paramref name="id"/>.
    /// Null when that one has a draft of its own, when none has words, or when the words are being written or sent in another window.
    /// </summary>
    internal async Task<string?> WaitingInAsync(string id, IReadOnlyList<string> members)
    {
        if (privateState is null || HasOwnDraft(id)) return null;
        foreach (var member in members)
        {
            // One that can't be read, or whose account isn't known, is not offered. Its row stays as it is.
            if (member == id || !await LoadSavedAsync(member) || FiledUnder(member) is null || !HeldAsSignedInAccount(member)) continue;
            if (string.IsNullOrWhiteSpace(WordsOf(member))) continue;
            return Boxed(member) || AreLeaving(member) || waiting.ContainsKey(member) || unjoined.Contains(member) ? null : member;
        }
        return null;
    }

    /// <summary>The box shows <paramref name="from"/>'s words, which stay that conversation's until something is done with them here.</summary>
    internal void Borrow(IDraftBox box, string from)
    {
        if (box.Open is not { } id || HasOwnDraft(id) || WordsOf(from) is not { Length: > 0 } words) return;
        borrowed[box] = new(id, from, words);
        box.Take(words);
    }

    /// <summary>What a box open on <paramref name="id"/> shows: the conversation's own words, or the ones it borrowed.</summary>
    internal string ShownIn(IDraftBox box, string id) =>
        WordsOf(id) is { Length: > 0 } own ? own : borrowed.TryGetValue(box, out var shown) && shown.Id == id ? shown.Words : "";

    private Borrowed? BorrowedBy(IDraftBox box) => borrowed.TryGetValue(box, out var shown) && box.Open == shown.Id ? shown : null;
    private IDraftBox[] BorrowersOf(string from) => [.. boxes.Where(box => BorrowedBy(box)?.From == from)];

    // The words changed where they are saved (another device, another window): the boxes that borrow them follow.
    private void ShowBorrowers(string from, string words)
    {
        foreach (var box in BorrowersOf(from))
        {
            if (words.Length == 0) borrowed.Remove(box); else borrowed[box] = borrowed[box] with { Words = words };
            box.Take(words);
        }
    }

    // The person did something with the words the box borrowed: they are the draft of the conversation it is open on from here.
    private void TakeOver(IDraftBox box)
    {
        var shown = BorrowedBy(box);
        borrowed.Remove(box);
        if (shown is null) return;
        takenOver[shown.Id] = shown;
        SetWords(shown.Id, shown.Words, typedIn: box);
        SaveSoon(shown.Id, box);
    }

    // The box stops showing them, nothing done: another device's change that waited for the caret is taken now, as nothing here shows the older words.
    private void GiveUp(IDraftBox box)
    {
        if (borrowed.Remove(box, out var shown) && DraftKey(shown.From) is { } key) _ = ApplyRemoteDraftsAsync([key], blur: true);
    }

    // Under the draft gate, with the draft that has the words now just saved: the row they came from goes. Not when it holds anything but those words (another
    // device wrote there since), nor while it is being written in here. One that can't be removed is tried again at the next save, and the words are in both till then.
    private async Task LetGoOfSourceAsync(Borrowed? source)
    {
        if (source is null) return;
        var from = source.From;
        try
        {
            if (!Boxed(from) && !unsaved.Contains(from) && FiledUnder(from) is { } filed && DraftKey(from) is { } key)
            {
                var stored = await privateState!.ReadAsync<SavedDraft>(filed, SharedCategories.Draft.Category, from);
                if (SameDraft(stored, new(source.Words, null, null)))
                {
                    await SaveDraftAsync(filed, from, stored = new("", null, null));
                    Saved(from, "", draftScopes.GetValueOrDefault(from));
                }
                if (!unsaved.Contains(from)) TakeStored(from, key, stored);
            }
            if (ReferenceEquals(takenOver.GetValueOrDefault(source.Id), source)) takenOver.Remove(source.Id);
        }
        catch (Exception) { /* Still in takenOver. */ }
    }
}
