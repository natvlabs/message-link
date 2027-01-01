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

        Saying();

        // An ordinary line and a heading still move at their original pace at 60 Hz.
        var line = HermesRevealHeight.Next(100, 119, 1.0 / 60, hasBlocks: true);
        var heading = HermesRevealHeight.Next(100, 140, 1.0 / 60, hasBlocks: true);
        if (line is not (>= 104 and <= 104.1) || heading is not (>= 108.4 and <= 108.5))
            throw new Exception($"Ordinary Hermes reveal changed pace: line={line} heading={heading}.");
        Console.WriteLine("PASS Hermes reply height keeps pace and settles without jumping after missed frames or reflow");
    }

    // The line beside the dots. The phone's SayingRevealTest holds its own reveal to the same cases.
    private static void Saying()
    {
        static void Is(SayingReveal line, string shown, string what)
        {
            if (line.Shown != shown) throw new Exception($"{what}: \"{line.Shown}\" instead of \"{shown}\".");
        }
        var frame = TimeSpan.FromMilliseconds(15);
        var line = new SayingReveal();
        line.Take("Let me check the logs.");
        Is(line, "Let", "The first word at once");
        for (var i = 0; i < 5; i++) line.Advance(frame);
        Is(line, "Let me check", "Half way at 75 ms, in whole words");
        for (var i = 0; i < 6; i++) line.Advance(frame);
        Is(line, "Let me check the logs.", "All of it by 165 ms");
        if (line.Moving) throw new Exception("A line that is all out still asks for frames.");

        line.Take("Let me check the logs. Then");
        Is(line, "Let me check the logs.", "Words that carry on leave those showing");
        line.Finish();
        Is(line, "Let me check the logs. Then", "Without animation, all of it");

        line.Take("Nothing odd there.");
        Is(line, "Nothing", "Another sentence starts over");
        line.Take("Look at **logs");
        line.Finish();
        line.Take("Look at logs first.");
        Is(line, "Look at ", "Marks that close leave the words before them");
        line.Take(null);
        if (line.Shown != "" || line.Moving) throw new Exception("No words left something behind.");

        // Ten characters every 100 ms: it never catches up and stops between them.
        var said = "";
        for (var lump = 0; lump < 12; lump++)
        {
            line.Take(said += "four five ");
            for (var i = 0; i < 6; i++) line.Advance(TimeSpan.FromMilliseconds(100.0 / 6));
            if (!line.Moving) throw new Exception($"The line stood still after lump {lump}.");
        }
        Console.WriteLine("PASS Hermes line beside the dots: words flow between updates, carry on from those showing, and start over for another sentence");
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
