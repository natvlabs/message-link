using MessageLink.Presentation.Services;

internal static class HermesRevealChecks
{
    public static void Run()
    {
        // Closing ** can finish the words before WinUI measures their replacement block.
        // There must be no height update or release on that frame, even from a zero start.
        foreach (var height in new[] { 100.0, 0.0 })
        {
            var next = HermesRevealHeight.Next(height, 0, 1.0 / 60, hasBlocks: true);
            if (next is not null)
                throw new Exception($"An unmeasured reply advanced from {height} to {next} before layout.");
        }
        if (HermesRevealHeight.Next(0, 0, 1.0 / 60, hasBlocks: false) != 0)
            throw new Exception("An empty reply waited for a block that will never be laid out.");

        // A heading and its gap after one missed refresh at 60 Hz, several lines at once,
        // then a reflow that shortens the reply during a longer pause.
        Settle(100, 137, 1.0 / 30);
        Settle(137, 203, 1.0 / 60);
        Settle(203, 165.5, 0.1);

        // An ordinary line and a heading still move at their original pace at 60 Hz.
        var line = HermesRevealHeight.Next(100, 119, 1.0 / 60, hasBlocks: true);
        var heading = HermesRevealHeight.Next(100, 140, 1.0 / 60, hasBlocks: true);
        if (line is not (>= 104 and <= 104.1) || heading is not (>= 108.4 and <= 108.5))
            throw new Exception($"Ordinary Hermes reveal changed pace: line={line} heading={heading}.");
        Console.WriteLine("PASS Hermes reply height keeps pace and settles without jumping after missed frames or reflow");
    }

    private static void Settle(double height, double natural, double seconds)
    {
        for (var frame = 0; frame < 30; frame++)
        {
            if (HermesRevealHeight.Next(height, natural, seconds, hasBlocks: true) is not { } next)
                throw new Exception("A measured reply never advanced.");
            var step = Math.Abs(next - height);
            if (step > 12)
                throw new Exception($"A streamed reply moved the history by {step:0.#} px in one frame (most 12).");
            if (next == natural) return;
            height = next;
        }
        throw new Exception($"The streamed reply stopped at {height} instead of its natural height of {natural}.");
    }
}
