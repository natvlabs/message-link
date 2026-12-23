using System.Buffers.Binary;
using System.Diagnostics;
using MessageLink.App.Services;

// A recording's waveform is decoded in memory to a bounded size: an ordinary one gives its levels and length, and a small file holding more than
// that gives nothing, soon and without the memory the whole of it would take. Synthetic tones and silence, encoded here by hand: MediaTranscoder makes
// a graphics device for each of its jobs, and enough of them at once can take the display driver down.
internal static class RecordingWaveformCheck
{
    public static async Task RunAsync()
    {
        Check(GraphicsDrivers().Count == 0, "a graphics driver was loaded already, so this can't tell whether reading a recording loads one");
        // A second of a quiet tone, then a second of a loud one.
        var tone = Wav(TimeSpan.FromSeconds(2), sample => (short)((sample < 8000 ? 2000 : 20000) * Math.Sin(sample * 2 * Math.PI * 440 / 8000)));
        foreach (var recording in new[] { tone, Flac(tone) })
        {
            var wave = await RecordingWaveform.ReadAsync(recording, 48, CancellationToken.None) ?? throw new Exception("An ordinary recording has no waveform");
            Check(Math.Abs(wave.Length.TotalSeconds - 2) < 0.2, $"two seconds read as {wave.Length}");
            NoGraphics();
            Check(wave.Levels.Length == 48 && wave.Levels[5] < 0.2 && wave.Levels[40] > 0.9, "the quiet and loud halves read alike");
        }
        Check(await RecordingWaveform.ReadAsync([1, 2, 3, 4], 48, CancellationToken.None) is null, "bytes that are no recording gave a waveform");
        Console.WriteLine("PASS A recording's waveform and length are read from WAV and FLAC, and nothing from what is neither");
        // What a phone's voice message is, sound in an MP4, and what other apps send, Ogg, which Windows reads only with its Web Media Extensions.
        var spoken = await RecordingWaveform.ReadAsync(File.ReadAllBytes(Repository("docker/messages-server/video-still/tests/samples/sound.mp4")), 48, CancellationToken.None)
            ?? throw new Exception("Sound in an MP4 has no waveform");
        NoGraphics();
        Check(Math.Abs(spoken.Length.TotalSeconds - 1) < 0.2, $"one second of sound in an MP4 read as {spoken.Length}");
        var ogg = await RecordingWaveform.ReadAsync(File.ReadAllBytes(Repository("third_party/mautrix-meta/pkg/messagix/bloks/debug_captcha.ogg")), 48, CancellationToken.None);
        NoGraphics();
        Console.WriteLine($"PASS Sound in an MP4 is read ({spoken.Length.TotalSeconds:0.0} s); Ogg on this PC: {(ogg is null ? "not read" : $"read ({ogg.Length.TotalSeconds:0.0} s)")}");

        var (within, past) = (Flac(Wav(TimeSpan.FromMinutes(29), _ => 0)), Flac(Wav(TimeSpan.FromMinutes(75), _ => 0)));
        var before = GC.GetTotalAllocatedBytes();
        Check(await RecordingWaveform.ReadAsync(within, 96, CancellationToken.None) is { Levels.Length: 96 } half && Math.Abs(half.Length.TotalMinutes - 29) < 0.1,
            "29 minutes gave no waveform");
        var whole = GC.GetTotalAllocatedBytes() - before;
        Check(past.Length < 2 * 1024 * 1024, "the long recording is not a small file");
        before = GC.GetTotalAllocatedBytes();
        var timer = Stopwatch.StartNew();
        Check(await RecordingWaveform.ReadAsync(past, 96, CancellationToken.None) is null, "a recording past the longest gave a waveform");
        var stopped = GC.GetTotalAllocatedBytes() - before;
        // Decoded to its end it would take two and a half times what 29 minutes take.
        Check(stopped < whole * 1.5, $"a recording past the longest took {stopped >> 20} MB, and one within it {whole >> 20} MB");
        Console.WriteLine($"PASS A {past.Length / 1024} KB recording of 75 minutes stops at the longest a waveform is drawn for ({timer.ElapsedMilliseconds} ms)");

        await UnfinishedAsync(tone);

        using var cancelled = new CancellationTokenSource();
        var left = RecordingWaveform.ReadAsync(within, 48, cancelled.Token);
        cancelled.Cancel();
        try { await left; Check(false, "a cancelled read gave an answer"); } catch (OperationCanceledException) { }
        Check(await RecordingWaveform.ReadAsync(tone, 48, CancellationToken.None) is not null, "a cancelled read held up the next");
        Console.WriteLine("PASS A waveform no longer wanted stops, and the next recording is read");
        await StalledAsync(tone);
        await LeftAsTheyBeginAsync();
        NoGraphics();
        Console.WriteLine("PASS No graphics driver was in the process after any recording");
    }

