using System.Text.Json;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

// What Google Messages refuses, and in which words: anything done to a conversation once the phone has renumbered its
// conversations, with the way out that the account has, and an attachment the helper turned away, with its reason.
internal static class GoogleRefusalChecks
{
    public static async Task RunAsync()
    {
        await RenumberedAsync();
        await AddedAccountAsync();
        await AttachmentAsync();
    }

    // A conversation's number now names someone else, so what is done to it from a row or a dialog that still shows the
    // old person is refused before the phone is asked, until the reset.
    private static async Task RenumberedAsync()
    {
        await using var rig = new GoogleAccountRig(firstAccount: true);
        const string chat = "google-direct:1", message = "google-direct:m1";
        (string Name, Func<Task> Run)[] changes =
        [
            ("block", () => rig.Google.SetAsync(chat, ChatSetting.Spam, true)),
            ("unblock", () => rig.Google.SetAsync(chat, ChatSetting.Spam, false)),
            ("archive", () => rig.Google.SetAsync(chat, ChatSetting.Archived, true)),
            ("unarchive", () => rig.Google.SetAsync(chat, ChatSetting.Archived, false)),
            ("delete a message", () => rig.Google.DeleteAsync(chat, message, forEveryone: false)),
            // Last, since the conversation is then gone.
            ("delete", () => rig.Google.DeleteChatAsync(chat)),
        ];
        int Asked() => rig.Calls("ui.updateChat") + rig.Calls("ui.deleteMessage");

        await RenumberAsync(rig);
        foreach (var (name, run) in changes)
            Refused(await GoogleAccountRig.FailureOf(run()), IGoogleMessagesAccount.RenumberedNotice, name);
        Check(Asked() == 0, "the phone was asked to change a conversation whose number names someone else");

        await Within(rig.Google.ResetLocalAsync((await NotificationIdentity.ProfileAsync(rig.Google.Files))!));
        await Within(rig.Google.GetChatsAsync());
        foreach (var (name, run) in changes)
        {
            var before = Asked();
            Check(await GoogleAccountRig.FailureOf(run()) is null && Asked() == before + 1, $"{name} did not go once after the reset");
        }
        Console.WriteLine("PASS Google renumbering: deleting, blocking and archiving are refused like a send, and go again after the reset");
    }

    // Settings' reset is the first account's alone. An added account's refusal names what it has: removing it and adding
    // it again, after which it sends.
    private static async Task AddedAccountAsync()
    {
        await using var rig = new GoogleAccountRig();
        var chat = rig.Google.Models.Qualify("1");
        await RenumberAsync(rig);
        Refused(await GoogleAccountRig.FailureOf(rig.Google.SendTextAsync(chat, "synthetic")), IGoogleMessagesAccount.AddedRenumberedNotice, "a text");
        Refused(await GoogleAccountRig.FailureOf(rig.Google.ReactAsync(chat, rig.Google.Models.Qualify("m1"), "👍", false)), IGoogleMessagesAccount.AddedRenumberedNotice, "a reaction");
        Check(rig.Calls("ui.sendText") == 0 && rig.Calls("ui.react") == 0, "something was sent to a conversation whose number names someone else");

        await Within(rig.Google.RemoveAsync());
        await rig.SaveSessionAsync();
        await Within(rig.Google.GetChatsAsync());
        Check((await Within(rig.Google.SendTextAsync(chat, "synthetic"))).PendingMessageId.Length > 0 && rig.Calls("ui.sendText") == 1, "an account added again could not send");
        Console.WriteLine("PASS Google renumbering: an added account is told to remove it and add it again, and sends once that is done");
    }

