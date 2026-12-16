using MessageLink.Core.Messaging;

namespace MessageLink.Core.Services;

public interface IMediaReader
{
    // inline: the conversation is drawing this small, so the smaller copy will do and the full one is not worth
    // fetching. Opening it asks without this, and gets the photograph itself.
    Task<byte[]> ReadImageAsync(MessageAttachment attachment, CancellationToken cancellationToken = default, bool inline = false);

    // A generated Messenger picture already attached to a message. Never fall back to an on-screen
    // read: a failure there can remove the card and fetch the page again.
    Task<byte[]> PrefetchLinkImageAsync(MessageAttachment attachment, CancellationToken cancellationToken)
        => throw new NotSupportedException();
}
