using System.Text.Json;
using MessageLink.Core.Messaging;
using MessageLink.Presentation.Services;

// One invented caller whose Google Voice calls a Voice link shows inside the Google Messages conversation with the same
// number, as a client holds it: the server's index in the shared state and both rows seen by the list.
internal static class VoiceLinked
{
    private const string Account = "0123456789abcdef";
    private const string Number = "+12025550110";

    public static ChatSummary Text(DateTimeOffset at, string title = "Sam") =>
        new("google-direct:linked", "google", title, "Google Messages", "single", at, 0, false, false, false, false, null, null, [], null, null,
            ChatCapabilities.Unknown, [new(Number, title, IsSelf: false, Phone: Number)], 1, ExpectedTransport: "SMS");

    public static ChatSummary Call(DateTimeOffset at, string name = "call", string title = "(202) 555-0110")
    {
        var id = GoogleVoiceIds.Qualify(Account, name);
        var person = GoogleVoiceIds.Qualify(Account, "person:" + Number);
        var record = new ChatMessage("event-" + name, id, person, title, at, name, "Missed call", "system", false, false, false, null, null, [], [],
            new(null, null, null, null, new Dictionary<string, bool?>())) { CallKind = "missed" };
        return new(id, GoogleVoiceIds.Account(Account), title, GoogleVoiceIds.Network, "single", at, 1, false, false, false, false, null, record, [], null, null,
            GoogleVoiceIds.Capabilities, [new(person, title, IsSelf: false, Phone: Number)], 1, IsCallHistory: true);
    }

    /// <summary>Links the caller's calls to <paramref name="text"/>, with <paramref name="offPage"/> known to the server alone.</summary>
    public static async Task LinkAsync(MemoryState store, PrivateState state, MergedConversations merges, ChatSummary text, ChatSummary call,
        params ChatSummary[] offPage)
    {
        var index = new VoiceLinkIndex([Account], [], new() { [NotificationIdentity.Hash(Number)] = text.Id },
            [.. offPage.Select(c => new VoiceReadPoint(text.Id, c.Id, c.Preview!.Id, c.Preview.Timestamp, c.Preview.CallKind!))]);
        await store.WriteAsync(PrivateState.KeyOf((await state.ProfileAsync())!, "preferences", "voice-links"), JsonSerializer.SerializeToUtf8Bytes(index));
        await merges.ReloadAsync();
        merges.Observe([text, call]);
        if (merges.DisplayId(call.Id) != text.Id) throw new Exception("the invented caller is not linked");
    }
}
