using System.IO.Compression;
using System.Text.Json;
using MessageLink.Core.Messaging;

namespace MessageLink.Presentation.Services;

// Read calls take no space in the shared row. An unread call outside the list still needs
// its own message boundary for a normal (including private) read. No transcript is copied.
public sealed record VoiceReadPoint(string Owner, string Chat, string Message, DateTimeOffset At, string Kind)
{
    public ChatSummary Summary() => new(Chat, GoogleVoiceIds.Account(GoogleVoiceIds.Parse(Chat)!.Value.Key), "", GoogleVoiceIds.Network,
        "single", At, 1, false, false, false, false, null, Boundary(), [], null, null, GoogleVoiceIds.Capabilities, [], 1, IsCallHistory: true);

    public ChatMessage Boundary() => new(Message, Chat, "", null, At, "", null, "call", false, false, false,
        null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()), CallKind: Kind);
}

public sealed record VoiceLinkIndex(string[] Enabled, string[] Exceptions, Dictionary<string, string> Targets, VoiceReadPoint[] Unread)
{
    // Keep the ordinary JSON legible. Large histories share the same one-row atomic update
    // without spending the manual merges' byte budget. A packed value is base64 gzip JSON.
    private const int MaxExpanded = 32 * 1024 * 1024;

    public static byte[] Encode(VoiceLinkIndex index)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(index);
        if (plain.Length <= 512 * 1024) return plain;
        if (plain.Length > MaxExpanded) throw new InvalidDataException("Voice link index too large.");
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Fastest, leaveOpen: true)) gzip.Write(plain);
        return JsonSerializer.SerializeToUtf8Bytes(packed.ToArray());
    }

    public static VoiceLinkIndex Decode(byte[] bytes)
    {
        if (bytes.Length > 0 && bytes[0] == '"')
        {
            using var gzip = new GZipStream(new MemoryStream(JsonSerializer.Deserialize<byte[]>(bytes)!), CompressionMode.Decompress);
            using var plain = new MemoryStream();
            var buffer = new byte[8192];
            int n;
            while ((n = gzip.Read(buffer)) > 0)
            {
                if (plain.Length + n > MaxExpanded) throw new InvalidDataException("Voice link index too large.");
                plain.Write(buffer, 0, n);
            }
            bytes = plain.ToArray();
        }
        return JsonSerializer.Deserialize<VoiceLinkIndex>(bytes) ?? throw new JsonException();
    }

    public string? Owner(ChatSummary call, MergedConversation[] manual)
    {
        if (call is not { IsCallHistory: true, Preview: { Id.Length: > 0, CallKind: "missed" or "voicemail", IsOutgoing: false, IsDeleted: false, IsHidden: false },
            Participants: not null, MemberChatIds.Count: 0 } || call.Participants.Any(p => p is null)
            || GoogleVoiceIds.Parse(call.Id) is not { } source || !Enabled.Contains(source.Key)
            || GoogleVoiceIds.TextRouteForCall(call) is not { } route
            || route.Participants[0].Phone is not { } phone || !phone.StartsWith('+')
            || GoogleVoiceIds.Number(phone) is not { } number || route.Id != GoogleVoiceIds.Qualify(source.Key, "t." + number)
            || !Targets.TryGetValue(NotificationIdentity.Hash(number), out var owner)
            || manual.Any(g => g.VoiceCalls is null && g.Members.Any(m => m.Id == owner || m.Id == call.Id || MergedConversations.SameVoicePerson(m, call))))
            return null;
        return owner;
    }
}
