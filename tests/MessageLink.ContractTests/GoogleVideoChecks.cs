using MessageLink.App.Services;
using MessageLink.Core.Services;
using MessageLink.Protocol;
using MessageLink.Storage;

internal static class GoogleVideoChecks
{
    public static async Task RunAsync()
    {
        await ArrivalAsync();
        await PriorityAsync();
        await OverlapAsync();
        await ClearQueueAsync();
        await BudgetAsync();
        await DuringSaveAsync();
        await RenewalAsync();
        await RangeAsync();
        await BrokenAsync();
        await LastChunkAsync();
        await LegacyAndClearAsync();
        await RemoveAsync();
        await LostAsync();
        await EvictionAsync();
        await StillAsync();
        await ExpiryAsync();
        await BoundPartsAsync();
        await using var rig = await MediaDownloadRig.StartAsync("google");
        var video = rig.Video("movie");
        await rig.CopyAsync(video);
        await rig.IdleAsync();
        Check(!await rig.HeldAsync(video), "video used photo space");
        Check((await rig.CopyAsync(video)).SequenceEqual(MediaDownloadRig.File) && rig.Helper.Downloads("movie") == 1, "replay downloaded again");
        await rig.IdleAsync();
        foreach (var name in new[] { "unknown", "restricted", "movie-changing", "movie-missing" })
        {
            var other = rig.Video(name);
            await rig.CopyAsync(other);
            await rig.IdleAsync();
            await rig.CopyAsync(other);
            Check(!await rig.HeldAsync(other) && rig.Helper.Downloads(name) == 2, "kept an unconfirmed video");
        }
        Console.WriteLine("PASS Only confirmed Google videos replay from a separate cache");
    }

