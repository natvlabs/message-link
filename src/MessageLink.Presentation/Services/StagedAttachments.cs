namespace MessageLink.Presentation.Services;

/// <summary>
/// Where files being prepared will be staged, fixed as that begins: a conversation, as the Messenger account signed in then. Reading and converting files takes a
/// while, and the account can change meanwhile; they are the first account's, never the next one's.
/// </summary>
public sealed record StagingPlace
{
    internal StagingPlace(string chatId, string? key) { ChatId = chatId; Key = key; }
    public string ChatId { get; }
    internal string? Key { get; }
}

/// <summary>
/// The photos and files waiting to be sent, by conversation: one copy for every window's composer, so a conversation shown in two windows shows the same
/// ones in both and what one window sends the other cannot send again. Used on the interface thread.
/// A Messenger conversation's are also by account (DraftOwners): the same thread under another account is another entry, so what is staged as one account is
/// not offered to, or sent as, the one signed in now, and is there again when the first is back. With the account not known there is nothing to find and
/// nowhere to put anything, so nothing staged then can reach an account that did not stage it.
/// </summary>
public sealed class StagedAttachments<T>(DraftOwners? owners = null) where T : StagedAttachment
{
    public const int ConversationLimit = 4;
    public const string NoRoom = "Attachments can wait to be sent in up to four conversations at once. Send or remove one of those first.";
    public const string AccountUnknown = "Messenger's signed-in account isn't confirmed yet, so attachments can't be added. Try again in a moment.";
    public const string AccountChanged = "The signed-in Messenger account changed, so nothing was added. Add the attachment again.";
    public const string OneFile = "Send or remove the existing file before adding another. Multiple selection is available for photos.";

    private readonly Dictionary<string, List<T>> items = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Departure> leaving = new(StringComparer.Ordinal);
    // On their way with their row drawn in the conversation, so no strip shows them.
    private readonly HashSet<string> drawn = new(StringComparer.Ordinal);

    /// <summary>What is staged in a conversation, or whether it is leaving, changed: the conversation, or null for every one.</summary>
    public event Action<string?>? Changed;

    /// <summary>Whether anything is staged in any conversation, whichever account staged it.</summary>
    public bool Any => items.Count > 0;

    /// <summary>What is staged in a conversation, in the order it is sent, what is on its way included.</summary>
    public IReadOnlyList<T> In(string? chatId) => Find(chatId) ?? [];

    /// <summary>What a composer's strip shows: what is staged, without what the conversation itself draws already.</summary>
    public IReadOnlyList<T> Shown(string? chatId) => [.. In(chatId).Where(item => !drawn.Contains(item.Id))];

    /// <summary>A conversation's attachments are on their way to its service or to the schedule: nothing takes, orders or removes them meanwhile.</summary>
    public bool IsLeaving(string? chatId) => chatId is not null && leaving.ContainsKey(chatId);

    /// <summary>The send under way in a conversation, whichever window started it.</summary>
    public Departure? SendTo(string? chatId) => chatId is not null && leaving.GetValueOrDefault(chatId) is { IsSend: true } send ? send : null;

    public bool HasRoom(string chatId) => Find(chatId) is not null || items.Count < ConversationLimit;

