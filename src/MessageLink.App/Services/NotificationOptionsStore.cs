using System.Text.Json;
using MessageLink.Presentation.Services;

namespace MessageLink.App.Services;

// notification-options.json beside notifications-enabled.txt: service names or hashed Voice keys, sound words and the
// detail word (NotificationOptions.ToJson), never a number or an account id. Written beside itself and renamed over, like
// AppPreferences, so a crash mid-write leaves the whole old file or the whole new one.
public sealed class NotificationOptionsStore(string path, Func<string, string>? readText = null)
{
    public static string DefaultPath => AppPaths.Combine("notification-options.json");

    // What Load stood in for a file it could not read, to tell the person's changes since from it. The file is then the only
    // record of what they chose, so only a change of theirs replaces it (Save).
    private NotificationOptions? standIn;

    // From a stand-in until a change is saved onto the file's own choices: the options in effect don't name the sounds the person had chosen.
    private bool soundsUnknown;

    /// <summary>The file is there and could not be read, and nothing has been saved since.</summary>
    public bool Unreadable => standIn is not null;

    // The defaults when there is no file. A file that cannot be read or understood shows nothing of a message and no picture:
    // the defaults show the most, and what the person chose is unknown. Every service still notifies.
    public NotificationOptions Load()
    {
        standIn = null;
        soundsUnknown = false;
        try { return Read() ?? NotificationOptions.Default; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Write($"notification options unreadable error={e.GetType().Name} detail=none sender-photo=off");
            soundsUnknown = true;
            return standIn = NotificationOptions.Default with { Detail = NotificationDetail.None, SenderPhoto = false };
        }
    }

    private NotificationOptions? Read() => SettingsFile.Read(path, readText ?? File.ReadAllText) is { } text ? NotificationOptions.FromJson(text) : null;

    /// <summary>Saves a change the person made. Returns the options now kept, or null when they could not be written.</summary>
    /// <remarks>
    /// The first change after a file that could not be read looks at it once more. If it reads now, the change goes onto what it holds, and none of the
    /// person's other choices are lost: what is returned is then not what was given. One still unreadable is kept beside it before it is replaced.
    /// </remarks>
    public NotificationOptions? Save(NotificationOptions options)
    {
        var recovered = false;
        if (standIn is { } was)
        {
            if (Recovered() is { } held) { options = options.ChangedSince(was, held); recovered = true; }
            else if (!SettingsFile.KeepUnreadableCopy(path, "notification options")) return null;
        }
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temp, options.ToJson());
            File.Move(temp, path, true);
            standIn = null;
            if (recovered) soundsUnknown = false;
            return options;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"notification options save failed error={e.GetType().Name}");
            return null;
        }
        finally { try { File.Delete(temp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>Deletes the person's own sounds that no service uses, unless a file that couldn't be read may still name them.</summary>
    /// <remarks>A copy kept of that file counts for as long as it is there, on later starts too: put back, it finds its sounds.</remarks>
    internal void SweepSounds(NotificationSoundFiles files, NotificationOptions options)
    {
        if (soundsUnknown || SettingsFile.HasUnreadableCopy(path)) AppLog.Write("notification sound sweep skipped reason=options_unreadable");
        else files.Sweep(options);
    }

    private NotificationOptions? Recovered()
    {
        try { return Read(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}
