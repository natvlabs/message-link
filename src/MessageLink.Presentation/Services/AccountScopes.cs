using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

namespace MessageLink.Presentation.Services;

/// <summary>
/// Which signed-in account a conversation belongs to, as saved messages, reminders and scheduled sends are keyed: the one reading of the server's
/// <see cref="ServerIdentity.SavedScopes"/> for the window, the terminal and the server's own schedule. Android's SavedRows.scopeFor reads them the same way.
/// </summary>
public static class AccountScopes
{
    /// <summary>
    /// The scope of the account <paramref name="source"/> belongs to; null while that account is not signed in, or when the row outlived an account switch. The first
    /// Messenger account's id names nobody, so its scope is checked against the signed-in participant its rows name. An added account's id is its own and its scope.
    /// </summary>
    public static string? Of(ChatSummary source, IReadOnlyList<AccountScope> scopes)
    {
        if (scopes.FirstOrDefault(scope => scope.AccountId == source.AccountId)?.Scope is not { } found) return null;
        return source.AccountId == DraftOwners.MessengerAccount && source.Participants.FirstOrDefault(person => person.IsSelf == true) is { } self
            && found != "messenger:" + NotificationIdentity.Hash(self.Id) ? null : found;
    }
}
