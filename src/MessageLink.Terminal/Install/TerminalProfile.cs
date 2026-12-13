using System.Text;
using System.Text.Json;
using MessageLink.Presentation.Services;

namespace MessageLink.Terminal.Install;

/// <summary>
/// <c>mlink terminal-profile</c>: prints Windows Terminal's "Message Link" profile and its color schemes, made from ConsoleThemes, as the fragment
/// the Store package carries (installer\Build-StorePackage.ps1). Windows Terminal reads a packaged app's fragments from the folder its manifest names.
/// </summary>
public static class TerminalProfile
{
    public const string FileName = "message-link.json";
    /// <summary>
    /// The UUIDv5 Windows Terminal itself derives for a fragment profile named "Message Link" from an app named "Message Link" (its documented scheme), fixed
    /// so a person's own changes to the profile, which Terminal keys by it, survive a reinstall.
    /// </summary>
    public const string ProfileGuid = "{2084d84d-d071-5db3-b60f-121174e97fca}";
    public const string ProfileName = "Message Link";
    /// <summary>What the profile runs: the package's execution alias, which Windows puts on the PATH (the package folder is not addressable).</summary>
    public const string CommandLine = "mlink.exe";
    /// <summary>The profile's icon, a file beside the JSON in the package's Public\Fragments (Windows Terminal 1.24 and later resolve it there).</summary>
    public const string Icon = "AppIcon.png";

    /// <param name="arguments">What followed <c>terminal-profile</c> on the command line; it takes none.</param>
    /// <returns>The process exit code.</returns>
    public static int Run(IReadOnlyList<string> arguments, TextWriter output)
    {
        if (arguments.Count > 0)
        {
            output.WriteLine("mlink terminal-profile takes no options.");
            return 2;
        }
        output.Write(Json());
        return 0;
    }

    /// <summary>The scheme's name for a theme: the default is plain "Message Link", the others "Message Link Phosphor" and so on.</summary>
    public static string SchemeName(ConsoleTheme theme) =>
        theme.Name.Equals(ConsoleThemes.Default, StringComparison.OrdinalIgnoreCase) ? ProfileName
            : ProfileName + " " + char.ToUpperInvariant(theme.Name[0]) + theme.Name[1..];

    /// <summary>The fragment: one profile running mlink, and one color scheme per console theme.</summary>
    public static string Json()
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            json.WriteStartObject();
            json.WriteStartArray("profiles");
            json.WriteStartObject();
            json.WriteString("guid", ProfileGuid);
            json.WriteString("name", ProfileName);
            json.WriteString("commandline", CommandLine);
            json.WriteString("icon", Icon);
            json.WriteString("colorScheme", SchemeName(ConsoleThemes.Find(ConsoleThemes.Default)));
            json.WriteString("startingDirectory", "%USERPROFILE%");
            json.WriteBoolean("hidden", false);
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteStartArray("schemes");
            foreach (var theme in ConsoleThemes.All) WriteScheme(json, theme);
            json.WriteEndArray();
            json.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray()).ReplaceLineEndings("\r\n") + "\r\n";
    }

    // Every one of the sixteen colors is required in a fragment's scheme. mlink draws in the theme's own colors, so these matter for the margins and for
    // anything written in the plain ANSI colors: each one is taken from the theme ink that means the same thing (red the error ink, green the ok ink), and
    // the two the themes have no ink for (blue, purple) are the accent turned to that hue at its own lightness, so they read on the surface as it does.
    private static void WriteScheme(Utf8JsonWriter json, ConsoleTheme theme)
    {
        var blue = Rotate(theme.Accent, 215);
        var purple = Rotate(theme.Accent, 285);
        json.WriteStartObject();
        json.WriteString("name", SchemeName(theme));
        json.WriteString("background", Hex(theme.Surface));
        json.WriteString("foreground", Hex(theme.Text));
        json.WriteString("cursorColor", Hex(theme.Accent));
        json.WriteString("selectionBackground", Hex(theme.Selection));
        json.WriteString("black", Hex(theme.Surface));
        json.WriteString("red", Hex(theme.Error));
        json.WriteString("green", Hex(theme.Ok));
        json.WriteString("yellow", Hex(theme.Warn));
        json.WriteString("blue", Hex(blue));
        json.WriteString("purple", Hex(purple));
        json.WriteString("cyan", Hex(theme.Accent));
        json.WriteString("white", Hex(theme.Text));
        json.WriteString("brightBlack", Hex(theme.Dim));
        json.WriteString("brightRed", Hex(theme.Error));
        json.WriteString("brightGreen", Hex(theme.Ok));
        json.WriteString("brightYellow", Hex(theme.Warn));
        json.WriteString("brightBlue", Hex(blue));
        json.WriteString("brightPurple", Hex(purple));
        json.WriteString("brightCyan", Hex(theme.Accent));
        json.WriteString("brightWhite", Hex(theme.Strong));
        json.WriteEndObject();
    }

    /// <summary>#RRGGBB from the themes' ARGB.</summary>
    public static string Hex(uint argb) => $"#{(argb >> 16) & 0xFF:X2}{(argb >> 8) & 0xFF:X2}{argb & 0xFF:X2}";

    /// <summary>The color with its hue set to <paramref name="hue"/> degrees, its saturation and lightness kept (a gray stays gray).</summary>
    public static uint Rotate(uint argb, double hue)
    {
        double r = ((argb >> 16) & 0xFF) / 255.0, g = ((argb >> 8) & 0xFF) / 255.0, b = (argb & 0xFF) / 255.0;
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b));
        var lightness = (max + min) / 2;
        var delta = max - min;
        var saturation = delta == 0 ? 0 : delta / (1 - Math.Abs(2 * lightness - 1));
        var chroma = (1 - Math.Abs(2 * lightness - 1)) * saturation;
        var h = hue / 60;
        var x = chroma * (1 - Math.Abs(h % 2 - 1));
        var (r1, g1, b1) = h switch
        {
            < 1 => (chroma, x, 0.0),
            < 2 => (x, chroma, 0.0),
            < 3 => (0.0, chroma, x),
            < 4 => (0.0, x, chroma),
            < 5 => (x, 0.0, chroma),
            _ => (chroma, 0.0, x),
        };
        var m = lightness - chroma / 2;
        static uint Channel(double value) => (uint)Math.Clamp(Math.Round(value * 255), 0, 255);
        return 0xFF000000 | Channel(r1 + m) << 16 | Channel(g1 + m) << 8 | Channel(b1 + m);
    }
}
