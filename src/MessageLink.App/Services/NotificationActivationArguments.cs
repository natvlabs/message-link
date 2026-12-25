namespace MessageLink.App.Services;

// AppNotificationBuilder serializes AddArgument entries as key=value;key=value.
// The arguments here contain only fixed actions and opaque hexadecimal IDs.
public static class NotificationActivationArguments
{
    /// <summary>
    /// The record ids of the notifications with these contents, as Windows gives them back: the id each opens. Never its tag, which is only part of the id.
    /// One that names no record (the tray note) or can't be read is passed over.
    /// </summary>
    public static IReadOnlyCollection<string> ShownIds(IEnumerable<string?> contents) => contents.Select(ShownId).OfType<string>().ToHashSet(StringComparer.Ordinal);

    public static string? ShownId(string? content)
    {
        if (string.IsNullOrEmpty(content)) return null;
        try
        {
            using var reader = System.Xml.XmlReader.Create(new StringReader(content));
            return reader.MoveToContent() == System.Xml.XmlNodeType.Element && reader.GetAttribute("launch") is { } launch ? Parse(launch).Id : null;
        }
        catch (System.Xml.XmlException) { return null; }
    }

    public static (string? Action, string? Id) Parse(string argument)
    {
        if (argument.Length > 1024) return (null, null);
        var fields = argument.Split(';');
        if (fields.Length != 2) return (null, null);
        string? action = null, id = null;
        foreach (var field in fields)
        {
            var pair = field.Split('=', 2);
            if (pair.Length != 2) return (null, null);
            if (pair[0] == "action" && action is null) action = pair[1];
            else if (pair[0] == "id" && id is null) id = pair[1];
            else return (null, null);
        }
        return action is "open" or "reply" or "read" or "snooze" or "mute" &&
            MessageLink.Presentation.Services.NotificationIdentity.IsValidId(id ?? "")
            ? (action, id) : (null, null);
    }
}
