using Windows.ApplicationModel.DataTransfer;

namespace MessageLink.App.Services;

// Text a person copies. The clipboard may be held for a moment by another app, and Windows then throws: every copy
// button and menu item goes through here, so that is an answer to show and not a way for the app to end.
internal static class ClipboardText
{
    // On the interface thread. False when the text is not on the clipboard.
    public static bool Copy(string text)
    {
        try
        {
            var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
            package.SetText(text);
            Clipboard.SetContent(package);
            return true;
        }
        catch (Exception) { return false; }
    }
}
