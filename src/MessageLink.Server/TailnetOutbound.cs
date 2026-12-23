using System.Net;
using System.Net.Sockets;
using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.Server;

/// <summary>
/// The server's way out to one of the server's owner's own devices on the tailnet: its door's dial door
/// (helpers/Tailnet/door/dial.go), on 127.0.0.1 with the secret the server gave that run of the door. The door's node
/// is Tailscale in userspace, so this machine has no route to a tailnet address of its own. Only the Hermes backend
/// connects through it, to a Hermes on another computer, and the door reaches only the server's owner's untagged
/// devices. While no door is open, a tailnet host is reached only out of the interface of Tailscale's own app, on a PC
/// that runs it. The ordinary network never carries it: there, whoever has the address (an internet provider uses
/// 100.64.0.0/10 too) would be sent the Hermes key.
/// </summary>
internal sealed class TailnetOutbound(MachineNetwork? machine = null)
{
    private readonly MachineNetwork machine = machine ?? MachineNetwork.Real;
    private readonly object gate = new();
    private (int Port, byte[] Secret)? door;

    /// <summary>A run of the door opened its dial door on <paramref name="port"/>, with the <paramref name="secret"/>
    /// the server gave that run.</summary>
    public void Open(int port, byte[] secret)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(port, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        if (secret.Length != TailnetDial.SecretLength) throw new ArgumentException("The door's secret is 32 bytes.", nameof(secret));
        lock (gate) door = (port, [.. secret]);
    }

    /// <summary>The run given <paramref name="secret"/> ended. A later run that has already opened stays
    /// open.</summary>
    public void Close(byte[] secret)
    {
        lock (gate)
            if (door is { } open && open.Secret.AsSpan().SequenceEqual(secret)) door = null;
    }

    public bool IsOpen { get { lock (gate) return door is not null; } }

    /// <summary>
    /// A connection to <paramref name="endpoint"/>. A host on the tailnet (TailnetAddresses) is reached through the door
    /// when it is open, else out of Tailscale's own interface, else not at all; any other host directly. A refusal is a
    /// <see cref="TailnetDoorException"/>, which names only the answer.
    /// </summary>
    public async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, CancellationToken cancellationToken)
    {
        if (!TailnetAddresses.IsTailnetHost(endpoint.Host)) return await machine.Connect(null, endpoint, cancellationToken).ConfigureAwait(false);
        (int Port, byte[] Secret)? open;
        lock (gate) open = door;
        if (open is { } through)
            return await TailnetDial.OpenAsync(through.Port, through.Secret, TailnetDial.Target(endpoint.Host, null, endpoint.Port), cancellationToken).ConfigureAwait(false);
        if (machine.Interfaces().FirstOrDefault(found => found.IsTailscale) is not { } tailscale) throw new TailnetDoorException(TailnetAnswer.Off);
        var addresses = await AddressesAsync(endpoint.Host, tailscale, cancellationToken).ConfigureAwait(false);
        // Each in turn, within the caller's one time limit: a device has an IPv4 and an IPv6 address, and what is asked for may
        // listen on one of them alone. The last one's failure is the answer.
        for (var i = 0; i < addresses.Length; i++)
        {
            try { return await machine.Connect(tailscale, new IPEndPoint(addresses[i], endpoint.Port), cancellationToken).ConfigureAwait(false); }
            catch (SocketException) when (i < addresses.Length - 1) { }
        }
        throw new TailnetDoorException(TailnetAnswer.NoDevice);
    }

    // The host's tailnet addresses, of the families the interface has one of. The machine's name server may not be Tailscale's,
    // so a *.ts.net name it gives any other address for is not a device.
    private async Task<IPAddress[]> AddressesAsync(string host, MachineInterface tailscale, CancellationToken cancellationToken)
    {
        IPAddress[] found;
        if (IPAddress.TryParse(host.Trim().TrimEnd('.').Trim('[', ']'), out var literal)) found = [literal];
        else
        {
            try { found = await machine.Resolve(host, cancellationToken).ConfigureAwait(false); }
            catch (SocketException) { return []; }
        }
        return [.. found.Select(address => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address)
            .Where(address => TailnetAddresses.Contains(address) && tailscale.Addresses.Any(own => TailnetAddresses.Contains(own) && own.AddressFamily == address.AddressFamily))];
    }
}
