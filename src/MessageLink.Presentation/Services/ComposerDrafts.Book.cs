using System.Diagnostics;
using MessageLink.Protocol;

namespace MessageLink.Presentation.Services;

/// <summary>
/// A composer as the drafts see it: a box that shows one conversation's words. The words are the drafts' own; the box says when they are typed in and shows what
/// any other box, a send, or another device made of them.
/// </summary>
internal interface IDraftBox
{
    /// <summary>The conversation this box shows now, or null (none, one still being opened, or one being let go).</summary>
    string? Open { get; }
    /// <summary>The caret is in the box with no edit there: another device's draft never replaces these words.</summary>
    bool Guarded { get; }
    /// <summary>Shows the conversation's words, in the box or, while a sent message is edited there, as the words set aside. Not typing: nothing comes back from it.</summary>
    void Take(string words);
    /// <summary>The open conversation's reply may have changed.</summary>
    void RepliesChanged();
    /// <summary>The open conversation's words started on their way out, or that ended (<see cref="ComposerDrafts.AreLeaving"/>).</summary>
    void LeavingChanged();
    /// <summary>How saving went, for this box's notice; null leaves the text as it is.</summary>
    void ReportStorage(string? status);
    /// <summary>What to say above the box about the words it shows (<see cref="ComposerDrafts.Notice"/>).</summary>
    void ShowNotice(string notice);
    /// <summary>
    /// The signed-in Messenger account changed; <paramref name="reopen"/> when the open conversation must be opened again as the new one. The box has let the
    /// conversation go (<see cref="Open"/> is null) by the time this returns its task.
    /// </summary>
    Task AccountChangedAsync(bool reopen);
}

// Every conversation's unsent words, for every composer of the process at once: what is held in memory for the
// conversations visited, which account owns each (DraftOwners), words kept while that account is not known, words in
// Undo send's wait, the pause before a save and the saves themselves, and another device's drafts arriving. A
// conversation has one draft, here, and any number of boxes show it: a change made in one, or by a send or another device,
// is in all of them in the same turn, so two windows never hold different words, nor send the same ones twice.
public sealed partial class ComposerDrafts
{
    private const string SavedStatus = "Text drafts saved.", FailedStatus = "Could not save text drafts. Keep the app open to preserve them.";
    private PrivateState? privateState;
    private ISharedRows? hostRows;
    private SynchronizationContext? home;
    private readonly List<IDraftBox> boxes = [];
    private bool ownerHooked;

    /// <summary>
    /// Every conversation's words as they are now, open in a box or not (none: no entry). The reply chosen in each is held in ComposerDrafts.Replies.
    /// </summary>
    private readonly Dictionary<string, string> texts = [];

    /// <summary>The conversation's words as they are now; empty when it has none.</summary>
    internal string WordsOf(string id) => texts.GetValueOrDefault(id, "");

    // The one place a conversation's words change: held here, and shown by every box that has it open bar the one they were typed in.
    private void SetWords(string id, string words, IDraftBox? typedIn = null)
    {
        if (words.Length == 0) texts.Remove(id); else texts[id] = words;
        foreach (var box in BoxesOf(id)) if (!ReferenceEquals(box, typedIn)) { borrowed.Remove(box); box.Take(words); }
        ShowBorrowers(id, words);
    }

    // A Messenger conversation id names no account, so the text and reply held here for one are tied to the account they
    // were written as (DraftOwners). Absent for any other service, and for a Messenger conversation whose account was not
    // known: that is held in memory only, saved nowhere and offered to no account.
    private readonly Dictionary<string, string> draftScopes = [];
    // Words held for a Messenger conversation while its account is not known are kept in a protected row of their own
    // (DraftOwners.KeepUnfiledAsync), named by this process's drafts, so that quitting does not lose them; they are filed to
    // the account once it is known. Rows kept here; and conversations whose saved draft could not be read to join, which
    // stay unfiled however the account reads (filing them would replace what is saved).
    private readonly string writer = Guid.NewGuid().ToString("N");
    private readonly HashSet<string> unfiledRows = [], unfiledOnly = [];
    // Words that were typed while the account was not known, with the account known now but its saved draft for the
    // conversation not read yet: still unfiled (kept in the unfiled row, never saved under the account), though they are
    // the signed-in account's to see and send. Account by conversation; the account is told if it changes before the read.
    private readonly Dictionary<string, string> awaitingMerge = [];
    // Words written as one account whose save failed when the conversation was opened as another (or none): their owner is
    // the account they were written as, so they are held here, out of sight of the account now shown, until they are saved
    // (tried again at every save and at quit) or their account opens the conversation again and they come back from here.
    private readonly Dictionary<(string Id, string Scope), ParkedDraft> parked = [];
    private sealed record ParkedDraft(SavedDraft Draft, bool Loaded);
    private readonly SemaphoreSlim draftGate = new(1);
    private readonly HashSet<string> loadedDrafts = [];
    // Conversations whose saved draft could not be read when opened. Their empty box is what failed to load, not a draft
    // the user cleared, so it never removes the row; text written there replaces it as usual.
    private readonly HashSet<string> unreadableDrafts = [];
    // Conversations given words back (GiveBackAsync) whose saved draft could not be read to join them to. Nobody chose these words over that draft, so no save
    // replaces it: each save tries the read again first (JoinSavedAsync). Typing in the box that shows them ends it, and the words are then as any typed there.
    private readonly HashSet<string> unjoined = [];
    // Conversations whose words are not known to be stored: typed since the last save, or whose save failed.
    private readonly HashSet<string> unsaved = [];
    private string? draftProfile;
    // The pause before each conversation's typed words are saved, and the box that typed them (told how it went).
    private readonly Dictionary<string, (CancellationTokenSource Delay, IDraftBox By)> pending = [];
    private bool ended;

    /// <summary>Whether a composer over this store keeps its drafts here: the store these drafts use, or any while they use none yet.</summary>
    internal bool Accepts(PrivateState? given) => (privateState ?? state) is not { } mine || ReferenceEquals(mine, given);

    /// <summary>
    /// A composer of this process. The store and the account owners it was given are the drafts' when they have none yet;
    /// one process has one store, so a second composer's are the same ones.
    /// </summary>
    internal void Attach(IDraftBox box, PrivateState? state, DraftOwners? draftOwners)
    {
        home ??= SynchronizationContext.Current;
        if (privateState is null && state is not null)
        {
            privateState = state;
            // A client of a server only (state.db shares nothing): another device's drafts reach the conversations held here.
            hostRows = state.Shared;
            if (hostRows is not null) hostRows.ServerChanged += OnBookServerChanged;
        }
        if (owners is null && draftOwners is not null) owners = draftOwners;
        if (owners is not null && !ownerHooked) { ownerHooked = true; owners.Changed += OwnerChanged; owners.Attach(writer); }
        boxes.Add(box);
        ended = false;
    }

    /// <summary>
    /// The composer is gone. What its box held stays here, as the conversation's draft. Drafts that belonged to that one
    /// composer alone stop following the store and the account, and the words they kept unfiled are filed at the next look.
    /// </summary>
    internal void Detach(IDraftBox box, bool last)
    {
        boxes.Remove(box);
        warned.Remove(box);
        GiveUp(box);
        if (!last) return;
        ended = true;
        CancelAllPending();
        if (hostRows is not null) hostRows.ServerChanged -= OnBookServerChanged;
        if (owners is not null && ownerHooked) { ownerHooked = false; owners.Changed -= OwnerChanged; owners.Detach(writer); }
    }

    // The boxes showing this conversation now. A copy: one told of a change may open or close.
    private IDraftBox[] BoxesOf(string id) => [.. boxes.Where(box => box.Open == id)];
    private bool Boxed(string id) => boxes.Exists(box => box.Open == id);

