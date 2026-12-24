using MessageLink.App.Services;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;

// What Voice's backend tells every device about a conversation: through the real accounts and backend over a synthetic
// helper (VoiceAccountsRig), with invented people.
internal static class VoiceConversationChecks
{
    public static async Task RunAsync()
    {
        await FoldersAnnouncedAsync();
        await SendersKeepTheirNamesAsync();
        SavedVoicemail();
    }

    // Archiving, unarchiving and Not spam reach every device: the conversation is announced once Voice took the change,
    // when a client that reads it finds the new folder, and also when it can't be read back. A refusal announces nothing.
    private static async Task FoldersAnnouncedAsync()
    {
        await using var rig = new VoiceAccountsRig(Task.FromResult) { Chats = [Thread("t.+15550100301", "Synthetic", spam: true)] };
        var key = await rig.SaveAsync("+15550100399", null);
        Check((await rig.Accounts.RestoreAsync()).Count == 0);
        var chat = GoogleVoiceModels.Qualify(key, "t.+15550100301");
        ChatSummary? read = null;
        async Task Announces(Func<Task> change, int before)
        {
            await Within(change());
            await Until(() => Changed(rig, chat) == before + 1, "the change was announced");
            read = await Within(rig.Backend.GetChatAsync(chat, default));
        }
        await Announces(() => rig.Backend.SetArchivedAsync(chat, true, default), 0);
        Check(read is { IsArchived: true, IsSpam: true });
        await Announces(() => rig.Backend.SetArchivedAsync(chat, false, default), 1);
        Check(read is { IsArchived: false, IsSpam: true });
        await Announces(() => rig.Backend.RemoveSpamAsync(chat, default), 2);
        Check(read is { IsArchived: false, IsSpam: false });

        rig.Update = () => throw new InvalidOperationException("invalid_input");
        await Refused(() => rig.Backend.SetArchivedAsync(chat, true, default));
        await Refused(() => rig.Backend.RemoveSpamAsync(chat, default));
        rig.Update = () => Task.CompletedTask;

        // Voice took it, but the conversation can't be read back: the person is told, and so is every device.
        var gone = GoogleVoiceModels.Qualify(key, "t.+15550100302");
        await Refused(() => rig.Backend.SetArchivedAsync(gone, true, default));
        await Until(() => Changed(rig, gone) == 1, "the accepted change was announced");
        Check(Changed(rig, chat) == 3);
        Console.WriteLine("PASS Archiving, unarchiving and Not spam in Voice are announced once Voice took them, and a refusal is not");
    }

    // A text drops its conversation's summary before anything reads the message (GoogleVoiceChanges), so the sender's
    // name comes from what the conversation last said. Someone never named shows as their number is written elsewhere.
    private static async Task SendersKeepTheirNamesAsync()
    {
        await using var rig = new VoiceAccountsRig(Task.FromResult) { Chats = [Thread("t.+15550100401", "Synthetic Sam"), Thread("t.+15550100402", null)] };
        var key = await rig.SaveAsync("+15550100499", null);
        Check((await rig.Accounts.RestoreAsync()).Count == 0);
        var (named, unnamed) = (GoogleVoiceModels.Qualify(key, "t.+15550100401"), GoogleVoiceModels.Qualify(key, "t.+15550100402"));
        Check((await Within(rig.Backend.GetChatAsync(named, default))).Title == "Synthetic Sam");
        async Task<string?> Arrives(string chat, string id)
        {
            var (thread, number) = (GoogleVoiceModels.Parse(chat)!.Value.Id, GoogleVoiceModels.Parse(chat)!.Value.Id[2..]);
            rig.Messages = [new(id, thread, number, 1_000, false, "text", "Synthetic", null)];
            rig.Helpers.Started[^1].Emit("changed", new { chats = new[] { thread }, messages = new Dictionary<string, string[]> { [thread] = [id] } });
            var message = GoogleVoiceModels.Qualify(key, id);
            await Until(() => rig.Announced.Any(change => change.Kind == RealtimeKind.MessageChanged && change.Ids?.Contains(message) == true), "the text was announced");
            return (await Within(rig.Backend.ResolveMessageAsync(chat, message, default))).SenderName;
        }
        var said = await Arrives(named, "m1");
        Check(said == "Synthetic Sam", $"the sender was called {said}");
        // Again before anything lists the conversation: the name it last had still stands.
        said = await Arrives(named, "m2");
        Check(said == "Synthetic Sam", $"the sender was called {said}");
        said = await Arrives(unnamed, "m3");
        Check(said == GoogleVoiceModels.Shown("+15550100402") && said != "+15550100402", $"the sender was called {said}");
        // A name changed in Google's contacts is taken once the conversation is listed again.
        rig.Chats = [Thread("t.+15550100401", "Synthetic Samuel")];
        Check((await Within(rig.Backend.GetChatAsync(named, default))).Title == "Synthetic Samuel");
        said = await Arrives(named, "m4");
        Check(said == "Synthetic Samuel", $"the sender was called {said}");
        Console.WriteLine("PASS A Voice text's sender keeps the name the conversation last gave them, and a number without one is written as elsewhere");
    }

