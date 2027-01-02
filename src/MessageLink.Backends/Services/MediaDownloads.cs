using System.Diagnostics;
using System.Runtime.CompilerServices;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

namespace MessageLink.App.Services;

/// <summary>How many of one service's downloads run at once: each account has its own places, and link cards' pictures
/// theirs, so a page of cards never holds up a photo.</summary>
internal sealed record MediaLane(ServiceTag Service, string? Account, int Places, bool Cards = false);

// A location for a completed original. Only the helper can authorize writing it.
internal sealed record MediaOriginal(string Account, MediaPlan Plan, Func<bool>? Active = null);

/// <summary>Whether a download's bytes are kept on disk.</summary>
internal enum MediaKeep
{
    Always,
    /// <summary>Never read from disk either: a preview must not stand for the whole photo.</summary>
    Never,
    /// <summary>Read older copies without renewal. Only a separate client receipt can keep a new original.</summary>
    ReadOnly,
}

/// <summary>What an attachment is read for.</summary>
internal enum MediaUse
{
    /// <summary>Its picture as a conversation draws it: the smaller copy of a photo that has one, or a video's
    /// still.</summary>
    Inline,
    /// <summary>Its picture opened.</summary>
    Whole,
    /// <summary>A GIF that came as a clip (IncomingPhotos.IsClip), which a conversation plays by itself.</summary>
    Clip,
    /// <summary>The file itself, saved or played.</summary>
    File,
}

/// <summary>How a service keeps and shares an attachment for one <see cref="MediaUse"/>. Each service decides it in one
/// place (ConversationService.Plan), from the attachment alone.</summary>
/// <param name="Key">What it is kept on disk and shared under.</param>
/// <param name="Lane">Where its download queues.</param>
/// <param name="Ahead">Whether it may be downloaded before anyone asks for it.</param>
/// <param name="EndsWithReaders">Nothing of it goes on for nobody: its download and its save stop as the last reader
/// leaves, its readers wait for the save, and only those still waiting say how large it may be. A download that would not
/// be kept always stops with its last reader.</param>
/// <param name="Whole">For a preview, the key of the whole picture it stands for, which answers it too when it is
/// here.</param>
/// <param name="InMemory">Its account also holds it in memory, so its backend reads it (GoogleMediaBackend).</param>
internal sealed record MediaPlan(string Key, MediaLane Lane, MediaKeep Keep = MediaKeep.Always, bool Ahead = false, bool EndsWithReaders = false,
    string? Whole = null, bool InMemory = false);

/// <summary>Downloads an item's bytes into <paramref name="into"/>.</summary>
internal delegate Task MediaFetch(MediaSink into, CancellationToken cancellationToken);

/// <summary>One thing to read: how it is kept and shared, and how to download it.</summary>
/// <param name="Kind">What it is, for the log: a fixed word.</param>
/// <param name="Lifetime">Ends the download whoever waits for it: its backend has stopped.</param>
internal sealed record MediaItem(MediaPlan Plan, string Kind, MediaFetch Fetch, CancellationToken Lifetime = default, VideoSession? Video = null)
{
    /// <summary>The log's word for an attachment: <paramref name="picture"/>, its photo or its video's still; otherwise
    /// the file itself.</summary>
    public static string KindOf(MessageAttachment attachment, bool picture) => attachment.Type switch
    {
        "img" => attachment.Link is { Length: > 0 } ? "card" : "photo",
        "video" => picture ? "still" : attachment.IsGif ? "clip" : "video",
        "audio" => "audio",
        _ => "file",
    };
}

/// <summary>Who wants an item, which decides what happens when they leave.</summary>
/// <param name="Limit">The most bytes to download for them alone.</param>
internal readonly record struct MediaAsk(string Name, bool IsPerson, long Limit)
{
    /// <summary>Somebody is looking at it, or saving it: it may finish after they leave, where its plan allows.</summary>
    public static readonly MediaAsk Person = new("person", true, long.MaxValue);
    /// <summary>Prepared before anyone asks: it stops when its asker leaves.</summary>
    public static MediaAsk Ahead(long limit = long.MaxValue) => new("ahead", false, limit);
}

