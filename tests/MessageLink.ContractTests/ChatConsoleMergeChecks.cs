using System.Text.RegularExpressions;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Presentation.ViewModels;

// What the console says of where a message goes and how a conversation stands: its advice typed back exactly as printed, a merged conversation as one row,
// the question before marking read, a mute from another device, and /history with what was sent from here.
internal static partial class ChatConsoleChecks
{
    // The @words a line of advice offers, each as printed: up to the next choice or the end of the sentence.
    private static string[] Advised(string line) =>
        [.. Regex.Matches(line[line.LastIndexOf("Add ", StringComparison.Ordinal)..], @"@.+?(?=,| or |\.$| after )").Select(m => m.Value)];

    // Every route the console offers, typed back as it was printed, takes exactly the words after it to that route.
    private static async Task RouteAdviceAsync()
    {
        await using var env = await Env.CreateAsync();
        // Eleven Voice accounts, so one is Account 1 and another Account 10, and two on Messenger.
        ChatSummary On(string network, string scheme, int account, string title, string id) =>
            env.Add(Chat($"{scheme}:{id}", network, title) with { AccountId = $"{scheme}-{account:00}", Participants = [new("me", "Me", IsSelf: true), new(id, title)] });
        for (var n = 0; n < 11; n++) On("Google Voice", "gvoice", n, "Voice " + n, "other" + n);
        ChatSummary[] sam = [On("Google Messages", "google-direct", 0, "Sam", "sam"), On("Google Voice", "gvoice", 0, "Sam", "sam")];
        ChatSummary[] pat =
        [
            On("Google Messages", "google-direct", 0, "Pat", "pat"), On("Google Voice", "gvoice", 0, "Pat", "pat1"), On("Google Voice", "gvoice", 9, "Pat", "pat10"),
            On("Messenger", "messenger", 0, "Pat", "pat1"), On("Messenger", "messenger", 1, "Pat", "pat2"),
        ];
        await env.Merges.MergeAsync("Sam", sam);
        await env.Merges.MergeAsync("Pat", pat);
        var session = env.Start();
        foreach (var (name, routes) in new[] { ("Sam", sam), ("Pat", pat) })
        {
            var asked = env.Sender.Sends;
            await session.SubmitAsync($"/w {name} hi");
            var words = Advised(Bodies(session).Last());
            Check(env.Sender.Sends == asked && words.Length == routes.Length);
            for (var n = 0; n < words.Length; n++)
            {
                foreach (var (typed, said) in new[] { ($"/w {name} {words[n]} see you at 7", "see you at 7"), ($"/w \"{name}\"{words[n]} 1 more", "1 more"), ($"/w {name}{words[n]} ok", "ok") })
                {
                    var sent = env.Sender.Sends;
                    await session.SubmitAsync(typed);
                    await Until(() => env.Sender.Sends == sent + 1);
                    lock (env.Sender.SentTo) Check(env.Sender.Texts[^1] == said && env.Sender.SentTo[^1] == routes[n].Id);
                }
                await session.SubmitAsync($"/to {name} {words[n]}");
                Check(session.Target?.SourceChatId == routes[n].Id);
                await session.SubmitAsync($"/route {name} {words[n]}");
                Check(Bodies(session).Any(b => b.Contains($"as asked ({words[n]})", StringComparison.Ordinal)));
            }
        }
        session.Escape("");
        // A label typed with its space, or cut short, names no account: part of it is never taken for the message.
        var before = (env.Sender.Sends, env.Sender.Permissions);
        foreach (var cut in new[] { "@voice:Account 1", "@voice:Account 10", "@voice:Account", "@voice:Acc", "@voice:\"Account 1\"", "@messenger:Account 2", "@voice:Account2", "@voice:Account100" })
            foreach (var name in new[] { "Sam", "\"Sam\"", "Pat", "\"Pat\"" })
                await session.SubmitAsync($"/w {name} {cut} see you");
        // One conversation, asked for through an account it isn't on.
        await session.SubmitAsync("/w \"Voice 9\"@voice:Account1 hi");
        Check((env.Sender.Sends, env.Sender.Permissions) == before && session.Target is null);
        Console.WriteLine("PASS Console: each @service the console advises, typed as printed, sends exactly the words to that conversation; a cut or spaced label sends nothing");
    }