    /// <summary>Whether a save is wanted or failed: words typed and not yet stored, or words of another account not stored.</summary>
    internal bool AllSaved => unsaved.Count == 0 && parked.Count == 0;
    // A save in a different window can resolve a failure. Tell the boxes that saw it when all drafts are safe.
    private readonly HashSet<IDraftBox> warned = [];
    internal string SaveWarning(IDraftBox box) => warned.Contains(box) ? FailedStatus : "";

    private void ReportSave(IDraftBox? by, string? status)
    {
        if (status == FailedStatus)
        {
            if (by is null) warned.UnionWith(boxes);
            else if (boxes.Contains(by)) warned.Add(by);
        }
        else ClearSaveWarnings(by);
        if (by is not null) by.ReportStorage(status);
        else if (status == FailedStatus) foreach (var box in boxes.ToArray()) box.ReportStorage(status);
    }

    private void ClearSaveWarnings(IDraftBox? reporting = null)
    {
        if (warned.Count == 0 || !AllSaved) return;
        var recovered = warned.ToArray();
        warned.Clear();
        foreach (var box in recovered) if (box != reporting) box.ReportStorage(null);
    }

    internal bool Parks(string id) => parked.Keys.Any(key => key.Id == id);
    internal bool Stores => privateState is not null;

    // The profile a conversation's draft is filed under. A Messenger conversation's also names the account it was written as,
    // so the same thread under another account is another row; with that account not known there is nowhere to file it.
    private string? FiledUnder(string id) =>
        draftProfile is null ? null
        : owners is null || !DraftOwners.Partitioned(id) ? draftProfile
        : draftScopes.TryGetValue(id, out var scope) ? DraftOwners.FileUnder(draftProfile, id, scope) : null;

    // Words that came back to a Messenger conversation never opened here (an undone send) are the signed-in account's,
    // which is looked up now. One that was opened without its account known stays unfiled.
    private async Task EnsureOwnersAsync(IEnumerable<string> ids)
    {
        if (owners is null) return;
        string[] unfiled = [.. ids.Where(id => DraftOwners.Partitioned(id) && !draftScopes.ContainsKey(id) && !loadedDrafts.Contains(id) && !unfiledOnly.Contains(id) && !awaitingMerge.ContainsKey(id))];
        if (unfiled.Length == 0) return;
        string? scope;
        try { scope = await owners.RefreshAsync(); } catch (Exception) { return; }
        if (scope is null) return;
        foreach (var id in unfiled) draftScopes.TryAdd(id, scope);
    }

    /// <summary>Whether what is held for this conversation was written as the account signed in now. Always for one whose id names its account.</summary>
    internal bool HeldAsSignedInAccount(string id) =>
        owners is null || !DraftOwners.Partitioned(id) || AccountOf(id) == owners.Messenger;

    // The account the held words are, filed as its or waiting to be. Null when none is known, or the id names its account.
    private string? AccountOf(string id) => draftScopes.GetValueOrDefault(id) ?? awaitingMerge.GetValueOrDefault(id);

    // Writes (or lets go of) the row for words that have no account to be filed under. Under the draft gate. False only when
    // they could not be written: the words are still held here, and that is the one thing the user is told.
    private async Task<bool> KeepUnfiledAsync(string id, SavedDraft draft)
    {
        var empty = IsEmpty(draft);
        if (empty && !unfiledRows.Contains(id)) return true;
        if (owners is null || draftProfile is null) return empty;
        var kept = await owners.KeepUnfiledAsync(draftProfile, writer, id, draft.Text, draft.ReplyId, draft.ReplyPreview);
        if (kept) { if (empty) unfiledRows.Remove(id); else unfiledRows.Add(id); }
        return kept;
    }

    // The account's row now holds these words: the unfiled row for them is let go.
    private async Task SettleUnfiledAsync(string id)
    {
        if (!unfiledRows.Contains(id) || owners is null || draftProfile is null) return;
        // Still tracked when it could not be removed, so the next save of this conversation tries again.
        if (await owners.ForgetUnfiledAsync(draftProfile, writer, id)) unfiledRows.Remove(id);
    }

    // A conversation's draft saved under its account's row, and the unfiled row for the same words let go once it is. When
    // nothing is left to keep (sent, or cleared) the unfiled row goes even if that save fails: it would otherwise bring the
    // words back at the next run.
    private async Task SaveAndSettleAsync(string profile, string id, SavedDraft draft)
    {
        try { await SaveDraftAsync(profile, id, draft); }
        catch (Exception) when (IsEmpty(draft)) { await SettleUnfiledAsync(id); throw; }
        await SettleUnfiledAsync(id);
    }

    // ---- The account changed ----

    private void OwnerChanged(object? sender, EventArgs e)
    {
        if (home is not null && SynchronizationContext.Current != home) { home.Post(_ => OwnerChanged(sender, e), null); return; }
        if (ended) return;
        _ = ReselectAndFileAsync();
    }

    private async Task ReselectAndFileAsync()
    {
        // Each box first: words waiting to be joined to the account's saved draft try again, as does anything shown as
        // another account (which every other box showing it lets go of too, ForgetOtherAccountAsync); then the words held for conversations no box shows, and anything that could not be saved.
        foreach (var box in boxes.ToArray())
        {
            var id = box.Open;
            var others = BorrowedBy(box) is { } shown && !HeldAsSignedInAccount(shown.From);
            try { await box.AccountChangedAsync(id is not null && (others || !HeldAsSignedInAccount(id) || awaitingMerge.ContainsKey(id))); }
            catch (Exception) { /* Choosing a conversation again starts over. */ }
        }
        await FileUnfiledAsync();
        await SaveParkedAsync();
    }

    // Words held for a Messenger conversation while the account was not known: not any account's yet.
    private bool HoldsUnfiled(string id) => (texts.ContainsKey(id) || replies.ContainsKey(id)) && !draftScopes.ContainsKey(id);

    private static string JoinWords(string saved, string typed) => DraftOwners.JoinWords(saved, typed);

    // The account is known now: what was typed in the conversations not open meanwhile is its own words, so it is joined
    // to what the account has saved for each and saved as its. Typed words are never dropped; one that cannot be read or
    // written is kept in memory and is carried when the conversation is opened.
    private async Task FileUnfiledAsync()
    {
        if (owners?.Messenger is not { } scope || draftProfile is null || privateState is null) return;
        foreach (var id in texts.Keys.Concat(replies.Keys).Distinct().Where(id => !Boxed(id) && DraftOwners.Partitioned(id) && HoldsUnfiled(id)).ToArray())
        {
            try
            {
                var saved = await ReadSavedAsync(draftProfile, id, scope);
                if (!HoldsUnfiled(id) || Boxed(id)) continue;
                if (saved is not null)
                {
                    texts[id] = JoinWords(saved.Text, WordsOf(id));
                    JoinSavedReply(id, saved);
                }
                draftScopes[id] = scope; loadedDrafts.Add(id); unfiledOnly.Remove(id); awaitingMerge.Remove(id);
                await FlushAsync(id, null);
            }
            catch (Exception) { /* Still in memory, unfiled; opening the conversation carries it then. */ }
        }
    }

