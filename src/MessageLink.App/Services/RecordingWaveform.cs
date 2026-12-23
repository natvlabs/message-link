using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace MessageLink.App.Services;

/// <summary>
/// What a recording shows before it plays: a level from 0 to 1 for each bar of its waveform, and how long it runs. Read by decoding it a piece at a
/// time (<see cref="AudioPieces"/>), away from the caller's thread and one recording at a time. A few kilobytes of audio can hold hours of it, and
/// Windows may never finish a piece, so decoding stops at <see cref="Longest"/> of audio and at <see cref="DecodeLimit"/> of its own time: a recording
/// that runs past either has no waveform here, and still plays.
/// </summary>
public sealed record RecordingWaveform(double[] Levels, TimeSpan Length)
{
    public static readonly TimeSpan Longest = TimeSpan.FromMinutes(30);
    // The longest recording takes about a second here; this leaves room for a far slower PC.
    private static readonly TimeSpan DecodeLimit = TimeSpan.FromSeconds(20);

    private static readonly SemaphoreSlim decoding = new(1, 1);
    // The decodes begun and not yet ended, in the whole app. One nobody waits for ends at its next piece; one Windows never gives a piece keeps its
    // recording and a thread.
    internal const int MostUnfinished = 4;
    private static readonly SemaphoreSlim room = new(MostUnfinished, MostUnfinished);
    internal static int Unfinished => MostUnfinished - room.CurrentCount;

    /// <summary>Null for a recording that runs past <see cref="Longest"/>, and for one Windows cannot decode or does not in time.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="token"/> was cancelled first, or the recording was not begun because
    /// <see cref="MostUnfinished"/> earlier ones have not ended. Either way it may be read on a later visit (<see cref="OnScreenRead"/>).</exception>
    public static Task<RecordingWaveform?> ReadAsync(byte[] recording, int bars, CancellationToken token) =>
        InTurnAsync(stop => Task.FromResult(Decode(recording, bars, stop)), DecodeLimit, token);

    // One decode at a time, each with the whole of its own limit: waiting for a place does not count. The place passes on when the decode is cancelled
    // or out of time, not when it has ended, which it may never do. Room is given back only by the decode's own end, and a recording that finds none
    // does not wait for it.
    internal static async Task<RecordingWaveform?> InTurnAsync(Func<CancellationToken, Task<RecordingWaveform?>> decode, TimeSpan limit, CancellationToken token)
    {
        await decoding.WaitAsync(token).ConfigureAwait(false);
        var stop = new CancellationTokenSource();
        try
        {
            if (!room.Wait(0)) throw new OperationCanceledException("Too many earlier recordings are still being decoded.");
            return await Task.Run(async () =>
            {
                try { return await decode(stop.Token); }
                finally { room.Release(); }
            }, CancellationToken.None).WaitAsync(limit, token).ConfigureAwait(false);
        }
        catch (TimeoutException) { return null; }
        finally
        {
            decoding.Release();
            _ = stop.CancelAsync();
        }
    }

    private static RecordingWaveform? Decode(byte[] recording, int bars, CancellationToken stop)
    {
        try
        {
            if (stop.IsCancellationRequested) return null;
            using var audio = new AudioPieces(recording);
            var loudness = new Loudness(audio.SampleRate);
            while (audio.Next(stop) is { } piece)
            {
                loudness.Add(piece, audio.Channels, audio.SampleBytes);
                if (loudness.Length > Longest) return null;
            }
            return loudness.Length > TimeSpan.Zero ? new RecordingWaveform(loudness.Levels(bars), loudness.Length) : null;
        }
        catch (Exception) { return null; }
    }

    // How loud a recording is through its length: the mean square of each 2 ms, so that hours of samples are never held.
    private sealed class Loudness(int sampleRate)
    {
        private const int PartsPerSecond = 500;
        private readonly int partFrames = Math.Max(1, sampleRate / PartsPerSecond);
        private readonly List<float> parts = [];
        private long frames;
        private double sum;
        private int inPart;

        public TimeSpan Length => TimeSpan.FromSeconds(frames / (double)sampleRate);

        // PCM as Windows gives it: whole frames, a sample of each channel in turn.
        public void Add(ReadOnlySpan<byte> pcm, int channels, int sampleBytes)
        {
            for (; pcm.Length >= channels * sampleBytes; pcm = pcm[(channels * sampleBytes)..])
            {
                double value = 0;
                for (var channel = 0; channel < channels; channel++) value += Sample(pcm.Slice(channel * sampleBytes, sampleBytes));
                value /= channels;
                sum += value * value;
                frames++;
                if (++inPart == partFrames) EndPart();
            }
        }

        private void EndPart()
        {
            parts.Add((float)(sum / inPart));
            (sum, inPart) = (0, 0);
        }

