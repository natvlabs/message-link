using MessageLink.Core.Messaging;

namespace MessageLink.Core.Services;

public sealed record MediaRange(byte[] Bytes, long Total);

// Even on a miss, scope the connection's short-lived whole-file answer to this account session.
public sealed record CachedMedia(string Scope, CancellationToken Ended, MediaRange? Range,
    Func<CancellationToken, Task<MediaDownload>>? Fetch = null);

// Fetching all bytes from a helper need not mean a client has read all of them.
public sealed record MediaDownload(byte[] Bytes, Func<CancellationToken, Task>? Complete = null);

public interface IMediaReader
{
    Task<CachedMedia?> ReadCachedVideoAsync(MessageAttachment attachment, long offset, int count, CancellationToken cancellationToken)
        => Task.FromResult<CachedMedia?>(null);

    // inline: the conversation is drawing this small, so the smaller copy will do and the full one is not worth
    // fetching. Opening it asks without this, and gets the photograph itself.
    Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false);

    // The whole photo, for a copy that outlives the service's own (SavedPhotos). Null for one its service says expires.
    async Task<byte[]?> ReadToKeepAsync(MessageAttachment attachment, CancellationToken cancellationToken) =>
        await ReadImageAsync(attachment, cancellationToken);

    // A generated Messenger picture already attached to a message. Never fall back to an on-screen
    // read: a failure there can remove the card and fetch the page again.
    Task<byte[]> PrefetchLinkImageAsync(MessageAttachment attachment, CancellationToken cancellationToken)
        => throw new NotSupportedException();
}
