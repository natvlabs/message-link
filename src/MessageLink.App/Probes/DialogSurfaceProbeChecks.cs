using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MessageLink.App.Services;
using MessageLink.Presentation.Services;

namespace MessageLink.App;

// What a dialog is painted with, read from a real ContentDialog: the window's own surfaces on every dark background
// (Settings → Appearance → Background), also one chosen while the dialog is open, and Windows' own in the light theme.
internal static class DialogSurfaceProbeChecks
{
    internal static async Task RunAsync(Grid root, System.Text.StringBuilder report)
    {
        root.Children.Clear();
        if (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast)
        {
            report.AppendLine("SKIP dialog surfaces under high contrast, which keeps its own");
            return;
        }
        var chosen = AppPreferences.DarkBackground;
        try
        {
            await ShowAsync(root, ElementTheme.Dark, async (dialog, surface) =>
            {
                foreach (var set in DarkBackgrounds.All)
                {
                    AppPreferences.DarkBackground = set.Id;
                    await Task.Delay(60); surface.UpdateLayout();
                    Check(Painted(dialog, surface) == (ToColor(set.Shell), ToColor(set.History)),
                        $"On {set.Name} a dialog was painted {Painted(dialog, surface)}, not the list's {ToColor(set.Shell)} over the conversation's {ToColor(set.History)}.");
                    await InstagramCardLayoutProbeChecks.SaveAsync(surface, $"dialog-surface-{set.Id}.png");
                }
            });
            report.AppendLine($"PASS an open dialog takes the list's color, and its button row the conversation's, on all {DarkBackgrounds.All.Count} dark backgrounds");
            await ShowAsync(root, ElementTheme.Light, async (dialog, surface) =>
            {
                Check(Painted(dialog, surface) == (Windows.UI.Color.FromArgb(255, 255, 255, 255), Windows.UI.Color.FromArgb(255, 0xF3, 0xF3, 0xF3)),
                    $"A light dialog no longer has Windows' own colors: {Painted(dialog, surface)}.");
                await InstagramCardLayoutProbeChecks.SaveAsync(surface, "dialog-surface-light.png");
            });
            report.AppendLine("PASS a light dialog keeps Windows' own colors");
        }
        finally { AppPreferences.DarkBackground = chosen; }
    }

    // The colors behind the words and behind the buttons, as they are composed.
    private static (Windows.UI.Color Content, Windows.UI.Color Buttons) Painted(ContentDialog dialog, Border surface)
    {
        var buttons = Fill(surface.Background);
        var over = Fill(Descendants(dialog).OfType<ScrollViewer>().First(viewer => viewer.Name == "ContentScrollViewer").Content is Grid content ? content.Background : null);
        byte Mix(byte top, byte under) => (byte)Math.Round((top * over.A + under * (255 - over.A)) / 255d);
        return (Windows.UI.Color.FromArgb(255, Mix(over.R, buttons.R), Mix(over.G, buttons.G), Mix(over.B, buttons.B)), buttons);
    }

    private static Windows.UI.Color Fill(Brush? brush) => brush is SolidColorBrush { Opacity: 1 } solid ? solid.Color
        : throw new InvalidOperationException("A dialog's surface was not one plain color.");

    private static async Task ShowAsync(Grid root, ElementTheme theme, Func<ContentDialog, Border, Task> check)
    {
        var content = new StackPanel { Spacing = 12, Width = 380 };
        content.Children.Add(new TextBox { Header = "Name", Text = "Alex Morgan" });
        content.Children.Add(new ComboBox { Header = "Service", ItemsSource = new[] { "Google Messages", "Messenger" }, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch });
        content.Children.Add(new CheckBox { Content = "Show this conversation first", IsChecked = true });
        var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = "Rename conversation", Content = content, RequestedTheme = theme,
            PrimaryButtonText = "Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary };
        var shown = dialog.ShowAsync();
        try
        {
            await Task.Delay(300);
            await check(dialog, Descendants(dialog).OfType<Border>().First(border => border.Name == "BackgroundElement"));
        }
        finally { dialog.Hide(); await shown; }
    }

    private static Windows.UI.Color ToColor(Rgba color) => Windows.UI.Color.FromArgb(color.A, color.R, color.G, color.B);
    private static IEnumerable<DependencyObject> Descendants(DependencyObject item)
    {
        yield return item;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++)
            foreach (var descendant in Descendants(VisualTreeHelper.GetChild(item, i))) yield return descendant;
    }
    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