    // An attachment the helper turned away says why when the helper did, in the app's own words for it.
    private static async Task AttachmentAsync()
    {
        const string late = "Not sent. The attachment took too long to upload. Send it again.",
            waited = "Not sent. It took too long to get ready. Send it again.",
            gone = "This conversation isn't in your list any more. Open the one you want from the list.",
            general = "Google Messages couldn't send this attachment. Carrier size or format limits may apply.";
        await using var rig = new GoogleAccountRig(firstAccount: true);
        rig.Answer("ui.chatList", parameters => Task.FromResult<object?>(parameters.TryGetProperty("folder", out _) ? Array.Empty<GoogleChat>() : [Chat(1, 1)]));
        rig.Answer("ui.mediaStage", parameters => Task.FromResult<object?>(new
            { next = parameters.GetProperty("offset").GetInt32() + Convert.FromBase64String(parameters.GetProperty("data").GetString()!).Length }));
        await rig.SaveSessionAsync();
        await Within(rig.Google.GetChatsAsync());
        var media = new GoogleMediaBackend(rig.Google, new FakeTokens("synthetic"), new MediaDiskCache(Path.Combine(rig.Root, "media.db"), new StateImportChecks.Protector()));
        var photo = new AttachmentFile("photo.jpg", "image/jpeg", 3, _ => Task.FromResult<Stream>(new MemoryStream([1, 2, 3])));
        // The file size a new group is said to take is the one every conversation is held to.
        var most = (await rig.Google.GetGroupOptionsAsync(rig.Google.Models.Account)).FileBytesMaximum;
        Check(most == 50L << 20 && (await media.GetFilePermissionAsync("google-direct:1", photo with { Length = most.Value })).Allowed
            && !(await media.GetFilePermissionAsync("google-direct:1", photo with { Length = most.Value + 1 })).Allowed, "Google groups name another file limit than the one enforced");
        async Task<Exception?> SendAsync(object answer)
        {
            rig.Answer("ui.sendMedia", () => answer);
            return await GoogleAccountRig.FailureOf(media.SendAsync("google-direct:1", photo));
        }

        foreach (var reason in new[] { late, waited, gone })
            Refused(await SendAsync(new { outcome = "rejected", reason }), reason, "an attachment");
        // Nothing said, or words the app does not have, is the general line: the helper's own never reach a person.
        Refused(await SendAsync(new { outcome = "rejected" }), general, "an attachment refused without a reason");
        Refused(await SendAsync(new { outcome = "rejected", reason = "synthetic words" }), general, "an attachment refused in other words");
        // Not known to have been refused, so it may have gone.
        Check(await SendAsync(new { outcome = "unknown", reason = late }) is SendException { OutcomeUnknown: true }, "an attachment whose outcome is not known was called refused");
        Console.WriteLine("PASS Google attachments: one the helper refused says its reason, and one whose outcome is not known stays unknown");
    }

    // Four conversations, and then the same four numbers on other people, as the phone lists them after renumbering.
    private static async Task RenumberAsync(GoogleAccountRig rig)
    {
        var shift = 0;
        rig.Answer("ui.chatList", parameters => Task.FromResult<object?>(parameters.TryGetProperty("folder", out _) ? Array.Empty<GoogleChat>()
            : Enumerable.Range(1, 4).Select(n => Chat(n, (n + shift) % 4)).ToArray()));
        rig.Answer("ui.updateChat", () => new { outcome = "accepted" });
        rig.Answer("ui.deleteMessage", () => new { outcome = "accepted" });
        rig.Answer("ui.sendText", () => new { outcome = "pending", pendingId = "synthetic" });
        await rig.SaveSessionAsync();
        await Within(rig.Google.GetChatsAsync());
        Check(!rig.Google.Renumbered, "the first list was taken for a renumbering");
        shift = 1;
        // More of the list, which is read from the phone rather than answered from the one just held.
        await Within(rig.Google.GetChatsAsync("200"));
        Check(rig.Google.Renumbered, "the renumbering was not noticed");
    }

    private static GoogleChat Chat(int number, int person) => new(number.ToString(System.Globalization.CultureInfo.InvariantCulture), "Synthetic",
        [new("+1202555010" + person, "Synthetic", false, "p" + person)], "", DateTimeOffset.UnixEpoch.AddMinutes(number), false, false, ReadOnly: false, Transport: "SMS", OutgoingId: "me");

    private static void Refused(Exception? failure, string words, string what) =>
        Check(failure is SendException { OutcomeUnknown: false } refused && refused.Message == words, $"{what} ended as {failure?.GetType().Name ?? "done"}: {failure?.Message}");

    private static void Check(bool value, string what)
    {
        if (!value) throw new Exception("Google refusals: " + what);
    }
}
