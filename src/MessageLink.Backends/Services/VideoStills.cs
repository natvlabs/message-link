using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services;

// The still behind a video's play button for a network that sent none (Google Messages often sends no thumbnail for a
// video, an iPhone's over RCS especially; Google Voice never does). The video is read whole the way playing it reads
// it, so pressing play afterwards finds it in the provider's own cache and downloads nothing, a frame is made from
// those bytes in memory (IVideoFrameExtractor), and that frame is kept in the protected media cache under its own key,
// so it is made once.
//
// Asked by a tile that is on screen (ReadAsync), and ahead of one for the videos StillsAhead chooses (PrepareAsync).
// Concurrent asks for one video share one download and one extraction, and different videos are made one after another, so
// a conversation full of them does not crowd out its photos. One already made is handed over without waiting its turn.
//
// Whom a frame is kept for is the caller's to say. On a server it is the Google profile, as for every entry of the media
// cache: once that changes, a frame begun under the last one is neither kept nor given to anyone. A client of a server
// makes its own frames (ClientVideoStills) and keeps them in a cache of its own under the server's id: its profile
// follows the server's Google pairing, and a server with Google unpaired would keep nothing.
internal sealed class VideoStills(IVideoFrameExtractor extractor, MessageLink.Storage.MediaDiskCache disk, ProfileEpochs profiles,
    Action<string>? log = null)
{
    public VideoStills(IVideoFrameExtractor extractor, MessageLink.Storage.MediaDiskCache disk, IAccessTokenStore tokens, Action<string>? log = null)
        : this(extractor, disk, ProfileEpochs.Of(tokens), log) { }

    // The longest side of a kept frame, and its JPEG quality: the conversation draws a still no larger than 840 by 640.
    internal const int LongEdge = 960;
    private static readonly TimeSpan Kept = TimeSpan.FromDays(30);
    // How long a video that gave no frame is left alone before it is tried again. It was downloaded and tried once;
    // trying it again each time its tile scrolls into view would decode a clip the platform cannot play, over and over.
    private static readonly TimeSpan GaveUpFor = TimeSpan.FromMinutes(10);
    private readonly Action<string> write = log ?? MessageLink.App.Services.AppLog.Write;
    private readonly SemaphoreSlim turns = new(1), extraction = new(1);
    private readonly object gate = new();
    private readonly Dictionary<(ProfileEpoch, string), Flight> flights = [];
    private readonly Dictionary<string, DateTimeOffset> gaveUp = [];
    private readonly HashSet<string> told = [];

    private sealed class Flight
    {
        public readonly CancellationTokenSource Cancellation = new();
        public Task<Made> Task = null!;
        public int Users;
    }

    private readonly record struct Made(byte[] Frame, long VideoBytes);

    /// <summary>How long a video being made keeps the next one waiting. One slower than this, or stuck, goes on beside
    /// it.</summary>
    internal TimeSpan TurnLimit { get; init; } = TimeSpan.FromSeconds(30);

    // Passes the turn on once: when the video is done, or when it has had it for TurnLimit.
    private sealed class Turn : IDisposable
    {
        private readonly SemaphoreSlim turns;
        private readonly Timer limit;
        private int passed;
        public Turn(SemaphoreSlim turns, TimeSpan longest) { this.turns = turns; limit = new(_ => Pass(), null, longest, Timeout.InfiniteTimeSpan); }
        private void Pass() { if (Interlocked.Exchange(ref passed, 1) == 0) turns.Release(); }
        public void Dispose() { limit.Dispose(); Pass(); }
    }

    /// <summary>The key a video's kept frame has in the media cache: apart from the video's own bytes and from a
    /// provider's thumbnail.</summary>
    internal static string FrameKey(MessageAttachment video) => video.Id + ":frame";

    // Kept in its place for a video that was downloaded and gave none, so it is not downloaded ahead again at every launch.
    // Only PrepareAsync heeds it: a tile on screen tries again, and may succeed once Windows has the codec.
    private static string NoFrameKey(MessageAttachment video) => video.Id + ":no-frame";

    // By the profile rather than its epoch: a video that gave no frame gives none after a switch away and back.
    private static string GaveUpKey(ProfileEpoch at, MessageAttachment video) => at.Profile + "\n" + video.Id;

    /// <summary>
    /// The still the provider itself sent was used. One line per video and session, so the log says how often a network
    /// sends none without a line for every redraw of a tile.
    /// </summary>
    internal void NoteProvider(MessageAttachment video) => Tell(video, "provider", 0, 0, once: true);

    /// <summary>
    /// A JPEG of the video's still, from the kept frame when there is one, otherwise made from the video that
    /// <paramref name="readVideo"/> returns. Throws as an unavailable picture does (<c>media_unavailable</c>) when no
    /// frame can be made, and passes on a transient failure of the read (not connected, a network error) unchanged and
    /// unremembered.
    /// </summary>
    internal async Task<byte[]> ReadAsync(MessageAttachment video, Func<CancellationToken, Task<byte[]>> readVideo, CancellationToken cancellationToken)
    {
        var at = await profiles.FollowAsync(cancellationToken);
        if (at.Profile is { } profile && await disk.ReadAsync(profile, FrameKey(video), cancellationToken, renewFor: Kept) is { } saved)
        {
            await VerifyAsync(at, cancellationToken);
            Tell(video, "frame", 0, 0, once: true);
            return saved;
        }
        return (await JoinAsync(video, at, readVideo, cancellationToken)).Frame;
    }

    /// <summary>
    /// Makes and keeps the still without handing it over. How many bytes of video it took; 0 when it was already kept; null
    /// when there is nowhere to keep it, as the next ask would only make it again, or when the video gave no frame before,
    /// at this launch or an earlier one. Throws as <see cref="ReadAsync"/> does.
    /// </summary>
    internal async Task<long?> PrepareAsync(MessageAttachment video, Func<CancellationToken, Task<byte[]>> readVideo, CancellationToken cancellationToken)
    {
        var at = await profiles.FollowAsync(cancellationToken);
        if (at.Profile is not { } profile) return null;
        if (await disk.HoldsAsync(profile, FrameKey(video), cancellationToken)) return 0;
        if (await disk.HoldsAsync(profile, NoFrameKey(video), cancellationToken)) return null;
        return (await JoinAsync(video, at, readVideo, cancellationToken)).VideoBytes;
    }

    // Ends what was asked under a profile that is not the one there is now.
    private static async Task VerifyAsync(ProfileEpoch at, CancellationToken cancellationToken)
    {
        if (!await at.StillAsync(cancellationToken)) throw new OperationCanceledException("Media account changed.");
    }

    // The making of this video's still, started here or already under way; one nobody waits for any more is cancelled.
    private async Task<Made> JoinAsync(MessageAttachment video, ProfileEpoch at, Func<CancellationToken, Task<byte[]>> readVideo, CancellationToken cancellationToken)
    {
        var flightKey = (at, FrameKey(video));
        Flight flight;
        lock (gate)
        {
            if (gaveUp.TryGetValue(GaveUpKey(at, video), out var until) && until > DateTimeOffset.UtcNow) throw Unavailable();
            if (!flights.TryGetValue(flightKey, out flight!))
            {
                flight = new();
                flights[flightKey] = flight;
                flight.Task = MakeAsync(video, at, readVideo, flight.Cancellation.Token);
            }
            flight.Users++;
        }
        try
        {
            var made = await flight.Task.WaitAsync(cancellationToken);
            await VerifyAsync(at, cancellationToken);
            return made;
        }
        finally
        {
            lock (gate)
            {
                if (--flight.Users == 0)
                {
                    if (flights.GetValueOrDefault(flightKey) == flight) flights.Remove(flightKey);
                    // Nobody is waiting for it any more: a tile scrolled away before the video arrived. Let it go.
                    if (!flight.Task.IsCompleted) flight.Cancellation.Cancel();
                    _ = RetireAsync(flight);
                }
            }
        }
    }

    private static async Task RetireAsync(Flight flight)
    {
        try { await flight.Task; } catch { /* Observed so that a late failure is not unhandled. */ }
        finally { flight.Cancellation.Dispose(); }
    }

    private async Task<Made> MakeAsync(MessageAttachment video, ProfileEpoch at, Func<CancellationToken, Task<byte[]>> readVideo, CancellationToken token)
    {
        var (profile, key) = (at.Profile, FrameKey(video));
        await turns.WaitAsync(token);
        using var turn = new Turn(turns, TurnLimit);
        // Whoever asked found nothing kept, but another ask may have kept it and left since. One that gave no frame is
        // JoinAsync's to remember (gaveUp), not looked for here.
        if (profile is not null && await disk.ReadAsync(profile, key, token, renewFor: Kept) is { } kept)
        {
            Tell(video, "frame", 0, 0, once: true);
            return new(kept, 0);
        }
        var began = System.Diagnostics.Stopwatch.GetTimestamp();
        long videoBytes = 0;
        byte[]? frame = null;
        var tried = false;
        try
        {
            var bytes = await readVideo(token);
            videoBytes = bytes.LongLength;
            if (bytes.Length > 0)
            {
                await extraction.WaitAsync(token);
                try
                {
                    tried = true;
                    frame = await extractor.ExtractJpegAsync(bytes, video.MimeType ?? "video/mp4", LongEdge, token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException) { frame = null; }
                finally { extraction.Release(); }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception failure) when (!Permanent(failure)) { throw; }
        catch (Exception) { /* The provider says there is no such video: nothing to make a frame from. */ }
        // Asked even when everyone has just left: the video has been downloaded, so what came of it is kept.
        await VerifyAsync(at, CancellationToken.None);
        if (frame is not { Length: > 0 })
        {
            // A clip that was downloaded and gave no frame is not tried again for a while. One the provider could not
            // produce is asked about again, since "unavailable" also means a message not yet handed out to the helper.
            if (tried)
            {
                lock (gate)
                {
                    if (gaveUp.Count >= 512) gaveUp.Clear();
                    gaveUp[GaveUpKey(at, video)] = DateTimeOffset.UtcNow + GaveUpFor;
                }
                if (profile is not null) await KeepAsync(profile, NoFrameKey(video), [0]);
            }
            Tell(video, "none", System.Diagnostics.Stopwatch.GetElapsedTime(began), videoBytes, once: !tried);
            throw Unavailable();
        }
        if (profile is not null) await KeepAsync(profile, key, frame);
        Tell(video, "frame", System.Diagnostics.Stopwatch.GetElapsedTime(began), videoBytes, once: false);
        return new(frame, videoBytes);
    }

    private async Task KeepAsync(string profile, string key, byte[] kept)
    {
        try { await disk.WriteAsync(profile, key, kept, Kept, CancellationToken.None); }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* Only the next launch makes it again. */ }
    }

    // What a read says when the video is not there to be had, as against failing for a moment.
    private static bool Permanent(Exception failure) => failure is InvalidOperationException { Message: "media_unavailable" }
        or BackendException { Failure: BackendFailure.Unsupported };

    private static InvalidOperationException Unavailable() => new("media_unavailable");

    // Fixed words and numbers only: never an identifier, a name, a type or anything from the clip.
    private void Tell(MessageAttachment video, string source, TimeSpan took, long videoBytes, bool once)
        => Tell(video, source, (long)took.TotalMilliseconds, videoBytes / 1024, once);

    private void Tell(MessageAttachment video, string source, long milliseconds, long videoKilobytes, bool once)
    {
        var provider = MessageLink.Presentation.Services.ProviderMedia.DiagnosticFor(video.Id);
        lock (gate)
        {
            // A decision made now is remembered too, so the cache hits that follow it are not told again.
            if (told.Count >= 4096) told.Clear();
            if (!told.Add(video.Id + "\n" + source) && once) return;
        }
        write($"media video still provider={provider} source={source} ms={milliseconds} video_kb={videoKilobytes}");
    }
}
