using MessageLink.Protocol;

namespace MessageLink.App.Services;

/// <summary>
/// Which server a root uses, as the record says (MoveMarker). A root runs its own Message Link Server from its first launch (ProtocolMode.Settle); the one way
/// off it is joining a server elsewhere from a new copy (MainWindow.Server), and the way back is forgetting that server (LiveServerPlace.Forget).
/// </summary>
internal static class OwnServerSwitch
{
    /// <summary>The root runs its own server from its next launch, or from this one while it is being settled.</summary>
    public static void UseOwn(string dataRoot, DateTimeOffset now) =>
        MoveMarker.Write(dataRoot, new MoveMark(MoveState.Moved, ProtocolClient.NewOperationId(), MoveMarker.LocalServer, At: now.ToUnixTimeMilliseconds()));

    /// <summary>
    /// A new copy joined a server elsewhere (MainWindow.Server): it is that server's client from its next launch. The only choices it holds are the ones it was
    /// installed with, so nothing is carried there.
    /// </summary>
    /// <param name="signedInHere">A sign-in was saved on this PC first, from the welcome. The record then doesn't say it joined with nothing
    /// (<see cref="Joined"/>).</param>
    public static void LeaveFor(string dataRoot, string serverId, DateTimeOffset now, bool signedInHere) =>
        MoveMarker.Write(dataRoot, new MoveMark(MoveState.Moved, (signedInHere ? "" : JoinedId) + ProtocolClient.NewOperationId(), serverId, At: now.ToUnixTimeMilliseconds()));

    private const string JoinedId = "joined-";

    /// <summary>The record says this PC joined its server with nothing of its own (<see cref="LeaveFor"/>), so it can go back to its own. One that had a
    /// sign-in by then, or that an earlier version moved to a server, can't: that server may use the same accounts now, and two servers must never do so.</summary>
    public static bool Joined(MoveMark mark) => mark.State == MoveState.Moved && mark.Id?.StartsWith(JoinedId, StringComparison.Ordinal) == true;
}
