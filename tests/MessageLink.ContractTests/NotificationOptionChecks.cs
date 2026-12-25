using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;

// Notification options (services off, sounds, what a notification shows) and the code a notification offers. Synthetic
// conversations and a fake presenter only; nothing here reaches a service or Windows.
internal static class NotificationOptionChecks
{
    public static async Task RunAsync()
    {
        var passed = 0;
        async Task Test(string name, Func<Task> test) { await test(); passed++; Console.WriteLine("PASS " + name); }

        await Test("A service turned off notifies nothing while the others still do, and the delivery summary says why", async () =>
        {
            var f = new Fixture();
            f.Preferences.Options = NotificationOptions.Default.WithService("Messenger", false);
            var messenger = f.Add(f.Backend.Chat with { Id = "messenger:a", Network = "Messenger" });
            var instagram = f.Add(f.Backend.Chat with { Id = "instagram:b", Network = "Instagram", AccountId = "second" });
            var observer = await f.ObserverAsync();
            // Receipts and changes not marked new say nothing, so a busy service that is off cannot crowd the summary.
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, messenger.Id, ["m"], ReceiptOnly: true), default);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, messenger.Id, ["m"]), default);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, messenger.Id, ["m"], IsNewMessage: true, ReceiptOnly: true), default);
            Check(f.Presenter.Shown.Count == 0 && !observer.DeliverySummary.Contains("service off"));
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, messenger.Id, ["m"], IsNewMessage: true), default);
            Check(f.Presenter.Shown.Count == 0 && observer.DeliverySummary.Contains("not shown (service off)"));
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, instagram.Id, ["m"]), default);
            Check(f.Presenter.Shown.Count == 1 && f.Presenter.Shown[0].Record.ChatId == instagram.Id);
            // Local only: nothing was read, sent or muted anywhere.
            Check(f.Backend.Reads == 0 && f.Backend.Sends == 0);
        });

        await Test("Each Google Voice account is its own switch, and the saved options name neither account", async () =>
        {
            var f = new Fixture();
            string accountA = "gvoice:aaaaaaaaaaaaaaaa", accountB = "gvoice:bbbbbbbbbbbbbbbb";
            var a = f.Add(f.Backend.Chat with { Id = accountA + ":t.+15550000001", AccountId = accountA, Network = "Google Voice" });
            var b = f.Add(f.Backend.Chat with { Id = accountB + ":t.+15550000002", AccountId = accountB, Network = "Google Voice" });
            var keyA = NotificationOptions.ServiceKey(a);
            Check(keyA == NotificationOptions.VoiceKey(accountA) && keyA != NotificationOptions.ServiceKey(b) && NotificationOptions.IsValidKey(keyA));
            f.Preferences.Options = NotificationOptions.Default.WithService(keyA, false).WithSound(NotificationOptions.ServiceKey(b), NotificationSound.Mail);
            var observer = await f.ObserverAsync();
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, a.Id, ["m"]), default);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, b.Id, ["m"]), default);
            Check(f.Presenter.Shown.Count == 1 && f.Presenter.Shown[0].Record.ChatId == b.Id && f.Presenter.Shown[0].Sound == NotificationSound.Mail);
            var json = f.Preferences.Options.ToJson();
            foreach (var secret in new[] { accountA, accountB, "aaaaaaaaaaaaaaaa", "bbbbbbbbbbbbbbbb", "5550000001", "5550000002" })
                Check(!json.Contains(secret, StringComparison.OrdinalIgnoreCase));
            Check(json.Contains(keyA, StringComparison.Ordinal));
        });

        await Test("A merged conversation is judged by the service of the member that received the message", async () =>
        {
            var f = new Fixture();
            var a = f.Backend.Chat with { Id = "messenger:a", Network = "Messenger", Participants = [new("synthetic-a", "Synthetic")] };
            var b = a with { Id = "instagram:b", Network = "Instagram", AccountId = "second" };
            f.Add(a); f.Add(b);
            var merges = new MergedConversations(new PrivateState(new MemoryState(), f.Tokens));
            await merges.MergeAsync("Synthetic linked person", [a, b]);
            f.Preferences.Options = NotificationOptions.Default.WithService("Messenger", false);
            var observer = await f.ObserverAsync(merges);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, a.Id, ["m"]), default);
            Check(f.Presenter.Shown.Count == 0);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, b.Id, ["m"]), default);
            Check(f.Presenter.Shown.Count == 1 && f.Presenter.Shown[0].Record.ChatId == b.Id && f.Presenter.Shown[0].Title == "Synthetic linked person");
        });

        await Test("A snooze reminder for a service turned off is not shown", async () =>
        {
            var f = new Fixture();
            var chat = f.Add(f.Backend.Chat with { Id = "messenger:a", Network = "Messenger" });
            f.Backend.Chats[chat.Id] = chat with { Preview = f.Backend.Messages[(chat.Id, "m")] };
            f.Preferences.Options = NotificationOptions.Default.WithService("Messenger", false);
            var observer = await f.ObserverAsync();
            Check(await observer.RemindAsync(f.Backend.Chats[chat.Id], DateTimeOffset.UtcNow) == ReminderOutcome.Off && f.Presenter.Shown.Count == 0);
            Check(observer.DeliverySummary.Contains("reminder not shown (service off)"));
        });

        foreach (var (detail, title, preview) in new[]
        {
            (NotificationDetail.SenderAndMessage, "Synthetic chat", "Synthetic hello"),
            (NotificationDetail.SenderOnly, "Synthetic chat", "New message"),
            (NotificationDetail.None, "Message Link", "New message"),
        })
            await Test($"Show in notifications: {NotificationOptions.DetailWord(detail)} gives its exact title and text, with the reply box kept", async () =>
            {
                var f = new Fixture();
                var chat = f.Add(f.Backend.Chat with { Id = "instagram:b", Network = "Instagram", Title = "Synthetic chat" }, "Synthetic hello");
                f.Preferences.Options = NotificationOptions.Default with { Detail = detail };
                var observer = await f.ObserverAsync();
                await observer.ObserveAsync(new(RealtimeKind.MessageChanged, chat.Id, ["m"]), default);
                var shown = f.Presenter.Shown.Single();
                Check(shown.Title == title && shown.Preview == preview && shown.Network == "Instagram");
                Check(shown.Record.CanReply && shown.Record.CanRead);
            });

        // The kind of a file is as much of the message as its words: said where they are, and hidden where they are.
        await Test("A message with no words says what it carries as its row does, in a notification, its repeat and a reminder, and only when its message is shown", async () =>
        {
            foreach (var (file, words) in new (MessageAttachment File, string Words)[]
            {
                (new("IMG_1.jpg", "img", "image/jpeg", null, false, false, false, "m1"), "Photo"),
                (new("VID_1.mp4", "video", "video/mp4", null, false, false, false, "m1"), "Video"),
                (new(null, "file", "video/mp4", null, false, true, false, "m1"), "GIF"),
                (new(null, "img", "image/webp", null, false, false, true, "m1"), "Sticker"),
                (new(null, "audio", "audio/ogg", null, true, false, false, "m1"), "Voice message"),
                (new("report.pdf", "file", "application/pdf", 10, false, false, false, "m1"), "File"),
            })
                foreach (var (detail, preview, reminder) in new[]
                {
                    (NotificationDetail.SenderAndMessage, words, words),
                    (NotificationDetail.SenderOnly, "New message", "A message you saved"),
                    (NotificationDetail.None, "New message", "Reminder"),
                })
                {
                    var f = new Fixture();
                    var chat = f.Add(f.Backend.Chat with { Id = "messenger:a", Network = "Messenger", Title = "Synthetic chat" }, null, file);
                    f.Preferences.Options = NotificationOptions.Default with { Detail = detail };
                    f.Preferences.RepeatInterval = TimeSpan.FromMinutes(15);
                    var clock = new ManualClock(DateTimeOffset.UtcNow);
                    var observer = await f.ObserverAsync();
                    using var repeats = new NotificationRepeatService(observer, f.Backend, f.Backend, f.Tokens, f.Store, f.Shaped, f.Preferences, clock: clock);
                    await observer.ObserveAsync(new(RealtimeKind.MessageChanged, chat.Id, ["m"]), default);
                    Check(f.Presenter.Shown.Single().Preview == preview, $"{words}, {detail}: said {f.Presenter.Shown.Single().Preview}");
                    clock.Advance(TimeSpan.FromMinutes(15)); Check(await repeats.DeliverDueAsync() == 1);
                    Check(f.Presenter.Shown[^1] is { IsRepeat: true } again && again.Preview == preview, $"{words}, {detail}: repeated {f.Presenter.Shown[^1].Preview}");
                    var at = DateTimeOffset.UtcNow;
                    Check(await observer.RemindAboutMessageAsync(chat, f.Backend.Messages[(chat.Id, "m")], "scope-a", at) == ReminderOutcome.Shown);
                    Check(f.Presenter.Shown[^1].Preview == reminder, $"{words}, {detail}: reminded {f.Presenter.Shown[^1].Preview}");
                }
        });

        await Test("A service's sound reaches the notification, and its unread repeat keeps it and the current detail choice", async () =>
        {
            Check(NotificationOptions.SoundUri(NotificationSound.TextMessage) == "ms-winsoundevent:Notification.SMS" &&
                NotificationOptions.SoundUri(NotificationSound.Mail) == "ms-winsoundevent:Notification.Mail" &&
                NotificationOptions.SoundUri(NotificationSound.Reminder) == "ms-winsoundevent:Notification.Reminder" &&
                NotificationOptions.SoundUri(NotificationSound.WindowsDefault) == "ms-winsoundevent:Notification.Default" &&
                NotificationOptions.SoundUri(NotificationSound.None) is null);
            Check(NotificationOptions.Default.SoundFor("Messenger") == NotificationOptions.DefaultSound && NotificationOptions.AppSoundFile(NotificationOptions.DefaultSound) is not null);
            // Text message isn't the default, so choosing it has to be saved.
            Check(NotificationOptions.FromJson(NotificationOptions.Default.WithSound("Messenger", NotificationSound.TextMessage).ToJson()).SoundFor("Messenger") == NotificationSound.TextMessage);
            // A person's own sound is saved by file name alone; a path, or a custom sound with no file, is no choice at
            // all.
            var own = NotificationOptions.FromJson(NotificationOptions.Default.WithCustomSound("Messenger", "my sound.wav").ToJson());
            Check(own.SoundFor("Messenger") == NotificationSound.Custom && own.CustomSoundFor("Messenger") == "my sound.wav");
            Check(own.WithSound("Messenger", NotificationSound.Ding).CustomSoundFor("Messenger") is null && !own.WithSound("Messenger", NotificationSound.Ding).CustomSoundFiles.Any());
            foreach (var bad in new[] { @"..\\..\\evil.wav", "C:/x.wav", "c:x.wav", "x.mp3", ".wav" })
                Check(NotificationOptions.FromJson("""{"sounds":{"Messenger":"custom"},"custom_sounds":{"Messenger":""" + "\"" + bad + "\"}}").SoundFor("Messenger") == NotificationOptions.DefaultSound);
            Check(NotificationOptions.FromJson("""{"sounds":{"Messenger":"custom"}}""").SoundFor("Messenger") == NotificationOptions.DefaultSound);
            // Instant message is not on the list; a row saved with it reads as unset.
            Check(NotificationOptions.FromJson("""{"sounds":{"Messenger":"instant_message"}}""").SoundFor("Messenger") == NotificationOptions.DefaultSound);
            // Every sound survives saving, and is a Windows event or a file, never both; No sound is neither.
            foreach (var sound in Enum.GetValues<NotificationSound>().Where(sound => sound != NotificationSound.Custom))
            {
                Check(NotificationOptions.FromJson(NotificationOptions.Default.WithSound("Messenger", sound).ToJson()).SoundFor("Messenger") == sound);
                var ways = (NotificationOptions.SoundUri(sound) is null ? 0 : 1) + (NotificationOptions.SoundFile(sound) is null ? 0 : 1) + (NotificationOptions.AppSoundFile(sound) is null ? 0 : 1);
                Check(ways == (sound == NotificationSound.None ? 0 : 1));
            }
            var f = new Fixture();
            var chat = f.Add(f.Backend.Chat with { Id = "messenger:a", Network = "Messenger", Title = "Synthetic chat" }, "Synthetic hello");
            f.Preferences.Options = NotificationOptions.Default.WithSound("Messenger", NotificationSound.Reminder);
            f.Preferences.RepeatInterval = TimeSpan.FromMinutes(15);
            var clock = new ManualClock(DateTimeOffset.UtcNow);
            var observer = await f.ObserverAsync();
            using var repeats = new NotificationRepeatService(observer, f.Backend, f.Backend, f.Tokens, f.Store, f.Shaped, f.Preferences, clock: clock);
            await observer.ObserveAsync(new(RealtimeKind.MessageChanged, chat.Id, ["m"]), default);
            Check(f.Presenter.Shown.Single().Sound == NotificationSound.Reminder);
            clock.Advance(TimeSpan.FromMinutes(15)); Check(await repeats.DeliverDueAsync() == 1);
            Check(f.Presenter.Shown[^1] is { IsRepeat: true, Sound: NotificationSound.Reminder, Title: "Synthetic chat", Preview: "Synthetic hello" });
            f.Preferences.Options = f.Preferences.Options with { Detail = NotificationDetail.None };
            clock.Advance(TimeSpan.FromMinutes(15)); Check(await repeats.DeliverDueAsync() == 1);
            Check(f.Presenter.Shown[^1] is { IsRepeat: true, Sound: NotificationSound.Reminder, Title: "Message Link", Preview: "New message" });
            f.Preferences.Options = f.Preferences.Options.WithCustomSound("Messenger", "mine.wav");
            clock.Advance(TimeSpan.FromMinutes(15)); Check(await repeats.DeliverDueAsync() == 1);
            Check(f.Presenter.Shown[^1] is { IsRepeat: true, Sound: NotificationSound.Custom, CustomSound: "mine.wav" });
            // Turned off since: the repeat stops.
            f.Preferences.Options = f.Preferences.Options.WithService("Messenger", false);
            var before = f.Presenter.Shown.Count;
            var resolves = f.Backend.Resolves;
            clock.Advance(TimeSpan.FromMinutes(15)); Check(await repeats.DeliverDueAsync() == 0);
            Check(f.Presenter.Shown.Count == before && observer.DeliverySummary.Contains("repeat not shown (service off)"));
            // Forgotten before anything is read for it: not counted as shown, not checked again, said once.
            Check(f.Backend.Resolves == resolves);
            clock.Advance(TimeSpan.FromMinutes(15)); Check(await repeats.DeliverDueAsync() == 0 && f.Backend.Resolves == resolves);
            Check(observer.DeliverySummary.Split("repeat not shown (service off)").Length == 2);
            Check(f.Backend.Reads == 0 && f.Backend.Sends == 0);
        });

        await Test("Options changed while a notification waits for its photo shape it when shown, and its photo goes", async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "nb-option-photo-checks-" + Guid.NewGuid().ToString("N"));
            try
            {
                var f = new Fixture();
                var source = new HeldPhotoSource();
                var photos = new NotificationPhotos(directory, source);
                var kept = f.Add(f.Backend.Chat with { Id = "instagram:a", Network = "Instagram", Title = "Synthetic chat" }, "Synthetic hello");
                var hidden = f.Add(f.Backend.Chat with { Id = "instagram:b", Network = "Instagram", Title = "Synthetic other" }, "Synthetic secret");
                f.Preferences.Options = NotificationOptions.Default.WithSound("Instagram", NotificationSound.Mail);
                var observer = await f.ObserverAsync(photos: photos);
                // Unchanged while held: shown as it was shaped, with its photo and sound.
                var held = source.Hold();
                var pending = observer.ObserveAsync(new(RealtimeKind.MessageChanged, kept.Id, ["m"]), default);
                await Within(held.Entered.Task);
                Check(f.Presenter.Shown.Count == 0);
                held.Gate.SetResult();
                await pending;
                var first = f.Presenter.Shown.Single();
                Check(first is { Title: "Synthetic chat", Preview: "Synthetic hello", Sound: NotificationSound.Mail } && first.Photo is { } path && File.Exists(path));
                // No details, pictures off and another sound chosen while the photo is read: none of it reaches the
                // notification.
                held = source.Hold();
                pending = observer.ObserveAsync(new(RealtimeKind.MessageChanged, hidden.Id, ["m"]), default);
                await Within(held.Entered.Task);
                f.Preferences.Options = f.Preferences.Options.WithSound("Instagram", NotificationSound.Reminder) with { Detail = NotificationDetail.None, SenderPhoto = false };
                photos.Clear("option_off");
                held.Gate.SetResult();
                await pending;
                var second = f.Presenter.Shown[^1];
                Check(f.Presenter.Shown.Count == 2 && second.Record.ChatId == hidden.Id);
                Check(second is { Title: "Message Link", Preview: "New message", Photo: null, Sound: NotificationSound.Reminder });
                Check(!second.Title.Contains("Synthetic", StringComparison.Ordinal) && !second.Preview.Contains("Synthetic", StringComparison.Ordinal));
                // The picture written after the clear was released: nothing is left on disk.
                Check(!Directory.Exists(directory) || Directory.GetFiles(directory).Length == 0);
                Check(f.Backend.Reads == 0 && f.Backend.Sends == 0);
            }
            finally { try { Directory.Delete(directory, true); } catch (DirectoryNotFoundException) { } }
        });

        await Test("A notification that hides its message shows no code from it", async () =>
        {
            foreach (var detail in new[] { NotificationDetail.SenderOnly, NotificationDetail.None })
            {
                var hidden = new Fixture();
                var other = hidden.Add(hidden.Backend.Chat with { Id = "google-direct:a", Network = "Google Messages" }, "Your code is 482913");
                hidden.Preferences.Options = NotificationOptions.Default with { Detail = detail };
                var quiet = await hidden.ObserverAsync();
                await quiet.ObserveAsync(new(RealtimeKind.MessageChanged, other.Id, ["m"]), default);
                Check(!hidden.Presenter.Shown.Single().Preview.Contains("482913", StringComparison.Ordinal));
            }
        });

        // The person's own choice is unknown then, so a notification says as little as they could have asked for.
        await Test("Notification options that cannot be read hide what a notification says, and only a file never written loads the defaults", async () =>
        {
            using var folder = new ScratchFolder();
            var path = folder.PathOf("notification-options.json");
            Check(new NotificationOptionsStore(path).Load() == NotificationOptions.Default);
            Check(new NotificationOptionsStore(Path.Combine(folder.PathOf("never made"), "notification-options.json")).Load() == NotificationOptions.Default);
            foreach (var damaged in new[] { "{ not json", "[]", "" })
            {
                File.WriteAllText(path, damaged);
                Check(new NotificationOptionsStore(path).Load() is { Detail: NotificationDetail.None, SenderPhoto: false });
            }
            File.WriteAllText(path, NotificationOptions.Default.ToJson());
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var held = new NotificationOptionsStore(path).Load();
                Check(held is { Detail: NotificationDetail.None, SenderPhoto: false });
                // As the notification itself says it.
                var f = new Fixture();
                var chat = f.Add(f.Backend.Chat with { Id = "messenger:a", Network = "Messenger", Title = "Synthetic chat" }, "Synthetic hello");
                f.Preferences.Options = held;
                await (await f.ObserverAsync()).ObserveAsync(new(RealtimeKind.MessageChanged, chat.Id, ["m"]), default);
                Check(f.Presenter.Shown.Single() is { Title: "Message Link", Preview: "New message", Photo: null });
            }
            Check(new NotificationOptionsStore(path).Load() is { Detail: NotificationDetail.SenderAndMessage, SenderPhoto: true });
        });

        await Test("The first change after options that could not be read keeps the choices the file holds, or a copy of it", () =>
        {
            using var folder = new ScratchFolder();
            var path = folder.PathOf("notification-options.json");
            var copy = path + ".unreadable";
            var chosen = NotificationOptions.Default.WithService("Messenger", false).WithSound("Instagram", NotificationSound.Mail).WithCustomSound("Hermes", "mine.wav") with
                { Detail = NotificationDetail.SenderOnly };

            // Read wrong at the start and readable by the first change: the change goes onto what it holds, and what stood in for it does not.
            var torn = true;
            string Read(string file) => torn ? "{ not json" : File.ReadAllText(file);
            File.WriteAllText(path, chosen.ToJson());
            var store = new NotificationOptionsStore(path, Read);
            var standIn = store.Load();
            Check(store.Unreadable && standIn.Detail == NotificationDetail.None);
            torn = false;
            var kept = store.Save(standIn.WithService("Google Messages", false).WithSound("Instagram", NotificationSound.None))!;
            foreach (var options in new[] { kept, new NotificationOptionsStore(path).Load() })
                Check(options is { Detail: NotificationDetail.SenderOnly, SenderPhoto: true } && options.Off.SetEquals(["Messenger", "Google Messages"]) &&
                    options.SoundFor("Instagram") == NotificationSound.None && options.CustomSoundFor("Hermes") == "mine.wav");
            Check(!store.Unreadable && !File.Exists(copy));
            // Read from here on: a choice is saved as it is given.
            Check(store.Save(kept with { Detail = NotificationDetail.SenderAndMessage }) is { Detail: NotificationDetail.SenderAndMessage });

            // A choice made meanwhile is the person's, over the file's.
            torn = true;
            standIn = store.Load();
            torn = false;
            Check(store.Save(standIn with { Detail = NotificationDetail.SenderAndMessage, SenderPhoto = true }) is { Detail: NotificationDetail.SenderAndMessage, SenderPhoto: true } both && both.Off.Count == 2);

            // Damaged for good: kept beside, and hidden details stay hidden until that is what is changed.
            File.WriteAllText(path, "{ not json");
            store = new NotificationOptionsStore(path);
            standIn = store.Load();
            Check(File.ReadAllText(path) == "{ not json" && !File.Exists(copy));
            Check(store.Save(standIn.WithService("Messenger", false)) is { Detail: NotificationDetail.None, SenderPhoto: false } && File.ReadAllText(copy) == "{ not json" && !store.Unreadable);
            Check(new NotificationOptionsStore(path).Load() is { Detail: NotificationDetail.None, SenderPhoto: false } saved && saved.Off.SetEquals(["Messenger"]));

            // One that can neither be read nor copied is not replaced, and the change says it was not saved.
            File.WriteAllText(path, chosen.ToJson());
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                torn = true;
                store = new NotificationOptionsStore(path, Read);
                Check(store.Save(store.Load().WithService("Messenger", false)) is null && store.Unreadable);
            }
            Check(File.ReadAllText(path) == chosen.ToJson());
            return Task.CompletedTask;
        });

        // What stood in for the options names no sound, and neither does what is saved from it: only the file, or the copy kept of it, still says which are used.
        await Test("No sound is deleted while the options that name them could not be read, nor while only a copy of those options is kept", () =>
        {
            foreach (var how in new[] { "recovered", "copied", "gone" })
            {
                using var folder = new ScratchFolder();
                string path = folder.PathOf("notification-options.json"), copy = path + ".unreadable";
                var files = new NotificationSoundFiles(folder.PathOf("kept"));
                var chosen = NotificationOptions.Default.WithCustomSound("Messenger", files.Keep(folder.Wave("a", "mine.wav", 1))!);
                files.Keep(folder.Wave("a", "spare.wav", 2));
                void Left(string when, params string[] names)
                {
                    var here = Directory.GetFiles(folder.PathOf("kept")).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray();
                    if (!here.SequenceEqual(names)) throw new Exception($"{how}, {when}: kept {string.Join(", ", here)}");
                }
                var torn = true;
                string Read(string file) => torn ? "{ not json" : File.ReadAllText(file);
                File.WriteAllText(path, chosen.ToJson());

                var store = new NotificationOptionsStore(path, Read);
                var options = store.Load();
                store.SweepSounds(files, options);
                Left("not read", "mine.wav", "spare.wav");

                if (how == "recovered") torn = false;
                if (how == "gone") { File.Delete(path); torn = false; }
                // The second change is made to what the first one saved.
                foreach (var service in new[] { "Instagram", "Hermes" })
                {
                    options = store.Save(options.WithService(service, false))!;
                    store.SweepSounds(files, options);
                    if (how == "recovered") Left("saved onto the file", "mine.wav"); else Left("saved from what stood in", "mine.wav", "spare.wav");
                }
                Check(File.Exists(copy) == (how == "copied"));
                if (how != "copied") continue;

                // The next start reads what was saved, which still names no sound.
                torn = false;
                store = new NotificationOptionsStore(path, Read);
                options = store.Load();
                Check(!store.Unreadable && options.CustomSoundFor("Messenger") is null);
                store.SweepSounds(files, options);
                Left("started again", "mine.wav", "spare.wav");
                // The copy put back in its place, with the sound it names still here.
                File.Move(copy, path, true);
                store = new NotificationOptionsStore(path, Read);
                store.SweepSounds(files, store.Load());
                Left("the copy put back", "mine.wav");
            }
            return Task.CompletedTask;
        });

        await Test("Two sounds with one file name are both kept, and the same sound chosen again is the one already here", () =>
        {
            using var folder = new ScratchFolder();
            var files = new NotificationSoundFiles(folder.PathOf("kept"));
            string first = folder.Wave("a", "alert.wav", 1), second = folder.Wave("b", "alert.wav", 2);
            var options = NotificationOptions.Default.WithCustomSound("Google Messages", files.Keep(first)!).WithCustomSound("Messenger", files.Keep(second)!);
            Check(options.CustomSoundFor("Google Messages") == "alert.wav" && options.CustomSoundFor("Messenger") == "alert (2).wav");
            Check(File.ReadAllBytes(files.PathOf("alert.wav")).SequenceEqual(File.ReadAllBytes(first)) && File.ReadAllBytes(files.PathOf("alert (2).wav")).SequenceEqual(File.ReadAllBytes(second)));
            Check(files.Keep(first) == "alert.wav" && files.Keep(second) == "alert (2).wav" && files.Kept(options).SequenceEqual(["alert (2).wav", "alert.wav"]));
            // As long a name as is kept, still one that can be saved.
            var longest = new string('n', 120) + ".wav";
            string one = files.Keep(folder.Wave("a", longest, 3))!, other = files.Keep(folder.Wave("b", longest, 4))!;
            Check(one != other && NotificationOptions.IsValidCustomSound(one) && NotificationOptions.IsValidCustomSound(other) && other.EndsWith(" (2).wav", StringComparison.Ordinal));
            return Task.CompletedTask;
        });

        await Test("A sound whose name differs only in capitals is on the list Sounds and privacy chooses from", () =>
        {
            using var folder = new ScratchFolder();
            var files = new NotificationSoundFiles(folder.PathOf("kept"));
            Check(files.Keep(folder.Wave("a", "Ping.wav", 1)) == "Ping.wav");
            // The same sound under other capitals is the file here; another one is a file of its own.
            Check(files.Keep(folder.Wave("b", "ping.wav", 1)) == "Ping.wav" && files.Keep(folder.Wave("c", "ping.wav", 2)) == "ping (2).wav");
            // Saved under the wrong capitals before now.
            var options = NotificationOptions.Default.WithCustomSound("Messenger", "ping.wav");
            var kept = files.Kept(options);
            Check(kept.SequenceEqual(["ping (2).wav", "Ping.wav"]) && NotificationSoundFiles.Listed(kept, options.CustomSoundFor("Messenger")) == "Ping.wav");
            files.Sweep(options);
            Check(files.Kept(options).SequenceEqual(["Ping.wav"]));
            // One whose file has gone is still offered, as it was chosen.
            Check(NotificationSoundFiles.Listed(files.Kept(options.WithCustomSound("Instagram", "gone.wav")), "gone.wav") == "gone.wav" && NotificationSoundFiles.Listed(kept, null) is null);
            return Task.CompletedTask;
        });

        // The file's shape, through the serializer NotificationOptionsStore writes and reads with.
        await Test("Notification options are saved as service keys and words, survive a round trip and reject corrupt text", () =>
        {
            var voice = NotificationOptions.VoiceKey("gvoice:cccccccccccccccc");
            var options = NotificationOptions.Default.WithService("Messenger", false).WithService(voice, false)
                .WithSound("Instagram", NotificationSound.None).WithSound(voice, NotificationSound.Chimes) with { Detail = NotificationDetail.SenderOnly };
            var text = options.ToJson();
            var loaded = NotificationOptions.FromJson(text);
            Check(loaded.Off.SetEquals(["Messenger", voice]) && loaded.SoundFor("Instagram") == NotificationSound.None &&
                loaded.SoundFor(voice) == NotificationSound.Chimes && loaded.SoundFor("Google Messages") == NotificationOptions.DefaultSound &&
                loaded.Detail == NotificationDetail.SenderOnly);
            using (var document = JsonDocument.Parse(text))
            {
                var root = document.RootElement;
                Check(root.GetProperty("off").GetArrayLength() == 2 && root.GetProperty("sounds").GetProperty("Instagram").GetString() == "none" &&
                    root.GetProperty("sounds").GetProperty(voice).GetString() == "chimes" && root.GetProperty("detail").GetString() == "sender_only");
            }
            Check(!text.Contains("cccccccccccccccc", StringComparison.Ordinal));
            // A key that is not a service or a hashed Voice account is never written.
            Check(!NotificationOptions.Default.WithService("+15550000003", false).ToJson().Contains("5550000003", StringComparison.Ordinal));
            // Unknown fields are passed over; a key that is not a service or a hashed Voice account is dropped.
            loaded = NotificationOptions.FromJson("""{"off":["Messenger","+15550000003","Google Voice/1234"],"sounds":{"Mail":"mail","Instagram":"no-such-sound","Messenger":"mail"},"detail":"none","later":{"x":1}}""");
            Check(loaded.Off.SetEquals(["Messenger"]) && loaded.Sounds.Count == 1 && loaded.SoundFor("Messenger") == NotificationSound.Mail && loaded.Detail == NotificationDetail.None);
            loaded = NotificationOptions.FromJson("""{"detail":7,"off":"Messenger"}""");
            Check(loaded.Off.Count == 0 && loaded.Sounds.Count == 0 && loaded.Detail == NotificationDetail.None);
            // How much to show, in a word this version doesn't know, shows nothing; a file from before the choice shows everything, as it did then.
            Check(NotificationOptions.FromJson("""{"detail":"a_later_word"}""").Detail == NotificationDetail.None && NotificationOptions.FromJson("{}").Detail == NotificationDetail.SenderAndMessage);
            foreach (var corrupt in new[] { "{not json", "[]", "\"text\"", "" })
            {
                var threw = false;
                try { NotificationOptions.FromJson(corrupt); } catch (JsonException) { threw = true; }
                Check(threw);
            }
            return Task.CompletedTask;
        });

        Console.WriteLine($"{passed} notification option checks passed.");
    }

    private static void Check(bool value, string? what = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    { if (!value) throw new Exception($"Notification option assertion failed at NotificationOptionChecks.cs:{line}{(what is null ? "" : " " + what)}"); }

    private sealed class ScratchFolder : IDisposable
    {
        private readonly string root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "nb-option-file-checks-" + Guid.NewGuid().ToString("N"))).FullName;
        public string PathOf(string name) => Path.Combine(root, name);
        // The shortest thing kept as a sound: a WAV header's marks, and bytes of its own.
        public string Wave(string from, string name, byte fill)
        {
            var path = Path.Combine(Directory.CreateDirectory(PathOf(from)).FullName, name);
            var bytes = Enumerable.Repeat(fill, 64).ToArray();
            "RIFF"u8.CopyTo(bytes); "WAVE"u8.CopyTo(bytes.AsSpan(8));
            File.WriteAllBytes(path, bytes);
            return path;
        }
        public void Dispose() => Directory.Delete(root, true);
    }

    private sealed class Fixture
    {
        public MappedStore Store { get; } = new();
        public FakeTokens Tokens { get; } = new("credential");
        public Backend Backend { get; } = new();
        public Presenter Presenter { get; } = new();
        public NotificationPreferences Preferences { get; } = new();
        // As the app wires it: every notification reaches the Windows presenter through the options presenter.
        public NotificationOptionsPresenter Shaped { get; }
        private NotificationObserver? observer;
        public Fixture() => Shaped = new(Presenter, () => observer);

        public ChatSummary Add(ChatSummary chat, string? text = "Synthetic text", params MessageAttachment[] files)
        {
            Backend.Chats[chat.Id] = chat;
            Backend.Messages[(chat.Id, "m")] = Backend.Message with { ChatId = chat.Id, Text = text, Attachments = files, Timestamp = DateTimeOffset.UtcNow.AddSeconds(1) };
            return chat;
        }

        public async Task<NotificationObserver> ObserverAsync(MergedConversations? merges = null, NotificationPhotos? photos = null)
        {
            observer = new NotificationObserver(Backend, Backend, Backend, Tokens, Store, Shaped, Preferences, merges, photos: photos);
            await observer.ObserveAsync(new(RealtimeKind.Connected), default);
            return observer;
        }
    }

    private sealed class Presenter : INotificationPresenter
    {
        public List<NotificationContent> Shown { get; } = [];
        public Task ShowMessageAsync(NotificationContent content) { Shown.Add(content); return Task.CompletedTask; }
        public Task ShowResultAsync(NotificationRecord record, string status) => Task.CompletedTask;
        public Task RemoveAsync(string id) => Task.CompletedTask;
    }

    // A picture this PC "keeps", held at the read until the check lets it go, so options can change in the meantime.
    private sealed class HeldPhotoSource : INotificationPhotoSource
    {
        public sealed record Held(TaskCompletionSource Entered, TaskCompletionSource Gate);
        private Held? next;
        public Held Hold() => next = new(new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously));
        public async Task<byte[]?> ReadAsync(ChatSummary chat, string? senderId, CancellationToken token)
        {
            if (Interlocked.Exchange(ref next, null) is { } held) { held.Entered.SetResult(); await held.Gate.Task.WaitAsync(token); }
            return [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4];
        }
    }

    private sealed class Backend : IMessageSender, IReadStateWriter, IChatReader
    {
        public int Sends, Reads, Resolves;
        public Dictionary<string, ChatSummary> Chats = [];
        public Dictionary<(string Chat, string Message), ChatMessage> Messages = [];
        public ChatSummary Chat = new("c", "a", "Chat", "Network", "single", null, 1, false, false, false, false, null, null, [], null, null, ChatCapabilities.Unknown, [], 0);
        public ChatMessage Message = new("m", "c", "s", "Sender", DateTimeOffset.UtcNow, "1", "Text", "text", false, false, false, null, null, [], [], new(null, null, null, null, new Dictionary<string, bool?>()));
        public Task<SendPermission> GetSendPermissionAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(new SendPermission(true, $""));
        public Task<SendReceipt> SendTextAsync(string chatId, string text, CancellationToken cancellationToken = default) { Sends++; return Task.FromResult(new SendReceipt(chatId, "pending")); }
        public Task<ChatMessage> ResolveMessageAsync(string chatId, string messageId, CancellationToken cancellationToken = default)
        { Resolves++; return Task.FromResult(Messages.GetValueOrDefault((chatId, messageId)) ?? Message); }
        public Task<bool> CanMarkReadAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task MarkReadAsync(string chatId, string messageId, CancellationToken cancellationToken = default) { Reads++; return Task.CompletedTask; }
        public Task<ChatSummary> GetChatAsync(string chatId, CancellationToken cancellationToken = default) => Task.FromResult(Chats.GetValueOrDefault(chatId) ?? Chat);
        public Task<Page<ChatSummary>> GetChatsAsync(string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Page<ChatMessage>> GetMessagesAsync(string chatId, string? olderThan = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class MappedStore : INotificationStore
    {
        private readonly Dictionary<string, NotificationRecord> records = [];
        public NotificationRecord? Get(string id) { lock (records) return records.GetValueOrDefault(id); }
        public Task<T> UpdateAsync<T>(string id, Func<NotificationRecord?, (NotificationRecord? Record, T Result)> mutation, CancellationToken cancellationToken = default)
        {
            lock (records)
            {
                var (record, result) = mutation(records.GetValueOrDefault(id));
                if (record is not null) records[id] = record;
                return Task.FromResult(result);
            }
        }
    }
}
