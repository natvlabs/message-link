using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using System.Runtime.InteropServices;
using MessageLink.App.Services;
using MessageLink.App.Services.GoogleMessages;
using MessageLink.Core.Backend;
using MessageLink.Core.Services;

namespace MessageLink.App;

/// <summary>
/// The Google login surface for Google Messages. Never used to render messages. Its browser profile is kept, under the
/// app's Google Messages data, once the app has accepted the sign-in (GoogleMessagesBrowserProfile), so a sign-in Google
/// later refuses can be refreshed without the user (GoogleBrowserRecovery.Messages). A throwaway InPrivate window does not
/// work: every session copied from one ends about two hours after it was made.
/// </summary>
internal sealed class GoogleSignInWindow : Window
{
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);

    private readonly WebView2 browser = new();
    private readonly TextBlock location = new() { Text = "Opening Google sign-in…", Margin = new Thickness(20, 12, 20, 12) };
    private readonly TaskCompletionSource<GoogleSignInResult> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly GoogleSignInProfile profile;
    // A completed result owns the profile until the caller keeps it after the sign-in is accepted, or disposes it.
    private bool profileLeaseReturned;
    // WebView2 lets go of a profile folder only once its browser process has exited (CoreWebView2Environment.BrowserProcessExited),
    // which is after Close returns: a profile deleted straight after Close could be left whole, Google's cookies and all. So
    // cleanup waits for the exit first, for at most this long. Also for the Voice window.
    internal static readonly TimeSpan BrowserExitWait = TimeSpan.FromSeconds(5);
    private readonly TaskCompletionSource browserExited = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool browserStarted;
    private bool closed;
    private bool collecting;
    // Google showed its "Couldn't sign you in" page in this attempt (GoogleSignInNotices.IsRejectedPage).
    private bool rejected;

    private GoogleSignInWindow(Window owner, GoogleSignInProfile? suppliedProfile)
    {
        profile = suppliedProfile ?? GoogleSignInProfile.CreateAttempt(GoogleSignInProfile.MessagesService);
        Title = "Sign in with Google";
        // A real owned window stays above this app, without being always-on-top over other apps.
        SetWindowLongPtr(WinRT.Interop.WindowNative.GetWindowHandle(this), -8,
            WinRT.Interop.WindowNative.GetWindowHandle(owner)); // GWLP_HWNDPARENT
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(location, "GoogleSignInLocation");
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition());
        layout.Children.Add(location);
        Grid.SetRow(browser, 1);
        layout.Children.Add(browser);
        Content = layout;
        // 580 x 760 of layout at the scale of the owner's display, no taller than its work area, centred over the owner.
        MessageLink.App.Services.WindowPlacement.CenterOver(AppWindow, owner.AppWindow, 580, 760, "google_sign_in");
        Closed += (_, _) => { closed = true; completion.TrySetCanceled(); };
    }

    public static async Task<GoogleSignInResult> SignInAsync(Window owner, IProgress<string> progress, CancellationToken token, GoogleSignInProfile? suppliedProfile = null)
    {
        token.ThrowIfCancellationRequested();
        var window = new GoogleSignInWindow(owner, suppliedProfile);
        // Closing the main app or the sign-in window cancels this attempt, preserving the saved pairing.
        void OwnerClosed(object sender, WindowEventArgs args) => window.completion.TrySetCanceled();
        owner.Closed += OwnerClosed;
        using var registration = token.Register(() => window.completion.TrySetCanceled(token));
        window.Activate();
        try
        {
            await window.InitializeAsync(token);
            token.ThrowIfCancellationRequested();
            if (window.closed || window.completion.Task.IsCompleted) return await window.completion.Task;
            progress.Report("Sign in in the Google window. It will close automatically when you are finished.");
            window.browser.CoreWebView2.Navigate(GoogleSignInRules.LoginUrl);
            return await window.completion.Task;
        }
        // Closed after Google turned the sign-in away: that is what happened, not a change of mind.
        catch (OperationCanceledException) when (window.rejected && !token.IsCancellationRequested)
        {
            throw new BackendException(BackendFailure.AuthenticationRequired,
                Sentence.Of(GoogleSignInNotices.Rejected));
        }
        catch (OperationCanceledException) { throw; }
        catch (BackendException) { throw; }
        catch (Exception)
        {
            // Never surface browser exceptions: navigation URLs can contain account details.
            throw new BackendException(BackendFailure.Unavailable,
                $"The Google sign-in window couldn't open. Check that Microsoft Edge WebView2 Runtime is installed, then try again.");
        }
        finally
        {
            owner.Closed -= OwnerClosed;
            await window.CleanupAsync();
        }
    }

    private async Task InitializeAsync(CancellationToken token)
    {
        // The plain environment. With Device Bound Session Credentials switched off, Google issues no timestamp cookie at
        // all, so Google Messages refuses the sign-in.
        var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, profile.Path, new CoreWebView2EnvironmentOptions());
        environment.BrowserProcessExited += (_, _) => browserExited.TrySetResult();
        token.ThrowIfCancellationRequested();
        if (closed || completion.Task.IsCompleted) return;
        var options = environment.CreateCoreWebView2ControllerOptions();
        await browser.EnsureCoreWebView2Async(environment, options);
        // Only a browser that started has an exit to wait for. Without the WebView2 runtime the call above throws, and the
        // "could not open" error would come only after the cleanup's whole wait for an exit that never comes.
        browserStarted = true;
        token.ThrowIfCancellationRequested();
        if (closed || completion.Task.IsCompleted) return;
        var core = browser.CoreWebView2;
        core.Settings.IsPasswordAutosaveEnabled = false;
        core.Settings.IsGeneralAutofillEnabled = false;
        core.Settings.AreDevToolsEnabled = false;
        core.Settings.AreDefaultContextMenusEnabled = false;
        core.NavigationStarting += (_, args) =>
        {
            // Keep the login on HTTPS and show the actual host in native chrome.
            if (!GoogleSignInRules.IsLoginNavigation(args.Uri)) { args.Cancel = true; return; }
            location.Text = new Uri(args.Uri).Host;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(location, "Loading");
            NoteRejection(args.Uri);
        };
        // Google's sign-in moves between its steps inside one page as well, which starts no navigation.
        core.SourceChanged += (sender, _) => NoteRejection(sender.Source);
        core.NewWindowRequested += (_, args) =>
        {
            args.Handled = true;
            if (GoogleSignInRules.IsLoginNavigation(args.Uri)) core.Navigate(args.Uri);
        };
        core.DownloadStarting += (_, args) => args.Cancel = true;
        core.NavigationCompleted += NavigationCompleted;
        core.ProcessFailed += (_, _) => completion.TrySetException(new BackendException(BackendFailure.Unavailable,
            $"The Google sign-in window stopped responding. Try again."));
    }

    // Google's "Couldn't sign you in" page: said in the window, where the person is looking, and again once it closes.
    private void NoteRejection(string? url)
    {
        if (rejected || closed || !GoogleSignInNotices.IsRejectedPage(url)) return;
        rejected = true;
        GoogleMessagesLog.Write("sign_in browser=rejected");
        location.Text = GoogleSignInNotices.RejectedInWindow;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(location, "Rejected");
    }

    private async void NavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (closed || collecting || completion.Task.IsCompleted) return;
        if (!args.IsSuccess)
        {
            location.Text = "Google couldn't load. Check your connection and try again.";
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(location, "Failed");
            return;
        }
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetItemStatus(location, "Loaded");
        if (!GoogleSignInRules.IsCompletionUrl(sender.Source)) return;
        collecting = true;
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            // Only this attempt's profile, the documented completion URI, and the named cookies.
            var cookies = await sender.CookieManager.GetCookiesAsync("https://messages.google.com/web/config");
            if (closed || completion.Task.IsCompleted || !GoogleSignInRules.IsCompletionUrl(sender.Source)) return;
            foreach (var cookie in cookies)
            {
                var value = GoogleSignInRules.ReadCookie(cookie.Name, cookie.Domain, cookie.Value);
                if (value is not null) result[cookie.Name] = value;
            }
            if (!GoogleSignInRules.RequiredCookies.All(result.ContainsKey))
            {
                completion.TrySetException(new BackendException(BackendFailure.AuthenticationRequired,
                    $"Google sign-in didn't finish for Google Messages. Try again."));
                return;
            }
            var outcome = new GoogleSignInResult(result, profile);
            result = new(StringComparer.Ordinal); // The cookies now belong to the outcome.
            if (completion.TrySetResult(outcome)) profileLeaseReturned = true; // And the outcome, with the profile, to the caller.
            else await outcome.DisposeAsync();
        }
        catch (Exception)
        {
            completion.TrySetException(new BackendException(BackendFailure.AuthenticationRequired,
                $"Couldn't finish Google sign-in. Try again."));
        }
        finally { result.Clear(); collecting = false; }
    }

    // The window goes first, so nobody watches an empty one while the browser exits. The exit is awaited whoever owns the
    // profile now: a result the account layer turns down deletes it as soon as this returns.
    private async Task CleanupAsync()
    {
        try { browser.Close(); } catch (Exception) { /* The user may already have closed the window. */ }
        if (!closed) Close();
        if (browserStarted) await Task.WhenAny(browserExited.Task, Task.Delay(BrowserExitWait));
        // A sign-in that did not finish leaves nothing behind.
        if (!profileLeaseReturned) await profile.DeleteAsync();
    }
}
