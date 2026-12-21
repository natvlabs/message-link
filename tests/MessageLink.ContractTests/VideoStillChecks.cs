using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

// A video its network sent no still for gets one made from the video: only when the provider has none, from a download
// the provider keeps for playing it, once, shared by whoever asks at the same time, and without a trace of the clip in
// the log. The Windows extractor itself needs a real player and is exercised outside this harness.
internal static class VideoStillChecks
{
    private static void Check(bool condition, string what) { if (!condition) throw new InvalidOperationException("Video still assertion failed: " + what); }

    private static readonly byte[] Frame = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];
    private static readonly Regex Line = new(@"^media video still provider=(google|voice) source=(provider|frame|none) ms=\d+ video_kb=\d+$");
    private static readonly MessageAttachment Google = new("private-name.mp4", "video", "video/mp4", 4096, false, false, false, "google-media:SECRET-VIDEO-ID");
    private static readonly MessageAttachment GoogleWithStill = Google with { SourceUrl = "google-preview:SECRET-VIDEO-ID" };

    public static async Task RunAsync()
    {
        Who();
        StillOnly();
        await MadeOnceAsync();
        await ProviderStillAsync();
        await TransientAsync();
        await SharedAsync();
        await FailuresAsync();
        await LeavingAsync();
        await PreparedAsync();
        await KeptMeanwhileAsync();
        await AccountSwitchAsync();
        await ServerAccountSwitchAsync();
        await TurnsAsync();
        await PhotoPlacesAsync();
    }

    private static void Who()
    {
        MessageAttachment With(string id, string type = "video", string? mime = "video/mp4", string? still = null, bool gif = false) =>
            new("clip", type, mime, 10, false, gif, false, id, still);
        // Google with no thumbnail and Voice, whose videos never have one, make their own; the others name theirs.
        Check(ProviderMedia.DerivesVideoStill(Google) && ProviderMedia.DerivesVideoStill(With("gvoice-media:a|b")), "google and voice without a still");
        Check(!ProviderMedia.DerivesVideoStill(GoogleWithStill), "a provider's thumbnail is used, nothing is downloaded for it");
        Check(!ProviderMedia.DerivesVideoStill(With("messenger-media:x")) && !ProviderMedia.DerivesVideoStill(With("instagram-media:x")), "messenger and instagram are untouched");
        Check(ProviderMedia.DerivesVideoStill(With("google-media:x", type: "file", mime: "video/3gpp")), "a video by its type");
        Check(!ProviderMedia.DerivesVideoStill(With("google-media:x", type: "img", mime: "image/jpeg")) &&
            !ProviderMedia.DerivesVideoStill(With("google-media:x", gif: true)) && !ProviderMedia.DerivesVideoStill(With("other:x")), "photos, clips that loop and strangers");
        Console.WriteLine("PASS Only a Google Messages or Google Voice video with no still of its own is given one made from the clip");
    }

    // A Messenger or Instagram video that came with no clip: the server passes on the helper's word that its only file is
    // its still. Nothing Windows goes by changes, so it draws the plain play button as before and fetches nothing ahead.
    private static void StillOnly()
    {
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var messengerMessage = MessageLink.App.Services.Messenger.MessengerModels.Map(System.Text.Json.JsonSerializer.Deserialize<MessageLink.App.Services.Messenger.MessengerMessage>("""
            {"id":"m","chatId":"4","sender":"5","text":"","at":"2026-12-01T12:00:00Z","outgoing":false,"deleted":false,"media":[
             {"id":"v","mime":"video/mp4","video":true,"stillOnly":true},{"id":"w","mime":"video/mp4","video":true,"preview":"w:preview"}]}
            """, web)!);
        var messenger = messengerMessage.Attachments;
        var instagram = new MessageLink.App.Services.Instagram.InstagramIdentity("1").Map(System.Text.Json.JsonSerializer.Deserialize<MessageLink.App.Services.Instagram.InstagramMessage>("""
            {"id":"i","chatId":"c","sender":"456","at":1000,"kind":"video","media":[
             {"id":"v","video":true,"play":true,"stillOnly":true},{"id":"w","video":true,"play":true,"preview":"preview:w"}]}
            """, web)!).Attachments;
        foreach (var (service, videos) in new[] { ("messenger", messenger), ("instagram", instagram) })
        {
            Check(videos.Select(v => v.StillOnly).SequenceEqual([true, false]), service + " passes it on");
            var video = videos[0];
            Check(video is { Type: "video", SourceUrl: null } && video.Id == service + "-media:v", service + " names the file once");
            Check(!ProviderMedia.IsVideoStill(video.SourceUrl) && !ProviderMedia.DerivesVideoStill(video) &&
                !IncomingPhotos.Eligible(video, a => ProviderMedia.IsVideoStill(a.SourceUrl)), service + " is a plain play button, not prepared ahead");
        }
        // Written only when true: the server compares a message's bytes, so a value on every attachment would send each
        // photo and file again after an update.
        string Wire(ChatMessage message) => System.Text.Json.JsonSerializer.Serialize(message, MessageLink.Protocol.ProtocolJson.Options);
        var whole = messengerMessage with { Attachments = [messenger[1]] };
        Check(Wire(messengerMessage).Contains("\"stillOnly\":true") && !Wire(whole).Contains("stillOnly"), "written for that video alone");
        // Drawn and opened, it is one file on the server's disk: asked of the service once.
        Check(MessageLink.App.Services.Messenger.MessengerBackend.PlanOf(messenger[0], MediaUse.Inline) is { } drawn && drawn == MessageLink.App.Services.Messenger.MessengerBackend.PlanOf(messenger[0], MediaUse.Whole) &&
            MessageLink.App.Services.Instagram.InstagramBackend.PlanOf(instagram[0], MediaUse.Inline) is { } shown && shown == MessageLink.App.Services.Instagram.InstagramBackend.PlanOf(instagram[0], MediaUse.Whole), "one copy");
        Console.WriteLine("PASS A Messenger or Instagram video whose only file is its still says so, and Windows treats it as before");
    }

    private static async Task MadeOnceAsync()
    {
        using var world = new World();
        var video = new byte[] { 9, 9, 9, 9 };
        var first = await world.Stills.ReadAsync(Google, world.Read(video), CancellationToken.None);
        Check(first.SequenceEqual(Frame) && world.Reads == 1 && world.Extractions == 1, "downloaded and extracted once");
        Check(world.LastVideo!.SequenceEqual(video) && world.LastMime == "video/mp4" && world.LastEdge == VideoStills.LongEdge, "extractor gets the downloaded bytes");
        Check(await world.Disk.HoldsAsync(world.Profile, VideoStills.FrameKey(Google)), "the frame is kept in the protected cache");
        Check(VideoStills.FrameKey(Google) != Google.Id && VideoStills.FrameKey(Google) != Google.Id + ":thumbnail" &&
            !await world.Disk.HoldsAsync(world.Profile, Google.Id!), "the frame has its own key, apart from the video's and the thumbnail's");
        var second = await world.Stills.ReadAsync(Google, world.Read(video), CancellationToken.None);
        Check(second.SequenceEqual(Frame) && world.Reads == 1 && world.Extractions == 1, "the second request is the cache's: no download, no extraction");
        // A new session finds the frame on disk too.
        var later = new World(world.Disk);
        var third = await later.Stills.ReadAsync(Google, later.Read(video), CancellationToken.None);
        Check(third.SequenceEqual(Frame) && later.Reads == 0 && later.Extractions == 0, "a later session does not make it again");
        Check(world.Log.Count(l => l.Contains("source=frame")) == 1 && later.Log.Count(l => l.Contains("source=frame ms=0 video_kb=0")) == 1, "one line each");
        Check(world.Log.All(l => Line.IsMatch(l)) && later.Log.All(l => Line.IsMatch(l)), "fixed format");
        Console.WriteLine("PASS A video with no thumbnail is downloaded and framed once, the frame kept under its own key and found again without either");
    }

    private static async Task ProviderStillAsync()
    {
        using var world = new World();
        world.Stills.NoteProvider(GoogleWithStill);
        world.Stills.NoteProvider(GoogleWithStill);
        Check(world.Log.Count == 1 && world.Log[0].StartsWith("media video still provider=google source=provider ") && Line.IsMatch(world.Log[0]), "said once, in the fixed format");
        Check(world.Reads == 0 && world.Extractions == 0, "nothing downloaded for a thumbnail the provider sent");
        await Task.CompletedTask;
        Console.WriteLine("PASS A thumbnail the provider sent is noted once and costs no download or extraction");
    }

    private static async Task TransientAsync()
    {
        using var world = new World();
        foreach (Exception failure in new Exception[] { new BackendException(BackendFailure.NotReady, $"not connected"), new IOException("network"), new TimeoutException() })
        {
            try { await world.Stills.ReadAsync(Google, _ => throw failure, CancellationToken.None); throw new InvalidOperationException("expected a failure"); }
            catch (Exception caught) when (caught == failure) { }
        }
        Check(world.Extractions == 0 && world.Log.Count == 0, "a failure for a moment makes no frame and says nothing");
        // And is not remembered: the next ask makes the frame.
        var frame = await world.Stills.ReadAsync(Google, world.Read([1]), CancellationToken.None);
        Check(frame.SequenceEqual(Frame) && world.Extractions == 1, "asked again, it works");
        Console.WriteLine("PASS A transient failure falls back to nothing, is not logged as no still and is tried again next time");
    }

    private static async Task SharedAsync()
    {
        using var world = new World();
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var held = world.Read([7, 7], async () => { started.TrySetResult(); await release.Task; });
        var asks = Enumerable.Range(0, 6).Select(_ => world.Stills.ReadAsync(Google, held, CancellationToken.None)).ToArray();
        await started.Task;
        // Fixed: the other asks joining the held download give no signal; they must be waiting before it is released.
        await Task.Delay(100);
        release.SetResult();
        var results = await Task.WhenAll(asks);
        Check(results.All(r => r.SequenceEqual(Frame)) && world.Reads == 1 && world.Extractions == 1, "six tiles, one download, one extraction");
        // Different videos are not merged.
        var other = Google with { Id = "google-media:OTHER" };
        await Task.WhenAll(world.Stills.ReadAsync(Google with { Id = "google-media:A" }, world.Read([1]), CancellationToken.None),
            world.Stills.ReadAsync(other, world.Read([2]), CancellationToken.None));
        Check(world.Reads == 3 && world.Extractions == 3, "each video its own");
        Console.WriteLine("PASS Concurrent requests for one video share a single download and a single extraction");
        // Decoding costs the server up to half a gigabyte, so however many videos are asked for, one is decoded at a
        // time.
        int decoding = 0, most = 0;
        using var busy = new World
        {
            Extracts = _ =>
            {
                most = Math.Max(most, Interlocked.Increment(ref decoding));
                Thread.Sleep(20);
                Interlocked.Decrement(ref decoding);
                return Frame;
            },
        };
        await Task.WhenAll(Enumerable.Range(0, 4).Select(at =>
            busy.Stills.ReadAsync(Google with { Id = "google-media:" + at }, busy.Read([1], () => Task.Delay(10)), CancellationToken.None)));
        Check(busy.Extractions == 4 && most == 1, "one video is decoded at a time, not " + most);
        Console.WriteLine("PASS Different videos asked for together are decoded one at a time");
    }

    private static async Task FailuresAsync()
    {
        // The extractor finds no frame (a codec Windows cannot play): no still, one "none" line, the clip not tried
        // again at once.
        using (var world = new World { Extracts = _ => null })
        {
            await ExpectUnavailableAsync(() => world.Stills.ReadAsync(Google, world.Read([1, 2, 3]), CancellationToken.None));
            Check(world.Log.Count == 1 && world.Log[0].Contains("source=none") && Line.IsMatch(world.Log[0]), "logged as none");
            await ExpectUnavailableAsync(() => world.Stills.ReadAsync(Google, world.Read([1, 2, 3]), CancellationToken.None));
            Check(world.Reads == 1 && world.Extractions == 1 && world.Log.Count == 1, "not downloaded and decoded again every time its tile is drawn");
            Check(!await world.Disk.HoldsAsync(world.Profile, VideoStills.FrameKey(Google)), "nothing kept");
        }
        // The extractor throws.
        using (var world = new World { Extracts = _ => throw new InvalidOperationException("codec") })
        {
            await ExpectUnavailableAsync(() => world.Stills.ReadAsync(Google, world.Read([1]), CancellationToken.None));
            Check(world.Log.Single().Contains("source=none"), "an extractor failure is none too");
        }
        // The provider has no such video: no extraction, none once, and asked again later because it may only not be
        // handed out yet.
        using (var world = new World())
        {
            Task<byte[]> Missing(CancellationToken _) => throw new InvalidOperationException("media_unavailable");
            await ExpectUnavailableAsync(() => world.Stills.ReadAsync(Google, Missing, CancellationToken.None));
            await ExpectUnavailableAsync(() => world.Stills.ReadAsync(Google, Missing, CancellationToken.None));
            Check(world.Extractions == 0 && world.Log.Count == 1 && world.Log[0].Contains("source=none"), "none once");
            var frame = await world.Stills.ReadAsync(Google, world.Read([1]), CancellationToken.None);
            Check(frame.SequenceEqual(Frame), "and made when the video is there");
        }
        // Over the provider's size limit is permanent too.
        using (var world = new World())
        {
            await ExpectUnavailableAsync(() => world.Stills.ReadAsync(Google, _ => throw new BackendException(BackendFailure.Unsupported, $"too big"), CancellationToken.None));
            Check(world.Extractions == 0 && world.Log.Single().Contains("source=none"), "unsupported size is none");
        }
        // A voice video's lines say so, and never the clip.
        using (var world = new World())
        {
            var voice = new MessageAttachment("another-private-name.3gp", "video", "video/3gpp", null, false, false, false, "gvoice-media:SECRET-ACCOUNT|SECRET-ID");
            await world.Stills.ReadAsync(voice, world.Read([1]), CancellationToken.None);
            Check(world.Log.Single().StartsWith("media video still provider=voice source=frame ") && Line.IsMatch(world.Log.Single()), "voice");
            Check(world.LastMime == "video/3gpp", "the clip's own type goes to the player");
        }
        // Whatever happened, nothing identifying reached the log.
        using (var world = new World { Extracts = _ => null })
        {
            await ExpectUnavailableAsync(() => world.Stills.ReadAsync(Google, world.Read([1]), CancellationToken.None));
            world.Stills.NoteProvider(GoogleWithStill with { Id = "google-media:OTHER-SECRET" });
            var text = string.Join("\n", world.Log);
            Check(!text.Contains("SECRET") && !text.Contains("private") && !text.Contains(".mp4") && !text.Contains("google-media") && world.Log.All(l => Line.IsMatch(l)), "log has no ids or names");
        }
        Console.WriteLine("PASS A video that gives no frame has no still, is logged as none in the fixed format without ids or names, and is not retried every draw");
    }

    private static async Task LeavingAsync()
    {
        using var world = new World();
        CancellationToken seen = default;
        var started = new TaskCompletionSource();
        Task<byte[]> Slow(CancellationToken token) { seen = token; started.TrySetResult(); return Task.Delay(Timeout.Infinite, token).ContinueWith<byte[]>(_ => [], token); }
        using var gone = new CancellationTokenSource();
        var ask = world.Stills.ReadAsync(Google, Slow, gone.Token);
        await started.Task;
        gone.Cancel();
        try { await ask; throw new InvalidOperationException("expected cancellation"); } catch (OperationCanceledException) { }
        await Task.Delay(50);
        Check(seen.IsCancellationRequested && world.Extractions == 0 && world.Log.Count == 0, "a tile that scrolled away stops the download it alone was waiting for");
        Console.WriteLine("PASS The last tile to stop waiting cancels the download, and nothing is logged or made");
        // Left as its frame is finished: the video has been downloaded for it, so the frame is kept for the next tile.
        using var late = new CancellationTokenSource();
        using var made = new World { Extracts = _ => { late.Cancel(); return Frame; } };
        try { await made.Stills.ReadAsync(Google, made.Read([1], () => Task.Delay(10)), late.Token); throw new InvalidOperationException("expected cancellation"); } catch (OperationCanceledException) { }
        await Waits.Until(() => made.Disk.HoldsAsync(made.Profile, VideoStills.FrameKey(Google)), "the finished frame being kept");
        Check((await made.Stills.ReadAsync(Google, made.Read([1]), CancellationToken.None)).SequenceEqual(Frame) && made.Reads == 1, "the next tile downloaded it again");
        Console.WriteLine("PASS A frame finished as its last tile leaves is kept, not made again");
    }

    // Made ahead, a still is kept for the tile that draws it: neither is made again, and the bytes it took are said once.
    private static async Task PreparedAsync()
    {
        using var world = new World();
        Check(await world.Stills.PrepareAsync(Google, world.Read([1, 2, 3]), CancellationToken.None) == 3, "the video's bytes");
        Check(await world.Stills.PrepareAsync(Google, world.Read([1, 2, 3]), CancellationToken.None) == 0, "already kept");
        Check((await world.Stills.ReadAsync(Google, world.Read([1, 2, 3]), CancellationToken.None)).SequenceEqual(Frame) && world.Reads == 1 && world.Extractions == 1, "one download, one extraction");
        // With no profile to keep it under it would only be made again when drawn, so it is not made ahead.
        var nowhere = new VideoStills(new NoExtractor(), world.Disk, new FakeTokens(null), world.Log.Add);
        Check(await nowhere.PrepareAsync(Google, world.Read([1]), CancellationToken.None) is null && world.Reads == 1, "nothing downloaded for a still that can't be kept");
        // A clip that gives no frame is remembered across launches: not downloaded ahead again, though a tile on screen still may.
        using (var broken = new World(world.Disk) { Extracts = _ => null })
        {
            var clip = Google with { Id = "google-media:NO-FRAME" };
            await ExpectUnavailableAsync(() => broken.Stills.PrepareAsync(clip, broken.Read([1]), CancellationToken.None));
            using var relaunched = new World(world.Disk);
            Check(await relaunched.Stills.PrepareAsync(clip, relaunched.Read([1]), CancellationToken.None) is null && relaunched.Reads == 0, "not downloaded ahead at the next launch");
            Check((await relaunched.Stills.ReadAsync(clip, relaunched.Read([1]), CancellationToken.None)).SequenceEqual(Frame), "its tile may still make it");
            Check(await relaunched.Stills.PrepareAsync(clip, relaunched.Read([1]), CancellationToken.None) == 0, "and then it is kept");
        }
        Console.WriteLine("PASS A still made ahead is kept and drawn without being made again, and is not made where it can't be kept");
    }

    // An ask that finds nothing kept just before another ask keeps the still, and goes on once that one has left, uses what
    // was kept.
    private static async Task KeptMeanwhileAsync()
    {
        using var world = new World();
        async Task<Task<T>> AskedJustBeforeAsync<T>(MessageAttachment video, Func<Task<T>> ask, Func<Task> other)
        {
            var steps = new Steps();
            var late = steps.Start(ask);
            // Its look in the cache ends, finding nothing; what it does next is held while the other ask comes and goes.
            await steps.RunNextAsync();
            await steps.HeldAsync();
            Check(!await world.Disk.HoldsAsync(world.Profile, VideoStills.FrameKey(video)) && !late.IsCompleted, "it looked before the still was kept");
            await Waits.Within(other());
            steps.RunFreely();
            return late;
        }
        MessageAttachment drawn = Google with { Id = "google-media:DRAWN" }, ahead = Google with { Id = "google-media:AHEAD" };
        var tile = await AskedJustBeforeAsync(drawn, () => world.Stills.ReadAsync(drawn, world.Read([1, 2]), CancellationToken.None),
            () => world.Stills.PrepareAsync(drawn, world.Read([1, 2]), CancellationToken.None));
        Check((await Waits.Within(tile)).SequenceEqual(Frame) && world.Reads == 1 && world.Extractions == 1, "a tile draws the still made ahead meanwhile");
        var prepared = await AskedJustBeforeAsync(ahead, () => world.Stills.PrepareAsync(ahead, world.Read([1, 2]), CancellationToken.None),
            () => world.Stills.ReadAsync(ahead, world.Read([1, 2]), CancellationToken.None));
        Check(await Waits.Within(prepared) == 0 && world.Reads == 2 && world.Extractions == 2, "one its tile made meanwhile is not made ahead again");
        Console.WriteLine("PASS A still kept just after an ask found none is used by that ask, not downloaded and made a second time");
    }

    // The account the frames are kept for changes while one is being made or opened: the one that ended is given nothing and
    // keeps nothing, the mark of a video that gave no frame included. The next account makes its own.
    private static async Task AccountSwitchAsync()
    {
        foreach (var gives in new[] { true, false })
        {
            using ManualResetEventSlim decoding = new(), decoded = new();
            var hold = true;
            using var world = new World { Extracts = _ => { if (hold) { decoding.Set(); decoded.Wait(TimeSpan.FromSeconds(5)); } return gives ? Frame : null; } };
            var before = Task.Run(() => world.Stills.ReadAsync(Google, world.Read([1, 2]), CancellationToken.None));
            await Waits.Until(() => decoding.IsSet, "the video being decoded");
            world.Tokens.Value = "another-account";
            hold = false;
            decoded.Set();
            try { await Waits.Within(before); throw new Exception("Video still assertion failed: a still was answered after its account ended"); }
            catch (OperationCanceledException) { }
            Check(!await world.Disk.HoldsAsync(world.Profile, VideoStills.FrameKey(Google)) && world.Log.Count == 0, "a still was kept for an account that ended");
            // Back again: neither remembered nor marked as a video that gives none, so preparing it asks for the video.
            world.Tokens.Value = World.Account;
            if (gives) Check(await world.Stills.PrepareAsync(Google, world.Read([1, 2]), CancellationToken.None) == 2, "made when asked again");
            else await ExpectUnavailableAsync(() => world.Stills.PrepareAsync(Google, world.Read([1, 2]), CancellationToken.None));
            Check(world.Reads == 2 && world.Extractions == 2, "an account that ended left a mark");
        }

        // A new account's ask does not join the last one's making.
        using (var world = new World())
        {
            TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously), release = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var before = world.Stills.ReadAsync(Google, world.Read([1], async () => { started.TrySetResult(); await release.Task; }), CancellationToken.None);
            await started.Task;
            world.Tokens.Value = "another-account";
            await ProfileEpochs.ReadAsync(world.Tokens);
            world.Tokens.Value = World.Account;
            var after = world.Stills.ReadAsync(Google, world.Read([2]), CancellationToken.None);
            release.SetResult();
            try { await Waits.Within(before); throw new Exception("Video still assertion failed: an account that ended and came back was given the first one's still"); }
            catch (OperationCanceledException) { }
            Check((await Waits.Within(after)).SequenceEqual(Frame) && world.Reads == 2 && world.LastVideo is [2], "the account's own still after a switch and back");
        }

        // One already kept, while it is being opened.
        using var folder = new ScratchFolder();
        var protector = new SavingProtector();
        var tokens = new FakeTokens(World.Account);
        var disk = new MediaDiskCache(folder.PathOf("media.db"), protector);
        var stills = new VideoStills(new NoExtractor(), disk, tokens, _ => { });
        await disk.WriteAsync(NotificationIdentity.ProfileOf(World.Account)!, VideoStills.FrameKey(Google), Frame, TimeSpan.FromDays(1));
        protector.Opening = () => { tokens.Value = "another-account"; return Task.CompletedTask; };
        try { await stills.ReadAsync(Google, _ => throw new IOException("asked for"), CancellationToken.None); throw new Exception("Video still assertion failed: a kept still was given to the next account"); }
        catch (OperationCanceledException) { }
        Console.WriteLine("PASS A still is neither kept nor answered, and no mark is left, for an account that ended while it was made or opened");
    }

    // The same through the server's media router, over a connected Google Messages and Google Voice.
    private static async Task ServerAccountSwitchAsync()
    {
        foreach (var service in new[] { "google", "voice" })
        {
            var extractor = new Held();
            await using var rig = await MediaDownloadRig.StartAsync(service, frames: extractor);
            var video = rig.Video("movie-switched");
            var before = rig.Media.ReadImageAsync(video, inline: true);
            await Waits.Within(extractor.Reached.Task);
            rig.Tokens.Value = "another-profile";
            extractor.Released.SetResult();
            try { await Waits.Within(before); throw new Exception("Video still assertion failed: " + service + " answered a still for a profile that ended"); }
            catch (OperationCanceledException) { }
            await rig.IdleAsync();
            Check(!await rig.Disk.HoldsAsync(MediaDownloadRig.Profile, VideoStills.FrameKey(video)) && rig.Helper.Downloads("movie-switched") == 1, service + " kept a still for a profile that ended");
        }
        Console.WriteLine("PASS A still the server makes for Google Messages or Google Voice is dropped when the account switches meanwhile");
    }

    private sealed class Held : IVideoFrameExtractor
    {
        public readonly TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously), Released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<byte[]?> ExtractJpegAsync(byte[] video, string mimeType, int longEdge, CancellationToken cancellationToken)
        {
            Reached.TrySetResult();
            await Released.Task.WaitAsync(cancellationToken);
            return Frame;
        }
    }

    // Holds the steps of one ask after its first wait, to let other work in between them.
    private sealed class Steps : SynchronizationContext
    {
        private readonly object gate = new();
        private readonly Queue<(SendOrPostCallback Step, object? State)> held = [];
        private bool free;

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (gate) if (!free) { held.Enqueue((d, state)); return; }
            ThreadPool.QueueUserWorkItem(_ => d(state));
        }

        public Task<T> Start<T>(Func<Task<T>> ask)
        {
            var before = Current;
            SetSynchronizationContext(this);
            try { return ask(); }
            finally { SetSynchronizationContext(before); }
        }

        public Task HeldAsync() => Waits.Until(() => { lock (gate) return held.Count > 0; }, "the ask's next step");

        // Run outside this context, so what waits for the step is held in its turn.
        public async Task RunNextAsync()
        {
            await HeldAsync();
            (SendOrPostCallback Step, object? State) next;
            lock (gate) next = held.Dequeue();
            await Task.Run(() => next.Step(next.State));
        }

        public void RunFreely()
        {
            lock (gate) { free = true; while (held.TryDequeue(out var next)) { var (step, state) = next; ThreadPool.QueueUserWorkItem(_ => step(state)); } }
        }
    }

    // Different videos are made one after another. One already made never waits behind them, and one that is stuck keeps
    // the next waiting only for its turn's limit.
    private static async Task TurnsAsync()
    {
        using var world = new World();
        MessageAttachment made = Google with { Id = "google-media:MADE" }, slow = Google with { Id = "google-media:SLOW" }, next = Google with { Id = "google-media:NEXT" };
        await world.Stills.ReadAsync(made, world.Read([1]), CancellationToken.None);
        TaskCompletionSource started = new(), release = new();
        var first = world.Stills.ReadAsync(slow, world.Read([2], async () => { started.TrySetResult(); await release.Task; }), CancellationToken.None);
        await started.Task;
        var second = world.Stills.ReadAsync(next, world.Read([3]), CancellationToken.None);
        Check((await world.Stills.ReadAsync(made, world.Read([1]), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5))).SequenceEqual(Frame), "a still already made");
        Check(world.Reads == 2 && !second.IsCompleted, "the next video is not downloaded beside the first");
        release.SetResult();
        await Task.WhenAll(first, second);
        Check(world.Reads == 3 && world.Extractions == 3, "each made in its turn");

        using var stuck = new World(turn: TimeSpan.FromMilliseconds(50));
        using var gone = new CancellationTokenSource();
        var never = stuck.Stills.ReadAsync(slow, _ => new TaskCompletionSource<byte[]>().Task, gone.Token);
        Check((await stuck.Stills.ReadAsync(next, stuck.Read([3]), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5))).SequenceEqual(Frame) && !never.IsCompleted, "the next goes on beside a stuck one");
        gone.Cancel();
        Console.WriteLine("PASS Stills are made one video at a time; one already made is handed over at once, and a stuck video does not keep the next from being made");
    }

    // Photos keep all their places while a still is being made, and a still gets on while photos have them all.
    private static async Task PhotoPlacesAsync()
    {
        var photo = new MessageAttachment("photo", "img", "image/jpeg", 10, false, false, false, "google-media:PHOTO");
        var reads = new PictureReads(2);
        TaskCompletionSource<int> video = new(), held = new();
        var still = reads.RunAsync(Google, () => video.Task, CancellationToken.None);
        var stillToo = reads.RunAsync(Google, () => video.Task, CancellationToken.None);
        var started = 0;
        Task<int> Photo(Task<int> read) => reads.RunAsync(photo, () => { started++; return read; }, CancellationToken.None);
        Check(await Photo(Task.FromResult(1)).WaitAsync(TimeSpan.FromSeconds(5)) == 1 && !still.IsCompleted && !stillToo.IsCompleted, "a photo loads while two stills are being made");
        var photos = Enumerable.Range(0, 3).Select(_ => Photo(held.Task)).ToArray();
        Check(started == 3, "the photos' places are still limited");
        Check(await reads.RunAsync(Google, () => Task.FromResult(2), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5)) == 2, "a still waits for no photo");
        held.SetResult(0); video.SetResult(0);
        await Task.WhenAll(photos);
        Check(started == 4, "the last photo took the place given back");
        Console.WriteLine("PASS Photos load while stills are being made from videos, which take none of the photos' places");
    }

    private sealed class NoExtractor : IVideoFrameExtractor
    {
        public Task<byte[]?> ExtractJpegAsync(byte[] video, string mimeType, int longEdge, CancellationToken cancellationToken) => Task.FromResult<byte[]?>(null);
    }

    private static async Task ExpectUnavailableAsync(Func<Task> ask)
    {
        try { await ask(); throw new InvalidOperationException("Video still assertion failed: expected no still"); }
        catch (InvalidOperationException ex) when (ex.Message == "media_unavailable") { }
    }

    private sealed class World : IDisposable
    {
        private readonly string directory;
        public MediaDiskCache Disk { get; }
        public string Profile { get; }
        public const string Account = "synthetic-account";
        public FakeTokens Tokens { get; } = new(Account);
        public VideoStills Stills { get; }
        public List<string> Log { get; } = [];
        public int Reads, Extractions;
        public byte[]? LastVideo;
        public string? LastMime;
        public int LastEdge;
        public Func<byte[], byte[]?> Extracts { get; init; } = _ => Frame;
        private readonly bool owns;

        public World(MediaDiskCache? shared = null, TimeSpan? turn = null)
        {
            owns = shared is null;
            directory = Path.Combine(Path.GetTempPath(), "MessageLink-video-still-" + Guid.NewGuid().ToString("N"));
            if (owns) Directory.CreateDirectory(directory);
            Disk = shared ?? new MediaDiskCache(Path.Combine(directory, "media.db"), new CopyingProtector(), 8 * 1024 * 1024);
            Profile = MessageLink.Presentation.Services.NotificationIdentity.ProfileAsync(Tokens).GetAwaiter().GetResult()!;
            Stills = new VideoStills(new Extractor(this), Disk, Tokens, Log.Add) { TurnLimit = turn ?? TimeSpan.FromSeconds(30) };
        }

        public Func<CancellationToken, Task<byte[]>> Read(byte[] video, Func<Task>? wait = null) => async _ =>
        {
            Interlocked.Increment(ref Reads);
            if (wait is not null) await wait();
            return video;
        };

        public void Dispose() { if (owns) try { Directory.Delete(directory, true); } catch { } }

        private sealed class Extractor(World world) : IVideoFrameExtractor
        {
            public Task<byte[]?> ExtractJpegAsync(byte[] video, string mimeType, int longEdge, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref world.Extractions);
                world.LastVideo = video; world.LastMime = mimeType; world.LastEdge = longEdge;
                return Task.FromResult(world.Extracts(video));
            }
        }
    }
}
