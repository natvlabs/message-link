namespace MessageLink.Presentation.Services;

/// <summary>
/// A draft's words on their way out: to a send that checks its attachments first, to an upload they wait behind, or to the schedule. They stay in the draft, and
/// no window sends or schedules them again, until they are taken (<see cref="Take"/>) or this is disposed. Taken once and given back at most once, and only ever
/// as the account that wrote them, however long the send takes.
/// </summary>
public sealed class WordsLeaving : IDisposable
{
    private readonly ComposerDrafts drafts;
    private readonly IDraftBox by;
    private readonly string id;
    private readonly string? account;
    private bool ended, taken;

    internal WordsLeaving(ComposerDrafts drafts, IDraftBox by, string id, string text, string? account)
    { this.drafts = drafts; this.by = by; this.id = id; Text = text; this.account = account; }

    public string Text { get; }

    /// <summary>
    /// The words leave the draft, in every window. False when they were edited since, or the draft is another account's by now, and so stay. Only the first call looks:
    /// words typed later that begin the same way are not these.
    /// </summary>
    public bool Take()
    {
        if (ended) return taken;
        taken = drafts.TakeSubmitted(by, id, Text, account);
        Dispose();
        return taken;
    }

    /// <summary>They were definitely not sent: back in the draft they were taken from, after anything typed since. Never for an uncertain send, which may have arrived.</summary>
    public void GiveBack()
    {
        if (!taken) return;
        taken = false;
        drafts.Restore(by, id, Text, account);
    }

    /// <summary>Nothing more will take them: what was not taken is an ordinary draft again.</summary>
    public void Dispose()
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

    // Parked with whatever is parked for that account already, and saved to its row, joined to what that holds (SaveParkedLockedAsync).
    private async Task RestoreToOtherAccountAsync(IDraftBox by, string id, string words, string account)
    {
        bool saved, back;
        await draftGate.WaitAsync();
        try
        {
            // Opened as that account again while this waited: its draft is the one held.
            if (back = !IsAnotherAccounts(id, account)) saved = true;
            else
            {
                var held = parked.GetValueOrDefault((id, account)) ?? new(new("", null, null), Loaded: false);
                parked[(id, account)] = held with { Draft = held.Draft with { Text = Follow(held.Draft.Text, words) } };
                saved = await SaveParkedLockedAsync();
            }
        }
        finally { draftGate.Release(); }
        if (back) Restore(by, id, words);
        else ReportSave(by, saved ? null : FailedStatus);
    }
}
