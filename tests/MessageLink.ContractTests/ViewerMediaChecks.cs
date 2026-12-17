using MessageLink.Core.Backend;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using static MediaTileChecks;

// The media viewer without a window (ViewerMedia): what is on screen as a person steps through a conversation's photos or opens a video, whose
// picture it is, what is said meanwhile, and that a late answer never replaces what was asked for since. Run on the synthetic interface thread
// over a scripted source; time moves only on the manual clock.
internal static class ViewerMediaChecks
{
    private static readonly TimeSpan Slow = TimeSpan.FromMilliseconds(300), Moment = TimeSpan.FromMilliseconds(1);

    public static async Task RunAsync()
    {
        using var ui = new UiThread();
        foreach (var check in new Func<Task>[] { HeldCopyAsync, NothingHeldAsync, QuickStepsAsync, LateCopyAsync, FailuresAsync, NotYetAsync, PhonePreviewAsync, OpeningAsync,
            VideoAsync, VideoEndsAsync, ClosedAsync })
            await ui.InvokeAsync(check);
    }

    // The next photo's decoded copy is on screen before the step returns to the window, with no state in between that is empty or leaves the
    // previous photo up as the new one, and nothing is said however long the original takes.
    private static async Task HeldCopyAsync()
    {
        var rig = new ViewerRig();
        await rig.DrawnAsync("a");
        rig.Source.Held["b"] = new("b copy");
        rig.Seen.Clear();
        var step = rig.Viewer.ShowAsync(Photo("b"));
        Check(rig.State is { Showing: ViewerShowing.Copy, Picture.Name: "b copy", Asked.Id: "b", ShowsAsked: true, Words: "" }, "the copy at once");
        Check(rig.Seen.All(state => state.Asked?.Id == "b" && state.Picture is not null && state.ShowsAsked == (state.Picture.Name == "b copy")), "never empty, never the previous photo as this one");
        rig.Clock.Advance(Slow * 10);
        await Settle();
        Check(rig.State.Words == "", "nothing is said over the copy");
        rig.Source.Reads["b"].Answer(new("b"));
        await Within(step);
        Check(rig.State is { Showing: ViewerShowing.Original, Picture.Name: "b", Words: "" } && rig.Clock.Pending == 0, "then the original");
        // Only what was stepped to was ever read, once each.
        Check(rig.Source.Asked.SequenceEqual(["a", "b"]), "read: " + string.Join(",", rig.Source.Asked));
        Console.WriteLine("PASS Viewer: a step shows the conversation's decoded copy at once and then the original, says nothing, and reads only the photo stepped to");
    }

    // With nothing decoded the previous photo stays, marked as not the one asked for, and the words come at 300 ms.
    private static async Task NothingHeldAsync()
    {
        var rig = new ViewerRig();
        await rig.DrawnAsync("a");
        var step = rig.Viewer.ShowAsync(Photo("b"));
        Check(rig.State is { Asked.Id: "b", Showing: ViewerShowing.Previous, Picture.Name: "a", ShowsAsked: false, Words: "" }, "the previous photo stays, and is not the one asked for");
        rig.Clock.Advance(Slow - Moment);
        await Settle();
        Check(rig.State.Words == "", "nothing said before 300 ms");
        rig.Clock.Advance(Moment);
        await Settle();
        Check(rig.State is { Words: "Loading media…", Showing: ViewerShowing.Previous }, "said at 300 ms");
        rig.Source.Reads["b"].Answer(new("b"));
        await Within(step);
        Check(rig.State is { Showing: ViewerShowing.Original, Picture.Name: "b", ShowsAsked: true, Words: "" }, "drawn");

        // A quick one says nothing at all.
        rig.Seen.Clear();
        step = rig.Viewer.ShowAsync(Photo("c"));
        rig.Source.Reads["c"].Answer(new("c"));
        await Within(step);
        rig.Clock.Advance(Slow * 2);
        await Settle();
        Check(rig.Seen.All(state => state.Words == "") && rig.Clock.Pending == 0, "a quick photo says nothing");
        Console.WriteLine("PASS Viewer: with no decoded copy the previous photo stays, never as the one asked for, and the loading words wait 300 ms");
    }

