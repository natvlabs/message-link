using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.App.Services.GoogleVoice;
using MessageLink.App.Services.Helpers;
using MessageLink.App.Services.Instagram;
using MessageLink.App.Services.Messenger;
using MessageLink.Core.Messaging;
using MessageLink.Core.Services;
using MessageLink.Presentation.Services;
using MessageLink.Storage;

/// <summary>One service connected to its stand-in helper, behind the server's media router with a scratch cache
/// (MediaDownloadChecks). Every file is made up; no account, process or service is reached.</summary>
internal sealed class MediaDownloadRig : IAsyncDisposable
{
    /// <summary>What every file holds unless a check says otherwise: three chunks.</summary>
    public static readonly byte[] File = [.. Enumerable.Range(1, 12).Select(n => (byte)n)];
    private const string Token = "a-profile";
    public static readonly string Profile = NotificationIdentity.ProfileOf(Token)!;
    private static readonly string InstagramAccount = string.Concat(Enumerable.Repeat("a1b2c3d4", 8));

    private readonly ScratchFolder scratch = new();
    private readonly string service;
    private readonly MediaDiskCache disk;
    private readonly XorProtector protector = new();
    private readonly GoogleMessagesBackend google;
    private readonly MessengerBackend messenger;
    private readonly InstagramBackend instagram;
    private readonly FakeHelper helpers;
    private VoiceAccountsRig? voice;
    private string voiceKey = "";
    private FakeHelperProcess? messengerHelper;
    private MessengerBackend? second;
    public SavedPhotos Saved { get; }
    public string SavedFile => scratch.PathOf("saved-photos.db");
    /// <summary>What the cache holds a picture's clip under, for one that plays.</summary>
    public string ClipKey(string name) => MessengerBackend.PlanOf(Photo(name), MediaUse.Clip)!.Key;

    public FakeTokens Tokens { get; } = new(Token);
    public MediaDownloadHelper Helper { get; } = new();
    public MediaRouter Media { get; private set; } = null!;
    public GoogleMediaBackend GoogleMedia { get; }
    public ConcurrentQueue<string> Lines { get; } = [];
    public MediaDiskCache Disk => disk;
    public GoogleMessagesBackend Google => google;
    public MediaDownloads Downloads => MediaDownloads.Of(disk);

    private MediaDownloadRig(string service, IStateProtector? sealing, MediaDiskCache? shared)
    {
        this.service = service;
        disk = shared ?? new(scratch.PathOf("media.db"), sealing ?? new CopyingProtector());
        Downloads.Log = Lines.Enqueue;
        var slot = new ProviderAccountSlot(shared is null ? null : new string('b', 32), scratch.Root);
        google = new(new GoogleArchive(new MessageArchive(scratch.PathOf("archive.db"), protector)), Tokens,
            new PrivateState(new SqlitePrivateStateStore(scratch.PathOf("state.db"), protector), Tokens), protector, slot) { HistoryIndexingEnabled = false, ReconnectPause = TimeSpan.FromMinutes(5) };
        GoogleMedia = new(google, Tokens, disk);
        Saved = new(new SavedPhotoStore(scratch.PathOf("saved-photos.db"), new CopyingProtector()), () => Media);
        messenger = new(protector, slot, disk, Tokens, Saved);
        instagram = new(protector, new Present(), new InstagramSessionStore(scratch.PathOf("Instagram"), protector), slot, disk);
        helpers = new(async (method, parameters, _) => method switch
        {
            "hello" => new { protocol = service == "google" ? 7 : 2 },
            "session" => new { accountKey = InstagramAccount, seqID = 1 },
            "ui.mediaRead" or "ui.videoAhead" => await Helper.ReadAsync(parameters),
            "ui.chatList" or "ui.chats" => Array.Empty<object>(),
            _ => new { },
        });
        google.Helper.Launcher = helpers;
        instagram.Helper.Launcher = helpers;
    }

