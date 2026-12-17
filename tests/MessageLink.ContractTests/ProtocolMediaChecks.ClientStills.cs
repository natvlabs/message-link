using System.Text.Json;
using System.Text.RegularExpressions;
using MessageLink.App.Services;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Storage;
using static ProtocolTransportChecks;

// When the server cannot make a still, the client reads the clip whole the way playing it does (media.read with save),
// makes the frame with its own extractor through VideoStills, and keeps it in a cache of its own, never this PC's
// media.db. The extractor here is a fake; the Windows one needs a player.
internal static partial class ProtocolMediaChecks
{
    private static readonly byte[] StillFrame = [0xFF, 0xD8, 0xFF, 0xE0, 4, 5, 6];

    private static MessageAttachment VideoOf(string id, string? still = null) => new("private-clip.mp4", "video", "video/mp4", 4096, false, false, false, id, still);

    private sealed class StillsWorld : IDisposable
    {
        private readonly string folder = Path.Combine(Path.GetTempPath(), "MessageLink-client-stills-" + Guid.NewGuid().ToString("N"));
        public readonly List<string> Log = [];
        public int Extractions;
        public byte[]? LastVideo;
        public int LastEdge;
        public Func<byte[], byte[]?> Extracts = _ => StillFrame;
        public MediaDiskCache Cache { get; }
        public string CacheFile { get; }

        public StillsWorld()
        {
            Directory.CreateDirectory(folder);
            CacheFile = Path.Combine(folder, ClientVideoStills.FileName);
            Cache = new MediaDiskCache(CacheFile, new CopyingProtector(), 8 * 1024 * 1024);
        }

        public ClientVideoStills Stills(string serverId = "server-a") => new(new Extractor(this), Cache, serverId, line => { lock (Log) Log.Add(line); });

        public void Dispose() { try { Directory.Delete(folder, true); } catch { } }