    // The device that saves a voicemail names it for its caller and the time there, whatever the server's own time zone
    // (UTC in a container) and whatever name an older server or a kept message gives it. The server names no time.
    private static void SavedVoicemail()
    {
        var at = new DateTimeOffset(2026, 7, 2, 1, 5, 0, TimeSpan.Zero);
        var voicemail = GoogleVoiceModels.Map("0123456789abcdef", new VoiceMessage("vm1", "c.1", "+15550100501", at.ToUnixTimeMilliseconds(), false, "voicemail", "Synthetic",
            [new("voicemail:vm1", null, 0, 0, false, true, 23)], "voicemail"), new Dictionary<string, string> { ["gvoice:0123456789abcdef:person:+15550100501"] = "Synthetic Sam" });
        var recording = voicemail.Attachments.Single();
        Check(recording.Name == "Synthetic Sam voicemail.mp3", "the server named it " + recording.Name);
        var behind = TimeZoneInfo.CreateCustomTimeZone("behind", TimeSpan.FromHours(-4), null, null);
        string Saved(MessageAttachment attachment, ChatMessage? message, TimeZoneInfo zone) => MessageLink.Presentation.Services.ReceivedFiles.SaveName(attachment, message, zone);
        foreach (var name in new[] { recording.Name, "Synthetic Sam voicemail 2026-07-02 01.05.mp3", null })
        {
            var older = recording with { Name = name };
            Check(Saved(older, voicemail, behind) == "Synthetic Sam voicemail 2026-07-01 21.05.mp3", "saved as " + Saved(older, voicemail, behind));
            Check(Saved(older, voicemail, TimeZoneInfo.Utc) == "Synthetic Sam voicemail 2026-07-02 01.05.mp3", "saved as " + Saved(older, voicemail, TimeZoneInfo.Utc));
        }
        Check(Saved(recording, voicemail with { SenderName = " " }, behind) == "Unknown caller voicemail 2026-07-01 21.05.mp3");
        Check(Saved(recording with { MimeType = "audio/amr" }, voicemail with { SenderName = "Sam/Synthetic" }, behind) == "Sam_Synthetic voicemail 2026-07-01 21.05.amr");
        // Only a voicemail's own recording: any other attachment keeps the name it came with.
        var plain = new MessageAttachment("notes.pdf", "file", "application/pdf", null, false, false, false, "a1");
        Check(Saved(plain, voicemail, behind) == "notes.pdf" && Saved(recording, voicemail with { CallKind = null }, behind) == recording.Name && Saved(recording, null, behind) == recording.Name);
        Console.WriteLine("PASS A saved voicemail is named for its caller and the time where it is saved, whatever name the server gave it");
    }

    private static int Changed(VoiceAccountsRig rig, string chat) =>
        rig.Announced.Count(change => change.Kind == RealtimeKind.ChatChanged && change.Ids?.Contains(chat) == true);

    private static VoiceChat Thread(string id, string? name, bool spam = false) =>
        new(id, name ?? id[2..], [new(id[2..], name, false)], false, 1_000, null, false, false, spam);

    private static async Task Refused(Func<Task> change)
    {
        try { await Within(change()); }
        catch (Exception failure) when (failure is SendException or MessageLink.Core.Backend.BackendException) { return; }
        throw new Exception("Voice conversation: a change that failed was reported as made");
    }

    private static void Check(bool value, string? said = null, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Voice conversation assertion failed at line {line}{(said is null ? "" : ": " + said)}");
    }
}
