using MessageLink.Core.Services;
using MessageLink.Protocol;
using MessageLink.Server;
using MessageLink.Storage;

// A change that says only who has read or received messages names nothing new, so taking it into the copy asks the
// service for no page and no row of a listed conversation.
internal static partial class WholeHistoryChecks
{
    public static async Task ReceiptsOnlyAsync()
    {
        const string Held = "messenger:h", Unread = "messenger:u", Instagram = "instagram:i";
        var folder = Path.Combine(Path.GetTempPath(), "messagelink-history-receipts-" + Guid.NewGuid().ToString("N"));
        var service = new Service { PageSize = 100 };
        service.Thread(Held, 70);
        service.Thread(Unread, 3);
        service.Thread(Instagram, 3);
        try
        {
            using var history = Make(folder, new AesProtector(), service, [], refuse: null);
            history.Start();
            await history.Opened;
            using var events = new EventLog(history.Over(service));
            history.Attach(events);
            events.Start();
            using var feed = events.Subscribe();
            await history.GetMessagesAsync(Held);
            await history.GetMessagesAsync(Instagram);
            // The list read a start makes is over.
            var start = await history.FeedAsync(new());
            await Until(() => service.RowReads >= 3, "the first list read");

            // Changed words stand in for the marks, which this fake doesn't keep.
            async Task QuietAsync(string chat, string[] ids, string what, string? shows = null)
            {
                if (shows is not null) service.Say(chat, shows, what);
                var (pages, rows) = (service.PageReads, service.RowReads);
                service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, chat, ids, false, ReceiptOnly: true));
                await UntilRealtimeAsync(feed, change => change.ReceiptOnly && change.ChatId == chat, what);
                // Waits for the copy's writes and the rows due.
                await Within(history.FeedAsync(new(start.Revision)));
                // Fixed: no signal says that no page read will follow.
                await Task.Delay(150);
                Check(service.PageReads == pages && service.RowReads == rows, $"{what}: {service.PageReads - pages} pages and {service.RowReads - rows} list rows read");
                if (shows is null) return;
                var held = (await history.SyncAsync(new(chat, HeldOnly: true))).Messages.Single(message => message.Id == shows);
                Check(held.Text == what, $"{what}: the copy still says {held.Text}");
            }

            await QuietAsync(Unread, ["u3"], "a conversation not held yet");
            await QuietAsync(Held, [.. Enumerable.Range(1, 70).Select(i => "h" + i)], "somebody catching up on 70 messages", shows: "h70");
            await QuietAsync(Held, ["h70", "gone"], "one message the service no longer has", shows: "h70");
            await QuietAsync(Instagram, ["i3"], "a service whose reads cost a budget", shows: "i3");
            // Something may be missing since the service was away. Its next message or its next open reads it again.
            service.Emit(new RealtimeEvent(RealtimeKind.Disconnected, Scope: "messenger:"));
            await UntilRealtimeAsync(feed, change => change.Kind == RealtimeKind.Disconnected, "the disconnect");
            await QuietAsync(Held, ["h70"], "a conversation that may lack something", shows: "h70");
            var before = service.PageReads;
            service.Add(Held, "h71");
            service.Emit(new RealtimeEvent(RealtimeKind.MessageChanged, Held, ["h71"], true));
            await Until(() => service.PageReads > before, "a new message reading that conversation again");
            Console.WriteLine("PASS A change to who has read messages updates the copy, however many it names, and reads no page and no list row; a new message still does");
        }
        finally { try { Directory.Delete(folder, true); } catch (IOException) { } }
    }
}