        // Each bar's loudness (RMS) against the loudest bar's, never so low that the bar disappears.
        public double[] Levels(int bars)
        {
            if (inPart > 0) EndPart();
            var levels = new double[bars];
            var peak = 0d;
            for (var bar = 0; bar < bars; bar++)
            {
                var start = Math.Min(parts.Count - 1, (int)((long)bar * parts.Count / bars));
                var end = Math.Max(start + 1, (int)((bar + 1L) * parts.Count / bars));
                double all = 0;
                for (var part = start; part < end; part++) all += parts[part];
                levels[bar] = Math.Sqrt(all / (end - start));
                peak = Math.Max(peak, levels[bar]);
            }
            for (var bar = 0; bar < bars; bar++) levels[bar] = peak <= 0 ? 0.18 : Math.Clamp(levels[bar] / peak, 0.12, 1);
            return levels;
        }

        // From -1 to 1. Eight bits are the only ones without a sign.
        private static double Sample(ReadOnlySpan<byte> bytes) => bytes.Length switch
        {
            1 => (bytes[0] - 128) / 128d,
            2 => BinaryPrimitives.ReadInt16LittleEndian(bytes) / 32768d,
            3 => (bytes[0] | bytes[1] << 8 | (sbyte)bytes[2] << 16) / 8388608d,
            _ => BinaryPrimitives.ReadInt32LittleEndian(bytes) / 2147483648d,
        };
    }
}

/// <summary>
/// A recording's audio as PCM, a piece at a time, through Media Foundation's source reader. Not MediaTranscoder: Windows makes a graphics device for each
/// of its jobs, for sound too, and one prepared and then left keeps its device until .NET collects it, so scrolling past recordings piled them up.
/// The reader is given no device, decodes on the calling thread, and is let go of at once.
/// </summary>
/// <remarks>Used on one thread, which has to be one of the thread pool's (COM's multithreaded apartment).</remarks>
internal sealed class AudioPieces : IDisposable
{
    // Windows gives a second or less at a time; more in one piece is no recording.
    private const uint LargestPiece = 16 * 1024 * 1024;
    // Once for the app, and left started: Windows ends it with the process.
    private static readonly int started = MFStartup(Version, StartupLite);

    private readonly List<object> held = [];
    private readonly IMFSourceReader reader;

    public int Channels { get; }
    public int SampleRate { get; }
    public int SampleBytes { get; }

    /// <exception cref="Exception">Windows can't read it as sound.</exception>
    public AudioPieces(byte[] recording)
    {
        try
        {
            Marshal.ThrowExceptionForHR(started);
            var stream = Held(SHCreateMemStream(recording, (uint)recording.Length) ?? throw new OutOfMemoryException());
            MFCreateMFByteStreamOnStream(stream, out var bytes);
            MFCreateSourceReaderFromByteStream(Held(bytes), null, out reader);
            Held(reader);
            reader.SetStreamSelection(AllStreams, false);
            reader.SetStreamSelection(FirstAudio, true);
            MFCreateMediaType(out var wanted);
            Held(wanted);
            wanted.SetGUID(MajorType, Audio);
            wanted.SetGUID(Subtype, Pcm);
            reader.SetCurrentMediaType(FirstAudio, 0, wanted);
            reader.GetCurrentMediaType(FirstAudio, out var given);
            Held(given);
            Channels = Within(given, ChannelCount, 1, 32);
            SampleRate = Within(given, SamplesPerSecond, 1, 1_000_000);
            var bits = Within(given, BitsPerSample, 8, 32);
            SampleBytes = bits % 8 == 0 ? bits / 8 : throw new NotSupportedException();
        }
        catch { Dispose(); throw; }
    }

