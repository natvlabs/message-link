using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Server;
using MessageLink.Server.Network;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.SampleServer;

// The server's notifications to phones: push.offer and push.register per device, the notifier over an event log with
// the sample server's made-up people as the services, and the Firebase setup read from its two files and signing its
// token request. Nothing reaches Firebase: the transport is a stand-in that keeps what it was given, and each push is
// opened with the phone's test key to read what it says.
internal static class PushChecks
{
    public static bool Owns(string method) => method.StartsWith("push.", StringComparison.Ordinal);

    public static async Task RunAsync()
    {
        await RegistrationAsync();
        await NotifierAsync();
        await WordlessAsync();
        await WithdrawnWhenGoneAsync();
        await SyncedWhenReadPrivatelyAsync();
        await ReadThroughAsync();
        await TakenBackAsync();
        await NoReadTimeAsync();
        await TriedAgainAsync();
        await DevicesAsync();
        await QuietAsync();
        await OutgoingSyncAsync();
        await ResolveFailureAsync();
        await AnnouncedAgainAsync();
        await HermesAsync();
        await HermesLateAsync();
        await BurstWakeAsync();
        await HeartbeatAsync();
        Sealing();
        FirebaseSetup();
        // Firebase made simple.
        FileKinds();
        await KeyCheckAsync();
        await NotTakenAsync();
        await MissingAppAsync();
        await TestPushAsync();
        await ProtocolAsync();
        HealthLine();
    }

    internal sealed class KeptTransport(PushOutcome outcome = PushOutcome.Sent) : IPushTransport
    {
        public readonly List<(string Token, byte[] Push, bool Urgent)> Sent = [];
        public PushOutcome Outcome { get; set; } = outcome;
        public Func<string, PushOutcome>? OutcomeOf { get; init; }
        public Task<PushOutcome> SendAsync(string token, string sealedPush, bool urgent, CancellationToken cancellationToken = default)
        {
            lock (Sent) Sent.Add((token, Convert.FromBase64String(sealedPush), urgent));
            return Task.FromResult(OutcomeOf?.Invoke(token) ?? Outcome);
        }
    }

    private static readonly PushOffer Offer = new(true, $"test-project", "123456", "test-key", [new PushApp("com.natvlabs.messagelink", "1:123456:android:abc")]);

    // A 65-byte uncompressed point of the right shape that is not on P-256: a real key with one bit of its y turned.
    private static byte[] OffCurve(ECDiffieHellman key)
    {
        var point = WebPushEncryption.Point(key);
        point[64] ^= 1;
        return point;
    }

