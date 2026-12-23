namespace MessageLink.App.Services;

/// <summary>
/// What a message reads for itself each time it comes on screen, until one read has ended. Leaving the screen cancels the read under way and a return
/// begins another at once, without waiting for the old one to unwind: only the read that is current says whether there is anything left to read.
/// Called on one thread, the interface's.
/// </summary>
public sealed class OnScreenRead
{
    private CancellationTokenSource? current;
    private bool done;

    /// <summary>Reads, unless a read has ended or is under way. One that was cancelled or whose connection closed is tried again at the next return;
    /// one that failed is not, or every return would try it again.</summary>
    public Task StartAsync(Func<CancellationToken, Task> read) => done || current is not null ? Task.CompletedTask : ReplaceAsync(read);

    /// <summary>Reads in place of whatever read is under way or has ended.</summary>
    public async Task ReplaceAsync(Func<CancellationToken, Task> read)
    {
        Stop();
        using var mine = current = new CancellationTokenSource();
        var ended = true;
        try { await read(mine.Token); }
        catch (Exception error) { ended = error is not (OperationCanceledException or ObjectDisposedException); }
        if (current != mine) return;
        current = null;
        done = ended;
    }

    public void Stop()
    {
        current?.Cancel();
        current = null;
    }
}