internal readonly record struct MediaAnswer(byte[] Bytes, bool Downloaded)
{
    public bool Verified { get; init; }
    /// <summary>Its service says it expires: for who asked to see it, and for nothing that keeps it.</summary>
    public bool Expires { get; init; }
}

/// <summary>
/// The owner of shared downloads, across devices, the router and the warmers. Everyone who wants an item while it is
/// being read waits for the same read: one disk lookup, one download and one save. Nobody's leaving touches the others,
/// and a failure is everyone's and is not kept, so the next read asks again.
/// </summary>
/// <remarks>
/// <para>A download belongs to nobody who waits for it, so one a person began goes on after the last of them leaves
/// and is there when they come back. What nobody waits for is bounded: <see cref="LeftFor"/> in time,
/// <see cref="LeftBytes"/> in memory over all of them, and it gives up its place at once to a download somebody does
/// want. Leaving never adds a request: what had not begun is not downloaded, and one whose service needs to be asked
/// something more ends there (<see cref="MediaSink.EndIfLeft"/>).</para>
/// <para>Bytes are answered before they are saved, unless nothing of them goes on for nobody
/// (<see cref="MediaPlan.EndsWithReaders"/>). A read arriving during the save is answered from them.</para>
/// <para>Everything is kept apart by <see cref="ProfileEpoch"/>: after a switch of account nobody is given, and nothing
/// is kept from, a download the last one began.</para>
/// <para>Instagram's end with their last reader for that reason: each is a request of the real account.</para>
/// </remarks>
internal sealed class MediaDownloads
{
    private static readonly ConditionalWeakTable<MediaDiskCache, MediaDownloads> byDisk = [];
    private static readonly TimeSpan Kept = TimeSpan.FromDays(30);

    /// <summary>The downloads of everyone who keeps media in this cache.</summary>
    public static MediaDownloads Of(MediaDiskCache disk) => byDisk.GetValue(disk, held => new(held));

    public static string VideoAccount(string service, string? key) => service + ":" + key;

    // A damaged cache must not block deleting the provider's sign-in. ClearAsync
    // keeps the retired session fenced if deletion fails.
    public static async Task ForgetVideosAsync(MediaDiskCache? cache, string account)
    {
        if (cache is null) return;
        try { await cache.Videos.ClearAsync(account); }
        catch (Exception failure) { AppLog.Write($"video clear=failed reason={failure.GetType().Name}"); }
    }