    // Looked at as soon as a recording has been read, so that a check gone wrong stops at its first.
    private static void NoGraphics() => Check(GraphicsDrivers().Count == 0, "reading a recording loaded a graphics driver: " + string.Join(", ", GraphicsDrivers()));

    // A Direct3D device on the graphics card brings its driver's own module into the process, which stays while the device does.
    private static HashSet<string> GraphicsDrivers()
    {
        string[] starts = ["nvwgf", "nvldumd", "atidx", "amdxx", "atiuxp", "igd", "igc", "qcdx"];
        using var self = Process.GetCurrentProcess();
        return [.. self.Modules.Cast<ProcessModule>().Select(module => module.ModuleName.ToLowerInvariant()).Where(name => starts.Any(start => name.StartsWith(start, StringComparison.Ordinal)))];
    }

    // A decode Windows never ends, whatever it is told: one left by its message and one that runs out of time. Each gives up its place.
    private static async Task StalledAsync(byte[] tone)
    {
        var never = new TaskCompletionSource<RecordingWaveform?>();
        var soon = TimeSpan.FromSeconds(5);
        using var leaving = new CancellationTokenSource();
        var begun = new TaskCompletionSource();
        var left = RecordingWaveform.InTurnAsync(_ => { begun.SetResult(); return never.Task; }, TimeSpan.FromMinutes(5), leaving.Token);
        await begun.Task;
        var next = RecordingWaveform.ReadAsync(tone, 48, CancellationToken.None);
        await Task.Delay(100);
        Check(!next.IsCompleted, "two recordings were decoded at once");
        leaving.Cancel();
        try { await left.WaitAsync(soon); Check(false, "a cancelled read gave an answer"); }
        catch (OperationCanceledException) { }
        catch (TimeoutException) { Check(false, "a cancelled read waited for a decode that never ends"); }
        Check(await next.WaitAsync(soon) is not null, "a decode that never ends held up the next recording once it was cancelled");

        // The wait for a place is not the recording's own time: the second waits longer than it may decode, and is still read.
        var timer = Stopwatch.StartNew();
        var told = new TaskCompletionSource();
        var stalled = RecordingWaveform.InTurnAsync(stop => { stop.Register(told.SetResult); return never.Task; }, TimeSpan.FromSeconds(1), CancellationToken.None);
        var waited = RecordingWaveform.InTurnAsync(async stop => { await Task.Delay(300, stop); return new([1], TimeSpan.Zero); }, TimeSpan.FromSeconds(0.9), CancellationToken.None);
        try { Check(await stalled.WaitAsync(soon) is null, "a decode that never ends gave a waveform"); }
        catch (TimeoutException) { Check(false, "a decode that never ends has no time limit"); }
        Check(await waited.WaitAsync(soon) is not null, "the wait for a place counted against the next recording");
        await told.Task.WaitAsync(soon);
        Check(await RecordingWaveform.ReadAsync(tone, 48, CancellationToken.None).WaitAsync(soon) is not null, "a decode that ran out of time held up the next recording");
        never.SetResult(null);
        Console.WriteLine($"PASS A decode that never ends gives up its place when cancelled and when its time is out ({timer.ElapsedMilliseconds} ms)");
    }

    // Decodes Windows never ends, left again and again: only so many are kept, and past those a recording is told at once that there is no room.
    private static async Task UnfinishedAsync(byte[] tone)
    {
        var soon = TimeSpan.FromSeconds(5);
        var begun = new List<(TaskCompletionSource<RecordingWaveform?> End, CancellationToken Stop)>();
        var refused = 0;
        Task<RecordingWaveform?> Never(CancellationToken stop)
        {
            var end = new TaskCompletionSource<RecordingWaveform?>();
            begun.Add((end, stop));
            return end.Task;
        }
        for (var visit = 0; visit < 40; visit++)
        {
            // The first runs out of time; the others are scrolled away from once they have begun.
            using var leaving = new CancellationTokenSource();
            var before = begun.Count;
            var read = RecordingWaveform.InTurnAsync(Never, visit == 0 ? TimeSpan.FromMilliseconds(50) : TimeSpan.FromMinutes(5), leaving.Token);
            if (visit > 0)
            {
                Check(SpinWait.SpinUntil(() => read.IsCompleted || begun.Count > before, soon), "a recording waited where there was no room");
                if (read.IsCompleted) refused++;
                leaving.Cancel();
            }
            try { Check(await read.WaitAsync(soon) is null, "a decode that never ends gave a waveform"); }
            catch (OperationCanceledException) { }
        }
        Check(begun.Count == RecordingWaveform.MostUnfinished, $"{begun.Count} decodes that never end were kept, and {RecordingWaveform.MostUnfinished} may be");
        Check(refused == 40 - begun.Count, "a recording with no room was not told so at once");
        Check(SpinWait.SpinUntil(() => begun.All(decode => decode.Stop.IsCancellationRequested), soon), "a decode nobody waits for was not told to stop");

        // A row on screen meanwhile: no waveform now, and its next visit reads it once one of those decodes has ended.
        var row = new OnScreenRead();
        RecordingWaveform? wave = null;
        Task Visit() => row.StartAsync(async token => wave = await RecordingWaveform.ReadAsync(tone, 48, token)).WaitAsync(soon);
        await Visit();
        Check(wave is null, "a recording was decoded where there was no room");
        begun[0].End.SetResult(null);
        var ended = Stopwatch.StartNew();
        while (wave is null && ended.Elapsed < soon) { row.Stop(); await Visit(); await Task.Delay(10); }
        Check(wave is not null, "a decode that ended did not make room for a recording's next visit");
        foreach (var decode in begun.Skip(1)) decode.End.SetResult(null);
        Console.WriteLine($"PASS {RecordingWaveform.MostUnfinished} decodes that never end are kept at most, and one that ends makes room for the next visit");
    }

