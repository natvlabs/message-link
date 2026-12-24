// The repository this harness was built from, for the checks that read its files. Every suite reaches it as plain
// `RepositoryRoot()` and `InOrder(...)` (the global using in GlobalUsings.cs).
internal static class Repository
{
    public static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "MessageLink.slnx"))) return folder.FullName;
        throw new DirectoryNotFoundException("Repository root not found.");
    }

    /// <summary>Whether <paramref name="text"/> holds all of <paramref name="parts"/>, the first of each in this order.
    /// One that is missing fails, where comparing two indexes takes its -1 for the earliest and passes.</summary>
    public static bool InOrder(string text, params string[] parts)
    {
        var last = -1;
        foreach (var part in parts)
        {
            var at = text.IndexOf(part, StringComparison.Ordinal);
            if (at <= last) return false;
            last = at;
        }
        return true;
    }
}