    // The names it offers for a partial one work the same way: typed back whole, they reach that conversation with nothing of the label in the message.
    private static async Task NameAdviceAsync()
    {
        await using var env = await Env.CreateAsync();
        var jordan = env.Add(Chat("messenger:jordan", "Messenger", "Jordan"));
        var joG = env.Add(Chat("google-direct:joan", "Google Messages", "Joan Reed"));
        var joI = env.Add(Chat("instagram:joan", "Instagram", "Joan Reed"));
        var lee = env.Add(Chat("google-direct:jo-lee", "Google Messages", "Jo Lee"));
        await env.Merges.MergeAsync("Jo Lee", [lee, env.Add(Chat("messenger:jo-lee", "Messenger", "Jo Lee"))]);
        var session = env.Start();
        await session.SubmitAsync("/w Jo running late");
        var line = Bodies(session).Last();
        var offered = line[(line.IndexOf(" could be ", StringComparison.Ordinal) + 10)..line.IndexOf(". Type more", StringComparison.Ordinal)].Split(", ");
        Check(offered.Length == 4 && env.Sender.Sends == 0);
        var reached = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in offered)
        {
            var sent = env.Sender.Sends;
            await session.SubmitAsync($"/w {name} running late");
            if (Bodies(session).Last().Contains(" is linked on ", StringComparison.Ordinal)) { Check(env.Sender.Sends == sent); continue; }
            await Until(() => env.Sender.Sends == sent + 1);
            lock (env.Sender.SentTo) { Check(env.Sender.Texts[^1] == "running late"); reached.Add(env.Sender.SentTo[^1]); }
        }
        Check(reached.SetEquals([jordan.Id, joG.Id, joI.Id]));
        // "Jordan · Messenger", as a line of the feed or /ls shows it, is no message for Jordan.
        var before = env.Sender.Sends;
        await session.SubmitAsync("/w Jordan · Messenger running late");
        await session.SubmitAsync("/w \"Jordan\" · Messenger running late");
        Check(env.Sender.Sends == before && Bodies(session).Last() == "Not sent. After Jordan, leave the service out or write it as @messenger.");
        Console.WriteLine("PASS Console: each name the console offers, typed as printed, sends exactly the words; a service copied after a name is never part of the message");
    }

    // A merged conversation is one row everywhere: pinned, archived, muted, snoozed and unread as the list shows it, whatever its conversations were before.
    private static async Task MergedRowAsync()
    {
        await using var env = await Env.CreateAsync(mergesOnClock: true);
        var google = env.Add(Chat("google-direct:pat", "Google Messages", "Pat") with { IsPinned = true, IsArchived = true, IsMuted = true, SnoozedUntil = T0.AddDays(1) });
        var messenger = env.Add(Chat("messenger:pat", "Messenger", "Pat") with { IsPinned = true, IsArchived = true, IsMuted = true });
        var pat = await env.Merges.MergeAsync("Pat", [google, messenger]);
        var session = env.Start();
        async Task<string[]> Said(string line)
        {
            var before = Bodies(session).Count;
            await session.SubmitAsync(line);
            return [.. Bodies(session).Skip(before + 1)];
        }
        async Task<string> Listed()
        {
            var views = new List<string>();
            foreach (var view in new[] { "all", "pinned", "muted", "archived", "unread" })
                if ((await Said("/ls chats " + view)).Any(b => b.Contains("Pat", StringComparison.Ordinal))) views.Add(view);
            return string.Join(" ", views);
        }
        string Flags(string[] info) => info.Single(b => b.StartsWith("flags", StringComparison.Ordinal))[11..];
        Check(await Listed() == "all" && Flags(await Said("/thread info Pat")) == "nothing unread");
        // Each command judges and changes that row, never what one of its conversations was.
        await session.SubmitAsync("/pin Pat");
        await session.SubmitAsync("/archive Pat");
        await session.SubmitAsync("/unread Pat");
        await session.SubmitAsync("/mute Pat");
        Check(Acted(env) is [("pin", var a, null, null), ("archive", var b, null, null), ("unread", var c, null, null)] && a == pat && b == pat && c == pat &&
            env.Host.Mutes.SequenceEqual([(pat, true)]));
        await env.Merges.SetAsync(pat, g => g with { Pinned = true, Archived = true, Muted = true, MutedUntil = null, MarkedUnread = true, SnoozedUntil = env.Clock.GetUtcNow().AddHours(1) });
        env.Replace(google with { IsPinned = false, IsArchived = false, IsMuted = false, SnoozedUntil = null });
        env.Replace(messenger with { IsPinned = false, IsArchived = false, IsMuted = false });
        Check(await Listed() == "pinned muted archived unread");
        Check(Flags(await Said("/thread info Pat")) is var flags && flags.StartsWith("1 unread · marked unread · pinned · muted · archived · snoozed until ", StringComparison.Ordinal));
        Check((await Said("/pin Pat"))[^1] == "Pat is already pinned." && (await Said("/unread Pat"))[^1] == "Pat is already marked unread.");
        Check((await Said("/delete Pat"))[^1].StartsWith("Pat links several conversations", StringComparison.Ordinal));
        // Narrowed to one service, the settings are still the row's; its unread is that service's own.
        Check(Flags(await Said("/thread info Pat@messenger")).StartsWith("marked unread · pinned · muted · archived", StringComparison.Ordinal));
        // The /chats browser shows the same row.
        var app = new ChatsApp(session, "archived");
        Check(app.Rows.Single().DisplayId == pat && app.Render(120, 10).Rows.Any(r => r.Text.Contains("*ma·l", StringComparison.Ordinal)));
        Check(new ChatsApp(session).Rows.Count == 0);
        Console.WriteLine("PASS Console: a merged conversation is pinned, archived, muted, snoozed and unread by its own row in /ls, /thread info, /chats and every command");
    }

    // Linked calls narrow to the call itself for what the service does; the settings stay the conversation's that shows them.
    private static async Task LinkedCallActsAsync()
    {
        await using var env = await Env.CreateAsync();
        var text = env.Add(VoiceLinked.Text(T0)); var call = env.Add(VoiceLinked.Call(T0));
        await VoiceLinked.LinkAsync(env.Store, env.State, env.Merges, text, call);
        var session = env.Start();
        await session.SubmitAsync("/archive Sam@voice");
        await session.SubmitAsync("/pin Sam@voice");
        Check(Acted(env) is [("archive", var archived, null, null), ("pin", var pinned, null, null)] && archived == call.Id && pinned == text.Id);
        await session.SubmitAsync("/delete Sam@voice");
        await session.SubmitAsync("/delete Sam@voice yes");
        Check(Acted(env)[2..].All(a => a.Chat == call.Id));
        await session.SubmitAsync("/unread Sam");
        Check(Bodies(session).Last() == "Sam already has unread messages.");
        Console.WriteLine("PASS Console: a linked call named by its service is archived or deleted alone, never the conversation showing it, whose pin and unread are the row's");
    }

    // r in /chats and /read all name only the services a read tells. A merge marked unread with nothing else unread tells none.
    private static async Task ReadQuestionAsync()
    {
        await using var env = await Env.CreateAsync();
        ChatSummary Unread(ChatSummary chat, string message) => chat with { UnreadCount = 1, Preview = Msg(message, chat.Id, "hi") };
        var google = env.Add(Chat("google-direct:pat", "Google Messages", "Pat"));
        var messenger = env.Add(Chat("messenger:pat", "Messenger", "Pat"));
        var pat = await env.Merges.MergeAsync("Pat", [google, messenger]);
        await env.Merges.SetAsync(pat, g => g with { MarkedUnread = true });
        var session = env.Start();
        var app = new ChatsApp(session);
        app.Key(ConsoleKeyPress.Of('r'));
        Check(app.Message == "Mark Pat read in Message Link? No service is told. y/n");
        app.Key(ConsoleKeyPress.Of('n'));
        await session.SubmitAsync("/read all");
        Check(Bodies(session).TakeLast(2).First() == "Mark 1 conversation read in Message Link? No service is told.");
        // A message that arrives while the question waits would be told of, so it asks again, naming where.
        env.Replace(Unread(messenger, "m1"));
        await session.SubmitAsync("/read all yes");
        Check(env.Reads.Marks.Count == 0 && Bodies(session).TakeLast(2).First() == "Mark 1 conversation read, on Messenger? The other people may see that you've read their messages.");
        env.Replace(messenger);
        app.Tick();
        app.Key(ConsoleKeyPress.Of('r'));
        env.Replace(Unread(messenger, "m1"));
        app.Tick();
        app.Key(ConsoleKeyPress.Of('y'));
        Check(env.Reads.Marks.Count == 0 && app.Message == "Mark Pat read on Messenger? It tells them. y/n");
        env.Replace(messenger);
        app.Tick();
        app.Key(ConsoleKeyPress.Of('n'));
        app.Key(ConsoleKeyPress.Of('r'));
        app.Key(ConsoleKeyPress.Of('y'));
        await Until(() => env.Merges.Find(pat) is { MarkedUnread: false });
        await Until(() => app.Message == "Marked read: Pat");
        Check(env.Reads.Marks.Count == 0 && env.Reads.Asks == 0);
        app.Tick();
        app.Key(ConsoleKeyPress.Of('r'));
        Check(app.Message == "Nothing unread in Pat.");
        Console.WriteLine("PASS Console: marking read names only the services it tells, none for a merge's own mark, and asks again when a message makes that change");
    }

    // Whether a conversation is muted is what the list says now: a change on another device wins over one made here, and a timed mute ends by itself.
    private static async Task MutedElsewhereAsync()
    {
        await using var env = await Env.CreateAsync(mergesOnClock: true);
        var alex = env.Add(Chat("messenger:alex", "Messenger", "Alex"));
        var google = env.Add(Chat("google-direct:pat", "Google Messages", "Pat"));
        var messenger = env.Add(Chat("messenger:pat", "Messenger", "Pat"));
        var pat = await env.Merges.MergeAsync("Pat", [google, messenger]);
        var session = env.Start();
        var n = 0;
        async Task<bool> Muted(string name, ChatSummary chat)
        {
            var id = "line" + n++;
            var count = session.BufferCount;
            env.Offer(chat, Msg(id, chat.Id, "hello"));
            await Until(() => session.BufferCount == count + 1);
            var hidden = !Lines(session).Any(l => l.Line.MessageId == id);
            var before = Bodies(session).Count;
            await session.SubmitAsync("/ls chats muted");
            var listed = Bodies(session).Skip(before).Any(b => b.Contains(name, StringComparison.Ordinal));
            Check(hidden == listed && hidden == !session.Typing.Visible!(chat.Id));
            return hidden;
        }
        Check(!await Muted("Alex", alex) && !await Muted("Pat", messenger));
        await session.SubmitAsync("/mute Alex");
        await session.SubmitAsync("/mute Pat");
        Check(await Muted("Alex", alex with { IsMuted = true }) && await Muted("Pat", messenger));
        // Unmuted on another device.
        env.Replace(alex);
        await env.Merges.SetMutedAsync(pat, false, null);
        Check(!await Muted("Alex", alex) && !await Muted("Pat", messenger));
        // Unmuted here, then muted there, for a while.
        await session.SubmitAsync("/unmute Alex");
        await session.SubmitAsync("/unmute Pat");
        var until = env.Clock.GetUtcNow().AddMinutes(30);
        var timed = env.Replace(alex with { IsMuted = true, MutedUntil = until });
        await env.Merges.SetMutedAsync(pat, true, until);
        Check(await Muted("Alex", timed) && await Muted("Pat", messenger));
        env.Clock.Advance(TimeSpan.FromHours(1));
        Check(!await Muted("Alex", timed) && !await Muted("Pat", messenger));
        Console.WriteLine("PASS Console: a mute or unmute on another device wins over one made here, and a timed mute that has ended hides nothing");
    }

    // /history redraws what was sent from here too, each line where it was and with how it stands.
    private static async Task HistorySentAsync()
    {
        await using var env = await Env.CreateAsync();
        var alex = env.Add(Chat("messenger:alex", "Messenger", "Alex"));
        var session = env.Build(new ConsoleHistory(() => [], _ => Task.FromResult<HistorySnapshot?>(null), []));
        session.Attach();
        env.Clock.Now = T0.AddSeconds(1);
        await env.ArriveAsync(alex, Msg("a1", alex.Id, "hey", at: T0.AddSeconds(1)));
        env.Clock.Now = T0.AddSeconds(2);
        await session.SubmitAsync("/w Alex first");
        env.Offer(alex, Msg("pending", alex.Id, "first", outgoing: true, at: T0.AddSeconds(2)));
        env.StreamClock.Now = T0.AddSeconds(3);
        await env.ArriveAsync(alex, Msg("a2", alex.Id, "ok", at: T0.AddSeconds(3)));
        // One still on its way, which the stream does not hold yet.
        env.Clock.Now = T0.AddSeconds(4);
        var receipt = new TaskCompletionSource<SendReceipt>();
        env.Sender.Next = _ => receipt.Task;
        await session.SubmitAsync("/w Alex second");
        string[] Talk() => [.. Bodies(session).Where(b => b.Contains("Alex: ", StringComparison.Ordinal))];
        string[] all = ["Alex: hey", "You → Alex: first", "Alex: ok", "You → Alex: second"];
        Check(Talk().SequenceEqual(all));
        for (var again = 0; again < 2; again++)
        {
            await session.SubmitAsync("/history");
            Check(Talk().SequenceEqual(all) && Lines(session).Single(l => l.Line.Body == all[3]).SendState == ConsoleSendState.Sending);
        }
        receipt.SetResult(new SendReceipt(alex.Id, "real-2"));
        await Until(() => Lines(session).Single(l => l.Line.Body == all[3]).SendState == ConsoleSendState.Sent);
        env.Offer(alex, Msg("real-2", alex.Id, "second", outgoing: true, at: T0.AddSeconds(5)));
        await Until(() => env.Stream.Snapshot().Any(e => e.Message?.Id == "real-2"));
        // Cleared away, both come back from what the stream holds, once each.
        await session.SubmitAsync("/clear");
        await session.SubmitAsync("/history");
        Check(Talk().SequenceEqual(all) && env.Sender.Sends == 2);
        Console.WriteLine("PASS Console: /history keeps what was sent this session, in its place and still following its send, and brings it back after /clear");
    }
}
