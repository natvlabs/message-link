using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace MessageLink.Server.Network;

/// <summary>
/// The tailnet device a relayed connection comes from. <paramref name="Owners"/>: the door let it in as one of the server's
/// owner's own (relay.go's admit), said by the word at its line's end. The door decides it for each connection and ends
/// the connection when its node changes hands, so it holds for as long as the connection does. A line without the word is
/// anyone's.
/// </summary>
internal sealed record RelayedDevice(IPEndPoint Address, bool Owners);

/// <summary>
/// The relay listener's first line. The server's door on the server's owner's tailnet (<c>messages-tailnet</c>, a
/// Tailscale node of its own in the container) passes each device's connection to a Unix socket only it can reach, byte
/// for byte, after one PROXY protocol line (version 1, haproxy.org's proxy-protocol.txt) naming the device's tailnet
/// address. TLS is the server's own end to end. The address read here becomes the connection's own, so the door's
/// per-address places, pairing and join pacing and the page's home-network rule see each tailnet device as itself
/// rather than every one as the door.
/// <para>Only tailnet addresses are taken (100.64.0.0/10 and Tailscale's fd7a:115c:a1e0::/48), in the protocol's exact
/// form, with one word of the door's own allowed after it (<see cref="RelayedDevice.Owners"/>); anything else ends the
/// connection.</para>
/// </summary>
internal static partial class TailnetRelay
{
    /// <summary>The door's longest line, its CRLF included: two whole IPv6 addresses, five-digit ports and the
    /// word.</summary>
    public const int MaxLine = 110;

    [GeneratedRegex(@"^PROXY TCP4 (\d{1,3}(?:\.\d{1,3}){3}) (\d{1,3}(?:\.\d{1,3}){3}) ([1-9]\d{0,4}) ([1-9]\d{0,4})( owner)?\r\n\z", RegexOptions.CultureInvariant)]
    private static partial Regex Four();

    [GeneratedRegex(@"^PROXY TCP6 ([0-9A-Fa-f:]{2,39}) ([0-9A-Fa-f:]{2,39}) ([1-9]\d{0,4}) ([1-9]\d{0,4})( owner)?\r\n\z", RegexOptions.CultureInvariant)]
    private static partial Regex Six();

    /// <summary>The device one whole line (CRLF included) names, or null for anything that is not a tailnet device's line
    /// in the exact form.</summary>
    public static RelayedDevice? Parse(ReadOnlySpan<byte> line)
    {
        if (line.Length > MaxLine) return null;
        foreach (var b in line) if (b is < 0x20 or > 0x7E && b is not ((byte)'\r' or (byte)'\n')) return null;
        var text = Encoding.ASCII.GetString(line);
        var four = Four().Match(text);
        var match = four.Success ? four : Six().Match(text);
        if (!match.Success) return null;
        var family = four.Success ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
        if (!IPAddress.TryParse(match.Groups[1].Value, out var source) || !IPAddress.TryParse(match.Groups[2].Value, out var destination)) return null;
        if (source.AddressFamily != family || destination.AddressFamily != family || !MessageLink.Core.Services.TailnetAddresses.Contains(source) || !MessageLink.Core.Services.TailnetAddresses.Contains(destination)) return null;
        // IPAddress reads "100.64.1.010" as 100.64.1.10; only the plain form is the protocol's.
        if (family == AddressFamily.InterNetwork && (source.ToString() != match.Groups[1].Value || destination.ToString() != match.Groups[2].Value)) return null;
        if (!int.TryParse(match.Groups[3].Value, out var port) || port > IPEndPoint.MaxPort || !int.TryParse(match.Groups[4].Value, out var to) || to > IPEndPoint.MaxPort) return null;
        return new RelayedDevice(new IPEndPoint(source, port), match.Groups[5].Success);
    }

    /// <summary>The page socket beside <paramref name="relay"/>, in the same private folder: the door hands it the
    /// page's plain requests from 443.</summary>
    public static string PageSocket(string relay) => relay[..(relay.LastIndexOfAny(['/', '\\']) + 1)] + "page.sock";

    /// <summary>
    /// Reads the first line from <paramref name="input"/> and leaves everything after it (the device's TLS) for the
    /// next reader. Null when the connection ends first, the line is longer than the door's, or it is not a tailnet
    /// device's.
    /// </summary>
    public static async Task<RelayedDevice?> ReadAsync(PipeReader input, CancellationToken cancellationToken)
    {
        while (true)
        {
            var result = await input.ReadAsync(cancellationToken).ConfigureAwait(false);
            var buffer = result.Buffer;
            if (buffer.PositionOf((byte)'\n') is { } newline)
            {
                var end = buffer.GetPosition(1, newline);
                var line = buffer.Slice(0, end);
                var source = line.Length <= MaxLine ? Parse(line.ToArray()) : null;
                input.AdvanceTo(end);
                return source;
            }
            input.AdvanceTo(buffer.Start, buffer.End);
            if (buffer.Length >= MaxLine || result.IsCompleted || result.IsCanceled) return null;
        }
    }

    /// <summary>
    /// Makes the socket's folder, private to this account (the door runs as it too), and removes a socket an earlier
    /// run left there: Kestrel will not bind a path that exists.
    /// </summary>
    public static void Prepare(string socket)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(socket)) ?? throw new ArgumentException("The relay socket has no folder.", nameof(socket));
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(folder);
        else
        {
            const UnixFileMode owner = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(folder, owner);
            // One that was already there keeps its mode otherwise.
            if (File.GetUnixFileMode(folder) != owner) File.SetUnixFileMode(folder, owner);
        }
        if (File.Exists(socket)) File.Delete(socket);
    }
}
