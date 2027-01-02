using System.Runtime.CompilerServices;
using MessageLink.App.Services.Messenger;
using System.Text.RegularExpressions;
using MessageLink.Core.Messaging;
using MessageLink.Storage;
using MessageLink.Protocol;

// One download for everyone who wants a photo, video or recording at once (MediaDownloads), asked as the server asks:
// through the media router, over the real backends of Google Messages, Messenger, Google Voice and Instagram. Their
// helpers are stand-ins which count what is asked of them, and the files are made up (MediaDownloadRig). Instagram's
// downloads stop with their last reader where the others' may finish. How many downloads a service is asked for is
// counted by its reads from the start of a file.
internal static class MediaDownloadChecks
{
    private static byte[] File => MediaDownloadRig.File;

    public static async Task RunAsync()
    {
        await EachAsync(TwoReadersOneDownloadAsync, "PASS Two devices reading one file at once cause one download, and each gets the whole file, for Google Messages, Messenger, Google Voice and Instagram");
        foreach (var service in new[] { "google", "messenger", "voice" }) await LeavingAndComingBackAsync(service);
        Console.WriteLine("PASS Leaving during a Google Messages, Messenger or Google Voice download does not start it again on coming back, and adds no request");
        await EachAsync(SharedFailureAsync, "PASS A shared download that fails tells everyone waiting, is not kept, and the next read asks again");
        await EachAsync(ProfileSwitchAsync, "PASS After a switch of profile nobody is given, and nothing is kept from, a download the last one began");
        await EachAsync(HelperGoneAsync, "PASS A helper that stops during a download fails it, keeps nothing, and the next read is whole");
        foreach (var service in new[] { "google", "messenger", "voice" }) await AnsweredBeforeSavedAsync(service);
        Console.WriteLine("PASS A Google Messages, Messenger or Google Voice photo is answered before it is saved, and whether or not it can be");
        await InstagramSavedBeforeAnsweredAsync();
        await SmallReadDuringLargeSaveAsync();
        await LeftDownloadsAreBoundedAsync();
        await LeftDownloadGivesUpItsPlaceAsync();
        await LeftBeforeItBeganAsync();
        await LeftBeforeItIsRenewedAsync();
        await PreparedAheadAsync();
        await ExpiringPhotoIsNeverKeptAsync();
        await LateLimitRemovesTheCopyAsync();
        await ExpiringPhotoIsNotSavedWithItsMessageAsync();
        await ALimitThatLeavesCopiesStopsNewOnesAsync();
        await AFailedRemovalIsTriedAgainAsync();
        await CompletedOriginalsAsync();
        await ClientCompletionAsync();
        await EndDuringWriteAsync();
        await OriginalRefusalsAsync();
        await InstagramStopsWithItsReadersAsync();
        await InstagramReadsDoNotWaitForEachOtherAsync();
        await InstagramClipPreparedAheadAsync();
        await GooglePreviewNeverKeptAsync();
        await GoogleMemoryKeepsTheRecentAsync();
        await JoinedWarmGetsItsOwnReadAsync();
        await LineForEachItemAsync();
    }

    private static async Task EachAsync(Func<string, Task> check, string passed)
    {
        foreach (var service in new[] { "google", "messenger", "voice", "instagram" }) await check(service);
        Console.WriteLine(passed);
    }

    // Both at once, then both again with one leaving half way.
    private static async Task TwoReadersOneDownloadAsync(string service)
    {
        await using var rig = await MediaDownloadRig.StartAsync(service);
        foreach (var name in new[] { "both", "oneleaves" })
        {
            var held = rig.Helper.HoldAt(name, 4);
            var photo = rig.Photo(name);
            using var leaving = new CancellationTokenSource();
            var first = rig.Media.ReadImageAsync(photo, leaving.Token);
            await Within(held.Reached);
            var second = rig.Media.ReadImageAsync(photo);
            if (name == "oneleaves")
            {
                // Nothing may be held for nobody here, so one taken for left is stopped at once.
                rig.Downloads.LeftBytes = 0;
                leaving.Cancel();
                await Cancelled(first);
            }
            held.Release();
            Check((await Within(second)).SequenceEqual(File) && (name == "oneleaves" || (await Within(first)).SequenceEqual(File)), service, "a reader did not get the whole file");
            Check(rig.Helper.Downloads(name) == 1, service, $"{rig.Helper.Downloads(name)} downloads for two readers at once");
        }
    }

    // Left half way, then come back to: during the download, and once it has finished with nobody there.
    private static async Task LeavingAndComingBackAsync(string service)
    {
        await using var rig = await MediaDownloadRig.StartAsync(service);
        foreach (var name in new[] { "during", "after" })
        {
            var held = rig.Helper.HoldAt(name, 4);
            await LeaveAsync(rig, name, held);
            if (name == "after")
            {
                held.Release();
                await rig.IdleAsync();
            }
            var back = rig.Media.ReadImageAsync(rig.Photo(name));
            held.Release();
            Check((await Within(back)).SequenceEqual(File), service, "coming back did not get the whole file");
            Check(rig.Helper.Downloads(name) == 1, service, $"{rig.Helper.Downloads(name)} downloads for leaving and coming back {name} it");
        }
    }

    private static async Task SharedFailureAsync(string service)
    {
        await using var rig = await MediaDownloadRig.StartAsync(service);
        var held = rig.Helper.HoldAt("broken", 4);
        var photo = rig.Photo("broken");
        var readers = new[] { rig.Media.ReadImageAsync(photo), rig.Media.ReadImageAsync(photo) };
        await Within(held.Reached);
        held.Fail("download_failed");
        foreach (var reader in readers) Check(await FailureOf(reader) is not (null or OperationCanceledException), service, "a reader was not told of the failure");
        Check(rig.Helper.Downloads("broken") == 1 && !await rig.HeldAsync(photo), service, "a failed download was repeated or kept");
        Check((await Within(rig.Media.ReadImageAsync(photo))).SequenceEqual(File) && rig.Helper.Downloads("broken") == 2, service, "the next read did not ask again");
    }

