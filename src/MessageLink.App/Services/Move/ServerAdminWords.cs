namespace MessageLink.App.Services.Move;

/// <summary>What the PC still says about a server's accounts and devices, now that its page manages them.</summary>
internal static class ServerAdminWords
{
    /// <summary>What the window says when a device asks to join the server this PC uses. The code to approve it with is on that device alone.</summary>
    public static string JoinNotice(string name) =>
        $"{name} is asking to join your Message Link Server. Check the code on its screen, then approve or deny it on the server's page.";

    /// <summary>The server's address as Settings asks for it (<c>host:port</c>), or null when none is named.</summary>
    public static string? Address(Uri? socket) => socket is null ? null : $"{(socket.HostNameType == UriHostNameType.IPv6 ? "[" + socket.Host.Trim('[', ']') + "]" : socket.Host)}:{socket.Port}";

    /// <summary>The pinned fingerprint as the server prints it (64 lowercase hex digits), or null when none is named.</summary>
    public static string? Fingerprint(byte[]? pin) => pin is null ? null : Convert.ToHexStringLower(pin);
}
