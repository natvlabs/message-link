using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

/// <summary>
/// What another device's merges left out of this one's (a client of a Message Link server only): how many of this device's changes no longer held over them,
/// the merges among those that were never made, by the id they would have had, each with the conversations it would have taken, and the merges that did not
/// take the conversations added to them.
/// </summary>
public sealed record MergesDropped(int Changes, IReadOnlyDictionary<string, string[]> Unmade, IReadOnlyDictionary<string, NotAdded> NotAdded);

/// <summary>Conversations a merge did not take (<see cref="MergesDropped"/>), and every conversation it would have held with them.</summary>
public sealed record NotAdded(string[] Ids, string[] Members);

// The merges are one SharedRow: over a client's replica of a Message Link server, each change is kept until the server has taken it and made again over another
// device's merges when its write lost to them; one that no longer holds there (the conversation is in another merge now) throws as it would have, is left
// out, and is said to be (ChangedElsewhere). The sample just writes.
public sealed partial class MergedConversations
{
    // What a change is, for what the window is told if it is left out: a new merge's id and its members, or the merge added to, with what was added.
    private sealed record Note(string? Makes, string[] Members, string? AddsTo = null, string[]? Added = null);
    private static readonly Note NoNote = new(null, []);

    /// <summary>
    /// Changes of this device's were left out because another device's merges no longer allow them, or because the replica could not bring these merges to
    /// the server's (a client of a server only). Raised off the interface thread.
    /// </summary>
    public event EventHandler<MergesDropped>? ChangedElsewhere;

    /// <summary>Completes once this device's own merge changes are done with (<see cref="SharedRow{T, TNote}.Settled"/>).</summary>
    public Task Settled => row.Settled;

    private void OnDropped(IReadOnlyList<Note> notes)
    {
        ChangedElsewhere?.Invoke(this, new(notes.Count, notes.Where(note => note.Makes is not null)
            .ToDictionary(note => note.Makes!, note => note.Members, StringComparer.Ordinal),
            notes.Where(note => note.AddsTo is not null).GroupBy(note => note.AddsTo!, StringComparer.Ordinal).ToDictionary(adds => adds.Key,
                adds => new NotAdded([.. adds.SelectMany(note => note.Added!).Distinct()], [.. adds.SelectMany(note => note.Members).Distinct()]), StringComparer.Ordinal)));
    }

    // An addition's note, from the merge as it is held before it: a Voice person's other call records come in with them (Members).
    private Note Adding(string id, ChatSummary[] additions)
    {
        if (Find(id) is not { } group) return NoNote;
        var members = Members(group with { Members = [.. group.Members, .. additions] }).Select(member => member.Id).ToArray();
        return new(null, members, id, [.. members.Except(Members(id).Select(member => member.Id), StringComparer.Ordinal)]);
    }
}