    // The profile everything is kept under changes while one downloads: with its reader there, and after it left.
    private static async Task ProfileSwitchAsync(string service)
    {
        foreach (var left in new[] { false, true })
        {
            await using var rig = await MediaDownloadRig.StartAsync(service);
            // At its last chunk, so what is released then is the last profile's file whole.
            var held = rig.Helper.HoldAt("switched", 8);
            var photo = rig.Photo("switched");
            using var leaving = new CancellationTokenSource();
            var before = rig.Media.ReadImageAsync(photo, leaving.Token);
            await Within(held.Reached);
            if (left) { leaving.Cancel(); await Cancelled(before); }
            rig.Tokens.Value = "another-profile";
            rig.Helper.Files["switched"] = [9, 9, 9];
            var after = await Within(rig.Media.ReadImageAsync(photo));
            Check(after.SequenceEqual(new byte[] { 9, 9, 9 }) && rig.Helper.Downloads("switched") == 2, service, "the new profile was given the last one's download");
            held.Release();
            if (!left) Check(await FailureOf(before) is OperationCanceledException, service, "the last profile's reader was given bytes after the switch");
            await rig.IdleAsync();
            Check(!await rig.HeldAsync(photo), service, "a download outlived its profile and was kept");
        }
    }

    // The helper stops half way, with its reader there and after it left: nothing of that download is kept, or finished
    // by another helper.
    private static async Task HelperGoneAsync(string service)
    {
        foreach (var left in new[] { false, true })
        {
            await using var rig = await MediaDownloadRig.StartAsync(service);
            var held = rig.Helper.HoldAt("stopped", 4);
            var photo = rig.Photo("stopped");
            using var leaving = new CancellationTokenSource();
            var reading = rig.Media.ReadImageAsync(photo, leaving.Token);
            await Within(held.Reached);
            if (left) { leaving.Cancel(); await Cancelled(reading); }
            await rig.StopHelperAsync();
            if (!left) Check(await FailureOf(reading) is not null, service, "a read outlived its helper");
            await rig.IdleAsync();
            Check(!await rig.HeldAsync(photo), service, "part of a file was kept");
            held.Release();
            await rig.ConnectAsync();
            Check((await Within(rig.Media.ReadImageAsync(photo))).SequenceEqual(File), service, "the next helper's read was not whole");
        }
    }

    // The picture is drawn while its save is held, and again from the same bytes; and when the save cannot be made.
    private static async Task AnsweredBeforeSavedAsync(string service)
    {
        var protector = new SavingProtector();
        await using var rig = await MediaDownloadRig.StartAsync(service, protector);
        var photo = rig.Photo("slow");
        protector.Hold();
        var first = rig.Media.ReadImageAsync(photo);
        await Within(protector.Reached);
        Check((await Within(first)).SequenceEqual(File) && !await rig.HeldAsync(photo), service, "the answer waited for the save");
        Check((await Within(rig.Media.ReadImageAsync(photo))).SequenceEqual(File) && rig.Helper.Downloads("slow") == 1, service, "a read during the save downloaded again");
        protector.Release();
        await rig.IdleAsync();
        Check(await rig.HeldAsync(photo), service, "the photo was not kept");

        protector.Failing = true;
        Check((await Within(rig.Media.ReadImageAsync(rig.Photo("unsaved")))).SequenceEqual(File), service, "a save that failed failed the read");
        await rig.IdleAsync();
        Check(rig.Lines.Last().Contains(" outcome=ok ", StringComparison.Ordinal) && rig.Lines.Last().Contains(" kept=no ", StringComparison.Ordinal), service, "the line for a save that failed");
    }

    // Whoever prepares one after another asks for the next only once this one is kept, so Instagram is asked no sooner and
    // files do not pile up behind a slow disk. A reader arriving meanwhile shares it; when all have left, so has the save.
    private static async Task InstagramSavedBeforeAnsweredAsync()
    {
        var protector = new SavingProtector();
        await using var rig = await MediaDownloadRig.StartAsync("instagram", protector);
        var clip = rig.Clip("slow");
        protector.Hold();
        var preparing = rig.Media.PrepareClipAsync(clip, 100);
        await Within(protector.Reached);
        var playing = rig.CopyAsync(clip);
        await Task.Delay(50);
        Check(!preparing.IsCompleted && !playing.IsCompleted && rig.Helper.Downloads("slow") == 1, "instagram", "a clip was answered before it was saved, or asked for twice");
        protector.Release();
        Check(await Within(preparing) && (await playing).SequenceEqual(File) && await rig.HeldAsync(clip), "instagram", "the clip was not kept");
        await rig.IdleAsync();

        var left = new SavingProtector();
        await using var leaving = await MediaDownloadRig.StartAsync("instagram", left);
        left.Hold();
        using var reader = new CancellationTokenSource();
        var reading = leaving.Media.ReadImageAsync(leaving.Photo("left"), reader.Token);
        await Within(left.Reached);
        reader.Cancel();
        await Cancelled(reading);
        left.Release();
        await leaving.IdleAsync();
        Check(!await leaving.HeldAsync(leaving.Photo("left")), "instagram", "a save nobody waited for went on");

        left.Failing = true;
        Check((await Within(leaving.Media.ReadImageAsync(leaving.Photo("unsaved")))).SequenceEqual(File), "instagram", "a save that failed failed the read");
        Console.WriteLine("PASS An Instagram photo or clip is saved before it is answered, and its save ends with its last reader");
    }

    // Counted rather than timed: while the large file is being written, the small picture is read over and over. Behind
    // one gate at most one of those reads ends before the write does.
    private static async Task SmallReadDuringLargeSaveAsync()
    {
        using var scratch = new ScratchFolder();
        var protector = new SavingProtector();
        var disk = new MediaDiskCache(scratch.PathOf("media.db"), protector);
        await disk.WriteAsync("p", "small", new byte[100 * 1024], TimeSpan.FromDays(1));
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        protector.Sealed = () => writing.TrySetResult();
        var save = Task.Run(() => disk.WriteAsync("p", "large", new byte[99 * 1024 * 1024], TimeSpan.FromDays(1)));
        await Within(writing.Task);
        var reads = 0;
        while (!save.IsCompleted)
        {
            Check((await disk.ReadAsync("p", "small"))?.Length == 100 * 1024, "cache", "the small picture");
            if (!save.IsCompleted) reads++;
        }
        await save;
        Check(reads >= 3, "cache", $"only {reads} small reads ended while a 99 MB file was being saved");
        Check((await disk.ReadAsync("p", "large"))?.Length == 99 * 1024 * 1024, "cache", "the large file");
        Check(!System.IO.File.Exists(scratch.PathOf("media.db-wal")), "cache", "the log outlived its last connection");
        Console.WriteLine("PASS A small cached picture is read while a 99 MB file is being saved");
    }

