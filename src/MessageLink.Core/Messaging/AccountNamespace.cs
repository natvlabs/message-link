using System.Buffers;

namespace MessageLink.Core.Messaging;

/// <summary>A stable account slot. The original slot keeps its existing identifiers.</summary>
public sealed class AccountNamespace
{
    public string? Key { get; }
    public AccountNamespace(string? key = null)
    {
        if (key is not null && !ValidKey(key)) throw new ArgumentException("Invalid account key.", nameof(key));
        Key = key;
    }

    public static bool ValidKey(string? key) => key is not null && IsKey(key);
    private static bool IsKey(ReadOnlySpan<char> key) => key.Length == 32 && !key.ContainsAnyExcept(KeyCharacters);
    private static readonly SearchValues<char> KeyCharacters = SearchValues.Create("0123456789abcdef");
    // The marker cannot be confused with legacy numeric conversation ids or the helper's media namespaces.
    private string Marker => "account:" + Key + ":";
    public string Qualify(string id)
    {
        if (Key is null || id.Length == 0) return id;
        var colon = id.IndexOf(':');
        if (colon < 0) throw new ArgumentException("An identity must name its service.", nameof(id));
        return id[..(colon + 1)] + Marker + id[(colon + 1)..];
    }
    public string Native(string id)
    {
        var colon = id.IndexOf(':');
        if (colon < 0) throw new ArgumentException("An identity must name its service.", nameof(id));
        var rest = id[(colon + 1)..];
        if (Key is null)
        {
            if (rest.StartsWith("account:", StringComparison.Ordinal)) throw new ArgumentException("Another account owns this identity.");
            return id;
        }
        if (!rest.StartsWith(Marker, StringComparison.Ordinal)) throw new ArgumentException("Another account owns this identity.");
        return id[..(colon + 1)] + rest[Marker.Length..];
    }
    public static string? KeyOf(string id) => !Marked(id, out var rest) ? null
        : StartsWithKey(rest) ? rest[..32].ToString() : throw new ArgumentException("Invalid account identity.");
    /// <summary>Whether an id is an added account's: <see cref="KeyOf"/> without making the key, and false for the malformed
    /// id that refuses. It allocates nothing, for asking about every message held.</summary>
    public static bool HasKey(string id) => Marked(id, out var rest) && StartsWithKey(rest);
    private static bool Marked(string id, out ReadOnlySpan<char> rest)
    {
        const string marker = "account:";
        rest = id.AsSpan(id.IndexOf(':') + 1);
        if (!rest.StartsWith(marker, StringComparison.Ordinal)) return false;
        rest = rest[marker.Length..];
        return true;
    }
    private static bool StartsWithKey(ReadOnlySpan<char> rest) => rest.Length > 32 && rest[32] == ':' && IsKey(rest[..32]);

    public string? NativeMediaValue(string? value) => value is not null && (value.StartsWith("google-", StringComparison.Ordinal) || value.StartsWith("messenger-media:", StringComparison.Ordinal) || value.StartsWith("instagram-media:", StringComparison.Ordinal)) ? Native(value) : value;
    public MessageLink.Core.Services.RealtimeEvent Map(MessageLink.Core.Services.RealtimeEvent value) => Key is null ? value : value with
    {
        ChatId = value.ChatId is null ? null : Qualify(value.ChatId),
        ReactionAdds = value.ReactionAdds?.Select(r => r with { MessageId = Qualify(r.MessageId) }).ToArray(),
        Ids = value.Ids?.Select(Qualify).ToArray(), Scope = value.Scope is null ? null : Qualify(value.Scope)
    };
    public MessageAttachment Map(MessageAttachment value) => Key is null ? value : value with
    { Id = Media(value.Id), SourceUrl = Media(value.SourceUrl) };
    public string? Media(string? value) => value is not null && (value.StartsWith("google-media:", StringComparison.Ordinal)
        || value.StartsWith("google-avatar:", StringComparison.Ordinal) || value.StartsWith("google-preview:", StringComparison.Ordinal)
        || value.StartsWith("messenger-media:", StringComparison.Ordinal) || value.StartsWith("instagram-media:", StringComparison.Ordinal))
        ? Qualify(value) : value;
    public ChatSummary Map(ChatSummary value) => Key is null ? value : value with
    {
        Id = Qualify(value.Id), AccountId = Qualify(value.AccountId), AvatarUrl = Media(value.AvatarUrl),
        Preview = value.Preview is null ? null : Map(value.Preview),
        Participants = value.Participants.Select(p => p with { AvatarUrl = Media(p.AvatarUrl) }).ToArray()
    };
    public ChatMessage Map(ChatMessage value) => Key is null ? value : value with
    {
        Id = Qualify(value.Id), ChatId = Qualify(value.ChatId), ReplyToId = value.ReplyToId is null ? null : Qualify(value.ReplyToId),
        PendingId = value.PendingId is null ? null : Qualify(value.PendingId), Attachments = value.Attachments.Select(Map).ToArray()
    };
}
