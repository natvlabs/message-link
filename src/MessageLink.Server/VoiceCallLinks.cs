using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

// Only the server can decide whether the full list has exactly one destination.
internal sealed class VoiceCallLinks(SharedStateStore store)
{
    private static readonly SharedRowCodec<VoiceLinkIndex> Preferences = new(SharedCategories.VoiceLinks, encode: VoiceLinkIndex.Encode, decode: VoiceLinkIndex.Decode);
    private readonly SemaphoreSlim gate = new(1, 1);

    internal void Watch(Action changed, CancellationToken stop)
    {
        void Written(object? sender, SharedChange change)
        {
            if (change.Rows.Any(r => r.Key.StartsWith(SharedCategories.Merges.Prefix, StringComparison.Ordinal)
                || r.Key.StartsWith(SharedCategories.VoiceLinks.Prefix, StringComparison.Ordinal))) changed();
        }
        store.Committed += Written;
        stop.Register(() => store.Committed -= Written);
    }

    public async Task<string[]> EnabledAsync(CancellationToken token)
    {
        var filed = await store.View(Preferences).FiledAsync(token).ConfigureAwait(false);
        return filed is null ? [] : (await filed.ReadAsync(SharedCategories.VoiceLinks.Row!, token).ConfigureAwait(false))?.Value.Enabled ?? [];
    }

    public async Task SetAsync(string key, bool on, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var filed = await store.View(Preferences).FiledAsync(token).ConfigureAwait(false);
            if (filed is null && !on) return;
            if (filed is null) throw new InvalidOperationException();
            var row = await filed.ReadAsync(SharedCategories.VoiceLinks.Row!, token).ConfigureAwait(false);
            var settings = row?.Value ?? new VoiceLinkIndex([], [], [], []);
            var keys = settings.Enabled.ToHashSet(StringComparer.Ordinal);
            if (!(on ? keys.Add(key) : keys.Remove(key))) return;
            await filed.WriteAsync([(SharedCategories.VoiceLinks.Row!, settings with { Enabled = [.. keys] })],
                pin: true, ifRevs: [row?.Rev ?? 0], cancellationToken: token).ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    // A client sends an empty call list only for an explicit Unmerge. Move it into the server's
    // exceptions in the same commit that removes the link. Old clients omit unfamiliar groups.
    internal async Task RefreshAsync(IReadOnlyList<ChatSummary> rows, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var filed = await store.View(Preferences).FiledAsync(token).ConfigureAwait(false);
            if (filed is null || await filed.ReadAsync(SharedCategories.VoiceLinks.Row!, token).ConfigureAwait(false) is not { } settings) return;
            var merges = store.View(MergedConversations.Rows).Under(filed.Profile);
            var held = await merges.ReadAsync(SharedCategories.Merges.Row!, token).ConfigureAwait(false);
            var prior = held?.Value ?? [];
            var exceptions = settings.Value.Exceptions.ToHashSet(StringComparer.Ordinal);
            foreach (var group in prior.Where(g => g.VoiceCalls is [])) exceptions.Add(group.Id);
            var next = Index(rows, settings.Value.Enabled, prior, exceptions);
            byte[] encoded;
            try { encoded = filed.Encode(next); }
            catch (InvalidDataException) { encoded = []; }
            // Never leave yesterday's destinations active if today's complete index cannot
            // fit. Keep the choices and exclusions, and let the next list change try again.
            var overLimit = encoded.Length is 0 or > SharedLimits.ValueBytes;
            if (overLimit) encoded = filed.Encode(next with { Targets = [], Unread = [] });
            if (encoded.AsSpan().SequenceEqual(filed.Encode(settings.Value)) && prior.All(g => g.VoiceCalls is null))
            {
                if (overLimit) throw new VoiceLinkCapacityException();
                return;
            }
            var writes = new List<(string Key, byte[]? Value)> { (SharedCategories.VoiceLinks.KeyOf(filed.Profile), encoded) };
            var revs = new List<long?> { settings.Rev };
            if (prior.Any(g => g.VoiceCalls is not null))
            {
                writes.Add((SharedCategories.Merges.KeyOf(filed.Profile), merges.Encode(prior.Where(g => g.VoiceCalls is null).ToArray())));
                revs.Add(held!.Rev);
            }
            await store.WriteOwnBatchAsync(writes, pin: true, cancellationToken: token, filedUnder: filed.Profile, ifRevs: revs).ConfigureAwait(false);
            if (overLimit) throw new VoiceLinkCapacityException();
        }
        finally { gate.Release(); }
    }

    internal sealed class VoiceLinkCapacityException : Exception;

    private static string? Number(ChatSummary row)
    {
        if (row.Type != "single" || row.IsSpam || row.MemberChatIds is not { Count: 0 } || row.Participants is null) return null;
        string? number = null;
        foreach (var person in row.Participants)
        {
            if (person is null) return null;
            if (person.IsSelf == true || person.Phone == "") continue;
            // A national display can mean different countries. Only a visible counterpart's
            // provider number or an explicit international display can establish the country.
            if (person.IsSelf != false || string.IsNullOrWhiteSpace(person.Phone)) return null;
            var raw = person.Id?.StartsWith('+') == true ? person.Id : person.Phone;
            if (!raw.StartsWith('+') || GoogleVoiceIds.Number(raw) is not { } full || full.StartsWith("+0", StringComparison.Ordinal)
                || full.StartsWith("+1", StringComparison.Ordinal) && full.Length != 12
                || person.Phone.StartsWith('+') && GoogleVoiceIds.Number(person.Phone) != full
                || number is not null && full != number) return null;
            number = full;
        }
        return number;
    }

    internal static VoiceLinkIndex Index(IEnumerable<ChatSummary> rows, string[] enabled,
        MergedConversation[] existing, IReadOnlyCollection<string> exceptions)
    {
        var targets = new Dictionary<string, string>();
        var unread = new List<VoiceReadPoint>();
        if (enabled.Length == 0) return new(enabled, [.. exceptions], targets, []);
        var texts = new Dictionary<string, ChatSummary?>();
        var calls = new List<ChatSummary>();
        foreach (var row in rows)
        {
            if (row.Network == "Google Messages" && row.Id?.StartsWith("google-direct:", StringComparison.Ordinal) == true &&
                Number(row) is { } destination)
            {
                if (!texts.TryAdd(destination, row)) texts[destination] = null;
            }
            else if (row.Network == GoogleVoiceIds.Network && row.UnreadCount > 0) calls.Add(row);
        }
        foreach (var (number, text) in texts)
        {
            if (text is not { IsReadOnly: false } ||
                (text.ExpectedTransport is null or "" ? text.Preview?.Transport : text.ExpectedTransport) is not ("SMS" or "RCS")) continue;
            var caller = NotificationIdentity.Hash(number);
            if (!exceptions.Contains(caller)) targets.Add(caller, text.Id);
        }
        var index = new VoiceLinkIndex(enabled, [.. exceptions], targets, []);
        foreach (var call in calls)
            if (index.Owner(call, existing) is { } owner && call.Preview is { } message)
                unread.Add(new(owner, call.Id, message.Id, message.Timestamp, message.CallKind!));
        return index with { Unread = [.. unread] };
    }
}
