using System.Runtime.CompilerServices;

// The harness links the app's own AppPaths, AppLog and provider logs, and with no data root of its own every run would
// write the user's real data folder: the first avatar line would rotate their app.log over app.log.previous and start
// a three-line log in its place, and the diagnostics-switch check compares the log's length across a sleep, so a
// running Message Link copy appending its responsiveness lines would fail it with a bare CLR exception.
// AppPaths reads MESSAGELINK_DATA_ROOT once, in a static initializer. A module initializer runs before Main and before
// anything in this assembly touches AppPaths, so no reordering of the checks can put a real path first. The root is
// always a fresh one: a root inherited from the shell may be a development copy's, which the logs would rotate just the
// same.
internal static class HarnessIsolation
{
    public static string DataRoot { get; private set; } = "";
    public static PassCounter Passes { get; private set; } = null!;

    [ModuleInitializer]
    internal static void Isolate()
    {
        // A lifecycle stand-in (this harness started again by LifecycleProbeChecks) runs none of the checks, and one is
        // killed rather than ended, so it would leave a data root of its own behind.
        if (LifecycleProbeChecks.IsChild(Environment.GetCommandLineArgs()[1..])) return;
        // A stand-in browser keeps nothing of its own but the profile it is given.
        if (FakeChromium.IsChild(Environment.GetCommandLineArgs()[1..])) return;
        DataRoot = Path.Combine(Path.GetTempPath(), "messagelink-contract-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(DataRoot);
        Environment.SetEnvironmentVariable("MESSAGELINK_DATA_ROOT", DataRoot);
        // A shard (HarnessRun) writes to the coordinator, which reads UTF-8, rather than to a console.
        if (Environment.GetCommandLineArgs().Contains("--shard", StringComparer.Ordinal))
            Console.SetOut(TextWriter.Synchronized(new StreamWriter(Console.OpenStandardOutput(), new System.Text.UTF8Encoding(false)) { AutoFlush = true }));
        Console.SetOut(Passes = new PassCounter(Console.Out));
        // Suite.RunAsync catches what a suite throws; this is for what escapes it, a throw on a background thread, which
        // still ends the run, but with its own frame on standard output rather than only a runtime dump on standard
        // error that a captured log can lose.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Console.WriteLine($"FAIL (suite) {(e.ExceptionObject as Exception)?.GetType().Name} {Where(e.ExceptionObject as Exception)}");
    }

    // What it says, with what caused it, and the first two frames: the assertion helper and the check that called it.
    // Harness messages are synthetic.
    public static string Where(Exception? exception)
    {
        if (exception is null) return "";
        var said = exception.Message;
        for (var cause = exception.InnerException; cause is not null; cause = cause.InnerException) said += $" (from {cause.GetType().Name}: {cause.Message})";
        return said + " " + string.Join(" < ", (exception.StackTrace ?? "").Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).Take(2));
    }

    // Best effort. The logs are flushed on the spot rather than waited out, and a file still held for a moment by a
    // drain or a media cache's batched marks is retried for up to three seconds.
    public static async Task RemoveAsync()
    {
        MessageLink.App.Services.AppLog.Flush();
        MessageLink.App.Services.GoogleMessages.GoogleMessagesLog.Flush();
        MessageLink.App.Services.GoogleVoice.GoogleVoiceLog.Flush();
        MessageLink.App.Services.Instagram.InstagramLog.Flush();
        await DeleteAsync(DataRoot);
    }

    /// <summary>Deletes a folder, retried for up to three seconds while something still holds a file in it; best
    /// effort.</summary>
    public static async Task DeleteAsync(string folder)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 30) return;
                await Task.Delay(100);
            }
        }
    }
}

// Each catalogue entry runs through here, so a suite that fails is named and the suites after it still run, their
// results not hidden by it. A later suite that shared state with the failed one may fail in turn, which is why the
// run's end repeats the first failure.
internal static class Suite
{
    public static readonly List<string> Failed = [];
    // How long each suite took, for the run's end to name the slowest. The harness is part of every release, so a suite
    // that starts sitting through a real timer should show up the first time it does. The coordinator also plans its
    // shards by these (SuiteCatalogue's measured times).
    public static readonly List<(string Name, TimeSpan Took)> Timings = [];
    // Every suite that finished, failed or not: a full run passes only when it holds the whole catalogue.
    public static readonly List<string> Ran = [];
    public static readonly System.Diagnostics.Stopwatch Wall = System.Diagnostics.Stopwatch.StartNew();

    public static async Task RunAsync(CatalogueEntry entry)
    {
        var started = Wall.Elapsed;
        HarnessIsolation.Passes.Begin(entry.Name);
        try { await entry.Run(); }
        catch (Exception ex) { Failed.Add(entry.Name); Console.WriteLine($"FAIL (suite) {entry.Name}: {ex.GetType().Name} {HarnessIsolation.Where(ex)}"); }
        finally
        {
            var took = Wall.Elapsed - started;
            Timings.Add((entry.Name, took));
            Ran.Add(entry.Name);
            // Not a PASS line, so it counts toward nothing; it lists every suite a run ran.
            Console.WriteLine($"SUITE {took.TotalSeconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)} s {entry.Name}");
        }
    }

