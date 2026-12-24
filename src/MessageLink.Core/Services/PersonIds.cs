namespace MessageLink.Core.Services;

/// <summary>
/// The id a service knows a person by, from either form one is picked in. A service's search answers with its own id;
/// a conversation's people carry that id behind the app's prefix ("fb:200" on Messenger, the account's own prefix on
/// Instagram). A <see cref="ContactPerson"/> has the service's own, so the same person found both ways is one person and
/// the helpers, which take nothing else, are given it.
/// </summary>
/// <remarks>
/// Applied where a person is picked from a conversation (NewChatDirectory) and again where one reaches the services
/// (DirectoryRouter), since older clients send whichever form they found. In Core because both sides need it; the harness
/// holds it to the backends' own naming.
/// </remarks>
public static class PersonIds
{
    private const string MessengerAccounts = "messenger:", MessengerPrefix = "fb:";
    private const string InstagramAccounts = "instagram:", InstagramAccount = "account", InstagramPrefix = "user:";

    /// <summary>The person under their service's own id. One already under it, and anybody on another service, is
    /// unchanged. An id carrying another account's prefix is left as it is, for the service to refuse.</summary>
    public static ContactPerson Native(ContactPerson person)
    {
        var account = person.AccountId;
        if (account.StartsWith(MessengerAccounts, StringComparison.Ordinal)) return person with { Id = Messenger(person.Id) };
        if (!account.StartsWith(InstagramAccounts, StringComparison.Ordinal) || !account.EndsWith(InstagramAccount, StringComparison.Ordinal)) return person;
        var prefix = account[..^InstagramAccount.Length] + InstagramPrefix;
        return person.Id.StartsWith(prefix, StringComparison.Ordinal) ? person with { Id = person.Id[prefix.Length..] } : person;
    }

    /// <summary>Facebook's own id for somebody named by either form.</summary>
    public static string Messenger(string personId) =>
        personId.StartsWith(MessengerPrefix, StringComparison.Ordinal) ? personId[MessengerPrefix.Length..] : personId;
}
