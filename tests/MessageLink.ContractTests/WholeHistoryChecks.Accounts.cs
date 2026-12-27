using Microsoft.Data.Sqlite;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Protocol;

internal static partial class WholeHistoryChecks
{
    /// <summary>
    /// A reconnect owes the conversations of the account that was away a read, and no other account's: an added account's
    /// helper is a process of its own that never stopped, and where reads cost a budget one made for nothing is one a real
    /// arrival goes without.
    /// </summary>
    public static async Task AccountReconnectAsync()
    {
        const string first = "messenger:a";
        var slot = new AccountNamespace(new string('c', 32));
        var added = slot.Qualify(first);
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-history-accounts-" + Guid.NewGuid().ToString("N"));
        var service = new Service();
        service.Thread(first, 3);
        service.Thread(added, 3);
        try
        {
            using var history = Make(folder, new AesProtector(), service, [], refuse: null);
            history.Start();
            await history.Opened;
            using var events = new EventLog(history.Over(service));
            history.Attach(events);
            events.Start();
            await history.GetMessagesAsync(first);
            await history.GetMessagesAsync(added);
            Check(service.ReadsOf(first) == 1 && service.ReadsOf(added) == 1, "each is filled once");

            async Task Reconnects(string? scope, int firstReads, int addedReads)
            {
                service.Emit(new RealtimeEvent(RealtimeKind.Disconnected, Scope: scope));
                service.Emit(new RealtimeEvent(RealtimeKind.Connected, Scope: scope));
                await Until(() => service.ReadsOf(first) >= firstReads && service.ReadsOf(added) >= addedReads, "the reconnect's reads: " + (scope ?? "everything"));
                // The worker takes a read off the queue before it writes the page to history.
                await Until(async () => history.Queued == 0 &&
                    await history.ReadHeldAsync(first, DateTimeOffset.UnixEpoch, service.PageSize) is { Complete: true } &&
                    await history.ReadHeldAsync(added, DateTimeOffset.UnixEpoch, service.PageSize) is { Complete: true },
                    "both histories complete after reconnecting: " + (scope ?? "everything"));
                // Opened now, neither is stale: the one that was away has been read, and the other never was.
                await history.GetMessagesAsync(first);
                await history.GetMessagesAsync(added);
                await Until(() => history.Queued == 0, "the reads an open queued");
                await history.SettledAsync();
                Check(service.ReadsOf(first) == firstReads && service.ReadsOf(added) == addedReads,
                    $"after {scope ?? "everything"} reconnected: first={service.ReadsOf(first)} added={service.ReadsOf(added)}, not {firstReads} and {addedReads}");
            }
            await Reconnects("messenger:", 2, 1);
            await Reconnects(slot.Qualify("messenger:"), 2, 2);
            await Reconnects(null, 3, 3);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(folder, true); } catch (IOException) { }
        }
        Console.WriteLine("PASS A reconnect reads the conversations of the account that was away, and not another account's on the same service");
    }
}
