namespace MessageLink.App.Services.Backup;

/// <summary>A backup step that failed, by a short code the Settings line turns into words
/// (ServerBackupStanding.Failure).</summary>
internal sealed class BackupFailedException(string reason, Exception? inner = null) : Exception(reason, inner)
{
    public string Reason => Message;

    /// <summary>A folder or disk failure by its code (<c>space</c>, <c>folder</c>), or
    /// <paramref name="otherwise"/>.</summary>
    public static BackupFailedException From(Exception e, string otherwise) => new(e switch
    {
        // A full disk as Windows says it, then as Linux does (its error numbers for no space and a used up quota).
        IOException { HResult: unchecked((int)0x80070070) or unchecked((int)0x80070027) or 28 or 122 } => "space",
        UnauthorizedAccessException or DirectoryNotFoundException or DriveNotFoundException or PathTooLongException => "folder",
        _ => otherwise,
    }, e);
}