    // Past several photos: the last one wins whatever order the answers come in and even when a read ignores its cancellation. The wait counts
    // from the first step, and words already up stay up rather than blinking with each step.
    private static async Task QuickStepsAsync()
    {
        var rig = new ViewerRig();
        rig.Source.IgnoresCancellation = true;
        await rig.DrawnAsync("a");
        var b = rig.Viewer.ShowAsync(Photo("b"));
        rig.Clock.Advance(Slow / 2);
        var c = rig.Viewer.ShowAsync(Photo("c"));
        Check(rig.Source.Reads["b"].Token.IsCancellationRequested && !rig.Source.Reads["c"].Token.IsCancellationRequested, "the photo passed is no longer read");
        rig.Clock.Advance(Slow / 2);
        await Settle();
        Check(rig.State is { Asked.Id: "c", Words: "Loading media…" }, "300 ms with nothing new, from the first step");
        rig.Seen.Clear();
        var d = rig.Viewer.ShowAsync(Photo("d"));
        Check(rig.State is { Asked.Id: "d", Showing: ViewerShowing.Previous, Picture.Name: "a" } && rig.Seen.All(state => state.Words != ""), "the words stay up through a step");
        rig.Source.Reads["c"].Answer(new("c"));
        await Within(c);
        Check(rig.State is { Asked.Id: "d", Picture.Name: "a", ShowsAsked: false }, "a passed photo's answer is dropped");
        rig.Source.Reads["d"].Answer(new("d"));
        await Within(d);
        rig.Source.Reads["b"].Fail(new IOException("late"));
        await Within(b);
        await Settle();
        Check(rig.State is { Asked.Id: "d", Showing: ViewerShowing.Original, Picture.Name: "d", Words: "" } && rig.Failures.Count == 0, "ends on the last, and a passed photo's failure is nobody's");

        // Reads that do stop when they are cancelled: each photo passed is left, not failed, at no moment.
        var stops = new ViewerRig();
        await stops.DrawnAsync("a");
        stops.Seen.Clear();
        var passed = new[] { "b", "c", "d" }.Select(id => stops.Viewer.ShowAsync(Photo(id))).ToArray();
        var last = stops.Viewer.ShowAsync(Photo("e"));
        await Within(Task.WhenAll(passed));
        stops.Source.Reads["e"].Answer(new("e"));
        await Within(last);
        Check(stops.Failures.Count == 0 && stops.Seen.All(state => state.Notice == ViewerNotice.None && state.Picture is not null) && stops.State is { Asked.Id: "e", Picture.Name: "e" }, "left, not failed");
        Console.WriteLine("PASS Viewer: stepping quickly past several photos ends on the last one, and a late answer or failure never replaces it");
    }