    // What is held here for a Messenger conversation was written as another account than the one it is opened as now: it is
    // saved under the account it belongs to and let go, so none of it reaches this one. Not let go from memory while that
    // save has failed: it moves to where only its own account finds it (parked) and is saved when storage allows.
    private async Task ForgetOtherAccountAsync(string id, string? scope, IDraftBox box)
    {
        if (!loadedDrafts.Contains(id) && !texts.ContainsKey(id) && !replies.ContainsKey(id)) return;
        var owner = draftScopes.GetValueOrDefault(id);
        if (owner == scope) return;
        // Every other box showing them lets go before anything of this account comes in, and opens the conversation again after this one: left there, the other
        // account's words could be typed on, saved and sent as this one's.
        foreach (var other in BoxesOf(id)) if (!ReferenceEquals(other, box)) _ = other.AccountChangedAsync(reopen: true);
        if (!await FlushAsync(id, box))
        {
            // Words held for no account are not another account's, and are kept where they are.
            if (owner is null) return;
            parked[(id, owner)] = new(CaptureDraft(id), loadedDrafts.Contains(id));
        }
        texts.Remove(id); CancelReply(id); loadedDrafts.Remove(id); unreadableDrafts.Remove(id); draftScopes.Remove(id);
    }

    // The conversation is opened as the account that wrote words which could not be saved when it was left (ParkedDraft): they
    // come back into memory as that account's, as current as when they were left if the draft had been read, otherwise
    // joined to the saved draft as words typed with no account are. True when they are carried to be joined.
    private bool RestoreParked(string id, string scope, bool carried, out bool supersedesSaved)
    {
        supersedesSaved = false;
        if (!parked.Remove((id, scope), out var back)) return carried;
        var held = texts.ContainsKey(id) || replies.ContainsKey(id);
        if (back.Loaded && !carried && !held)
        {
            if (back.Draft.Text.Length > 0) texts[id] = back.Draft.Text;
            PutBackReply(id, DraftReply.Of(back.Draft.ReplyId, back.Draft.ReplyPreview));
            loadedDrafts.Add(id);
            return false;
        }
        // Something is held for it already (words typed with no account, or an undone send): the two are joined, and the
        // saved draft is joined to both. Words that had been read from it already include it.
        supersedesSaved = back.Loaded;
        texts[id] = JoinWords(back.Draft.Text, WordsOf(id));
        PutBackReply(id, DraftReply.Of(back.Draft.ReplyId, back.Draft.ReplyPreview));
        draftScopes.Remove(id); loadedDrafts.Remove(id);
        return true;
    }

    // Saves what is parked, to the row of the account that wrote it. Under the draft gate. True when nothing is left parked.
    private async Task<bool> SaveParkedLockedAsync()
    {
        if (parked.Count == 0) return true;
        if (draftProfile is null || privateState is null) return false;
        foreach (var (key, back) in parked.ToArray())
        {
            // The conversation is held for that account again here (a send undone, say): they are joined to it.
            if (texts.ContainsKey(key.Id) && draftScopes.GetValueOrDefault(key.Id) == key.Scope)
            {
                if (Boxed(key.Id)) continue;
                texts[key.Id] = JoinWords(back.Draft.Text, texts[key.Id]);
                PutBackReply(key.Id, DraftReply.Of(back.Draft.ReplyId, back.Draft.ReplyPreview));
                parked.Remove(key);
                continue;
            }
            try
            {
                var filed = DraftOwners.FileUnder(draftProfile, key.Id, key.Scope);
                var draft = back.Draft;
                // Never read here, so what is saved is not in them: they join it.
                if (!back.Loaded && await ReadSavedAsync(draftProfile, key.Id, key.Scope) is { } saved)
                    draft = draft.ReplyId is null ? saved with { Text = JoinWords(saved.Text, draft.Text) } : draft with { Text = JoinWords(saved.Text, draft.Text) };
                if (IsEmpty(draft)) await privateState.RemoveAsync(filed, SharedCategories.Draft.Category, key.Id);
                else await privateState.WriteAsync(filed, SharedCategories.Draft.Category, key.Id, draft);
                if (parked.TryGetValue(key, out var now) && ReferenceEquals(now, back)) parked.Remove(key);
                Saved(key.Id, draft.Text, key.Scope);
            }
            catch (Exception) { /* Still parked; the next save, account change or quit tries again. */ }
        }
        return parked.Count == 0;
    }

    private async Task SaveParkedAsync(IDraftBox? by = null)
    {
        if (parked.Count == 0) return;
        await draftGate.WaitAsync();
        bool saved;
        try { saved = await SaveParkedLockedAsync(); }
        finally { draftGate.Release(); }
        ReportSave(by, saved ? null : FailedStatus);
    }

    // The saved draft of a conversation as the account it is opened as. Drafts saved before they were filed by account are
    // handed to the account that had them (DraftOwners.AdoptAsync) the first time that account opens the conversation.
    private async Task<SavedDraft?> ReadSavedAsync(string profile, string id, string? scope)
    {
        if (owners is null || !DraftOwners.Partitioned(id)) return await privateState!.ReadAsync<SavedDraft>(profile, SharedCategories.Draft.Category, id);
        if (scope is null) return null;
        var filed = DraftOwners.FileUnder(profile, id, scope);
        var saved = await privateState!.ReadAsync<SavedDraft>(filed, SharedCategories.Draft.Category, id);
        if (saved is null && await owners.AdoptAsync(profile, id, scope)) saved = await privateState.ReadAsync<SavedDraft>(filed, SharedCategories.Draft.Category, id);
        return saved;
    }

    // Nothing written and nothing replied to: there is no draft, so nothing should be kept for this conversation.
    private static bool IsEmpty(SavedDraft? draft) => draft is null || draft.Text.Length == 0 && draft.ReplyId is null;
    private SavedDraft CaptureDraft(string id)
    {
        var body = WordsOf(id);
        var reply = ReplyOf(id);
        // Another account's words stay out of this account's row, in the same thread under the same id, and out of the row kept for no
        // account, which the next account known would take. They are in the row they were saved to.
        var owner = draftScopes.GetValueOrDefault(id);
        var words = waiting.GetValueOrDefault(id)?.Where(word => word.Scope is null || word.Scope == owner).ToArray() ?? [];
        if (words.Length > 0)
        {
            // Each is a message of its own, so words typed the same as one that waits are still kept.
            var waited = string.Join(Environment.NewLine, words.Select(word => word.Text));
            var sole = words.Length == 1 && body.Length == 0 && reply is null ? words[0] : null;
            body = body.Length == 0 ? waited : waited + Environment.NewLine + body;
            // A draft has one reply. Where the words have several, or some have none, a crash leaves them as plain words rather than a reply to something they don't answer.
            reply = sole?.Reply;
        }
        return new(body, reply?.MessageId, reply?.Preview);
    }

    /// <summary>Whether anything is held that is a draft: words, a reply, or another account's words not saved yet.</summary>
    internal bool HoldsWords => replies.Count > 0 || texts.Values.Any(v => !string.IsNullOrEmpty(v)) || parked.Count > 0;

    // ---- Opening a conversation in a box ----

    /// <summary>
    /// What opening a conversation found: whether the box still opens it (no later choice overtook it), and whether its
    /// words are to be saved at the next pause (carried from no account).
    /// </summary>
    internal readonly record struct Opened(bool Current, bool Save);

    /// <summary>
    /// Opens a conversation in a box: as the Messenger account signed in now, with words written as another saved under that
    /// one and let go, words typed while no account was known joined to the account's saved draft, and the saved draft
    /// read the first time. The box shows each step; <paramref name="current"/> says whether it is still the box's choice.
    /// Two boxes opening one conversation do so one after the other: the second finds it as the first left it.
    /// </summary>
    internal async Task<Opened> OpenAsync(IDraftBox box, string? id, Func<bool> current)
    {
        if (id is null) return await OpenNowAsync(box, id, current);
        var before = openings.GetValueOrDefault(id);
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        openings[id] = opening.Task;
        try
        {
            if (before is not null) await before;
            return current() ? await OpenNowAsync(box, id, current) : default;
        }
        finally
        {
            if (openings.GetValueOrDefault(id) == opening.Task) openings.Remove(id);
            opening.SetResult();
        }
    }
    private readonly Dictionary<string, Task> openings = [];