    /// <summary>How long a download goes on once nobody waits for it.</summary>
    internal TimeSpan LeftFor { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>The most all the downloads nobody waits for may hold together: one of the largest a service
    /// sends.</summary>
    internal long LeftBytes { get; set; } = 100L * 1024 * 1024;
    internal Action<string> Log { get; set; } = AppLog.Write;
    /// <summary>Items being read or saved: none once everything asked for has ended and been logged.</summary>
    internal int InProgress => Volatile.Read(ref inProgress);
    internal int Readers { get { lock (sync) return flights.Values.Sum(flight => flight.Readers.Count); } }
    internal int WaitingForAPlace { get { lock (sync) return lanes.Values.Sum(lane => lane.Waiting); } }

    private readonly MediaDiskCache disk;
    private readonly object sync = new();
    private readonly Dictionary<(ProfileEpoch, string, VideoSession?), Flight> flights = [];
    private readonly Dictionary<MediaLane, Lane> lanes = [];
    private int inProgress;

    private MediaDownloads(MediaDiskCache disk) => this.disk = disk;

    private sealed class Lane(int places)
    {
        public readonly SemaphoreSlim Places = new(places);
        public int Waiting;
    }

    // One item on its way. Every field below is read and written under sync.
    internal sealed class Flight(ProfileEpoch at, MediaItem item, MediaAsk asked)
    {
        public readonly ProfileEpoch At = at;
        public readonly MediaItem Item = item;
        public readonly MediaAsk Asked = asked;
        public readonly TaskCompletionSource<MediaAnswer> Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly CancellationTokenSource Life = CancellationTokenSource.CreateLinkedTokenSource(item.Lifetime, item.Video?.Ended ?? default);
        public string? VideoProof;
        public readonly List<MediaAsk> Readers = [];
        // Everyone who ever asked, for the log.
        public int Asks;
        // A person asked at some point, so it may finish without them.
        public bool Wanted;
        // It holds a place in its lane: it has asked its service, or is about to.
        public bool Begun;
        // Its service is being asked for something more than the file, so it may not go on without a reader.
        public bool AskingMore;
        // Its bytes or its failure have been given. What is left is the save.
        public bool Answered;
        public bool Stopped;
        // Its service said the picture expires (ForgetAsync), so it may not be kept.
        public bool Forgotten;
        public long Bytes;
        public Timer? Left;
        public long LeftAt;
        public Task? Stopping;
        public bool IsLeft => Left is not null;
    }

    /// <summary>The item's bytes, from disk when it is kept there and from its service otherwise, with whether they
    /// were downloaded. Cancelling leaves; it fails nobody else.</summary>
    public async Task<MediaAnswer> ReadAsync(ProfileEpoch at, MediaItem item, MediaAsk ask, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var flight = Join(at, item, ask);
            try
            {
                var answer = await flight.Answer.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                item.Video?.Ended.ThrowIfCancellationRequested();
                if (!await at.StillAsync(cancellationToken).ConfigureAwait(false)) throw new OperationCanceledException("Media account changed.");
                return answer;
            }
            // A person who joined what was being prepared ahead is owed a read of their own when it fails: one
            // prepared ahead gives up where theirs would not (it never reconnects, nor learns an old photo again). A
            // service whose downloads end with their readers is asked the same way for both, so its refusal is the person's
            // answer: only their asking again asks it again.
            catch (Exception) when (ask.IsPerson && !flight.Asked.IsPerson && !item.Plan.EndsWithReaders &&
                !cancellationToken.IsCancellationRequested && !flight.Answer.Task.IsCompletedSuccessfully) { }
            finally { Leave(flight, ask); }
        }
    }

    private Flight Join(ProfileEpoch at, MediaItem item, MediaAsk ask)
    {
        Flight? flight;
        lock (sync)
        {
            var begins = !flights.TryGetValue((at, item.Plan.Key, item.Video), out flight);
            if (begins) flights[(at, item.Plan.Key, item.Video)] = flight = new(at, item, ask);
            flight!.Readers.Add(ask);
            flight.Asks++;
            flight.Wanted |= ask.IsPerson;
            flight.Left?.Dispose();
            flight.Left = null;
            if (!begins) return flight;
            Interlocked.Increment(ref inProgress);
        }
        // Off the caller's thread and context: the download is not theirs.
        _ = Task.Run(() => RunAsync(flight));
        return flight;
    }

    private void Leave(Flight flight, MediaAsk ask)
    {
        lock (sync)
        {
            flight.Readers.Remove(ask);
            if (flight.Readers.Count > 0 || flight.Answered || flight.Stopped) return;
            var plan = flight.Item.Plan;
            if (plan.EndsWithReaders || plan.Keep != MediaKeep.Always || !flight.Wanted || !flight.Begun || flight.AskingMore || flight.At.Profile is null || lanes[plan.Lane].Waiting > 0)
            {
                Stop(flight);
                return;
            }
            flight.LeftAt = Stopwatch.GetTimestamp();
            flight.Left = new Timer(timer => { lock (sync) if (ReferenceEquals(flight.Left, timer)) Stop(flight); });
            flight.Left.Change(LeftFor, Timeout.InfiniteTimeSpan);
            BoundLeft();
        }
    }