    // The decoded copy waits on an account check. One that comes after the original, after a failure or for a photo passed is dropped.
    private static async Task LateCopyAsync()
    {
        var rig = new ViewerRig();
        await rig.DrawnAsync("a");
        rig.Source.HoldsCopies = true;
        var b = rig.Viewer.ShowAsync(Photo("b"));
        var copyOfB = rig.Source.Copies["b"];
        var c = rig.Viewer.ShowAsync(Photo("c"));
        copyOfB.SetResult(new("b copy"));
        await Within(b);
        Check(rig.State is { Asked.Id: "c", Showing: ViewerShowing.Previous, Picture.Name: "a" }, "a passed photo's copy");
        rig.Source.Copies["c"].SetResult(new("c copy"));
        await Settle();
        Check(rig.State is { Asked.Id: "c", Showing: ViewerShowing.Copy, Picture.Name: "c copy" }, "its own copy");
        rig.Source.Reads["c"].Answer(new("c"));
        await Within(c);

        var d = rig.Viewer.ShowAsync(Photo("d"));
        rig.Source.Reads["d"].Answer(new("d"));
        await Within(d);
        rig.Source.Copies["d"].SetResult(new("d copy"));
        await Settle();
        Check(rig.State is { Showing: ViewerShowing.Original, Picture.Name: "d" }, "a copy after the original");

        var e = rig.Viewer.ShowAsync(Photo("e"));
        rig.Source.Reads["e"].Fail(new IOException("synthetic"));
        await Within(e);
        rig.Source.Copies["e"].SetResult(new("e copy"));
        await Settle();
        Check(rig.State is { Showing: ViewerShowing.Nothing, Picture: null, Notice: ViewerNotice.NotOpened }, "a copy after the failure");

        var f = rig.Viewer.ShowAsync(Photo("f"));
        rig.Source.Copies["f"].SetException(new OperationCanceledException("Media account changed."));
        rig.Source.Reads["f"].Answer(new("f"));
        await Within(f);
        Check(rig.State is { Showing: ViewerShowing.Original, Picture.Name: "f" }, "a copy that can't be had leaves the original to come");
        Console.WriteLine("PASS Viewer: a decoded copy that comes late never replaces the original, a failure or another photo");
    }

    // A photo that can't be opened says so with nothing behind it, the previous photo and its own copy alike, and the next step takes the words away.
    private static async Task FailuresAsync()
    {
        var rig = new ViewerRig();
        await rig.DrawnAsync("a");
        rig.Source.Held["c"] = new("c copy");
        foreach (var (id, failure) in new (string, Exception)[] { ("b", new IOException("synthetic")), ("c", new BackendException(BackendFailure.Forbidden, $"No.")),
            // The account changed under the read: cancelled, but not because the viewer left.
            ("d", new OperationCanceledException("Media account changed.")) })
        {
            var step = rig.Viewer.ShowAsync(Photo(id));
            rig.Clock.Advance(TimeSpan.FromMilliseconds(120));
            rig.Source.Reads[id].Progress.Report(new(7, 7));
            rig.Source.Reads[id].Fail(failure);
            await Within(step);
            Check(rig.State is { Showing: ViewerShowing.Nothing, Picture: null, Notice: ViewerNotice.NotOpened } && rig.State.Words.StartsWith("This media could not be opened.", StringComparison.Ordinal), id + " says so");
            Check(rig.Failures is [.., { IsVideo: false, Tries: 0, Received: 7 } told] && told.Media.Id == id && told.Failure == failure && told.Took == TimeSpan.FromMilliseconds(120), id + " reported");
            rig.Clock.Advance(Slow * 2);
            await Settle();
            Check(rig.State.Notice == ViewerNotice.NotOpened, id + " stays said");
        }
        _ = rig.Viewer.ShowAsync(Photo("e"));
        Check(rig.State is { Asked.Id: "e", Words: "" }, "another photo's failure is not said under this one's name");
        rig.Clock.Advance(Slow - Moment);
        await Settle();
        Check(rig.State.Words == "", "and its own wait starts then");
        rig.Clock.Advance(Moment);
        await Settle();
        Check(rig.State is { Words: "Loading media…", Showing: ViewerShowing.Nothing }, "loading");
        Console.WriteLine("PASS Viewer: a photo that can't be opened says so in place of the picture, and the next step starts clean");
    }

