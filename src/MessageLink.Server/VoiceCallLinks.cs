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
    // Answers with what the match found, or null while no Voice account is on.
    internal async Task<VoiceLinkCounts?> RefreshAsync(IReadOnlyList<ChatSummary> rows, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var filed = await store.View(Preferences).FiledAsync(token).ConfigureAwait(false);
            if (filed is null || await filed.ReadAsync(SharedCategories.VoiceLinks.Row!, token).ConfigureAwait(false) is not { } settings) return null;
            var merges = store.View(MergedConversations.Rows).Under(filed.Profile);
            var held = await merges.ReadAsync(SharedCategories.Merges.Row!, token).ConfigureAwait(false);
            var prior = held?.Value ?? [];
            var exceptions = settings.Value.Exceptions.ToHashSet(StringComparer.Ordinal);
            foreach (var group in prior.Where(g => g.VoiceCalls is [])) exceptions.Add(group.Id);
            var next = Index(rows, settings.Value.Enabled, prior, exceptions, out var counts);
            VoiceLinkCounts? found = next.Enabled.Length == 0 ? null : counts;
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
                return found;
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
            return found;
        }
        finally { gate.Release(); }
    }

    internal sealed class VoiceLinkCapacityException : Exception;

    /// <summary>The one-to-one Google Messages conversations a match looked at, by what became of each. UnclearNumber: it
    /// shows a phone number, but not one full number for one person.</summary>
    internal readonly record struct VoiceLinkCounts(int Matched, int NoNumber, int UnclearNumber, int SharedNumber, int NoTextRoute, int KeptApart)
    {
        public string LogLine() => $"voice links chats matched={Matched} no_number={NoNumber} unclear_number={UnclearNumber} " +
            $"shared_number={SharedNumber} no_text_route={NoTextRoute} kept_apart={KeptApart}";
    }

    private static string? Number(ChatSummary row)
    {
        if (row.Type != "single" || row.IsSpam || row.MemberChatIds is not { Count: 0 } || row.Participants is null) return null;
        string? number = null;
        foreach (var person in row.Participants)
        {
            if (person is null) return null;
            if (person.IsSelf == true) continue;
            if (person.IsSelf is null) return null;
            // Google can list the same person again under an identity it never shows, which its helper
            // gives an id and no phone. With neither, this may be a counterpart whose number is unknown.
            if (string.IsNullOrWhiteSpace(person.Phone))
            {
                if (string.IsNullOrWhiteSpace(person.Id)) return null;
                continue;
            }
            // A national display can mean different countries. Only a visible counterpart's
            // provider number or an explicit international display can establish the country.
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
        MergedConversation[] existing, IReadOnlyCollection<string> exceptions, out VoiceLinkCounts counts)
    {
        counts = default;
        var targets = new Dictionary<string, string>();
        var unread = new List<VoiceReadPoint>();
        if (enabled.Length == 0) return new(enabled, [.. exceptions], targets, []);
        var texts = new Dictionary<string, (ChatSummary Row, int Chats)>();
        var calls = new List<ChatSummary>();
        foreach (var row in rows)
        {
            if (row.Network == "Google Messages" && row.Id?.StartsWith("google-direct:", StringComparison.Ordinal) == true)
            {
                if (Number(row) is { } destination) texts[destination] = (row, texts.GetValueOrDefault(destination).Chats + 1);
                else if (row.Type != "single" || row.IsSpam) continue;
                else if (row.Participants?.Any(p => p is { IsSelf: not true } && GoogleVoiceIds.Number(p.Phone) is not null) == true)
                    counts = counts with { UnclearNumber = counts.UnclearNumber + 1 };
                else counts = counts with { NoNumber = counts.NoNumber + 1 };
            }
            else if (row.Network == GoogleVoiceIds.Network && row.UnreadCount > 0) calls.Add(row);
        }
        foreach (var (number, (text, chats)) in texts)
        {
            // Which of several conversations a call belongs in is a guess, so none of them takes it.
            if (chats > 1) { counts = counts with { SharedNumber = counts.SharedNumber + chats }; continue; }
            if (text.IsReadOnly || (text.ExpectedTransport is null or "" ? text.Preview?.Transport : text.ExpectedTransport) is not ("SMS" or "RCS"))
            {
                counts = counts with { NoTextRoute = counts.NoTextRoute + 1 };
                continue;
            }
            var caller = NotificationIdentity.Hash(number);
            if (exceptions.Contains(caller)) { counts = counts with { KeptApart = counts.KeptApart + 1 }; continue; }
            targets.Add(caller, text.Id);
            counts = counts with { Matched = counts.Matched + 1 };
        }
        var index = new VoiceLinkIndex(enabled, [.. exceptions], targets, []);
        foreach (var call in calls)
            if (index.Owner(call, existing) is { } owner && call.Preview is { } message)
                unread.Add(new(owner, call.Id, message.Id, message.Timestamp, message.CallKind!));
        return index with { Unread = [.. unread] };
    }
}
