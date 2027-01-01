using System.Text.Json;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

// Merge the protected Google archive index with the session-only catalogue, newest first.
// Cursor buffers retain an unconsumed provider page so an uneven service mix cannot lose results.
// History another provider keeps on this PC (Messenger's messages.db) joins the catalogue's side of the merge: it is
// answered whole, like the catalogue, so the same cursor pages through both.
// Names are the list's: the archive knows only Google's own, so a Google conversation is found by either and shown by the
// list's, and a merge by the name it was given. The phone finds both the same way (SearchText.names).
public sealed class UniversalSearchBackend(ISearchBackend archive, LocalSearchCatalog catalog, IAccessTokenStore tokens, MergedConversations? merges = null,
    IKeptHistorySearch? kept = null) : ISearchBackend, ISearchScopeInfo
{
    // The local side resumes after the last hit it gave, by that hit's place in the order. An index into the list would be wrong
    // by the next page: the catalogue takes messages in and lets them go between pages, which moves every later hit, so one
    // would show twice or never.
    // A conversation found by name is one result whatever its time does, so those resume by the ids given instead (Given).
    private sealed record Place(DateTimeOffset? Time, string ChatId, string? MessageId);
    private sealed record Cursor(string Request, int Generation, string? ArchiveNext, bool ArchiveDone, SearchHit[] Buffer, Place? LastLocal, string[] Given, string[]? Linked);
    // Only what a search can miss. Google Messages and Messenger answer from a history kept for them; the rest from what the
    // catalogue holds: messages loaded since the app started and, for Google Voice and Instagram, saved copies of recent conversations (SavedSearchSeeding).
    public string SearchScopeDescription => "Google Voice, Instagram and Hermes: recent messages only.";
    private const int PageSize = 30;
    // The phone's words for the same (HistorySearch.kt), held to one table by kept-search-cases.json.
    private const string OlderLeftOut = "Showing only the newest matches from Messenger. Narrow your search to find older ones.";

    public async Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!request.CanSearch) return new([], false, null, null);
        var names = request.Kind != SearchKind.Messages;
        var person = request.Filters?.Person is { Length: > 0 } asked ? asked : null;
        var generation = catalog.SetProfile(await ProfileEpochs.ReadAsync(tokens, cancellationToken));
        var signature = NotificationIdentity.Hash(JsonSerializer.Serialize(request));
        if (merges is not null && (names || person is not null))
        {
            await merges.EnsureLoadedAsync();
            cancellationToken.ThrowIfCancellationRequested();
        }
        Cursor state;
        try
        {
            state = cursor is null ? new(signature, generation, null, false, [], null, [], person is null ? null : Linked(person)) :
                JsonSerializer.Deserialize<Cursor>(Convert.FromBase64String(cursor)) ?? throw new FormatException();
            if (state.Request != signature || state.Generation != generation) throw new FormatException();
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        { throw new BackendException(BackendFailure.Unsupported, $"Search changed. Search again to refresh results."); }

        // The person's conversations as the first page found them: a name read or changed since must not move the later pages.
        if (person is not null) request = request with { Filters = request.Filters! with { LinkedChatIds = state.Linked } };

        var google = request.ChatId is null || IsGoogle(request.ChatId);
        google &= request.Filters?.Service is not { Length: > 0 } service || service == "Google Messages";
        if (!google) state = state with { ArchiveDone = true, Buffer = [] };
        var local = (await Task.Run(() => catalog.Search(request, cancellationToken), cancellationToken))
            .Where(hit => names || !IsGoogle(hit.Chat.Id)).ToArray();
        // A name search gives each conversation once, from whichever side reaches it first, and a merge with its members.
        var given = new HashSet<string>(state.Given, StringComparer.Ordinal);
        var rows = new Dictionary<string, ChatSummary>(StringComparer.Ordinal);
        if (names)
        {
            // A merge adds nothing to a member found by its own name, which opens it too.
            var found = local.Select(hit => hit.Chat.Id).Concat(given).ToHashSet(StringComparer.Ordinal);
            var merged = merges?.SearchNames(request).Where(merge => !Ids(merge).Any(found.Contains)).Select(merge => new SearchHit(merge, null)) ?? [];
            local = [.. local.Where(hit => !given.Contains(hit.Chat.Id)).Concat(merged)];
            Array.Sort(local, Compare);
            foreach (var hit in local) foreach (var id in Ids(hit.Chat)) rows[id] = hit.Chat;
        }
        var olderLeftOut = false;
        if (kept is not null && request.Kind == SearchKind.Messages)
        {
            // Answers with nothing when it cannot answer (IKeptHistorySearch); one that throws anyway must not take every other
            // service's results with it.
            IReadOnlyList<SearchHit> saved;
            try
            {
                var page = await kept.SearchAsync(request, cancellationToken);
                saved = page.Items;
                olderLeftOut = page.HasMore;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception) { saved = []; }
            // A message this session has loaded is the catalogue's to answer for, matching or not: its copy is the one
            // the conversation shows, and the kept copy can only be the same message or an older state of it.
            if (saved.Count > 0)
            {
                var combined = local.Concat(saved.Where(hit => hit.Message is { } message && !catalog.Holds(MessageIdentity.Key(message)))).ToList();
                combined.Sort(Compare);
                local = [.. combined];
            }
        }
        if (!names && state.LastLocal is { } last) local = [.. local.Where(hit => Compare(PlaceOf(hit), last) > 0)];
        var offset = 0;
        var hits = new List<SearchHit>();
        string? warning = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (hits.Count < PageSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (state.Buffer.Length == 0 && !state.ArchiveDone)
            {
                var previous = state.ArchiveNext;
                var page = await archive.SearchAsync(request, previous, cancellationToken);
                warning ??= page.Warning;
                var stalled = page.HasMore && (page.OldestCursor is null || page.OldestCursor == previous || !seen.Add(page.OldestCursor));
                state = state with { ArchiveNext = page.OldestCursor, ArchiveDone = !page.HasMore || stalled, Buffer = page.Items.ToArray() };
                if (stalled) warning = "One service stopped returning more results. Search again to refresh it.";
                if (state.Buffer.Length == 0 && !state.ArchiveDone) continue;
            }
            var a = state.Buffer.FirstOrDefault();
            var b = offset < local.Length ? local[offset] : null;
            if (a is null && b is null) break;
            var takeArchive = a is not null && (b is null || Compare(a, b) <= 0);
            if (takeArchive)
            {
                state = state with { Buffer = state.Buffer[1..] };
                // As the list shows it, with the time it is placed by and the words of that time.
                var shown = rows.GetValueOrDefault(a!.Chat.Id) ?? catalog.Chat(a.Chat.Id) ?? a.Chat;
                Give(a with { Chat = shown with { LastActivity = a.Chat.LastActivity, Preview = a.Chat.Preview } });
            }
            else { Give(b!); offset++; state = state with { LastLocal = PlaceOf(b!) }; }
        }
        void Give(SearchHit hit)
        {
            if (names && given.Contains(hit.Chat.Id)) return;
            hits.Add(hit);
            if (names) given.UnionWith(Ids(hit.Chat));
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (generation != catalog.SetProfile(await ProfileEpochs.ReadAsync(tokens, cancellationToken)))
            throw new BackendException(BackendFailure.NotReady, $"The connected accounts changed. Search again.");
        if (olderLeftOut) warning = warning is null ? OlderLeftOut : warning + " " + OlderLeftOut;
        if (names) state = state with { Given = [.. given], Buffer = [.. state.Buffer.Where(hit => !given.Contains(hit.Chat.Id))] };
        var more = state.Buffer.Length > 0 || !state.ArchiveDone || local.Skip(offset).Any(hit => !names || !given.Contains(hit.Chat.Id));
        return new(hits, more, more ? Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(state)) : null, null, Warning: warning);
    }

    private static bool IsGoogle(string chatId) => chatId.StartsWith("google-direct:", StringComparison.Ordinal);
    // The conversations a person filter takes in beyond those whose own service names them so: that person's merges, and the
    // Google conversations the list shows by that name.
    private string[] Linked(string person) =>
        [.. (merges?.SearchMemberIds(person) ?? []).Concat(catalog.ChatsOf(person).Where(IsGoogle)).Distinct(StringComparer.Ordinal)];
    private static IEnumerable<string> Ids(ChatSummary row) => row.MemberChatIds.Append(row.Id);
    private static int Compare(SearchHit a, SearchHit b) => Compare(PlaceOf(a), PlaceOf(b));
    private static Place PlaceOf(SearchHit hit) => new(hit.Message?.Timestamp ?? hit.Chat.LastActivity, hit.Chat.Id, hit.Message?.Id);
    private static int Compare(Place a, Place b)
    {
        var time = Nullable.Compare(b.Time, a.Time);
        if (time != 0) return time;
        var chat = string.Compare(a.ChatId, b.ChatId, StringComparison.Ordinal);
        return chat != 0 ? chat : string.Compare(a.MessageId, b.MessageId, StringComparison.Ordinal);
    }
}
