using MessageLink.App.Services.Helpers;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;
using MessageLink.Storage;
using System.Runtime.CompilerServices;

namespace MessageLink.App.Services.GoogleMessages;

internal sealed partial class GoogleMediaBackend
{
    private readonly VideoQueue videoQueue;
    internal Task ForgetVideosAsync() => disk.Videos.ClearAsync(VideoAccount);

    internal void EnqueueVideo(HelperConnection reporter, GoogleMedia media, string offer, bool known)
    {
        if (backend.MediaLifetime.IsCancellationRequested || media.Size is <= 0 or > VideoDiskCache.AheadLimit) return;
        VideoSession session;
        try { session = Videos; }
        catch (OperationCanceledException) { return; }
        var attachment = backend.Slot.Ids.Map(new MessageAttachment(media.Name, "video", media.Mime, media.Size,
            false, false, false, "google-media:" + media.Id));
        videoQueue.Add(new(this, reporter, session, attachment, offer), known);
    }

    private sealed record Arrival(GoogleMediaBackend Owner, HelperConnection Reporter, VideoSession Session,
        MessageAttachment Attachment, string Offer);

    private sealed class VideoQueue
    {
        private static readonly ConditionalWeakTable<MediaDiskCache, VideoQueue> queues = [];
        public static VideoQueue Of(MediaDiskCache disk) => queues.GetValue(disk, static _ => new());

        private readonly List<Arrival> waiting = [];
        private readonly Queue<(Guid Session, string Id)> attempted = [];
        private bool running;
        private int photoWorkers;

        // Each account still has its own photo worker. A video may start only
        // after every worker has drained both its live and catch-up photos.
        public void PhotosStarted() { lock (waiting) photoWorkers++; }
        public void PhotosFinished() { lock (waiting) { photoWorkers--; Start(); } }

        public void Add(Arrival arrival, bool known)
        {
            lock (waiting)
            {
                bool Same(Arrival other) => other.Session == arrival.Session && other.Attachment.Id == arrival.Attachment.Id;
                if (attempted.Contains((arrival.Session.Id, arrival.Attachment.Id!))) return;
                waiting.RemoveAll(other => other.Session.Ended.IsCancellationRequested);
                var index = waiting.FindIndex(Same);
                if (index >= 0)
                {
                    if (waiting[index].Reporter == arrival.Reporter) waiting[index] = arrival;
                    return;
                }
                if (known) return;
                if (waiting.Count == LiveWarmCapacity) waiting.RemoveAt(0);
                waiting.Add(arrival);
                Start();
            }
        }

        private void Start()
        {
            if (photoWorkers != 0 || running || waiting.Count == 0) return;
            running = true;
            var next = waiting[0];
            attempted.Enqueue((next.Session.Id, next.Attachment.Id!));
            if (attempted.Count > WarmDedupLimit) attempted.Dequeue();
            waiting.RemoveAt(0);
            _ = Task.Run(async () =>
            {
                try { await next.Owner.WarmVideoAsync(next); }
                catch (Exception) { } // A play still has its own ordinary read.
                finally { lock (waiting) { running = false; Start(); } }
            });
        }
    }

    private async Task WarmVideoAsync(Arrival arrival)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(backend.MediaLifetime, arrival.Session.Ended);
        if (Rules.Deadline is { } deadline) stop.CancelAfter(deadline);
        var token = stop.Token;
        if (!await ReadyAsync(arrival.Reporter, token)) return;
        var at = await ProfileEpochs.ReadAsync(tokens, token);
        if (at.Profile is null) return;
        var size = arrival.Attachment.Size!.Value;
        var id = backend.Slot.Ids.Native(arrival.Attachment.Id!)[13..];
        var item = Item(arrival.Attachment, MediaUse.File, async (into, ct) =>
        {
            if (!backend.IsCurrentReady(arrival.Reporter) || !await at.StillAsync(ct) || !await disk.Videos.ReserveAheadAsync(size, ct))
                throw new OperationCanceledException();
            await HelperMediaTransfer.ReadAsync(Rules, async (_, parameters, t) =>
            {
                if (!backend.IsCurrentReady(arrival.Reporter)) throw new OperationCanceledException();
                var chunk = await arrival.Reporter.CallAsync("ui.videoAhead", parameters, t);
                if (!backend.IsCurrentReady(arrival.Reporter) || chunk.GetProperty("total").GetInt64() != size ||
                    chunk.GetProperty("videoProof").GetString() != arrival.Offer)
                    throw new IOException("Unconfirmed video original.");
                return chunk;
            }, offset => new { id, offset, size, offer = arrival.Offer }, into, ct);
            ct.ThrowIfCancellationRequested();
        }) with { Lifetime = token };
        if (item.Video != arrival.Session) return;
        void Changed(HelperConnection? previous)
        {
            if (previous != arrival.Reporter) return;
            try { stop.Cancel(); } catch (ObjectDisposedException) { }
        }
        backend.Helper.Changed += Changed;
        try
        {
            // Keep our place until the fetch itself ends, even when a person
            // joins it. The fetch observes the timeout and the session ending.
            await shared.ReadAsync(at, item, MediaAsk.Ahead(size), CancellationToken.None);
        }
        finally { backend.Helper.Changed -= Changed; }
    }
}