    // Not yet: asked again on the tiles' schedule, then given up once.
    private static async Task NotYetAsync()
    {
        var rig = new ViewerRig();
        await rig.DrawnAsync("a");
        var step = rig.Viewer.ShowAsync(Photo("google-media:b"));
        for (var tries = 0; tries < MediaAnswers.NotYetDelays.Length; tries++)
        {
            Check(rig.Source.Asked.Count == tries + 2 && rig.Failures.Count == 0, "asked " + tries);
            rig.Source.Reads["google-media:b"].Fail(Unavailable());
            await Settle();
            rig.Clock.Advance(MediaAnswers.NotYetDelays[tries] - Moment);
            await Settle();
            Check(rig.Source.Asked.Count == tries + 2, "waits the tile's delay " + tries);
            rig.Clock.Advance(Moment);
            await Settle();
        }
        rig.Source.Reads["google-media:b"].Fail(Unavailable());
        await Within(step);
        Check(rig.State.Notice == ViewerNotice.NotOpened && rig.Failures is [{ Tries: 3 }], "then gives up, once");

        // Left while it waits: never asked again.
        step = rig.Viewer.ShowAsync(Photo("google-media:c"));
        rig.Source.Reads["google-media:c"].Fail(Unavailable());
        await Settle();
        var d = rig.Viewer.ShowAsync(Photo("google-media:d"));
        await Within(step);
        rig.Source.Reads["google-media:d"].Answer(new("d"));
        await Within(d);
        var asked = rig.Source.Asked.Count;
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await Settle();
        Check(rig.Source.Asked.Count == asked && rig.Clock.Pending == 0 && rig.State is { Asked.Id: "google-media:d", Showing: ViewerShowing.Original }, "a photo passed is not asked for again");
        Console.WriteLine("PASS Viewer: a not-yet photo is asked for again on the tiles' schedule, given up once, and not at all once it is passed");
    }

    // A few dozen pixels standing for a photo the phone has not finished fetching: shown, and the wait for the photo is still said.
    private static async Task PhonePreviewAsync()
    {
        var rig = new ViewerRig();
        await rig.DrawnAsync("a");
        rig.Source.Held["b"] = new("b preview");
        _ = rig.Viewer.ShowAsync(Photo("b") with { Availability = "preview" });
        Check(rig.State is { Showing: ViewerShowing.Copy, Picture.Name: "b preview", Words: "" }, "shown");
        rig.Clock.Advance(Slow);
        await Settle();
        Check(rig.State is { Showing: ViewerShowing.Copy, Words: "Loading media…" }, "and the wait said");
        Console.WriteLine("PASS Viewer: the small preview of a photo the phone is still fetching is shown with the loading words after 300 ms");
    }

    // The first photo, growing out of its thumbnail: the thumbnail stands for it, and no other copy is looked for.
    private static async Task OpeningAsync()
    {
        var rig = new ViewerRig();
        rig.Source.Held["a"] = new("a copy");
        var opening = rig.Viewer.ShowAsync(Photo("a"), new Pic("a thumbnail"));
        rig.Clock.Advance(Slow * 2);
        await Settle();
        Check(rig.State is { Showing: ViewerShowing.Copy, Picture.Name: "a thumbnail", Words: "" } && rig.Source.Looked.Count == 0, "the thumbnail stands for it");
        rig.Source.Reads["a"].Answer(new("a"));
        await Within(opening);
        Check(rig.State is { Showing: ViewerShowing.Original, Picture.Name: "a" }, "then the photo");

        // With nothing to grow from and nothing decoded, the viewer is empty and says so after the wait.
        var bare = new ViewerRig();
        _ = bare.Viewer.ShowAsync(Photo("b"));
        Check(bare.State is { Showing: ViewerShowing.Nothing, ShowsAsked: false, Words: "" }, "empty");
        bare.Clock.Advance(Slow);
        await Settle();
        Check(bare.State.Words == "Loading media…", "loading");
        Console.WriteLine("PASS Viewer: the first photo's thumbnail stands for it until the original comes");
    }