    // What nobody waits for stops: past its time, and past the memory all of them may hold together.
    private static async Task LeftDownloadsAreBoundedAsync()
    {
        await using (var rig = await MediaDownloadRig.StartAsync("messenger"))
        {
            rig.Downloads.LeftFor = TimeSpan.FromMilliseconds(40);
            var held = rig.Helper.HoldAt("late", 4);
            await LeaveAsync(rig, "late", held);
            await rig.IdleAsync();
            held.Release();
            Check(!await rig.HeldAsync(rig.Photo("late")) && rig.Helper.Reads("late") == 2, "messenger", "a download outlived its time");
            Check((await Within(rig.Media.ReadImageAsync(rig.Photo("late")))).SequenceEqual(File) && rig.Helper.Downloads("late") == 2, "messenger", "the next read after one was stopped");
        }
        await using (var rig = await MediaDownloadRig.StartAsync("messenger"))
        {
            // Each has four bytes when it is left. Together they pass seven, so the one left longest goes; the other
            // passes it alone with its next four.
            rig.Downloads.LeftBytes = 7;
            var (older, newer) = (rig.Helper.HoldAt("older", 4), rig.Helper.HoldAt("newer", 4));
            await LeaveAsync(rig, "older", older);
            await LeaveAsync(rig, "newer", newer);
            await Until(() => rig.Downloads.InProgress == 1, "the older one stopping");
            newer.Release();
            await rig.IdleAsync();
            Check(rig.Helper.Reads("older") == 2 && rig.Helper.Reads("newer") == 2 && !await rig.HeldAsync(rig.Photo("newer")), "messenger", "downloads nobody waits for held more than they may");
        }
        Console.WriteLine("PASS Downloads nobody waits for stop past their time and past the memory they may hold together");
    }

