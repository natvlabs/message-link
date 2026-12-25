using System.Text.Json;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.App.Services;

internal sealed class ProviderAccountSearch(ProviderAccounts accounts, ISearchBackend legacy) : ISearchBackend
{
    private sealed record Position(string Key, string? Cursor);
    public async Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default)
    {
        if (request.ChatId is { } other && !other.StartsWith("google-direct:", StringComparison.Ordinal)) return new([], false, null, null);
        if (request.ChatId is { } chat) return await accounts.Google(chat).SearchAsync(request, cursor, cancellationToken);
        var sources = new List<(string Key, ISearchBackend Search)> { ("legacy", legacy) };
        sources.AddRange(accounts.Added.OfType<ProviderAccounts.Account<GoogleMessages.GoogleAccountParts>>().Where(a => a.Backend.Backend.Files.SessionSaved).Select(a => (a.Registration.Key, (ISearchBackend)a.Backend.Backend)));
        var position = new Position("legacy", null);
        if (cursor is not null)
        {
            try { if (cursor.Length > 8192) throw new FormatException(); position = JsonSerializer.Deserialize<Position>(Convert.FromBase64String(cursor)) ?? throw new FormatException(); }
            catch (Exception e) when (e is FormatException or JsonException) { throw new ArgumentException("Search again to load more results."); }
        }
        var index = sources.FindIndex(s => s.Key == position.Key);
        if (index < 0) throw new ArgumentException("That account was removed. Search again.");
        for (; index < sources.Count; index++)
        {
            var source = sources[index];
            var page = await source.Search.SearchAsync(request, source.Key == position.Key ? position.Cursor : null, cancellationToken);
            var next = page.HasMore && page.OldestCursor is { } more ? new Position(source.Key, more) : index + 1 < sources.Count ? new Position(sources[index + 1].Key, null) : null;
            if (page.Items.Count == 0 && !page.HasMore && next is not null) continue;
            return page with { HasMore = next is not null, OldestCursor = next is null ? null : Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(next)) };
        }
        return new([], false, null, null);
    }
}

internal sealed class ProviderAccountKeptHistory(ProviderAccounts accounts, IKeptHistorySearch? legacy, IHelperCellUnprotector cells, Action<string> log) : IKeptHistorySearch
{
    private readonly Dictionary<string, IKeptHistorySearch> readers = [];
    private IReadOnlyList<(AccountNamespace Ids, IKeptHistorySearch Reader)> Sources()
    {
        lock (readers)
        {
            var active = accounts.Added.OfType<ProviderAccounts.Account<MessengerBackend>>().ToArray();
            foreach (var key in readers.Keys.Except(active.Select(a => a.Registration.Key)).ToArray()) readers.Remove(key);
            var result = new List<(AccountNamespace, IKeptHistorySearch)>();
            if (legacy is not null) result.Add((new(), legacy));
            foreach (var account in active)
            {
                if (!readers.TryGetValue(account.Registration.Key, out var reader))
                {
                    reader = new MessengerKeptHistory(() =>
                    {
                        if (!accounts.Added.Any(a => a.Registration.Key == account.Registration.Key) || account.Backend.SelfId is not { } self) return null;
                        var privateRoot = account.Slot.HelperEnvironment.GetValueOrDefault(MessengerKeptAccount.PrivateRootVariable);
                        return privateRoot is not null ? MessengerKeptAccount.In(privateRoot, self) :
                            new(self, account.Slot.PathFor("Messenger", "accounts", MessengerKeptAccount.StoreKey(self), "messages.db"), MessengerKeptAccount.StoreKey(self));
                    }, _ => null, log, cells);
                    readers.Add(account.Registration.Key, reader);
                }
                result.Add((account.Slot.Ids, reader));
            }
            return result;
        }
    }
    /// <summary>How many messages the accounts' readers hold in memory now, for the memory report. Reads nothing.</summary>
    internal long HeldMessages => Sources().Select(source => source.Reader).OfType<MessengerKeptHistory>().Sum(reader => (long)reader.HeldMessages);
    public void Warm() { foreach (var source in Sources()) source.Reader.Warm(); }
    public async Task<Page<SearchHit>> SearchAsync(SearchRequest request, CancellationToken cancellationToken)
    {
        var hits = new List<SearchHit>();
        var leftOut = false;
        foreach (var source in Sources())
        {
            if (request.ChatId is { } chat && AccountNamespace.KeyOf(chat) != source.Ids.Key) continue;
            var links = request.Filters?.LinkedChatIds?.Where(id => AccountNamespace.KeyOf(id) == source.Ids.Key).Select(source.Ids.Native).ToArray();
            var local = request with { ChatId = request.ChatId is { } selected ? source.Ids.Native(selected) : null,
                Filters = request.Filters is { } filters ? filters with { LinkedChatIds = links } : null };
            var page = await source.Reader.SearchAsync(local, cancellationToken);
            leftOut |= page.HasMore;
            foreach (var hit in page.Items)
                hits.Add(new(source.Ids.Map(hit.Chat), hit.Message is null ? null : source.Ids.Map(hit.Message)));
        }
        // Newest first across the accounts, not one account after another: a server that can't send them all keeps the front.
        return new([.. hits.OrderByDescending(hit => hit.Message?.Timestamp).ThenBy(hit => hit.Chat.Id, StringComparer.Ordinal)
            .ThenBy(hit => hit.Message?.Id, StringComparer.Ordinal)], leftOut, null, null);
    }
}
