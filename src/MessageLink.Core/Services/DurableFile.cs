namespace MessageLink.Core.Services;

/// <summary>
/// Replaces a file the app can't do without (a session, a pairing, a server, the settings) so that a power cut leaves the old
/// one or the new one. NTFS journals a rename but not the data, so a rename after a plain write can survive a power loss that
/// the data does not: the file is then the right length and full of zeros. For a saved session that means signing in again,
/// which on Instagram risks a checkpoint; for a saved server, an app that can't open. So the bytes are on the disk before the
/// rename. The notification and snooze stores write this way too.
/// </summary>
public static class DurableFile
{
    /// <summary>
    /// Puts <paramref name="bytes"/> at <paramref name="path"/> in place of what is there: written beside it, flushed to the
    /// disk, then renamed over it. A failure is thrown and leaves the old file whole.
    /// </summary>
    /// <param name="temporary">The file written first; <paramref name="path"/> and <c>.tmp</c> unless given, which the next
    /// save writes over if this one fails. A caller that names its own removes it.</param>
    /// <param name="mode">See <see cref="WriteAsync"/>.</param>
    public static async Task ReplaceAsync(string path, byte[] bytes, string? temporary = null, UnixFileMode? mode = null, CancellationToken cancellationToken = default)
    {
        temporary ??= path + ".tmp";
        await WriteAsync(temporary, bytes, mode, cancellationToken).ConfigureAwait(false);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary><see cref="ReplaceAsync"/> for a caller that can't await. It waits on the disk.</summary>
    public static void Replace(string path, byte[] bytes)
    {
        var temporary = path + ".tmp";
        Write(temporary, bytes);
        File.Move(temporary, path, overwrite: true);
    }

    /// <summary>The first half alone, for a caller with a check or retries of its own before the rename: returns once the bytes
    /// of <paramref name="path"/> are on the disk.</summary>
    /// <param name="mode">Off Windows, the mode the file has from its first byte. The file must then be a new one, as one
    /// already there would keep its own.</param>
    public static async Task WriteAsync(string path, byte[] bytes, UnixFileMode? mode = null, CancellationToken cancellationToken = default)
    {
        await using var file = new FileStream(path, Options(mode, FileOptions.Asynchronous));
        await file.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
        // A flush to the device waits on the disk. Off the calling thread, which for a session save can be the interface's.
        await Task.Run(() => file.Flush(flushToDisk: true), CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary><see cref="WriteAsync"/> for a caller that can't await. It waits on the disk.</summary>
    public static void Write(string path, byte[] bytes)
    {
        using var file = new FileStream(path, Options(null, FileOptions.None));
        file.Write(bytes);
        file.Flush(flushToDisk: true);
    }

    private static FileStreamOptions Options(UnixFileMode? mode, FileOptions how)
    {
        var options = new FileStreamOptions
        {
            Mode = mode is null ? FileMode.Create : FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None, Options = FileOptions.WriteThrough | how,
        };
        if (mode is { } own && !OperatingSystem.IsWindows()) options.UnixCreateMode = own;
        return options;
    }
}