    // Under sync, and only for one nobody waits for.
    private void Stop(Flight flight)
    {
        if (flight.Answered || flight.Stopped) return;
        flight.Stopped = true;
        flight.Left?.Dispose();
        flight.Left = null;
        Remove(flight);
        // Its callbacks run elsewhere, never under this lock.
        flight.Stopping = flight.Life.CancelAsync();
    }

    private void Remove(Flight flight)
    {
        var named = (flight.At, flight.Item.Plan.Key, flight.Item.Video);
        if (flights.TryGetValue(named, out var held) && ReferenceEquals(held, flight)) flights.Remove(named);
    }

    // Under sync. The longest left goes first: the likeliest not to be come back to.
    private void BoundLeft()
    {
        while (true)
        {
            var left = flights.Values.Where(flight => flight.IsLeft).ToArray();
            if (left.Sum(flight => flight.Bytes) <= LeftBytes) return;
            Stop(left.MinBy(flight => flight.LeftAt)!);
        }
    }

    // What the download has received, before it is held: refused past what the people still waiting allow.
    internal void Received(Flight flight, int count)
    {
        lock (sync)
        {
            if (flight.Stopped) throw new OperationCanceledException("Nobody waits for this any more.");
            if ((!flight.Wanted || flight.Item.Plan.EndsWithReaders) && flight.Bytes + count > flight.Readers.Max(reader => reader.Limit))
                throw new IOException("The file is larger than may be prepared ahead.");
            flight.Bytes += count;
            flight.AskingMore = false;
            if (!flight.IsLeft) return;
            BoundLeft();
            if (flight.Stopped) throw new OperationCanceledException("Nobody waits for this any more.");
        }
    }

    /// <summary>Whether nobody has asked to see it: it is only being prepared.</summary>
    internal bool IsAhead(Flight flight) { lock (sync) return !flight.Wanted; }

    /// <summary>Pictures still on their way that may not be kept: given to whoever waits for them and not saved. Copies
    /// already in the cache stay.</summary>
    public void Refuse(IReadOnlyCollection<string> keys)
    {
        lock (sync)
            foreach (var flight in flights.Values)
                if (flight.Item.Video is null && keys.Contains(flight.Item.Plan.Key)) flight.Forgotten = true;
    }

    /// <summary>
    /// Takes pictures that may no longer be kept out of the cache. One still on its way is given to whoever waits for it
    /// and not saved: marked before the first await here, and looked at again once a save has ended (SaveAsync).
    /// How many went, or null when whose cache it is isn't known, so none could.
    /// </summary>
    public async Task<int?> ForgetAsync(IAccessTokenStore tokens, IReadOnlyCollection<string> keys)
    {
        Refuse(keys);
        return await NotificationIdentity.ProfileAsync(tokens).ConfigureAwait(false) is { } profile
            ? await disk.DeleteAsync(profile, keys).ConfigureAwait(false) : null;
    }

    internal void EndIfLeft(Flight flight)
    {
        lock (sync)
        {
            if (flight.Readers.Count > 0) { flight.AskingMore = true; return; }
            Stop(flight);
        }
        throw new OperationCanceledException("Nobody waits for this any more.");
    }

