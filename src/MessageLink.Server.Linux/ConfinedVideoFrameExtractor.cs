using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using MessageLink.Core.Services;

namespace MessageLink.Server.Linux;

/// <summary>
/// The still for a video that came without one, made by <c>messages-video-still</c> beside the server
/// (docker/messages-server/video-still): FFmpeg, in a process that gives up every file, the network and other programs
/// before it reads a byte, because a video is a file a stranger sent.
/// <para>
/// One process a video, with an empty environment, no file named to it and only its two pipes. It says in one line that
/// it is confined, and the video is sent only after that line, so a decoder without its isolation never gets one. One
/// that couldn't confine itself when the server started isn't used at all (<see cref="Create"/>). It ends itself after
/// 15 s; this ends it after 20, or as soon as nobody waits for the picture.
/// </para>
/// </summary>
internal sealed class ConfinedVideoFrameExtractor : IVideoFrameExtractor
{
    public const string Executable = "messages-video-still";

    /// <summary>The largest video given to the decoder: as large as Google Messages' are fetched. The decoder holds the
    /// whole of it, within its own memory limit (confine.h).</summary>
    internal const int LargestVideo = 100 * 1024 * 1024;
    // Far above a 960-pixel JPEG. What comes back is the decoder's word, and the decoder has read the video.
    private const int LargestPicture = 4 * 1024 * 1024;
    private static readonly TimeSpan Longest = TimeSpan.FromSeconds(20);

    private readonly string program;
    private readonly Action<string> log;
    private readonly Func<ProcessStartInfo, Process> launch;
    private readonly TimeSpan longest;

    private ConfinedVideoFrameExtractor(string program, Action<string> log, Func<ProcessStartInfo, Process> launch, TimeSpan longest)
    {
        this.program = program; this.log = log; this.launch = launch; this.longest = longest;
    }

    /// <summary>
    /// The extractor, or null where this server can't make stills: no decoder beside it, or one that can't confine
    /// itself here. Starts the decoder once to find out, and logs which (<c>server video_stills on</c>, or
    /// <c>off reason=no_decoder|isolation|start|timeout|exit_N</c>). <paramref name="launch"/> and
    /// <paramref name="longest"/> are a check's.
    /// </summary>
    public static ConfinedVideoFrameExtractor? Create(string program, Action<string> log, Func<ProcessStartInfo, Process>? launch = null, TimeSpan? longest = null)
    {
        if (!File.Exists(program)) { log("server video_stills off reason=no_decoder"); return null; }
        var extractor = new ConfinedVideoFrameExtractor(program, log, launch ?? (start => Process.Start(start)!), longest ?? Longest);
        // On the pool: a caller's own context may be waiting here.
        var (_, confined, how) = Task.Run(() => extractor.DecodeAsync([], 2, CancellationToken.None)).GetAwaiter().GetResult();
        log(confined ? "server video_stills on" : $"server video_stills off reason={how}");
        return confined ? extractor : null;
    }

    public async Task<byte[]?> ExtractJpegAsync(byte[] video, string mimeType, int longEdge, CancellationToken cancellationToken)
    {
        if (video.Length is 0 or > LargestVideo) return null;
        var (picture, _, how) = await DecodeAsync(video, longEdge, cancellationToken).ConfigureAwait(false);
        // An exit of 1 is an ordinary answer: no picture in this one. Anything else says something about the decoder.
        if (picture is null && how != "exit_1") log($"server video_still failed reason={how}");
        return picture;
    }

    /// <summary>The decoder's command: the program, the longest side, its two pipes, and nothing of the server's
    /// environment.</summary>
    internal static ProcessStartInfo StartInfo(string program, int longEdge)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true };
        start.ArgumentList.Add(longEdge.ToString(CultureInfo.InvariantCulture));
        start.Environment.Clear();
        return start;
    }

    // One run of the decoder: the picture if it made one, whether it said it was confined, and how it ended. Only the
    // caller's cancellation throws. The process is gone when this returns.
    private async Task<(byte[]? Picture, bool Confined, string How)> DecodeAsync(byte[] video, int longEdge, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Process process;
        try { process = launch(StartInfo(program, longEdge)); }
        catch (Exception failure) when (failure is Win32Exception or IOException or InvalidOperationException) { return (null, false, "start"); }
        var confined = false;
        // The pipes too: Process leaves both to the garbage collector.
        using (process)
        using (process.StandardInput)
        using (process.StandardOutput)
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bound.CancelAfter(longest);
            // Its end is what frees a read or write on its pipes, which a token alone may not.
            using var ending = bound.Token.Register(() => End(process));
            try
            {
                var output = process.StandardOutput.BaseStream;
                var line = new byte[Ready.Length];
                confined = await output.ReadAtLeastAsync(line, line.Length, throwOnEndOfStream: false, bound.Token).ConfigureAwait(false) == line.Length && Ready.SequenceEqual(line);
                if (confined) await SendAsync(process, video, bound.Token).ConfigureAwait(false);
                var picture = confined ? await ReadPictureAsync(output, bound.Token).ConfigureAwait(false) : null;
                // Closed for one that isn't confined too: it is left nothing to read.
                process.StandardInput.Close();
                if (picture is null && confined) { End(process); return (null, true, "output"); }
                await process.WaitForExitAsync(bound.Token).ConfigureAwait(false);
                // One ended from here can be seen to end before the token is: how it ended then says nothing of the video.
                if (process.ExitCode != 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (bound.IsCancellationRequested) return (null, confined, "timeout");
                }
                return process.ExitCode switch
                {
                    0 when picture is [0xFF, 0xD8, 0xFF, ..] => (picture, true, "picture"),
                    0 when confined => (null, true, "output"),
                    2 when !confined => (null, false, "isolation"),
                    var code => (null, confined, "exit_" + code.ToString(CultureInfo.InvariantCulture)),
                };
            }
            catch (Exception failure) when (failure is OperationCanceledException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return (null, confined, bound.IsCancellationRequested ? "timeout" : "pipe");
            }
            finally { End(process); }
        }
    }

    private static ReadOnlySpan<byte> Ready => "messages-video-still confined\n"u8;

    // The whole video, then the end of it. A decoder that ended first says why by how it ended.
    private static async Task SendAsync(Process process, byte[] video, CancellationToken token)
    {
        try { await process.StandardInput.BaseStream.WriteAsync(video, token).ConfigureAwait(false); process.StandardInput.Close(); }
        catch (IOException) { }
    }

    // All it writes until its end, or null once that is more than a picture could be.
    private static async Task<byte[]?> ReadPictureAsync(Stream output, CancellationToken token)
    {
        using var picture = new MemoryStream();
        var piece = new byte[64 * 1024];
        while (await output.ReadAsync(piece, token).ConfigureAwait(false) is > 0 and var read)
        {
            if (picture.Length + read > LargestPicture) return null;
            picture.Write(piece, 0, read);
        }
        return picture.ToArray();
    }

    private static void End(Process process)
    {
        try { process.Kill(); }
        catch (Exception failure) when (failure is InvalidOperationException or Win32Exception or NotSupportedException) { /* It has ended. */ }
    }
}
