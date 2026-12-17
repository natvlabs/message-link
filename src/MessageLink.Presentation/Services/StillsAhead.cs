using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>
/// Stills made from videos before their conversation opens, for a video whose network sent none
/// (<see cref="ProviderMedia.DerivesVideoStill"/>). Each costs the whole video, so this decides which are worth it, and
/// makes them one at a time whoever asks: <see cref="IncomingPhotos"/> for what arrives, <see cref="RecentPhotos"/> for
/// the conversations at the top of the list. The app has one of these.
/// </summary>
/// <param name="prepare">Makes and keeps one still (<c>IMediaPreparer.PrepareImageAsync</c>).</param>
/// <param name="metered">Whether Windows says the connection is metered now. Asked as each video's turn comes.</param>
public sealed class StillsAhead(Func<MessageAttachment, CancellationToken, Task<long?>> prepare, Func<bool> metered, TimeProvider? clock = null)
{
    /// <summary>The largest video downloaded for a still nobody has asked to see yet.</summary>
    public const long VideoLimit = 25L * 1024 * 1024;
    /// <summary>How long one video may take: 25 MB in this time is under 2 Mbit/s. A slower one is left for its tile.</summary>
    public static readonly TimeSpan Attempt = TimeSpan.FromMinutes(2);
    private readonly SemaphoreSlim turn = new(1);

    /// <summary>Whether to make a still for this now: a video that needs one, whole on the phone, of a known size within
    /// <see cref="VideoLimit"/>, and not on a metered connection.</summary>
    public bool Wants(MessageAttachment video) =>
        ProviderMedia.DerivesVideoStill(video) && video.Availability is null && video.Size is > 0 and <= VideoLimit && !metered();

    /// <summary>
    /// Makes the still in its turn and keeps it. The bytes downloaded; 0 when it was already kept; null when it is not
    /// wanted or cannot be kept. A video that takes longer than <see cref="Attempt"/> is given up, even when its download
    /// doesn't stop for being cancelled, so the next one gets its turn.
    /// </summary>
    public async Task<long?> MakeAsync(MessageAttachment video, CancellationToken token)
    {
        await turn.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!Wants(video)) return null;
            using var limit = new CancellationTokenSource(Attempt, clock ?? TimeProvider.System);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token, limit.Token);
            return await prepare(video, attempt.Token).WaitAsync(attempt.Token).ConfigureAwait(false);
        }
        finally { turn.Release(); }
    }
}