    public static async Task<MediaDownloadRig> StartAsync(string service, IStateProtector? sealing = null, IVideoFrameExtractor? frames = null, MediaDiskCache? shared = null)
    {
        var rig = new MediaDownloadRig(service, sealing, shared);
        switch (service)
        {
            case "google":
                Directory.CreateDirectory(Path.GetDirectoryName(rig.google.Files.SessionFile)!);
                await System.IO.File.WriteAllBytesAsync(rig.google.Files.SessionFile, await rig.protector.ProtectAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(GoogleAccountRig.Session))));
                break;
            case "instagram":
                await new InstagramSessionStore(rig.scratch.PathOf("Instagram"), rig.protector).SaveSessionAsync(Encoding.UTF8.GetBytes($$"""{"accountKey":"{{InstagramAccount}}","seqID":1}"""));
                break;
            case "voice":
                rig.voice = new(Task.FromResult, rig.disk) { Media = parameters => rig.Helper.ReadAsync(parameters) };
                rig.voiceKey = await rig.voice.SaveAsync("+15550100199", null);
                break;
        }
        var voices = rig.voice is { } numbers ? new GoogleVoiceBackend(numbers.Accounts, null!) : null;
        rig.Media = new(new(rig.google, rig.GoogleMedia, rig.messenger, voices!, rig.instagram, null, _ => { }), rig.Tokens, rig.disk, frames: frames);
        await rig.ConnectAsync();
        return rig;
    }

    /// <summary>Connects a helper, the next one after <see cref="StopHelperAsync"/>.</summary>
    public async Task ConnectAsync()
    {
        switch (service)
        {
            case "google": await google.DiscoverAsync(); break;
            case "instagram": await instagram.ResumeAsync(automatic: true); break;
            case "voice":
                await voice!.Accounts.RestoreAsync();
                await Until(() => voice.Accounts.Accounts.Any(account => account.IsConnected), "the number connecting");
                break;
            default:
                messengerHelper = new((method, parameters, token) => method == "ui.mediaRead" ? Helper.ReadAsync(parameters, token) : Task.FromResult<object?>(new { }));
                var connection = HelperConnection.Over(messengerHelper, "messenger-helper");
                messenger.Adopt(connection);
                messenger.Helper.MarkReady(connection);
                break;
        }
    }

    public Task SignOutAsync() => service switch
    {
        "instagram" => instagram.SignOutAsync(),
        "voice" => voice!.Accounts.SignOutAsync(voiceKey),
        _ => messenger.SignOutAsync(),
    };

    /// <summary>Messenger's helper says these pictures expire.</summary>
    public void Expire(params string[] ids) => messenger.OnHelperEvent("mediaExpired", JsonSerializer.SerializeToElement(new { ids }));

    /// <summary>The same, and that the copies there are stay.</summary>
    public void Limit(params string[] ids) => messenger.OnHelperEvent("mediaLimited", JsonSerializer.SerializeToElement(new { ids }));

    /// <summary>The same from a second Messenger account, whose pictures are kept in the same cache under its own names.</summary>
    public (string Key, Action<string> Expire) SecondMessenger()
    {
        var slot = new ProviderAccountSlot(new string('c', 32), scratch.Root);
        second = new(protector, slot, disk, Tokens);
        var key = MessengerBackend.PlanOf(Photo("x") with { Id = slot.Ids.Qualify(MessengerModels.QualifyMedia("saved")) }, MediaUse.Whole)!.Key;
        return (key, id => second.OnHelperEvent("mediaExpired", JsonSerializer.SerializeToElement(new { ids = new[] { id } })));
    }

    public void Connection(string state) => helpers.Started[^1].Emit("connection", new { state });

    /// <summary>Stops the helper, and returns once its service has noticed. Until then the service still counts the
    /// stopped helper as ready, so connecting finds nothing to do and the next read fails.</summary>
    public async Task StopHelperAsync()
    {
        var slot = service switch
        {
            "google" => google.Helper,
            "messenger" => messenger.Helper,
            "instagram" => instagram.Helper,
            _ => voice!.Accounts.Accounts.Single(account => account.Key == voiceKey).Helper,
        };
        var stopped = slot.Current;
        (service == "messenger" ? messengerHelper! : (voice?.Helpers ?? helpers).Started[^1]).Kill();
        await Until(() => !slot.IsReady || !ReferenceEquals(slot.Current, stopped), "the stopped helper being noticed");
    }

    /// <summary>A full-size photo arriving live in Google Messages.</summary>
    public void Arrive(string id) => helpers.Started[^1].Emit("message", new
    {
        id = "m-" + id, chatId = "c1", sender = "p1", text = "", at = DateTimeOffset.UtcNow, status = "INCOMING_COMPLETE",
        media = new[] { new { id, name = "a.jpg", mime = "image/jpeg", size = File.Length, width = 800, height = 600, thumbnail = false, fullSize = true } },
    });

    public void ArriveVideo(string id, int size = 12, string? offer = "same-download", bool live = true) =>
        helpers.Started[^1].Emit(live ? "message" : "messageUpdate", new
        {
            id = "m-" + id, chatId = "c1", sender = "p1", text = "", at = DateTimeOffset.UtcNow, status = "INCOMING_COMPLETE",
            media = new[] { new { id, name = "a.mp4", mime = "video/mp4", size, fullSize = true, videoOffer = offer } },
        });

    private string Id(string name) => service switch
    {
        "google" => "google-media:" + name,
        "voice" => GoogleVoiceModels.QualifyMedia(voiceKey, name),
        _ => service + "-media:" + name,
    };
    public MessageAttachment Photo(string name) => new("a.jpg", "img", "image/jpeg", null, false, false, false, Id(name));
    public MessageAttachment Video(string name) => new("a.mp4", "video", "video/mp4", null, false, false, false, Id(name));
    public MessageAttachment Clip(string name) => new("a.mp4", "video", "video/mp4", null, false, true, false, Id(name));

    /// <summary>Whether the first profile's cache holds the item.</summary>
    public Task<bool> HeldAsync(MessageAttachment item) => disk.HoldsAsync(Profile, service switch
    {
        "messenger" or "instagram" => $"{service}-{(item.IsGif ? "clip" : "image")}:" + item.Id![(service + "-media:").Length..],
        _ => item.Id!,
    });

    public async Task<byte[]> CopyAsync(MessageAttachment item)
    {
        using var copy = new MemoryStream();
        await Within(Media.CopyToAsync(item, copy));
        return copy.ToArray();
    }

    /// <summary>Until no download is in progress and nothing is being saved.</summary>
    public Task IdleAsync() => Until(() => Downloads.InProgress == 0, "the downloads ending");

    public async ValueTask DisposeAsync()
    {
        await google.StopAsync();
        google.Dispose();
        await messenger.DisposeAsync();
        if (second is not null) await second.DisposeAsync();
        await instagram.DisposeAsync();
        if (voice is not null) await voice.DisposeAsync();
        await IdleAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        scratch.Dispose();
    }

    private sealed class Present : IAppPresence
    {
        bool IAppPresence.Present => true;
        public event Action<bool>? Changed { add { } remove { } }
    }
}