    private static async Task RegistrationAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-check").FullName;
        try
        {
            var paired = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal) { ["device-1"] = 0, ["device-2"] = 0 };
            var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, paired.ContainsKey);
            using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var key = Convert.ToBase64String(WebPushEncryption.Point(phone));
            var auth = Convert.ToBase64String(new byte[16]);
            // A server with no project offers nothing and takes no registration.
            var none = new DevicePush((PushSetup?)null, registry, "device-1");
            Check(!(await none.OfferAsync()).Available, "no project, nothing offered");
            Check(await Throws<NotSupportedException>(() => none.RegisterAsync(new("token", "com.natvlabs.messagelink", key, auth))), "no project, no registration");
            var setup = new PushSetup(Offer, new KeptTransport());
            var device = new DevicePush(setup, registry, "device-1");
            Check((await device.OfferAsync()) == Offer);
            // A key that is no P-256 point (the wrong length, or the right one off the curve), a short secret, or a
            // package the project does not know is refused.
            Check(await Throws<ProtocolException>(() => device.RegisterAsync(new("token", "com.natvlabs.messagelink", Convert.ToBase64String(new byte[64]), auth))), "a key of the wrong length");
            Check(!WebPushEncryption.Accepts(OffCurve(phone)) && WebPushEncryption.Accepts(WebPushEncryption.Point(phone)), "a point off the curve is told from one on it");
            Check(await Throws<ProtocolException>(() => device.RegisterAsync(new("token", "com.natvlabs.messagelink", Convert.ToBase64String(OffCurve(phone)), auth))), "a key off the curve");
            Check(await Throws<ProtocolException>(() => device.RegisterAsync(new("token", "com.natvlabs.messagelink", key, Convert.ToBase64String(new byte[8])))), "a short secret");
            Check(await Throws<ProtocolException>(() => device.RegisterAsync(new("token", "com.other.app", key, auth))), "another app");
            Check(registry.All().Count == 0, "nothing kept for a refused registration");
            await device.RegisterAsync(new("token-1", "com.natvlabs.messagelink", key, auth));
            Check(registry.All() is [{ DeviceId: "device-1", Token: "token-1" }]);
            Check(!registry.Get("device-1")!.BackgroundSync, "legacy registration never opts into a new push kind");
            await device.RegisterAsync(new("token-1", "com.natvlabs.messagelink", key, auth, BackgroundSync: true));
            Check((await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, paired.ContainsKey)).Get("device-1")!.BackgroundSync,
                "capability upgrades with the same token and keys, and survives restart");
            Check(!registry.Get("device-1")!.Heartbeat, "a phone that did not ask gets no heartbeat");
            await device.RegisterAsync(new("token-1", "com.natvlabs.messagelink", key, auth, BackgroundSync: true, Heartbeat: true));
            Check((await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, paired.ContainsKey)).Get("device-1") is { Heartbeat: true, BackgroundSync: true },
                "the heartbeat's opt-in upgrades with the same token and keys, and survives restart");
            await device.RegisterAsync(new("token-1", "com.natvlabs.messagelink", key, auth));
            Check((await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, paired.ContainsKey)).Get("device-1") is { BackgroundSync: false, Heartbeat: false },
                "downgrading a client removes the capabilities with the same token and keys");
            // The same token under another id (the phone joined again without being removed first): one row, the newer.
            await new DevicePush(setup, registry, "device-2").RegisterAsync(new("token-1", "com.natvlabs.messagelink", key, auth));
            Check(registry.All() is [{ DeviceId: "device-2", Token: "token-1" }], "one row a token");
            await device.RegisterAsync(new("token-1b", "com.natvlabs.messagelink", key, auth));
            // A device that is not paired (removed while it registered) is refused and keeps nothing.
            Check(await Throws<ProtocolException>(() => new DevicePush(setup, registry, "device-9").RegisterAsync(new("token-9", "com.natvlabs.messagelink", key, auth))),
                "an unpaired device refused");
            Check(registry.All().Count == 2 && registry.Get("device-9") is null, "nothing kept for an unpaired device");
            // Kept across a restart; a row whose device is no longer paired (a push.json from before a revoke) is let
            // go at load, on disk too.
            paired.TryRemove("device-2", out _);
            var lines = new List<string>();
            var again = await PushRegistry.LoadAsync(folder, new CopyingProtector(), lines.Add, paired.ContainsKey);
            Check(again.All() is [{ DeviceId: "device-1", Token: "token-1b" } kept] && kept.PublicKey.AsSpan().SequenceEqual(WebPushEncryption.Point(phone)), "kept across a restart");
            Check(lines.Contains("push registrations pruned count=1") && (await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, _ => true)).All().Count == 1,
                "an unpaired device's row let go at load");
            await again.RemoveAsync("device-1", "device_removed");
            Check((await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, _ => true)).All().Count == 0, "forgotten with its device");
            Console.WriteLine("PASS push.offer says what the server offers, push.register keeps a paired device's key and token (refusing a key of the wrong length or off the curve, a short secret, another app or a device no longer paired), one row a token, across a restart (letting unpaired rows go), until the device goes");
        }
        finally { Directory.Delete(folder, true); }
    }

    internal const string LocalKey = "sample:push-local-key";

    private static async Task NotifierAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-notify").FullName;
        var world = new SampleWorld();
        var provider = new SampleProvider(world);
        using var events = new EventLog(provider);
        var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, id => id == "phone");
        using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var auth = RandomNumberGenerator.GetBytes(16);
        await registry.SetAsync(new PushRegistry.Registration("phone", "token-phone", "com.natvlabs.messagelink", WebPushEncryption.Point(phone), auth, DateTimeOffset.UtcNow));
        var transport = new KeptTransport();
        var inFront = false;
        var lines = new List<string>();
        var rows = new Rows(NotificationIdentity.ProfileOf(LocalKey)!);
        var chats = new ServiceMutes(provider);
        await using var notifier = new PushNotifier(events, chats, provider, registry, transport, _ => inFront, line => { lock (lines) lines.Add(line); }, rows, () => LocalKey);
        await Until(() => events.SubscriberCount == 1, "the notifier's feed");
        PushMessage Opened(int index) =>
            JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(transport.Sent[index].Push, phone, WebPushEncryption.Point(phone), auth), ProtocolJson.Options)!;
        long Arrives(string chatId, string text) => events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, chatId, [Arrive(world, chatId, text).Id], IsNewMessage: true));
        // Judged, and whatever it pushed sent: what follows is the outcome of everything up to that item.
        Task Handled(long seq, string what) => Until(() => notifier.Through >= seq && notifier.Settled, what);

        // Dad writes: one urgent push, sealed to the phone, padded to the one size, saying who and what.
        var dad = SampleWorld.Google("dad");
        var message = Arrive(world, dad, "Running late, start without me");
        await Handled(events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, dad, [message.Id], IsNewMessage: true)), "Dad's push");
        Check(transport.Sent.Count == 1 && transport.Sent[0] is { Token: "token-phone", Urgent: true } && transport.Sent[0].Push.Length == 16 + 4 + 1 + 65 + PushNotifier.PaddedSize + 16, "urgent, one size");
        var said = Opened(0);
        Check(said is { Kind: "message", Title: "Dad", Group: false, Text: "Running late, start without me" } && said.ChatId == dad && said.MessageId == message.Id, "what the push says");
        // Its words are the whole message, so the phone may keep them as the message before it reads it.
        Check(said.Whole, "a plain message's push holds it whole");

        // Nor one over ten minutes old, though told as new just now: a reconnect's backlog.
        var missed = world.Add(dad, (id, at) => message with { Id = id, Timestamp = at.AddMinutes(-12) })!;
        await Handled(events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, dad, [missed.Id], IsNewMessage: true)), "the backlog");
        Check(transport.Sent.Count == 1, $"a message over ten minutes old never pushes, got {transport.Sent.Count}");

        // Not again for a receipt, nor for a conversation muted at the service (as Messenger reports one), muted in
        // Message Link (a chatpref row, as the PC and the phone write one), snoozed in Message Link, filed as spam, or in
        // a muted merge. Each is judged with the phone in the background, so nothing else holds it back.
        events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, dad, [message.Id], IsNewMessage: false, ReceiptOnly: true));
        var crew = SampleWorld.Messenger("crew");
        chats.Mutes[crew] = new ServiceMute(null);
        Arrives(crew, "Muted at the service");
        var becca = SampleWorld.Google("becca");
        rows.Muted(becca);
        Arrives(becca, "Muted in Messages");
        var pharmacy = SampleWorld.Google("pharmacy");
        rows.Snoozed(pharmacy, DateTimeOffset.UtcNow.AddHours(1));
        Arrives(pharmacy, "Snoozed in Messages");
        var book = SampleWorld.Google("book");
        world.Change(book, chat => chat.Spam = true);
        Arrives(book, "Filed as spam");
        var (danielle, greg) = (SampleWorld.Messenger("danielle"), SampleWorld.Messenger("greg"));
        rows.Merged(new MergedConversation("merged:push-check", "Danielle and Greg", [await provider.GetChatAsync(danielle), await provider.GetChatAsync(greg)], Muted: true));
        await Handled(Arrives(danielle, "In a muted merge"), "the quiet ones");
        Check(transport.Sent.Count == 1, $"no push for a receipt, a conversation muted at the service or in Message Link, snoozed, filed as spam, or in a muted merge, got {transport.Sent.Count}");
        Console.WriteLine("PASS A new message goes to a phone not in front as one urgent push of one size sealed to its key, and not for a receipt, a mute at the service or in Message Link, a snooze, spam or a muted merge, each judged with the phone in the background");

        // A service mute set aside in Message Link (Value false, Until naming that mute) notifies; so does an arrival
        // in a conversation archived at its service, which the arrival returns to the inbox, and in an Instagram
        // conversation archived in Message Link before it.
        rows.SetAside(crew, chats.Mutes[crew]);
        await Handled(Arrives(crew, "Set aside"), "the set-aside mute's push");
        var landlord = SampleWorld.Google("landlord");
        Check(world.Find(landlord)!.Archived, "the landlord is archived at the service");
        await Handled(Arrives(landlord, "Rent is due"), "the archived conversation's push");
        var jess = SampleWorld.Instagram("jess");
        rows.ArchivedHere(jess, DateTimeOffset.UtcNow.AddMinutes(-5));
        await Handled(Arrives(jess, "Are you around?"), "the Instagram conversation's push");
        Check(transport.Sent.Count == 4 && Opened(1).ChatId == crew && Opened(2).ChatId == landlord && Opened(3).ChatId == jess,
            $"a set-aside service mute, a service archive and an archive in Message Link give way to an arrival, got {transport.Sent.Count}");

        // Nothing while the phone is in front.
        inFront = true;
        await Handled(Arrives(dad, "While the app is open"), "the in-front arrival");
        Check(transport.Sent.Count == 4, "no push to a phone in front");
        inFront = false;

        // Read elsewhere: the notification goes, by a quiet push.
        world.Change(dad, chat => chat.Unread = 0);
        await Handled(events.Append(new RealtimeEvent(RealtimeKind.ChatChanged, dad, [dad])), "the read push");
        Check(transport.Sent.Count == 5 && !transport.Sent[4].Urgent && Opened(4) is { Kind: "read" } read && read.ChatId == dad, "a quiet push withdraws it");
        Console.WriteLine("PASS A service mute set aside in Message Link, a service archive and an archive in Message Link give way to an arrival's push, a phone in front gets none, and a conversation read elsewhere is withdrawn quietly");

        // With the snooze gone and the merge no longer muted, the same conversations notify: it was those that held
        // them. A merge's own name is the title.
        rows.Clear();
        rows.Merged(new MergedConversation("merged:push-check", "Danielle and Greg", [await provider.GetChatAsync(danielle), await provider.GetChatAsync(greg)]));
        await Handled(Arrives(pharmacy, "No longer snoozed"), "the unsnoozed push");
        await Handled(Arrives(danielle, "No longer muted"), "the unmuted merge's push");
        Check(transport.Sent.Count == 7 && Opened(5).ChatId == pharmacy && Opened(6) is { Title: "Danielle and Greg" } merged && merged.ChatId == danielle,
            $"the snoozed and the merged conversation notify once their rows go, got {transport.Sent.Count}");

        // A voicemail says it is one, so the phone files it under its own notification category; a message says nothing
        // of calls.
        var grandma = SampleWorld.Voice("t.+15550177");
        // The arriving row is available before the list worker includes the new voicemail.
        const string key = "1234567890abcdef", number = "+12025550110";
        var incoming = MessageLink.App.Services.GoogleVoice.GoogleVoiceModels.Map(key,
            new MessageLink.App.Services.GoogleVoice.VoiceChat("new", "Caller", [new(number, "Caller", false)], true, 3000,
                new("event", "new", number, 3000, false, "voicemail", null, [], "voicemail"), false, false, false));
        chats.Arrivals[grandma] = incoming;
        rows.Links(new([key], [], new() { [NotificationIdentity.Hash(number)] = becca }, []));
        rows.Muted(becca);
        await Handled(Arrives(grandma, "New voicemail"), "the Messages mute before history refresh");
        Check(transport.Sent.Count == 7, "a voicemail honors the Messages mute");
        rows.Clear();
        chats.Arrivals.Clear();
        var voicemail = Arrive(world, grandma, "Call me back when you can", "voicemail");
        await Handled(events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, grandma, [voicemail.Id], IsNewMessage: true)), "the voicemail's push");
        Check(transport.Sent.Count == 8 && Opened(7) is { CallKind: "voicemail" } call && call.ChatId == grandma && Opened(6).CallKind is null, "a voicemail's push names its kind");

        var sent = world.Add(dad, (id, at) => message with { Id = id, IsOutgoing = true, SenderId = "self", Timestamp = at.AddDays(-2), Text = "Synthetic quote" })!;
        chats.Arrivals[dad] = (await provider.GetChatAsync(dad)) with { Participants = [new(message.SenderId, "Dad", IsSelf: false)] };
        var reacted = new RealtimeEvent(RealtimeKind.MessageChanged, dad, [sent.Id], false, DateTimeOffset.UtcNow,
            ReactionAdds: [new(sent.Id, message.SenderId, "❤️")]);
        await Handled(events.Append(reacted with { IsHistory = true }), "reaction history");
        rows.Muted(dad);
        await Handled(events.Append(reacted), "muted reaction");
        Check(transport.Sent.Count == 8, "history and muted reactions stay quiet");
        rows.Clear();
        await Handled(events.Append(reacted with { ReactionAdds = [new(sent.Id, message.SenderId, "👍", DateTimeOffset.UtcNow.AddHours(-3))] }), "queued stale reaction");
        Check(transport.Sent.Count == 8, "a stale reaction delivered now stays quiet");
        var live = reacted with { ReceivedAt = DateTimeOffset.UtcNow };
        await Handled(events.Append(live), "reaction push");
        await Handled(events.Append(live), "replayed reaction");
        Check(transport.Sent.Count == 9 && transport.Sent[8].Urgent && Opened(8) is
            { Kind: "reaction", Title: "Dad", Text: "Reacted ❤️ to “Synthetic quote”", Whole: false }, "a reaction is a separate encrypted alert");
        Check(lines.All(line => !line.Contains("Synthetic quote", StringComparison.Ordinal)), "reaction quote stays private");

        // A long message is cut to fit; a token Firebase says is gone is forgotten.
        rows.Clear();
        transport.Outcome = PushOutcome.Gone;
        await Handled(Arrives(becca, new string('é', 2000)), "the long push");
        Check(transport.Sent.Count == 10 && Opened(9).Text is { Length: > 100 and <= 601 } text && text.EndsWith('…'), "cut to fit");
        Check(!Opened(9).Whole, "a cut message's push not whole");
        Check(registry.All().Count == 0, "the gone token forgotten");
        Check(lines.All(line => !line.Contains("token-phone", StringComparison.Ordinal) && !line.Contains("Running late", StringComparison.Ordinal)), "nothing of a token or a message logged");
        Console.WriteLine("PASS Once a snooze and a merge's mute go the same conversations notify (a merge under its own name), a voicemail names its kind, long words are cut to fit, a gone token is forgotten, and nothing of a token or a message is logged");
        Directory.Delete(folder, true);
    }

    // A message with no words says what it carries as its row does on every device, a file without its name, and is never taken for its own words.
    private static async Task WordlessAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-wordless").FullName;
        var world = new SampleWorld();
        var provider = new SampleProvider(world);
        using var events = new EventLog(provider);
        var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, id => id == "phone");
        using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var auth = RandomNumberGenerator.GetBytes(16);
        await registry.SetAsync(new PushRegistry.Registration("phone", "token-phone", "com.natvlabs.messagelink", WebPushEncryption.Point(phone), auth, DateTimeOffset.UtcNow));
        var transport = new KeptTransport();
        await using var notifier = new PushNotifier(events, new ServiceMutes(provider), provider, registry, transport, _ => false, _ => { }, new Rows(NotificationIdentity.ProfileOf(LocalKey)!), () => LocalKey);
        await Until(() => events.SubscriberCount == 1, "the notifier's feed");
        var danielle = SampleWorld.Messenger("danielle");
        var cases = new (MessageAttachment File, string Words)[]
        {
            (new("IMG_1.jpg", "img", "image/jpeg", null, false, false, false, "m1"), "Photo"),
            (new(null, "img", "image/gif", null, false, true, false, "m1"), "GIF"),
            (new(null, "file", "video/mp4", null, false, true, false, "m1"), "GIF"),
            (new(null, "img", "image/webp", null, false, false, true, "m1"), "Sticker"),
            (new("VID_1.mp4", "video", "video/mp4", null, false, false, false, "m1"), "Video"),
            (new("Voice message", "audio", "audio/mp4", null, false, false, false, "m1"), "Voice message"),
            (new("report.pdf", "file", "application/pdf", 10, false, false, false, "m1"), "File"),
        };
        foreach (var (file, words) in cases)
        {
            var before = transport.Sent.Count;
            var arrived = Arrive(world, danielle, null, files: file);
            var seq = events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, danielle, [arrived.Id], IsNewMessage: true));
            await Until(() => notifier.Through >= seq && notifier.Settled, words);
            Check(transport.Sent.Count == before + 1, words + " pushed once");
            var said = JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(transport.Sent[^1].Push, phone, WebPushEncryption.Point(phone), auth), ProtocolJson.Options)!;
            Check(said.Text == words && !said.Whole, $"{words}: the push said {said.Text}");
        }
        Console.WriteLine("PASS A message with no words pushes what it carries, worded as its row is, never as its own words");
        Directory.Delete(folder, true);
    }

    // A conversation that leaves the list takes its notification with it: an old one still offers Reply. A phone in
    // front is told as well, as its list takes the change but leaves the notification, and one never told of the
    // conversation hears nothing.
    private static async Task WithdrawnWhenGoneAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-gone").FullName;
        var world = new SampleWorld();
        var provider = new SampleProvider(world);
        using var events = new EventLog(provider);
        var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, id => id == "phone");
        using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var auth = RandomNumberGenerator.GetBytes(16);
        await registry.SetAsync(new PushRegistry.Registration("phone", "token-phone", "com.natvlabs.messagelink", WebPushEncryption.Point(phone), auth, DateTimeOffset.UtcNow));
        var transport = new KeptTransport();
        var inFront = false;
        await using var notifier = new PushNotifier(events, new ServiceMutes(provider), provider, registry, transport, _ => inFront, _ => { }, new Rows(NotificationIdentity.ProfileOf(LocalKey)!), () => LocalKey);
        await Until(() => events.SubscriberCount == 1, "the notifier's feed");
        PushMessage Opened(int index) =>
            JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(transport.Sent[index].Push, phone, WebPushEncryption.Point(phone), auth), ProtocolJson.Options)!;
        Task Handled(long seq, string what) => Until(() => notifier.Through >= seq && notifier.Settled, what);
        var dad = SampleWorld.Google("dad");
        var danielle = SampleWorld.Messenger("danielle");

        await Handled(events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, dad, [Arrive(world, dad, "First stop").Id], IsNewMessage: true)), "the arrival");
        Check(transport.Sent.Count == 1, "the arrival's push");
        await Handled(events.Append(new RealtimeEvent(RealtimeKind.ChatDeleted, danielle)), "a conversation never told of going");
        Check(transport.Sent.Count == 1, "a conversation the phone was never told of was withdrawn");
        await Handled(events.Append(new RealtimeEvent(RealtimeKind.ChatDeleted, dad)), "the conversation going");
        Check(transport.Sent.Count == 2 && !transport.Sent[1].Urgent && Opened(1) is { Kind: "read" } gone && gone.ChatId == dad, "a conversation gone left its notification");
        await Handled(events.Append(new RealtimeEvent(RealtimeKind.ChatDeleted, dad)), "the conversation going again");
        Check(transport.Sent.Count == 2, "a conversation already withdrawn was withdrawn again");

        await Handled(events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, danielle, [Arrive(world, danielle, "Behind").Id], IsNewMessage: true)), "an arrival behind");
        Check(transport.Sent.Count == 3, "the second arrival's push");
        inFront = true;
        await Handled(events.Append(new RealtimeEvent(RealtimeKind.ChatDeleted, danielle)), "the conversation going with the phone in front");
        Check(transport.Sent.Count == 4 && Opened(3) is { Kind: "read" } shown && shown.ChatId == danielle, "a phone in front kept the notification of a conversation gone");
        inFront = false;
        await Handled(events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, dad, [Arrive(world, dad, "Filed later").Id], IsNewMessage: true)), "an arrival later filed as spam");
        Check(transport.Sent.Count == 5, "the arrival's push before spam");
        await provider.SetAsync(dad, ChatSetting.Spam, true);
        await Handled(events.Append(new RealtimeEvent(RealtimeKind.ChatChanged, dad)), "the conversation filed as spam");
        Check(transport.Sent.Count == 6 && Opened(5) is { Kind: "read" } filed && filed.ChatId == dad, "a conversation filed as spam kept its notification");
        Console.WriteLine("PASS A conversation gone from the list takes its notification with it, on a phone in front too, and only where one was shown");

        // A scheduled message held as not sent: urgent, naming the conversation and nothing it said.
        Check(notifier.ScheduledHeld(dad) == 1, "a held scheduled message told nobody");
        await Until(() => notifier.Settled && transport.Sent.Count == 7, "the held message's push");
        Check(transport.Sent[6].Urgent && Opened(6) is { Kind: "scheduled", Text: null, MessageId: null } held && held.ChatId == dad, "the held message's push");
        Console.WriteLine("PASS A scheduled message held as not sent tells every phone, naming only its conversation");
        Directory.Delete(folder, true);
    }

    // A conversation read privately stays unread at its service, so only the read-here row says it was read. The phone
    // judges its notifications by that row itself, so a mark reaching the newest message it was told of only wakes it to
    // read the row. Never a "read": the phone would take its own copy for the service's, and drop the mark everywhere.
    private static async Task SyncedWhenReadPrivatelyAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-private").FullName;
        try
        {
            var world = new SampleWorld();
            var provider = new SampleProvider(world);
            using var events = new EventLog(provider);
            var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, id => id is "phone" or "legacy");
            using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var auth = RandomNumberGenerator.GetBytes(16);
            var registration = new PushRegistry.Registration("phone", "token-phone", "com.natvlabs.messagelink", WebPushEncryption.Point(phone), auth, DateTimeOffset.UtcNow, BackgroundSync: true);
            await registry.SetAsync(registration);
            var transport = new KeptTransport();
            var rows = new Rows(NotificationIdentity.ProfileOf(LocalKey)!);
            var chats = new ServiceMutes(provider);
            var inFront = false;
            await using var notifier = new PushNotifier(events, chats, provider, registry, transport, _ => inFront, _ => { }, rows, () => LocalKey);
            await Until(() => events.SubscriberCount == 1, "the private reads' feed");
            // What each step sent, as "token kind conversation", a "!" for urgent.
            async Task<string[]> Sends(long seq, string what)
            {
                await Until(() => notifier.Through >= seq && notifier.Settled, what);
                var said = transport.Sent.Select(sent => (sent, Push: JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(sent.Push, phone, WebPushEncryption.Point(phone), auth), ProtocolJson.Options)!))
                    .Select(one => $"{one.sent.Token} {one.Push.Kind}{(one.sent.Urgent ? "!" : "")} {one.Push.ChatId}").ToArray();
                transport.Sent.Clear();
                return said;
            }
            Task<string[]> Told(ChatMessage message, string what) => Sends(events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, message.ChatId, [message.Id], IsNewMessage: true)), what);
            Task<string[]> Marked(string what, params (string Chat, DateTimeOffset At)[] marks) => Sends(events.AppendShared(rows.ReadHere(marks)), what);
            void Sent(string[] sent, string what, params string[] expected) => Check(sent.SequenceEqual(expected), $"{what}: sent [{string.Join(", ", sent)}]");
            var dad = SampleWorld.Google("dad");
            string arrival = $"token-phone message! {dad}", sync = $"token-phone sync {dad}", read = $"token-phone read {dad}";

            var first = Arrive(world, dad, "Read at the PC, privately");
            Sent(await Told(first, "the arrival"), "the arrival", arrival);
            var asked = chats.Asked;
            Sent(await Marked("the private read", (dad, first.Timestamp)), "a private read of the message told", sync);
            Check((await provider.GetChatAsync(dad)).UnreadCount > 0 && chats.Asked == asked, "a private read told the service, or asked it");
            Sent(await Marked("the same mark again", (dad, first.Timestamp)), "the same mark again");
            Console.WriteLine("PASS A private read of a message a phone was told of sends it one quiet sync, never a read, with the service neither told nor asked");

            // Told twice, the newer first. A mark through the older, a row that can't be read and another row's change say
            // nothing of the newer.
            var second = Arrive(world, dad, "One more thing");
            var third = Arrive(world, dad, "And another");
            Sent(await Told(third, "an arrival after the mark"), "an arrival after a private read", arrival);
            Sent(await Told(second, "an older one after it"), "an older message after it", arrival);
            Sent(await Marked("a mark through the older of two", (dad, second.Timestamp)), "a mark older than the newest message told");
            rows.Failing = true;
            Sent(await Marked("a mark that can't be read", (dad, third.Timestamp)), "a read-here row that can't be read");
            rows.Failing = false;
            Sent(await Sends(events.AppendShared(new SharedChange("epoch", 1, [new SharedRow("preferences:another", 1)])), "another row's change"), "another row's change");
            Sent(await Marked("a mark through the newer", (dad, third.Timestamp)), "a mark through the newest message told", sync);

            // The service's own word is still a "read", once, after a private read too, and for a phone that takes no sync.
            await registry.SetAsync(registration with { DeviceId = "legacy", Token = "token-legacy", BackgroundSync = false });
            var fourth = Arrive(world, dad, "Read here, then at its service");
            Sent(await Told(fourth, "an arrival for both"), "an arrival for both", arrival, $"token-legacy message! {dad}");
            Sent(await Marked("its private read", (dad, fourth.Timestamp)), "a private read, one phone taking no sync", sync);
            world.Change(dad, chat => chat.Unread = 0);
            var changed = new RealtimeEvent(RealtimeKind.ChatChanged, dad, [dad]);
            Sent(await Sends(events.Append(changed), "the read at its service"), "a read at the service after a private one", read, $"token-legacy read {dad}");
            Sent(await Sends(events.Append(changed), "the read announced again"), "a read at the service announced again");
            await registry.RemoveAsync("legacy", "device_removed");
            Console.WriteLine("PASS A mark older than the newest message told, or one that can't be read, sends nothing, and a read at the service still withdraws once, on a phone that takes no sync too");

            // An encrypted Messenger message's time is whole seconds, so a new one can have the very time of the one read
            // before it: pushed as ever.
            var same = Arrive(world, dad, "In the same second");
            rows.ReadHere((dad, same.Timestamp));
            Sent(await Told(same, "an arrival at a mark's own time"), "an arrival at a mark's own time", arrival);
            inFront = true;
            Sent(await Marked("a private read with the phone in front", (dad, same.Timestamp)), "a private read with the phone in front");
            inFront = false;
            Sent(await Marked("the row written again", (dad, same.Timestamp)), "a read the phone took in front");
            Console.WriteLine("PASS An arrival is pushed whatever its conversation's mark says, and a phone in front, which takes the mark itself, is sent nothing for it");

            // Several conversations read at once are one wake: a sync brings every mark.
            var greg = SampleWorld.Messenger("greg");
            var (one, other) = (Arrive(world, dad, "From Dad"), Arrive(world, greg, "From Greg"));
            await Told(one, "the first of two conversations");
            await Told(other, "the second");
            Check((await Marked("both read", (dad, one.Timestamp), (greg, other.Timestamp))) is [var wake] && wake.StartsWith("token-phone sync ", StringComparison.Ordinal), "two conversations read at once woke the phone other than once");
            Sent(await Marked("the row again", (dad, one.Timestamp), (greg, other.Timestamp)), "both read, the row written again");
            Console.WriteLine("PASS Several conversations read privately at once wake the phone once");
        }
        finally { Directory.Delete(folder, true); }
    }

    // A read withdraws no more than it covered: its push carries the time of the newest message the phone was told of,
    // since Android can hold it past a newer one. A phone in front is sent it too: its list takes the read, but the
    // notification it already had stays up. One for a conversation gone names no time, so everything of it goes.
    private static async Task ReadThroughAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-through").FullName;
        try
        {
            var world = new SampleWorld();
            var provider = new SampleProvider(world);
            using var events = new EventLog(provider);
            var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, id => id == "phone");
            using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var key = WebPushEncryption.Point(phone);
            var auth = RandomNumberGenerator.GetBytes(16);
            await registry.SetAsync(new("phone", "token-phone", "com.natvlabs.messagelink", key, auth, DateTimeOffset.UtcNow));
            var transport = new KeptTransport();
            var inFront = false;
            await using var notifier = new PushNotifier(events, new ServiceMutes(provider), provider, registry, transport, _ => inFront, _ => { },
                new Rows(NotificationIdentity.ProfileOf(LocalKey)!), () => LocalKey);
            await Until(() => events.SubscriberCount == 1, "the reads' feed");
            async Task<PushMessage[]> Sends(RealtimeEvent change, string what)
            {
                var seq = events.Append(change);
                await Until(() => notifier.Through >= seq && notifier.Settled, what);
                var said = transport.Sent.Select(sent => JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(sent.Push, phone, key, auth), ProtocolJson.Options)!).ToArray();
                transport.Sent.Clear();
                return said;
            }
            Task<PushMessage[]> Told(ChatMessage message) => Sends(new(RealtimeKind.MessageChanged, message.ChatId, [message.Id], IsNewMessage: true), "an arrival");
            var dad = SampleWorld.Google("dad");
            var read = new RealtimeEvent(RealtimeKind.ChatChanged, dad, [dad]);

            var (first, second) = (Arrive(world, dad, "Told second"), Arrive(world, dad, "Told first"));
            await Told(second);
            await Told(first);
            world.Change(dad, chat => chat.Unread = 0);
            Check(await Sends(read, "the read") is [{ Kind: "read" } through] && through.ChatId == dad && through.At == second.Timestamp,
                "a read's push did not say how far the phone was told");

            var third = Arrive(world, dad, "Shown before the app opened");
            await Told(third);
            inFront = true;
            world.Change(dad, chat => chat.Unread = 0);
            Check(await Sends(read, "a read with the phone in front") is [{ Kind: "read" } front] && front.At == third.Timestamp,
                "a phone in front kept the notification of a conversation read elsewhere");
            Check((await Sends(read, "the read announced again")).Length == 0, "a read was sent twice");

            inFront = false;
            await Told(Arrive(world, dad, "Then gone"));
            Check(await Sends(new(RealtimeKind.ChatDeleted, dad), "the conversation going") is [{ Kind: "read", At: null }], "a conversation gone named a time, so a phone would keep what is newer");
            Console.WriteLine("PASS A read's push says how far the phone was told, goes to a phone in front too, and names no time for a conversation gone");
        }
        finally { Directory.Delete(folder, true); }
    }

    // A new Messenger chat counts nothing unread before Facebook has said how far reading went, so its row says nothing
    // of reading: its push stays until a read time, the account's own later message, or a message in it taken back or
    // edited withdraws it. The message's event comes first, then its row's.
    private static async Task NoReadTimeAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-no-read-time").FullName;
        try
        {
            await using var rig = await PhoneRig.StartAsync(folder);
            var danielle = SampleWorld.Messenger("danielle");
            async Task<ChatMessage> PushedAsync(string words)
            {
                var message = Arrive(rig.World, danielle, words);
                await rig.RowAsync(message);
                Check(await rig.SaysAsync(rig.Arrival(message)) == "message", $"\"{words}\" was not pushed");
                Check(await rig.SaysAsync(rig.RowChange(danielle)) == "", $"\"{words}\" was withdrawn, though nobody was said to have read it");
                return message;
            }
            async Task WithdrawnAsync(ChatMessage newest, string what)
            {
                Check(await rig.SaysAsync(rig.RowChange(danielle)) == "read" && rig.Last!.At == newest.Timestamp, what + " did not withdraw the push");
                Check(await rig.SaysAsync(rig.RowChange(danielle)) == "", what + " withdrew it twice");
            }
            var first = await PushedAsync("Synthetic first");
            Check(await rig.SaysAsync(rig.Arrival(first)) + await rig.SaysAsync(rig.RowChange(danielle)) == "", "a message announced again, unchanged, was pushed or withdrawn");
            await rig.RowAsync(first, readUpTo: first.Timestamp);
            await WithdrawnAsync(first, "a read time");

            var answered = await PushedAsync("Synthetic question");
            await rig.RowAsync(answered with { IsOutgoing = true, Timestamp = answered.Timestamp.AddSeconds(3) });
            await WithdrawnAsync(answered, "an answer from another device");

            // An encrypted message leaves its chat; any other stays as one taken back, announced as new again. Either,
            // or an edit, withdraws what the phone shows, an older message's too.
            await PushedAsync("Synthetic, left");
            var removed = await PushedAsync("Synthetic, removed");
            Check(await rig.SaysAsync(rig.Removal(removed)) == "", "a removal pushed before its row's change");
            await WithdrawnAsync(removed, "a message removed");
            var older = await PushedAsync("Synthetic, taken back");
            var newer = await PushedAsync("Synthetic, after it");
            rig.World.ChangeMessage(danielle, older.Id, message => message with { IsDeleted = true, Text = null });
            Check(await rig.SaysAsync(rig.Arrival(older)) == "", "a message taken back was pushed");
            await WithdrawnAsync(newer, "a message taken back");
            var edited = await PushedAsync("Synthetic, edited");
            rig.World.ChangeMessage(danielle, edited.Id, message => message with { Text = "Synthetic, other words", EditedAt = DateTimeOffset.UtcNow });
            Check(await rig.SaysAsync(rig.Arrival(edited)) == "", "an edit was pushed");
            await WithdrawnAsync(edited, "an edit");

            // Its push waits out a failed try as any other's does.
            rig.Google.Result = new(PushOutcome.Failed, 503, NotTaken: true);
            var late = Arrive(rig.World, danielle, "Synthetic, late");
            await rig.RowAsync(late);
            await rig.ReachesAsync(rig.Arrival(late));
            await Until(() => rig.Waiting == 1, "the push waiting");
            await rig.ReachesAsync(rig.RowChange(danielle));
            rig.Google.Result = new(PushOutcome.Sent, 200);
            rig.Retry();
            Check(await rig.SaidAsync() == "message,message", "a push nobody had read was not tried again");
            Console.WriteLine("PASS A Messenger chat with nothing unread and no read time keeps its push until a read time, an answer, or a message in it taken back or edited");
        }
        finally { Directory.Delete(folder, true); }
    }

    // A message taken back leaves nothing unread, and its chat's row withdraws its words from the phone: at once, with
    // the phone in front too, and a push of it waiting for its next try never goes. Messenger's with no read time is the
    // same.
    private static async Task TakenBackAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-taken-back").FullName;
        try
        {
            await using var rig = await PhoneRig.StartAsync(folder);
            foreach (var chat in new[] { SampleWorld.Instagram("becca"), SampleWorld.Google("dad"), SampleWorld.Messenger("danielle") })
            {
                var unread = ServiceTags.Messenger.Owns(chat) ? 0 : 1;
                var shown = Arrive(rig.World, chat, "Synthetic, taken back");
                await rig.RowAsync(shown, unread);
                Check(await rig.SaysAsync(rig.Arrival(shown)) == "message", chat + ": the arrival was not pushed");
                await rig.RowAsync(shown);
                Check(await rig.SaysAsync(rig.Removal(shown)) + await rig.SaysAsync(rig.RowChange(chat)) == "read" && rig.Last!.At == shown.Timestamp,
                    chat + ": a message taken back kept its words on the phone");

                rig.Google.Result = new(PushOutcome.Failed, 503, NotTaken: true);
                var waiting = Arrive(rig.World, chat, "Synthetic, never delivered");
                await rig.RowAsync(waiting, unread);
                var before = rig.Waiting;
                await rig.ReachesAsync(rig.Arrival(waiting));
                await Until(() => rig.Waiting == before + 1, "a push waiting");
                rig.Google.Result = new(PushOutcome.Sent, 200);
                rig.InFront = true;
                await rig.RowAsync(waiting);
                await rig.ReachesAsync(rig.Removal(waiting));
                await rig.ReachesAsync(rig.RowChange(chat));
                rig.InFront = false;
                rig.Retry();
                Check(await rig.SaidAsync() == "message,read", chat + ": a message taken back with the phone in front was tried again");
            }
            Console.WriteLine("PASS A message taken back is withdrawn from the phone by its chat's row, in front or not, and is never tried again");
        }
        finally { Directory.Delete(folder, true); }
    }

    // One phone, and what it is sent for each change; its retries wait for the check.
    private sealed class PhoneRig : IAsyncDisposable
    {
        public readonly SampleWorld World = new();
        public readonly StatusTransport Google = new(new(PushOutcome.Sent, 200));
        public volatile bool InFront;
        private readonly ECDiffieHellman phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        private readonly byte[] auth = RandomNumberGenerator.GetBytes(16);
        private readonly SemaphoreSlim over = new(0);
        private SampleProvider provider = null!;
        private EventLog events = null!;
        private ServiceMutes chats = null!;
        private PushNotifier notifier = null!;
        private int waiting;

        public static async Task<PhoneRig> StartAsync(string folder)
        {
            var rig = new PhoneRig();
            rig.provider = new(rig.World);
            rig.events = new(rig.provider);
            rig.chats = new(rig.provider);
            var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, id => id == "phone");
            await registry.SetAsync(new("phone", "token-phone", "com.natvlabs.messagelink", WebPushEncryption.Point(rig.phone), rig.auth, DateTimeOffset.UtcNow));
            rig.notifier = new(rig.events, rig.chats, rig.provider, registry, rig.Google, _ => rig.InFront, _ => { }, new Rows(NotificationIdentity.ProfileOf(LocalKey)!), () => LocalKey)
            {
                RetryWait = (_, token) => { Interlocked.Increment(ref rig.waiting); return rig.over.WaitAsync(token); },
            };
            await Until(() => rig.events.SubscriberCount == 1, "the phone's feed");
            return rig;
        }

        /// <summary>The pushes that have waited for another try so far.</summary>
        public int Waiting => Volatile.Read(ref waiting);
        public void Retry() => over.Release();
        /// <summary>The last push the last answer held.</summary>
        public PushMessage? Last { get; private set; }

        /// <summary>The message's conversation as its service lists it now, this its newest.</summary>
        public async Task RowAsync(ChatMessage message, int unread = 0, DateTimeOffset? readUpTo = null) => chats.Arrivals[message.ChatId] =
            (await provider.GetChatAsync(message.ChatId)) with { LastActivity = message.Timestamp, Preview = message, UnreadCount = unread, ReadUpTo = readUpTo };

        public RealtimeEvent Arrival(ChatMessage message) => new(RealtimeKind.MessageChanged, message.ChatId, [message.Id], IsNewMessage: true);
        public RealtimeEvent Removal(ChatMessage message) => new(RealtimeKind.MessageDeleted, message.ChatId, [message.Id]);
        public RealtimeEvent RowChange(string chat) => new(RealtimeKind.ChatChanged, null, [chat]);

        public async Task ReachesAsync(RealtimeEvent change)
        {
            var seq = events.Append(change);
            await Until(() => notifier.Through >= seq, "the change judged");
        }

        /// <summary>The kinds of push sent since the last answer, once none is waiting.</summary>
        public async Task<string> SaidAsync()
        {
            await Until(() => notifier.Settled, "the pushes sent");
            lock (Google.Sent)
            {
                var said = Google.Sent.Select(sent => JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(sent.Push, phone, WebPushEncryption.Point(phone), auth), ProtocolJson.Options)!).ToArray();
                Google.Sent.Clear();
                Last = said.LastOrDefault();
                return string.Join(",", said.Select(push => push.Kind));
            }
        }

        public async Task<string> SaysAsync(RealtimeEvent change)
        {
            await ReachesAsync(change);
            return await SaidAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await notifier.DisposeAsync();
            events.Dispose();
            over.Dispose();
            phone.Dispose();
        }
    }

    // A push Google certainly did not take is tried again a few times, apart from the queue; any other failure is not,
    // since the phone may have it. What has changed meanwhile decides: a conversation read, a newer message after a
    // read, a phone now in front.
    private static async Task TriedAgainAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-again").FullName;
        try
        {
            var world = new SampleWorld();
            var provider = new SampleProvider(world);
            using var events = new EventLog(provider);
            var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, id => id == "phone");
            using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var key = WebPushEncryption.Point(phone);
            var auth = RandomNumberGenerator.GetBytes(16);
            await registry.SetAsync(new("phone", "token-phone", "com.natvlabs.messagelink", key, auth, DateTimeOffset.UtcNow, BackgroundSync: true));
            PushResult notTaken = new(PushOutcome.Failed, 503, NotTaken: true), taken = new(PushOutcome.Sent, 200);
            var google = new StatusTransport(taken);
            var health = new PushHealth(TimeProvider.System, _ => { });
            var inFront = false;
            var rows = new Rows(NotificationIdentity.ProfileOf(LocalKey)!);
            // Each pause asked for, and over only when the check says so.
            var pauses = new ConcurrentQueue<TimeSpan>();
            using var over = new SemaphoreSlim(0);
            var chats = new ServiceMutes(provider);
            await using var notifier = new PushNotifier(events, chats, provider, registry, google, _ => inFront, _ => { }, rows, () => LocalKey, health: health)
            {
                RetryWait = (pause, token) => { pauses.Enqueue(pause); return over.WaitAsync(token); },
            };
            await Until(() => events.SubscriberCount == 1, "the retries' feed");
            PushMessage[] Opened()
            {
                lock (google.Sent)
                    return google.Sent.Select(sent => JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(sent.Push, phone, key, auth), ProtocolJson.Options)!).ToArray();
            }
            string[] Said() => Opened().Select(push => push.Kind + (push.Text is { } text ? " " + text : "")).ToArray();
            Task Waiting(int count, string what) => Until(() => pauses.Count == count, what);
            Task Tried(int count, string what) => Until(() => { lock (google.Sent) return google.Sent.Count == count; }, what);
            // Every push gone, dropped or given up on, and what went, in order.
            async Task Expect(string what, params string[] expected)
            {
                await Until(() => notifier.Settled, what);
                Check(Said().SequenceEqual(expected), $"{what}: sent [{string.Join(", ", Said())}]");
                lock (google.Sent) google.Sent.Clear();
                google.Result = taken;
                pauses.Clear();
            }
            var (dad, greg) = (SampleWorld.Google("dad"), SampleWorld.Messenger("greg"));
            Task Reached(long seq, string what) => Until(() => notifier.Through >= seq, what);
            Task ArrivesAsync(ChatMessage message) => Reached(events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, message.ChatId, [message.Id], IsNewMessage: true)), "an arrival");
            Task ReadAsync(string chat)
            {
                // A read at Messenger says how far it went, as the sample's row doesn't.
                world.Change(chat, one => { one.Unread = 0; chats.Reads[chat] = one.Messages[^1].Timestamp; });
                return Reached(events.Append(new RealtimeEvent(RealtimeKind.ChatChanged, chat, [chat])), "a read");
            }
            PushPhone Phone() => health.Status(true, registry, [new("phone", "Pixel", DateTimeOffset.UtcNow, null)]).Phones!.Single();

            // Another conversation's push goes while the first waits for its second try.
            google.Result = notTaken;
            await ArrivesAsync(Arrive(world, dad, "One"));
            await Waiting(1, "a push not taken waiting");
            google.Result = taken;
            await ArrivesAsync(Arrive(world, greg, "Other"));
            await Tried(2, "another conversation's push meanwhile");
            over.Release();
            await Expect("a push not taken", "message One", "message Other", "message One");
            Check(Phone().State == PushPhoneStates.On, "a push that went at last still counts as failed");

            // Never without end, each pause longer, and one failed push however many tries.
            google.Result = notTaken;
            over.Release(3);
            await ArrivesAsync(Arrive(world, dad, "Two"));
            await Tried(4, "every try");
            await Until(() => notifier.Settled, "the last try");
            Check(pauses.SequenceEqual([TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(90)]), "the pauses: " + string.Join(", ", pauses));
            await Expect("a push never taken", "message Two", "message Two", "message Two", "message Two");
            Check(Phone() is { State: PushPhoneStates.Failing, Failures: 1 }, $"one push's tries counted as {Phone().Failures} failed");

            // The wait Google asks for, unless it runs past the time a message is news.
            google.Result = notTaken with { RetryAfter = TimeSpan.FromMinutes(1) };
            await ArrivesAsync(Arrive(world, dad, "Later"));
            await Waiting(1, "a push told to wait");
            Check(pauses.Single() == TimeSpan.FromMinutes(1), "the wait Google asks for was not kept");
            google.Result = taken;
            over.Release();
            await Expect("a push told to wait", "message Later", "message Later");
            google.Result = notTaken with { RetryAfter = TimeSpan.FromHours(1) };
            await ArrivesAsync(Arrive(world, dad, "Three"));
            await Expect("a push told to wait an hour", "message Three");

            // Google may have it (a timeout, a gateway's answer): the phone could show it twice.
            google.Result = new(PushOutcome.Failed);
            await ArrivesAsync(Arrive(world, dad, "Four"));
            await Expect("a push Google may have", "message Four");

            // Read meanwhile, at its service or privately: it does not go, though a newer message came after the read.
            await ReadAsync(dad);
            await Expect("the reads so far", "read");
            google.Result = notTaken;
            await ArrivesAsync(Arrive(world, dad, "Five"));
            await Waiting(1, "a push waiting as its conversation is read");
            google.Result = taken;
            await ReadAsync(dad);
            await ArrivesAsync(Arrive(world, dad, "Six"));
            await Tried(3, "the arrival after the read");
            over.Release();
            await Expect("a push whose conversation was read", "message Five", "read", "message Six");
            await ReadAsync(dad);
            await Expect("the read after it", "read");
            google.Result = notTaken;
            var seventh = Arrive(world, dad, "Seven");
            await ArrivesAsync(seventh);
            await Waiting(1, "a push waiting as its conversation is read privately");
            google.Result = taken;
            await Reached(events.AppendShared(rows.ReadHere((dad, seventh.Timestamp))), "the private read");
            await Tried(2, "the private read's sync");
            over.Release();
            await Expect("a push read privately", "message Seven", "sync");

            // Two waiting in one conversation, neither of them read: both go.
            google.Result = notTaken;
            await ArrivesAsync(Arrive(world, greg, "Eight"));
            await ArrivesAsync(Arrive(world, greg, "Nine"));
            await Waiting(2, "two pushes waiting");
            google.Result = taken;
            over.Release();
            await Tried(3, "the first of two");
            over.Release();
            await Expect("two not taken", "message Eight", "message Nine", "message Eight", "message Nine");

            // A read that did not go is sent again, saying how long ago it was, unless the phone was told of something
            // newer since.
            google.Result = notTaken;
            await ReadAsync(greg);
            await Waiting(1, "a read not taken waiting");
            google.Result = taken;
            await Task.Delay(40);
            over.Release();
            await Tried(2, "the read's second try");
            Check(Opened() is [{ HeldMs: null }, { HeldMs: >= 20 }], "a read sent again did not say how long ago it was");
            lock (google.Sent) Check(Encoding.UTF8.GetString(PushCryptoChecks.Open(google.Sent[1].Push, phone, key, auth)).Contains("\"heldMs\":"), "the name the phone reads it by");
            await Expect("a read not taken", "read", "read");
            await ArrivesAsync(Arrive(world, greg, "Ten"));
            await Expect("that arrival", "message Ten");
            google.Result = notTaken;
            await ReadAsync(greg);
            await Waiting(1, "a read waiting as something newer comes");
            google.Result = taken;
            await ArrivesAsync(Arrive(world, greg, "Eleven"));
            await Tried(2, "the newer arrival");
            over.Release();
            await Expect("a read older than the newest told", "read", "message Eleven");

            // The phone came to the front, where it shows the message itself.
            google.Result = notTaken;
            await ArrivesAsync(Arrive(world, greg, "Twelve"));
            await Waiting(1, "a push waiting as the phone opens");
            (inFront, google.Result) = (true, taken);
            over.Release();
            await Expect("a push the phone no longer needs", "message Twelve");
            Console.WriteLine("PASS A push Google certainly did not take is tried again a few times without holding up another, never one it may have, and not once its conversation was read, something newer was told or the phone came to the front");
        }
        finally { Directory.Delete(folder, true); }
    }

    private static async Task OutgoingSyncAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-outgoing").FullName;
        try
        {
            var world = new SampleWorld();
            var provider = new SampleProvider(world);
            using var events = new EventLog(provider);
            var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, id => id is "phone" or "legacy");
            using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var key = WebPushEncryption.Point(phone);
            var auth = RandomNumberGenerator.GetBytes(16);
            await registry.SetAsync(new("phone", "token-phone", "com.natvlabs.messagelink", key, auth, DateTimeOffset.UtcNow, BackgroundSync: true));
            await registry.SetAsync(new("legacy", "token-legacy", "com.natvlabs.messagelink", key, auth, DateTimeOffset.UtcNow));
            var transport = new KeptTransport();
            var front = false;
            var rows = new Rows(NotificationIdentity.ProfileOf(LocalKey)!);
            var chat = SampleWorld.Messenger("crew");
            rows.Muted(chat);
            rows.Snoozed(chat, DateTimeOffset.UtcNow.AddHours(1));
            await using var notifier = new PushNotifier(events, provider, provider, registry, transport, _ => front, _ => { }, rows, () => LocalKey);
            await Until(() => events.SubscriberCount == 1, "the outgoing notifier's feed");
            ChatMessage Sent() => world.Add(chat, (id, at) => new ChatMessage(id, chat, "self", "You", at, SampleWorld.SortKey(at), "Sent at the PC", "text", true,
                false, false, null, null, [], [], new MessageDelivery("SUCCESS", null, null, null, new Dictionary<string, bool?>())))!;
            async Task Changed(ChatMessage message, bool receipt = false, bool history = false)
            {
                var seq = events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, chat, [message.Id], IsNewMessage: false, ReceiptOnly: receipt, IsHistory: history));
                await Until(() => notifier.Through >= seq && notifier.Settled, "the outgoing change");
            }
            var first = Sent();
            await Changed(first);
            Check(transport.Sent.Count == 1 && transport.Sent[0] is { Token: "token-phone", Urgent: false }, "only an opted-in background phone receives a normal-priority sync");
            var opened = JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(transport.Sent[0].Push, phone, key, auth), ProtocolJson.Options)!;
            Check(opened.Kind == "sync" && opened.ChatId == chat && opened.Title is null && opened.Text is null && opened.MessageId is null,
                "outgoing sync contains no alert, sender or message words");
            await Changed(first);
            await Changed(first, receipt: true);
            await Changed(Sent(), history: true);
            Check(transport.Sent.Count == 1, "echoes, receipts and historical messages do not wake the phone again");
            front = true;
            var second = Sent();
            await Changed(second);
            Check(transport.Sent.Count == 1, "a phone in front already receives the live event");
            front = false;
            await Changed(second);
            Check(transport.Sent.Count == 2, "another outgoing message wakes it, including in a muted and snoozed conversation");
            await registry.SetAsync(registry.Get("phone")! with { BackgroundSync = false });
            await Changed(Sent());
            Check(transport.Sent.Count == 2, "legacy or downgraded clients never receive sync");
            Check(transport.Sent.All(sent => !sent.Urgent), "no urgent wake before the person has stopped sending for its quiet time");
            Console.WriteLine("PASS Outgoing messages (including non-new send echoes) silently sync opted-in background phones through normal-priority encrypted pushes, even when muted/snoozed; no alerts, duplicates, receipts, history or unsupported clients");
        }
        finally { Directory.Delete(folder, true); }
    }

    // One message the service can't give back: the others in the same change still push, and a read after it still
    // withdraws.
    private static async Task ResolveFailureAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-resolve").FullName;
        try
        {
            var world = new SampleWorld();
            var provider = new SampleProvider(world);
            using var events = new EventLog(provider);
            var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, id => id == "phone");
            using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var auth = RandomNumberGenerator.GetBytes(16);
            await registry.SetAsync(new("phone", "token-phone", "com.natvlabs.messagelink", WebPushEncryption.Point(phone), auth, DateTimeOffset.UtcNow, BackgroundSync: true));
            var transport = new KeptTransport();
            var lines = new List<string>();
            var dad = SampleWorld.Google("dad");
            var (first, second, third) = (Arrive(world, dad, "One"), Arrive(world, dad, "Two"), Arrive(world, dad, "Three"));
            var sender = new Unresolvable(provider) { Failing = first.Id };
            await using var notifier = new PushNotifier(events, provider, sender, registry, transport, _ => false, line => { lock (lines) lines.Add(line); },
                new Rows(NotificationIdentity.ProfileOf(LocalKey)!), () => LocalKey);
            await Until(() => events.SubscriberCount == 1, "the notifier's feed");
            PushMessage Opened(int index) =>
                JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(transport.Sent[index].Push, phone, WebPushEncryption.Point(phone), auth), ProtocolJson.Options)!;
            Task Handled(long seq, string what) => Until(() => notifier.Through >= seq && notifier.Settled, what);

            await Handled(events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, dad, [first.Id, second.Id, third.Id], IsNewMessage: true)), "three arrivals");
            Check(transport.Sent.Count == 2 && Opened(0).MessageId == second.Id && Opened(1).MessageId == third.Id,
                $"the two messages after one that failed still push, got {transport.Sent.Count}");
            Check(lines.Contains("push resolve failed type=InvalidOperationException"), "the failure logged");

            world.Change(dad, chat => chat.Unread = 0);
            await Handled(events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, dad, [first.Id], IsNewMessage: false)), "the read change");
            Check(transport.Sent.Count == 3 && !transport.Sent[2].Urgent && Opened(2) is { Kind: "read" } read && read.ChatId == dad,
                "a read in a change whose message failed still withdraws the notification");
            Console.WriteLine("PASS A message that can't be resolved costs only its own push: the others in its change push, and a read in a change after it still withdraws the notification");
        }
        finally { Directory.Delete(folder, true); }
    }

    private sealed class Unresolvable(IMessageSender inner) : IMessageSender
    {
        public string? Failing { get; set; }
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => inner.GetSendPermissionAsync(chatId, cancellationToken);
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default) =>
            messageId == Failing ? throw new InvalidOperationException("gone") : inner.ResolveMessageAsync(chatId, messageId, cancellationToken);
    }

    // A service announces a message again once it has more of it (Messenger's helper, after it builds a link's preview
    // card): the phone, which adds each push as a line, hears of it once. Judged once whatever the outcome: a muted
    // conversation's or one every phone had in front stays quiet when announced again after that changed. One whose
    // resolve failed is judged at its next announcement.
    private static async Task AnnouncedAgainAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-again").FullName;
        try
        {
            var world = new SampleWorld();
            var provider = new SampleProvider(world);
            using var events = new EventLog(provider);
            var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, id => id == "phone");
            using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var auth = RandomNumberGenerator.GetBytes(16);
            await registry.SetAsync(new("phone", "token-phone", "com.natvlabs.messagelink", WebPushEncryption.Point(phone), auth, DateTimeOffset.UtcNow));
            var transport = new KeptTransport();
            var front = false;
            var rows = new Rows(NotificationIdentity.ProfileOf(LocalKey)!);
            var sender = new Unresolvable(provider);
            await using var notifier = new PushNotifier(events, provider, sender, registry, transport, _ => front, _ => { }, rows, () => LocalKey);
            await Until(() => events.SubscriberCount == 1, "the notifier's feed");
            PushMessage Opened(int index) =>
                JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(transport.Sent[index].Push, phone, WebPushEncryption.Point(phone), auth), ProtocolJson.Options)!;
            async Task Announce(string chatId, ChatMessage message, string what)
            {
                var seq = events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, chatId, [message.Id], IsNewMessage: true));
                await Until(() => notifier.Through >= seq && notifier.Settled, what);
            }
            var danielle = SampleWorld.Messenger("danielle");

            var link = Arrive(world, danielle, "https://example.com/menu");
            await Announce(danielle, link, "the link's arrival");
            await Announce(danielle, link, "the link announced with its card");
            Check(transport.Sent.Count == 1 && Opened(0).MessageId == link.Id, $"a message announced again pushed again, got {transport.Sent.Count}");
            var next = Arrive(world, danielle, "See you there");
            await Announce(danielle, next, "the next message");
            Check(transport.Sent.Count == 2 && Opened(1).MessageId == next.Id, "the next message in the same conversation pushes");

            var becca = SampleWorld.Google("becca");
            rows.Muted(becca);
            var muted = Arrive(world, becca, "While muted");
            await Announce(becca, muted, "the muted arrival");
            rows.Clear();
            await Announce(becca, muted, "the muted arrival announced again after unmuting");
            front = true;
            var shown = Arrive(world, becca, "While the app is open");
            await Announce(becca, shown, "the arrival in front");
            front = false;
            await Announce(becca, shown, "the arrival in front announced again in the background");
            Check(transport.Sent.Count == 2, $"a message judged quiet once pushed when announced again, got {transport.Sent.Count}");

            var lost = Arrive(world, danielle, "Not there yet");
            sender.Failing = lost.Id;
            await Announce(danielle, lost, "the arrival that can't be resolved");
            Check(transport.Sent.Count == 2, "a message that can't be resolved pushed");
            sender.Failing = null;
            await Announce(danielle, lost, "the arrival resolved at its next announcement");
            Check(transport.Sent.Count == 3 && Opened(2).MessageId == lost.Id, "a message whose resolve failed did not push at its next announcement");
            Console.WriteLine("PASS A message announced again after it arrived (a preview card attached) pushes once; one judged quiet (muted, or every phone in front) stays quiet, and one whose resolve failed pushes at its next announcement");
        }
        finally { Directory.Delete(folder, true); }
    }

    // Hermes (protocol 31), its real backend over a fake Hermes: a reply notifies once, whole, like any message; its
    // filling in, a "system" line of ours and a repeat's prompt ("scheduled") never push, not even as a background
    // phone's sync, while a prompt typed at the PC syncs as any send does.
    private static async Task HermesAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-hermes").FullName;
        var fake = new HermesChecks.FakeHermes();
        var backend = new MessageLink.App.Services.Hermes.HermesBackend(new HermesChecks.Protector(), new MessageLink.App.Services.Hermes.HermesStore(Path.Combine(folder, "hermes"), new HermesChecks.Protector()),
            new HttpClient(fake) { Timeout = Timeout.InfiniteTimeSpan }, log: _ => { }) { AcceptWait = TimeSpan.FromSeconds(2), FillEvery = TimeSpan.Zero, HoldUpTo = 0 };
        try
        {
            await backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one")]);
            using var events = new EventLog(backend);
            var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, id => id == "phone");
            using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var key = WebPushEncryption.Point(phone);
            var auth = RandomNumberGenerator.GetBytes(16);
            await registry.SetAsync(new("phone", "token-phone", "com.natvlabs.messagelink", key, auth, DateTimeOffset.UtcNow, BackgroundSync: true));
            var transport = new KeptTransport();
            await using var notifier = new PushNotifier(events, backend, backend, registry, transport, _ => false, _ => { }, new Rows(NotificationIdentity.ProfileOf(LocalKey)!), () => LocalKey);
            await Until(() => events.SubscriberCount == 1, "the notifier's feed");
            events.Start();
            const string chat = "hermes:mltest";
            PushMessage[] Opened() { lock (transport.Sent) return [.. transport.Sent.Select(sent => JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(sent.Push, phone, key, auth), ProtocolJson.Options)!)]; }
            async Task Settled(int replies)
            {
                await Until(() => fake.Turns == replies && events.Head > 0 && notifier.Through >= events.Head && notifier.Settled
                    && (backend.GetMessagesAsync(chat).Result.Items is var items && items.Count(m => !m.IsOutgoing && m.Type is null) == replies), "the reply in and judged");
                // The whole reply's event comes last; wait for the notifier to be through it.
                var head = events.Head;
                await Until(() => notifier.Through >= head && notifier.Settled, "the notifier through the reply");
            }
            await backend.SendScheduledAsync(chat, "Morning brief");
            await Settled(1);
            // The reply can be in the conversation before its event is in the log, so the notifier can be through the
            // log without having seen it yet (no push at all, under a full run's load). Waited for by the push, then
            // through to the log's head again so a second push would be counted.
            await Until(() => { lock (transport.Sent) return transport.Sent.Count >= 1; }, "the reply's push");
            var pushedAt = events.Head;
            await Until(() => notifier.Through >= pushedAt && notifier.Settled, "the notifier through the reply's push");
            var pushes = Opened();
            Check(pushes.Length == 1 && pushes[0] is { Kind: "message", ChatId: chat, Text: "Hello there", Title: "Mltest" } && transport.Sent[0].Urgent,
                "a repeat's answer notifies once, whole, and its prompt syncs nothing: " + string.Join(",", pushes.Select(p => p.Kind)));
            // The backend's events reach the log a moment after its call answers: waited for by count (the line and the
            // thread's change), then judged.
            async Task Judged(long before, int count, string what)
            {
                await Until(() => events.Head >= before + count, what + " in the log");
                var head = events.Head;
                await Until(() => notifier.Through >= head && notifier.Settled, what + " judged");
            }
            await Judged(events.Head, 0, "the reply");
            var start = events.Head;
            await backend.NewConversationAsync(chat);
            await Judged(start, 2, "the new conversation's line");
            await Until(() => Opened().Length == 2, "the withdrawal");
            // Starting over marks the thread read here, so the phone's notification is withdrawn (a quiet "read"); the
            // line itself says nothing.
            Check(Opened().Select(p => p.Kind).SequenceEqual(["message", "read"]), "a \"New conversation\" line never pushes: " + string.Join(",", Opened().Select(p => p.Kind)));
            await backend.SendTextAsync(chat, "Typed at the PC");
            await Settled(2);
            pushes = Opened();
            Check(pushes.Length == 4 && pushes.Count(p => p.Kind == "sync") == 1 && pushes.Count(p => p.Kind == "message") == 2, "a typed prompt syncs as a send does, and its answer notifies: "
                + string.Join(",", pushes.Select(p => p.Kind)));
            // One read as it fills in, then left: the finished reply notifies once, and nothing withdraws it.
            fake.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await backend.SendTextAsync(chat, "Read as it fills in");
            ChatMessage? half = null;
            await Until(() => (half = backend.GetMessagesAsync(chat).Result.Items.Last()) is { IsOutgoing: false, Text: "Hello" }, "the reply half filled in");
            await backend.MarkReadAsync(chat, half!.Id);
            fake.HoldBeforeEnd.SetResult();
            fake.HoldBeforeEnd = null;
            await Settled(3);
            await Until(() => Opened().Count(p => p.Kind == "message") == 3, "the push of the reply read as it filled in");
            await Judged(events.Head, 0, "that reply");
            pushes = Opened();
            Check(pushes.Count(p => p.Kind == "message") == 3 && pushes[^1] is { Kind: "message", Text: "Hello there" }, "a reply read as it filled in notifies once when it ends: "
                + string.Join(",", pushes.Select(p => p.Kind)));
            var pushed = pushes.Length;
            // Hermes refusing the key is a line of ours in the thread: it never pushes.
            fake.Keys["mltest"] = "another-key";
            start = events.Head;
            try { await backend.SendTextAsync(chat, "Refused"); } catch (SendException) { }
            Check(backend.GetMessagesAsync(chat).Result.Items.Last() is { Type: "system" } refusal && refusal.Text!.Contains("rejected", StringComparison.Ordinal), "the refusal's line");
            // The refused message taken out, the line and the thread's change.
            await Judged(start, 3, "the refusal");
            Check(Opened().Length == pushed, "a refusal's line never pushes");
            Console.WriteLine("PASS Hermes's replies notify once, whole, like any message, one read as it filled in too; its filling in, its \"system\" lines and a repeat's prompt never push, and a prompt typed at the PC syncs as a send");
        }
        finally
        {
            await backend.CloseAsync();
            backend.Dispose();
            Directory.Delete(folder, true);
        }
    }

    // A Hermes reply keeps the time of its first words, and is told as new only once whole: one that took over ten
    // minutes pushes once when it ends, even read as it filled in, and a read withdraws it. One said before a tool and read
    // past while the tool ran stays quiet. Its prompt, as old, still syncs nothing when it changes.
    private static async Task HermesLateAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-hermes-late").FullName;
        var fake = new HermesChecks.FakeHermes { HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var clock = new SharedRig.StoreClock { Now = DateTimeOffset.UtcNow.AddMinutes(-12) };
        var backend = new MessageLink.App.Services.Hermes.HermesBackend(new HermesChecks.Protector(), new MessageLink.App.Services.Hermes.HermesStore(Path.Combine(folder, "hermes"), new HermesChecks.Protector()),
            new HttpClient(fake) { Timeout = Timeout.InfiniteTimeSpan }, clock, _ => { }) { AcceptWait = TimeSpan.FromSeconds(2), FillEvery = TimeSpan.Zero, HoldUpTo = 0 };
        try
        {
            await backend.ConfigureAsync("http://hermes.test:8642", [new("mltest", "key-one")]);
            using var events = new EventLog(backend);
            var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, id => id == "phone");
            using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var key = WebPushEncryption.Point(phone);
            var auth = RandomNumberGenerator.GetBytes(16);
            await registry.SetAsync(new("phone", "token-phone", "com.natvlabs.messagelink", key, auth, DateTimeOffset.UtcNow, BackgroundSync: true));
            var transport = new KeptTransport();
            await using var notifier = new PushNotifier(events, backend, backend, registry, transport, _ => false, _ => { }, new Rows(NotificationIdentity.ProfileOf(LocalKey)!), () => LocalKey);
            await Until(() => events.SubscriberCount == 1, "the notifier's feed");
            events.Start();
            const string chat = "hermes:mltest";
            PushMessage[] Opened() { lock (transport.Sent) return [.. transport.Sent.Select(sent => JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(sent.Push, phone, key, auth), ProtocolJson.Options)!)]; }
            string Kinds() => string.Join(",", Opened().Select(p => p.Kind));
            // Told again by the check, after all the backend told: once the notifier is through it, a second push would
            // have been counted.
            async Task ToldAgain(ChatMessage message, string what)
            {
                var seq = events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, chat, [message.Id], IsNewMessage: false));
                await Until(() => notifier.Through >= seq && notifier.Settled, what);
            }
            await backend.SendTextAsync(chat, "Take your time");
            ChatMessage? reply = null;
            await Until(() => (reply = backend.GetMessagesAsync(chat).Result.Items.Last()) is { IsOutgoing: false, Text: "Hello" }, "the reply's first words");
            await backend.MarkReadAsync(chat, reply!.Id);
            clock.Now = DateTimeOffset.UtcNow;
            fake.HoldBeforeEnd.SetResult();
            await Until(() => Opened().Length > 0, "the push of a reply whose first words are over ten minutes old");
            await ToldAgain(reply!, "the whole reply told again");
            Check(Opened() is [{ Kind: "message", Text: "Hello there" } push] && push.MessageId == reply!.Id && push.At == reply.Timestamp && push.At < DateTimeOffset.UtcNow.AddMinutes(-10),
                "a reply whose first words are over ten minutes old pushes once when it ends, with its own time: " + Kinds());
            await ToldAgain(backend.GetMessagesAsync(chat).Result.Items.Last(m => m.IsOutgoing), "the old prompt's change");
            Check(Opened().Length == 1, "an old prompt that changes syncs nothing: " + Kinds());
            await backend.MarkReadAsync(chat, reply!.Id);
            await Until(() => Opened().Length > 1, "the withdrawal");
            await ToldAgain(reply, "the read");
            Check(Opened() is [_, { Kind: "read" } read] && read.ChatId == chat && read.At == reply.Timestamp, "a read withdraws it, through its own time: " + Kinds());
            // The answer said before a tool and read past while it ran (HermesRunChecks): told as new when the tool ends,
            // and already read.
            fake.HoldBeforeEnd = new(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.Script = _ => [HermesChecks.FakeHermes.Delta("Saved it."), HermesChecks.FakeHermes.Tool("memory", "save"), "HOLD", HermesChecks.FakeHermes.ToolDone("memory"), HermesChecks.FakeHermes.Completed("Saved it.")];
            clock.Now = DateTimeOffset.UtcNow.AddMinutes(-11);
            await backend.SendTextAsync(chat, "Remember this");
            ChatMessage? passage = null;
            await Until(() => (passage = backend.GetMessagesAsync(chat).Result.Items.Last()) is { IsOutgoing: false, Text: "Saved it." }
                && backend.Threads.HoldAsync(book => Task.FromResult(book.Thread("mltest").Messages.Any(m => m.Run?.ClosedId is not null))).Result, "the passage closed by the tool");
            clock.Now = clock.Now.AddSeconds(1);
            await backend.NewConversationAsync(chat);
            using var feed = events.Subscribe();
            clock.Now = DateTimeOffset.UtcNow;
            fake.HoldBeforeEnd.SetResult();
            EventItem? told;
            using (var bounded = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
                do told = await feed.ReadAsync(bounded.Token); while (told?.Event is not { IsNewMessage: true });
            Check(told.Event.Ids!.Contains(passage!.Id), "the passage told as new when the tool ends");
            await Until(() => notifier.Through >= told.Seq && notifier.Settled, "the passage judged");
            Check(Opened().Length == 2, "a late reply already read pushes nothing: " + Kinds());
            Console.WriteLine("PASS A Hermes reply whose first words are over ten minutes old pushes once when it ends, one read as it filled in too, and a read withdraws it; one already read past stays quiet, and its prompt, as old, syncs nothing when it changes");
        }
        finally
        {
            await backend.CloseAsync();
            backend.Dispose();
            Directory.Delete(folder, true);
        }
    }

    // A run of the person's own sends: a normal sync each, then one urgent sync once they stop (Android holds normal
    // ones on a Samsung Galaxy), and no second urgent one within the spacing, nor for a phone in front.
    private static async Task BurstWakeAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-burst").FullName;
        try
        {
            var world = new SampleWorld();
            var provider = new SampleProvider(world);
            using var events = new EventLog(provider);
            var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, id => id == "phone");
            using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var key = WebPushEncryption.Point(phone);
            var auth = RandomNumberGenerator.GetBytes(16);
            await registry.SetAsync(new("phone", "token-phone", "com.natvlabs.messagelink", key, auth, DateTimeOffset.UtcNow, BackgroundSync: true));
            var transport = new KeptTransport();
            var front = false;
            var lines = new List<string>();
            await using var notifier = new PushNotifier(events, provider, provider, registry, transport, _ => front, line => { lock (lines) lines.Add(line); },
                new Rows(NotificationIdentity.ProfileOf(LocalKey)!), () => LocalKey) { BurstQuiet = TimeSpan.FromMilliseconds(300), BurstSpacing = TimeSpan.FromHours(1) };
            await Until(() => events.SubscriberCount == 1, "the burst notifier's feed");
            var chat = SampleWorld.Messenger("crew");
            async Task Send()
            {
                var message = world.Add(chat, (id, at) => new ChatMessage(id, chat, "self", "You", at, SampleWorld.SortKey(at), "Sent at the PC", "text", true,
                    false, false, null, null, [], [], new MessageDelivery("SUCCESS", null, null, null, new Dictionary<string, bool?>())))!;
                var seq = events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, chat, [message.Id], IsNewMessage: false));
                await Until(() => notifier.Through >= seq && notifier.Settled, "the burst's send");
            }
            int Urgent() { lock (transport.Sent) return transport.Sent.Count(sent => sent.Urgent); }
            await Send(); await Send(); await Send();
            Check(transport.Sent.Count == 3 && Urgent() == 0, "each send of a burst gets its normal sync, none urgent while it goes on");
            await Until(() => Urgent() == 1 && notifier.Settled, "the burst's one wake");
            var opened = JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(transport.Sent.Last(sent => sent.Urgent).Push, phone, key, auth), ProtocolJson.Options)!;
            Check(opened is { Kind: "sync", ChatId: var woke, Title: null, Text: null } && woke == chat, "the wake is a sync of the burst's conversation, with no words");
            Check(lines.Any(line => line.StartsWith("push sent kind=sync") && line.EndsWith(" urgent=yes")), "the wake is logged as urgent");
            await Send();
            // Fixed: the burst's wake timer gives no signal when it decides to send nothing.
            await Task.Delay(600);
            Check(Urgent() == 1 && transport.Sent.Count == 5, "a second burst within the spacing gets its normal sync and no second wake");
            notifier.BurstSpacing = TimeSpan.Zero;
            front = true;
            await Send();
            // Fixed: the burst's wake timer gives no signal when it decides to send nothing.
            await Task.Delay(600);
            Check(Urgent() == 1, "a phone in front gets no wake");
            front = false;
            await Send();
            await Until(() => Urgent() == 2 && notifier.Settled, "a wake once the spacing allows");
            Console.WriteLine("PASS A burst of the owner's own sends gets a normal sync each and one urgent sync once it stops, none again within the spacing or for a phone in front");
        }
        finally { Directory.Delete(folder, true); }
    }

    // The heartbeat (protocol 36): one as the pushes start and one each period, at normal priority, naming nothing,
    // collapsed as a heartbeat all the way through the switch to Firebase, and only to a phone that asked for it and is
    // paired now.
    private static async Task HeartbeatAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-heartbeat").FullName;
        try
        {
            var world = new SampleWorld();
            var provider = new SampleProvider(world);
            using var events = new EventLog(provider);
            var paired = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal) { ["phone"] = 0, ["older"] = 0, ["removed"] = 0 };
            var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, paired.ContainsKey);
            using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var key = WebPushEncryption.Point(phone);
            var auth = RandomNumberGenerator.GetBytes(16);
            await registry.SetAsync(new("phone", "token-phone", "com.natvlabs.messagelink", key, auth, DateTimeOffset.UtcNow, BackgroundSync: true, Heartbeat: true));
            await registry.SetAsync(new("older", "token-older", "com.natvlabs.messagelink", key, auth, DateTimeOffset.UtcNow, BackgroundSync: true));
            await registry.SetAsync(new("removed", "token-removed", "com.natvlabs.messagelink", key, auth, DateTimeOffset.UtcNow, BackgroundSync: true, Heartbeat: true));
            paired.TryRemove("removed", out _);
            var google = new StatusTransport(new PushResult(PushOutcome.Sent, 200));
            var lines = new List<string>();
            int Count() { lock (google.Sent) return google.Sent.Count; }
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await using (var notifier = new PushNotifier(events, provider, provider, registry, new PushSwitch(new PushSetup(Offer, google), null, _ => { }), _ => false,
                line => { lock (lines) lines.Add(line); }, new Rows(NotificationIdentity.ProfileOf(LocalKey)!), () => LocalKey, heartbeat: TimeSpan.FromMilliseconds(700)))
            {
                await Until(() => Count() >= 1, "the first heartbeat");
                Check(clock.Elapsed < TimeSpan.FromMilliseconds(600), $"the first heartbeat went as the pushes started, not a period later ({clock.ElapsedMilliseconds} ms)");
                await Until(() => Count() >= 2 && notifier.Settled, "the second heartbeat");
            }
            lock (google.Sent)
            {
                Check(google.Sent.All(sent => sent is { Token: "token-phone", Urgent: false, Collapse: PushCollapse.Heartbeat }),
                    "only the phone that asked, paired now, at normal priority, collapsed as a heartbeat");
                var opened = JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(google.Sent[0].Push, phone, key, auth), ProtocolJson.Options)!;
                Check(opened is { Kind: "heartbeat", ChatId: "", MessageId: null, Title: null, Sender: null, Text: null }, "a heartbeat names nothing");
            }
            Check(lines.Any(line => line.StartsWith("push sent kind=heartbeat outcome=sent", StringComparison.Ordinal)), "each heartbeat is logged");
            Console.WriteLine("PASS The heartbeat goes as the pushes start and each period after, at normal priority, naming nothing, collapsed as a heartbeat through the switch, only to a paired phone that asked for it");
        }
        finally { Directory.Delete(folder, true); }
    }

    // Four devices, one arrival: the one with a good key gets its push whatever becomes of the others (a key nothing
    // can be sealed to, a token Firebase says is gone, a device removed while its registration was on its way). While
    // someone is at a PC that shows a new message itself (client.state's active), the phone's push says quiet: judged
    // as it is queued, by another device's state only, and not by a PC that cannot tell (an older one) or has gone.
    private static async Task QuietAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-quiet").FullName;
        try
        {
            var world = new SampleWorld();
            var provider = new SampleProvider(world);
            using var events = new EventLog(provider);
            var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, id => id == "phone");
            using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var auth = RandomNumberGenerator.GetBytes(16);
            await registry.SetAsync(new PushRegistry.Registration("phone", "token-phone", "com.natvlabs.messagelink", WebPushEncryption.Point(phone), auth, DateTimeOffset.UtcNow));
            var presence = new DevicePresence();
            var pc = new object();
            presence.Opened(pc, "pc");
            var sink = presence.For("pc", null);
            var transport = new KeptTransport();
            var lines = new List<string>();
            await using var notifier = new PushNotifier(events, provider, provider, registry, transport, presence.InFront, line => { lock (lines) lines.Add(line); },
                quietFor: presence.AtAnotherDevice);
            await Until(() => events.SubscriberCount == 1, "the notifier's feed");
            var dad = SampleWorld.Google("dad");
            async Task<PushMessage> PushedAsync(string text)
            {
                var before = transport.Sent.Count;
                var seq = events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, dad, [Arrive(world, dad, text).Id], IsNewMessage: true));
                await Until(() => notifier.Through >= seq && notifier.Settled, "a push for " + text);
                Check(transport.Sent.Count == before + 1, "one push for " + text);
                return JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(transport.Sent[^1].Push, phone, WebPushEncryption.Point(phone), auth), ProtocolJson.Options)!;
            }
            ClientStateParams State(bool? active) => new(true, false, [], true, active);

            // An older PC states nothing about it: the phone keeps its sound.
            sink.Apply(pc, State(null));
            Check((await PushedAsync("one")).Quiet is null, "quiet from a PC that cannot tell");
            sink.Apply(pc, State(true));
            Check(presence.AtAnotherDevice("phone") && !presence.AtAnotherDevice("pc"), "a device is not quiet for itself");
            var quiet = await PushedAsync("two");
            Check(quiet.Quiet == true && quiet.Text == "two" && transport.Sent[^1].Urgent, "quiet, and still shown");
            Check(lines.Any(line => line.EndsWith(" quiet=yes", StringComparison.Ordinal)), "the quiet push logged");
            sink.Apply(pc, State(false));
            Check((await PushedAsync("three")).Quiet is null, "quiet once the person left the PC");
            sink.Apply(pc, State(true));
            sink.Disconnected(pc);
            Check((await PushedAsync("four")).Quiet is null, "quiet after the PC went");
            Console.WriteLine("PASS A phone's push says quiet while someone is at a PC that shows the message itself (client.state's active), and not for an older PC, one the owner left or one gone");
        }
        finally { Directory.Delete(folder, true); }
    }

    private static async Task DevicesAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-devices").FullName;
        try
        {
            var world = new SampleWorld();
            var provider = new SampleProvider(world);
            using var events = new EventLog(provider);
            var paired = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal) { ["phone"] = 0, ["tablet"] = 0, ["watch"] = 0, ["old"] = 0 };
            var lines = new List<string>();
            void Log(string line) { lock (lines) lines.Add(line); }
            var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), Log, paired.ContainsKey);
            using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            using var other = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var auth = RandomNumberGenerator.GetBytes(16);
            PushRegistry.Registration Row(string id, byte[] key) => new(id, "token-" + id, "com.natvlabs.messagelink", key, auth, DateTimeOffset.UtcNow);
            // The tablet's key was kept before registrations were held to the curve; the old device was removed after
            // its registration was let in.
            foreach (var row in (PushRegistry.Registration[])[Row("phone", WebPushEncryption.Point(phone)), Row("tablet", OffCurve(other)), Row("watch", WebPushEncryption.Point(other)),
                Row("old", WebPushEncryption.Point(other))]) Check(await registry.SetAsync(row), "registered");
            paired.TryRemove("old", out _);
            var transport = new KeptTransport { OutcomeOf = token => token == "token-watch" ? PushOutcome.Gone : PushOutcome.Sent };
            await using (var notifier = new PushNotifier(events, provider, provider, registry, transport, _ => false, Log))
            {
                await Until(() => events.SubscriberCount == 1, "the notifier's feed");
                var dad = SampleWorld.Google("dad");
                var seq = events.Append(new RealtimeEvent(RealtimeKind.MessageChanged, dad, [Arrive(world, dad, "Call me").Id], IsNewMessage: true));
                await Until(() => notifier.Through >= seq && notifier.Settled, "the pushes to four devices");
                Check(transport.Sent.Select(sent => sent.Token).Order(StringComparer.Ordinal).SequenceEqual(["token-phone", "token-watch"]), "only the phone and the watch reach Firebase");
                var opened = JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(transport.Sent.Single(sent => sent.Token == "token-phone").Push, phone, WebPushEncryption.Point(phone), auth),
                    ProtocolJson.Options)!;
                Check(opened is { Kind: "message", Text: "Call me" }, "the phone's push opens");
                Check(registry.All().Select(r => r.DeviceId).Order(StringComparer.Ordinal).SequenceEqual(["phone", "tablet"]), "the gone and the unpaired forgotten");
                lock (lines)
                    Check(lines.Any(line => line.StartsWith("push send failed kind=message type=", StringComparison.Ordinal)) &&
                        lines.Contains("push registration removed why=device_unpaired") && lines.Contains("push registration removed why=token_gone"), "each outcome logged");
                // The log ending (the server stopping) ends the reading, rather than leaving it to spin on an ended
                // feed.
                events.Dispose();
                await Within(notifier.Reading, "the reading ending with the log");
            }
            // At the next start the row nothing can be sealed to is let go too.
            var again = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, paired.ContainsKey);
            Check(again.All() is [{ DeviceId: "phone" }], "a key off the curve let go at load");
            Console.WriteLine("PASS One device's key off the curve, gone token or removal costs only that device: the phone still gets its push, and the gone, unpaired and unusable rows are let go; the notifier stops when the log ends");
        }
        finally { Directory.Delete(folder, true); }
    }

    // A push always fits the one size or is not sent, and never throws for its length: emoji are written as escaped
    // halves, twelve bytes each.
    private static void Sealing()
    {
        using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var key = WebPushEncryption.Point(phone);
        var auth = RandomNumberGenerator.GetBytes(16);
        static string Emoji(int count) => string.Concat(Enumerable.Repeat("😀", count));
        PushMessage Open(byte[] sealedPush) =>
            JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(sealedPush, phone, key, auth), ProtocolJson.Options)!;
        var at = DateTimeOffset.UtcNow;

        // Emoji in everything: the text is shortened down to a hundred characters, then the names.
        var heavy = PushNotifier.Seal(new PushMessage(1, "message", "google-direct:dad", "m1", Emoji(50), false, Emoji(50), Emoji(300), at, Whole: true), key, auth);
        Check(heavy is { Length: 16 + 4 + 1 + 65 + PushNotifier.PaddedSize + 16 }, "an emoji-heavy push sealed at the one size");
        var cut = Open(heavy!);
        Check(cut.Text is { Length: <= 101 } text && text.EndsWith('…') && cut.Title is { Length: <= 51 } title && title.EndsWith('…') && cut.Sender is { Length: <= 51 },
            "its text and names cut");
        // Words cut to fit are no longer the whole message.
        Check(!cut.Whole, "its text cut, not whole");
        // Short words with long names: only the names are shortened.
        var words = Emoji(50);
        var named = Open(PushNotifier.Seal(new PushMessage(1, "message", "google-direct:dad", "m2", Emoji(50), false, Emoji(50), words, at, Whole: true), key, auth)!);
        Check(named.Text == words && named.Title is { } shortened && shortened.EndsWith('…') && shortened.Length < 100, "only the names cut");
        Check(named.Whole, "its words whole still");
        // Ids too long for any push: nothing to send, and nothing thrown.
        Check(PushNotifier.Seal(new PushMessage(1, "message", new string('x', 2000), "m3", "Dad", false, "Dad", "Hi", at), key, auth) is null, "ids too long for one push");
        Check(PushNotifier.Seal(new PushMessage(1, "message", "google-direct:dad", "m4", Emoji(50), false, Emoji(50), "", at), key, auth) is not null, "empty words");
        Console.WriteLine("PASS A push is cut to the one size (the text first, then the names, then the text dropped), or not sent when its ids alone are too long, and never throws for its length");
    }

    // A conversation muted at the service as Messenger reports one: ServiceMute, never IsMuted.
    private sealed class ServiceMutes(IChatReader inner) : IChatReader
    {
        public readonly ConcurrentDictionary<string, ChatSummary> Arrivals = new(StringComparer.Ordinal);
        public readonly ConcurrentDictionary<string, ServiceMute> Mutes = new(StringComparer.Ordinal);
        public readonly ConcurrentDictionary<string, DateTimeOffset> Reads = new(StringComparer.Ordinal);
        private int asked;
        public int Asked => Volatile.Read(ref asked);
        public async Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref asked);
            if (Arrivals.TryGetValue(chatId, out var arrival)) return arrival;
            var chat = await inner.GetChatAsync(chatId, cancellationToken);
            if (Reads.TryGetValue(chatId, out var read)) chat = chat with { ReadUpTo = read };
            return Mutes.TryGetValue(chatId, out var mute) ? chat with { ServiceMute = mute } : chat;
        }
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => inner.GetChatsAsync(olderThan, cancellationToken);
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) =>
            inner.GetMessagesAsync(chatId, olderThan, cancellationToken);
    }

    // The shared rows as the notifier reads them, written as the PC and the phone write them (LocalChatPreferenceStore,
    // the snooze rows, MergedConversations).
    internal sealed class Rows(string profile) : ISharedState
    {
        private readonly ConcurrentDictionary<string, string> rows = new(StringComparer.Ordinal);
        public volatile bool Failing;
        public void Muted(string chatId) => rows[SharedCategories.ChatPreferenceKey(profile, chatId, "Muted")] = """{"Version":1,"Value":true}""";
        public void SetAside(string chatId, ServiceMute mute) => rows[SharedCategories.ChatPreferenceKey(profile, chatId, "Muted")] = $$"""{"Version":1,"Value":false,"Until":{{mute.Key}}}""";
        public void ArchivedHere(string chatId, DateTimeOffset at) =>
            rows[SharedCategories.ChatPreferenceKey(profile, chatId, "Archived")] = $$"""{"Version":1,"Value":true,"At":{{at.ToUnixTimeMilliseconds()}}}""";
        public void Snoozed(string chatId, DateTimeOffset until) =>
            rows[SharedCategories.Snooze.KeyOf(profile, chatId)] = Encoding.UTF8.GetString(SharedRows.Snoozes.Encode(new ChatSnooze(profile, chatId, until)));
        public void Links(VoiceLinkIndex index) => rows[SharedCategories.VoiceLinks.KeyOf(profile)] = JsonSerializer.Serialize(index);
        public void Merged(params MergedConversation[] merges) =>
            rows[SharedCategories.Merges.KeyOf(profile)] = JsonSerializer.Serialize(merges);
        // The whole row, as each device writes it, and the change the server's log carries for it: by its size alone, as a
        // large row comes.
        public SharedChange ReadHere(params (string Chat, DateTimeOffset At)[] marks)
        {
            var key = SharedCategories.ReadHere.KeyOf(profile);
            rows[key] = JsonSerializer.Serialize(marks.ToDictionary(mark => mark.Chat, mark => mark.At));
            return new SharedChange("epoch", 1, [new SharedRow(key, 1, Size: rows[key].Length)]);
        }
        public void Clear() => rows.Clear();
        public Task<StateSyncResult> SyncAsync(StateSyncParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<StatePutResult> PutAsync(StatePutParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<StateGetResult> GetAsync(StateGetParams request, int protocol = ProtocolVersion.Current, CancellationToken cancellationToken = default) =>
            Failing ? throw new IOException() : Task.FromResult(new StateGetResult([.. request.Keys.Where(rows.ContainsKey).Select(k => new SharedRow(k, 1, JsonDocument.Parse(rows[k]).RootElement.Clone()))]));
    }

    private static ChatMessage Arrive(SampleWorld world, string chatId, string? text, string? callKind = null, params MessageAttachment[] files)
    {
        var chat = world.Find(chatId)!;
        var sender = chat.People.First(p => p.IsSelf != true);
        return world.Add(chatId, (id, at) => new ChatMessage(id, chatId, sender.Id, sender.DisplayName, at, SampleWorld.SortKey(at), text, callKind is null ? "text" : "call", false, false, false, null, null,
            files, [], new MessageDelivery(null, null, null, null, new Dictionary<string, bool?>()), chat.Transport, CallKind: callKind))!;
    }

    private static void FirebaseSetup()
    {
        var sync = FirebaseTransport.MessageBody("test-token", "sealed", urgent: false, PushCollapse.Sync)["message"]!;
        var wake = FirebaseTransport.MessageBody("test-token", "sealed", urgent: true, PushCollapse.Sync)["message"]!;
        Check((string?)wake["android"]!["priority"] == "HIGH" && (string?)wake["android"]!["collapse_key"] == "messages-sync",
            "a burst's one wake is high-priority and still replaces pending hints");
        var read = FirebaseTransport.MessageBody("test-token", "sealed", urgent: false)["message"]!;
        var incoming = FirebaseTransport.MessageBody("test-token", "sealed", urgent: true)["message"]!;
        Check((string?)sync["android"]!["priority"] == "NORMAL" && (string?)sync["android"]!["collapse_key"] == "messages-sync" &&
            (string?)sync["data"]!["p"] == "sealed" && sync["notification"] is null, "sync is normal-priority, data-only and replaces redundant pending hints");
        Check(read["android"]!["collapse_key"] is null && incoming["android"]!["collapse_key"] is null &&
            (string?)incoming["android"]!["priority"] == "HIGH", "incoming alerts and read withdrawals never collapse together");
        var heartbeat = FirebaseTransport.MessageBody("test-token", "sealed", urgent: false, PushCollapse.Heartbeat)["message"]!["android"]!;
        Check((string?)heartbeat["priority"] == "NORMAL" && (string?)heartbeat["collapse_key"] == "messages-heartbeat" && (string?)heartbeat["ttl"] == "10800s" &&
            (string?)sync["android"]!["ttl"] == "86400s", "a heartbeat is normal-priority, replaces only a held heartbeat, and outlives no deadline");
        var folder = Directory.CreateTempSubdirectory("messages-push-firebase").FullName;
        try
        {
            var lines = new List<string>();
            Check(FirebaseTransport.TryLoad(folder, lines.Add) is null && lines.Contains("push off reason=no_project"), "no files, no pushes");
            // Made-up values in the shapes Firebase writes them.
            File.WriteAllText(Path.Combine(folder, FirebaseTransport.AppSettingsFile), """
                {"project_info":{"project_number":"123456","project_id":"test-project","storage_bucket":"test-project.appspot.com"},
                 "client":[{"client_info":{"mobilesdk_app_id":"1:123456:android:abc","android_client_info":{"package_name":"com.natvlabs.messagelink"}},
                            "api_key":[{"current_key":"test-key"}]},
                           {"client_info":{"mobilesdk_app_id":"1:123456:android:def","android_client_info":{"package_name":"com.natvlabs.messagelink.dev"}},
                            "api_key":[{"current_key":"test-key"}]}],
                 "configuration_version":"1"}
                """);
            using var rsa = RSA.Create(2048);
            File.WriteAllText(Path.Combine(folder, FirebaseTransport.ServiceAccountFile), new JsonObject
            {
                ["type"] = "service_account", ["project_id"] = "test-project", ["client_email"] = "messages@test-project.iam.gserviceaccount.com",
                ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(), ["token_uri"] = "https://oauth2.googleapis.com/token",
            }.ToJsonString());
            var setup = FirebaseTransport.TryLoad(folder, lines.Add);
            Check(setup is { Offer: { Available: true, ProjectId: "test-project", SenderId: "123456", ApiKey: "test-key", Apps.Count: 2 } }, "the offer from google-services.json");
            Check(setup!.Offer.Apps!.Single(app => app.Package == "com.natvlabs.messagelink.dev").AppId == "1:123456:android:def");
            // The token request's JWT: RS256 over the service account, Firebase Messaging's scope, an hour long,
            // verifiable with the account's public key.
            var parts = ((FirebaseTransport)setup.Transport).Assertion(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000)).Split('.');
            static byte[] Unurl(string text) => Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/') + new string('=', (4 - text.Length % 4) % 4));
            var claims = JsonNode.Parse(Unurl(parts[1]))!;
            Check((string?)JsonNode.Parse(Unurl(parts[0]))!["alg"] == "RS256" && (string?)claims["iss"] == "messages@test-project.iam.gserviceaccount.com" &&
                (string?)claims["scope"] == "https://www.googleapis.com/auth/firebase.messaging" && (long?)claims["exp"] - (long?)claims["iat"] == 3600, "the JWT's claims");
            Check(rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Unurl(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1), "signed by the account's key");
            // Another project's key is refused.
            File.WriteAllText(Path.Combine(folder, FirebaseTransport.ServiceAccountFile), new JsonObject
            {
                ["project_id"] = "other-project", ["client_email"] = "x@other.iam.gserviceaccount.com", ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(),
            }.ToJsonString());
            Check(FirebaseTransport.TryLoad(folder, lines.Add) is null && lines.Contains("push off reason=projects_differ"), "another project's key");
            Check(lines.All(line => !line.Contains("PRIVATE KEY", StringComparison.Ordinal) && !line.Contains("test-key", StringComparison.Ordinal)), "nothing secret logged");
            Console.WriteLine("PASS The server's Firebase setup is read from google-services.json and the service account (another project's refused), and its token request is a JWT the account signed");
        }
        finally { Directory.Delete(folder, true); }
    }

    // ---- Firebase made simple ----

    // A dropped file is told by what is in it, whatever its name: google-services.json, a service account's key, or
    // neither; with the project each names.
    private static void FileKinds()
    {
        using var rsa = RSA.Create(2048);
        Check(FirebaseTransport.Classify(ServerPageChecks.FirebaseSettings()) == (FirebaseFileKind.AppSettings, "test-project"), "google-services.json");
        Check(FirebaseTransport.Classify(ServerPageChecks.FirebaseKey(rsa)) == (FirebaseFileKind.ServiceAccount, "test-project"), "the key");
        // A key without its type still has its private key; a project id that is no id of Google's is not put into a
        // link.
        Check(FirebaseTransport.Classify("{\"private_key\":\"x\",\"project_id\":\"Bad Project/..\"}") == (FirebaseFileKind.ServiceAccount, null), "an odd project id");
        foreach (var odd in new[] { "", "not json", "[]", "{}", "{\"project_info\":{}}", "{\"type\":\"authorized_user\"}", "{\"client\":[]}" })
            Check(FirebaseTransport.Classify(odd).Kind == FirebaseFileKind.Unknown, "taken for a Firebase file: " + odd);
        Console.WriteLine("PASS A dropped file is told by its contents: google-services.json or a service account's private key, with the project it names (only when it is one of Google's ids), or neither");
    }

    // Google's validate_only send when the files go in: each answer mapped to what the page says, and logged by outcome
    // and status only.
    private static async Task KeyCheckAsync()
    {
        using var rsa = RSA.Create(2048);
        var lines = new List<string>();
        async Task<PushKeyCheck> CheckWith(Action<ServerPageChecks.GoogleStandIn> answer)
        {
            var google = new ServerPageChecks.GoogleStandIn();
            answer(google);
            var (setup, _, _) = FirebaseTransport.Read(ServerPageChecks.FirebaseSettings(), ServerPageChecks.FirebaseKey(rsa), lines.Add, new HttpClient(google));
            using var transport = (FirebaseTransport)setup!.Transport;
            var check = await transport.CheckAsync();
            if (google.Sends.Count > 0)
            {
                var sent = JsonNode.Parse(google.Sends.Single())!;
                Check((bool?)sent["validate_only"] == true && (string?)sent["message"]!["topic"] == FirebaseTransport.CheckTopic && sent["message"]!["token"] is null, "not a validate_only send to the topic");
            }
            return check;
        }
        const string Disabled = "{\"error\":{\"code\":403,\"message\":\"Firebase Cloud Messaging API has not been used in project 123456 before or it is disabled.\",\"status\":\"PERMISSION_DENIED\"}}";
        const string DisabledInfo = "{\"error\":{\"code\":403,\"status\":\"PERMISSION_DENIED\",\"details\":[{\"reason\":\"SERVICE_DISABLED\"}]}}";
        const string Denied = "{\"error\":{\"code\":403,\"message\":\"Permission 'cloudmessaging.messages.create' denied on resource.\",\"status\":\"PERMISSION_DENIED\",\"details\":[{\"reason\":\"IAM_PERMISSION_DENIED\"}]}}";
        Check(await CheckWith(_ => { }) == PushKeyCheck.Accepted, "a send Google takes");
        Check(await CheckWith(g => { g.SendAnswer = System.Net.HttpStatusCode.Forbidden; g.SendBody = Disabled; }) == PushKeyCheck.ApiDisabled, "the API turned off, in Google's words");
        Check(await CheckWith(g => { g.SendAnswer = System.Net.HttpStatusCode.Forbidden; g.SendBody = DisabledInfo; }) == PushKeyCheck.ApiDisabled, "the API turned off, by its reason");
        Check(await CheckWith(g => { g.SendAnswer = System.Net.HttpStatusCode.Forbidden; g.SendBody = Denied; }) == PushKeyCheck.NotAllowed, "an account that may not send");
        Check(await CheckWith(g => g.SendAnswer = System.Net.HttpStatusCode.Unauthorized) == PushKeyCheck.Refused, "a token Google then refuses");
        Check(await CheckWith(g => g.TokenAnswer = System.Net.HttpStatusCode.BadRequest) == PushKeyCheck.Refused, "a key Google gives no token for");
        Check(await CheckWith(g => g.SendAnswer = System.Net.HttpStatusCode.ServiceUnavailable) == PushKeyCheck.Unreachable, "Google unwell is no answer about the key");
        Check(await CheckWith(g => g.Unreachable = true) == PushKeyCheck.Unreachable, "no network");
        Check(lines.SequenceEqual(["push check outcome=accepted status=200", "push check outcome=api_disabled status=403", "push check outcome=api_disabled status=403",
            "push check outcome=not_allowed status=403", "push check outcome=key_refused status=401", "push check outcome=key_refused status=400", "push check outcome=unreachable status=503",
            "push check outcome=unreachable status=0"]), string.Join(" | ", lines));
        // The switch keeps nothing for the two answers that would leave every push refused.
        var folder = Directory.CreateTempSubdirectory("messages-push-check-key").FullName;
        try
        {
            var google = new ServerPageChecks.GoogleStandIn { SendAnswer = System.Net.HttpStatusCode.Forbidden, SendBody = Disabled };
            var switched = new PushSwitch(null, folder, lines.Add, google);
            var installed = 0;
            switched.Installed += () => installed++;
            Check(await switched.InstallAsync(ServerPageChecks.FirebaseSettings(), ServerPageChecks.FirebaseKey(rsa)) == PushInstall.ApiDisabled && switched.Current is null
                && Directory.GetFiles(folder).Length == 0 && installed == 0, "kept with the API turned off");
            google.SendBody = Denied;
            Check(await switched.InstallAsync(ServerPageChecks.FirebaseSettings(), ServerPageChecks.FirebaseKey(rsa)) == PushInstall.NotAllowed && switched.Current is null && installed == 0, "kept with a key that may not send");
            google.SendAnswer = System.Net.HttpStatusCode.OK;
            Check(await switched.InstallAsync(ServerPageChecks.FirebaseSettings(), ServerPageChecks.FirebaseKey(rsa)) == PushInstall.On && switched.Current is not null && installed == 1, "not on once Google takes it");
        }
        finally { Directory.Delete(folder, true); }
        Check(lines.All(line => !line.Contains("test-project", StringComparison.Ordinal) && !line.Contains("123456", StringComparison.Ordinal)), "a project reached the log");
        Console.WriteLine("PASS The key is tried with a validate_only send to a topic: Google taking it, the API turned off (by its words or its reason), an account that may not send, a refused key, and no answer are told apart, and the switch keeps nothing for the API or the account");
    }

    // Which failures leave no doubt that Google never took a push: nothing reached it (no connection, no access token),
    // or it answered that it would not take it now. After any other the phone may have the push.
    private static async Task NotTakenAsync()
    {
        using var rsa = RSA.Create(2048);
        async Task<PushResult> SendWith(Action<ServerPageChecks.GoogleStandIn> answer)
        {
            var google = new ServerPageChecks.GoogleStandIn();
            answer(google);
            var (setup, _, _) = FirebaseTransport.Read(ServerPageChecks.FirebaseSettings(), ServerPageChecks.FirebaseKey(rsa), _ => { }, new HttpClient(google) { Timeout = TimeSpan.FromMilliseconds(300) });
            using var transport = (FirebaseTransport)setup!.Transport;
            return await transport.SendWithStatusAsync("token", "sealed", true, PushCollapse.None);
        }
        foreach (var status in new[] { System.Net.HttpStatusCode.Unauthorized, System.Net.HttpStatusCode.TooManyRequests, System.Net.HttpStatusCode.InternalServerError, System.Net.HttpStatusCode.ServiceUnavailable })
            Check(await SendWith(g => g.SendAnswer = status) is { Outcome: PushOutcome.Failed, NotTaken: true } said && said.Status == (int)status, $"{status} is Google not taking it");
        Check((await SendWith(g => g.SendAnswer = System.Net.HttpStatusCode.TooManyRequests)).RetryAfter == TimeSpan.FromMinutes(1), "too many, with no time given, waits a minute");
        Check(await SendWith(g => { g.SendAnswer = System.Net.HttpStatusCode.ServiceUnavailable; g.RetryAfter = TimeSpan.FromSeconds(45); }) is { RetryAfter: { TotalSeconds: 45 } }, "the wait Google asks for");
        Check(await SendWith(g => g.TokenAnswer = System.Net.HttpStatusCode.ServiceUnavailable) is { NotTaken: true, Status: 503 }, "no access token just now, so nothing was sent");
        foreach (var error in new[] { HttpRequestError.NameResolutionError, HttpRequestError.ConnectionError, HttpRequestError.SecureConnectionError, HttpRequestError.ProxyTunnelError })
            Check(await SendWith(g => g.SendFailure = new HttpRequestException(error)) is { Outcome: PushOutcome.Failed, NotTaken: true, Status: 0 }, $"{error} never reached Google");
        foreach (var status in new[] { System.Net.HttpStatusCode.BadRequest, System.Net.HttpStatusCode.Forbidden, System.Net.HttpStatusCode.BadGateway, System.Net.HttpStatusCode.GatewayTimeout })
            Check(await SendWith(g => g.SendAnswer = status) is { Outcome: PushOutcome.Failed, NotTaken: false }, $"{status} tried again");
        Check(await SendWith(g => g.TokenAnswer = System.Net.HttpStatusCode.BadRequest) is { Outcome: PushOutcome.Failed, NotTaken: false }, "a key Google refuses tried again");
        foreach (var error in new[] { HttpRequestError.Unknown, HttpRequestError.ResponseEnded, HttpRequestError.InvalidResponse })
            Check(await SendWith(g => g.SendFailure = new HttpRequestException(error)) is { Outcome: PushOutcome.Failed, NotTaken: false }, $"{error} after the push may have been written");
        Check(await SendWith(g => g.SlowSend = true) is { Outcome: PushOutcome.Failed, NotTaken: false }, "a push that timed out may have been taken");
        Check(await SendWith(g => g.SendAnswer = System.Net.HttpStatusCode.NotFound) is { Outcome: PushOutcome.Gone, NotTaken: false }, "a token that is gone tried again");
        // Over a real connection, as .NET itself names it: broken off once the push was read, or before it could be
        // written (the encryption never agreed).
        using (var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0))
        {
            listener.Start();
            var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
            foreach (var scheme in new[] { "http", "https" })
            {
                var taking = Task.Run(async () =>
                {
                    using var connection = await listener.AcceptTcpClientAsync();
                    Check(await connection.GetStream().ReadAsync(new byte[4096]) > 0, "nothing came before the connection broke");
                    connection.LingerState = new(true, 0);
                });
                Check(await SendWith(g => g.SendTo = $"{scheme}://127.0.0.1:{port}/") is { Outcome: PushOutcome.Failed } broken && broken.NotTaken == (scheme == "https"), $"a connection lost over {scheme}");
                await taking;
            }
        }
        Console.WriteLine("PASS A push is known not to have been taken when nothing reached Google or it answered 401, 429, 500 or 503, with the wait it asks for, and never after a timeout, a gateway's answer or a connection lost midway");
    }

    // A phone whose package the project lacks says so with an empty token (the phone already does): kept beside the
    // device across a restart, never a push target, never in place of a working registration, cleared once it signs up
    // or the files are replaced; anything else with an empty token is refused.
    private static async Task MissingAppAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-missing").FullName;
        try
        {
            var paired = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal) { ["phone"] = 0, ["tablet"] = 0 };
            var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, paired.ContainsKey);
            using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var (point, auth) = (Convert.ToBase64String(WebPushEncryption.Point(key)), Convert.ToBase64String(new byte[16]));
            var transport = new KeptTransport();
            var setup = new PushSetup(Offer, transport);
            var health = new PushHealth(TimeProvider.System, _ => { });
            var devices = new List<PairedDevice> { new("phone", "Pixel", DateTimeOffset.UtcNow, null), new("tablet", "Tablet", DateTimeOffset.UtcNow, null) };
            DevicePush Of(string id) => new(() => setup, registry, id, health, () => devices);
            // The project has com.natvlabs.messagelink only: the development copy reports its own package missing.
            await Of("tablet").RegisterAsync(new("", "com.natvlabs.messagelink.dev", point, auth, true));
            Check(registry.Missing() is [{ DeviceId: "tablet", Package: "com.natvlabs.messagelink.dev" }] && registry.All().Count == 0, "the report was not kept, or kept as an address");
            Check(await Throws<ProtocolException>(() => Of("tablet").RegisterAsync(new("", "com.natvlabs.messagelink", point, auth))), "a report of a package the project has");
            Check(await Throws<ProtocolException>(() => Of("tablet").RegisterAsync(new("", "com.example.other", point, auth))), "a report of a package that isn't Messages'");
            Check(await Throws<ProtocolException>(() => Of("gone").RegisterAsync(new("", "com.natvlabs.messagelink.dev", point, auth))) && registry.Missing().Count == 1, "a report from a device not paired");
            // Beside a working registration, never in its place.
            await Of("phone").RegisterAsync(new("token-phone", "com.natvlabs.messagelink", point, auth, true));
            await Of("phone").RegisterAsync(new("", "com.natvlabs.messagelink.dev", point, auth, true));
            Check(registry.Get("phone") is { Token: "token-phone" } && registry.All().Count == 1 && registry.Missing().Count == 2, "a report replaced a working registration");
            // Never a target: a test to the tablet finds no address and sends nothing.
            var test = await health.SendTestAsync("tablet", "Tablet", registry, transport);
            Check(test.State == PushTestState.NotSignedUp && transport.Sent.Count == 0, "a report was sent to");
            // Across a restart.
            var again = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, paired.ContainsKey);
            Check(again.Missing().Count == 2 && again.All() is [{ DeviceId: "phone", Token: "token-phone" }], "not kept across a restart");
            Check((await Of("tablet").StatusAsync()).Phones is [{ Name: "Pixel", State: PushPhoneStates.On }, { Name: "Tablet", State: PushPhoneStates.MissingApp, Package: "com.natvlabs.messagelink.dev" }],
                "the status does not name the phone and its package");
            // Signing up ends the report; the files replaced end them all; a device removed takes its own.
            setup = new PushSetup(Offer with { Apps = [.. Offer.Apps!, new PushApp("com.natvlabs.messagelink.dev", "1:123456:android:dev")] }, transport);
            await Of("tablet").RegisterAsync(new("token-tablet", "com.natvlabs.messagelink.dev", point, auth, true));
            Check(registry.Missing() is [{ DeviceId: "phone" }] && registry.Get("tablet") is { Token: "token-tablet" }, "signing up kept the report");
            await registry.RemoveAsync("phone", "device_removed");
            Check(registry.Missing().Count == 0, "a removed device's report stayed");
            await registry.SetMissingAsync("tablet", "com.natvlabs.messagelink", DateTimeOffset.UtcNow);
            await registry.ClearMissingAsync();
            Check(registry.Missing().Count == 0 && (await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, paired.ContainsKey)).Missing().Count == 0, "replacing the files kept the reports");
            Console.WriteLine("PASS A phone's report that the project lacks its package (push.register with an empty token) is kept beside the device across a restart and named in the status, never sent to and never in place of a working registration; signing up, removal or new files end it, and any other empty-token registration is refused");
        }
        finally { Directory.Delete(folder, true); }
    }

    // A transport that answers each push with one result, Google's status with it.
    private sealed class StatusTransport(PushResult result) : IPushTransport
    {
        public readonly List<(string Token, byte[] Push, bool Urgent, PushCollapse Collapse)> Sent = [];
        public PushResult Result { get; set; } = result;
        public Task<PushOutcome> SendAsync(string token, string sealedPush, bool urgent, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("sent without its status");
        public Task<PushResult> SendWithStatusAsync(string token, string sealedPush, bool urgent, PushCollapse collapse, CancellationToken cancellationToken = default)
        {
            lock (Sent) Sent.Add((token, Convert.FromBase64String(sealedPush), urgent, collapse));
            return Task.FromResult(Result);
        }
    }

    // The test push: urgent, kind test, its id the phone answers with; shown, not within 30 s, refused with Google's
    // status, the address gone; and each push's outcome counted per phone for the health.
    private static async Task TestPushAsync()
    {
        var folder = Directory.CreateTempSubdirectory("messages-push-test").FullName;
        try
        {
            var registry = await PushRegistry.LoadAsync(folder, new CopyingProtector(), _ => { }, id => id is "phone" or "other");
            using var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var auth = RandomNumberGenerator.GetBytes(16);
            await registry.SetAsync(new PushRegistry.Registration("phone", "token-phone", "com.natvlabs.messagelink", WebPushEncryption.Point(phone), auth, DateTimeOffset.UtcNow, true));
            var clock = new ManualClock(new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero));
            var lines = new List<string>();
            var health = new PushHealth(clock, lines.Add);
            var transport = new StatusTransport(new(PushOutcome.Sent, 200));
            var sent = await health.SendTestAsync("phone", "Pixel", registry, transport);
            Check(sent.State == PushTestState.Waiting && transport.Sent is [{ Token: "token-phone", Urgent: true }], "the test is not one urgent push to the phone");
            var said = JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(transport.Sent[0].Push, phone, WebPushEncryption.Point(phone), auth), ProtocolJson.Options)!;
            Check(said is { Kind: "test", ChatId: "", Title: null, Text: null } && said.MessageId == sent.Id && sent.Id.Length is > 0 and <= PushLimits.TestId, "what the test push says");
            clock.Now += TimeSpan.FromMilliseconds(2100);
            var device = new DevicePush(() => new PushSetup(Offer, transport), registry, "phone", health);
            await new DevicePush(() => new PushSetup(Offer, transport), registry, "other", health).TestShownAsync(new(sent.Id));
            Check(health.Test!.State == PushTestState.Waiting, "another device's answer was taken");
            await device.TestShownAsync(new("not-this-one"));
            await device.TestShownAsync(new(sent.Id));
            Check(health.Test is { State: PushTestState.Shown } shown && shown.ShownAt - shown.At == TimeSpan.FromMilliseconds(2100) && lines.Contains("push test shown ms=2100")
                && lines.Contains("push test shown outcome=unknown"), "the phone's answer");
            // Not shown in time.
            var late = await health.SendTestAsync("phone", "Pixel", registry, transport);
            clock.Now += PushHealth.TestWait;
            Check(health.Test!.State == PushTestState.Waiting, "timed out at the wait itself");
            clock.Now += TimeSpan.FromSeconds(1);
            Check(health.Test!.State == PushTestState.TimedOut && health.Test.Id == late.Id, "not timed out after 30 s");
            // Refused by Google, with its status; no answer from Google at all; the address gone (forgotten, so the
            // phone signs up again).
            transport.Result = new(PushOutcome.Failed, 403);
            Check((await health.SendTestAsync("phone", "Pixel", registry, transport)) is { State: PushTestState.Refused, Status: 403 }, "refused");
            transport.Result = new(PushOutcome.Failed);
            Check((await health.SendTestAsync("phone", "Pixel", registry, transport)).State == PushTestState.Unreachable, "unreachable");
            var devices = new List<PairedDevice> { new("phone", "Pixel", DateTimeOffset.UtcNow, null), new("other", "Laptop", DateTimeOffset.UtcNow, null) };
            Check(health.Status(true, registry, devices).Phones is [{ Name: "Pixel", State: PushPhoneStates.Failing, Failures: 2, Reason: PushFailureReasons.Unreachable, Status: 0 }],
                "failures not counted against the phone, or a device that never asked was named");
            transport.Result = new(PushOutcome.Gone, 404);
            Check((await health.SendTestAsync("phone", "Pixel", registry, transport)).State == PushTestState.Gone && registry.Get("phone") is null, "a gone address kept");
            Check(health.Status(true, registry, devices).Phones is [{ Name: "Pixel", State: PushPhoneStates.Failing, Reason: PushFailureReasons.Gone }], "a gone phone not named");
            Check((await health.SendTestAsync("phone", "Pixel", registry, transport)).State == PushTestState.NotSignedUp && transport.Sent.Count == 5, "a test to a phone with no address");
            // A push that goes clears the phone's failures and is the last sent.
            await registry.SetAsync(new PushRegistry.Registration("phone", "token-phone-2", "com.natvlabs.messagelink", WebPushEncryption.Point(phone), auth, DateTimeOffset.UtcNow, true));
            health.Report("phone", new(PushOutcome.Sent, 200));
            health.Asked("other");
            Check(health.Status(true, registry, devices) is { Available: true, LastSent: { } last, Phones: [{ Name: "Laptop", State: PushPhoneStates.NotSignedUp }, { Name: "Pixel", State: PushPhoneStates.On }] }
                && last == clock.Now, "after a push that went");
            Check(!health.Status(false, registry, devices).Available && health.Status(false, registry, devices).Phones is null, "off");
            Check(lines.All(line => !line.Contains("token", StringComparison.Ordinal) || line.StartsWith("push test sent outcome=", StringComparison.Ordinal)) && lines.All(line => !line.Contains("Pixel", StringComparison.Ordinal)), "a token or a name logged");
            Console.WriteLine("PASS A test push is one urgent push of kind test whose id only that phone's push.testShown answers: shown with its time, not shown within 30 s, refused with Google's status, unreachable, or the address gone (forgotten); each push's outcome counts for or against its phone, and one that never signed up is named");
        }
        finally { Directory.Delete(folder, true); }
    }

    // Over TLS against the real host: open phones hear pushes turned on and sign up at once, a test round trip, and
    // push.status for a client with the same line.
    private static async Task ProtocolAsync()
    {
        var google = new ServerPageChecks.GoogleStandIn();
        var world = new SampleWorld();
        using var events = new EventLog(new SampleProvider(world));
        await using var server = new NetworkRig.Server(extend: services => services with { Events = events, Admin = new ServerPageChecks.Admin() },
            configure: options => options with { PushFolder = Path.Combine(Path.GetTempPath(), "messages-push-wire-" + Guid.NewGuid().ToString("N")), PushHandler = google });
        await server.StartAsync();
        var lines = new StateImportChecks.Lines();
        var roots = new List<string>();
        ProtocolClient ClientOf(string name)
        {
            var root = Path.Combine(Path.GetTempPath(), "messages-push-client-" + Guid.NewGuid().ToString("N"));
            roots.Add(root);
            var settings = new MessageLink.App.Services.RemoteSettings(server.Socket, server.Pin, server.Code());
            var token = new ClientToken(Path.Combine(root, "Server"), new XorProtector(), MessageLink.App.Services.RemoteServer.TokenFile);
            var binding = new MessageLink.App.Services.ServerBinding(Path.Combine(root, "Server", MessageLink.App.Services.RemoteServer.ServerFile), new XorProtector());
            return new ProtocolClient(MessageLink.App.Services.RemoteServer.Connector(settings, token, binding, "0.0.0-test", name, lines.Add), "0.0.0-test", log: lines.Add);
        }
        try
        {
            using var phone = ClientOf("Pixel");
            await Within(phone.ConnectAsync());
            using var other = ClientOf("Other phone");
            await Within(other.ConnectAsync());
            var phoneFeed = await Within(phone.SubscribeEventsAsync(null, null));
            var otherFeed = await Within(other.SubscribeEventsAsync(null, null));
            Check(!(await Within(phone.CallAsync<PushOffer>(ProtocolMethods.PushOffer))).Available, "offered while off");

            // Turned on from the page: both phones are told, and one asks again.
            using var rsa = RSA.Create(2048);
            Check(await server.Host.Pushes!.InstallAsync(ServerPageChecks.FirebaseSettings("com.natvlabs.messagelink"), ServerPageChecks.FirebaseKey(rsa)) == PushInstall.On);
            events.AppendSignal(new AccountSignal(AccountSignals.Sims));
            async Task<List<string>> SignalsUntilMarker(ClientEvents feed)
            {
                var seen = new List<string>();
                while (await Within(feed.ReadAsync()) is { } item)
                    if (item.Signal is { } signal) { if (signal.Name == AccountSignals.Sims) break; seen.Add(signal.Name); }
                return seen;
            }
            foreach (var feed in new[] { phoneFeed, otherFeed })
                Check((await SignalsUntilMarker(feed)).SequenceEqual([AccountSignals.Push]), "a phone was not told pushes turned on");
            Check((await Within(phone.CallAsync<PushOffer>(ProtocolMethods.PushOffer))) is { Available: true, ProjectId: "test-project" }, "not offered once on");
            using var key = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            var auth = RandomNumberGenerator.GetBytes(16);
            var point = WebPushEncryption.Point(key);
            await Within(phone.CallAsync<PushRegisterParams, Done>(ProtocolMethods.PushRegister,
                new PushRegisterParams("token-pixel", "com.natvlabs.messagelink", Convert.ToBase64String(point), Convert.ToBase64String(auth), true)));
            // The other phone is a development copy the project lacks: its report is taken.
            await Within(other.CallAsync<PushOffer>(ProtocolMethods.PushOffer));
            await Within(other.CallAsync<PushRegisterParams, Done>(ProtocolMethods.PushRegister,
                new PushRegisterParams("", "com.natvlabs.messagelink.dev", Convert.ToBase64String(point), Convert.ToBase64String(auth), true)));

            // The test, answered by the phone over the wire.
            var pixel = server.Host.Devices.List(null).Single(device => device.Name == "Pixel");
            var sends = google.Sends.Count;
            var test = await server.Host.PushHealth!.SendTestAsync(pixel.Id, pixel.Name, server.Host.PushRegistrations!, server.Host.Pushes);
            Check(test.State == PushTestState.Waiting && google.Sends.Count == sends + 1, "the test did not go");
            var message = JsonNode.Parse(google.Sends[^1])!["message"]!;
            var opened = JsonSerializer.Deserialize<PushMessage>(PushCryptoChecks.Open(Convert.FromBase64String((string)message["data"]!["p"]!), key, point, auth), ProtocolJson.Options)!;
            Check(opened.Kind == "test" && (string?)message["token"] == "token-pixel", "the test push");
            Check(await Throws<Exception>(() => Within(phone.CallAsync<PushTestShownParams, Done>(ProtocolMethods.PushTestShown, new(new string('x', PushLimits.TestId + 1))))),
                "an id past the limit");
            await Within(phone.CallAsync<PushTestShownParams, Done>(ProtocolMethods.PushTestShown, new(opened.MessageId!)));
            Check(server.Host.PushHealth.Test is { State: PushTestState.Shown, Name: "Pixel" }, "the phone's answer over the wire");

            // push.status: the same words the page shows.
            var status = await Within(phone.CallAsync<PushStatus>(ProtocolMethods.PushStatusRead));
            Check(status is { Available: true, LastSent: not null, Phones: [{ Name: "Other phone", State: PushPhoneStates.MissingApp, Package: "com.natvlabs.messagelink.dev" }, { Name: "Pixel", State: PushPhoneStates.On }] },
                "the status: " + JsonSerializer.Serialize(status, ProtocolJson.Options));
            Check(server.Lines.All.Concat(lines.All).All(line => !line.Contains("token-pixel", StringComparison.Ordinal) && !line.Contains("test-project", StringComparison.Ordinal)), "a token or a project reached a log");
            Console.WriteLine("PASS Pushes over TLS: a phone with its feed open is told pushes turned on and signs up at once, its push.testShown answers the test push, a missing-app report is taken, and push.status gives a client the page's line");
        }
        finally
        {
            foreach (var root in roots) try { Directory.Delete(root, true); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        }
    }

    // The one line, in each case the page shows and push.status carries.
    private static void HealthLine()
    {
        var now = new DateTimeOffset(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);
        Check(new PushStatus(false).Summary(now) == "Notifications to phones are off. Set them up on the server's page.");
        Check(new PushStatus(true).Summary(now) == "On, nothing sent yet · no phone signed up yet.");
        Check(new PushStatus(true, now.AddMinutes(-5), [new PushPhone("Pixel", PushPhoneStates.On), new PushPhone("Galaxy", PushPhoneStates.Failing, 3, PushFailureReasons.Refused, 403),
            new PushPhone("Tablet", PushPhoneStates.NotSignedUp)]).Summary(now) == "On, last sent 5 min ago · 2 phones signed up · Galaxy: 3 failed (Google refused it, status 403) · Tablet: not signed up.");
        Check(new PushStatus(true, now.AddHours(-30), [new PushPhone("Pixel", PushPhoneStates.Failing, 1, PushFailureReasons.Unreachable)]).Summary(now)
            == "On, last sent yesterday · 1 phone signed up · Pixel: 1 failed (Google couldn't be reached).");
        Console.WriteLine("PASS The pushes' one line says off, or on with when one last went, how many phones signed up and each failing (with its reason), missing its app or never signed up; the dot is green only when every phone is fine");
    }

    private static async Task<bool> Throws<T>(Func<Task> action) where T : Exception
    {
        try { await action(); return false; }
        catch (T) { return true; }
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at PushChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
