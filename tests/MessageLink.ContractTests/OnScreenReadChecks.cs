using MessageLink.App.Services;

// What a message reads when it comes on screen (a recording's waveform): once, and again only after it left the screen before the read ended.
internal static class OnScreenReadChecks
{
    public static async Task RunAsync()
    {
        await ScrolledAwayAndBackAsync();
        await ReadOnceAsync();
        await ReplacedAsync();
        Console.WriteLine("PASS A recording scrolled away from and back is read again, and one already read is not");
    }

    // The row is back before the read it left has ended: it is read again, and the old read's end changes nothing.
    private static async Task ScrolledAwayAndBackAsync()
    {
        var row = new OnScreenRead();
        var (left, back) = (new TaskCompletionSource(), new TaskCompletionSource());
        CancellationToken first = default;
        var reads = 0;
        var leaving = row.StartAsync(token => { reads++; first = token; return left.Task; });
        row.Stop();
        Check(first.IsCancellationRequested, "leaving the screen did not cancel the read");
        var returned = row.StartAsync(_ => { reads++; return back.Task; });
        Check(reads == 2, "a row back before its old read ended was not read again");
        left.SetCanceled();
        await leaving;
        await row.StartAsync(_ => { reads++; return Task.CompletedTask; });
        Check(reads == 2, "the old read's end let a third begin beside the second");
        back.SetResult();
        await returned;
        await row.StartAsync(_ => { reads++; return Task.CompletedTask; });
        Check(reads == 2, "a recording already read was read again");
    }

    // A read that failed is not tried at every return. One the screen left, or whose connection closed, is.
    private static async Task ReadOnceAsync()
    {
        foreach (var (error, again) in new (Exception, bool)[] { (new IOException(), false), (new OperationCanceledException(), true), (new ObjectDisposedException("connection"), true) })
        {
            var row = new OnScreenRead();
            var reads = 0;
            await row.StartAsync(_ => { reads++; return Task.FromException(error); });
            row.Stop();
            await row.StartAsync(_ => { reads++; return Task.CompletedTask; });
            Check(reads == (again ? 2 : 1), error.GetType().Name + (again ? " was not tried again" : " was tried again"));
        }
        // An old read that fails only after the row left says nothing about the next one.
        var late = new OnScreenRead();
        var old = new TaskCompletionSource();
        var first = late.StartAsync(_ => old.Task);
        late.Stop();
        old.SetException(new IOException());
        await first;
        var second = false;
        await late.StartAsync(_ => { second = true; return Task.CompletedTask; });
        Check(second, "a read that failed after its row left kept the row from being read");
    }

    // Play has the recording's bytes already: its read takes the place of the one under way, and of one already done.
    private static async Task ReplacedAsync()
    {
        var row = new OnScreenRead();
        CancellationToken first = default;
        var under = new TaskCompletionSource();
        var fetching = row.StartAsync(token => { first = token; return under.Task; });
        var played = false;
        await row.ReplaceAsync(_ => { played = true; return Task.CompletedTask; });
        Check(played && first.IsCancellationRequested, "the read Play replaced went on");
        under.SetCanceled();
        await fetching;
        var again = false;
        await row.StartAsync(_ => { again = true; return Task.CompletedTask; });
        Check(!again, "the replaced read's end undid the read that took its place");
    }

    private static void Check(bool condition, string what) { if (!condition) throw new Exception("On-screen read failed: " + what); }
}
