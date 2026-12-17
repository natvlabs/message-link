using System.Diagnostics;
using System.Text;
using MessageLink.Server.Linux;

// The Linux server's side of making a still from a video a stranger sent: it trusts nothing the decoder does. The
// decoder here is this harness started again, behaving well and badly. The real one, and the isolation it puts itself
// in, are checked where the image is built (docker/messages-server/video-still/tests).
internal static class ConfinedVideoChecks
{
    private const string Flag = "--video-decoder-stand-in";
    private const string Ready = "messages-video-still confined\n";
    private static readonly byte[] Picture = [0xFF, 0xD8, 0xFF, 0xE0, 7, 7, 7];

    private static void Check(bool condition, string what) { if (!condition) throw new InvalidOperationException("Confined video assertion failed: " + what); }

    public static async Task RunAsync()
    {
        Command();
        Availability();
        await PictureAsync();
        await FailuresAsync();
        await LeavingAsync();
        await LeavingAsItEndsAsync();
    }

    private static void Command()
    {
        Environment.SetEnvironmentVariable("MESSAGELINK_CHECK_SECRET", "kept");
        try
        {
            var start = ConfinedVideoFrameExtractor.StartInfo("/app/messages-video-still", 960);
            Check(start.FileName == "/app/messages-video-still" && start.ArgumentList.SequenceEqual(["960"]) && start.Arguments.Length == 0, "more than the longest side is said to it");
            Check(start.Environment.Count == 0, "it is given something of the server's environment");
            Check(!start.UseShellExecute && start.RedirectStandardInput && start.RedirectStandardOutput, "it is not on pipes of its own");
        }
        finally { Environment.SetEnvironmentVariable("MESSAGELINK_CHECK_SECRET", null); }
        Console.WriteLine("PASS The video decoder is started with the longest side, two pipes and an empty environment");
    }

    private static void Availability()
    {
        var log = new List<string>();
        Check(ConfinedVideoFrameExtractor.Create(Path.Combine(AppContext.BaseDirectory, "no-such-decoder"), log.Add) is null
            && log.SequenceEqual(["server video_stills off reason=no_decoder"]), "a server without the decoder: " + string.Join("|", log));
        using (var world = new World("refuses"))
            Check(world.Extractor is null && world.Log.SequenceEqual(["server video_stills off reason=isolation"]) && world.Received == 0, "a decoder that couldn't confine itself: " + world.Said);
        using (var world = new World("unconfined"))
            Check(world.Extractor is null && world.Log is ["server video_stills off reason=exit_0"], "a decoder that never said it was confined: " + world.Said);
        using (var world = new World("silent", TimeSpan.FromMilliseconds(400)))
            Check(world.Extractor is null && world.Log is ["server video_stills off reason=timeout"] && world.AllEnded, "a decoder that says nothing: " + world.Said);
        using (var world = new World("good"))
            Check(world.Extractor is not null && world.Log.SequenceEqual(["server video_stills on"]) && world.AllEnded, "a confined decoder: " + world.Said);
        Console.WriteLine("PASS A server whose decoder is missing, silent or can't confine itself makes no stills, and says why");
    }

    private static async Task PictureAsync()
    {
        using var world = new World("good");
        var video = new byte[3 * 1024 * 1024];
        new Random(1).NextBytes(video);
        var picture = await world.ExtractAsync(video);
        Check(picture is not null && picture.SequenceEqual(Picture), "the picture");
        Check(world.Received == video.Length && world.AllEnded, "the whole video reached it, and it ended: " + world.Received);
        Check(world.Log.Count == 1, "a picture made says nothing here: " + world.Said);
        Console.WriteLine("PASS The decoder is sent the whole video and its picture comes back");
    }