    // Real recordings left as they begin: each ends by itself and gives its room back before the next.
    private static async Task LeftAsTheyBeginAsync()
    {
        var recording = Flac(Wav(TimeSpan.FromMinutes(5), sample => (short)(9000 * Math.Sin(sample * 0.3))));
        for (var visit = 0; visit < 20; visit++)
        {
            using var leaving = new CancellationTokenSource();
            var read = RecordingWaveform.ReadAsync(recording, 48, leaving.Token);
            await Task.Delay(visit);
            leaving.Cancel();
            try { await read; } catch (OperationCanceledException) { }
            Check(SpinWait.SpinUntil(() => RecordingWaveform.Unfinished == 0, TimeSpan.FromSeconds(5)), $"recording {visit + 1}, left as it began, never ended");
            NoGraphics();
        }
        Check(await RecordingWaveform.ReadAsync(recording, 48, CancellationToken.None) is { Length.TotalMinutes: > 4.9 }, "no recording was read after those left as they began");
        Console.WriteLine("PASS Recordings left as they begin end by themselves");
    }

    private static byte[] Wav(TimeSpan length, Func<int, short> sample)
    {
        var samples = (int)(length.TotalSeconds * 8000);
        var wav = new byte[44 + samples * 2];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), wav.Length - 8);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), 8000);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), 16000);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), samples * 2);
        for (var i = 0; i < samples; i++) BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + i * 2), sample(i));
        return wav;
    }

    // The same samples as FLAC, 4,096 to a frame: a frame of one value is written as that value alone, any other as it is.
    private static byte[] Flac(byte[] wav)
    {
        const int most = 4096;
        var samples = (wav.Length - 44) / 2;
        var file = new List<byte>("fLaC"u8.ToArray()) { 0x80, 0, 0, 34, most >> 8, most & 255, most >> 8, most & 255, 0, 0, 0, 0, 0, 0 };
        // 8,000 samples a second (20 bits), one channel (3), 16 bits each (5), and how many there are (36).
        var facts = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(facts, 8000UL << 44 | 15UL << 36 | (uint)samples);
        file.AddRange(facts);
        file.AddRange(new byte[16]);
        for (var (number, at) = (0, 0); at < samples; number++, at += most)
        {
            var count = Math.Min(most, samples - at);
            var pcm = wav.AsSpan(44 + at * 2, count * 2);
            List<byte> frame = [0xFF, 0xF8, 0x74, 0x08];
            if (number < 0x80) frame.Add((byte)number);
            else if (number < 0x800) frame.AddRange([(byte)(0xC0 | number >> 6), (byte)(0x80 | number & 63)]);
            else frame.AddRange([(byte)(0xE0 | number >> 12), (byte)(0x80 | number >> 6 & 63), (byte)(0x80 | number & 63)]);
            frame.AddRange([(byte)(count - 1 >> 8), (byte)(count - 1)]);
            frame.Add((byte)Crc(frame, 8, 0x07));
            var same = !pcm[2..].ContainsAnyExcept(pcm[0]) && pcm[0] == pcm[1];
            frame.Add((byte)(same ? 0x00 : 0x02));
            for (var sample = 0; sample < (same ? 1 : count); sample++) frame.AddRange([pcm[sample * 2 + 1], pcm[sample * 2]]);
            var check = Crc(frame, 16, 0x8005);
            file.AddRange(frame);
            file.AddRange([(byte)(check >> 8), (byte)check]);
        }
        return [.. file];
    }

    private static int Crc(List<byte> bytes, int width, int polynomial)
    {
        var crc = 0;
        foreach (var value in bytes)
        {
            crc ^= value << width - 8;
            for (var bit = 0; bit < 8; bit++) crc = (crc << 1 ^ ((crc >> width - 1 & 1) != 0 ? polynomial : 0)) & (1 << width) - 1;
        }
        return crc;
    }

    private static string Repository(string path)
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) folder = folder.Parent;
        return Path.Combine(folder?.FullName ?? throw new Exception("Not inside the repository"), path);
    }

    private static void Check(bool value, string what) { if (!value) throw new Exception("Recording waveform check failed: " + what); }
}