/// <summary>The other end of a helper's media reads: made-up files in chunks of four bytes, every read counted, and a
/// read of a file at an offset held until the check releases or fails it.</summary>
internal sealed class MediaDownloadHelper
{
    private readonly ConcurrentQueue<(string Id, int Offset)> asked = [];
    private readonly ConcurrentDictionary<string, Held> holds = [];
    /// <summary>What each file holds; <see cref="MediaDownloadRig.File"/> for one not named, and one whose name ends in
    /// "gone" is unavailable.</summary>
    public ConcurrentDictionary<string, byte[]> Files { get; } = [];

    /// <summary>How many times the file was asked for from its start.</summary>
    public int Downloads(string id) => asked.Count(read => read.Id == id && read.Offset == 0);
    public int Reads(string id) => asked.Count(read => read.Id == id);
    public Held HoldAt(string id, int offset) => holds[id] = new(offset);
    /// <summary>How many times a service was asked for a new address for the file, as
    /// Facebook is when the saved one has run out.</summary>
    public int Renewals(string id) => renewed.Count(one => one == id);
    private readonly ConcurrentQueue<string> renewed = [];
    /// <summary>Run before a new address is asked for, with the call's own cancellation.</summary>
    public Func<CancellationToken, Task>? Renewing { get; set; }