    private async Task<Opened> OpenNowAsync(IDraftBox box, string? id, Func<bool> current)
    {
        GiveUp(box);
        // A Messenger conversation is opened as the account signed in now. What is held for it from another account is
        // saved under that one first, and let go.
        string? scope = null;
        var partitioned = owners is not null && id is not null && DraftOwners.Partitioned(id);
        // Words typed while the account was not known (the window reopens a conversation before Messenger's chats load) are
        // the user's own, not another account's: they are kept, joined to the draft the account that is known now has saved.
        var carried = false; var supersedesSaved = false;
        if (partitioned)
        {
            try { scope = await owners!.RefreshAsync(); } catch (Exception) { scope = null; }
            if (!current()) return default;
            if (scope is not null && (HoldsUnfiled(id!) || awaitingMerge.ContainsKey(id!))) { carried = true; loadedDrafts.Remove(id!); }
            else await ForgetOtherAccountAsync(id!, scope, box);
            if (!current()) return default;
            if (scope is null) awaitingMerge.Remove(id!);
            else
            {
                carried = RestoreParked(id!, scope, carried, out supersedesSaved);
                // Carried words are filed to the account only once its saved draft has been read and joined to them (below):
                // until then a save of them would replace a draft that could not be read with only these words.
                if (carried) awaitingMerge[id!] = scope;
                else { draftScopes[id!] = scope; unfiledOnly.Remove(id!); awaitingMerge.Remove(id!); }
            }
        }
        box.Take(id is null ? "" : WordsOf(id));
        // Nothing is stored, so there is no draft to join them to and nothing for a save to replace.
        if (carried && privateState is null) { draftScopes[id!] = scope!; awaitingMerge.Remove(id!); unfiledOnly.Remove(id!); }
        try
        {
            if (privateState is not null && id is not null && !loadedDrafts.Contains(id))
            {
                var profile = await privateState.ProfileAsync();
                if (!current()) return default;
                draftProfile = profile;
                var saved = profile is null ? null : await ReadSavedAsync(profile, id, scope);
                if (!current()) return default;
                if (profile is not null) NoteRead(profile, id, scope, saved);
                loadedDrafts.Add(id);
                // Typed in another box since the draft could not be read, or given back: kept, and joined to it unless they were saved over it since.
                var typedSince = !carried && WordsOf(id).Length > 0;
                if (!(unreadableDrafts.Remove(id) | unjoined.Remove(id)) && typedSince) supersedesSaved = true;
                carried |= typedSince;
                // The saved draft was read (a conversation with none reads as none): the carried words are the account's now.
                if (carried && partitioned && profile is not null) { draftScopes[id] = scope!; awaitingMerge.Remove(id); unfiledOnly.Remove(id); }
                if (saved is not null)
                {
                    SetWords(id, !carried ? saved.Text : supersedesSaved ? WordsOf(id) : JoinWords(saved.Text, WordsOf(id)));
                    // Words carried from no account keep a reply chosen with them; otherwise the saved draft's reply is the one held.
                    if (carried) JoinSavedReply(id, saved);
                    else if (DraftReply.Of(saved.ReplyId, saved.ReplyPreview) is { } savedReply) SetReply(id, savedReply);
                    // Told here: the box holds the conversation only once this returns, so SetReply finds no box to tell.
                    box.RepliesChanged();
                }
            }
        }
        catch
        {
            if (id is not null) unreadableDrafts.Add(id);
            box.ReportStorage("Couldn't bring back the saved draft: Message Link couldn't read it on this PC.");
        }
        if (!current()) return default;
        if (id is not null) box.Take(WordsOf(id));
        return new(true, carried);
    }

    /// <summary>
    /// A box let go of a conversation, its words saved. Drafts that are one composer's alone forget it, so a later save there
    /// can't overwrite what another composer writes; shared ones keep it for every other box.
    /// </summary>
    internal async Task ReleasedAsync(string id, bool alone)
    {
        // Saved as it was let go: nothing typed here since stands against another device's draft, unless another box shows it still.
        if (!Boxed(id)) edited.Remove(id);
        if (!alone) return;
        texts.Remove(id); CancelReply(id); loadedDrafts.Remove(id); draftScopes.Remove(id); unsaved.Remove(id);
        // Words kept for no account are no longer held here, so they are no longer these drafts' to file.
        if (unfiledRows.Remove(id) && owners is not null && draftProfile is not null) await owners.LetGoUnfiledAsync(draftProfile, writer, id);
        unfiledOnly.Remove(id); awaitingMerge.Remove(id); unjoined.Remove(id);
    }

    /// <summary>Drafts made for one composer alone, which it cleared: nothing held is kept (what is stored stays).</summary>
    internal void Reset()
    {
        CancelAllPending();
        draftProfile = null; loadedDrafts.Clear(); draftScopes.Clear(); edited.Clear(); heldRows.Clear(); waitingForCaret.Clear(); waiting.Clear(); texts.Clear(); replies.Clear(); unsaved.Clear(); unjoined.Clear(); cameBack.Clear(); notices.Clear();
        borrowed.Clear(); takenOver.Clear(); warned.Clear();
    }

    /// <summary>Words that come back after a draft, as Restore puts them: on a line of their own after it.</summary>
    internal static string Follow(string draft, string words) => draft.Length == 0 ? words : draft + Environment.NewLine + words;

    /// <summary>
    /// Words a send took and then definitely did not send (a refused photo's caption, Undo send): back in their conversation's draft, after anything typed
    /// meanwhile, in every box that shows it, and saved at once. The words were taken from the draft held here; ones that were not go through
    /// <see cref="GiveBackAsync"/>. <paramref name="by"/> is told how saving went.
    /// </summary>
    internal void Restore(IDraftBox by, string id, string submitted)
    {
        if (string.IsNullOrEmpty(submitted)) return;
        PutWordsBack(id, submitted);
        _ = FlushAsync(id, by);
    }

    // Words that come back, in the draft held here and not saved yet.
    private void PutWordsBack(string id, string words)
    {
        // After the words a box shows, another conversation's included: put in their place, they would seem to have gone.
        foreach (var box in BoxesOf(id)) TakeOver(box);
        SetWords(id, Follow(WordsOf(id), words));
        NoteChanged(id);
    }

    /// <summary>
    /// A message's words and the reply it was sent with, given back to its conversation's draft to be written again (Edit on a scheduled or a refused message). The
    /// conversation may be one nothing here has opened, another service of the merged conversation on screen: its saved draft is read first, so the words
    /// follow it, and it keeps its own reply. Done by the time this returns its task when the draft is held here already.
    /// </summary>
    internal async Task GiveBackAsync(IDraftBox by, string id, string words, DraftReply? reply)
    {
        if (!await LoadForReturnAsync(id)) unjoined.Add(id);
        GiveBackReply(id, reply);
        Restore(by, id, words);
    }

    // The saved draft that could not be read when words were given back, read again now and joined to them. False while it still can't be.
    private async Task<bool> JoinSavedAsync(string id)
    {
        if (!unjoined.Contains(id)) return true;
        try
        {
            var saved = await ReadSavedAsync(draftProfile!, id, null);
            // Joined, or replaced by typing, meanwhile.
            if (!unjoined.Remove(id)) return true;
            loadedDrafts.Add(id);
            if (saved is null) return true;
            JoinSavedReply(id, saved);
            SetWords(id, JoinWords(saved.Text, WordsOf(id)));
            return true;
        }
        catch (Exception) { return false; }
    }

    // Notices that go with words put back in a conversation's draft and were not said yet: no box held the conversation when they came.
    private readonly Dictionary<string, string> notices = [];