    /// <summary>The suite a SUITE line says finished, or null for any other line.</summary>
    public static string? Finished(string line) =>
        System.Text.RegularExpressions.Regex.Match(line, @"^SUITE \d+\.\d s (.+)$") is { Success: true } match ? match.Groups[1].Value : null;
}

// `--only <words>` runs just the suites and top-level checks whose name holds one of the comma-separated words, case
// ignored (`--only Instagram,Receipt`), for working on one area. Such a run is never a release check: it ends with ONLY
// and what matched, not ALL, and it fails when nothing matched rather than passing with nothing run.
internal static class Only
{
    public static string[] Words { get; private set; } = [];
    public static bool Active => Words.Length > 0;
    public static readonly List<string> Matched = [];

    public static void Parse(string[] args)
    {
        var at = Array.IndexOf(args, "--only");
        if (at < 0) return;
        if (at + 1 >= args.Length || args[at + 1].StartsWith("--", StringComparison.Ordinal))
            throw new ArgumentException("--only needs the words to match, e.g. --only Instagram,Receipt");
        Words = args[at + 1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>Whether a word names <paramref name="name"/>, without counting it as matched.</summary>
    public static bool Names(string name) => Words.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase));

    public static bool Runs(string name)
    {
        if (!Active) return true;
        if (!Names(name)) return false;
        Matched.Add(name);
        return true;
    }
}

// The suites keep their own counters and print their own PASS lines, and none returns a count, so the run's total is
// counted where every one of them ends up: the PASS lines written to standard output.
//
// It also times each check that passes, as the time since the PASS or FAIL line before it or since its suite began, since
// those are the only marks every suite leaves. Unchecked, the run grew from about 60 s to 410 s in eleven days, nearly all of the growth checks sitting
// through the app's real timers (12 s of outbox lookups, the protocol client's 12 s cancel grace), and nothing said so.
// A check over Budget fails the run, unless it was only held up by a busy PC: HarnessRun runs its suite again alone, where
// a real timer takes just as long. The fix is the timer's property set short in the check (Quick.cs), not a larger budget.
internal sealed class PassCounter(TextWriter inner) : TextWriter
{
    public static readonly TimeSpan Budget = TimeSpan.FromSeconds(5);
    int passes;
    readonly object timing = new();
    long previous = System.Diagnostics.Stopwatch.GetTimestamp();
    public int Count => Volatile.Read(ref passes);
    string suite = "";
    /// <summary>A suite starts: its first check's time counts from here, so the end of the suite before it isn't billed
    /// to it, nor a wait for another run's lock (HarnessLock).</summary>
    public void Begin(string name) { lock (timing) { suite = name; previous = System.Diagnostics.Stopwatch.GetTimestamp(); } }
    public volatile string? Tag;
    public List<SlowCheck> Slow { get; } = [];
    /// <summary>The checks left out and why, as their SKIP lines say.</summary>
    public List<string> Skipped { get; } = [];
    public (string Line, TimeSpan Took) Longest { get; private set; } = ("", TimeSpan.Zero);
    /// <summary>The output itself, for lines another process already counted and timed (a shard's).</summary>
    public TextWriter Inner => inner;
    public override System.Text.Encoding Encoding => inner.Encoding;
    public override void Write(char value) => inner.Write(value);
    public override void Write(char[] buffer, int index, int count) => inner.Write(buffer, index, count);
    public override void Write(string? value) => inner.Write(value);
    public override void WriteLine(string? value)
    {
        if (value is not null && value.StartsWith("PASS ", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref passes);
            // A protocol suite run over a real pipe or TCP+TLS (ProtocolRig) says so on its lines.
            if (Tag is { } tag) value = "PASS " + tag + " " + value[5..];
        }
        if (value is not null && value.StartsWith("SKIP ", StringComparison.Ordinal)) lock (timing) Skipped.Add(value[5..]);
        if (value is not null && (value.StartsWith("PASS ", StringComparison.Ordinal) || value.StartsWith("FAIL ", StringComparison.Ordinal)))
            lock (timing)
            {
                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                var took = System.Diagnostics.Stopwatch.GetElapsedTime(previous, now);
                previous = now;
                // A failed check's time is its wait running out, and it fails the run by itself.
                if (value.StartsWith("PASS ", StringComparison.Ordinal))
                {
                    var line = value.Length > 140 ? value[..137] + "..." : value;
                    if (took > Longest.Took) Longest = (line, took);
                    if (took > Budget) Slow.Add(new(suite, line, took.TotalSeconds));
                }
            }
        inner.WriteLine(value);
    }
    public override void Flush() => inner.Flush();
}
