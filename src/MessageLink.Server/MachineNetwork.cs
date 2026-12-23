using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using MessageLink.Core.Services;

namespace MessageLink.Server;

/// <summary>One of this machine's network interfaces that is up. The index is the interface's number to the system, which
/// Windows binds a socket by.</summary>
internal sealed record MachineInterface(string Name, string Description, int Index, IReadOnlyList<IPAddress> Addresses)
{
    /// <summary>
    /// Whether it is the interface of Tailscale's own app: named by it (<c>tailscale0</c> on Linux, the
    /// <c>Tailscale Tunnel</c> adapter on Windows) and holding a tailnet address. The address alone says nothing:
    /// internet providers give 100.64.0.0/10 to their customers, and any network can hand one out. One it can't tell is
    /// not Tailscale's.
    /// </summary>
    public bool IsTailscale => (Name.StartsWith("tailscale", StringComparison.Ordinal) || Description.StartsWith("Tailscale", StringComparison.Ordinal)) && Addresses.Any(TailnetAddresses.Contains);
}

/// <summary>What <see cref="TailnetOutbound"/> asks of the machine it runs on: its interfaces now, a name's addresses,
/// and a connection, out of the one interface given or, with none, by the ordinary routes.</summary>
internal sealed record MachineNetwork(Func<IReadOnlyList<MachineInterface>> Interfaces, Func<string, CancellationToken, Task<IPAddress[]>> Resolve,
    Func<MachineInterface?, EndPoint, CancellationToken, ValueTask<Stream>> Connect)
{
    public static MachineNetwork Real { get; } = new(Up, Dns.GetHostAddressesAsync, ConnectAsync);

    private static IReadOnlyList<MachineInterface> Up()
    {
        var found = new List<MachineInterface>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            // Linux says Unknown of a tunnel, which has no carrier to report.
            if (adapter.OperationalStatus is not (OperationalStatus.Up or OperationalStatus.Unknown)) continue;
            try
            {
                var properties = adapter.GetIPProperties();
                var index = adapter.Supports(NetworkInterfaceComponent.IPv4) ? properties.GetIPv4Properties()?.Index : properties.GetIPv6Properties()?.Index;
                found.Add(new(adapter.Name, adapter.Description, index ?? 0, [.. properties.UnicastAddresses.Select(address => address.Address)]));
            }
            // Gone since it was listed.
            catch (NetworkInformationException) { }
        }
        return found;
    }

    private static async ValueTask<Stream> ConnectAsync(MachineInterface? through, EndPoint endpoint, CancellationToken cancellationToken)
    {
        var socket = endpoint is IPEndPoint { AddressFamily: var family } ? new Socket(family, SocketType.Stream, ProtocolType.Tcp) : new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            socket.NoDelay = true;
            if (through is not null) Bind(socket, through);
            await socket.ConnectAsync(endpoint, cancellationToken).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // The connection leaves by this interface or not at all: with Tailscale's route gone (its app stopped a moment ago),
    // the address would otherwise be looked for on the ordinary network. Throws where the system can't bind it.
    private static void Bind(Socket socket, MachineInterface through)
    {
        if (OperatingSystem.IsLinux())
        {
            const int SolSocket = 1, BindToDevice = 25;
            socket.SetRawSocketOption(SolSocket, BindToDevice, Encoding.UTF8.GetBytes(through.Name + "\0"));
        }
        else if (OperatingSystem.IsWindows() && through.Index > 0)
        {
            // IP_UNICAST_IF takes the index in network byte order, IPV6_UNICAST_IF in the machine's.
            const SocketOptionName UnicastInterface = (SocketOptionName)31;
            if (socket.AddressFamily == AddressFamily.InterNetwork) socket.SetSocketOption(SocketOptionLevel.IP, UnicastInterface, IPAddress.HostToNetworkOrder(through.Index));
            else socket.SetSocketOption(SocketOptionLevel.IPv6, UnicastInterface, through.Index);
        }
        else throw new SocketException((int)SocketError.OperationNotSupported);
    }
}