    /// <summary>The next piece; null at the end.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="stop"/> was cancelled. Asked before each read, as one can give nothing and not be the end.</exception>
    public byte[]? Next(CancellationToken stop)
    {
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            reader.ReadSample(FirstAudio, 0, out _, out var flags, out _, out var sample);
            try
            {
                // The same recording goes on in another form past a change, which nothing here reads.
                if ((flags & (ReadError | TypeChanged)) != 0) throw new InvalidDataException();
                if (sample is not null) return BytesOf(sample);
                if ((flags & EndOfStream) != 0) return null;
            }
            finally { if (sample is not null) Marshal.ReleaseComObject(sample); }
        }
    }

    private static byte[] BytesOf(IMFSample sample)
    {
        sample.GetTotalLength(out var total);
        if (total > LargestPiece) throw new InvalidDataException();
        sample.ConvertToContiguousBuffer(out var buffer);
        try
        {
            buffer.Lock(out var at, out _, out var length);
            try
            {
                var bytes = new byte[length];
                Marshal.Copy(at, bytes, 0, bytes.Length);
                return bytes;
            }
            finally { buffer.Unlock(); }
        }
        finally { Marshal.ReleaseComObject(buffer); }
    }

    public void Dispose()
    {
        for (var i = held.Count - 1; i >= 0; i--) Marshal.ReleaseComObject(held[i]);
        held.Clear();
    }

    private T Held<T>(T part) where T : class { held.Add(part); return part; }

    private static int Within(IMFMediaType type, Guid key, int least, int most)
    {
        type.GetUINT32(key, out var value);
        return value >= least && value <= most ? (int)value : throw new NotSupportedException();
    }

    // ---- Media Foundation ----
    // Only what is called has its real signature; the others hold their places in the interface.

    private const uint Version = 0x00020070, StartupLite = 1;
    private const uint AllStreams = 0xFFFFFFFE, FirstAudio = 0xFFFFFFFD;
    private const uint ReadError = 0x1, EndOfStream = 0x2, TypeChanged = 0x20;
    private static readonly Guid MajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid Subtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid Audio = new("73647561-0000-0010-8000-00aa00389b71");
    private static readonly Guid Pcm = new("00000001-0000-0010-8000-00aa00389b71");
    private static readonly Guid ChannelCount = new("37e48bf5-645e-4c5b-89de-ada9e29b696a");
    private static readonly Guid SamplesPerSecond = new("5faeeae7-0290-4c31-9e8a-c534f68d9dba");
    private static readonly Guid BitsPerSample = new("f2deb57f-40fa-4764-aa33-ed4f2d1ff669");

    [DllImport("mfplat.dll")] private static extern int MFStartup(uint version, uint flags);
    [DllImport("mfplat.dll", PreserveSig = false)] private static extern void MFCreateMediaType(out IMFMediaType type);
    [DllImport("mfplat.dll", PreserveSig = false)] private static extern void MFCreateMFByteStreamOnStream(System.Runtime.InteropServices.ComTypes.IStream stream, out IMFByteStream bytes);
    [DllImport("mfreadwrite.dll", PreserveSig = false)] private static extern void MFCreateSourceReaderFromByteStream(IMFByteStream bytes, [MarshalAs(UnmanagedType.IUnknown)] object? attributes, out IMFSourceReader reader);
    [DllImport("shlwapi.dll")] private static extern System.Runtime.InteropServices.ComTypes.IStream? SHCreateMemStream(byte[] bytes, uint length);

    // Passed on, never called.
    [ComImport, Guid("ad4c1b00-4bf7-422f-9175-756693d9130d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFByteStream;

    [ComImport, Guid("70ae66f2-c809-4e4f-8915-bdcb406b7993"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSourceReader
    {
        void GetStreamSelection();
        void SetStreamSelection(uint stream, [MarshalAs(UnmanagedType.Bool)] bool selected);
        void GetNativeMediaType();
        void GetCurrentMediaType(uint stream, out IMFMediaType type);
        void SetCurrentMediaType(uint stream, nint reserved, IMFMediaType type);
        void SetCurrentPosition();
        void ReadSample(uint stream, uint control, out uint actual, out uint flags, out long timestamp, out IMFSample? sample);
    }

    // The attributes' own methods come first in both of these.
    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaType
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare();
        void GetUINT32(in Guid key, out uint value);
        void GetUINT64(); void GetDouble(); void GetGUID(); void GetStringLength(); void GetString(); void GetAllocatedString(); void GetBlobSize();
        void GetBlob(); void GetAllocatedBlob(); void GetUnknown(); void SetItem(); void DeleteItem(); void DeleteAllItems();
        void SetUINT32(); void SetUINT64(); void SetDouble();
        void SetGUID(in Guid key, in Guid value);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample
    {
        void GetItem(); void GetItemType(); void CompareItem(); void Compare(); void GetUINT32(); void GetUINT64(); void GetDouble(); void GetGUID();
        void GetStringLength(); void GetString(); void GetAllocatedString(); void GetBlobSize(); void GetBlob(); void GetAllocatedBlob(); void GetUnknown();
        void SetItem(); void DeleteItem(); void DeleteAllItems(); void SetUINT32(); void SetUINT64(); void SetDouble(); void SetGUID(); void SetString();
        void SetBlob(); void SetUnknown(); void LockStore(); void UnlockStore(); void GetCount(); void GetItemByIndex(); void CopyAllItems();
        void GetSampleFlags(); void SetSampleFlags(); void GetSampleTime(); void SetSampleTime(); void GetSampleDuration(); void SetSampleDuration();
        void GetBufferCount(); void GetBufferByIndex();
        void ConvertToContiguousBuffer(out IMFMediaBuffer buffer);
        void AddBuffer(); void RemoveBufferByIndex(); void RemoveAllBuffers();
        void GetTotalLength(out uint length);
    }

    [ComImport, Guid("045fa593-8799-42b8-bc8d-8968c6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        void Lock(out nint bytes, out uint most, out uint length);
        void Unlock();
    }
}