    private async Task RunAsync(Flight flight)
    {
        var (began, queued, ready, downloaded, saved) = (Stopwatch.GetTimestamp(), 0L, 0L, 0L, 0L);
        var (source, outcome, kept) = ("disk", "ok", false);
        long size = 0;
        try
        {
            if (flight.At.Profile is { } profile && flight.Item.Plan.Keep != MediaKeep.Never &&
                await ReadDiskAsync(profile, flight).ConfigureAwait(false) is { Length: > 0 } held)
            {
                queued = ready = downloaded = saved = Stopwatch.GetTimestamp();
                size = held.Length;
                Give(flight, new(held, false));
                return;
            }
            source = "download";
            var lane = await EnterAsync(flight).ConfigureAwait(false);
            try
            {
                queued = Stopwatch.GetTimestamp();
                byte[] bytes;
                bool expires;
                using (var sink = new MediaSink(this, flight, Stopwatch.GetElapsedTime(began, queued)))
                {
                    await flight.Item.Fetch(sink, flight.Life.Token).ConfigureAwait(false);
                    flight.VideoProof = sink.VideoProof;
                    expires = sink.Expires;
                    bytes = sink.ToArray();
                    downloaded = Stopwatch.GetTimestamp();
                    ready = sink.FirstAt ?? downloaded;
                }
                size = bytes.Length;
                // The place is held through the save, so what waits to be written is bounded too.
                var savedFirst = flight.Item.Plan.EndsWithReaders;
                if (savedFirst) kept = await SaveAsync(flight, bytes).ConfigureAwait(false);
                if (!Give(flight, new(bytes, true) { Verified = flight.VideoProof is { Length: > 0 }, Expires = expires || IsForgotten(flight) })) outcome = "stopped";
                else if (!savedFirst) kept = await SaveAsync(flight, bytes).ConfigureAwait(false);
                saved = Stopwatch.GetTimestamp();
            }
            finally { lane.Places.Release(); }
        }
        catch (Exception failure)
        {
            lock (sync)
            {
                outcome = flight.Stopped ? "stopped" : "failed";
                flight.Answered = true;
                Remove(flight);
            }
            flight.Answer.TrySetException(failure);
            // Everyone may have left.
            _ = flight.Answer.Task.Exception;
        }
        finally
        {
            Task? stopping;
            int asks;
            lock (sync) { Remove(flight); flight.Left?.Dispose(); flight.Left = null; stopping = flight.Stopping; asks = flight.Asks; flight.Answered = true; }
            if (stopping is not null) await stopping.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            flight.Life.Dispose();
            static int Ms(long from, long to) => from == 0 || to == 0 ? 0 : (int)Stopwatch.GetElapsedTime(from, to).TotalMilliseconds;
            Line(flight.Item, flight.Asked, source, outcome, size == 0 ? flight.Bytes : size,
                $"readers={asks} kept={(kept ? "yes" : "no")} queue_ms={Ms(began, queued)} ready_ms={Ms(queued, ready)} copy_ms={Ms(ready, downloaded)} save_ms={Ms(downloaded, saved)} total_ms={Ms(began, Stopwatch.GetTimestamp())}");
            Interlocked.Decrement(ref inProgress);
        }
    }

    // A place in its lane. While it waits, a download nobody wants any more gives up its own.
    private async Task<Lane> EnterAsync(Flight flight)
    {
        Lane? lane;
        var named = flight.Item.Plan.Lane;
        lock (sync)
        {
            if (!lanes.TryGetValue(named, out lane)) lanes[named] = lane = new(named.Places);
            if (lane.Places.Wait(0)) { flight.Begun = true; return lane; }
            lane.Waiting++;
            if (flights.Values.Where(other => other.IsLeft && other.Item.Plan.Lane == named).MinBy(other => other.LeftAt) is { } longest) Stop(longest);
        }
        try
        {
            await lane.Places.WaitAsync(flight.Life.Token).ConfigureAwait(false);
            lock (sync) flight.Begun = true;
            return lane;
        }
        finally { lock (sync) lane.Waiting--; }
    }

    // False when it was stopped first: nobody waits, and nothing is kept.
    private bool Give(Flight flight, MediaAnswer answer)
    {
        lock (sync)
        {
            if (flight.Stopped) return false;
            flight.Answered = true;
            flight.Left?.Dispose();
            flight.Left = null;
        }
        return flight.Answer.TrySetResult(answer);
    }