    private static async Task FailuresAsync()
    {
        var video = new byte[3 * 1024 * 1024];
        // After a good start, each of these meets the next video: what it does, and what the log says of it.
        foreach (var (behavior, said) in new (string, string?)[]
        {
            ("no-picture", null), ("crashes", "exit_159"), ("not-a-picture", "output"), ("fails-after-a-picture", "exit_3"),
            ("floods", "output"), ("refuses", "isolation"), ("unconfined", "exit_0"),
        })
        {
            using var world = new World("good") { Next = behavior };
            var began = Stopwatch.GetTimestamp();
            Check(await world.ExtractAsync(video) is null, behavior + " gave a picture");
            Check(world.Log.Skip(1).SequenceEqual(said is null ? [] : ["server video_still failed reason=" + said]), behavior + ": " + world.Said);
            Check(world.AllEnded && Stopwatch.GetElapsedTime(began) < TimeSpan.FromSeconds(10), behavior + " was left running, or ended late");
            if (behavior is "refuses" or "unconfined") Check(world.Received == 0, behavior + " was sent the video");
        }
        Console.WriteLine("PASS A decoder that crashes, floods, lies or isn't confined gives no picture, is ended, and the server goes on");
        // One that never ends, one that never reads what it is sent, and one that never says anything: each waits out
        // the whole time, so together.
        await Task.WhenAll(new[] { "hangs", "deaf", "silent" }.Select(async behavior =>
        {
            using var world = new World("good", TimeSpan.FromSeconds(3)) { Next = behavior };
            Check(await world.ExtractAsync(video) is null && world.AllEnded && world.Log[^1] == "server video_still failed reason=timeout", behavior + ": " + world.Said);
        }));
        Console.WriteLine("PASS A decoder that never ends, never reads or never speaks is ended in time");
        using (var world = new World("good"))
        {
            var started = world.Started;
            Check(await world.ExtractAsync([]) is null && await world.ExtractAsync(new byte[ConfinedVideoFrameExtractor.LargestVideo + 1]) is null && world.Started == started,
                "a decoder was started for nothing, or for a video over the limit");
        }
        Console.WriteLine("PASS An empty video, or one over the size limit, starts no decoder");
    }

    private static async Task LeavingAsync()
    {
        using var world = new World("good") { Next = "hangs" };
        using var gone = new CancellationTokenSource();
        var asked = world.ExtractAsync(new byte[16], gone.Token);
        while (world.Started < 2) await Task.Delay(5);
        gone.Cancel();
        try { await asked; throw new InvalidOperationException("Confined video assertion failed: expected cancellation"); } catch (OperationCanceledException) { }
        Check(world.AllEnded && world.Log.Count == 1, "a decoder nobody waits for was left running, or logged: " + world.Said);
        Console.WriteLine("PASS Leaving ends the decoder at once and is no failure");
    }

    // The decoder is seen to end before the wait for it hears that nobody is waiting: a callback added after the
    // extractor's own runs first, so the decoder is gone by the time the extractor is told.
    private static async Task LeavingAsItEndsAsync()
    {
        using var world = new World("good") { Next = "hangs" };
        using var gone = new CancellationTokenSource();
        var asked = world.ExtractAsync(new byte[16], gone.Token);
        while (world.Received != 16 && !asked.IsCompleted) await Task.Delay(5);
        using (gone.Token.Register(() => { world.EndLast(); Task.WaitAny(asked, Task.Delay(3000)); })) gone.Cancel();
        try { await asked; throw new InvalidOperationException("Confined video assertion failed: a decoder ended for nobody was an answer: " + world.Said); } catch (OperationCanceledException) { }
        Check(world.AllEnded && world.Log.Count == 1, "a decoder that ended as its caller left was logged: " + world.Said);
        Console.WriteLine("PASS A decoder that ends as its caller leaves is no failure either");
    }

    // One extractor over stand-in decoders, each a process of its own.
    private sealed class World : IDisposable
    {
        private readonly string received = Path.Combine(Path.GetTempPath(), "MessageLink-video-decoder-" + Guid.NewGuid().ToString("N"));
        private readonly List<Process> processes = [];
        private readonly List<Stream> pipes = [];