    /// <summary>
    /// A notice that belongs with words put back in a conversation's draft (an Edit whose outcome could not be told: the original may still send): said by every box that
    /// shows them, or kept for the next one to (<see cref="TakeNotice"/>). The box that asked may have let the conversation go meanwhile, its window closed.
    /// </summary>
    internal void Notice(string id, string notice)
    {
        var showing = BoxesOf(id);
        foreach (var box in showing) box.ShowNotice(notice);
        if (showing.Length == 0) notices[id] = notice;
    }

    /// <summary>The notice kept for this conversation, once: for the box that has just opened it.</summary>
    internal string? TakeNotice(string id) => notices.Remove(id, out var notice) ? notice : null;

    /// <summary>
    /// Undo send at quit (HeldSends): a held message goes back to its conversation's draft rather than being sent. Its words follow the draft (one never loaded is
    /// read first, so they join it rather than replace it), with the message they replied to; then that draft is written, since nothing after a quit writes it.
    /// False when it could not be read (left as it is) or written.
    /// </summary>
    internal async Task<bool> ReturnHeldAsync(IDraftBox by, OutgoingMessage message) =>
        await PutHeldBackAsync(message) && await FlushAsync(message.ChatId, by);

    /// <summary><see cref="ReturnHeldAsync"/> without the write (<see cref="SavePutBackAsync"/>). False when the saved draft could not be read.</summary>
    internal async Task<bool> PutHeldBackAsync(OutgoingMessage message)
    {
        var id = message.ChatId;
        if (!await LoadForReturnAsync(id)) return false;
        GiveBackReply(id, DraftReply.Of(message.ReplyToId));
        PutWordsBack(id, message.Text);
        return true;
    }

    /// <summary>
    /// Undo send at quit puts a held message's words back in a conversation's draft that no box holds. Never loaded here,
    /// its saved draft is read first, so the words join it rather than replace it. A Messenger conversation whose account is
    /// not known has no draft to join: the words are kept for no account. False when the saved draft could not be read.
    /// </summary>
    private async Task<bool> LoadForReturnAsync(string id)
    {
        if (await LoadSavedAsync(id)) return true;
        if (owners is null || !DraftOwners.Partitioned(id)) return false;
        // The message is out of the outbox already, so it is never dropped here: whatever cannot be joined to the saved
        // draft now is kept in a row of its own (DraftOwners.KeepUnfiledAsync) and joined when it can be. Nor may it be
        // filed under an account that becomes known meanwhile without the saved draft read first.
        unfiledOnly.Add(id);
        return true;
    }

    // The saved draft of a conversation no box has open, held here as one that was opened and left. False when it can't be read, or its account isn't known.
    private async Task<bool> LoadSavedAsync(string id)
    {
        if (Boxed(id) || privateState is null || loadedDrafts.Contains(id) || texts.ContainsKey(id)) return true;
        try
        {
            var profile = draftProfile ?? await privateState.ProfileAsync();
            if (profile is null) return true;
            draftProfile ??= profile;
            var partitioned = owners is not null && DraftOwners.Partitioned(id);
            string? scope = partitioned ? await owners!.RefreshAsync() : null;
            if (scope is null && partitioned) return false;
            var saved = await ReadSavedAsync(profile, id, scope);
            if (Boxed(id) || loadedDrafts.Contains(id) || texts.ContainsKey(id)) return true; // Loaded meanwhile: memory is current.
            NoteRead(profile, id, scope, saved);
            if (saved is not null && saved.Text.Length > 0) texts[id] = saved.Text;
            JoinSavedReply(id, saved);
            loadedDrafts.Add(id); unreadableDrafts.Remove(id);
            if (scope is not null) draftScopes[id] = scope;
            return true;
        }
        catch (Exception) { return false; }
    }

    // ---- Undo send's wait ----
    //
    // Sends in Undo send's wait, by conversation, oldest first. Their words are not in the box, and they stay in the saved draft (CaptureDraft), so that a crash
    // or a power cut in the wait leaves an ordinary draft with nothing to recover, under whichever account and profile it was written. They leave it just before the send goes.
    private readonly Dictionary<string, List<WaitingWords>> waiting = [];
    /// <param name="LocalId">The send's id in the outbox: two sends can have the same words.</param>
    internal sealed record WaitingWords(string LocalId, string Text, DraftReply? Reply, string? Scope);

    /// <summary>Words of a send entering Undo send's wait, kept in the saved draft until it ends. Null when there is nowhere to keep them.</summary>
    internal WaitingWords? Wait(string id, string body, DraftReply? reply)
    {
        if (privateState is null || draftProfile is null) return null;
        var words = new WaitingWords("local:" + Guid.NewGuid().ToString("N"), body, reply, draftScopes.GetValueOrDefault(id));
        if (!waiting.TryGetValue(id, out var already)) waiting[id] = already = [];
        already.Add(words);
        return words;
    }

    /// <summary>The send did not get going: its words are not waiting any more (the caller puts them back).</summary>
    internal void Unwait(string id, WaitingWords words) => waiting.GetValueOrDefault(id)?.Remove(words);

    /// <summary>The wait is over: the saved draft goes back to what is held. True once that is written.</summary>
    internal async Task<bool> LetGoOfWaitingAsync(string id, WaitingWords words)
    {
        if (words.Scope is { } scope && draftScopes.GetValueOrDefault(id) != scope && draftProfile is { } profile && privateState is not null)
            return await LetGoOfOtherAccountAsync(profile, id, scope, words);
        if (waiting.TryGetValue(id, out var left) && left.Remove(words) && left.Count == 0) waiting.Remove(id);
        return await FlushAsync(id, null);
    }

    // The account that wrote them has been replaced in the wait. Their copy is in that account's row, which no save of this account's reaches, and left there it would come
    // back as a draft of a message that went. A row changed since (not holding the words as they were) is left as it is. False when it can't be written: the send doesn't go.
    private async Task<bool> LetGoOfOtherAccountAsync(string profile, string id, string scope, WaitingWords words)
    {
        var filed = DraftOwners.FileUnder(profile, id, scope);
        await draftGate.WaitAsync();
        try
        {
            SavedDraft? before = null, after = null;
            var wasParked = parked.TryGetValue((id, scope), out var back);
            if (wasParked) parked[(id, scope)] = back! with { Draft = WithoutWords(back.Draft, words) ?? back.Draft };
            else
            {
                before = await privateState!.ReadAsync<SavedDraft>(filed, SharedCategories.Draft.Category, id);
                after = before is null ? null : WithoutWords(before, words);
                if (after is not null) await WriteRowAsync(after);
            }
            // Undone while that was written: the words stay in the row after all.
            if (waiting.GetValueOrDefault(id)?.Contains(words) != true)
            {
                if (wasParked) parked[(id, scope)] = back!;
                else if (after is not null) await WriteRowAsync(before!);
                return true;
            }
            if (waiting[id].Remove(words) && waiting[id].Count == 0) waiting.Remove(id);
            return true;

            async Task WriteRowAsync(SavedDraft draft)
            {
                await SaveDraftAsync(filed, id, draft);
                NotePut(filed, id, draft, wrote: true);
                Saved(id, draft.Text, scope);
            }
        }
        catch (Exception)
        {
            if (waiting.TryGetValue(id, out var left) && left.Remove(words) && left.Count == 0) waiting.Remove(id);
            return false;
        }
        finally { draftGate.Release(); }
    }