    // A video's still stays up with how much has come, then the clip plays with the still behind it.
    private static async Task VideoAsync()
    {
        const long Mebibyte = 1024 * 1024;
        var rig = new ViewerRig();
        rig.Source.Held["v"] = new("still");
        var opening = rig.Viewer.ShowAsync(Video("v"));
        Check(rig.State is { Showing: ViewerShowing.Copy, Picture.Name: "still", Clip: null, Words: "" }, "the still at once");
        rig.Clock.Advance(Slow);
        await Settle();
        Check(rig.State is { Picture.Name: "still", Words: "Loading media…" }, "before the first part comes");
        var read = rig.Source.Videos["v"];
        // Chunks are told from the connection's thread.
        async Task Told(long received, long total) { await Task.Run(() => read.Progress.Report(new(received, total))); await Settle(); }
        await Told(12 * Mebibyte, 40 * Mebibyte);
        Check(rig.State is { Picture.Name: "still", Words: "12 of 40 MB" }, rig.State.Words);
        await Told(3 * Mebibyte, 40 * Mebibyte);
        Check(rig.State.Words == "\u20073 of 40 MB", "as wide with one digit as with two: " + rig.State.Words);
        await Told(Mebibyte, 4 * Mebibyte + Mebibyte / 2);
        Check(rig.State.Words == $"{1.0:0.0} of {4.5:0.0} MB", rig.State.Words);
        var clip = new Clip();
        read.Answer(clip);
        await Within(opening);
        Check(rig.State is { Showing: ViewerShowing.Original, Picture.Name: "still", Words: "" } && rig.State.Clip == clip && !clip.Disposed, "plays");
        await Told(40 * Mebibyte, 40 * Mebibyte);
        Check(rig.State.Words == "", "progress told late says nothing");

        // One that comes within the wait says nothing, and one with no still says the same over nothing.
        var quick = new ViewerRig();
        opening = quick.Viewer.ShowAsync(Video("v"));
        quick.Source.Videos["v"].Progress.Report(new(1, 2));
        await Settle();
        Check(quick.State is { Showing: ViewerShowing.Nothing, Words: "" }, "inside the wait");
        quick.Clock.Advance(Slow);
        await Settle();
        Check(quick.State.Words == $"{0.0:0.0} of {0.0:0.0} MB", quick.State.Words);
        quick.Source.Videos["v"].Answer(new());
        await Within(opening);
        Check(quick.State is { Showing: ViewerShowing.Original, Picture: null }, "plays without a still");
        Console.WriteLine("PASS Viewer: a video shows its still with how much has come until the clip is there to play");
    }

    // A clip is disposed once nothing shows it, never before, whether it was shown or came too late; and only the clip shown can fail to play.
    private static async Task VideoEndsAsync()
    {
        var rig = new ViewerRig();
        rig.Source.IgnoresCancellation = true;
        var first = rig.Viewer.ShowAsync(Video("v"));
        var shown = new Clip();
        rig.Source.Videos["v"].Answer(shown);
        await Within(first);
        // The window lets go of a clip when it hears the state without it, so it is disposed only after that.
        bool? disposedFirst = null;
        rig.Viewer.Changed += () => { if (rig.State.Clip != shown) disposedFirst ??= shown.Disposed; };
        rig.Viewer.NotPlayed(new Clip());
        Check(rig.State.Words == "", "another clip's failure");
        rig.Viewer.NotPlayed(shown);
        Check(rig.State.Clip == shown && rig.State.Words.StartsWith("Windows could not play this video format.", StringComparison.Ordinal), "said");
        var second = rig.Viewer.ShowAsync(Video("w"));
        Check(disposedFirst == false && shown.Disposed && rig.State is { Asked.Id: "w", Clip: null, Words: "" }, "replaced");
        rig.Viewer.Clear();
        var late = new Clip();
        rig.Source.Videos["w"].Answer(late);
        await Within(second);
        Check(late.Disposed && rig.State is { Asked: null, Clip: null }, "a clip for a closed viewer");

        var failing = rig.Viewer.ShowAsync(Video("x"));
        rig.Source.Videos["x"].Progress.Report(new(4096, 8192));
        rig.Source.Videos["x"].Fail(new IOException("synthetic"));
        await Within(failing);
        await Settle();
        Check(rig.State is { Showing: ViewerShowing.Nothing, Notice: ViewerNotice.NotOpened } && rig.Failures is [{ IsVideo: true, Received: 4096 }], "failed, with how far it got");
        Console.WriteLine("PASS Viewer: a clip is disposed when it is no longer shown or came too late, and only the clip shown can say it would not play");
    }

