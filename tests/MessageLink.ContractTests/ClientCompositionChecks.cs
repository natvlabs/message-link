using System.Runtime.CompilerServices;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using static ProtocolTransportChecks;
using static SharedRig;

// The client composition's own rules (ClientComposition), checked once against a composed client rather than through
// each host that is built from it: the window and mlink both get these without wiring anything themselves. The server
// is the shared-state suites' test server (SharedRig); nothing touches a provider, an account or the person's data.
internal static class ClientCompositionChecks
{
    public static async Task RunAsync()
    {
        await ReadClearsRowsAsync();
        await MergedReadClearsRowsAsync();
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at ClientCompositionChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }

    // Reading a conversation marked unread, and one snoozed, clears the mark and the snooze in the composed inbox, and
    // the composed client writes the shared rows itself: they reach the server and the other devices, so neither comes
    // back.
    private static async Task ReadClearsRowsAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        ChatSummary[] chats = [ProtocolSharedPreferenceChecks.Chat("messenger:marked", "Messenger"), ProtocolSharedPreferenceChecks.Chat("messenger:snoozed", "Messenger")];
        using var device = new TestClient(host, root.Sub("device"), chats: new ListedChats(chats));
        using var other = new TestClient(host, root.Sub("other"), chats: new ListedChats(chats));
        await device.SyncedAsync();
        await other.SyncedAsync();
        var until = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(6).ToUnixTimeMilliseconds());
        await device.Preferences.SetAsync(Profile, "messenger:marked", ChatSetting.MarkedUnread, true);
        await device.Snoozes.SetAsync(Profile, "messenger:snoozed", until);
        await Until(async () => (await other.Preferences.GetAsync(Profile, "messenger:marked")).MarkedUnread
            && await other.Snoozes.GetAsync(Profile, "messenger:snoozed") == until, "the mark and the snooze reaching the other device");

        var inbox = device.Composed.Inbox;
        await inbox.RefreshAsync(announce: false);
        Check(inbox.FindLoaded("messenger:marked") is { IsMarkedUnread: true } && inbox.FindLoaded("messenger:snoozed") is { SnoozedUntil: not null },
            "the list did not draw the mark and the snooze");
        inbox.ApplySeen("messenger:marked");
        inbox.ApplySeen("messenger:snoozed");
        Check(inbox.FindLoaded("messenger:marked") is { IsMarkedUnread: false } && inbox.FindLoaded("messenger:snoozed") is { SnoozedUntil: null });
        await Until(async () => !(await device.Preferences.GetAsync(Profile, "messenger:marked")).MarkedUnread
            && await device.Snoozes.GetAsync(Profile, "messenger:snoozed") is null, "the composed client clearing its own rows");
        await Until(async () => !(await other.Preferences.GetAsync(Profile, "messenger:marked")).MarkedUnread
            && await other.Snoozes.GetAsync(Profile, "messenger:snoozed") is null && (await host.Snoozes.ListAsync()).Count == 0, "the clears reaching the other device");
        Console.WriteLine("PASS A read that clears Mark unread or a snooze in the composed client's inbox clears the shared rows too, on the server and the other devices");
    }

    // Seeing a merged conversation ends its own mark and reminder and its members', one no longer on the list among them, and each shared row goes with it.
    private static async Task MergedReadClearsRowsAsync()
    {
        using var root = new Folder();
        using var host = new TestServer();
        ChatSummary[] chats = [.. new[] { "messenger:listed", "messenger:dropped" }.Select(id =>
            ProtocolSharedPreferenceChecks.Chat(id, "Messenger") with { Participants = [new(id + ":person", "Sam")] })];
        using var device = new TestClient(host, root.Sub("device"), chats: new ListedChats(chats));
        await device.SyncedAsync();
        var merges = device.Merges;
        await merges.EnsureLoadedAsync();
        var merged = await merges.MergeAsync("Synthetic", chats);
        var until = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.AddHours(6).ToUnixTimeMilliseconds());
        await merges.SetAsync(merged, g => g with { MarkedUnread = true, SnoozedUntil = until });
        await device.Snoozes.SetAsync(Profile, merged, until);
        foreach (var chat in chats)
        {
            await device.Preferences.SetAsync(Profile, chat.Id, ChatSetting.MarkedUnread, true);
            await device.Snoozes.SetAsync(Profile, chat.Id, until);
        }
        var inbox = device.Composed.Inbox;
        await inbox.RefreshAsync(announce: false);
        inbox.RemoveChat("messenger:dropped");
        Check(inbox.FindLoaded("messenger:dropped") is null && merges.Source("messenger:dropped") is { IsMarkedUnread: true }, "the dropped member's copy was not marked");
        await inbox.ApplyMergeSeenAsync(merged);
        Check(merges.Find(merged) is { MarkedUnread: false, SnoozedUntil: null }, "the merge's own mark and reminder");
        await Until(async () => (await host.Snoozes.ListAsync()).Count == 0 && !(await device.Preferences.GetAsync(Profile, "messenger:listed")).MarkedUnread
            && !(await device.Preferences.GetAsync(Profile, "messenger:dropped")).MarkedUnread, "the merge's and its members' rows cleared");
        Console.WriteLine("PASS Seeing a merged conversation clears its shared mark and reminder and each member's, one no longer on the list among them");
    }
}