        private sealed class Extractor(StillsWorld world) : IVideoFrameExtractor
        {
            public Task<byte[]?> ExtractJpegAsync(byte[] video, string mimeType, int longEdge, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref world.Extractions);
                world.LastVideo = video; world.LastEdge = longEdge;
                return Task.FromResult(world.Extracts(video));
            }
        }
    }

    private static async Task ClientVideoStillsAsync()
    {
        await BeforeFirstStateAsync();
        await ServerStillAsync();
        await ClientStillMadeOnceAsync();
        await ClientStillUnchangedAsync();
        await ClientStillSharedAsync();
        await ClientStillGivesUpAsync();
        await StillAheadOverNetworkAsync();
        await StillAheadOnThisPcAsync();
        ClientStillWiring();
    }

    private static async Task BeforeFirstStateAsync()
    {
        using var world = new StillsWorld();
        using var rig = new Rig();
        using var seams = SeamsOver(rig.Protocol, world.Stills());
        var video = VideoOf("google-media:opening");
        rig.Fake.Images[video.Id + ":inline"] = StillFrame;
        rig.Fake.Files[video.Id!] = Bytes(10, 68);
        var first = seams.Ports.MediaReader.ReadImageAsync(video, inline: true);
        var ahead = seams.Ports.MediaPreparer.PrepareImageAsync(video);
        seams.State.Apply(HarnessServer.StateFor("test") with { Limits = new ServerLimits(MakesVideoStills: true) });
        Check((await Within(first)).SequenceEqual(StillFrame) && rig.Fake.CallsOf("copy") == 0, "the first tile waits for the capability");
        // This fake has no preparation port. Both the tile and look-ahead should have asked for one.
        await Catch(() => ahead);
        Check(rig.Protocol.Calls.Count(ProtocolMethods.MediaPrepare) == 2, "look-ahead also waits for the capability");
    }

    private static async Task ServerStillAsync()
    {
        using var world = new StillsWorld();
        using var rig = new Rig();
        using var seams = SeamsOver(rig.Protocol, world.Stills());
        seams.State.Apply(HarnessServer.StateFor("test") with { Limits = new ServerLimits(MakesVideoStills: true) });
        var path = Path.Combine(RepositoryRoot(), "android", "app", "src", "test", "resources", "video-stills.json");
        using var examples = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var example in examples.RootElement.EnumerateArray())
        {
            var video = example.GetProperty("video").Deserialize<MessageAttachment>(ProtocolJson.Options)!;
            var ask = example.GetProperty("ask").GetBoolean();
            Check(ProviderMedia.DerivesVideoStill(video) == ask, "server thumbnail eligibility " + video.Id);
            if (!ask) continue;
            rig.Fake.Images[video.Id + ":inline"] = StillFrame;
            rig.Fake.Files[video.Id!] = Bytes(10, 68);
            Check((await Within(seams.Ports.MediaReader.ReadImageAsync(video, inline: true))).SequenceEqual(StillFrame), "server still");
        }
        Check(world.Extractions == 0 && rig.Fake.CallsOf("copy") == 0 && rig.Fake.CallsOf("read") == 3, "only the stills cross the connection");

        var missing = VideoOf("google-media:missing") with { Size = 90L << 20 };
        var failure = await Catch(() => seams.Ports.MediaReader.ReadImageAsync(missing, inline: true));
        Check(failure is not null && rig.Fake.CallsOf("copy") == 0, "a missing server still never starts a full download");
        seams.State.Apply(HarnessServer.StateFor("test"));
        var small = VideoOf("google-media:small");
        rig.Fake.Files[small.Id!] = Bytes(10, 68);
        await Within(seams.Ports.MediaReader.ReadImageAsync(small, inline: true));
        Check(world.Extractions == 1 && rig.Fake.CallsOf("copy") == 1, "a server that stops making stills leaves them to the client");
        Console.WriteLine("PASS Windows reads only server thumbnails when offered and makes its own after reconnecting to an older server");
    }

    private static ProtocolSeams SeamsOver(LoopbackProtocol protocol, ClientVideoStills? stills = null) =>
        ProtocolSeams.Over(protocol.Client, new ServerStateCache(), new CopyingProtector(), new PrivateReading(), stills: stills);

    // A client of a server on the network, as the window builds it, makes the still ahead itself: the clip crosses once, the
    // host is asked to prepare nothing, and the tile that opens later finds the still made.
    private static async Task StillAheadOverNetworkAsync()
    {
        using var world = new StillsWorld();
        using var rig = new Rig();
        using var seams = SeamsOver(rig.Protocol, world.Stills());
        seams.State.Apply(HarnessServer.StateFor("test"));
        var video = VideoOf("google-media:CLIP-AHEAD");
        rig.Fake.Files[video.Id!] = Bytes(Chunk + 5, 68);
        Check(await Within(seams.Ports.MediaPreparer.PrepareImageAsync(video)) == Chunk + 5 && world.Extractions == 1, "made ahead, from the whole clip");
        var reads = rig.Protocol.Calls.Count(ProtocolMethods.MediaRead);
        seams.State.Apply(HarnessServer.StateFor("test") with { Limits = new ServerLimits(MakesVideoStills: true) });
        Check(await Within(seams.Ports.MediaPreparer.PrepareImageAsync(video)) == 0, "already kept before the server upgrade");
        Check((await Within(seams.Ports.MediaReader.ReadImageAsync(video, inline: true))).SequenceEqual(StillFrame), "the tile draws it");
        Check(rig.Protocol.Calls.Count(ProtocolMethods.MediaRead) == reads && world.Extractions == 1 && rig.Protocol.Calls.Count(ProtocolMethods.MediaPrepare) == 0,
            "neither downloaded nor made again, and the host not asked to prepare it");
        Console.WriteLine("PASS A client of a server on the network makes a video's still ahead itself, once, and the tile draws the one it kept");
    }

    // The PC's own server makes the still, asked as the window asks it: once, whether ahead or for a tile, and photos are
    // read while more videos than a connection reads at once are waiting for theirs.
    private static async Task StillAheadOnThisPcAsync()
    {
        await using var idle = new TestKit.IdleBackends();
        using var world = new StillsWorld();
        // The server's cache already holds the videos and the photo, so nothing is asked of a service.
        var disk = new MediaDiskCache(Path.Combine(idle.Root, "server-media"), new XorProtector());
        var tokens = new FakeTokens("synthetic");
        var profile = (await NotificationIdentity.ProfileAsync(tokens))!;
        var media = new MessageLink.App.Services.GoogleMessages.GoogleMediaBackend(idle.Google, tokens, disk);
        var owners = new ConversationOwners(idle.Google, media, idle.Messenger, idle.Voice, idle.Instagram, null, _ => { });
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var extractor = new HeldExtractor(release.Task);
        var router = new MediaRouter(owners, tokens, disk, frames: extractor);
        using var protocol = ProtocolRig.Start(new ProtocolServices(Media: router, MediaPreparer: router), "0.0.0-test");
        using var seams = SeamsOver(protocol);
        var videos = Enumerable.Range(0, ProtocolDispatcher.MaxMediaFetches + 2).Select(index => VideoOf("google-media:LOCAL-" + index)).ToArray();
        foreach (var video in videos) await disk.WriteAsync(profile, video.Id!, Bytes(50, 69), TimeSpan.FromDays(1));
        var photo = AttachmentOf("google-media:LOCAL-PHOTO");
        await disk.WriteAsync(profile, photo.Id!, Bytes(30, 70), TimeSpan.FromDays(1));

        // Its still is being made before any tile asks, so it is the one that says how many bytes the video took.
        var ahead = seams.Ports.MediaPreparer.PrepareImageAsync(videos[0]);
        await Within(extractor.Entered.Task);
        var tiles = videos.Select(video => seams.Ports.MediaReader.ReadImageAsync(video, inline: true)).ToArray();
        Check((await Within(seams.Ports.MediaReader.ReadImageAsync(photo, inline: true))).SequenceEqual(Bytes(30, 70)), "a photo is read while every video waits");
        Check(!ahead.IsCompleted && tiles.All(tile => !tile.IsCompleted), "the stills were still being made");
        release.SetResult();
        Check(await Within(ahead) == 50 && (await Within(Task.WhenAll(tiles))).All(still => still.SequenceEqual(StillFrame)), "each tile has its still");
        Check(extractor.Extractions == videos.Length, "each made once, however many asked: " + extractor.Extractions);
        Check(await Within(seams.Ports.MediaPreparer.PrepareImageAsync(videos[1])) == 0 && extractor.Extractions == videos.Length, "one already kept costs nothing");
        using var remote = SeamsOver(protocol, world.Stills());
        remote.State.Apply(HarnessServer.StateFor("test") with { Limits = new ServerLimits(MakesVideoStills: true) });
        Check(await Within(remote.Ports.MediaPreparer.PrepareImageAsync(videos[0])) == 0 && world.Extractions == 0,
            "a remote client prepares on the server and finds the frame it kept");
        Console.WriteLine("PASS The server on this PC makes each video's still once, ahead or for its tile, and photos are read while the stills are being made");
    }

    private sealed class HeldExtractor(Task release) : IVideoFrameExtractor
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Extractions;
        public async Task<byte[]?> ExtractJpegAsync(byte[] video, string mimeType, int longEdge, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Extractions);
            Entered.TrySetResult();
            await release.WaitAsync(cancellationToken);
            return StillFrame;
        }
    }

    private static ProtocolSeams OlderServer(Rig rig, StillsWorld world, string serverId = "server-a")
    {
        var seams = SeamsOver(rig.Protocol, world.Stills(serverId));
        seams.State.Apply(HarnessServer.StateFor("test"));
        return seams;
    }

    private static async Task ClientStillMadeOnceAsync()
    {
        using var world = new StillsWorld();
        using var rig = new Rig();
        using var seams = OlderServer(rig, world);
        var proxy = seams.Ports.MediaReader;
        int Reads() => rig.Protocol.Calls.Count(ProtocolMethods.MediaRead);

        // Made once: the clip crosses once by the save path (two chunks), one frame is made from exactly its bytes, and
        // nothing asks the host for a picture.
        var video = VideoOf("google-media:CLIP-ONE");
        var clip = Bytes(Chunk + 5, 61);
        rig.Fake.Files[video.Id!] = clip;
        var first = await Within(proxy.ReadImageAsync(video, inline: true));
        Check(first.SequenceEqual(StillFrame), "the inline read of a derivable video is the client's frame");
        Check(rig.Fake.CallsOf("copy") == 1 && rig.Fake.CallsOf("read") == 0 && Reads() == 2, $"the clip is read once as a saved copy: copies={rig.Fake.CallsOf("copy")} reads={rig.Fake.CallsOf("read")} media.read={Reads()}");
        Check(world.Extractions == 1 && world.LastVideo!.SequenceEqual(clip) && world.LastEdge == VideoStills.LongEdge, "one extraction, of the whole clip, at VideoStills' size");
        Check(await world.Cache.HoldsAsync("server-a", VideoStills.FrameKey(video)), "the frame is kept in the client's cache under the server's id");
        // From the new cache: no media.read and no extraction, in this session or the next.
        var second = await Within(proxy.ReadImageAsync(video, inline: true));
        Check(second.SequenceEqual(StillFrame) && Reads() == 2 && rig.Fake.CallsOf("copy") == 1 && world.Extractions == 1, "a second read is the cache's: no media.read, no extraction");
        using var later = OlderServer(rig, world);
        Check((await Within(later.Ports.MediaReader.ReadImageAsync(video, inline: true))).SequenceEqual(StillFrame) && Reads() == 2 && world.Extractions == 1, "a later session finds it on disk");
        // Another server's frames are not this one's: the same cache file under another pin makes its own.
        using var other = OlderServer(rig, world, "server-b");
        Check((await Within(other.Ports.MediaReader.ReadImageAsync(video, inline: true))).SequenceEqual(StillFrame) && world.Extractions == 2, "kept per server");
        Check(world.Log.Count(line => line.StartsWith("media video still provider=google source=frame ", StringComparison.Ordinal)) >= 2
            && world.Log.All(line => Regex.IsMatch(line, @"^media video still provider=google source=(frame|none) ms=\d+ video_kb=\d+$")), "VideoStills' line, in its fixed format, with no id");
        Console.WriteLine("PASS A client's inline read of a video with no still copies the clip once by the save path, extracts once, and serves the next read from its own cache with no media.read");
    }

    private static async Task ClientStillUnchangedAsync()
    {
        using var world = new StillsWorld();
        using var rig = new Rig();
        using var seams = OlderServer(rig, world);
        var proxy = seams.Ports.MediaReader;
        var video = VideoOf("google-media:CLIP-ONE");
        rig.Fake.Files[video.Id!] = Bytes(100, 61);

        // A video that has its own still, a photo, a video of a network that names its stills, and any read that is
        // not inline all go to the server.
        var withStill = VideoOf("google-media:CLIP-TWO", still: "google-preview:CLIP-TWO");
        rig.Fake.Images[withStill.Id + ":inline"] = Bytes(40, 62);
        Check((await Within(proxy.ReadImageAsync(withStill, inline: true))).SequenceEqual(rig.Fake.Images[withStill.Id + ":inline"]), "a provider's still is the host's");
        var photo = AttachmentOf("google-media:PHOTO");
        rig.Fake.Images[photo.Id + ":inline"] = Bytes(30, 63);
        Check((await Within(proxy.ReadImageAsync(photo, inline: true))).SequenceEqual(rig.Fake.Images[photo.Id + ":inline"]), "a photo is the host's");
        var messenger = VideoOf("messenger-media:CLIP");
        rig.Fake.Images[messenger.Id + ":inline"] = Bytes(20, 64);
        Check((await Within(proxy.ReadImageAsync(messenger, inline: true))).SequenceEqual(rig.Fake.Images[messenger.Id + ":inline"]), "a messenger video is the host's");
        rig.Fake.Images[video.Id!] = Bytes(50, 65);
        Check((await Within(proxy.ReadImageAsync(video))).SequenceEqual(rig.Fake.Images[video.Id!]), "a read that is not inline (opening the video) is the host's");
        Check(rig.Fake.CallsOf("copy") == 0 && world.Extractions == 0 && rig.Fake.CallsOf("read") == 4, "none of them copied or extracted anything");
        Console.WriteLine("PASS A video with its own still, a photo, another network's video and a read that is not inline are asked of the host as before");
    }

    private static async Task ClientStillSharedAsync()
    {
        using var world = new StillsWorld();
        using var rig = new Rig();
        using var seams = OlderServer(rig, world);
        var proxy = seams.Ports.MediaReader;
        int Reads() => rig.Protocol.Calls.Count(ProtocolMethods.MediaRead);

        // Tiles that ask together share one transfer and one extraction.
        var shared = VideoOf("google-media:CLIP-THREE");
        rig.Fake.Files[shared.Id!] = Bytes(3 * Chunk, 66);
        var release = new TaskCompletionSource();
        var entered = new TaskCompletionSource();
        rig.Fake.Enter = async (_, _) => { entered.TrySetResult(); await release.Task; };
        var before = Reads();
        var asks = Enumerable.Range(0, 5).Select(_ => proxy.ReadImageAsync(shared, inline: true)).ToArray();
        await Within(entered.Task);
        // Fixed: nothing signals that the code under test decided to do nothing.
        await Task.Delay(50);
        release.SetResult();
        var results = await Within(Task.WhenAll(asks));
        rig.Fake.Enter = (_, _) => Task.CompletedTask;
        Check(results.All(result => result.SequenceEqual(StillFrame)) && Reads() == before + 3 && world.Extractions == 1,
            $"five tiles, one transfer of three chunks, one extraction: media.read={Reads() - before} extractions={world.Extractions}");
        Console.WriteLine("PASS Concurrent reads of one video share a single transfer and a single extraction");
    }

    private static async Task ClientStillGivesUpAsync()
    {
        using var world = new StillsWorld();
        using var rig = new Rig();
        using var seams = OlderServer(rig, world);
        var proxy = seams.Ports.MediaReader;
        int Reads() => rig.Protocol.Calls.Count(ProtocolMethods.MediaRead);

        // A clip that gives no frame is not read and decoded again every time its tile is drawn: unavailable, said
        // once, nothing kept.
        world.Extracts = _ => null;
        var broken = VideoOf("google-media:CLIP-FOUR");
        rig.Fake.Files[broken.Id!] = Bytes(100, 67);
        var before = Reads();
        var failed = await Catch(() => proxy.ReadImageAsync(broken, inline: true));
        Check(failed is InvalidOperationException { Message: "media_unavailable" } && MediaAnswers.IsUnavailable(failed!), "no frame reads as an unavailable picture: " + failed);
        var again = await Catch(() => proxy.ReadImageAsync(broken, inline: true));
        Check(again is InvalidOperationException { Message: "media_unavailable" } && Reads() == before + 1 && world.Extractions == 1, "given up on for the period: no second transfer or extraction");
        Check(!await world.Cache.HoldsAsync("server-a", VideoStills.FrameKey(broken)) && world.Log.Count(line => line.Contains("source=none", StringComparison.Ordinal)) == 1, "nothing kept, one none line");
        Check(!string.Join("\n", world.Log).Contains("CLIP", StringComparison.Ordinal) && !string.Join("\n", world.Log).Contains("private", StringComparison.Ordinal), "no id or name in the log");
        Console.WriteLine("PASS A video whose frame fails is unavailable and left alone for the give-up period, with one none line and nothing kept");
    }

    private static void ClientStillWiring()
    {

        // The cache is a new file of the client's own beside the server's settings, never this PC's media.db, and the
        // remote client is built with it.
        var path = ClientVideoStills.CachePath();
        Check(Path.GetFileName(path) == ClientVideoStills.FileName && ClientVideoStills.FileName != "media.db"
            && string.Equals(Path.GetDirectoryName(path), MessageLink.App.Services.AppPaths.Combine("Server"), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(path, MessageLink.App.Services.AppPaths.Combine("media.db"), StringComparison.OrdinalIgnoreCase), "the client's frames are kept apart from media.db");
        Check(ClientVideoStills.Create(null, new CopyingProtector(), "server-a") is null, "no extractor, no client stills: the play button stays");
        var root = RepositoryRoot();
        string Code(params string[] parts) => Regex.Replace(File.ReadAllText(Path.Combine([root, .. parts])), "//[^\\r\\n]*", "");
        var kept = Code("src", "MessageLink.App", "Services", "ClientVideoStills.cs");
        Check(kept.Contains("new MessageLink.Storage.MediaDiskCache(CachePath(), protector, Capacity)", StringComparison.Ordinal) && !kept.Contains("media.db", StringComparison.Ordinal)
            && !Regex.IsMatch(kept, "IAccessTokenStore|NotificationIdentity"), "ClientVideoStills makes its own cache, keyed by the server and not the profile");
        var local = Code("src", "MessageLink.App", "Services", "ProtocolSeams.Local.cs");
        var createLocal = local[local.IndexOf("public static ProtocolSeams CreateLocal(", StringComparison.Ordinal)..];
        Check(createLocal.Contains("var stills = remote ? ClientVideoStills.Create(provider.GetService<IVideoFrameExtractor>(), protector, serverId, AppLog.Write) : null;", StringComparison.Ordinal)
            && createLocal.Contains("stills: stills);", StringComparison.Ordinal) && !createLocal.Contains("MediaDiskCache>", StringComparison.Ordinal),
            "a client of a server on the network is not built with its own stills, or one on this PC is");
        // The tile's path reaches it: VideoStillTile is given App.MediaReader, which with a server is the seams'
        // MediaProxy, and asks it inline.
        Check(Code("src", "MessageLink.App", "Views", "MessageBubble.xaml.cs").Contains("new VideoStillTile(App.Ports.MediaReader, attachment, play)", StringComparison.Ordinal)
            && Code("src", "MessageLink.App", "Views", "VideoStillTile.cs").Contains("AttachmentPreviews.For(reader).LoadAsync(video, token)", StringComparison.Ordinal)
            && Code("src", "MessageLink.App", "Views", "AttachmentPreviews.cs").Contains("reader.ReadImageAsync(attachment, token, inline: true)", StringComparison.Ordinal)
            && Code("src", "MessageLink.App", "Services", "ClientPortRegistrations.cs").Contains("ServiceDescriptor.Singleton<IMediaReader>(sp => Ports(sp).MediaReader)", StringComparison.Ordinal),
            "the video tile no longer reaches the proxy's inline read");
        Console.WriteLine("PASS The client's frames live in Server\\video-stills.db, never media.db; CreateLocal builds them for a server's client, and the video tile reads through them");
    }
}