    // The draft without these words, each message being a line of its own in it (CaptureDraft); null when it doesn't hold them so.
    private static SavedDraft? WithoutWords(SavedDraft draft, WaitingWords words)
    {
        var line = Environment.NewLine;
        string? rest = null;
        if (draft.Text == words.Text) rest = "";
        else if (draft.Text.StartsWith(words.Text + line, StringComparison.Ordinal)) rest = draft.Text[(words.Text.Length + line.Length)..];
        else if (draft.Text.IndexOf(line + words.Text + line, StringComparison.Ordinal) is >= 0 and var at) rest = draft.Text.Remove(at, line.Length + words.Text.Length);
        else if (draft.Text.EndsWith(line + words.Text, StringComparison.Ordinal)) rest = draft.Text[..^(line.Length + words.Text.Length)];
        if (rest is null) return null;
        return draft.ReplyId is not null && draft.ReplyId == words.Reply?.MessageId ? new(rest, null, null) : draft with { Text = rest };
    }

    /// <summary>In the wait, and written as another account than the one this conversation is held for now.</summary>
    internal bool WaitingAsOtherAccount(OutgoingMessage message) =>
        waiting.GetValueOrDefault(message.ChatId)?.FirstOrDefault(word => word.LocalId == message.LocalId)?.Scope is { } scope && scope != draftScopes.GetValueOrDefault(message.ChatId);

    /// <summary>A send has come back from its wait: true when its words were waiting here, and so are in the saved draft already.</summary>
    internal bool ForgetWaiting(OutgoingMessage message)
    {
        if (!waiting.TryGetValue(message.ChatId, out var left) || left.FirstOrDefault(word => word.LocalId == message.LocalId) is not { } words) return false;
        left.Remove(words);
        if (left.Count == 0) waiting.Remove(message.ChatId);
        return true;
    }

    // Storing a draft that is empty leaves a row behind for every conversation ever opened; removing it keeps the saved
    // drafts to the conversations that actually have one.
    private async Task SaveDraftAsync(string profile, string id, SavedDraft draft)
    {
        if (!IsEmpty(draft))
        {
            await privateState!.WriteAsync(profile, SharedCategories.Draft.Category, id, draft);
            // Only now is what could not be read replaced: a write that failed leaves it to be read, and joined, later.
            unreadableDrafts.Remove(id);
        }
        else if (!unreadableDrafts.Contains(id)) await privateState!.RemoveAsync(profile, SharedCategories.Draft.Category, id);
    }

    // ---- Drafts shared with a server's other clients ----
    //
    // In a client of a Message Link server the protected state is the replica of the server's, and a chat's draft is one of its shared rows (last writer wins): what
    // is typed here reaches the other devices, and what they type reaches the conversations held here. The person typing now wins: an arriving draft never
    // replaces words in a box the caret is in, or that has been changed since it was loaded (the next save here simply overwrites the other device's); a
    // conversation not open here, or open and untouched, takes the newer draft. Staged attachments stay on the device (StagedAttachments).
    // Everything below is bookkeeping for that and does nothing in the sample, whose state.db shares nothing (hostRows is null):
    // saves go through the same writes at the same moments there.
    // Conversations whose words were changed here since they were loaded or last saved (an open one stays until it is loaded again).
    private readonly HashSet<string> edited = [];
    // What each draft row held when it was last read or written here (null: none), by stored key; a save of what is held already is not sent again.
    private readonly Dictionary<string, SavedDraft?> heldRows = [];
    // Conversations another device wrote a draft for while the caret was in their box here, with nothing changed there: it waits, and is taken when the caret or
    // the box leaves (ApplyRemoteDraftsAsync), unless words are changed here first.
    private readonly HashSet<string> waitingForCaret = [];
    // When each row was last written while shared (a Stopwatch timestamp), for SharedPutInterval.
    private readonly Dictionary<string, long> lastPut = [];

    /// <summary>The longest a chat's draft is kept from the server while it is being typed: at most one put of it in this time. Switching conversation and quitting send at once.</summary>
    public TimeSpan SharedPutInterval { get; set; } = TimeSpan.FromSeconds(2);

    private static bool SameDraft(SavedDraft? a, SavedDraft? b) => IsEmpty(a) ? IsEmpty(b) : !IsEmpty(b) && a == b;

    private string? DraftKey(string id) => FiledUnder(id) is { } profile ? PrivateState.KeyOf(profile, SharedCategories.Draft.Category, id) : null;

    // How much longer a draft being typed waits before it is saved: the rest of SharedPutInterval since its last put, when the server keeps it.
    private TimeSpan SharedPause(string id)
    {
        if (hostRows is null || DraftKey(id) is not { } key || !hostRows.Shares(key) || !lastPut.TryGetValue(key, out var at)) return TimeSpan.Zero;
        return SharedPutInterval - Stopwatch.GetElapsedTime(at);
    }

    // The stored draft is the held one now: another device wrote it, or took it.
    private void TakeStored(string id, string key, SavedDraft? stored)
    {
        SetWords(id, stored?.Text ?? "");
        TakeStoredReply(id, stored);
        heldRows[key] = IsEmpty(stored) ? null : stored;
    }

    // The draft was read from the store when its conversation was opened.
    private void NoteRead(string profile, string id, string? scope, SavedDraft? saved)
    {
        if (hostRows is null) return;
        var filed = owners is null || !DraftOwners.Partitioned(id) ? profile : scope is null ? null : DraftOwners.FileUnder(profile, id, scope);
        if (filed is null) return;
        heldRows[PrivateState.KeyOf(filed, SharedCategories.Draft.Category, id)] = IsEmpty(saved) ? null : saved;
        edited.Remove(id); waitingForCaret.Remove(id);
    }

    // Whether the store holds this draft already and the server keeps it: saving it again would only send the same words to every device (and, once a quit
    // left it unsent, put them back over what another device wrote since).
    private bool Unchanged(string profile, string id, SavedDraft draft)
    {
        if (hostRows is null || unfiledRows.Contains(id)) return false;
        var key = PrivateState.KeyOf(profile, SharedCategories.Draft.Category, id);
        return heldRows.TryGetValue(key, out var was) && SameDraft(was, draft) && hostRows.Shares(key);
    }

    // The draft is in the store now (written, or found there already). What is not open in a box has nothing unsaved any more.
    private void NotePut(string profile, string id, SavedDraft draft, bool wrote)
    {
        if (hostRows is null) return;
        var key = PrivateState.KeyOf(profile, SharedCategories.Draft.Category, id);
        heldRows[key] = IsEmpty(draft) ? null : draft;
        if (wrote && hostRows.Shares(key)) lastPut[key] = Stopwatch.GetTimestamp();
        if (!Boxed(id)) edited.Remove(id);
    }

    // The store took drafts from the server (another device's, or a snapshot). Raised off the interface thread.
    private void OnBookServerChanged(object? sender, IReadOnlyList<string> keys)
    {
        if (ended || !keys.Any(key => SharedCategories.Draft.Holds(key))) return;
        if (home is not null && SynchronizationContext.Current != home) { home.Post(_ => OnBookServerChanged(sender, keys), null); return; }
        _ = ApplyRemoteDraftsAsync(keys);
    }

    /// <summary>The caret left this box: another device's draft that came meanwhile is taken, unless words were changed here by then.</summary>
    internal void Blurred(IDraftBox box)
    {
        if (hostRows is null || box.Open is not { } id) return;
        string[] keys = [.. new[] { id, BorrowedBy(box)?.From }.OfType<string>().Select(DraftKey).OfType<string>()];
        if (keys.Length > 0) _ = ApplyRemoteDraftsAsync(keys, blur: true);
    }

