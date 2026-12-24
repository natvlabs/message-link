using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using MessageLink.Presentation.Services;
using MessageLink.Protocol;
using MessageLink.Server;

// The server's record of refused sends is filed under refused:, so that "outbox" means only a client's sends on their
// way. A file an earlier build left under the older name is renamed once, in place. Scratch folders only.
internal static class RefusedRenameChecks
{
    private const string Identity = "local:unpaired";
    private static string Profile => NotificationIdentity.ProfileOf(Identity)!;

    public static async Task RunAsync()
    {
        Names();
        await ServerFileAsync();
    }

    // The two names, and the digest unchanged between them.
    private static void Names()
    {
        var key = SharedCategories.Refused.KeyOf(Profile, "op-1");
        var older = SharedCategories.KeyOf(Profile, SharedCategories.RefusedBefore, "op-1");
        Check(older == "outbox:" + key["refused:".Length..]);
        // The category is the one it was, with the version that brought it; the older name is no category.
        Check(SharedCategories.Match(key, Profile) is { Category: "refused", HostOwned: true, Since: ProtocolVersion.ServerScheduled } && SharedCategories.Match(older, Profile) is null);
        // The in-process app's own whole-list row shares the prefix and is still no part of it.
        Check(SharedCategories.Match(SharedCategories.Refused.KeyOf(Profile, SharedCategories.Refused.LegacyRow!), Profile) is null);
        Console.WriteLine("PASS The refused sends are filed under refused: with the digest their older name, outbox:, had, and the older name is no category");
    }

    // A shared.db with refused sends under the older name: its rows, tombstones included, take the new name when the
    // store first opens it, with the same revs; a second run renames nothing; a later write under the older name (a
    // rolled-back build) replaces the renamed row; and the count --reset-space makes sees them under either name.
    private static async Task ServerFileAsync()
    {
        using var first = new Root();
        var lines = new List<string>();
        var store = New(first, lines);
        var live = SharedCategories.Refused.KeyOf(Profile, "op-live");
        var gone = SharedCategories.Refused.KeyOf(Profile, "op-gone");
        await store.WriteOwnBatchAsync([(live, "{\"OperationId\":\"op-live\"}"u8.ToArray()), (gone, "{}"u8.ToArray())]);
        await store.WriteOwnBatchAsync([(gone, null)]);
        var revs = Revs(first.Shared);
        Check(revs.Count == 2);
        // Filed under the older name.
        Raw(first.Shared, "UPDATE rows SET key = 'outbox:' || substr(key, 9) WHERE key >= 'refused:' AND key < 'refused;'");
        Check(SharedStateStore.LiveSends(first.Path) is (0, 1), "the count missed a send filed under the older name");

        // Copied, since this process has already renamed the first file.
        using var second = new Root();
        SqliteConnection.ClearAllPools();
        File.Copy(first.Shared, second.Shared);
        var reopened = New(second, lines);
        Check((await reopened.LiveRowsWithRevAsync(SharedCategories.Refused.Prefix)).Single() is var row && row.Key == live && row.Rev == revs[live], "the live row was not renamed with its rev");
        Check((await reopened.LiveRowsWithRevAsync(SharedCategories.RefusedBefore + ":")).Count == 0);
        Check(Revs(second.Shared).OrderBy(pair => pair.Key).SequenceEqual(revs.OrderBy(pair => pair.Key)), "the rows, tombstone included, did not keep their keys' new names and revs");
        Check(lines.Count(line => line == "shared store renamed refused n=2") == 1, string.Join(" | ", lines));
        Check(SharedStateStore.LiveSends(second.Path) is (0, 1));

        // Twice: nothing left to rename. A rolled-back build that wrote the older name again is the later write, and
        // replaces the renamed row.
        SqliteConnection.ClearAllPools();
        using (var connection = Open(second.Shared))
        {
            SharedStateStore.RenameRefused(connection, lines.Add);
            Check(lines.Count(line => line.StartsWith("shared store renamed", StringComparison.Ordinal)) == 1, "a second run renamed again");
        }
        Raw(second.Shared, $"INSERT INTO rows(key, payload, rev, deleted, size, since, updated) VALUES('{Older(live)}', X'00', 99, 0, 1, {ProtocolVersion.ServerScheduled}, 1)");
        using (var connection = Open(second.Shared)) SharedStateStore.RenameRefused(connection, lines.Add);
        Check(Revs(second.Shared)[live] == 99 && Revs(second.Shared).Count == 2, "the later write under the older name was lost");
        SqliteConnection.ClearAllPools();
        Console.WriteLine("PASS A shared.db with the refused sends under outbox: is renamed once when the store opens it, tombstones and revs kept; a second run does nothing, a later row under the older name wins, and --reset-space counts both names");
    }

    // A refused send's key as an earlier build filed it.
    private static string Older(string key) => SharedCategories.RefusedBefore + key[SharedCategories.Refused.Category.Length..];

    private static SharedStateStore New(Root root, List<string> lines)
    {
        var store = new SharedStateStore(root.Shared, new StateImportChecks.Protector(), line => { lock (lines) lines.Add(line); });
        store.AttachSpace(null, new StateImportChecks.Live(Identity));
        return store;
    }

    private static SqliteConnection Open(string file)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static void Raw(string file, string sql)
    {
        using var connection = Open(file);
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    // Every row's key (as it would be named now) and rev, tombstones included.
    private static Dictionary<string, long> Revs(string file)
    {
        using var connection = Open(file);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, rev FROM rows";
        using var reader = command.ExecuteReader();
        var revs = new Dictionary<string, long>(StringComparer.Ordinal);
        while (reader.Read())
        {
            var key = reader.GetString(0);
            if (key.StartsWith(SharedCategories.RefusedBefore + ":", StringComparison.Ordinal)) key = SharedCategories.Refused.Category + key[SharedCategories.RefusedBefore.Length..];
            revs[key] = reader.GetInt64(1);
        }
        return revs;
    }

    private sealed class Root : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "messages-refused-" + Guid.NewGuid().ToString("N"));
        public Root() => Directory.CreateDirectory(System.IO.Path.Combine(Path, "Server"));
        public string Shared => System.IO.Path.Combine(Path, "Server", SharedStateStore.FileName);
        public void Dispose() { SqliteConnection.ClearAllPools(); try { Directory.Delete(Path, true); } catch (IOException) { } }
    }

    private static void Check(bool value, string? what = null, [CallerLineNumber] int line = 0)
    {
        if (!value) throw new Exception($"Assertion failed at RefusedRenameChecks.cs:{line}{(what is null ? "" : " " + what)}");
    }
}