    private async Task<byte[]?> ReadDiskAsync(string profile, Flight flight)
    {
        var item = flight.Item;
        var token = flight.Life.Token;
        if (item.Video is { } video &&
            await disk.Videos.ReadAsync(video.Account, profile, item.Plan.Key, 0, int.MaxValue, token) is { } part)
            return part.Bytes;
        // Leave earlier videos where they are, with their original expiry. Never promote an unverified copy.
        return await disk.ReadAsync(profile, item.Plan.Key, token, renewFor: item.Video is null && item.Plan.Keep == MediaKeep.Always ? Kept : null);
    }

    private async Task<bool> SaveAsync(Flight flight, byte[] bytes)
    {
        var plan = flight.Item.Plan;
        if (flight.At.Profile is not { } profile || plan.Keep != MediaKeep.Always) return false;
        try
        {
            if (!await flight.At.StillAsync().ConfigureAwait(false)) return false;
            if (flight.Item.Video is { } video)
                return flight.VideoProof is { Length: > 0 } && await disk.Videos.WriteAsync(video.Account, profile, plan.Key, bytes, flight.Life.Token);
            // A video described to the server as another kind of file, or a picture that expires.
            if (flight.VideoProof is not null || IsForgotten(flight)) return false;
            await disk.WriteAsync(profile, plan.Key, bytes, Kept, plan.EndsWithReaders ? flight.Life.Token : default).ConfigureAwait(false);
            if (!IsForgotten(flight)) return true;
            await disk.DeleteAsync(profile, [plan.Key]).ConfigureAwait(false);
            return false;
        }
        // It has been drawn. Only the next launch misses it.
        catch (Exception) { return false; }
    }

    private bool IsForgotten(Flight flight) { lock (sync) return flight.Forgotten; }

    /// <summary>The line for an item its backend answered from memory.</summary>
    public void NoteMemory(MediaItem item, MediaAsk ask, long bytes) => Line(item, ask, "memory", "ok", bytes, "");

    // One line for each item, in fixed words, sizes and times: nothing that names it, its conversation or its account.
    private void Line(MediaItem item, MediaAsk ask, string source, string outcome, long bytes, string rest) =>
        Log($"media item service={item.Plan.Lane.Service.Prefix.TrimEnd(':')} kind={item.Kind} asked={ask.Name} source={source} outcome={outcome} kb={(bytes + 1023) / 1024} {rest}".TrimEnd());
}

/// <summary>Where a download is written. It counts what arrives and refuses what nobody waiting allows.</summary>
internal sealed class MediaSink(MediaDownloads owner, MediaDownloads.Flight flight, TimeSpan queued) : MemoryStream
{
    private bool started;
    internal string? VideoProof { get; private set; }
    /// <summary>Its service said, with any part of it, that it expires.</summary>
    internal bool Expires { get; set; }

    // A missing, changed or negative answer anywhere in a transfer denies retention.
    // A video requested as a photo or animation must also stay out of picture storage.
    internal void NoteVideoProof(string? proof)
    {
        VideoProof = started && proof != VideoProof ? "" : proof;
        started = true;
    }

    /// <summary>How long the download waited for its place.</summary>
    public TimeSpan Queued { get; } = queued;
    internal long? FirstAt { get; private set; }

    /// <summary>Called before asking the service for anything more than the file itself, such as a new address for it:
    /// a download nobody waits for ends here instead, and one left before the file then arrives ends too.</summary>
    public void EndIfLeft() => owner.EndIfLeft(flight);

    /// <summary>Whether it is only being prepared, which a service may refuse for something that is not kept.</summary>
    public bool Ahead => owner.IsAhead(flight);

    private void Take(int count)
    {
        FirstAt ??= Stopwatch.GetTimestamp();
        owner.Received(flight, count);
    }
    // The base's other writes all come through these two.
    public override void Write(byte[] buffer, int offset, int count) { Take(count); base.Write(buffer, offset, count); }
    public override void WriteByte(byte value) { Take(1); base.WriteByte(value); }
}