    private static async Task ClosedAsync()
    {
        var rig = new ViewerRig();
        await rig.DrawnAsync("a");
        var step = rig.Viewer.ShowAsync(Photo("b"));
        rig.Viewer.Clear();
        Check(rig.State is { Asked: null, Picture: null, Showing: ViewerShowing.Nothing, Words: "" } && rig.Source.Reads["b"].Token.IsCancellationRequested, "empty at once");
        await Within(step);
        rig.Clock.Advance(Slow * 2);
        await Settle();
        Check(rig.State.Asked is null && rig.Failures.Count == 0 && rig.Clock.Pending == 0, $"and nothing after: {rig.State}, {rig.Failures.Count} failures, {rig.Clock.Pending} waits");
        Console.WriteLine("PASS Viewer: closed, it stops reading, shows nothing and reports nothing");
    }

    private static MessageAttachment Video(string id) => new("clip.mp4", "video", "video/mp4", 10, false, false, false, Id: id);

    private sealed class Clip : IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class ViewerRig
    {
        public readonly ManualClock Clock = new();
        public readonly ScriptedViewerSource Source = new();
        public readonly List<ViewerFailure> Failures = [];
        public readonly List<ViewerState<Pic, Clip>> Seen = [];
        public readonly ViewerMedia<Pic, Clip> Viewer;
        public ViewerState<Pic, Clip> State => Viewer.State;

        public ViewerRig()
        {
            Viewer = new(Source, Clock, Failures.Add);
            Viewer.Changed += () => Seen.Add(Viewer.State);
        }

        // A photo open and drawn, to step from.
        public async Task DrawnAsync(string id)
        {
            var opening = Viewer.ShowAsync(Photo(id));
            Source.Reads[id].Answer(new(id));
            await Within(opening);
            Check(State is { Showing: ViewerShowing.Original } && State.Picture?.Name == id, "the photo stepped from");
        }
    }

    private sealed class ScriptedRead<T>(IProgress<CopyProgress> progress, CancellationToken token)
    {
        private readonly TaskCompletionSource<T> answer = new();
        public readonly IProgress<CopyProgress> Progress = progress;
        public readonly CancellationToken Token = token;
        public Task<T> Task(bool ignoresCancellation) => ignoresCancellation ? answer.Task : answer.Task.WaitAsync(Token);
        public void Answer(T value) => answer.TrySetResult(value);
        public void Fail(Exception failure) => answer.TrySetException(failure);
    }

    private sealed class ScriptedViewerSource : IViewerSource<Pic, Clip>
    {
        public readonly Dictionary<string, Pic> Held = [];
        // With HoldsCopies, each look for a decoded copy waits for the check.
        public bool HoldsCopies, IgnoresCancellation;
        public readonly Dictionary<string, TaskCompletionSource<Pic?>> Copies = [];
        public readonly Dictionary<string, ScriptedRead<Pic>> Reads = [];
        public readonly Dictionary<string, ScriptedRead<Clip>> Videos = [];
        public readonly List<string> Asked = [], Looked = [];

        public Task<Pic?> HeldAsync(MessageAttachment media, CancellationToken token)
        {
            Looked.Add(media.Id!);
            return HoldsCopies ? (Copies[media.Id!] = new()).Task : Task.FromResult(Held.GetValueOrDefault(media.Id!));
        }
        public Task<Pic> ReadPhotoAsync(MessageAttachment photo, IProgress<CopyProgress> progress, CancellationToken token)
        {
            Asked.Add(photo.Id!);
            return (Reads[photo.Id!] = new(progress, token)).Task(IgnoresCancellation);
        }
        public Task<Clip> ReadVideoAsync(MessageAttachment video, IProgress<CopyProgress> progress, CancellationToken token)
        {
            Asked.Add(video.Id!);
            return (Videos[video.Id!] = new(progress, token)).Task(IgnoresCancellation);
        }
    }
}
