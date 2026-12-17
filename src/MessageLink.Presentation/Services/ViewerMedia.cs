using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>Where the media viewer's pictures and videos come from: the app's decoded pictures and its server, or a check's script.</summary>
public interface IViewerSource<TPicture, TClip> where TPicture : class where TClip : class, IDisposable
{
    /// <summary>The copy the conversation has already decoded, or null. It never reads anything, so it asks no service.</summary>
    Task<TPicture?> HeldAsync(MessageAttachment media, CancellationToken token);
    Task<TPicture> ReadPhotoAsync(MessageAttachment photo, IProgress<CopyProgress> progress, CancellationToken token);
    /// <summary>The whole video, ready to play.</summary>
    Task<TClip> ReadVideoAsync(MessageAttachment video, IProgress<CopyProgress> progress, CancellationToken token);
}

/// <summary>
/// Whose picture is on screen. <see cref="Previous"/> is the photo being left, kept until the one asked for can be drawn: nothing may act on
/// it. <see cref="Copy"/> is the conversation's decoded copy of what was asked for, and <see cref="Original"/> the photo or video itself.
/// </summary>
public enum ViewerShowing { Nothing, Previous, Copy, Original }

public enum ViewerNotice { None, Loading, Downloading, NotOpened, NotPlayed }

/// <summary>What the media viewer draws. A video keeps its still in <see cref="Picture"/> beside its <see cref="Clip"/>, for the player to
/// show until the first frame.</summary>
public sealed record ViewerState<TPicture, TClip>(MessageAttachment? Asked, ViewerShowing Showing, TPicture? Picture, TClip? Clip,
    ViewerNotice Notice, CopyProgress Progress) where TPicture : class where TClip : class
{
    /// <summary>The picture on screen is of the media asked for, so zooming and copying act on the right one.</summary>
    public bool ShowsAsked => Showing is ViewerShowing.Copy or ViewerShowing.Original;

    public string Words => Notice switch
    {
        ViewerNotice.Loading => "Loading media…",
        ViewerNotice.Downloading => Downloaded(Progress),
        ViewerNotice.NotOpened => "This media could not be opened. It may be unavailable, too large, or use an unsupported format. You can try saving it.",
        ViewerNotice.NotPlayed => "Windows could not play this video format. Try saving it and opening it in another player.",
        _ => "",
    };

    // "12 of 40 MB". The same decimals throughout one video and a figure space for each digit still to come, so the line keeps its width as it counts.
    private static string Downloaded(CopyProgress progress)
    {
        const double Megabyte = 1024 * 1024;
        var format = progress.Total < 10 * Megabyte ? "0.0" : "0";
        var total = (progress.Total / Megabyte).ToString(format);
        return $"{(progress.Received / Megabyte).ToString(format).PadLeft(total.Length, '\u2007')} of {total} MB";
    }
}

/// <summary>A photo or video the viewer gave up on, for its log line.</summary>
public sealed record ViewerFailure(MessageAttachment Media, bool IsVideo, Exception Failure, long Received, TimeSpan Took, int Tries);

