using MessageLink.Presentation.Services;

namespace MessageLink.App.Services;

// The person's own notification sounds: copies of the WAV files they chose, in a folder of the data folder, which the options
// name by file name alone. A name is compared as Windows does, ignoring capitals.
internal sealed class NotificationSoundFiles(string folder)
{
    private const long MaximumBytes = 2 * 1024 * 1024;

    internal string PathOf(string file) => Path.Combine(folder, file);

    private IEnumerable<string> OnDisk() => Directory.Exists(folder) ? Directory.EnumerateFiles(folder).Select(path => Path.GetFileName(path)) : [];

    // What is in the folder, and what the options name even if its file has gone.
    internal IReadOnlyList<string> Kept(NotificationOptions options) =>
        [.. OnDisk().Where(NotificationOptions.IsValidCustomSound).Concat(options.CustomSoundFiles).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>The entry of <paramref name="kept"/> that is this file, whose capitals can differ from the ones it was saved with.</summary>
    internal static string? Listed(IReadOnlyList<string> kept, string? file) => kept.FirstOrDefault(name => string.Equals(name, file, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Keeps a copy, so the sound still plays after the original moves, and returns its name. A sound already kept under the name keeps it, for the
    /// services that use it: the same sound is that one, and another is given a name of its own ("alert (2).wav"). Null when it isn't a WAV file of a usable size.
    /// </summary>
    internal string? Keep(string source)
    {
        var info = new FileInfo(source);
        if (!info.Exists || info.Length is < 44 or > MaximumBytes) return Refused("size");
        var bytes = File.ReadAllBytes(source);
        if (!bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8)) return Refused("format");
        var stem = Path.GetFileNameWithoutExtension(source);
        var taken = OnDisk().ToArray();
        for (var number = 1; ; number++)
        {
            var ending = number == 1 ? ".wav" : $" ({number}).wav";
            var name = stem[..Math.Min(stem.Length, 100 - ending.Length)] + ending;
            if (!NotificationOptions.IsValidCustomSound(name)) return Refused("name");
            if (Listed(taken, name) is { } held)
            {
                if (!NotificationOptions.IsValidCustomSound(held) || !File.ReadAllBytes(PathOf(held)).AsSpan().SequenceEqual(bytes)) continue;
                AppLog.Write("notification sound chosen outcome=already_kept");
                return held;
            }
            Directory.CreateDirectory(folder);
            File.WriteAllBytes(PathOf(name), bytes);
            AppLog.Write($"notification sound chosen outcome=kept bytes={bytes.Length}");
            return name;
        }
    }

    private static string? Refused(string reason)
    {
        AppLog.Write($"notification sound chosen outcome=refused reason={reason}");
        return null;
    }

    // Everything these options don't name. NotificationOptionsStore.SweepSounds asks for it, which knows whether they name all that is used.
    internal void Sweep(NotificationOptions options)
    {
        var used = options.CustomSoundFiles.ToHashSet(StringComparer.OrdinalIgnoreCase);
        try { foreach (var file in OnDisk().Where(file => !used.Contains(file)).ToList()) File.Delete(PathOf(file)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Write($"notification sound sweep failed error={e.GetType().Name}"); }
    }
}
