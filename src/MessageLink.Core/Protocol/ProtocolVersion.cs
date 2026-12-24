namespace MessageLink.Protocol;

/// <summary>
/// The protocol's own integer version, separate from the application's: it changes only when a peer that understands an
/// older one would misread a newer one (see <see cref="ProtocolJson"/>).
/// </summary>
/// <remarks>
/// 38 is the oldest version either side speaks (<see cref="Minimum"/>, <see cref="OldestServer"/>): the first public
/// release's. It writes a scheduled row's <c>State</c> and <c>Reason</c> as names in the protocol's casing
/// (<c>"notSent"</c>, <c>"late"</c>, <c>ScheduledRowJson</c>). Rows saved before it hold numbers, and a server writes
/// those again with names once, when its schedule first loads.
/// <para>39 adds the write condition <c>neverHeld</c> (<c>"if": "neverHeld"</c> beside <c>ifRev</c> 0 in a
/// <c>state.put</c> write): written only where the server keeps no row for the key, not even a delete's, so a PC moving
/// its preference and name files into rows loses to a setting another device turned off since. Additive: a client below
/// 39 never sends it, and a server below 39 ignores it and judges the <c>ifRev</c> of 0 alone, as before, so a client
/// sends it to any server.</para>
/// <para>40 adds media.read prefetch for a generated Messenger picture. Older servers would treat it as
/// an on-screen read and could replace the card, so the client waits for 40.</para>
/// <para>41 adds the row that joins Google Voice calls to the same people's Google Messages conversations
/// (<see cref="SharedCategories.VoiceLinks"/>), written by the server alone. A connection below 41 is never given it
/// and keeps the two apart, and a client whose server moves up to 41 asks for it once.</para>
/// </remarks>
public static class ProtocolVersion
{
    public const int Current = 41;
    public const int MediaPrefetch = 40;
    public const int VoiceLinks = 41;
    /// <summary>The first version that judges a create-only write's condition <c>neverHeld</c> (SharedWriteCondition).</summary>
    public const int NeverHeld = 39;
    /// <summary>
    /// The oldest client a server answers, and serves in full: an older one's greeting is refused
    /// (<c>protocol_unsupported</c>), which every client says as its update refusal, so no server code keeps a path for
    /// one. The server updates nightly and its clients only when the user installs a release, so every client from here
    /// to <see cref="Current"/> is served as it was, and this version's own wire is kept as a fixture the harness holds
    /// this build to. A change that cannot easily support older clients may raise it.
    /// </summary>
    public const int Minimum = 38;
    /// <summary>
    /// The oldest server a Windows or mlink client accepts, as the phone does (its <c>MIN_PROTOCOL</c>): an older one is
    /// refused with <see cref="ProtocolClient.VersionSentence"/>, so no client code keeps a path for one. The same
    /// number as <see cref="Minimum"/> today, but its own rule: a client can be updated before its server.
    /// </summary>
    public const int OldestServer = 38;

    // What brought the shared categories from below Minimum (SharedCategories). They keep their numbers: a replica
    // compares them with the version of the last server it heard, saved by an earlier run, which can be older than any
    // server it connects to now.
    /// <summary>The first version with the shared state (<see cref="ProtocolMethods.StateSync"/>).</summary>
    public const int SharedState = 2;
    /// <summary>The first version that shares the chat preferences, names, snoozes and pinned order.</summary>
    public const int SharedPreferences = 3;
    /// <summary>The first version that shares the merges and the labels, each written by compare-and-set.</summary>
    public const int SharedMerges = 5;
    /// <summary>The first version that shares the drafts and who owns them, each chat's draft one row, last writer
    /// wins.</summary>
    public const int SharedDrafts = 6;
    /// <summary>The first version that shares the read-here marks and the private reading choice.</summary>
    public const int SharedReading = 7;
    /// <summary>The first version that shares the saved messages and the custom avatars, and whose server keeps the
    /// saved photos' originals.</summary>
    public const int SharedSaved = 8;
    /// <summary>The first version whose server fires scheduled sends itself, so its clients do not.</summary>
    public const int ServerScheduled = 9;
    /// <summary>The first version with Hermes and the repeats.</summary>
    public const int Hermes = 31;

    /// <summary>Whether a catalogue entry's <c>Since</c> names a version a connection can have, from
    /// <see cref="Minimum"/> to <see cref="Current"/>.</summary>
    public static bool Names(int version) => version is >= Minimum and <= Current;

    /// <summary>
    /// The highest version both sides speak, or null when there is none: the client speaks
    /// <paramref name="clientMinimum"/> (absent: only <paramref name="clientVersion"/>) up to
    /// <paramref name="clientVersion"/>, this server <see cref="Minimum"/> up to <paramref name="highest"/>
    /// (<see cref="Current"/> unless a server is made to speak less).
    /// </summary>
    public static int? Negotiate(int clientVersion, int? clientMinimum = null, int highest = Current)
    {
        var low = Math.Max(clientMinimum ?? clientVersion, Minimum);
        var high = Math.Min(clientVersion, Math.Min(highest, Current));
        return low <= high ? high : null;
    }
}