    /// <summary>Why these can't join what is staged in a conversation, or null when they can.</summary>
    public string? Refusal(string chatId, IReadOnlyList<AttachmentBatchItem> additions)
    {
        if (KeyOf(chatId) is null) return AccountUnknown;
        if (!HasRoom(chatId)) return NoRoom;
        var existing = In(chatId);
        if (existing.Count > 0 && (!existing.All(item => item.IsImage) || !additions.All(item => item.MimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase)))) return OneFile;
        return AttachmentBatchRules.Validate(chatId, existing.Count, existing.Sum(item => item.Bytes.LongLength),
            items.Values.SelectMany(list => list).Sum(item => item.Bytes.LongLength), additions);
    }

    /// <summary>Where files prepared from now on are to be staged.</summary>
    public StagingPlace PlaceFor(string chatId) => PlacesNow()(chatId);

    /// <summary>
    /// The places of whoever is signed in now, for a person chosen before the conversation is open: which of a merged person's conversations takes the files is known only then.
    /// </summary>
    public Func<string, StagingPlace> PlacesNow()
    {
        var account = owners?.Messenger;
        return chatId => new(chatId, KeyOf(chatId, account));
    }

    /// <summary>Whether the account signed in is still the one a place was given for.</summary>
    public bool IsStill(StagingPlace place) => KeyOf(place.ChatId) == place.Key;

    /// <summary>Stages these after what is there. The reason, with nothing added, when they can't join it.</summary>
    public string? Add(StagingPlace place, IReadOnlyList<T> additions)
    {
        if (!IsStill(place)) return AccountChanged;
        if (Refusal(place.ChatId, [.. additions.Select(item => new AttachmentBatchItem(item.Type, item.Bytes.LongLength))]) is { } refused) return refused;
        Keep(place, additions);
        return null;
    }

    /// <summary>Stages these whatever the limits say and whoever is signed in now, for files that are nowhere else. False only when the account they belong to was never known.</summary>
    public bool Keep(StagingPlace place, IReadOnlyList<T> additions)
    {
        if (place.Key is not { } key) return false;
        if (!items.TryGetValue(key, out var list)) items[key] = list = [];
        list.AddRange(additions);
        Changed?.Invoke(place.ChatId);
        return true;
    }

    public bool Remove(string chatId, string id)
    {
        if (IsLeaving(chatId) || Find(chatId) is not { } list || list.RemoveAll(item => item.Id == id) == 0) return false;
        LetGoIfEmpty(list);
        Changed?.Invoke(chatId);
        return true;
    }

    public bool Move(string chatId, string id, int index)
    {
        if (IsLeaving(chatId) || Find(chatId) is not { } list || !StagedPhotoOrder.Move(list, list.FindIndex(item => item.Id == id), index)) return false;
        Changed?.Invoke(chatId);
        return true;
    }

    public void Clear() { items.Clear(); Changed?.Invoke(null); }

    /// <summary>Everything staged in a conversation starts on its way, to its service or (<paramref name="schedule"/>) to the schedule. Null when nothing is
    /// staged, or what is there is leaving already, from any window.</summary>
    public Departure? Leave(string chatId, bool schedule = false)
    {
        if (IsLeaving(chatId) || Find(chatId) is not { Count: > 0 } list) return null;
        var departure = leaving[chatId] = new Departure(this, chatId, list, !schedule);
        Changed?.Invoke(chatId);
        return departure;
    }

    /// <summary>One conversation's attachments on their way, until disposed. What was not taken by then is staged as before.</summary>
    public sealed class Departure : IDisposable
    {
        private readonly StagedAttachments<T> owner;
        private readonly string chatId;
        // The list itself, never found again by conversation: the account can read as unknown or another during an upload, and a lookup would then leave
        // what was just sent staged, to be sent twice.
        private readonly List<T> list;

        internal Departure(StagedAttachments<T> owner, string chatId, List<T> list, bool isSend)
        { this.owner = owner; this.chatId = chatId; this.list = list; Files = [.. list]; IsSend = isSend; }

        public IReadOnlyList<T> Files { get; }
        internal bool IsSend { get; }

        /// <summary>What words written during a send wait for: the send's own outcome, then each set of words queued before them (Outbox.SendAfter), so they
        /// arrive in the order written, from whichever window, and never ahead of an attachment that did not go.</summary>
        public Task<bool>? Tail { get; set; }

        /// <summary>The conversation draws these now: they leave every strip.</summary>
        public void Drawn(IEnumerable<string> ids) { owner.drawn.UnionWith(ids); owner.Changed?.Invoke(chatId); }

        /// <summary>These were handed over: they are not staged any more.</summary>
        public void Taken(IReadOnlyCollection<string> ids)
        {
            list.RemoveAll(item => ids.Contains(item.Id));
            owner.LetGoIfEmpty(list);
            owner.Changed?.Invoke(chatId);
        }

        public void Dispose()
        {
            if (owner.leaving.GetValueOrDefault(chatId) != this) return;
            owner.leaving.Remove(chatId);
            owner.drawn.ExceptWith(Files.Select(item => item.Id));
            owner.Changed?.Invoke(chatId);
        }
    }

    private void LetGoIfEmpty(List<T> list)
    {
        if (list.Count > 0) return;
        foreach (var key in items.Where(pair => ReferenceEquals(pair.Value, list)).Select(pair => pair.Key).ToArray()) items.Remove(key);
    }

    private List<T>? Find(string? chatId) => chatId is not null && KeyOf(chatId) is { } key ? items.GetValueOrDefault(key) : null;

    private string? KeyOf(string chatId) => KeyOf(chatId, owners?.Messenger);
    private string? KeyOf(string chatId, string? account)
    {
        if (owners is null || !DraftOwners.Partitioned(chatId)) return chatId;
        return account is { } scope ? chatId + "\nowner:" + scope : null;
    }
}
