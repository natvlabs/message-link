using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Protocol;

/// <summary>
/// The server's kept history for the client's universal search: <c>search.query</c> with the kept source, and a warm-up
/// that is sent without waiting. The store is read only on the server, so the matches, their order and how many of the
/// newest there are room for are the server's own; a server that cannot answer fails the call, which the universal search already treats as no kept
/// results.
/// </summary>
public sealed class KeptHistoryProxy(ProtocolClient client) : IKeptHistorySearch
{
    public Task<Page<SearchHit>> SearchAsync(SearchRequest request, CancellationToken cancellationToken) =>
        client.CallAsync<SearchQueryParams, Page<SearchHit>>(ProtocolMethods.SearchQuery, new(request, null, SearchQueryParams.KeptSource), cancellationToken);

    // Best effort: the first search simply waits for the read itself when this did not get there.
    public void Warm() => _ = Task.Run(async () =>
    {
        try { await client.CallAsync<Done>(ProtocolMethods.SearchWarmKept).ConfigureAwait(false); }
        catch (Exception) { /* a warm-up that did not start is only slower */ }
    });
}