/// <summary>
/// What the media viewer shows as a person opens a photo or video and steps through a conversation's photos: the conversation's decoded copy
/// at once, then the original; the photo being left while there is nothing to draw of the next; the words for a wait or a failure. It reads
/// only what is asked for, and what comes back for anything else is dropped.
/// </summary>
/// <remarks>Runs on the interface thread. Progress may be reported from any thread. A clip is this module's to dispose, after
/// <see cref="Changed"/> has said it is no longer shown.</remarks>
public sealed class ViewerMedia<TPicture, TClip>(IViewerSource<TPicture, TClip> source, TimeProvider clock, Action<ViewerFailure> gaveUp)
    where TPicture : class where TClip : class, IDisposable
{
    // Most photos open sooner than this, and words that come and go with each step read as a flicker.
    private static readonly TimeSpan SlowLoad = TimeSpan.FromMilliseconds(300);
    private static readonly ViewerState<TPicture, TClip> Empty = new(null, ViewerShowing.Nothing, null, null, ViewerNotice.None, default);

    // One photo or video asked for. Everything that comes back for it names its step, so a step that was left changes nothing.
    private sealed class Step(MessageAttachment media, bool isVideo)
    {
        public readonly MessageAttachment Media = media;
        public readonly bool IsVideo = isVideo;
        public readonly CancellationTokenSource Left = new();
        public long Received;
        public bool Slow;
    }

    private readonly SynchronizationContext? context = SynchronizationContext.Current;
    private Step? step;
    // Since when there has been nothing of the media asked for to draw: across quick steps, not from the last one.
    private long waitingSince;

    public ViewerState<TPicture, TClip> State { get; private set; } = Empty;
    /// <summary>Raised on the interface thread whenever <see cref="State"/> changes.</summary>
    public event Action? Changed;

    /// <summary>Shows this photo or video, and completes when it is drawn, has failed or was left for another.</summary>
    /// <param name="copy">A decoded copy already standing for it (the thumbnail it grows out of); without one the conversation's is looked for.</param>
    public async Task ShowAsync(MessageAttachment asked, TPicture? copy = null)
    {
        var mine = new Step(asked, ThreadPhotos.IsVideo(asked));
        var token = mine.Left.Token;
        var was = State;
        var stillWaiting = was.Asked is not null && !was.ShowsAsked && was.Notice != ViewerNotice.NotOpened;
        Leave(mine);
        if (!stillWaiting) waitingSince = clock.GetTimestamp();
        mine.Slow = stillWaiting && was.Notice == ViewerNotice.Loading;
        var keeps = mine.IsVideo || was.Clip is not null ? null : was.Picture;
        Set(mine, Empty with
        {
            Asked = asked, Picture = copy ?? keeps,
            Showing = copy is not null ? ViewerShowing.Copy : keeps is not null ? ViewerShowing.Previous : ViewerShowing.Nothing,
        });
        if (copy is null) _ = DrawHeldAsync(mine, token);
        if (!mine.Slow) _ = SayWhenSlowAsync(mine, token);

        var began = clock.GetTimestamp();
        var progress = new Reports(this, mine);
        for (var tries = 0; ; tries++)
        {
            TPicture? photo = null; TClip? clip = null;
            try
            {
                if (mine.IsVideo) clip = await source.ReadVideoAsync(asked, progress, token);
                else photo = await source.ReadPhotoAsync(asked, progress, token);
            }
            catch (Exception failure)
            {
                if (step != mine) return;
                // Not yet, as a tile waits for it: asked again a few times. Anything else is said at once.
                if (MediaAnswers.ViewerRetryDelay(failure, asked.Id, tries) is { } delay)
                {
                    try { await Task.Delay(delay, clock, token); } catch (OperationCanceledException) { return; }
                    continue;
                }
                gaveUp(new(asked, mine.IsVideo, failure, Interlocked.Read(ref mine.Received), clock.GetElapsedTime(began), tries));
                Set(mine, State with { Showing = ViewerShowing.Nothing, Picture = null, Notice = ViewerNotice.NotOpened });
                return;
            }
            // A read can finish after it was cancelled.
            if (step != mine) { clip?.Dispose(); return; }
            Set(mine, State with { Showing = ViewerShowing.Original, Picture = photo ?? State.Picture, Clip = clip });
            return;
        }
    }

    /// <summary>The player could not play this clip. One that is no longer shown says nothing.</summary>
    public void NotPlayed(TClip clip)
    {
        if (step is { } mine && ReferenceEquals(State.Clip, clip)) Set(mine, State with { Notice = ViewerNotice.NotPlayed });
    }

    /// <summary>Shows nothing and drops whatever is on its way.</summary>
    public void Clear()
    {
        Leave(null);
        Publish(Empty);
    }

    // The new step first: cancelling runs what the old one was waiting on at once, and it must find itself left rather than failed.
    private void Leave(Step? next)
    {
        var left = step;
        step = next;
        left?.Left.Cancel();
    }

    private async Task DrawHeldAsync(Step mine, CancellationToken token)
    {
        TPicture? held;
        try { held = await source.HeldAsync(mine.Media, token); }
        catch (Exception) { return; } // The original is on its way whatever became of the copy.
        if (held is null || step != mine || State.Notice == ViewerNotice.NotOpened || State.ShowsAsked && State.Picture is not null) return;
        Set(mine, State with { Picture = held, Showing = State.Showing == ViewerShowing.Original ? ViewerShowing.Original : ViewerShowing.Copy });
    }

    private async Task SayWhenSlowAsync(Step mine, CancellationToken token)
    {
        var left = SlowLoad - clock.GetElapsedTime(waitingSince);
        try { if (left > TimeSpan.Zero) await Task.Delay(left, clock, token); }
        catch (OperationCanceledException) { return; }
        if (step != mine) return;
        mine.Slow = true;
        Set(mine, State);
    }

    // The words that go with a state, unless it is a failure, which stays.
    private void Set(Step mine, ViewerState<TPicture, TClip> next)
    {
        if (next.Notice is not (ViewerNotice.NotOpened or ViewerNotice.NotPlayed))
            next = next with { Notice = !mine.Slow || !Waits(mine, next) ? ViewerNotice.None : next.Progress.Total > 0 ? ViewerNotice.Downloading : ViewerNotice.Loading };
        Publish(next);
    }

    // A video waits until it can play, whatever still stands for it. A photo's decoded copy is as good as the photo to look at, except the
    // few dozen pixels that stand for one the phone has not finished fetching (Availability).
    private static bool Waits(Step mine, ViewerState<TPicture, TClip> state) => state.Showing switch
    {
        ViewerShowing.Original => false,
        ViewerShowing.Copy => mine.IsVideo || mine.Media.Availability is not null,
        _ => true,
    };

    private void Publish(ViewerState<TPicture, TClip> next)
    {
        if (next == State) return;
        var left = ReferenceEquals(State.Clip, next.Clip) ? null : State.Clip;
        State = next;
        Changed?.Invoke();
        left?.Dispose();
    }

    private sealed class Reports(ViewerMedia<TPicture, TClip> viewer, Step mine) : IProgress<CopyProgress>
    {
        public void Report(CopyProgress value)
        {
            Interlocked.Exchange(ref mine.Received, value.Received);
            if (!mine.IsVideo) return;
            if (viewer.context is { } context) context.Post(_ => Draw(value), null);
            else Draw(value);
        }
        private void Draw(CopyProgress value)
        {
            if (viewer.step == mine) viewer.Set(mine, viewer.State with { Progress = value });
        }
    }
}