    private static async Task ArrivalAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("google");
        rig.ArriveVideo("movie-old", offer: null, live: false);
        rig.ArriveVideo("movie-old");
        rig.ArriveVideo("movie-old"); // A second reaction to the replay is still an update.
        rig.ArriveVideo("movie-replay", live: false);
        rig.ArriveVideo("movie-no-proof", offer: null);
        rig.ArriveVideo("movie-empty", 0);
        rig.ArriveVideo("movie-large", 25 * 1024 * 1024 + 1);
        rig.ArriveVideo("movie-missing");
        rig.ArriveVideo("movie-changing");
        rig.ArriveVideo("movie-short", 13);
        rig.ArriveVideo("movie-long", 11);
        rig.ArriveVideo("movie");
        rig.ArriveVideo("movie");
        var video = rig.Video("movie");
        Task<MediaRange?> Get(string id) => rig.Disk.Videos.ReadAsync("google:", MediaDownloadRig.Profile, rig.Video(id).Id!, 0, 12, default);
        await Until(async () => await Get("movie") is not null, "the original before anyone plays it");
        foreach (var id in new[] { "movie-old", "movie-replay", "movie-no-proof", "movie-empty", "movie-large" })
            Check(rig.Helper.Reads(id) == 0, "asked for an ineligible video");
        foreach (var id in new[] { "movie-missing", "movie-changing", "movie-short", "movie-long" })
            Check(rig.Helper.Downloads(id) == 1 && await Get(id) is null, "kept a mismatched download");
        Check(!await rig.HeldAsync(video) && (await rig.CopyAsync(video)).SequenceEqual(MediaDownloadRig.File)
            && rig.Helper.Downloads("movie") == 1 && rig.GoogleMedia.HeldImages.Count == 0, "video used photo storage or downloaded again");
        Console.WriteLine("PASS Only verified new Google videos of the declared size reach video storage before play");
    }

    private static async Task PriorityAsync()
    {
        await using var first = await MediaDownloadRig.StartAsync("google");
        await using var second = await MediaDownloadRig.StartAsync("google", shared: first.Disk);
        var photo = first.Helper.HoldAt("photo", 0);
        var nextPhoto = first.Helper.HoldAt("next", 0);
        var video = second.Helper.HoldAt("movie-second", 0);
        first.Arrive("photo");
        await Within(photo.Reached);
        first.Arrive("next");
        second.ArriveVideo("movie-second", offer: "superseded");
        second.ArriveVideo("movie-second");
        second.Arrive("marker");
        await Until(() => second.GoogleMedia.HeldImages.Count == 1);
        photo.Release();
        await Within(nextPhoto.Reached);
        try { Check(second.Helper.Reads("movie-second") == 0, "a video overtook a waiting photo"); }
        finally { nextPhoto.Release(); }
        await Within(video.Reached);
        first.ArriveVideo("movie-first");
        first.Arrive("after");
        await Until(() => first.GoogleMedia.HeldImages.Count == 3);
        try { Check(first.Helper.Reads("movie-first") == 0, "two accounts downloaded videos together"); }
        finally { video.Release(); }
        await Until(() => first.Helper.Reads("movie-first") == 3);
        await first.IdleAsync();
        var qualified = second.Google.Slot.Ids.Map(second.Video("movie-second"));
        Check(await first.Disk.Videos.ReadAsync("google:" + second.Google.Slot.Key, MediaDownloadRig.Profile, qualified.Id!, 0, 12, default) is not null,
            "added account did not keep its own qualified original");
        Console.WriteLine("PASS Google accounts share one automatic video download and waiting photos take priority");
    }

    private static async Task OverlapAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("google");
        var automatic = rig.Helper.HoldAt("movie-auto", 0);
        rig.ArriveVideo("movie-auto");
        await Within(automatic.Reached);
        var play = rig.CopyAsync(rig.Video("movie-auto"));
        automatic.Release();
        Check((await play).SequenceEqual(MediaDownloadRig.File) && rig.Helper.Downloads("movie-auto") == 1, "overlapping play fetched twice");
        var failed = rig.Helper.HoldAt("movie-failed", 0);
        rig.ArriveVideo("movie-failed");
        await Within(failed.Reached);
        play = rig.CopyAsync(rig.Video("movie-failed"));
        failed.Fail("media_unavailable");
        Check((await play).SequenceEqual(MediaDownloadRig.File) && rig.Helper.Downloads("movie-failed") == 2, "play lost its ordinary read");
        rig.ArriveVideo("movie-gone");
        rig.ArriveVideo("movie-marker");
        await Until(() => rig.Helper.Reads("movie-marker") == 3);
        rig.ArriveVideo("movie-gone");
        rig.ArriveVideo("movie-last");
        await Until(() => rig.Helper.Reads("movie-last") == 3);
        Check(rig.Helper.Downloads("movie-gone") == 1, "duplicate retried a failed video");
        Console.WriteLine("PASS Play shares a video download, recovers from failure and duplicate events do not retry");
    }

    private static async Task ClearQueueAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("google");
        var blocked = rig.Helper.HoldAt("movie-active", 0);
        rig.ArriveVideo("movie-active");
        await Within(blocked.Reached);
        rig.ArriveVideo("movie-queued");
        rig.Arrive("marker");
        await Until(() => rig.GoogleMedia.HeldImages.Count == 1);
        try { await rig.Google.ResetLocalAsync(MediaDownloadRig.Profile); }
        finally { blocked.Release(); }
        rig.ArriveVideo("movie-new");
        await Until(() => rig.Helper.Reads("movie-new") == 3);
        await rig.IdleAsync();
        Check(rig.Helper.Reads("movie-queued") == 0 &&
            await rig.Disk.Videos.ReadAsync("google:", MediaDownloadRig.Profile, rig.Video("movie-active").Id!, 0, 1, default) is null,
            "old work repopulated reset storage");
        Console.WriteLine("PASS Reset retires both queued and active Google video arrivals");
    }

    private static async Task BudgetAsync()
    {
        using var scratch = new ScratchFolder();
        var clock = new ManualClock(new DateTimeOffset(2026, 1, 1, 23, 59, 59, TimeSpan.Zero));
        const int mb = 1024 * 1024;
        long? free = 1024L * mb;
        VideoDiskCache Open() => new(scratch.PathOf("videos.db"), new CopyingProtector(), time: clock, available: _ => free);
        var cache = Open();
        Task<bool> Take(int bytes) => cache.ReserveAheadAsync(bytes, default);
        Check(!await Take(1), "no headroom for a video");
        free = null;
        Check(!await Take(1), "unverified disk");
        free = 2048L * mb;
        Check(!await Take(0) && !await Take(25 * mb + 1), "invalid size");
        for (var i = 0; i < 19; i++) Check(await Take(25 * mb), "rejected a permitted video");
        await cache.ClearAsync();
        cache = Open();
        Check(await Take(25 * mb) && !await Open().ReserveAheadAsync(1, default) && !await Take(1), "daily allowance restarted or exceeded");
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(await Take(1), "no allowance after UTC midnight");
        Console.WriteLine("PASS Automatic videos leave 1 GB free and share 500 MB per UTC day through clears and restarts");
    }

    private static async Task DuringSaveAsync()
    {
        using var scratch = new ScratchFolder();
        var protector = new SavingProtector();
        var cache = new VideoDiskCache(scratch.PathOf("videos.db"), protector, 2600);
        Task<bool> Put(string id) => cache.WriteAsync("a", "p", id, new byte[1000], default);
        Task<MediaRange?> Get(string id) => cache.ReadAsync("a", "p", id, 0, 1, default);
        Check(await Put("first") && await Put("second"), "old videos");
        protector.Hold();
        var saving = Put("third");
        await protector.Reached.WaitAsync(TimeSpan.FromSeconds(2));
        var read = Task.Run(() => Get("first"));
        try { Check(await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(1))) == read, "hit waited behind a save"); }
        finally { protector.Release(); await saving; await read; }
        Check(await read is not null && await Get("first") is not null && await Get("second") is null, "lost the read during eviction");
        Console.WriteLine("PASS A cached range plays during another save and counts as recent for eviction");
    }

    private static async Task RenewalAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("google");
        var movie = rig.Video("movie");
        await rig.CopyAsync(movie);
        await rig.IdleAsync();
        rig.Connection("signed_out");
        await Until(() => rig.Google.SignInExpired, "credential expiry");
        Check((await rig.CopyAsync(movie)).SequenceEqual(MediaDownloadRig.File) && rig.Helper.Downloads("movie") == 1, "renewable expiry lost video");
        Console.WriteLine("PASS A renewable Google sign-in expiry preserves video playback");
    }

    private static async Task BrokenAsync()
    {
        await using var rig = new GoogleAccountRig();
        var path = Path.Combine(rig.Root, "media.db");
        var disk = new MediaDiskCache(path, new AesProtector());
        _ = new MessageLink.App.Services.GoogleMessages.GoogleMediaBackend(rig.Google, rig.Google.Files, disk);
        await disk.WriteAsync("p", "photo", [1], TimeSpan.FromDays(1));
        await File.WriteAllBytesAsync(path + ".videos.db", new byte[256]);
        await rig.Google.RemoveAsync();
        try { await disk.ClearAsync(); } catch (Microsoft.Data.Sqlite.SqliteException) { }
        Check(!await disk.HoldsAsync("p", "photo"), "broken video cache blocked photo cleanup");
        Console.WriteLine("PASS Broken video storage cannot block removal or clearing the picture cache");
    }

    private static async Task LastChunkAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("google");
        var clock = new ManualClock();
        using var cache = new MediaReadCache(clock);
        var services = new ProtocolServices(Media: rig.Media, Attachments: rig.Media);
        using var first = new ProtocolMediaChecks.RawHost(services, cache: cache);
        await first.HelloAsync();
        var ask = new MediaReadParams(rig.Video("movie"), 0, 4, Save: true);
        Check((await first.AskAsync(ProtocolMethods.MediaRead, ask)).Error is null && cache.HeldBytes > 0, "initial download");
        await rig.IdleAsync();
        using var second = new ProtocolMediaChecks.RawHost(services);
        await second.HelloAsync();
        Check((await second.AskAsync(ProtocolMethods.MediaRead, ask)).Error is null && rig.Helper.Downloads("movie") == 1, "second device downloaded");
        Check((await first.AskAsync(ProtocolMethods.MediaRead, ask with { Offset = 8 })).Error is null, "last cached chunk");
        clock.Advance(TimeSpan.FromSeconds(3));
        Check(cache.HeldBytes == 0, "a cached last chunk left the entire first download in memory");
        Console.WriteLine("PASS Two devices share a Google download and a cached final chunk releases the first copy");
    }

    private static async Task LegacyAndClearAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("google");
        var old = rig.Video("old-gone");
        await rig.Disk.WriteAsync(MediaDownloadRig.Profile, old.Id!, [82, 17], TimeSpan.FromMinutes(1));
        Check((await rig.CopyAsync(old)).SequenceEqual(new byte[] { 82, 17 }) && rig.Helper.Downloads("old-gone") == 0, "lost an old video");
        Check(await rig.Media.ReadCachedVideoAsync(old, 0, 1, default) is { Range: null }, "promoted a legacy copy");
        await rig.CopyAsync(rig.Video("movie"));
        await rig.IdleAsync();
        var cleared = await rig.Disk.ClearAsync();
        Check(cleared.Entries == 2 && !await rig.HeldAsync(old), "clear missed a store");
        await rig.CopyAsync(rig.Video("movie"));
        Check(rig.Helper.Downloads("movie") == 2, "cleared video still available");
        await rig.IdleAsync();
        await rig.Google.ResetLocalAsync(MediaDownloadRig.Profile);
        Check((await rig.Disk.Videos.ClearAsync()).Entries == 0, "local reset left videos");
        Console.WriteLine("PASS Legacy videos play without promotion and Clear pictures clears both stores");
    }

    private static async Task RemoveAsync()
    {
        var sealing = new SavingProtector();
        await using var rig = await MediaDownloadRig.StartAsync("google", sealing);
        var video = rig.Video("movie");
        await rig.CopyAsync(video);
        await rig.IdleAsync();
        sealing.Hold();
        await rig.CopyAsync(rig.Video("movie-late"));
        await sealing.Reached.WaitAsync(TimeSpan.FromSeconds(2));
        try { await rig.Google.RemoveAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
        finally { sealing.Release(); }
        await rig.IdleAsync();
        Check((await rig.Disk.Videos.ClearAsync()).Entries == 0, "removal left a video");
        Console.WriteLine("PASS Removing Google Messages forgets its videos including a late save");
    }

    private static async Task LostAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("google");
        var movie = rig.Video("movie");
        using var device = new ProtocolMediaChecks.RawHost(new ProtocolServices(Media: rig.Media, Attachments: rig.Media));
        await device.HelloAsync();
        var ask = new MediaReadParams(movie, 0, 2, Save: true);
        Check((await device.AskAsync(ProtocolMethods.MediaRead, ask)).Error is null, "first play failed");
        await rig.IdleAsync();
        var old = rig.Video("old-gone");
        await rig.Disk.WriteAsync(MediaDownloadRig.Profile, old.Id!, [7], TimeSpan.FromHours(1));
        rig.Connection("pairing_lost");
        await Until(() => rig.Google.PairingLost, "pairing lost");
        Check((await device.AskAsync(ProtocolMethods.MediaRead, ask)).Error is not null, "connection replayed a signed-out video");
        Check((await rig.Disk.Videos.ClearAsync()).Entries == 0, "pairing loss left a video");
        Check((await rig.CopyAsync(old)).SequenceEqual(new byte[] { 7 }), "lost legacy playback offline");
        Console.WriteLine("PASS Losing a pairing invalidates the open connection and its Google videos");
    }

    private static async Task EvictionAsync()
    {
        using var scratch = new ScratchFolder();
        var protector = new AesProtector();
        var path = scratch.PathOf("videos.db");
        var cache = new VideoDiskCache(path, protector, 2600);
        Task<bool> Put(string account, string id) => cache.WriteAsync(account, "one", id, new byte[1000], default);
        Task<MediaRange?> Get(string account, string id, string profile = "one") => cache.ReadAsync(account, profile, id, 0, 1, default);
        Check(await Put("a", "first") && await Put("b", "second"), "write failed");
        Check(await Get("a", "first") is not null && await Get("b", "first") is null && await Get("a", "first", "two") is null, "cross-account read");
        Check(await Put("b", "third"), "third write");
        cache = new VideoDiskCache(path, protector, 2600);
        Check(await Get("b", "second") is null && await Get("a", "first") is not null, "wrong eviction");
        Check((await cache.ClearAsync("b")).Entries == 1 && await Get("b", "third") is null && await Get("a", "first") is not null, "cross-account removal");
        Check((await cache.ClearAsync()).Bytes is > 1000 and < 1300, "protected bytes not counted");
        Console.WriteLine("PASS Video LRU survives restart, counts protected bytes and isolates accounts and profiles");
    }

    private sealed class Extractor : IVideoFrameExtractor
    {
        public Task<byte[]?> ExtractJpegAsync(byte[] video, string mimeType, int longEdge, CancellationToken cancellationToken) =>
            Task.FromResult<byte[]?>(video.SequenceEqual(MediaDownloadRig.File) ? [255, 216, 255, 224] : null);
    }

    private static async Task StillAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("google", frames: new Extractor());
        var video = rig.Video("movie-still");
        await rig.Media.ReadImageAsync(video, inline: true);
        await rig.IdleAsync();
        Check(await rig.Disk.HoldsAsync(MediaDownloadRig.Profile, VideoStills.FrameKey(video)) && !await rig.HeldAsync(video), "frame and original not separate");
        Check((await rig.CopyAsync(video)).SequenceEqual(MediaDownloadRig.File) && rig.Helper.Downloads("movie-still") == 1, "play after still downloaded again");
        Console.WriteLine("PASS A derived frame stays with photos and its Google original replays from video storage");
        await using var voice = await MediaDownloadRig.StartAsync("voice", frames: new Extractor());
        var clip = voice.Video("movie-voice");
        await voice.Media.ReadImageAsync(clip, inline: true);
        await voice.IdleAsync();
        Check(!await voice.HeldAsync(clip) && (await voice.Disk.Videos.ClearAsync()).Entries == 0, "Voice still kept the video");
        Console.WriteLine("PASS Making a Voice thumbnail alone leaves the original uncached");
    }

    private static async Task ExpiryAsync()
    {
        using var scratch = new ScratchFolder();
        var clock = new ManualClock();
        var cache = new VideoDiskCache(scratch.PathOf("video.db"), new AesProtector(), time: clock);
        await cache.WriteAsync("a", "p", "clip", [1, 2], default);
        clock.Advance(TimeSpan.FromDays(29));
        Check(await cache.ReadAsync("a", "p", "clip", 0, 1, default) is not null, "expired too early");
        clock.Advance(TimeSpan.FromDays(2));
        Check(await cache.ReadAsync("a", "p", "clip", 1, 1, default) is not null, "recent read did not renew");
        clock.Advance(TimeSpan.FromDays(31));
        Check(await cache.ReadAsync("a", "p", "clip", 0, 1, default) is null, "expired video replayed");
        Console.WriteLine("PASS Video reads renew the existing 30-day cache lifetime");
    }

    // Return an authentic part from a different file, as a swapped cache entry would.
    private sealed class SwappedPart : IStateProtector
    {
        private readonly AesProtector inner = new();
        private byte[]? first;
        public async Task<byte[]> ProtectAsync(byte[] value)
        {
            var sealedPart = await inner.ProtectAsync(value);
            first ??= sealedPart;
            return sealedPart;
        }
        public Task<byte[]> UnprotectAsync(byte[] value) => inner.UnprotectAsync(first!);
    }

    private static async Task BoundPartsAsync()
    {
        using var scratch = new ScratchFolder();
        var cache = new VideoDiskCache(scratch.PathOf("video.db"), new SwappedPart());
        Check(await cache.WriteAsync("a", "p", "clip", [1, 2], default), "first write");
        Check(await cache.WriteAsync("b", "p", "clip", [3, 4], default), "second write");
        Check(await cache.ReadAsync("a", "p", "clip", 0, 1, default) is not null &&
            await cache.ReadAsync("b", "p", "clip", 0, 1, default) is null, "accepted another account's part");
        Console.WriteLine("PASS Exchanging authenticated chunks cannot replay a different account's video");
    }

    private static async Task RangeAsync()
    {
        const int mb = 1024 * 1024;
        var protector = new HoldingProtector(new AesProtector());
        await using var rig = await MediaDownloadRig.StartAsync("google", protector);
        var video = rig.Video("movie-large");
        var bytes = new byte[100 * mb];
        bytes[50 * mb + 37] = 91;
        bytes[51 * mb + 36] = 7;
        Check(await rig.Disk.Videos.WriteAsync("google:", MediaDownloadRig.Profile, video.Id!, bytes, default), "100 MB write");
        long opened = 0;
        protector.Hold = part => { opened += part.Length; return Task.CompletedTask; };
        using var cache = new MediaReadCache();
        using var device = new ProtocolMediaChecks.RawHost(new ProtocolServices(Media: rig.Media, Attachments: rig.Media), cache: cache);
        await device.HelloAsync();
        var request = new MediaReadParams(video, 50 * mb + 37, mb, Save: true);
        var response = await device.AskAsync(ProtocolMethods.MediaRead, request);
        var chunk = response.ResultAs<MediaChunk>()!;
        Check(chunk.Total == bytes.Length && Convert.FromBase64String(chunk.Data).AsSpan().SequenceEqual(bytes.AsSpan(50 * mb + 37, mb)), "incorrect middle chunk");
        Check(opened > 0 && opened < 3 * mb && cache.HeldBytes == 0 && rig.Helper.Downloads("movie-large") == 0, "range opened or held the entire video");
        Check((await device.AskAsync(ProtocolMethods.MediaRead, request with { Offset = bytes.Length + 1 })).Error?.Code == ProtocolErrorCodes.InvalidRequest, "past EOF");
        Console.WriteLine("PASS A cold 1 MB media.read crossing two parts of a 100 MB Google video opens only those parts");
    }

    private static void Check(bool ok, string why)
    {
        if (!ok) throw new Exception(why);
    }
}
