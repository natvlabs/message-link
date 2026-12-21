using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;

namespace MessageLink.App.Services;

/// <summary>
/// The still behind a video's play button, made by a client of a Message Link Server. When a remote server
/// cannot make stills and the service sent none (<see cref="ProviderMedia.DerivesVideoStill"/>), this
/// client reads the clip whole as playing it does (one transfer: the server keeps it, and play finds it there) and makes the frame itself,
/// with <see cref="VideoStills"/> as in process: one download and one extraction per video however many tiles ask, a clip that gave none
/// left alone for a while, and the same log line.
/// <para>
/// The frames are kept in a protected cache of their own, <c>&lt;data root&gt;\Server\video-stills.db</c>, never this PC's <c>media.db</c>:
/// nothing from before the move is read or used. Entries are filed under the pinned server's id rather than the Google profile, which a
/// client learns only from the server's state (and a server with Google unpaired, a Voice-only one, has none), so a frame is kept from the
/// first draw, and another server's frames are never this one's.
/// </para>
/// </summary>
internal sealed class ClientVideoStills(IVideoFrameExtractor extractor, MessageLink.Storage.MediaDiskCache cache, string serverId, Action<string>? log = null)
{
    public const string FileName = "video-stills.db";
    // Frames are at most 960 pixels on their long side; this holds some hundreds, and the oldest go first.
    private const long Capacity = 64L * 1024 * 1024;

    private readonly VideoStills stills = new(extractor, cache, new ProfileEpochs(_ => Task.FromResult<string?>(serverId)), log);

    // A kept chat can open before the first state. Unknown is not a reason to start downloading the video.
    private static async Task<bool> UseServerAsync(ServerStateCache state, CancellationToken token)
    {
        if (!state.HasState)
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void Changed(object? sender, ServerState snapshot) => ready.TrySetResult();
            state.StateChanged += Changed;
            try
            {
                if (!state.HasState) await ready.Task.WaitAsync(token).ConfigureAwait(false);
            }
            finally { state.StateChanged -= Changed; }
        }
        return state.Limits.MakesVideoStills;
    }

    /// <summary>The cache the frames are kept in, for Settings' Clear pictures, which empties it with media.db.</summary>
    internal MessageLink.Storage.MediaDiskCache Cache { get; } = cache;

    /// <summary>Where the frames are kept: a file of their own beside the server's settings, apart from <c>media.db</c>.</summary>
    public static string CachePath() => AppPaths.Combine("Server", FileName);

    /// <summary>
    /// The cache for Clear pictures in a run that makes no stills (one that does not use a server now), when a file of them is left from one that did; null when there is none.
    /// Nothing else has it open in such a run.
    /// </summary>
    public static MessageLink.Storage.MediaDiskCache? LeftForClearing(IStateProtector protector) =>
        File.Exists(CachePath()) ? new MessageLink.Storage.MediaDiskCache(CachePath(), protector, Capacity) : null;

    /// <summary>The client's stills over its own cache, or null when this PC cannot make a frame (no extractor), when the tile keeps its play button.</summary>
    public static ClientVideoStills? Create(IVideoFrameExtractor? extractor, IStateProtector protector, string serverId, Action<string>? log = null) =>
        extractor is null ? null : new(extractor, new MessageLink.Storage.MediaDiskCache(CachePath(), protector, Capacity), serverId, log);

    /// <summary>The client's frame, or null to ask the server for one.</summary>
    internal async Task<byte[]?> ReadAsync(MessageAttachment video, ServerStateCache state,
        Func<CancellationToken, Task<byte[]>> readVideo, CancellationToken token)
    {
        // After a server upgrade a frame already made here may be the only remaining copy.
        if ((!state.HasState || state.Limits.MakesVideoStills) &&
            await Cache.ReadAsync(serverId, VideoStills.FrameKey(video), token).ConfigureAwait(false) is { } kept) return kept;
        return await UseServerAsync(state, token).ConfigureAwait(false)
            ? null : await stills.ReadAsync(video, readVideo, token).ConfigureAwait(false);
    }

    internal async Task<long?> PrepareAsync(MessageAttachment video, ServerStateCache state, IMediaPreparer host,
        Func<CancellationToken, Task<byte[]>> readVideo, CancellationToken token)
    {
        if (await UseServerAsync(state, token).ConfigureAwait(false))
            return await Cache.HoldsAsync(serverId, VideoStills.FrameKey(video), token).ConfigureAwait(false)
                ? 0 : await host.PrepareImageAsync(video, token).ConfigureAwait(false);
        return await stills.PrepareAsync(video, readVideo, token).ConfigureAwait(false);
    }
}
