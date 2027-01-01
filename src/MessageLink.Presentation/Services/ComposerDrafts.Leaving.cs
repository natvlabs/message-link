namespace MessageLink.Presentation.Services;

/// <summary>
/// A draft's words on their way out: to a send that checks its attachments first, to an upload they wait behind, or to the schedule. They stay in the draft, and
/// no window sends or schedules them again, until they are taken (<see cref="Take"/>) or this is disposed. Taken once and given back at most once, and only ever
/// as the account that wrote them, however long the send takes. Quitting gives back the ones still waiting here
/// (<see cref="ComposerDrafts.TakeBackLeavingAsync"/>).
/// </summary>
public sealed class WordsLeaving : IDisposable
{
    private readonly ComposerDrafts drafts;
    private readonly IDraftBox by;
    private readonly string id;
    private readonly string? account;
    private bool ended, taken;
    private Func<bool>? withhold;

    internal WordsLeaving(ComposerDrafts drafts, IDraftBox by, string id, string text, string? account)
    { this.drafts = drafts; this.by = by; this.id = id; Text = text; this.account = account; }

    public string Text { get; }
    internal string Id => id;
    internal string? Account => account;

    /// <summary>
    /// The words leave the draft, in every window. False when they were edited since, or the draft is another account's by now, and so stay. Only the first call looks:
    /// words typed later that begin the same way are not these.
    /// <paramref name="withhold"/> is for words that wait here before they go (behind an upload): it stops them, and says whether they certainly never went. Without it
    /// they are on their way already, and quitting leaves them alone.
    /// </summary>
    public bool Take(Func<bool>? withhold = null)
    {
        if (ended) return taken;
        taken = drafts.TakeSubmitted(by, id, Text, account);
        LetGo();
        if (taken && withhold is not null) { this.withhold = withhold; drafts.Waits(this); }
        return taken;
    }

    /// <summary>
    /// They were definitely not sent: back in the draft they were taken from, after anything typed since. Never for an uncertain send, which may have arrived.
    /// False when they are there already (quitting took them back), or were never taken.
    /// </summary>
    public bool GiveBack()
    {
        if (!taken) return false;
        taken = false;
        drafts.Restore(by, id, Text, account);
        return true;
    }

    /// <summary>Quitting takes them back: true when they were still waiting and now never go. The caller puts them in their draft.</summary>
    internal bool TakeBack()
    {
        if (!taken || withhold?.Invoke() != true) return false;
        taken = false;
        return true;
    }

    /// <summary>Nothing more will take them or give them back: what was not taken is an ordinary draft again.</summary>
    public void Dispose()
    {
        LetGo();
        if (withhold is not null) drafts.WaitsNoMore(this);
    }

    private void LetGo()
    {
        if (ended) return;
        ended = true;
        drafts.LetGo(id, this);
    }
}

public sealed partial class ComposerDrafts
{
    private readonly Dictionary<string, WordsLeaving> leaving = new(StringComparer.Ordinal);

    /// <summary>The conversation's words are on their way out: no box offers them again until that ends.</summary>
    internal bool AreLeaving(string id) => leaving.ContainsKey(id);

    /// <summary>The conversation's words start on their way out. Null when they already are, from any box. No words hold nothing: what is typed next is new.</summary>
    internal WordsLeaving? Leave(IDraftBox by, string id)
    {
        if (AreLeaving(id)) return null;
        TakeOver(by);
        var words = new WordsLeaving(this, by, id, WordsOf(id), AccountOf(id));
        if (words.Text.Length == 0) return words;
        leaving[id] = words;
        TellLeaving(id);
        return words;
    }

    internal void LetGo(string id, WordsLeaving words)
    {
        if (leaving.GetValueOrDefault(id) != words) return;
        leaving.Remove(id);
        TellLeaving(id);
    }

    private void TellLeaving(string id) { foreach (var box in BoxesOf(id)) box.LeavingChanged(); }