    // Each conversation held here whose row changed: one open in a box is left alone when the caret is in it or it was changed here (and a message being
    // edited leaves the draft set aside to be replaced the same way); every other takes the stored one, so nothing stale is written back at the next save or
    // at quit. Counts and fixed words only in the log.
    private async Task ApplyRemoteDraftsAsync(IReadOnlyList<string> keys, bool blur = false)
    {
        if (hostRows is null || privateState is null) return;
        var changed = keys.Where(key => SharedCategories.Draft.Holds(key)).ToHashSet(StringComparer.Ordinal);
        int applied = 0, kept = 0;
        await draftGate.WaitAsync();
        try
        {
            if (ended || draftProfile is null) return;
            foreach (var id in loadedDrafts.Concat(boxes.Select(box => box.Open).OfType<string>()).Distinct().ToArray())
            {
                if (FiledUnder(id) is not { } filed || DraftKey(id) is not { } key || !changed.Contains(key)) continue;
                if (unreadableDrafts.Contains(id) || parked.Keys.Any(parkedKey => parkedKey.Id == id)) continue;
                SavedDraft? stored;
                try { stored = await privateState.ReadAsync<SavedDraft>(filed, SharedCategories.Draft.Category, id); }
                catch (Exception) { continue; /* The next change, or opening it again, reads it. */ }
                if (ended) return;
                var showing = BoxesOf(id);
                if (showing.Length == 0 && !loadedDrafts.Contains(id)) continue;
                // Decided here, with nothing awaited before the words are replaced: what is typed meanwhile is judged by this.
                if (edited.Contains(id) || showing.Any(box => box.Guarded))
                {
                    // Changed here, the words stand, and the next save overwrites the other device's. Only shown where the caret is, they are never saved over it.
                    if (edited.Contains(id)) heldRows.Remove(key); else waitingForCaret.Add(id);
                    if (!blur) kept++;
                    continue;
                }
                // Only shown where the caret is, by a box open on another conversation: nothing here is to be saved over it.
                if (BorrowersOf(id).Any(box => box.Guarded)) { if (!blur) kept++; continue; }
                waitingForCaret.Remove(id);
                if (SameDraft(CaptureDraft(id), stored)) { heldRows[key] = IsEmpty(stored) ? null : stored; continue; }
                TakeStored(id, key, stored);
                applied++;
            }
        }
        catch (Exception) { /* A draft that could not be taken is taken at the next change, or when its conversation is opened again. */ }
        finally { draftGate.Release(); }
        if (applied + kept > 0) owners?.Note($"drafts remote applied={applied} kept={kept}");
    }

    // ---- Saving ----

    /// <summary>The words as typed in a box (or a reply chosen there): every other box showing the conversation shows them now, and they are saved at the next pause.</summary>
    internal void Typed(IDraftBox box, string id, string words)
    {
        // The text box puts its own line ends in the words it is given: handed back with nothing else changed, they are not typing.
        if (BorrowedBy(box) is { } shown && ReplyOf(id) is null && SameLines(shown.Words, words)) return;
        if ((unjoined.Contains(id) || cameBack.Contains(id)) && !SameLines(WordsOf(id), words)) { unjoined.Remove(id); cameBack.Remove(id); }
        TakeOver(box);
        SetWords(id, words, typedIn: box);
        SaveSoon(id, box);
    }

    private static bool SameLines(string a, string b) => a.ReplaceLineEndings("\n") == b.ReplaceLineEndings("\n");

    // Changed here since it was loaded: another device's draft for it never replaces these words (ApplyRemoteDraftsAsync). False when nothing is stored.
    private bool NoteChanged(string id)
    {
        if (privateState is null || draftProfile is null) return false;
        if (hostRows is not null) edited.Add(id);
        // The words changed here stand against the draft that waited, and are saved even if they read as the ones from before it.
        if (waitingForCaret.Remove(id) && DraftKey(id) is { } key) heldRows.Remove(key);
        unsaved.Add(id);
        return true;
    }

    private void SaveSoon(string id, IDraftBox box)
    {
        if (!NoteChanged(id)) return;
        CancelPending(id);
        var delay = new CancellationTokenSource();
        pending[id] = (delay, box);
        _ = DebounceDraftAsync(id, box, delay);
    }

    private void CancelPending(string id)
    {
        if (!pending.Remove(id, out var was)) return;
        was.Delay.Cancel(); was.Delay.Dispose();
    }

    /// <summary>A pause that this box's typing started, for a conversation it no longer holds, waits no more (its words were captured already).</summary>
    internal void CancelPendingOf(IDraftBox box)
    {
        foreach (var (id, was) in pending.ToArray()) if (ReferenceEquals(was.By, box)) CancelPending(id);
    }

    private void CancelAllPending() { foreach (var id in pending.Keys.ToArray()) CancelPending(id); }

    // Only the conversation being edited can hold an unsaved draft, so the pause in typing saves that one. Writing
    // every draft loaded this session costs one encrypted transaction each, around 8 ms apiece, after every pause: a
    // session that has visited a few dozen conversations would spend most of a second on it and the composer would stutter.
    private async Task DebounceDraftAsync(string id, IDraftBox box, CancellationTokenSource delay)
    {
        var token = delay.Token;
        try { await Task.Delay(400, token); } catch (OperationCanceledException) { return; }
        // Shared with a server: at most one put of a chat's draft in SharedPutInterval while it is being typed. Leaving the conversation and quitting save
        // at once (FlushAsync, FlushAllAsync), not through here.
        if (SharedPause(id) is { Ticks: > 0 } more)
        {
            try { await Task.Delay(more, token); } catch (OperationCanceledException) { return; }
        }
        if (pending.TryGetValue(id, out var now) && ReferenceEquals(now.Delay, delay)) { pending.Remove(id); delay.Dispose(); }
        await FlushAsync(id, box);
    }

    /// <summary>
    /// One conversation's draft, for sending or leaving it: clearing the draft of the message just sent needs one encrypted
    /// write, not one for every conversation that has ever had a draft, which would hold a sent message off screen for a
    /// second. <paramref name="by"/> is told how it went.
    /// </summary>
    internal async Task<bool> FlushAsync(string id, IDraftBox? by)
    {
        if (privateState is null) return true;
        if (draftProfile is null) return !HoldsWords;
        CancelPending(id);
        // A conversation never loaded here has no draft here, only the one saved on disk: capturing it would read as empty
        // and the write would erase that saved draft.
        if (!Boxed(id) && !loadedDrafts.Contains(id) && !texts.ContainsKey(id) && !replies.ContainsKey(id) && !waiting.ContainsKey(id)) return true;
        await EnsureOwnersAsync([id]);
        if (!await JoinSavedAsync(id)) { Note(id, false); ReportSave(by, FailedStatus); return false; }
        // The box left with the caret still in it: no blur tells of that.
        if (waitingForCaret.Contains(id) && DraftKey(id) is { } waited) await ApplyRemoteDraftsAsync([waited], blur: true);
        var draft = CaptureDraft(id);
        // Taken with the words: ones taken over while this one is written are not in it.
        var source = takenOver.GetValueOrDefault(id);
        var profile = FiledUnder(id);
        var owner = draftScopes.GetValueOrDefault(id);
        var report = by is not null && by.Open == id;
        await draftGate.WaitAsync();
        string? status = null;
        try
        {
            // As in FlushAllAsync: a draft another device wrote may have been installed while the gate was held.
            // Not one opened as another account by then: what is held now is not this row's.
            if (hostRows is not null && FiledUnder(id) == profile) draft = CaptureDraft(id);
            if (profile is null)
            {
                // No account to file it under yet: kept for none, and only a failure to keep it is a failure to save.
                var kept = await KeepUnfiledAsync(id, draft);
                Note(id, kept);
                if (report) status = kept ? SavedStatus : FailedStatus;
                return kept;
            }
            var skipped = Unchanged(profile, id, draft);
            if (!skipped) await SaveAndSettleAsync(profile, id, draft);
            NotePut(profile, id, draft, wrote: !skipped);
            Note(id, true);
            // Words in their wait are not a draft the person has: the list doesn't call them one.
            Saved(id, waiting.ContainsKey(id) ? WordsOf(id) : draft.Text, owner);
            await LetGoOfSourceAsync(source);
            // Words that could not be saved when their conversation was opened as another account are tried again with this.
            var parkedSaved = await SaveParkedLockedAsync();
            // Every other loaded draft was written when its conversation was left, so saving the open one saves them all.
            if (!parkedSaved) status = FailedStatus;
            else if (report) status = SavedStatus;
            return true;
        }
        catch { Note(id, false); status = FailedStatus; return false; }
        finally
        {
            draftGate.Release();
            ReportSave(by, status);
        }
    }