        public World(string behavior, TimeSpan? longest = null)
        {
            Next = behavior;
            // The program only has to be there: the stand-in is started in its place.
            Extractor = ConfinedVideoFrameExtractor.Create(Environment.ProcessPath!, Log.Add, Launch, longest);
        }

        public ConfinedVideoFrameExtractor? Extractor { get; }
        public string Next { get; init; }
        public List<string> Log { get; } = [];
        public string Said => string.Join("|", Log);
        public int Started { get { lock (processes) return processes.Count; } }
        // 0 too before the decoder has written it, which reading it here never stops it doing.
        public long Received
        {
            get
            {
                try
                {
                    using var file = new StreamReader(new FileStream(received, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                    return long.TryParse(file.ReadToEnd(), out var count) ? count : 0;
                }
                catch (IOException) { return 0; }
            }
        }
        public void EndLast() { lock (processes) processes[^1].Kill(); }
        // The extractor lets go of its Process; the operating system says whether one is left. Its pipes are closed too:
        // Process leaves them to the garbage collector.
        public bool AllEnded { get { lock (processes) return processes.All(process => process.WaitForExit(2000)) && pipes.All(pipe => !pipe.CanRead && !pipe.CanWrite); } }

        public Task<byte[]?> ExtractAsync(byte[] video, CancellationToken token = default) => Extractor!.ExtractJpegAsync(video, "video/mp4", 960, token);

        private Process Launch(ProcessStartInfo given)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = given.UseShellExecute, CreateNoWindow = given.CreateNoWindow, RedirectStandardInput = given.RedirectStandardInput, RedirectStandardOutput = given.RedirectStandardOutput,
            };
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(ConfinedVideoChecks).Assembly.Location);
            foreach (var argument in new[] { Flag, Next, received }) start.ArgumentList.Add(argument);
            var process = Process.Start(start)!;
            lock (processes) { processes.Add(Process.GetProcessById(process.Id)); pipes.AddRange([process.StandardInput.BaseStream, process.StandardOutput.BaseStream]); }
            return process;
        }

        public void Dispose()
        {
            lock (processes) foreach (var process in processes) process.Dispose();
            File.Delete(received);
        }
    }

    public static bool IsChild(string[] args) => args is [Flag, ..];

    // The stand-in decoder: what it does, and where it writes how many bytes it was sent.
    public static async Task<int> RunChildAsync(string[] args)
    {
        var (behavior, received) = (args[1], args[2]);
        await using var input = Console.OpenStandardInput();
        await using var output = Console.OpenStandardOutput();
        async Task Say(string words) { await output.WriteAsync(Encoding.ASCII.GetBytes(words)); await output.FlushAsync(); }
        async Task Take()
        {
            var piece = new byte[64 * 1024];
            long count = 0;
            while (await input.ReadAsync(piece) is > 0 and var read) { count += read; if (behavior == "refuses") await Note(count); }
            await Note(count);
        }
        Task Note(long count) => File.WriteAllTextAsync(received, count.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (behavior == "silent") { await Task.Delay(TimeSpan.FromSeconds(30)); return 0; }
        if (behavior == "refuses") { _ = Take(); await Task.Delay(200); return 2; }
        if (behavior == "unconfined") { await Say("messages-video-still ready....\n"); await Take(); return 0; }
        await Say(Ready);
        // As the kernel ends one that made a forbidden call: 128 and SIGSYS.
        if (behavior == "crashes") return 159;
        if (behavior == "deaf") { await Task.Delay(TimeSpan.FromSeconds(30)); return 0; }
        await Take();
        switch (behavior)
        {
            case "no-picture": return 1;
            case "not-a-picture": await Say("a sentence"); return 0;
            case "hangs": await Task.Delay(TimeSpan.FromSeconds(30)); return 0;
            case "floods":
                for (var piece = new byte[1 << 20]; ;) await output.WriteAsync(piece);
        }
        await output.WriteAsync(Picture);
        return behavior == "fails-after-a-picture" ? 3 : 0;
    }
}
