using System.Text.Json;
using MessageLink.App.Services;
using MessageLink.App.Services.Helpers;

namespace MessageLink.Server.Windows;

/// <summary>
/// The one preference the server honours, read from the file the app writes it to (<c>app-preferences.json</c>,
/// AppPreferences) as the server starts and whenever the app saves it. The logs are shared code that reads only
/// <see cref="Diagnostics.Recording"/>, which is true until a server lowers it, so a server that never read the choice
/// would record for someone who turned diagnostics off.
/// </summary>
internal static class ServerPreferences
{
    public const string FileName = "app-preferences.json";

    /// <summary>Lowers <see cref="Diagnostics.Recording"/> when the saved choice says off. Before the first line of any
    /// log, and so before a refusal is written.</summary>
    public static void Apply() => Diagnostics.Recording = RecordDiagnostics(AppPaths.Combine(FileName));

    /// <summary>
    /// Follows the saved choice until disposed, so turning the app's switch reaches a server that is already running,
    /// and through it the helpers that keep a log of their own (<see cref="HelperConnection.FollowRecording"/>).
    /// <paramref name="log"/> is given one line for each change, while the log still, or again, takes lines.
    /// </summary>
    public static IDisposable Watch(string file, Action<string> log) => new Following(file, log);

    private sealed class Following : IDisposable
    {
        private readonly FileSystemWatcher watcher;
        private readonly string file;
        private readonly Action<string> log;
        private readonly object gate = new();
        private bool over;

        public Following(string file, Action<string> log)
        {
            (this.file, this.log) = (file, log);
            // The app writes a file beside this one and moves it into place (AppPreferences.Write), which is a rename.
            watcher = new FileSystemWatcher(Path.GetDirectoryName(file)!, Path.GetFileName(file)) { NotifyFilter = NotifyFilters.FileName };
            watcher.Renamed += (_, _) => Follow();
            watcher.Created += (_, _) => Follow();
            // Changes were missed: read what the file says now.
            watcher.Error += (_, _) => Follow();
            // A folder whose file system reports no changes still gets its server, which then follows the switch at its
            // next start.
            try { watcher.EnableRaisingEvents = true; }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { log($"server diagnostics watch=failed type={failure.GetType().Name}"); }
            // A choice saved since the server's first look, before anything watched. Beside the start, which a file that
            // can't be read must not hold up.
            _ = Task.Run(Follow);
        }

        private void Follow()
        {
            lock (gate)
            {
                if (over) return;
                // Held for a moment by whoever wrote or scans it. Still unreadable after that, it is off, as at the start.
                var chosen = Read(file);
                for (var tries = 0; chosen is null && tries < Tries; tries++)
                {
                    Thread.Sleep(Wait);
                    chosen = Read(file);
                }
                var record = chosen ?? false;
                if (record == Diagnostics.Recording) return;
                if (!record) log("server diagnostics recording=off");
                Diagnostics.Recording = record;
                if (record) log("server diagnostics recording=on");
                HelperConnection.FollowRecording();
            }
        }

        private const int Tries = 10;
        private static readonly TimeSpan Wait = TimeSpan.FromMilliseconds(50);

        public void Dispose()
        {
            watcher.Dispose();
            lock (gate) over = true;
        }
    }

    /// <summary>
    /// On when never chosen (the app's default). A file that exists and cannot be read counts as off: the app reads a
    /// torn file as all defaults, but the app is the one that can say what was meant, and the server records nothing
    /// until it can.
    /// </summary>
    public static bool RecordDiagnostics(string file) => Read(file) ?? false;

    // Null when the file is there and cannot be read.
    private static bool? Read(string file)
    {
        try
        {
            if (!File.Exists(file)) return true;
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            return !(document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("RecordDiagnostics", out var value) && value.ValueKind == JsonValueKind.False);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }
}
