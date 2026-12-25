using MessageLink.Core.Services;
using MessageLink.Protocol;

namespace MessageLink.Client;

/// <summary>
/// Which accounts the server has, followed for what this device keeps of one: search over its copies, and in the window what Windows
/// holds of it. The server's word alone (<see cref="IProviderConnectionState.Lacks"/>): an account that is signed out, down or out of
/// reach is still one it has.
/// </summary>
/// <remarks>What a device keeps should ask <see cref="IProviderConnectionState.Lacks"/> of each thing it holds rather than act on
/// <c>left</c> alone: an account removed while this device was off is in no <c>left</c>, only missing from the first set.</remarks>
internal sealed class ServerAccounts : IDisposable
{
    private readonly ServerStateCache state;
    private readonly IProviderConnectionState connections;
    private readonly Lock gate = new();
    private HashSet<string>? known;

    public ServerAccounts(ServerStateCache state, IProviderConnectionState connections)
    {
        this.state = state;
        this.connections = connections;
        state.StateChanged += Look;
        Look(null, null);
    }

    /// <summary>
    /// The set changed, the server's first word of it in this run included. With the scopes of the accounts that left it since the last
    /// one: none on that first word, or when one was only added. Raised on the thread that brought the state, which is not the interface
    /// thread.
    /// </summary>
    public event Action<IReadOnlyList<string>>? Changed;

    private void Look(object? sender, ServerState? said)
    {
        if (connections.Scopes is not { Count: > 0 } scopes) return;
        var now = scopes.Where(scope => !connections.Lacks(scope)).ToHashSet(StringComparer.Ordinal);
        string[] left;
        lock (gate)
        {
            left = known is null ? [] : [.. known.Where(connections.Lacks)];
            // One the server only doesn't name now, since it can't run that service at this start, is still one it had.
            if (known is not null) now.UnionWith(known.Except(left));
            if (known is not null && known.SetEquals(now)) return;
            known = now;
        }
        Changed?.Invoke(left);
    }

    public void Dispose() => state.StateChanged -= Look;
}
