namespace MessageLink.Presentation.Services;

/// <summary>The message a draft answers, and its words as they were when it was chosen (none when they weren't kept).</summary>
internal sealed record DraftReply(string MessageId, string? Preview)
{
    /// <summary>The reply a send, a saved draft or a scheduled message carries; null when it answers nothing.</summary>
    public static DraftReply? Of(string? messageId, string? preview = null) => messageId is null ? null : new(messageId, preview);
}

// The reply chosen in each conversation's draft, the open ones too. Every change goes through here, so each box that shows
// the conversation hears it (IDraftBox.RepliesChanged) and nothing else has to remember to tell it.
public sealed partial class ComposerDrafts
{
    // What the strip shows after "Reply" when the answered message's own words weren't kept. Shown only, never saved: a
    // reply keeps the words it was saved with, or none, so another device's draft keeps its own wording rather than
    // this one. Drafts saved before this wording, by either app, carry Earlier (the Android client's copy: DraftRows.shownPreview).
    private const string EarlierMessage = "Earlier message", Earlier = "Reply to an earlier message";

    private readonly Dictionary<string, DraftReply> replies = [];

    internal DraftReply? ReplyOf(string id) => replies.GetValueOrDefault(id);

    /// <summary>The line the composer's strip shows after "Reply": the reply's kept words, or "Earlier message" when none were kept; empty with no reply.</summary>
    internal string ReplyLine(string id) => ReplyOf(id) is not { } reply ? "" : reply.Preview is null or Earlier ? EarlierMessage : reply.Preview;

    /// <summary>Reply chosen on a message: it replaces whatever reply the draft had. The box hears it even when it is the same one, as choosing returns focus to the box.</summary>
    internal void ChooseReply(string id, DraftReply reply) => SetReply(id, reply, always: true);

    internal void CancelReply(string id) => SetReply(id, null);

    /// <summary>The reply goes with a send: it is no longer the draft's.</summary>
    internal DraftReply? TakeReply(string id)
    {
        var reply = ReplyOf(id);
        SetReply(id, null);
        return reply;
    }

    /// <summary>A scheduled message kept <paramref name="reply"/>: it leaves the draft, unless another was chosen while it was kept.</summary>
    internal void LetGoOfReply(string id, DraftReply reply)
    {
        if (ReplyOf(id) == reply) SetReply(id, null);
    }

    /// <summary>
    /// A reply that comes back with words (an undone or refused send, an edited scheduled message, a held message at quit,
    /// saved words joined to held ones). A reply chosen since is what the person wants now, so it stays.
    /// </summary>
    internal void PutBackReply(string id, DraftReply? reply)
    {
        if (reply is not null && !replies.ContainsKey(id)) SetReply(id, reply);
    }

    // Conversations whose held reply came back with words before their saved draft was read. Nobody chose it over the saved draft's own.
    private readonly HashSet<string> cameBack = [];

    // The reply given back with a message's words. It never replaces one the draft has, the saved draft's own included, which may be read only later (JoinSavedReply).
    private void GiveBackReply(string id, DraftReply? reply)
    {
        if (reply is null || replies.ContainsKey(id)) return;
        SetReply(id, reply);
        if (!loadedDrafts.Contains(id) || FiledUnder(id) is null) cameBack.Add(id);
    }

    // The saved draft read now is joined to what is held: its reply takes the place of one that only came back, and never of one chosen since.
    private void JoinSavedReply(string id, SavedDraft? saved)
    {
        var reply = DraftReply.Of(saved?.ReplyId, saved?.ReplyPreview);
        if (cameBack.Remove(id) && reply is not null) SetReply(id, reply); else PutBackReply(id, reply);
    }

    // The stored draft's reply is the held one now: another device's. The box hears it with the words that came, changed or not.
    private void TakeStoredReply(string id, SavedDraft? stored) => SetReply(id, DraftReply.Of(stored?.ReplyId, stored?.ReplyPreview), always: true);

    private void SetReply(string id, DraftReply? reply, bool always = false)
    {
        if (reply == ReplyOf(id) && !always) return;
        cameBack.Remove(id);
        if (reply is null) replies.Remove(id); else replies[id] = reply;
        foreach (var box in BoxesOf(id)) box.RepliesChanged();
    }
}
