using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

// Downloading Google Messages photos before a client asks (GoogleMediaBackend.Warm.cs): full-size photos of finished
// messages, received, sent from another device or caught up after a reconnect, reach the memory and disk caches from
// the helper that reported them; previews, deleted, tombstones, pixel placeholders, non-images and oversized files do
// not; duplicates run once; multi-account slots qualify their keys; a catch-up downloads a fixed number, newest first,
// after what has just arrived; failures do not stall later images; stopping cancels in-flight warms.
internal static class GoogleMediaWarmChecks
{
    public static async Task RunAsync()
    {
        await LiveFullSizeWarmsMemoryAndDiskAsync();
        await CatchUpIsWaitedForAndLimitedAsync();
        await LaunchCatchUpWarmsItsPageAsync();
        await AddedAccountSlotWarmsUnderQualifiedKeyAsync();
        await HelperReplacementDropsQueuedWarmWithoutReconnectingOrRelearningAsync();
        await FailureResilienceAndStopCancellationAsync();
        await FullSizeDiagnosticEventLogsOutcomeAndElapsedTimeAsync();
    }

    private static async Task LiveFullSizeWarmsMemoryAndDiskAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-google-warm-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var protector = new StateImportChecks.Protector();
            var slot = new ProviderAccountSlot(null, root);
            var tokens = new FakeTokens("warm-profile");
            var disk = new MediaDiskCache(Path.Combine(root, "media.db"), protector);
            var readIds = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var bytesByMedia = new Dictionary<string, byte[]>
            {
                ["stage3-photo"] = [10, 20, 30, 40],
                ["direct-photo"] = [50, 60, 70, 80],
                ["replay-img"] = [11, 12, 13, 14],
                ["out-img"] = [21, 22, 23, 24],
            };