    // A write of words captured before more were typed stores the older words: those wait for their own pause.
    private void Note(string id, bool stored) { if (!stored) unsaved.Add(id); else if (!pending.ContainsKey(id)) unsaved.Remove(id); }

    /// <summary>Every draft held here, and what every box holds: at quit, before a merge, a reset or an update.</summary>
    internal async Task<bool> FlushAllAsync(IDraftBox? by)
    {
        if (privateState is null) return true;
        if (draftProfile is null) return !HoldsWords;
        CancelAllPending();
        var ids = loadedDrafts.Concat(texts.Keys).Concat(replies.Keys).Concat(boxes.Select(box => box.Open).OfType<string>()).Distinct().ToArray();
        await EnsureOwnersAsync(ids);
        var kept = true;
        foreach (var id in ids) if (!await JoinSavedAsync(id)) { Note(id, false); kept = false; }
        var snapshot = ids.Where(id => !unjoined.Contains(id)).ToDictionary(id => id, CaptureDraft);
        var sources = takenOver.Values.ToArray();
        await draftGate.WaitAsync();
        try
        {
            foreach (var (id, taken) in snapshot)
            {
                // Shared with a server: another device's draft may have been installed while the gate was held (ApplyRemoteDraftsAsync), so what was captured
                // before waiting for it is the old words, and writing them would delete the new. Captured again here; with nothing shared, nothing else changes memory.
                var draft = hostRows is null ? taken : CaptureDraft(id);
                if (FiledUnder(id) is not { } profile) { var one = await KeepUnfiledAsync(id, draft); Note(id, one); kept &= one; continue; }
                var skipped = Unchanged(profile, id, draft);
                if (!skipped) await SaveAndSettleAsync(profile, id, draft);
                NotePut(profile, id, draft, wrote: !skipped);
                Note(id, true);
                Saved(id, waiting.ContainsKey(id) ? WordsOf(id) : draft.Text, draftScopes.GetValueOrDefault(id));
            }
            // Last: a conversation words were taken from is saved in this round too.
            foreach (var source in sources) if (snapshot.ContainsKey(source.Id) && FiledUnder(source.Id) is not null) await LetGoOfSourceAsync(source);
            kept &= await SaveParkedLockedAsync();
            return kept;
        }
        catch { kept = false; foreach (var id in ids) unsaved.Add(id); return false; }
        finally
        {
            draftGate.Release();
            ReportSave(by, kept ? SavedStatus : FailedStatus);
        }
    }

    // How many conversations have text saved on this PC, for Settings to report and to offer to clear. Empty rows (an
    // older format stored a row for every conversation opened whether or not anything was written in it) are removed as
    // they are counted: they are not drafts. A row that could not be read
    // (no value) is left alone: this runs at every launch, and a read that fails once must not cost someone their draft.
    internal async Task<int> TidySavedAsync()
    {
        if (privateState is null) return 0;
        var saved = 0;
        await draftGate.WaitAsync();
        try
        {
            foreach (var (key, draft) in await privateState.ReadCategoryAsync<SavedDraft>(SharedCategories.Draft.Category))
            {
                if (draft is null) continue;
                if (!IsEmpty(draft)) { saved++; continue; }
                try { await privateState.RemoveKeyAsync(key); } catch (Exception) { /* A row that will not delete is still not a draft. */ }
            }
            return saved;
        }
        catch (Exception) { return saved; }
        finally { draftGate.Release(); }
    }

    // What is held about words kept for no account, for the conversations the test matches.
    private void ForgetUnfiled(Func<string, bool> matches)
    {
        unfiledRows.RemoveWhere(id => matches(id)); unfiledOnly.RemoveWhere(id => matches(id));
        foreach (var id in awaitingMerge.Keys.Where(matches).ToArray()) awaitingMerge.Remove(id);
    }

    // Everything held for the conversations the test matches, bar the reply and words of the ones open in a box, whose
    // text belongs to whoever is writing it.
    private void ForgetHeld(Func<string, bool> matches)
    {
        foreach (var id in texts.Keys.Where(matches).ToArray()) texts.Remove(id);
        foreach (var id in replies.Keys.Where(matches).ToArray()) replies.Remove(id);
        cameBack.RemoveWhere(id => matches(id));
        loadedDrafts.RemoveWhere(id => matches(id));
        edited.RemoveWhere(id => matches(id)); waitingForCaret.RemoveWhere(id => matches(id)); heldRows.Clear();
        foreach (var id in draftScopes.Keys.Where(matches).ToArray()) draftScopes.Remove(id);
        unsaved.RemoveWhere(id => matches(id));
        ForgetUnfiled(matches);
    }

    /// <summary>
    /// The drafts of the conversations the test matches, saved and held here, except the ones open in a box, whose text
    /// belongs to whoever is writing it. Saved rows are found by digest among ids; returns how many rows went.
    /// </summary>
    internal async Task<int> ForgetAsync(string profile, IEnumerable<string> ids, Func<string, bool> matches)
    {
        if (privateState is null) return 0;
        bool Forgets(string id) => !Boxed(id) && matches(id);
        foreach (var id in pending.Keys.Where(Forgets).ToArray()) CancelPending(id);
        await draftGate.WaitAsync();
        try
        {
            ForgetHeld(Forgets);
            foreach (var key in parked.Keys.Where(key => matches(key.Id)).ToArray()) parked.Remove(key);
            // The words kept for no account yet are drafts too: left, they would be filed back to the account at the next run.
            if (owners is not null) await owners.ForgetUnfiledWhereAsync(profile, Forgets);
            var removed = await privateState.RemoveIdsAsync(profile, SharedCategories.Draft.Category, ids.Where(id => !Boxed(id)));
            foreach (var id in removed) Saved(id, "");
            return removed.Count;
        }
        finally { draftGate.Release(); ClearSaveWarnings(); }
    }

    /// <summary>
    /// Everything saved on this PC, for every conversation and every profile stored here. Text being written now stays: it
    /// belongs to the open box, not to storage, and is saved again at the next pause.
    /// </summary>
    internal async Task<bool> ClearSavedAsync()
    {
        if (privateState is null) return true;
        foreach (var id in pending.Keys.ToArray()) CancelPending(id);
        await draftGate.WaitAsync();
        try
        {
            foreach (var (key, _) in await privateState.ReadCategoryAsync<SavedDraft>(SharedCategories.Draft.Category)) await privateState.RemoveKeyAsync(key);
            ForgetHeld(id => !Boxed(id));
            // A notice kept for words no longer held would be said over a conversation without them.
            foreach (var id in notices.Keys.ToArray()) if (!Boxed(id)) notices.Remove(id);
            parked.Clear();
            if (owners is not null) await owners.ForgetAllUnfiledAsync();
            ClearAll();
            // Words in Undo send's wait aren't drafts the person has: this took their only safe copy. Written again once the gate is free.
            foreach (var id in waiting.Keys.ToArray()) _ = FlushAsync(id, null);
            return true;
        }
        finally { draftGate.Release(); ClearSaveWarnings(); }
    }
}
