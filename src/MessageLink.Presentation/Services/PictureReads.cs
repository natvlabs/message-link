using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>
/// The few pictures read and decoded at once. A still made from a video takes none of their places: it can wait on a whole
/// video's download, and its turn is kept where it is made (<c>VideoStills</c>), which hands over one already made without
/// a wait.
/// </summary>
public sealed class PictureReads(int places)
{
    private readonly SemaphoreSlim free = new(places);

    /// <summary>Runs <paramref name="read"/> in the caller's own context, once this picture has its place.</summary>
    public async Task<T> RunAsync<T>(MessageAttachment picture, Func<Task<T>> read, CancellationToken token)
    {
        if (ProviderMedia.DerivesVideoStill(picture)) return await read();
        await free.WaitAsync(token);
        try { return await read(); }
        finally { free.Release(); }
    }
}
