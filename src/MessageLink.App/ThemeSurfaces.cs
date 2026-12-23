using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;
using Windows.UI;

namespace MessageLink.App;

// Settings → Appearance → Background (DarkBackgrounds). The dark theme's surface brushes in App.xaml are shared
// instances, so recolouring them here repaints every window that uses them at once; it runs before the first window
// is made and again whenever the choice changes. Dialogs take the same brushes. Light and high contrast are never touched.
internal static class ThemeSurfaces
{
    private static DispatcherQueue? queue;
    private static string? applied;

    // Raised on the interface thread after the brushes changed, for what keeps a colour of its own (the title search).
    public static event Action? Changed;

    public static DarkBackground Current => DarkBackgrounds.Find(AppPreferences.DarkBackground);

    // The conversation panel's brush in the dark theme, for drawings that cut a shape out of it (ReceiptIcon).
    public static SolidColorBrush DarkHistoryBrush => (SolidColorBrush)Dark["HistorySurfaceBrush"];

    private static ResourceDictionary Dark => ThemeResources.Theme(ResourceTheme.Dark);

    public static void Start()
    {
        queue = DispatcherQueue.GetForCurrentThread();
        DressDialogs();
        Apply();
        // A backup restore saves off the interface thread; brushes are changed only on it.
        AppPreferences.Changed += () => { if (queue.HasThreadAccess) Apply(); else queue.TryEnqueue(Apply); };
    }

    // A dialog is the list's color behind its words and the conversation's behind its buttons. Merged rather than written in
    // App.xaml's theme dictionaries, which WinUI searches only after its own controls' resources. The empty dictionaries keep
    // Windows' dialog colors in the other themes: a theme with none here could fall back to the dark one.
    private static void DressDialogs()
    {
        var dressed = new ResourceDictionary();
        dressed.ThemeDictionaries["Dark"] = new ResourceDictionary
        {
            ["ContentDialogTopOverlay"] = Dark["ShellSurfaceBrush"],
            ["ContentDialogBackground"] = DarkHistoryBrush,
        };
        dressed.ThemeDictionaries["Light"] = new ResourceDictionary();
        dressed.ThemeDictionaries["HighContrast"] = new ResourceDictionary();
        ThemeResources.Merge(dressed);
    }

    private static void Apply()
    {
        var set = Current;
        if (set.Id == applied) return;
        var first = applied is null;
        applied = set.Id;
        var dark = Dark;
        ((SolidColorBrush)dark["ShellSurfaceBrush"]).Color = ToColor(set.Shell);
        ((SolidColorBrush)dark["HistorySurfaceBrush"]).Color = ToColor(set.History);
        // Read by the title search's own brushes when it loads; once loaded, MainWindow repaints them on Changed.
        dark["SearchSurfaceColor"] = ToColor(set.Search);
        dark["SearchOutlineColor"] = ToColor(set.Outline);
        AppLog.Write($"background dark={set.Id} at={(first ? "launch" : "change")}");
        if (!first) Changed?.Invoke();
    }

    private static Color ToColor(Rgba colour) => Color.FromArgb(colour.A, colour.R, colour.G, colour.B);
}
