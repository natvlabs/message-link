using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using MessageLink.Core.Services;

namespace MessageLink.Storage;

public sealed class VideoSession
{
    internal VideoSession(string account) => Account = account;
    public string Account { get; }
    public Guid Id { get; } = Guid.NewGuid();
    internal CancellationTokenSource Lifetime { get; } = new();
    public CancellationToken Ended => Lifetime.Token;
}

// A video is published and evicted as a unit. The server's protector authenticates each part independently,
// including its owner, position, total length and the write it belongs to. SQLite holds no clear media or names.
public sealed class VideoDiskCache(string path, IStateProtector protector, long capacity = 2L * 1024 * 1024 * 1024, TimeProvider? time = null,
    Func<string, long?>? available = null)
{
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private const int Chunk = 1024 * 1024, Limit = 100 * Chunk;
    public const int AheadLimit = 25 * Chunk;
    private readonly SemaphoreSlim writes = new(1);
    private readonly SemaphoreSlim clears = new(1);
    private readonly Dictionary<string, VideoSession> sessions = [];
    private string? clearing;

    public VideoSession Session(string account)
    {
        lock (sessions)
        {
            if (clearing == "" || clearing == account) throw new OperationCanceledException();
            if (!sessions.TryGetValue(account, out var session)) sessions[account] = session = new(account);
            session.Ended.ThrowIfCancellationRequested();
            return session;
        }
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private SqliteConnection Open(bool create = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false, ForeignKeys = true }.ToString());
        try
        {
            db.Open();
            if (!create) return db;
            using var command = db.CreateCommand();
            command.CommandText = """
                PRAGMA auto_vacuum=FULL;
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                PRAGMA wal_autocheckpoint=0;
                CREATE TABLE IF NOT EXISTS videos(
                    id TEXT PRIMARY KEY, account TEXT NOT NULL, stamp TEXT NOT NULL, total INTEGER NOT NULL,
                    size INTEGER NOT NULL, accessed INTEGER NOT NULL, expires INTEGER NOT NULL);
                CREATE INDEX IF NOT EXISTS recent ON videos(accessed);
                CREATE TABLE IF NOT EXISTS parts(
                    id TEXT REFERENCES videos(id) ON DELETE CASCADE, number INTEGER, payload BLOB NOT NULL,
                    PRIMARY KEY(id, number));
                """;
            command.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    // One total for the server. Charge attempts before asking the helper, even if the
    // connection drops or the server stops. Clearing cached media leaves the total alone.
    public async Task<bool> ReserveAheadAsync(long bytes, CancellationToken token)
    {
        if (bytes is <= 0 or > AheadLimit) return false;
        await writes.WaitAsync(token);
        try
        {
            var folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
            if ((available ?? FreeSpace)(folder) is not long free || free < 1024L * Chunk + bytes) return false;
            using var db = Open(create: true);
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                PRAGMA synchronous=FULL;
                CREATE TABLE IF NOT EXISTS video_budget(
                    singleton INTEGER PRIMARY KEY CHECK(singleton=1), day INTEGER NOT NULL, used INTEGER NOT NULL);
                """;
            cmd.ExecuteNonQuery();
            cmd.CommandText = """
                INSERT INTO video_budget VALUES(1,$day,$bytes)
                ON CONFLICT(singleton) DO UPDATE SET
                    day=$day, used=CASE WHEN day<$day THEN $bytes ELSE used+$bytes END
                WHERE day<$day OR (day=$day AND used BETWEEN 0 AND $limit-$bytes);
                """;
            cmd.Parameters.AddWithValue("$day", DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime).DayNumber);
            cmd.Parameters.AddWithValue("$bytes", bytes);
            cmd.Parameters.AddWithValue("$limit", 500 * Chunk);
            token.ThrowIfCancellationRequested();
            return cmd.ExecuteNonQuery() == 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException) { return false; }
        finally { writes.Release(); }
    }

    // Ask about the cache folder itself, including a mounted volume below a drive root.
    private static long? FreeSpace(string folder)
    {
        if (!OperatingSystem.IsWindows()) return new DriveInfo(folder).AvailableFreeSpace;
        return GetDiskFreeSpaceExW(folder, out var bytes, out _, out _) ? bytes : null;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetDiskFreeSpaceExW(string path, out long available, out long total, out long free);

    private static byte[] Header(string id, string stamp, int total, int number) =>
        Encoding.ASCII.GetBytes(FormattableString.Invariant($"video-1/{id}/{stamp}/{total}/{number}/"));

    public async Task<bool> WriteAsync(string account, string profile, string key, byte[] data, CancellationToken token)
    {
        if (data.Length is 0 or > Limit || data.Length > capacity) return false;
        var id = Hash(account + "\n" + profile + "\n" + key);
        var stamp = Guid.NewGuid().ToString("N");
        await writes.WaitAsync(token);
        try
        {
            using var db = Open(create: true);
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            var now = clock.GetUtcNow();
            cmd.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$expires", now.AddDays(30).ToUnixTimeSeconds());
            cmd.CommandText = """
                DELETE FROM videos WHERE expires <= $now;
                INSERT OR REPLACE INTO videos VALUES($id,$account,$stamp,$total,0,(SELECT COALESCE(MAX(accessed),0)+1 FROM videos),$expires)
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.Parameters.AddWithValue("$account", Hash(account));
            cmd.Parameters.AddWithValue("$stamp", stamp);
            cmd.Parameters.AddWithValue("$total", data.Length);
            cmd.ExecuteNonQuery();
            long size = 0;
            cmd.CommandText = "INSERT INTO parts VALUES($id,$number,$payload)";
            var number = cmd.Parameters.Add("$number", SqliteType.Integer);
            var payload = cmd.Parameters.Add("$payload", SqliteType.Blob);
            for (var start = 0; start < data.Length; start += Chunk)
            {
                token.ThrowIfCancellationRequested();
                var header = Header(id, stamp, data.Length, start / Chunk);
                var plain = new byte[header.Length + Math.Min(Chunk, data.Length - start)];
                header.CopyTo(plain, 0);
                data.AsSpan(start, plain.Length - header.Length).CopyTo(plain.AsSpan(header.Length));
                // Removal can roll back immediately even if the OS is still sealing this part.
                var encrypted = await protector.ProtectAsync(plain).WaitAsync(token);
                size += encrypted.Length;
                if (size > capacity) return false;
                number.Value = start / Chunk;
                payload.Value = encrypted;
                cmd.ExecuteNonQuery();
            }
            ApplyTouches(db, tx);
            cmd.CommandText = """
                UPDATE videos SET size=$size, accessed=(SELECT MAX(accessed)+1 FROM videos) WHERE id=$id;
                DELETE FROM videos WHERE id IN
                    (SELECT id FROM (SELECT id, SUM(size) OVER (ORDER BY accessed DESC) AS used FROM videos) WHERE used>$capacity);
                """;
            cmd.Parameters.AddWithValue("$size", size);
            cmd.Parameters.AddWithValue("$capacity", capacity);
            cmd.ExecuteNonQuery();
            token.ThrowIfCancellationRequested();
            tx.Commit();
            MediaDiskCache.Fold(db);
            return true;
        }
        finally { writes.Release(); }
    }

    // A damaged or incomplete copy is a miss. Even at EOF, authenticate the length against the final part.
    public async Task<MediaRange?> ReadAsync(string account, string profile, string key, long offset, int count, CancellationToken token)
    {
        if (!File.Exists(path) || offset < 0 || count < 1) return null;
        try
        {
            var id = Hash(account + "\n" + profile + "\n" + key);
            using var db = Open();
            using var cmd = db.CreateCommand();
            var now = clock.GetUtcNow();
            cmd.CommandText = "SELECT stamp,total,accessed < (SELECT MAX(accessed) FROM videos),expires FROM videos WHERE id=$id AND expires>$now";
            cmd.Parameters.AddWithValue("$now", now.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$id", id);
            using var row = cmd.ExecuteReader();
            if (!row.Read()) return null;
            var stamp = row.GetString(0);
            var total = row.GetInt32(1);
            var touch = row.GetBoolean(2) || row.GetInt64(3) < now.AddDays(29).ToUnixTimeSeconds();
            row.Close();
            if (total is <= 0 or > Limit || !Guid.TryParseExact(stamp, "N", out _)) return null;
            var start = (int)Math.Min(offset, total);
            var bytes = new byte[Math.Min(count, total - start)];
            cmd.CommandText = """
                SELECT payload FROM parts JOIN videos USING(id)
                WHERE id=$id AND stamp=$stamp AND number=$number AND length(payload)<=$max
                """;
            cmd.Parameters.AddWithValue("$stamp", stamp);
            cmd.Parameters.AddWithValue("$max", Chunk * 2);
            var number = cmd.Parameters.Add("$number", SqliteType.Integer);
            for (var pos = Math.Min(start, total - 1) / Chunk * Chunk; pos < start + bytes.Length; pos += Chunk)
            {
                token.ThrowIfCancellationRequested();
                number.Value = pos / Chunk;
                if (cmd.ExecuteScalar() is not byte[] encrypted) return null;
                var plain = await protector.UnprotectAsync(encrypted);
                var header = Header(id, stamp, total, pos / Chunk);
                if (plain.Length != header.Length + Math.Min(Chunk, total - pos) || !plain.AsSpan().StartsWith(header)) return null;
                var from = Math.Max(start, pos);
                var until = Math.Min(start + bytes.Length, pos + Chunk);
                plain.AsSpan(header.Length + from - pos, until - from).CopyTo(bytes.AsSpan(from - start));
            }
            token.ThrowIfCancellationRequested();
            if (touch || writes.CurrentCount == 0) NoteRead(id, stamp);
            return new(bytes, total);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }
    }

    // A hit never waits for a video being protected. The writer accounts for intervening reads before
    // eviction. A mark arriving after that point (or during a failed write) gets its own turn.
    private readonly OrderedDictionary<string, string> pending = new();
    private void NoteRead(string id, string stamp)
    {
        lock (pending)
        {
            var start = pending.Count == 0;
            pending.Remove(id);
            pending.Add(id, stamp);
            if (!start) return;
        }
        _ = FlushAsync();
    }

    private async Task FlushAsync()
    {
        await writes.WaitAsync();
        try
        {
            lock (pending) if (pending.Count == 0) return;
            using var db = Open();
            ApplyTouches(db, null);
        }
        catch { lock (pending) pending.Clear(); } // A missed mark only ages the video.
        finally { writes.Release(); }
    }

    private void ApplyTouches(SqliteConnection db, SqliteTransaction? tx)
    {
        KeyValuePair<string, string>[] marks;
        lock (pending) { marks = [.. pending]; pending.Clear(); }
        if (marks.Length == 0) return;
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE videos SET accessed=(SELECT MAX(accessed)+1 FROM videos), expires=$expires WHERE id=$id AND stamp=$stamp";
        cmd.Parameters.AddWithValue("$expires", clock.GetUtcNow().AddDays(30).ToUnixTimeSeconds());
        var id = cmd.Parameters.Add("$id", SqliteType.Text);
        var stamp = cmd.Parameters.Add("$stamp", SqliteType.Text);
        foreach (var mark in marks)
        {
            id.Value = mark.Key;
            stamp.Value = mark.Value;
            cmd.ExecuteNonQuery();
        }
    }

    public async Task<(int Entries, long Bytes)> ClearAsync(string? account = null)
    {
        // Stop downloads and connection-local copies before waiting for a writer.
        await clears.WaitAsync();
        try
        {
            VideoSession[] retiring;
            lock (sessions)
            {
                clearing = account ?? "";
                if (account is not null && !sessions.ContainsKey(account)) sessions[account] = new(account);
                retiring = [.. sessions.Values.Where(s => account is null || s.Account == account)];
            }
            foreach (var session in retiring) await session.Lifetime.CancelAsync();
            var result = await DeleteAsync(account);
            lock (sessions) foreach (var session in retiring) sessions.Remove(session.Account);
            return result;
        }
        finally
        {
            lock (sessions) clearing = null;
            clears.Release();
        }
    }

    private async Task<(int Entries, long Bytes)> DeleteAsync(string? account)
    {
        await writes.WaitAsync();
        try
        {
            if (!File.Exists(path)) return (0, 0);
            using var db = Open(create: true);
            using var tx = db.BeginTransaction();
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM videos WHERE $account IS NULL OR account=$account RETURNING size";
            cmd.Parameters.AddWithValue("$account", account is null ? DBNull.Value : Hash(account));
            int entries = 0;
            long bytes = 0;
            using var rows = cmd.ExecuteReader();
            while (rows.Read()) { entries++; bytes += rows.GetInt64(0); }
            rows.Close();
            tx.Commit();
            MediaDiskCache.Fold(db);
            return (entries, bytes);
        }
        finally { writes.Release(); }
    }
}
