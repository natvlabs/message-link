using MessageLink.App.Services.Helpers;
using MessageLink.Core.Messaging;

namespace MessageLink.App.Services.GoogleMessages;

// Downloads full-size photos before anyone opens their conversation: the ones that arrive, the ones this account sent
// from any of its devices, and the ones a catch-up brings after a reconnect. One at a time, so foreground downloads keep
// their places, and only from the helper that reported the photo: never reconnecting, never through a replacement
// helper, never learning an old photo again. What has just arrived goes before what was caught up, newest first, and a
// catch-up may download only so much, however long the account was away.
internal sealed partial class GoogleMediaBackend
{
    private const int LiveWarmCapacity = 32, WarmDedupLimit = 256;
    /// <summary>The most photos a catch-up downloads in each <see cref="CaughtUpWindow"/>, and the most that wait. The
    /// rest are downloaded when their conversation draws them.</summary>
    internal const int CaughtUpWarms = 24;
    internal static readonly TimeSpan CaughtUpWindow = TimeSpan.FromMinutes(15);
    // How often a photo a connecting helper reported looks whether the connect is over.
    private static readonly TimeSpan ConnectPoll = TimeSpan.FromMilliseconds(250);

    private sealed record Warm(HelperConnection Reporter, MessageAttachment Attachment, DateTimeOffset At, bool Live);
    private readonly object warmGate = new();
    private readonly Queue<Warm> liveWarms = [];
    private readonly List<Warm> caughtUpWarms = [];
    private readonly HashSet<string> warmSeen = new(StringComparer.Ordinal);
    private readonly Queue<string> warmOrder = [];
    private readonly Queue<DateTimeOffset> caughtUpDownloads = [];
    private bool warming;

    internal TimeSpan WarmTimeout { get; set; } = TimeSpan.FromSeconds(15);
    /// <summary>Whether any photo offered is still to be downloaded or passed over.</summary>
    internal bool IsWarming { get { lock (warmGate) return warming; } }
    internal TimeProvider WarmClock { get; set; } = TimeProvider.System;

    internal void EnqueueWarm(HelperConnection reporter, MessageAttachment attachment, DateTimeOffset at, bool live)
    {
        if (backend.MediaLifetime.IsCancellationRequested || !CanSave(attachment)) return;
        lock (warmGate)
        {
            if (!warmSeen.Add(attachment.Id!)) return;
            warmOrder.Enqueue(attachment.Id!);
            while (warmOrder.Count > WarmDedupLimit) warmSeen.Remove(warmOrder.Dequeue());
            var warm = new Warm(reporter, attachment, at, live);
            if (live) liveWarms.Enqueue(warm); else caughtUpWarms.Add(warm);
            if (liveWarms.Count > LiveWarmCapacity) Forget(liveWarms.Dequeue());
            if (caughtUpWarms.Count > CaughtUpWarms) Forget(TakeCaughtUp(newest: false));
            if (warming) return;
            warming = true;
            videoQueue.PhotosStarted();
        }
        _ = Task.Run(async () =>
        {
            try { await RunWarmsAsync(backend.MediaLifetime); }
            finally { videoQueue.PhotosFinished(); }
        });
    }

    private Warm? NextWarm()
    {
        lock (warmGate)
        {
            if (liveWarms.TryDequeue(out var arrived)) return arrived;
            if (caughtUpWarms.Count > 0) return TakeCaughtUp(newest: true);
            warming = false;
            return null;
        }
    }

    private Warm TakeCaughtUp(bool newest)
    {
        var warm = newest ? caughtUpWarms.MaxBy(static waiting => waiting.At)! : caughtUpWarms.MinBy(static waiting => waiting.At)!;
        caughtUpWarms.Remove(warm);
        return warm;
    }

    // One that was dropped with nothing asked may be offered again.
    private void Forget(Warm warm) { lock (warmGate) warmSeen.Remove(warm.Attachment.Id!); }

    private async Task RunWarmsAsync(CancellationToken stop)
    {
        while (NextWarm() is { } warm)
        {
            try
            {
                if (!await ReadyAsync(warm.Reporter, stop)) { Forget(warm); continue; }
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stop);
                attempt.CancelAfter(WarmTimeout);
                if (!await WarmAsync(warm, attempt.Token)) Forget(warm);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception) { } // Best effort: whoever opens the conversation reads it as always.
        }
    }

    // A helper reports what it caught up while it is still connecting, so its photos wait for that connect; one that
    // is down or replaced takes its photos with it.
    private async Task<bool> ReadyAsync(HelperConnection reporter, CancellationToken stop)
    {
        while (backend.Helper.IsCurrent(reporter))
        {
            // Asked first: a connect makes its helper ready before it ends.
            var connecting = backend.Helper.Entered;
            if (backend.IsCurrentReady(reporter)) return true;
            if (!connecting) return false;
            await Task.Delay(ConnectPoll, stop);
        }
        return false;
    }

    // False when it was left alone with nothing asked.
    private async Task<bool> WarmAsync(Warm warm, CancellationToken cancellationToken)
    {
        var at = await MessageLink.Presentation.Services.ProfileEpochs.ReadAsync(tokens, cancellationToken);
        if (at.Profile is not { } profile) return false;
        var native = warm.Attachment with { Id = backend.Slot.Ids.Native(warm.Attachment.Id!), SourceUrl = backend.Slot.Ids.NativeMediaValue(warm.Attachment.SourceUrl) };
        var item = Item(warm.Attachment, MediaUse.Inline, (into, token) => DownloadAsync(native, into,
            (parameters, t) => backend.WarmMediaCallAsync(warm.Reporter, parameters, t), static _ => Task.FromResult(false), token));
        if (RecallImage(profile + "\n" + item.Plan.Key) is not null || await disk.HoldsAsync(profile, item.Plan.Key, cancellationToken)) return true;
        if (!warm.Live && !TakeCaughtUpDownload()) return false;
        var (bytes, downloaded) = await shared.ReadAsync(at, item, MediaAsk.Ahead(), cancellationToken);
        if (downloaded) RememberImage(profile + "\n" + item.Plan.Key, bytes);
        return true;
    }

    private bool TakeCaughtUpDownload()
    {
        lock (warmGate)
        {
            var now = WarmClock.GetUtcNow();
            while (caughtUpDownloads.TryPeek(out var first) && now - first >= CaughtUpWindow) caughtUpDownloads.Dequeue();
            if (caughtUpDownloads.Count >= CaughtUpWarms) return false;
            caughtUpDownloads.Enqueue(now);
            return true;
        }
    }
}
