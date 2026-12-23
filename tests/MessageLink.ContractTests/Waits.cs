using System.Diagnostics;
using System.Runtime.CompilerServices;

// The harness's one way to wait: for a condition to hold, or for a task the code under test completes. Every suite
// reaches it as plain `Until(...)` and `Within(...)` (the global using in GlobalUsings.cs).
//
// It has one patience, long enough for a PC loaded with other work, since a check that passes never spends it; the
// 5 s budget per check (PassCounter) is what keeps waits short, and a wait that holds late shows there as SLOW rather
// than failing as a timeout. A wait that runs out names what it waited for, the condition's own text, how many answers
// it had and the last value it saw.
//
// That something does not happen is never shown by waiting a while and looking: wait for the fence the code gives (an
// Idle or Settled task, a line it writes when it has decided) and then look. Where no fence exists the check keeps its
// fixed wait with a comment saying why.
internal static class Waits
{
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    // Polled: the conditions read state the code under test changes on its own threads. A millisecond asks for the
    // timer's shortest tick (about 15 ms on Windows unless something raised the resolution).
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(1);

    /// <summary>Waits until <paramref name="condition"/> holds.</summary>
    public static Task Until(Func<bool> condition, string? what = null, [CallerArgumentExpression(nameof(condition))] string expression = "") =>
        Until(condition, answer => answer, what, expression);

    /// <summary>Waits until <paramref name="condition"/> holds, asking it again once each answer has come.</summary>
    public static Task Until(Func<Task<bool>> condition, string? what = null, [CallerArgumentExpression(nameof(condition))] string expression = "") =>
        Until(condition, answer => answer, what, expression);

    /// <summary>Waits until what <paramref name="read"/> returns <paramref name="holds"/>, and returns it. A wait that
    /// runs out names the last value read.</summary>
    public static async Task<T> Until<T>(Func<T> read, Func<T, bool> holds, string? what = null, [CallerArgumentExpression(nameof(holds))] string expression = "")
    {
        var clock = Stopwatch.StartNew();
        for (var answers = 1; ; answers++)
        {
            var seen = read();
            if (holds(seen)) return seen;
            if (clock.Elapsed > Patience) throw NeverHeld(what, expression, answers, seen);
            await Task.Delay(Poll);
        }
    }

    /// <summary>Waits until what <paramref name="read"/> answers <paramref name="holds"/>, and returns it.</summary>
    public static async Task<T> Until<T>(Func<Task<T>> read, Func<T, bool> holds, string? what = null, [CallerArgumentExpression(nameof(holds))] string expression = "")
    {
        var clock = Stopwatch.StartNew();
        T seen = default!;
        for (var answers = 1; ; answers++)
        {
            // A question counts against the patience too, so one that is never answered still ends the wait. After earlier
            // answers it is the condition that never held: the last question often has next to no time left.
            var asked = read();
            var left = Patience - clock.Elapsed;
            try { seen = await asked.WaitAsync(left > TimeSpan.Zero ? left : TimeSpan.Zero); }
            catch (TimeoutException) when (!asked.IsFaulted) { throw answers == 1 ? RanOut(what, expression, "was never answered") : NeverHeld(what, expression, answers - 1, seen); }
            if (holds(seen)) return seen;
            if (clock.Elapsed > Patience) throw NeverHeld(what, expression, answers, seen);
            await Task.Delay(Poll);
        }
    }

    /// <summary>Waits for <paramref name="task"/>, which the code under test completes. Its failure is thrown as it
    /// is.</summary>
    public static async Task Within(Task task, string? what = null, [CallerArgumentExpression(nameof(task))] string expression = "")
    {
        try { await task.WaitAsync(Patience); }
        catch (TimeoutException) when (!task.IsCompleted) { throw RanOut(what, expression, "never completed"); }
    }

    /// <summary>Waits for <paramref name="task"/> and returns its result.</summary>
    public static async Task<T> Within<T>(Task<T> task, string? what = null, [CallerArgumentExpression(nameof(task))] string expression = "")
    {
        try { return await task.WaitAsync(Patience); }
        catch (TimeoutException) when (!task.IsCompleted) { throw RanOut(what, expression, "never completed"); }
    }

    private static TimeoutException NeverHeld(string? what, string expression, int answers, object? seen) =>
        RanOut(what, expression, "never held", $"; answers: {answers}; last seen: {Show(seen)}");

    private static TimeoutException RanOut(string? what, string expression, string verb, string rest = "") =>
        new($"{what ?? "a wait"} {verb} in {Patience.TotalSeconds:0} s ({expression.ReplaceLineEndings(" ")}){rest}");

    private static string Show(object? value) => value switch
    {
        null => "null",
        string text => '"' + text + '"',
        System.Collections.IEnumerable items => "[" + string.Join(", ", items.Cast<object?>().Take(10).Select(Show)) + "]",
        _ => value.ToString() ?? "",
    };
}
