namespace MessageLink.Core.Messaging;

/// <summary>
/// A message's words cut because whole they fit no answer. No field says so: the text ends with <see cref="Mark"/>,
/// which the helpers write too (helpers/hostpipe). They aren't the message, so they are never sent as it: an edit made
/// from them would replace the whole of it for everyone.
/// </summary>
public static class ShortenedText
{
    public const string Mark = "[The rest of this message is too long to show.]";

    public static bool Is(string? text) => text?.TrimEnd().EndsWith(Mark, StringComparison.Ordinal) == true;
}
