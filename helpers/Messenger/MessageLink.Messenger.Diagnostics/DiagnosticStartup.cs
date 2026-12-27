namespace MessageLink.Messenger.Spike;

internal enum DiagnosticSession { Independent, App, InUse }

internal static class DiagnosticStartup
{
    public static DiagnosticSession SelectSession(string mode, Func<string, bool> isRunning)
    {
        if (mode is not ("--history" or "--media-check" or "--observe-receipts" or "--test-receipt" or "--mutate" or "--delete-chat"))
            return DiagnosticSession.Independent;

        // The server can outlive the app. Earlier installs used Messages for both names.
        string[] owners = ["MessageLink", "Messages", "MessageLinkServer", "MessagesServer", "messenger-helper"];
        return owners.Any(isRunning) ? DiagnosticSession.InUse : DiagnosticSession.App;
    }
}
