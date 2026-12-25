using MessageLink.Core.Messaging;

namespace MessageLink.Core.Services;

// History a provider's own helper keeps on this PC, searched here without the network: Messenger's messages.db.
// It answers every match at once, newest first, and the universal search merges those with what this session loaded.
// HasMore, always without a cursor, says older matches were left out: a server's answer holds only so many.
// A source that cannot be read at the moment (busy, missing, another account's) answers with nothing rather than an
// error, so the other services' results are never held up or replaced by a failure notice.
public interface IKeptHistorySearch
{
    Task<Page<SearchHit>> SearchAsync(SearchRequest request, CancellationToken cancellationToken);
    // Starts the first read in the background, so the first search does not wait for the whole of it. Best effort.
    void Warm() { }
}