            using var google = new GoogleMessagesBackend(new GoogleArchive(new MessageArchive(Path.Combine(root, "archive.db"), protector)), tokens,
                new PrivateState(new SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector), tokens), protector, slot)
            { HistoryIndexingEnabled = false, ReconnectPause = Quick.Resync };
            var helpers = new FakeHelper((method, parameters, _) =>
            {
                if (method == "hello") return Task.FromResult<object?>(new { protocol = 7 });
                if (method == "ui.chatList") return Task.FromResult<object?>(Array.Empty<object>());
                if (method == "ui.mediaRead")
                {
                    var id = parameters.GetProperty("id").GetString()!;
                    readIds.Enqueue(id);
                    if (!bytesByMedia.TryGetValue(id, out var data)) throw new InvalidOperationException("media_unavailable");
                    return Task.FromResult<object?>(new { data = Convert.ToBase64String(data), total = data.Length, next = data.Length });
                }
                return Task.FromResult<object?>(new { });
            });
            google.Helper.Launcher = helpers;
            var media = new GoogleMediaBackend(google, tokens, disk);

            await SaveSessionAsync(google, protector);
            await google.DiscoverAsync();
            var helper = helpers.Started[^1];
            var now = DateTimeOffset.UtcNow;

            // Only the finished full-size photos below may trigger ui.mediaRead.
            helper.Emit("message", new
            {
                id = "m-stage1", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_AUTO_DOWNLOADING",
                media = new[] { new { id = "s1", name = "a.jpg", mime = "image/jpeg", size = 4, width = 0, height = 0, thumbnail = false, fullSize = false } },
            });
            helper.Emit("message", new
            {
                id = "m-stage1", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "s2", name = "a.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = true, fullSize = false } },
            });
            helper.Emit("messageUpdate", new
            {
                id = "m-replay", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "replay-img", name = "r.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = false, fullSize = true } },
            });
            helper.Emit("message", new
            {
                id = "m-out", chatId = "c1", sender = "me", text = "", at = now, status = "OUTGOING_COMPLETE",
                media = new[] { new { id = "out-img", name = "o.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = false, fullSize = true } },
            });
            helper.Emit("message", new
            {
                id = "m-del", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_DELETED",
                media = new[] { new { id = "del-img", name = "d.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = false, fullSize = true } },
            });
            helper.Emit("message", new
            {
                id = "m-tomb", chatId = "c1", sender = "p1", text = "", at = now, status = "TOMBSTONE_ONE_ON_ONE_SMS_CREATED",
                media = new[] { new { id = "tomb-img", name = "t.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = false, fullSize = true } },
            });
            helper.Emit("message", new
            {
                id = "m-pixel", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE", transport = "RCS",
                media = new[] { new { id = "pixel-img", name = "p.png", mime = "image/png", size = 112, width = 1, height = 1, thumbnail = true, fullSize = true } },
            });
            helper.Emit("message", new
            {
                id = "m-video", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "vid-1", name = "v.mp4", mime = "video/mp4", size = 100, width = 640, height = 480, thumbnail = true, fullSize = true } },
            });
            helper.Emit("message", new
            {
                id = "m-huge", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "huge-img", name = "h.jpg", mime = "image/jpeg", size = (long)GoogleMediaBackend.DownloadLimit + 1, width = 800, height = 600, thumbnail = false, fullSize = true } },
            });

            // Stage 3 update for m-stage1 (same message ID, so isNew == false, but kind == "message" and FullSize == true!).
            helper.Emit("message", new
            {
                id = "m-stage1", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "stage3-photo", name = "a.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = true, fullSize = true } },
            });
            // Duplicate arrival for the same full-size attachment ID must be deduplicated.
            helper.Emit("message", new
            {
                id = "m-stage1", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "stage3-photo", name = "a.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = true, fullSize = true } },
            });
            // A direct GetFullSizeImage upgrade on a live preview message (same message ID, isNew == false, kind == "message") warms too.
            helper.Emit("message", new
            {
                id = "m-direct", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "direct-preview", name = "b.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = false, fullSize = false } },
            });
            helper.Emit("message", new
            {
                id = "m-direct", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "direct-photo", name = "b.jpg", mime = "image/jpeg", size = 4, width = 800, height = 600, thumbnail = false, fullSize = true } },
            });

            await Until(() => media.HeldImages.Count == 4, "every eligible full-size image warmed into memory cache");
            Check(readIds.Order(StringComparer.Ordinal).SequenceEqual(["direct-photo", "out-img", "replay-img", "stage3-photo"]), "only eligible full-size images were warmed, once each: " + string.Join(",", readIds));

            // Subsequent client read hits memory cache with zero additional helper calls.
            var attachment = new MessageAttachment("a.jpg", "img", "image/jpeg", 4, false, false, false, "google-media:stage3-photo", "google-preview:stage3-photo", 800, 600, null);
            var got = await media.ReadImageAsync(attachment);
            Check(got.SequenceEqual(bytesByMedia["stage3-photo"]) && readIds.Count == 4, "client read hit warmed memory cache without calling helper");

            // Disk cache also holds the warmed bytes under the account's profile epoch.
            var profile = (await ProfileEpochs.ReadAsync(tokens, CancellationToken.None)).Profile!;
            foreach (var (id, expected) in bytesByMedia)
            {
                // Saved after it is handed over.
                await Until(() => disk.HoldsAsync(profile, "google-media:" + id, CancellationToken.None), "a warmed image reaching the disk cache");
                Check((await disk.ReadAsync(profile, "google-media:" + id, CancellationToken.None))!.SequenceEqual(expected), "the disk cache holds the warmed image's own bytes");
            }

            await google.StopAsync();
            Console.WriteLine("PASS Full-size Google photos that arrive, are sent from another device or are caught up are downloaded ahead once each; previews, placeholders, deleted messages, unverified videos and oversized files are not");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // A helper replays what it missed while its connect is still running, so those photos wait for it. However many
    // there are, a window's worth is downloaded, the newest, and a photo arriving meanwhile goes first and is not
    // counted.
    private static async Task CatchUpIsWaitedForAndLimitedAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-google-warm-catchup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var protector = new StateImportChecks.Protector();
            var tokens = new FakeTokens("catchup-profile");
            var readIds = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var clock = new ManualClock();
            var connecting = false;
            var readWhileConnecting = false;
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            using var google = new GoogleMessagesBackend(new GoogleArchive(new MessageArchive(Path.Combine(root, "archive.db"), protector)), tokens,
                new PrivateState(new SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector), tokens), protector, new ProviderAccountSlot(null, root))
            { HistoryIndexingEnabled = false, ReconnectPause = Quick.Resync };
            FakeHelper helpers = null!;
            void Report(string kind, string id, int second) => helpers.Started[^1].Emit(kind, new
            {
                id = "m-" + id, chatId = "c1", sender = "p1", text = "", at = DateTimeOffset.UnixEpoch.AddSeconds(second), status = "INCOMING_COMPLETE",
                media = new[] { new { id, name = "a.jpg", mime = "image/jpeg", size = 1, width = 10, height = 10, thumbnail = false, fullSize = true } },
            });
            // The helper's events and its answers come down one pipe, so a call's answer says what went before was heard.
            Task HeardAsync() => google.Helper.Current!.CallAsync("ui.chatList", new { }, default);
            helpers = new FakeHelper(async (method, parameters, _) =>
            {
                if (method == "hello") return new { protocol = 7 };
                if (method == "ui.chatList") return Array.Empty<object>();
                if (method == "connect")
                {
                    Volatile.Write(ref connecting, true);
                    for (var n = 1; n <= 40; n++) Report("messageUpdate", $"missed-{n}", n);
                    await Task.Delay(400);
                    Volatile.Write(ref connecting, false);
                    return new { };
                }
                if (method != "ui.mediaRead") return new { };
                if (Volatile.Read(ref connecting)) Volatile.Write(ref readWhileConnecting, true);
                readIds.Enqueue(parameters.GetProperty("id").GetString()!);
                first.TrySetResult();
                await release.Task;
                return new { data = Convert.ToBase64String([7]), total = 1, next = 1 };
            });
            google.Helper.Launcher = helpers;
            var media = new GoogleMediaBackend(google, tokens, new MediaDiskCache(Path.Combine(root, "media.db"), protector)) { WarmClock = clock };

            await SaveSessionAsync(google, protector);
            await google.DiscoverAsync();
            await Within(first.Task);
            Report("message", "live-1", 50);
            await HeardAsync();
            release.TrySetResult();
            const int Limit = GoogleMediaBackend.CaughtUpWarms;
            await Until(() => !media.IsWarming, "the catch-up ending");
            var read = readIds.ToArray();
            Check(!readWhileConnecting, "no photo was asked of a helper that was still connecting");
            Check(read[1] == "live-1", "the photo that arrived went before the ones still waiting to be caught up: " + string.Join(",", read));
            var caughtUp = read.Where(id => id != "live-1").ToArray();
            // The first is taken as soon as it is heard, before the rest are there to compare it with.
            Check(caughtUp.Skip(1).Select(id => int.Parse(id[7..])).Zip(caughtUp.Skip(2).Select(id => int.Parse(id[7..]))).All(pair => pair.First > pair.Second), "the newest went first: " + string.Join(",", caughtUp));
            Check(caughtUp.Contains("missed-40") && caughtUp.Length == Limit, "a catch-up downloads its limit, the newest among them");

            Report("messageUpdate", "late", 60);
            Report("message", "live-2", 61);
            await HeardAsync();
            await Until(() => !media.IsWarming, "the photos after the catch-up's limit is spent");
            Check(readIds.Contains("live-2"), "a photo that arrives is downloaded whatever a catch-up has used");
            Check(!readIds.Contains("late"), "a caught-up photo past the limit is left for whoever opens its conversation");
            clock.Advance(GoogleMediaBackend.CaughtUpWindow);
            Report("messageUpdate", "late", 60);
            await Until(() => readIds.Contains("late"), "a caught-up photo in the next window");
            await google.StopAsync();
            Console.WriteLine($"PASS Photos missed while disconnected wait for the connect, then the newest {Limit} in 15 minutes are downloaded, after any photo that just arrived");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // After the app or server was closed, the messages it missed come as pages the catch-up reads rather than as events.
    private static async Task LaunchCatchUpWarmsItsPageAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-google-warm-launch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var protector = new StateImportChecks.Protector();
            var tokens = new FakeTokens("launch-profile");
            var profile = NotificationIdentity.ProfileOf("launch-profile")!;
            var boundary = DateTimeOffset.UtcNow.AddHours(-2);
            GoogleMessage Photo(string id, DateTimeOffset at) => new("m-" + id, "c1", "p1", "", at, "INCOMING_COMPLETE", Media: [new(id, "a.jpg", "image/jpeg", 1, 10, 10)]);
            var known = Photo("known", boundary);
            var page = new[] { Photo("missed", boundary.AddHours(1)), known };

            var before = new GoogleArchive(new MessageArchive(Path.Combine(root, "archive.db"), protector));
            Check(await before.LoadAsync(profile), "the archive loads");
            before.RememberMessages(profile, [known]);
            before.SetCrawlState(profile, new("c1", null, true, 1, 1, boundary, NewestBoundary: known.Id));
            await before.FlushAsync();

            var readIds = new System.Collections.Concurrent.ConcurrentQueue<string>();
            using var google = new GoogleMessagesBackend(new GoogleArchive(new MessageArchive(Path.Combine(root, "archive.db"), protector)), tokens,
                new PrivateState(new SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector), tokens), protector, new ProviderAccountSlot(null, root))
            { HistoryIndexingEnabled = true, ReconnectPause = Quick.Resync };
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            google.Helper.Launcher = new FakeHelper((method, parameters, _) =>
            {
                if (method == "ui.mediaRead") readIds.Enqueue(parameters.GetProperty("id").GetString()!);
                return Task.FromResult<object?>(method switch
                {
                    "hello" => new { protocol = 7 },
                    "ui.chatList" when parameters.TryGetProperty("folder", out JsonElement _) => Array.Empty<object>(),
                    "ui.chatList" => new[] { JsonSerializer.SerializeToElement(new GoogleChat("c1", "A chat", [], "", boundary.AddHours(1), true, false), json) },
                    "ui.messagePage" => new { messages = JsonSerializer.SerializeToElement(page, json), cursor = (string?)null },
                    "ui.mediaRead" => new { data = Convert.ToBase64String([7]), total = 1, next = 1 },
                    _ => new { },
                });
            });
            var media = new GoogleMediaBackend(google, tokens, new MediaDiskCache(Path.Combine(root, "media.db"), protector));
            await SaveSessionAsync(google, protector);
            await google.DiscoverAsync();
            await google.GetChatsAsync();
            await Until(() => media.HeldImages.Count > 0, "the photo missed while closed");
            await google.StopAsync();
            Check(readIds.SequenceEqual(["missed"]), "only the photo after the archive's boundary was downloaded: " + string.Join(",", readIds));
            Console.WriteLine("PASS A photo missed while the server was closed is downloaded by the catch-up, and one from before is not");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task AddedAccountSlotWarmsUnderQualifiedKeyAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-google-warm-slot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var protector = new StateImportChecks.Protector();
            var slotKey = new string('a', 32);
            var slot = new ProviderAccountSlot(slotKey, root);
            var tokens = new FakeTokens("slot-profile");
            var disk = new MediaDiskCache(Path.Combine(root, "media.db"), protector);
            var reads = 0;
            byte[] payload = [1, 2, 3, 4, 5];

            using var google = new GoogleMessagesBackend(new GoogleArchive(new MessageArchive(Path.Combine(root, "archive.db"), protector)), tokens,
                new PrivateState(new SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector), tokens), protector, slot)
            { HistoryIndexingEnabled = false, ReconnectPause = Quick.Resync };
            var helpers = new FakeHelper((method, parameters, _) =>
            {
                if (method == "hello") return Task.FromResult<object?>(new { protocol = 7 });
                if (method == "ui.chatList") return Task.FromResult<object?>(Array.Empty<object>());
                if (method == "ui.mediaRead")
                {
                    Interlocked.Increment(ref reads);
                    Check(parameters.GetProperty("id").GetString() == "slot-photo", "helper receives native media ID");
                    return Task.FromResult<object?>(new { data = Convert.ToBase64String(payload), total = payload.Length, next = payload.Length });
                }
                return Task.FromResult<object?>(new { });
            });
            google.Helper.Launcher = helpers;
            var media = new GoogleMediaBackend(google, tokens, disk);

            await SaveSessionAsync(google, protector);
            await google.DiscoverAsync();
            helpers.Started[^1].Emit("message", new
            {
                id = "m-slot", chatId = "c1", sender = "p1", text = "", at = DateTimeOffset.UtcNow, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "slot-photo", name = "s.jpg", mime = "image/jpeg", size = payload.Length, width = 400, height = 300, thumbnail = false, fullSize = true } },
            });

            await Until(() => media.HeldImages.Count == 1, "added-slot live image warmed");
            var qualified = slot.Ids.Map(new MessageAttachment("s.jpg", "img", "image/jpeg", payload.Length, false, false, false, "google-media:slot-photo", null, 400, 300, null));
            var got = await media.ReadImageAsync(qualified);
            Check(got.SequenceEqual(payload) && Volatile.Read(ref reads) == 1, "added-slot client read hit warmed cache with zero extra helper calls");
            await google.StopAsync();
            Console.WriteLine("PASS Added Google account slot warms live full-size images under its qualified attachment identity");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task FailureResilienceAndStopCancellationAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-google-warm-stop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var protector = new StateImportChecks.Protector();
            var slot = new ProviderAccountSlot(null, root);
            var tokens = new FakeTokens("stop-profile");
            var disk = new MediaDiskCache(Path.Combine(root, "media.db"), protector);
            var blockedStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockedCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            byte[] goodPayload = [9, 8, 7];

            using var google = new GoogleMessagesBackend(new GoogleArchive(new MessageArchive(Path.Combine(root, "archive.db"), protector)), tokens,
                new PrivateState(new SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector), tokens), protector, slot)
            { HistoryIndexingEnabled = false, ReconnectPause = Quick.Resync };
            var helpers = new FakeHelper(async (method, parameters, token) =>
            {
                if (method == "hello") return new { protocol = 7 };
                if (method == "ui.chatList") return Array.Empty<object>();
                if (method == "ui.mediaRead")
                {
                    var id = parameters.GetProperty("id").GetString()!;
                    if (id == "bad-photo") throw new InvalidOperationException("media_unavailable");
                    if (id == "good-photo") return new { data = Convert.ToBase64String(goodPayload), total = goodPayload.Length, next = goodPayload.Length };
                    if (id == "slow-photo")
                    {
                        blockedStarted.TrySetResult();
                        try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                        catch (OperationCanceledException) { blockedCancelled.TrySetResult(); throw; }
                    }
                }
                return new { };
            });
            google.Helper.Launcher = helpers;
            var media = new GoogleMediaBackend(google, tokens, disk);

            await SaveSessionAsync(google, protector);
            await google.DiscoverAsync();
            var helper = helpers.Started[^1];
            var now = DateTimeOffset.UtcNow;

            helper.Emit("message", new
            {
                id = "m-bad", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "bad-photo", name = "bad.jpg", mime = "image/jpeg", size = 3, width = 10, height = 10, thumbnail = false, fullSize = true } },
            });
            helper.Emit("message", new
            {
                id = "m-good", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "good-photo", name = "good.jpg", mime = "image/jpeg", size = 3, width = 10, height = 10, thumbnail = false, fullSize = true } },
            });
            await Until(() => media.HeldImages.Count == 1, "good image warmed after failed image");

            helper.Emit("message", new
            {
                id = "m-slow", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "slow-photo", name = "slow.jpg", mime = "image/jpeg", size = 3, width = 10, height = 10, thumbnail = false, fullSize = true } },
            });
            await Within(blockedStarted.Task);
            await google.StopAsync();
            await Within(blockedCancelled.Task);
            Console.WriteLine("PASS Failed live warm does not stall later images, and stopping cancels an in-flight warm");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task HelperReplacementDropsQueuedWarmWithoutReconnectingOrRelearningAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-google-warm-swap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var protector = new StateImportChecks.Protector();
            var slot = new ProviderAccountSlot(null, root);
            var tokens = new FakeTokens("swap-profile");
            var disk = new MediaDiskCache(Path.Combine(root, "media.db"), protector);
            var firstReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirstRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var relearnCalls = 0;
            var helper2Reads = 0;
            var helperNum = 0;
            var readsByHelper = new System.Collections.Concurrent.ConcurrentDictionary<int, int>();

            using var google = new GoogleMessagesBackend(new GoogleArchive(new MessageArchive(Path.Combine(root, "archive.db"), protector)), tokens,
                new PrivateState(new SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector), tokens), protector, slot)
            { HistoryIndexingEnabled = false, ReconnectPause = Quick.Resync };
            var helpers = new FakeHelper(async (method, parameters, token) =>
            {
                var current = Volatile.Read(ref helperNum);
                if (method == "hello") { Interlocked.Increment(ref helperNum); return new { protocol = 7 }; }
                if (method == "ui.chatList") return Array.Empty<object>();
                if (method == "ui.mediaRelearn") { Interlocked.Increment(ref relearnCalls); return new { outcome = "known" }; }
                if (method == "ui.mediaRead")
                {
                    readsByHelper.AddOrUpdate(current, 1, (_, n) => n + 1);
                    var id = parameters.GetProperty("id").GetString()!;
                    if (current >= 2) Interlocked.Increment(ref helper2Reads);
                    if (id == "first-photo")
                    {
                        firstReadStarted.TrySetResult();
                        await releaseFirstRead.Task.WaitAsync(token);
                        throw new InvalidOperationException("media_unavailable");
                    }
                    return new { data = Convert.ToBase64String(new byte[] { 1, 2, 3 }), total = 3, next = 3 };
                }
                return new { };
            });
            google.Helper.Launcher = helpers;
            var media = new GoogleMediaBackend(google, tokens, disk);

            await SaveSessionAsync(google, protector);
            await google.DiscoverAsync();
            var helper1 = helpers.Started[^1];
            var now = DateTimeOffset.UtcNow;

            // Queue two warms on helper 1: first-photo blocks the single warm worker (and also tests no media_relearn on media_unavailable),
            // while queued-photo waits behind it.
            helper1.Emit("message", new
            {
                id = "m-first", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "first-photo", name = "1.jpg", mime = "image/jpeg", size = 3, width = 10, height = 10, thumbnail = false, fullSize = true } },
            });
            helper1.Emit("message", new
            {
                id = "m-queued", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "queued-photo", name = "2.jpg", mime = "image/jpeg", size = 3, width = 10, height = 10, thumbnail = false, fullSize = true } },
            });
            await Within(firstReadStarted.Task);

            // Helper 1 goes down and is replaced by helper 2 while queued-photo is still waiting.
            google.Helper.MarkDown();
            await google.DiscoverAsync();
            Check(helpers.Started.Count == 2, "replacement helper started");
            releaseFirstRead.TrySetResult();
            await Task.Delay(120);

            Check(Volatile.Read(ref helper2Reads) == 0, "queued warm from old helper must not read through replacement helper");
            Check(Volatile.Read(ref relearnCalls) == 0, "background warm must not invoke ui.mediaRelearn");
            Check(media.HeldImages.Count == 0, "dropped warm must not populate cache");

            // A warm queued when helper 2 goes down must NOT trigger a third helper reconnect.
            var helper2 = helpers.Started[^1];
            google.Helper.MarkDown();
            helper2.Emit("message", new
            {
                id = "m-offline", chatId = "c1", sender = "p1", text = "", at = now, status = "INCOMING_COMPLETE",
                media = new[] { new { id = "offline-photo", name = "3.jpg", mime = "image/jpeg", size = 3, width = 10, height = 10, thumbnail = false, fullSize = true } },
            });
            await Task.Delay(120);
            Check(helpers.Started.Count == 2, "background warm must not trigger reconnect when helper is down");

            await google.StopAsync();
            Console.WriteLine("PASS Queued Google live warm is bound to its reporting helper and never reconnects, reads a replacement helper, or triggers media_relearn");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task FullSizeDiagnosticEventLogsOutcomeAndElapsedTimeAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "messages-google-fullsize-log-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var protector = new StateImportChecks.Protector();
            var slot = new ProviderAccountSlot(null, root);
            var tokens = new FakeTokens("diag-profile");
            using var google = new GoogleMessagesBackend(new GoogleArchive(new MessageArchive(Path.Combine(root, "archive.db"), protector)), tokens,
                new PrivateState(new SqlitePrivateStateStore(Path.Combine(root, "state.db"), protector), tokens), protector, slot)
            { HistoryIndexingEnabled = false, ReconnectPause = Quick.Resync };
            var helpers = new FakeHelper((method, _, _) =>
            {
                if (method == "hello") return Task.FromResult<object?>(new { protocol = 7 });
                if (method == "ui.chatList") return Task.FromResult<object?>(Array.Empty<object>());
                return Task.FromResult<object?>(new { });
            });
            google.Helper.Launcher = helpers;

            await SaveSessionAsync(google, protector);
            await google.DiscoverAsync();
            var helper = helpers.Started[^1];

            helper.Emit("fullsize", new { outcome = "direct", ms = 42 });
            helper.Emit("fullsize", new { outcome = "failed", ms = 123, status = 503 });
            helper.Emit("fullsize", new { outcome = "secret body +15551234567", ms = -5, status = 9999 });
            await Task.Delay(50);
            GoogleMessagesLog.Flush();

            var logPath = AppPaths.Combine("GoogleMessages", Diagnostics.ProviderLogFile);
            Check(File.Exists(logPath), "GoogleMessages provider log exists");
            var lines = File.ReadAllLines(logPath);
            Check(lines.Any(line => line.EndsWith(" fullsize outcome=direct ms=42", StringComparison.Ordinal)), "direct fullsize line logged with elapsed ms");
            Check(lines.Any(line => line.EndsWith(" fullsize outcome=failed ms=123 status=503", StringComparison.Ordinal)), "failed fullsize line logged with ms and status");
            Check(lines.Any(line => line.EndsWith(" fullsize outcome=other ms=0", StringComparison.Ordinal)), "unsafe outcome sanitized to other");
            Check(!lines.Any(line => line.Contains("15551234567", StringComparison.Ordinal) || line.Contains("secret", StringComparison.Ordinal)), "no raw text leaked to log");

            await google.StopAsync();
            Console.WriteLine("PASS Full-size helper diagnostic events log sanitized outcome, elapsed ms, and HTTP status");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task SaveSessionAsync(GoogleMessagesBackend google, IStateProtector protector)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(google.Files.SessionFile)!);
        await File.WriteAllBytesAsync(google.Files.SessionFile, await protector.ProtectAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(GoogleAccountRig.Session))));
    }

    private static void Check(bool value, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at GoogleMediaWarmChecks.cs:{line} {what}");
    }
}
