using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using ZstdSharp;

namespace CodexMeter.Core;

public sealed record Totals(long Calls, long Input, long Cached, long Output, long Tokens);

public sealed record UsageSnapshot(DateTimeOffset AsOf, UsagePeriod Period, DateTimeOffset Start,
    Totals Main, Totals Agents, Totals Reviews, Totals Total, long[] Buckets, string? Warning);

/// <summary>Owned by the monitor's single background worker.</summary>
public sealed class UsageStore : IDisposable
{
    private readonly SqliteConnection db;
    private readonly string[] roots;
    private readonly RolloutReader reader = new();
    private readonly HashSet<string> unreadable = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Cursor> cursors = new(StringComparer.OrdinalIgnoreCase);
    private List<Usage>? cachedEvents;
    private string? scanWarning;

    private sealed record Cursor(long Position, long Length, long Modified, byte[] Signature, Source Kind, bool Malformed);

    public UsageStore(string codexHome, string dbPath)
    {
        roots = new[] { "sessions", "archived_sessions" }
            .Select(name => Path.GetFullPath(Path.Combine(codexHome, name))).ToArray();
        if (dbPath != ":memory:") Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dbPath))!);
        db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        try
        {
            db.Open();
            using var setup = db.CreateCommand();
            setup.CommandText = """
                PRAGMA journal_mode=WAL;
                PRAGMA synchronous=NORMAL;
                CREATE TABLE IF NOT EXISTS files(
                    path TEXT COLLATE NOCASE PRIMARY KEY, position INTEGER, length INTEGER, modified INTEGER,
                    signature BLOB, kind INTEGER, malformed INTEGER);
                CREATE TABLE IF NOT EXISTS events(
                    path TEXT COLLATE NOCASE, response TEXT, forwarded INTEGER, stamp INTEGER, kind INTEGER,
                    input INTEGER, cached INTEGER, output INTEGER, tokens INTEGER,
                    PRIMARY KEY(path, response, forwarded));
                CREATE INDEX IF NOT EXISTS by_response ON events(response, forwarded, stamp);
                """;
            setup.ExecuteNonQuery();
            // Version 1.0 kept only the last 24h, even for files with older data before the cursor.
            // Invalidate those derived checkpoints once so long running sessions get backfilled.
            setup.CommandText = "PRAGMA user_version";
            if (Convert.ToInt32(setup.ExecuteScalar()) == 0)
            {
                using var reset = db.BeginTransaction();
                setup.Transaction = reset;
                setup.CommandText = "DELETE FROM events; DELETE FROM files; PRAGMA user_version = 1;";
                setup.ExecuteNonQuery();
                reset.Commit();
            }
            using var load = db.CreateCommand();
            load.CommandText = "SELECT path, position, length, modified, signature, kind, malformed FROM files";
            using var rows = load.ExecuteReader();
            while (rows.Read())
                cursors[rows.GetString(0)] = new Cursor(rows.GetInt64(1), rows.GetInt64(2), rows.GetInt64(3),
                    (byte[])rows[4], (Source)rows.GetInt32(5), rows.GetBoolean(6));
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    public void Dispose() => db.Dispose();

    public void Refresh(DateTimeOffset now)
    {
        scanWarning = null;
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool available = false;
        foreach (string root in roots)
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                available = true;
                foreach (var file in new DirectoryInfo(root).EnumerateFiles("*.jsonl*", SearchOption.AllDirectories))
                {
                    if (!IsLog(file)) continue;
                    // Some subagent logs preserve an older mtime. Only event timestamps bound the window.
                    found.Add(file.FullName);
                    Scan(file, now, verify: false);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                scanWarning = "部分会话目录无法访问，统计可能不完整";
            }
        }
        if (!available) scanWarning = "未找到 Codex 会话目录";
        if (scanWarning != null) return;

        // Wait for a complete directory scan before dropping paths, including moves into archived_sessions.
        unreadable.IntersectWith(found);
        var missing = cursors.Keys.Where(path => !found.Contains(path)).ToArray();
        using var tx = db.BeginTransaction();
        using var remove = db.CreateCommand();
        remove.Transaction = tx;
        remove.CommandText = "DELETE FROM events WHERE path=$p; DELETE FROM files WHERE path=$p";
        var pathParameter = remove.Parameters.Add("$p", SqliteType.Text);
        foreach (var path in missing)
        {
            pathParameter.Value = path;
            remove.ExecuteNonQuery();
        }
        using var purge = db.CreateCommand();
        purge.Transaction = tx;
        purge.CommandText = "DELETE FROM events WHERE stamp < $start";
        purge.Parameters.AddWithValue("$start", now.AddDays(-UsagePeriods.RetentionDays).UtcTicks);
        int purged = purge.ExecuteNonQuery();
        tx.Commit();
        foreach (var path in missing) cursors.Remove(path);
        if (missing.Length != 0 || purged > 0) cachedEvents = null;
    }

    public void RefreshFile(string path, DateTimeOffset now)
    {
        var file = new FileInfo(path);
        if (!IsLog(file) ||
            !roots.Any(root => file.FullName.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
            return;
        if (file.Exists) Scan(file, now, verify: true);
    }

    private static bool IsLog(FileInfo file) =>
        file.Name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ||
        file.Name.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase);

    private void Scan(FileInfo file, DateTimeOffset now, bool verify)
    {
        string path = file.FullName;
        try
        {
            cursors.TryGetValue(path, out var previous);
            long modified = file.LastWriteTimeUtc.Ticks;
            bool unchanged = previous != null && previous.Length == file.Length && previous.Modified == modified;
            bool compressed = file.Extension.Equals(".zst", StringComparison.OrdinalIgnoreCase);
            if (unchanged && (!verify || compressed) && !unreadable.Contains(path)) return;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            long end = stream.Length;
            // A truncate-and-rewrite can grow past the old offset before the watcher wakes up.
            bool resume = !compressed && previous != null && end >= previous.Length &&
                (end > previous.Length || unchanged) &&
                Signature(stream, previous.Position).AsSpan().SequenceEqual(previous.Signature);
            if (resume && unchanged && end == previous!.Length)
            {
                unreadable.Remove(path);
                return;
            }
            using var tx = db.BeginTransaction();
            if (!resume && previous != null)
            {
                using var clear = db.CreateCommand();
                clear.Transaction = tx;
                clear.CommandText = "DELETE FROM events WHERE path=$p";
                clear.Parameters.AddWithValue("$p", path);
                clear.ExecuteNonQuery();
            }
            var kind = resume ? previous!.Kind : Source.Unknown;
            bool malformed = resume && previous!.Malformed;
            stream.Position = resume ? previous!.Position : 0;
            using var insert = db.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT OR IGNORE INTO events(path,response,forwarded,stamp,kind,input,cached,output,tokens)
                VALUES($p,$id,$forwarded,$stamp,$kind,$input,$cached,$output,$tokens)
                """;
            insert.Parameters.AddWithValue("$p", path);
            var id = insert.Parameters.Add("$id", SqliteType.Text);
            var forwarded = insert.Parameters.Add("$forwarded", SqliteType.Integer);
            var stamp = insert.Parameters.Add("$stamp", SqliteType.Integer);
            var category = insert.Parameters.Add("$kind", SqliteType.Integer);
            var input = insert.Parameters.Add("$input", SqliteType.Integer);
            var cached = insert.Parameters.Add("$cached", SqliteType.Integer);
            var output = insert.Parameters.Add("$output", SqliteType.Integer);
            var tokens = insert.Parameters.Add("$tokens", SqliteType.Integer);
            long start = now.AddDays(-UsagePeriods.RetentionDays).UtcTicks;
            bool changed = !resume && previous != null;
            using var decoded = compressed ? new DecompressionStream(stream, leaveOpen: true) : null;
            long position = reader.Read((Stream?)decoded ?? stream, compressed ? null : end, ref kind, ref malformed, (key, copy, usage) =>
            {
                if (usage.Ticks < start) return;
                id.Value = key;
                forwarded.Value = copy;
                stamp.Value = usage.Ticks;
                category.Value = (int)usage.Source;
                input.Value = usage.Input;
                cached.Value = usage.Cached;
                output.Value = usage.Output;
                tokens.Value = usage.Tokens;
                changed |= insert.ExecuteNonQuery() != 0;
            });

            if (compressed) position = end;
            var next = new Cursor(position, end, modified, Signature(stream, position), kind, malformed);
            using var checkpoint = db.CreateCommand();
            checkpoint.Transaction = tx;
            checkpoint.CommandText = "INSERT OR REPLACE INTO files VALUES($p,$offset,$size,$time,$signature,$kind,$bad)";
            checkpoint.Parameters.AddWithValue("$p", path);
            checkpoint.Parameters.AddWithValue("$offset", next.Position);
            checkpoint.Parameters.AddWithValue("$size", next.Length);
            checkpoint.Parameters.AddWithValue("$time", next.Modified);
            checkpoint.Parameters.AddWithValue("$signature", next.Signature);
            checkpoint.Parameters.AddWithValue("$kind", (int)kind);
            checkpoint.Parameters.AddWithValue("$bad", malformed);
            checkpoint.ExecuteNonQuery();
            tx.Commit();
            cursors[path] = next;
            if (changed) cachedEvents = null;
            unreadable.Remove(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ZstdException or InvalidDataException)
        {
            unreadable.Add(path);
        }
    }

    private static byte[] Signature(FileStream stream, long position)
    {
        Span<byte> tail = stackalloc byte[(int)Math.Min(512, position)];
        stream.Position = position - tail.Length;
        stream.ReadExactly(tail);
        return SHA256.HashData(tail);
    }

    private List<Usage> LoadEvents()
    {
        // Review results appear both in the review thread and as a copy in a parent thread.
        // Keep copies on disk so moving or replacing one file cannot invalidate the others.
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT stamp,kind,input,cached,output,tokens FROM events AS e
            WHERE e.rowid = (SELECT rowid FROM events WHERE response=e.response
                             ORDER BY forwarded,stamp,rowid LIMIT 1)
            """;
        using var rows = cmd.ExecuteReader();
        var events = new List<Usage>();
        while (rows.Read())
            events.Add(new Usage(rows.GetInt64(0), (Source)rows.GetInt32(1), rows.GetInt64(2),
                rows.GetInt64(3), rows.GetInt64(4), rows.GetInt64(5)));
        return events;
    }

    public UsageSnapshot Read(DateTimeOffset now, bool includeReviews, UsagePeriod period = UsagePeriod.Last24Hours)
    {
        var sums = new Counter[4];
        var start = period.StartAt(now);
        long width = period.IsHourly() ? TimeSpan.TicksPerHour : TimeSpan.TicksPerDay;
        // Today includes the partial current hour. At midnight retain one empty bucket.
        long[] buckets = new long[Math.Max(1, ((now - start).Ticks + width - 1) / width)];
        foreach (var usage in cachedEvents ??= LoadEvents())
        {
            if (usage.Ticks < start.UtcTicks || usage.Ticks >= now.UtcTicks) continue;
            sums[(int)usage.Source].Add(usage);
            if (!includeReviews && usage.Source == Source.Review) continue;
            sums[3].Add(usage);
            buckets[(usage.Ticks - start.UtcTicks) / width]++;
        }
        string? warning = scanWarning;
        if (unreadable.Count != 0) warning ??= $"{unreadable.Count} 个日志暂时无法读取";
        if (cursors.Values.Any(c => c.Malformed)) warning ??= "部分用量记录格式异常，统计可能不完整";
        return new UsageSnapshot(now, period, start, sums[0].Result, sums[1].Result, sums[2].Result,
            sums[3].Result, buckets, warning);
    }

    private struct Counter
    {
        private long calls, input, cached, output, tokens;
        public void Add(Usage usage)
        {
            calls++;
            input += usage.Input;
            cached += usage.Cached;
            output += usage.Output;
            tokens += usage.Tokens;
        }
        public readonly Totals Result => new(calls, input, cached, output, tokens);
    }
}