    // Words out of their draft that wait here before they go, in the order they left.
    private readonly List<WordsLeaving> waits = [];
    internal void Waits(WordsLeaving words) => waits.Add(words);
    internal void WaitsNoMore(WordsLeaving words) => waits.Remove(words);

    /// <summary>A draft words were put back in and not saved yet: a conversation's, and the account it is kept for when another is signed in now.</summary>
    internal readonly record struct PutBack(string Id, string? OtherAccount = null);

    /// <summary>
    /// Quitting: every text still waiting here goes back to the draft and the account it left, one entry for each, and never goes. Held only, in the order they left;
    /// nothing is written until <see cref="SavePutBackAsync"/>, so a slow write keeps none of them out. What was let go, or may have gone, is left alone.
    /// </summary>
    internal async Task<IReadOnlyList<PutBack>> TakeBackLeavingAsync()
    {
        // All stopped in one turn, before anything is awaited: stopping one ends the wait of those behind it, whose own caller would then give them back.
        var back = waits.ToArray().Where(words => words.TakeBack()).ToArray();
        var places = new List<PutBack>();
        var others = new List<WordsLeaving>();
        foreach (var words in back)
            if (IsAnotherAccounts(words.Id, words.Account)) others.Add(words);
            else { PutWordsBack(words.Id, words.Text); places.Add(new(words.Id)); }
        // Last, as these wait for a save under way.
        foreach (var words in others)
            if (await ParkAsync(words.Id, words.Text, words.Account!)) places.Add(new(words.Id, words.Account));
            else { PutWordsBack(words.Id, words.Text); places.Add(new(words.Id)); }
        return places;
    }

    /// <summary>Saves a draft words were put back in. False when it could not be written.</summary>
    internal async Task<bool> SavePutBackAsync(IDraftBox by, PutBack place)
    {
        if (place.OtherAccount is not { } account) return await FlushAsync(place.Id, by);
        await SaveParkedAsync(by);
        return !parked.ContainsKey((place.Id, account));
    }

    /// <summary>
    /// Words typed after the submitted ones while the send got going (a photo's checks) are not an edit: the submitted ones go from the front and what was typed stays,
    /// rather than all of it staying as a draft of words already sent.
    /// </summary>
    internal bool TakeSubmitted(IDraftBox by, string id, string submitted, string? account)
    {
        var words = WordsOf(id);
        if (IsAnotherAccounts(id, account) || words != submitted && (submitted.Length == 0 || !words.StartsWith(submitted, StringComparison.Ordinal))) return false;
        SetWords(id, words[submitted.Length..].TrimStart());
        SaveSoon(id, by);
        return true;
    }

    /// <summary>As <see cref="Restore(IDraftBox, string, string)"/>, for words that may come back after the signed-in account changed: they go to the draft of the one that wrote them.</summary>
    internal void Restore(IDraftBox by, string id, string submitted, string? account)
    {
        if (IsAnotherAccounts(id, account)) _ = RestoreToOtherAccountAsync(by, id, submitted, account!); else Restore(by, id, submitted);
    }

    private bool IsAnotherAccounts(string id, string? account) => account is not null && AccountOf(id) != account;

    // Parked, then saved to that account's row, joined to what it holds (SaveParkedLockedAsync).
    private async Task RestoreToOtherAccountAsync(IDraftBox by, string id, string words, string account)
    {
        if (await ParkAsync(id, words, account)) await SaveParkedAsync(by); else Restore(by, id, words);
    }

    // With whatever is parked for that account already, and not while that is being written. False when the conversation was opened as that account again
    // while this waited: its draft is the one held.
    private async Task<bool> ParkAsync(string id, string words, string account)
    {
        await draftGate.WaitAsync();
        try
        {
            if (!IsAnotherAccounts(id, account)) return false;
            var held = parked.GetValueOrDefault((id, account)) ?? new(new("", null, null), Loaded: false);
            parked[(id, account)] = held with { Draft = held.Draft with { Text = Follow(held.Draft.Text, words) } };
            return true;
        }
        finally { draftGate.Release(); }
    }
}