    public async Task<object?> ReadAsync(JsonElement parameters, CancellationToken cancellationToken = default)
    {
        var (id, offset) = (parameters.GetProperty("id").GetString()!, parameters.GetProperty("offset").GetInt32());
        asked.Enqueue((id, offset));
        if (id.EndsWith("gone", StringComparison.Ordinal)) throw new InvalidOperationException("media_unavailable");
        if (id.StartsWith("vanishing", StringComparison.Ordinal) && parameters.TryGetProperty("ahead", out var ahead) && ahead.GetBoolean())
            throw new InvalidOperationException("media_expiring");
        var file = Files.GetValueOrDefault(id, MediaDownloadRig.File);
        if (holds.TryGetValue(id, out var held) && held.Offset == offset) await held.WaitAsync();
        if (id.EndsWith("expired", StringComparison.Ordinal) && offset == 0)
        {
            if (parameters.TryGetProperty("holdRenewal", out var hold) && hold.GetBoolean()) throw new InvalidOperationException("media_expired");
            if (Renewing is { } renewing) await renewing(cancellationToken);
            renewed.Enqueue(id);
        }
        var chunk = file.AsSpan(offset, Math.Min(4, file.Length - offset)).ToArray();
        return new { data = Convert.ToBase64String(chunk), total = file.Length, next = offset + chunk.Length,
            expires = id.StartsWith("vanishing", StringComparison.Ordinal),
            videoProof = id switch
            {
                "restricted" => "",
                _ when id.StartsWith("vanishing", StringComparison.Ordinal) => "",
                "movie-changing" when offset == 4 => "another-download",
                "movie-missing" when offset == 4 => null,
                _ => id.StartsWith("movie", StringComparison.Ordinal) ? "same-download" : null,
            } };
    }

    public sealed class Held(int offset)
    {
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously), released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? failure;
        public int Offset => offset;
        public Task Reached => reached.Task;
        public void Release() => released.TrySetResult();
        /// <summary>Fails the reads held now; the next one is answered.</summary>
        public void Fail(string code) { failure = code; released.TrySetResult(); }
        public async Task WaitAsync()
        {
            if (released.Task.IsCompleted) return;
            reached.TrySetResult();
            await released.Task;
            if (failure is { } code) throw new InvalidOperationException(code);
        }
    }
}

/// <summary>Seals nothing, and can hold or refuse what is about to be saved.</summary>
internal sealed class SavingProtector : IStateProtector
{
    private TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? held;
    public bool Failing { get; set; }
    /// <summary>Told once something is sealed, as its write begins.</summary>
    public Action? Sealed { get; set; }
    /// <summary>Run as something kept is opened.</summary>
    public Func<Task>? Opening { get; set; }
    /// <summary>Done once a save is held.</summary>
    public Task Reached => reached.Task;
    public void Hold() => held = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Release() => held?.TrySetResult();

    public async Task<byte[]> ProtectAsync(byte[] value)
    {
        if (Failing) throw new IOException("The disk is full.");
        if (held is { } waiting) { reached.TrySetResult(); await waiting.Task; }
        byte[] copy = [.. value];
        Sealed?.Invoke();
        return copy;
    }
    public async Task<byte[]> UnprotectAsync(byte[] value)
    {
        if (Opening is { } opening) await opening();
        return [.. value];
    }
}

internal sealed class ScratchFolder : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "messages-downloads-" + Guid.NewGuid().ToString("N"));
    public ScratchFolder() => Directory.CreateDirectory(Root);
    public string PathOf(string name) => Path.Combine(Root, name);
    public void Dispose() { try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
}
