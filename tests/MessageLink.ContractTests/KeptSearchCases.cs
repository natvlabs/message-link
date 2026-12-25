using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// Fixtures/kept-search-cases.json as a server's kept history and the universal search over it, for the PC's and mlink's
// checks. The phone reads the same table in HistorySearchTest.
internal sealed record KeptSearchCase(string Name, IReadOnlyList<SearchHit> Found, bool LeftOut, string? Notice) : IKeptHistorySearch
{
    public Task<Page<SearchHit>> SearchAsync(SearchRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(new Page<SearchHit>(Found, LeftOut, null, null));

    public ISearchBackend Search() => new UniversalSearchBackend(new NothingArchived(), new LocalSearchCatalog(), new FakeTokens("kept-cases"), kept: this);

    public static IReadOnlyList<KeptSearchCase> All()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "tests", "MessageLink.ContractTests", "Fixtures", "kept-search-cases.json");
            if (!File.Exists(path)) continue;
            using var file = JsonDocument.Parse(File.ReadAllText(path));
            KeptSearchCase[] cases = [.. file.RootElement.GetProperty("cases").EnumerateArray().Select(Read)];
            return cases.Length >= 3 ? cases : throw new Exception("The kept search table is short");
        }
        throw new Exception("The repository was not found");
    }

    private static KeptSearchCase Read(JsonElement item)
    {
        TestKit.Only(item, "name found leftOut notice");
        var newest = new DateTimeOffset(2026, 8, 15, 12, 0, 0, TimeSpan.Zero);
        return new(item.GetProperty("name").GetString()!, [.. item.GetProperty("found").EnumerateArray().Select((id, i) => Hit(id.GetString()!, newest.AddMinutes(-i), "Sample words"))],
            item.GetProperty("leftOut").GetBoolean(), item.GetProperty("notice").GetString());
    }

    internal static SearchHit Hit(string id, DateTimeOffset at, string text, string chat = "messenger:sample") => new(
        new(chat, "messenger:account", "Sample", "Messenger", "single", at, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0),
        new(id, chat, "person", "Sample", at, id, text, "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>())));

    private sealed class NothingArchived : ISearchBackend
    {
        public Task<Page<SearchHit>> SearchAsync(SearchRequest request, string? cursor = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new Page<SearchHit>([], false, null, null));
    }
}