    // Four at once, all left: a fifth somebody wants takes the place of the one left longest. One that never had a place
    // asks for nothing.
    private static async Task LeftDownloadGivesUpItsPlaceAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("messenger");
        var busy = new List<(MediaDownloadHelper.Held Held, Task Reading, CancellationTokenSource Leaving)>();
        for (var n = 0; n < 4; n++)
        {
            var held = rig.Helper.HoldAt("busy" + n, 4);
            var leaving = new CancellationTokenSource();
            busy.Add((held, rig.Media.ReadImageAsync(rig.Photo("busy" + n), leaving.Token), leaving));
            await Within(held.Reached);
        }
        using var bored = new CancellationTokenSource();
        var queued = rig.Media.ReadImageAsync(rig.Photo("queued"), bored.Token);
        await Until(() => rig.Downloads.WaitingForAPlace == 1, "the fifth waiting for a place");
        bored.Cancel();
        await Cancelled(queued);
        await Until(() => rig.Downloads.WaitingForAPlace == 0, "the fifth leaving the queue");
        foreach (var (_, reading, leaving) in busy) { leaving.Cancel(); await Cancelled(reading); leaving.Dispose(); }
        Check((await Within(rig.Media.ReadImageAsync(rig.Photo("wanted")))).SequenceEqual(File), "messenger", "a wanted photo waited for downloads nobody wants");
        foreach (var (held, _, _) in busy) held.Release();
        await rig.IdleAsync();
        Check(!await rig.HeldAsync(rig.Photo("busy0")) && await rig.HeldAsync(rig.Photo("busy1")) && await rig.HeldAsync(rig.Photo("busy3")), "messenger", "the one left longest was not the one to go");
        Check(rig.Helper.Downloads("queued") == 0, "messenger", "a photo nobody waited for any more was asked for");
        Console.WriteLine("PASS A download somebody wants takes the place of the one left longest, and one left before its turn asks for nothing");
    }

    // Left while its place on disk is still being looked at, a photo is not downloaded for nobody. The copy kept here
    // cannot be opened, so that look ends in a download unless it was left.
    private static async Task LeftBeforeItBeganAsync()
    {
        var protector = new SavingProtector();
        await using var rig = await MediaDownloadRig.StartAsync("messenger", protector);
        var photo = rig.Photo("unread");
        await Within(rig.Media.ReadImageAsync(photo));
        await rig.IdleAsync();
        var (looking, look) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        protector.Opening = async () => { looking.TrySetResult(); await look.Task; throw new IOException("It cannot be opened."); };
        using var leaving = new CancellationTokenSource();
        var reading = rig.Media.ReadImageAsync(photo, leaving.Token);
        await Within(looking.Task);
        leaving.Cancel();
        await Cancelled(reading);
        look.TrySetResult();
        await rig.IdleAsync();
        Check(rig.Helper.Downloads("unread") == 1, "messenger", "a photo left before its download began was asked for");
        Check((await Within(rig.Media.ReadImageAsync(photo))).SequenceEqual(File) && rig.Helper.Downloads("unread") == 2, "messenger", "a kept copy that cannot be opened was not downloaded again");
        Console.WriteLine("PASS A photo left before its download began is not asked for");
    }

    // A Messenger photo's saved address can have run out, and a new one costs a request for its conversation's history:
    // made for somebody waiting, as before, and never for somebody who has left.
    private static async Task LeftBeforeItIsRenewedAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("messenger");
        Check((await Within(rig.Media.ReadImageAsync(rig.Photo("expired")))).SequenceEqual(File) && rig.Helper.Renewals("expired") == 1, "messenger", "a photo somebody waits for was not renewed once");
        var held = rig.Helper.HoldAt("left-expired", 0);
        await LeaveAsync(rig, "left-expired", held);
        held.Release();
        await rig.IdleAsync();
        Check(rig.Helper.Renewals("left-expired") == 0 && rig.Helper.Downloads("left-expired") == 1, "messenger", "a photo nobody waits for was renewed");
        Check((await Within(rig.Media.ReadImageAsync(rig.Photo("left-expired")))).SequenceEqual(File) && rig.Helper.Renewals("left-expired") == 1, "messenger", "coming back did not renew it");

        // Left once the helper has been told to renew it, while that waits its turn.
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Helper.Renewing = async token => { waiting.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, token); };
        using var leaving = new CancellationTokenSource();
        var reading = rig.Media.ReadImageAsync(rig.Photo("late-expired"), leaving.Token);
        await Within(waiting.Task);
        leaving.Cancel();
        await Cancelled(reading);
        await rig.IdleAsync();
        Check(rig.Helper.Renewals("late-expired") == 0, "messenger", "a renewal went on for nobody");
        Console.WriteLine("PASS Facebook is asked for a new address only while somebody waits for the photo");
    }

    // A clip prepared ahead stops when its preparing does, and at its limit; a person who joins it lifts the limit.
    private static async Task PreparedAheadAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("messenger");
        var left = rig.Helper.HoldAt("ahead", 4);
        using var stopping = new CancellationTokenSource();
        var preparing = rig.Media.PrepareClipAsync(rig.Clip("ahead"), 100, stopping.Token);
        await Within(left.Reached);
        stopping.Cancel();
        await Cancelled(preparing);
        await rig.IdleAsync();
        left.Release();
        Check(rig.Helper.Reads("ahead") == 2 && !await rig.HeldAsync(rig.Clip("ahead")), "messenger", "a clip nobody asked for went on downloading");

        Check(await FailureOf(rig.Media.PrepareClipAsync(rig.Clip("big"), 6)) is IOException && !await rig.HeldAsync(rig.Clip("big")), "messenger", "a clip past its limit was prepared");

        var joined = rig.Helper.HoldAt("joined", 4);
        var ahead = rig.Media.PrepareClipAsync(rig.Clip("joined"), 6);
        await Within(joined.Reached);
        var playing = rig.CopyAsync(rig.Clip("joined"));
        joined.Release();
        Check((await playing).SequenceEqual(File) && await Within(ahead) && rig.Helper.Downloads("joined") == 1, "messenger", "a person was held to the limit of what was being prepared");
        Console.WriteLine("PASS What is prepared ahead stops with its preparing and at its limit, unless a person joined it");
    }

    // Viewed each time it is opened, never kept, and never downloaded for nobody.
    private static async Task ExpiringPhotoIsNeverKeptAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("messenger");
        var photo = rig.Photo("vanishing") with { SourceUrl = "messenger-media:vanishing:preview" };
        foreach (var inline in new[] { true, false })
            for (var opened = 1; opened <= 2; opened++)
            {
                Check((await Within(rig.Media.ReadImageAsync(photo, inline: inline))).SequenceEqual(File), "messenger", "an expiring photo could not be viewed");
                await rig.IdleAsync();
                Check(rig.Helper.Downloads(inline ? "vanishing:preview" : "vanishing") == opened, "messenger", "an expiring photo was answered from the server's own copy");
            }
        Check(!await rig.HeldAsync(rig.Photo("vanishing")) && !await rig.HeldAsync(rig.Photo("vanishing:preview")), "messenger", "an expiring photo was kept");

        for (var time = 0; time < 2; time++)
            Check(await Within(rig.Media.PrepareImageAsync(rig.Photo("vanishing-ahead"))) is null, "messenger", "an expiring photo was prepared");
        Check(rig.Helper.Reads("vanishing-ahead") == 2 && !await rig.HeldAsync(rig.Photo("vanishing-ahead")), "messenger", "an expiring photo went past the helper's refusal");

        // Somebody who opens it while it is being prepared gets a read of their own.
        var held = rig.Helper.HoldAt("arriving", 0);
        var preparing = rig.Media.PrepareImageAsync(rig.Photo("arriving"));
        await Within(held.Reached);
        var reading = rig.Media.ReadImageAsync(rig.Photo("arriving"));
        held.Fail("media_expiring");
        Check((await Within(reading)).SequenceEqual(File) && await Within(preparing) is null, "messenger", "a person was given the refusal of what was being prepared");
        Console.WriteLine("PASS A Messenger photo that vanishes opens each time it is asked for, is never kept and is never prepared ahead");
    }

    // The limit can come after the photo: once it is saved, while it is on its way, and as it is being written.
    private static async Task LateLimitRemovesTheCopyAsync()
    {
        var sealing = new SavingProtector();
        await using var rig = await MediaDownloadRig.StartAsync("messenger", sealing);
        foreach (var name in new[] { "saved", "other" }) await Within(rig.Media.ReadImageAsync(rig.Photo(name)));
        await rig.IdleAsync();
        var (secondKey, expireSecond) = rig.SecondMessenger();
        foreach (var key in new[] { secondKey, rig.ClipKey("saved"), rig.ClipKey("other") })
            await rig.Disk.WriteAsync(MediaDownloadRig.Profile, key, File, TimeSpan.FromDays(1));
        rig.Expire("saved", "never-seen");
        await Until(async () => !await rig.HeldAsync(rig.Photo("saved")), "the saved copy going");
        Check(!await rig.Disk.HoldsAsync(MediaDownloadRig.Profile, rig.ClipKey("saved")) && await rig.Disk.HoldsAsync(MediaDownloadRig.Profile, rig.ClipKey("other")),
            "messenger", "a GIF's clip stayed, or another's went");
        Check(await rig.HeldAsync(rig.Photo("other")) && await rig.Disk.HoldsAsync(MediaDownloadRig.Profile, secondKey), "messenger", "another photo's copy went with it");
        expireSecond("saved");
        await Until(async () => !await rig.Disk.HoldsAsync(MediaDownloadRig.Profile, secondKey), "the second account's copy going");

        var arriving = rig.Helper.HoldAt("arriving", 4);
        var reading = rig.Media.ReadImageAsync(rig.Photo("arriving"));
        await Within(arriving.Reached);
        rig.Expire("arriving");
        arriving.Release();
        Check((await Within(reading)).SequenceEqual(File), "messenger", "the limit took a photo from who was opening it");
        await rig.IdleAsync();
        Check(!await rig.HeldAsync(rig.Photo("arriving")), "messenger", "a photo limited on its way was kept");

        sealing.Hold();
        await Within(rig.Media.ReadImageAsync(rig.Photo("writing")));
        await Within(sealing.Reached);
        rig.Expire("writing");
        sealing.Release();
        await rig.IdleAsync();
        Check(!await rig.HeldAsync(rig.Photo("writing")), "messenger", "a photo limited as it was written was kept");

        // Said for the copy there was. What is opened afterwards is the helper's to refuse.
        await Within(rig.Media.ReadImageAsync(rig.Photo("saved")));
        await rig.IdleAsync();
        Check(rig.Helper.Downloads("saved") == 2, "messenger", "a removed photo was answered from a copy");
        Console.WriteLine("PASS A Messenger photo found to vanish after it was saved, or while it is, leaves no copy, and other photos and accounts keep theirs");
    }

    // Saving a message keeps a photo apart from the cache, through the router a person's read uses.
    private static async Task ExpiringPhotoIsNotSavedWithItsMessageAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("messenger");
        await SaveAsync(rig, "m1", "vanishing", "lasting", "late");
        Check(!await rig.Saved.HoldsAsync(rig.Photo("vanishing")), "messenger", "an expiring photo was saved with its message");
        Check((await rig.Saved.ReadAsync(rig.Photo("lasting")))?.SequenceEqual(File) == true && await rig.Saved.HoldsAsync(rig.Photo("late")), "messenger", "an ordinary photo was not saved");

        rig.Expire("late");
        await Until(async () => !await rig.Saved.HoldsAsync(rig.Photo("late")), "the saved message's copy going");
        Check(await rig.Saved.HoldsAsync(rig.Photo("lasting")), "messenger", "another photo went with it");

        // Limited on its way: who reads it to keep it is told, and nothing stands in for it.
        var arriving = rig.Helper.HoldAt("arriving", 4);
        var reading = rig.Media.ReadToKeepAsync(rig.Photo("arriving"), default);
        await Within(arriving.Reached);
        rig.Expire("arriving");
        arriving.Release();
        Check(await Within(reading) is null, "messenger", "a photo limited on its way was given to be kept");
        Console.WriteLine("PASS A Messenger photo that vanishes is not saved with its message, and a copy saved before that was known goes");
    }

    // Until the helper also has copies removed, its word stops new ones: of a photo in the cache already, which is answered
    // without asking the helper, and of one on its way.
    private static async Task ALimitThatLeavesCopiesStopsNewOnesAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("messenger");
        await SaveAsync(rig, "m1", "saved");
        foreach (var name in new[] { "cached", "other" }) await Within(rig.Media.ReadImageAsync(rig.Photo(name)));
        await rig.IdleAsync();
        var arriving = rig.Helper.HoldAt("arriving", 4);
        var reading = rig.Media.ReadImageAsync(rig.Photo("arriving"));
        await Within(arriving.Reached);
        rig.Limit("saved", "cached", "arriving");
        arriving.Release();
        Check((await Within(reading)).SequenceEqual(File), "messenger", "the limit took a photo from who was opening it");
        await rig.IdleAsync();
        Check(!await rig.HeldAsync(rig.Photo("arriving")), "messenger", "a photo limited on its way was kept");

        await SaveAsync(rig, "m2", "cached", "other");
        Check(!await rig.Saved.HoldsAsync(rig.Photo("cached")) && await rig.Saved.HoldsAsync(rig.Photo("other")), "messenger", "the cached copy of a limited photo was saved with its message");
        Check(await rig.HeldAsync(rig.Photo("cached")) && await rig.Saved.HoldsAsync(rig.Photo("saved")), "messenger", "a copy from before the limit went");
        Check(!rig.Saved.Expires(MessageLink.Presentation.Services.SavedPhotos.PhotoKey(rig.Photo("saved"))), "messenger", "a backup would leave out the saved copy that stays");
        Console.WriteLine("PASS A Messenger photo limited after it was cached or saved keeps those copies and gains no new one");
    }

    private static Task SaveAsync(MediaDownloadRig rig, string message, params string[] photos)
    {
        rig.Saved.Keep(new("scope", new("messenger:1", "account", "Synthetic", "Network", "single",
            DateTimeOffset.UtcNow, 0, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 1),
            new(message, "messenger:1", "sender", "Sender", DateTimeOffset.UtcNow, message, null, "text", false, false, false, null, null,
                [.. photos.Select(rig.Photo)], [], new(null, null, null, null, new Dictionary<string, bool?>())), DateTimeOffset.UtcNow));
        return Within(rig.Saved.WhenIdleAsync());
    }

    // The helper names an expiring photo once in its run, so a place that can't let go of it then is asked until it does.
    private static async Task AFailedRemovalIsTriedAgainAsync()
    {
        var pause = MessengerBackend.ForgetRetry;
        MessengerBackend.ForgetRetry = TimeSpan.FromMilliseconds(5);
        try
        {
            await using var rig = await MediaDownloadRig.StartAsync("messenger");
            await SaveAsync(rig, "m1", "kept");
            await Within(rig.Media.ReadImageAsync(rig.Photo("cached")));
            await rig.IdleAsync();
            void Sql(string text)
            {
                using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={rig.SavedFile};Pooling=False");
                connection.Open();
                using var command = connection.CreateCommand(); command.CommandText = text; command.ExecuteNonQuery();
            }
            Sql("CREATE TRIGGER stuck BEFORE DELETE ON refs BEGIN SELECT RAISE(ABORT, 'synthetic'); END");
            var token = rig.Tokens.Value;
            rig.Tokens.Value = null;
            rig.Expire("kept", "cached");
            await Task.Delay(100);
            rig.Tokens.Value = token;
            Check(await rig.Saved.HoldsAsync(rig.Photo("kept")), "messenger", "the removal did not fail");
            Check(rig.Saved.Expires(MessageLink.Presentation.Services.SavedPhotos.PhotoKey(rig.Photo("kept"))) && !rig.Saved.Expires(MessageLink.Presentation.Services.SavedPhotos.PhotoKey(rig.Photo("other"))),
                "messenger", "what a backup leaves out is not what expires");
            await Until(async () => !await rig.HeldAsync(rig.Photo("cached")), "the cached copy going once it could");
            Sql("DROP TRIGGER stuck");
            await Until(async () => !await rig.Saved.HoldsAsync(rig.Photo("kept")), "the saved message's copy going once it could");
        }
        finally { MessengerBackend.ForgetRetry = pause; }
        Console.WriteLine("PASS Removing the copies of a Messenger photo that vanishes is tried again until the cache and the saved messages let go of it");
    }

    // A separate connection for each play, including the acknowledgement after the destination write.
    private static async Task<byte[]> OpenAsync(MediaDownloadRig rig, MessageAttachment item, Stream? destination = null, CancellationToken token = default)
    {
        using var connection = ProtocolRig.Start(new ProtocolServices(Media: rig.Media, Attachments: rig.Media), "0.0.0-test");
        using var bytes = new MemoryStream();
        await Within(MediaTransfer.CopyAsync(connection.Client, item, destination ?? bytes, token));
        return bytes.ToArray();
    }

    private static async Task EndDuringWriteAsync()
    {
        foreach (var service in new[] { "messenger", "instagram", "voice" })
        {
            var protector = new SavingProtector();
            await using var rig = await MediaDownloadRig.StartAsync(service, protector);
            await OpenAsync(rig, rig.Video("movie"));
            protector.Hold();
            var saving = OpenAsync(rig, rig.Video("movie-next"));
            await Within(protector.Reached);
            try { await Within(rig.SignOutAsync()); }
            finally { protector.Release(); }
            Check((await saving).SequenceEqual(File), service, "a sign-out during caching broke a finished copy");
            Check((await rig.Disk.Videos.ClearAsync()).Entries == 0, service, "sign-out left a completed or pending video");
        }
        Console.WriteLine("PASS Sign-out removes completed videos and stops a protected write on Messenger, Instagram and Voice");
    }

    private static async Task OriginalRefusalsAsync()
    {
        foreach (var service in new[] { "messenger", "instagram", "voice" })
        {
            await using var rig = await MediaDownloadRig.StartAsync(service);
            await rig.Media.ReadImageAsync(rig.Photo("movie"), inline: true);
            await rig.CopyAsync(rig.Clip("movie"));
            await rig.IdleAsync();
            Check(!await rig.HeldAsync(rig.Photo("movie")) && !await rig.HeldAsync(rig.Clip("movie")), service, "a disguised original reached the picture cache");
            await rig.CopyAsync(rig.Video("movie-server"));
            Check((await rig.Disk.Videos.ClearAsync()).Entries == 0, service, "a server-only copy was retained");
            await FailureOf(OpenAsync(rig, rig.Video("movie"), new MemoryStream([], writable: false)));
            Check((await rig.Disk.Videos.ClearAsync()).Entries == 0, service, "a failed copy, clip or picture published an original");

            var held = rig.Helper.HoldAt("movie-left", 4);
            using var leaving = new CancellationTokenSource();
            var playing = OpenAsync(rig, rig.Video("movie-left"), token: leaving.Token);
            await Within(held.Reached);
            leaving.Cancel();
            held.Release();
            await Cancelled(playing);
            await rig.IdleAsync();
            Check((await rig.Disk.Videos.ClearAsync()).Entries == 0, service, "cancelled playback was retained");
        }
        Console.WriteLine("PASS A failed, cancelled or disguised download cannot retain a video");
    }

    private static async Task ClientCompletionAsync()
    {
        foreach (var service in new[] { "messenger", "instagram", "voice" })
        {
            await using var rig = await MediaDownloadRig.StartAsync(service);
            var services = new ProtocolServices(Media: rig.Media, Attachments: rig.Media);
            var clock = new ManualClock(DateTimeOffset.UnixEpoch);
            using var cache = new MediaReadCache(clock);
            using var first = new ProtocolMediaChecks.RawHost(services, cache: cache);
            using var second = new ProtocolMediaChecks.RawHost(services);
            await first.HelloAsync();
            await second.HelloAsync();
            var item = rig.Video("movie");
            if (service == "messenger") item = item with { Type = "file", Name = "notes.pdf", MimeType = "application/pdf" };
            async Task<MediaChunk> Read(ProtocolMediaChecks.RawHost host, int offset)
            {
                var request = new MediaReadParams(item, offset, 4, Save: true);
                var response = await host.AskAsync(ProtocolMethods.MediaRead, request);
                Check(response.Error is null, service, "chunk failed");
                return response.ResultAs<MediaChunk>()!;
            }
            var expired = item with { Id = rig.Video("movie-expired-receipt").Id };
            var offered = (await first.AskAsync(ProtocolMethods.MediaRead, new MediaReadParams(expired, 0, 64, Save: true))).ResultAs<MediaChunk>()!;
            Check(offered.Receipt is not null, service, "missing receipt for a whole file");
            clock.Advance(cache.Lifetime + TimeSpan.FromSeconds(1));
            await first.AskAsync(ProtocolMethods.MediaRead, new MediaReadParams(expired, offered.Total, 0, Save: true, Receipt: offered.Receipt));
            Check((await rig.Media.ReadCachedVideoAsync(expired, 0, 4, default))?.Range is null && rig.Helper.Downloads("movie-expired-receipt") == 1,
                service, "an expired receipt published a file or downloaded it again");
            await Read(first, 0);
            Check((await Read(first, 8)).Receipt is null, service, "receipt with missing middle");
            await rig.IdleAsync();
            Check((await rig.Media.ReadCachedVideoAsync(item, 0, 4, default))?.Range is null, service, "gap counted as complete");
            await Read(first, 4);
            var end = await Read(first, 8);
            Check(end.Receipt is not null, service, "missing completion receipt");
            var confirm = new MediaReadParams(item, end.Total, 0, Save: true, Receipt: end.Receipt);
            await second.AskAsync(ProtocolMethods.MediaRead, confirm);
            Check((await rig.Media.ReadCachedVideoAsync(item, 0, 4, default))?.Range is null, service, "unacknowledged or mismatched completion");
            clock.Advance(cache.FinishedLifetime + TimeSpan.FromSeconds(1)); // The client was still writing.
            Check((await first.AskAsync(ProtocolMethods.MediaRead, confirm)).Error is null, service, "receipt failed");
            await Read(second, 4);
            var hit = await rig.Media.ReadCachedVideoAsync(item, 4, 4, default);
            Check(hit?.Range?.Bytes.SequenceEqual(File[4..8]) == true && rig.Helper.Downloads("movie") == 1, service, "second device fetched again");
        }
        Console.WriteLine("PASS A final chunk alone cannot publish an original. Another device reads a completed download without the provider");
    }

    private static async Task CompletedOriginalsAsync()
    {
        foreach (var service in new[] { "messenger", "instagram", "voice" })
        {
            await using var rig = await MediaDownloadRig.StartAsync(service);
            var movie = rig.Video("movie");
            await OpenAsync(rig, movie);
            await rig.IdleAsync();
            Check((await OpenAsync(rig, movie)).SequenceEqual(File) && rig.Helper.Downloads("movie") == 1 && !await rig.HeldAsync(movie),
                service, "a completed video did not replay from video storage");
            foreach (var id in new[] { "unknown", "restricted", "movie-changing", "movie-missing" })
            {
                await OpenAsync(rig, rig.Video(id));
                await rig.IdleAsync();
                await OpenAsync(rig, rig.Video(id));
                Check(rig.Helper.Downloads(id) == 2 && !await rig.HeldAsync(rig.Video(id)), service, "unconfirmed download kept");
            }
        }
        Console.WriteLine("PASS Messenger, Instagram and Voice keep completed videos only with consistent helper evidence");
    }

    // A photo and a clip: with one of two readers gone the download goes on for the other, and with the last it stops
    // where it was, though nothing else ends its helper call. Nothing of it is kept, and nothing is asked for again
    // until somebody comes back.
    private static async Task InstagramStopsWithItsReadersAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("instagram");
        foreach (var item in new[] { rig.Photo("photo"), rig.Clip("clip") })
        {
            var name = item.IsGif ? "clip" : "photo";
            var held = rig.Helper.HoldAt(name, 4);
            async Task<byte[]> ReadAsync(CancellationToken token)
            {
                if (!item.IsGif) return await rig.Media.ReadImageAsync(item, token);
                using var into = new MemoryStream();
                await rig.Media.CopyToAsync(item, into, token);
                return into.ToArray();
            }
            using CancellationTokenSource one = new(), other = new();
            var first = ReadAsync(one.Token);
            await Within(held.Reached);
            var second = ReadAsync(other.Token);
            one.Cancel();
            await Cancelled(first);
            Check(!second.IsCompleted && rig.Helper.Downloads(name) == 1 && rig.Downloads.InProgress == 1, "instagram", "one reader's leaving stopped the other's, or each had its own");
            other.Cancel();
            await Cancelled(second);
            await rig.IdleAsync();
            Check(rig.Helper.Reads(name) == 2 && !await rig.HeldAsync(item), "instagram", "a download nobody waits for went on");
            held.Release();
            Check((await Within(ReadAsync(default))).SequenceEqual(File) && rig.Helper.Downloads(name) == 2, "instagram", "coming back did not get the whole file");
            await rig.IdleAsync();
            Check((await Within(ReadAsync(default))).SequenceEqual(File) && rig.Helper.Downloads(name) == 2 && await rig.HeldAsync(item), "instagram", "a kept file was asked for again");
        }
        Console.WriteLine("PASS Instagram's photo and clip downloads stop as their last reader leaves, and only a new reader asks again");
    }

    // The helper downloads one at a time and answers what it already holds beside that, so nothing is held back here: not
    // a photo behind other photos, nor one behind a video.
    private static async Task InstagramReadsDoNotWaitForEachOtherAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("instagram");
        var names = Enumerable.Range(0, 8).Select(n => "held" + n).ToArray();
        var held = names.Prepend("movie-held").Select(name => rig.Helper.HoldAt(name, 4)).ToArray();
        var video = OpenAsync(rig, rig.Video("movie-held"));
        var photos = names.Select(name => rig.Media.ReadImageAsync(rig.Photo(name))).ToArray();
        await Within(Task.WhenAll(held.Select(one => one.Reached)));
        Check((await Within(rig.Media.ReadImageAsync(rig.Photo("free")))).SequenceEqual(File) && (await rig.CopyAsync(rig.Clip("loop"))).SequenceEqual(File), "instagram", "a read waited behind other downloads");
        foreach (var one in held) one.Release();
        await Within(Task.WhenAll([video, .. photos]));
        Check(names.All(name => rig.Helper.Downloads(name) == 1), "instagram", "a photo was asked for twice");
        Console.WriteLine("PASS Instagram's reads reach its helper at once, never waiting here behind another download");
    }

    // A clip prepared as it arrives and a person playing it share a download. Its refusal is the answer to
    // both, and Instagram is asked again only when they ask again. A photo is never read ahead.
    private static async Task InstagramClipPreparedAheadAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("instagram");
        var joined = rig.Helper.HoldAt("joined", 4);
        var ahead = rig.Media.PrepareClipAsync(rig.Clip("joined"), 6);
        await Within(joined.Reached);
        var playing = rig.CopyAsync(rig.Clip("joined"));
        await Until(() => rig.Downloads.Readers == 2, "the person asking");
        joined.Release();
        Check((await playing).SequenceEqual(File) && await Within(ahead) && rig.Helper.Downloads("joined") == 1, "instagram", "a clip prepared and played at once was asked for twice");
        await rig.IdleAsync();
        Check(!await Within(rig.Media.PrepareClipAsync(rig.Clip("joined"), 100)) && rig.Helper.Downloads("joined") == 1, "instagram", "a kept clip was prepared again");

        // Refused, whether the preparing still waits or has given up, the person is told so and Instagram is not asked again
        // until they do.
        foreach (var gaveUp in new[] { false, true })
        {
            var name = gaveUp ? "refused-alone" : "refused";
            var refused = rig.Helper.HoldAt(name, 0);
            using var giving = new CancellationTokenSource();
            var preparing = rig.Media.PrepareClipAsync(rig.Clip(name), 100, giving.Token);
            await Within(refused.Reached);
            var wanting = rig.CopyAsync(rig.Clip(name));
            await Until(() => rig.Downloads.Readers == 2, "the person asking");
            if (gaveUp)
            {
                giving.Cancel();
                await Cancelled(preparing);
            }
            refused.Fail("media_unavailable");
            if (!gaveUp) Check(await FailureOf(preparing) is InvalidOperationException, "instagram", "the refusal was not the preparing's answer");
            Check(await FailureOf(wanting) is InvalidOperationException { Message: "media_unavailable" }, "instagram", "the refusal was not the person's answer");
            await rig.IdleAsync();
            Check(rig.Helper.Downloads(name) == 1, "instagram", $"{rig.Helper.Downloads(name)} requests, gave up {gaveUp}");
            Check((await rig.CopyAsync(rig.Clip(name))).SequenceEqual(File) && rig.Helper.Downloads(name) == 2, "instagram", "asking again did not ask Instagram once more");
        }

        // A person who came and went leaves the preparing's own limit behind.
        var passing = rig.Helper.HoldAt("passing", 4);
        var limited = rig.Media.PrepareClipAsync(rig.Clip("passing"), 6);
        await Within(passing.Reached);
        using var glancing = new CancellationTokenSource();
        using var glanced = new MemoryStream();
        var glance = rig.Media.CopyToAsync(rig.Clip("passing"), glanced, glancing.Token);
        await Until(() => rig.Downloads.Readers == 2, "the person passing");
        glancing.Cancel();
        await Cancelled(glance);
        passing.Release();
        Check(await FailureOf(limited) is IOException && rig.Helper.Reads("passing") == 2 && !await rig.HeldAsync(rig.Clip("passing")), "instagram", "a clip past its limit was prepared after a person left it");

        var stopped = rig.Helper.HoldAt("stopped", 4);
        using var stopping = new CancellationTokenSource();
        var abandoned = rig.Media.PrepareClipAsync(rig.Clip("stopped"), 100, stopping.Token);
        await Within(stopped.Reached);
        stopping.Cancel();
        await Cancelled(abandoned);
        await rig.IdleAsync();
        stopped.Release();
        Check(rig.Helper.Reads("stopped") == 2, "instagram", "a clip nobody asked for went on downloading");
        Check(await FailureOf(rig.Media.PrepareClipAsync(rig.Clip("big"), 6)) is IOException && !await rig.HeldAsync(rig.Clip("big")), "instagram", "a clip past its limit was prepared");
        Check(await rig.Media.PrepareImageAsync(rig.Photo("warmed")) is null && rig.Helper.Downloads("warmed") == 0, "instagram", "a photo was asked for before anyone opened it");
        Console.WriteLine("PASS An Instagram clip being prepared is shared with whoever plays it, never costs more than each asking alone, and no photo is read ahead");
    }

    // A preview is drawn and kept in memory, never on disk, however it is read, and the whole photo is asked for.
    private static async Task GooglePreviewNeverKeptAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("google");
        var whole = rig.Photo("growing");
        var preview = whole with { Availability = "preview" };
        rig.Helper.Files["growing"] = [1];
        Check((await Within(rig.Media.ReadImageAsync(preview))).SequenceEqual(new byte[] { 1 }) && (await rig.CopyAsync(preview)).SequenceEqual(new byte[] { 1 }), "google", "the preview");
        await rig.IdleAsync();
        Check(!await rig.HeldAsync(whole), "google", "a preview was kept as the photo");
        rig.Helper.Files["growing"] = File;
        Check((await Within(rig.Media.ReadImageAsync(whole))).SequenceEqual(File) && (await rig.CopyAsync(whole)).SequenceEqual(File), "google", "the photo was answered with its preview");
        Check((await Within(rig.Media.ReadImageAsync(preview))).SequenceEqual(File), "google", "a preview's reader was not given the photo already here");
        await rig.IdleAsync();
        Check(await rig.HeldAsync(whole) && await rig.Media.PrepareImageAsync(preview) == 0 && rig.Helper.Downloads("growing") == 3, "google", "a preview was prepared though its photo is kept");

        // Both at once: neither waits for the other's.
        var held = rig.Helper.HoldAt("racing", 0);
        var early = rig.Media.ReadImageAsync(rig.Photo("racing") with { Availability = "preview" });
        await Within(held.Reached);
        var late = rig.Media.ReadImageAsync(rig.Photo("racing"));
        await Until(() => rig.Helper.Downloads("racing") == 2, "the photo asked for beside its preview");
        held.Release();
        await Within(Task.WhenAll(early, late));
        Console.WriteLine("PASS A Google preview is never kept as the whole photo, nor given to someone who asked for it");
    }

    // The pictures held in memory make room by the one not looked at for longest. Previews, which are nowhere else.
    private static async Task GoogleMemoryKeepsTheRecentAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("google");
        Task<byte[]> Look(int n) => Within(rig.Media.ReadImageAsync(rig.Photo("p" + n) with { Availability = "preview" }));
        for (var n = 0; n < 128; n++) await Look(n);
        await Look(0);
        await Look(128);
        await Look(0);
        Check(rig.Helper.Downloads("p0") == 1, "google", "the picture just looked at made room for another");
        await Look(1);
        Check(rig.Helper.Downloads("p1") == 2 && rig.GoogleMedia.HeldImages == (128, 128 * File.Length), "google", $"the memory held {rig.GoogleMedia.HeldImages}");
        Console.WriteLine("PASS Google's pictures in memory make room by the one not looked at for longest");
    }

    // A photo being downloaded ahead never learns an old one again nor reconnects, so a person who joined it is owed a
    // read of their own when it fails.
    private static async Task JoinedWarmGetsItsOwnReadAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("google");
        var held = rig.Helper.HoldAt("arriving", 0);
        rig.Arrive("arriving");
        await Within(held.Reached);
        var reading = rig.Media.ReadImageAsync(rig.Photo("arriving"));
        held.Fail("media_unavailable");
        Check((await Within(reading)).SequenceEqual(File) && rig.Helper.Downloads("arriving") == 2, "google", "a person was given a background read's failure");
        Console.WriteLine("PASS A person who joins a photo being downloaded ahead gets a read of their own when that one fails");
    }

    // What the log says of each item, and what it never says.
    private static async Task LineForEachItemAsync()
    {
        await using var rig = await MediaDownloadRig.StartAsync("google");
        await Within(rig.Media.ReadImageAsync(rig.Photo("secret-id")));
        await rig.IdleAsync();
        await Within(rig.Media.ReadImageAsync(rig.Photo("secret-id")));
        await rig.CopyAsync(rig.Photo("secret-id"));
        await rig.IdleAsync();
        await rig.CopyAsync(rig.Video("secret-video"));
        await rig.IdleAsync();
        await FailureOf(rig.Media.ReadImageAsync(rig.Photo("secret-gone")));
        await rig.IdleAsync();
        const string Times = @" readers=1 kept=(yes|no) queue_ms=\d+ ready_ms=\d+ copy_ms=\d+ save_ms=\d+ total_ms=\d+$";
        string[] expected =
        [
            "^media item service=google-direct kind=photo asked=person source=download outcome=ok kb=1" + Times,
            "^media item service=google-direct kind=photo asked=person source=memory outcome=ok kb=1$",
            "^media item service=google-direct kind=photo asked=person source=disk outcome=ok kb=1" + Times,
            "^media item service=google-direct kind=video asked=person source=download outcome=ok kb=1" + Times,
            "^media item service=google-direct kind=photo asked=person source=download outcome=failed kb=0" + Times,
        ];
        var lines = rig.Lines.ToArray();
        Check(lines.Length == expected.Length && lines.Zip(expected).All(pair => Regex.IsMatch(pair.First, pair.Second)), "google", string.Join(" | ", lines));
        Check(!lines.Any(line => line.Contains("secret", StringComparison.Ordinal) || line.Contains(MediaDownloadRig.Profile, StringComparison.Ordinal)), "google", "a line names its item");
        Console.WriteLine("PASS Each item gets one log line with its source, kind, size and times, and nothing that names it");
    }

    // A person opens the photo and leaves once its download is held.
    private static async Task LeaveAsync(MediaDownloadRig rig, string name, MediaDownloadHelper.Held held)
    {
        using var leaving = new CancellationTokenSource();
        var reading = rig.Media.ReadImageAsync(rig.Photo(name), leaving.Token);
        await Within(held.Reached);
        leaving.Cancel();
        await Cancelled(reading);
    }

    private static async Task Cancelled(Task reading) =>
        Check(await FailureOf(reading) is OperationCanceledException, "a reader", "leaving did not end its read");

    private static async Task<Exception?> FailureOf(Task task)
    {
        try { await Within(task); return null; }
        catch (Exception failure) when (failure is not TimeoutException) { return failure; }
    }

    private static void Check(bool value, string service, string what, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at MediaDownloadChecks.cs:{line} {service}: {what}");
    }
}
