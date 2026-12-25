using System.Security.Cryptography;
using System.Text;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

public static class NotificationIdentity
{
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static async Task<string?> ProfileAsync(IAccessTokenStore tokens, CancellationToken token = default) => ProfileOf(await tokens.GetAsync(token));
    public static string? ProfileOf(string? credential) => string.IsNullOrWhiteSpace(credential) ? null : Hash("desktop:127.0.0.1:23373\n" + credential);
    public static bool IsValidId(string? id) => id is { Length: 64 } && id.All(char.IsAsciiHexDigit);
    /// <summary>
    /// The Windows tag or group for a record's or group's id. Windows keeps only a short one with a notification, so a tag is never read back as an id:
    /// the notification's own arguments hold the whole id.
    /// </summary>
    public static string ToastTag(string id) => id.Length > 32 ? id[..32] : id;
    /// <summary>The group a conversation's notifications share.</summary>
    public static string ToastGroup(string? groupId) => groupId is null ? "messages" : ToastTag(groupId);
}
