using System.Text.Json;
using CodexMeter.Core;
using Microsoft.Data.Sqlite;

var temp = Directory.CreateTempSubdirectory("CodexMeter-tests-");
var db = Path.Combine(temp.FullName, "usage.sqlite");
var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
var start = now.AddDays(-1);
var sessions = temp.CreateSubdirectory($"sessions/{start:yyyy/MM/dd}");
var archive = temp.CreateSubdirectory("archived_sessions");

try
{
    var main = CreateLog("user");
    File.AppendAllText(main, string.Concat(
        Record(main, start.AddMilliseconds(-1), 90),
        Record(main, start, 1),
        Record(main, start.AddHours(1), 2),
        Record(main, now.AddMilliseconds(-1), 3),
        Forwarded(5), Forwarded(6),
        Line(now.AddMilliseconds(-1), "event_msg", new
        {
            type = "token_count", info = new { last_token_usage = Usage(3), total_token_usage = Usage(96) }
        }),
        Record(main, now, 91)));
    var child = CreateLog("subagent");
    File.AppendAllText(child, Record(child, start.AddMinutes(90), 4));
    var review = CreateLog("guardian_review");
    File.AppendAllText(review, Record(review, now.AddMinutes(-30), 5));
    var cli = CreateLog("user", "codex_cli_rs");
    File.AppendAllText(cli, Record(cli, now.AddHours(-1), 92));

    using (var store = new UsageStore(temp.FullName, db))
    {
        store.Refresh(now);
        var normal = store.Read(now, false);
        Equal("main / desktop only", new Totals(3, 60, 24, 12, 72), normal.Main);
        Equal("child", new Totals(1, 40, 16, 8, 48), normal.Agents);
        Equal("review overlap", new Totals(2, 110, 44, 22, 132), normal.Reviews);
        Equal("reviews off", new Totals(4, 100, 40, 20, 120), normal.Total);
        Equal("default period", UsagePeriod.Last24Hours, normal.Period);
        Equal("default start", start, normal.Start);
        Equal("hour count", 24, normal.Buckets.Length);
        Equal("inclusive start", 1L, normal.Buckets[0]);
        Equal("hour boundary", 2L, normal.Buckets[1]);
        Equal("exclusive end", 1L, normal.Buckets[23]);
        Equal("hourly sum", 4L, normal.Buckets.Sum());
        var all = store.Read(now, true);
        Equal("reviews on", new Totals(6, 210, 84, 42, 252), all.Total);
        Equal("review hours", 3L, all.Buckets[23]);
        // Sliding the window expires the oldest call and admits the one exactly at now.
        Equal("sliding with no new writes", 120L - 12 + 91 * 12, store.Read(now.AddSeconds(1), false).Total.Tokens);

        var line = Record(child, now.AddMinutes(-5), 7);
        File.AppendAllText(child, line[..^8]);
        store.RefreshFile(child, now);
        Equal("partial line", normal.Total, store.Read(now, false).Total);
        File.AppendAllText(child, line[^8..]);
        store.RefreshFile(child, now);
        Equal("completed line", 204L, store.Read(now, false).Total.Tokens);
    }

    File.Move(main, Path.Combine(archive.FullName, Path.GetFileName(main)));
    using (var store = new UsageStore(temp.FullName, db))
    {
        store.Refresh(now);
        store.Refresh(now);
        Equal("restart and archive", 336L, store.Read(now, true).Total.Tokens);
        var header = File.ReadLines(child).First();
        File.WriteAllText(child, header + "\n" + Record(child, now.AddMinutes(-2), 8));
        store.RefreshFile(child, now);
        Equal("truncated file", new Totals(1, 80, 32, 16, 96), store.Read(now, false).Agents);
    }
    CheckPeriods();
    Console.WriteLine("PASS: periods, migration, sources, review deduplication, partial lines, restart, archive, truncation");
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    return 1;
}
finally
{
    SqliteConnection.ClearAllPools();
    temp.Delete(recursive: true);
}

void CheckPeriods()
{
    var home = temp.CreateSubdirectory("periods");
    var logs = home.CreateSubdirectory("sessions");
    var index = Path.Combine(home.FullName, "usage.sqlite");
    var midnight = new DateTimeOffset(DateTime.Today.AddDays(-1));
    var end = midnight.AddHours(12).ToUniversalTime();
    var path = CreateLog("user", folder: logs, since: end.AddDays(-31));
    var reviewPath = CreateLog("guardian_review", folder: logs, since: end.AddDays(-24));
    File.AppendAllText(reviewPath, Record(reviewPath, end.AddDays(-24), 12));
    // A migrated file's modification time may predate the events it contains.
    File.SetLastWriteTimeUtc(reviewPath, end.AddDays(-40).UtcDateTime);

    foreach (int days in new[] { 30, 14, 7 })
    {
        var boundary = end.AddDays(-days);
        File.AppendAllText(path, Record(path, boundary.AddTicks(-1), days + 1) + Record(path, boundary, days));
    }
    File.AppendAllText(path, string.Concat(
        Record(path, midnight.AddTicks(-1), 6), Record(path, midnight, 5), Record(path, midnight.AddTicks(1), 4),
        Record(path, end.AddTicks(-1), 3), Record(path, end, 2)));

    using (var store = new UsageStore(home.FullName, index))
    {
        store.Refresh(end);
        var today = store.Read(end, false, UsagePeriod.Today);
        Equal("local midnight", midnight, today.Start);
        Equal("today includes midnight", 144L, today.Total.Tokens);
        Equal("today hourly sum", 3L, today.Buckets.Sum());
        foreach (var (period, days, tokens) in new[]
        {
            (UsagePeriod.Last7Days, 7, 300L), (UsagePeriod.Last14Days, 14, 564L), (UsagePeriod.Last30Days, 30, 1104L)
        })
        {
            var range = store.Read(end, false, period);
            Equal("selected period", period, range.Period);
            Equal($"{period} start", end.AddDays(-days), range.Start);
            Equal($"{period} total", tokens, range.Total.Tokens);
            Equal($"{period} bucket count", days, range.Buckets.Length);
            Equal($"{period} first day", 1L, range.Buckets[0]);
            Equal($"{period} final day", 4L, range.Buckets[^1]);
            Equal($"{period} bucket sum", range.Total.Calls, range.Buckets.Sum());
        }
        var all = store.Read(end, true, UsagePeriod.Last30Days);
        Equal("30-day reviews on", 1248L, all.Total.Tokens);
        Equal("review on day boundary", 1L, all.Buckets[6]);
        Equal("switch back to 24 hours", 216L, store.Read(end, false).Total.Tokens);
    }

    // V1.0 retained a valid end-of-file cursor even when it discarded events older than 24 hours.
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = index }.ToString()))
    {
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version=0; DELETE FROM events WHERE stamp < $start";
        cmd.Parameters.AddWithValue("$start", end.AddDays(-1).UtcTicks);
        cmd.ExecuteNonQuery();
        cmd.Parameters.Clear();
        cmd.CommandText = "SELECT position FROM files WHERE path=$path";
        cmd.Parameters.AddWithValue("$path", path);
        Equal("V1.0 cursor", new FileInfo(path).Length, (long)cmd.ExecuteScalar()!);
    }
    using (var upgraded = new UsageStore(home.FullName, index))
    {
        upgraded.Refresh(end);
        Equal("V1.0 backfill", 1248L, upgraded.Read(end, true, UsagePeriod.Last30Days).Total.Tokens);
    }
    using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = index }.ToString()))
    {
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        Equal("migration marker", 1L, (long)cmd.ExecuteScalar()!);
    }
    using var restarted = new UsageStore(home.FullName, index);
    restarted.Refresh(end);
    Equal("30-day restart", 1104L, restarted.Read(end, false, UsagePeriod.Last30Days).Total.Tokens);
    Equal("restart and switch", 144L, restarted.Read(end, false, UsagePeriod.Today).Total.Tokens);
    using var compressor = new ZstdSharp.Compressor();
    File.WriteAllBytes(path + ".zst", compressor.Wrap(File.ReadAllBytes(path)).ToArray());
    restarted.Refresh(end);
    Equal("overlapping compressed and active log", 1104L, restarted.Read(end, false, UsagePeriod.Last30Days).Total.Tokens);
    File.Delete(path);
    restarted.Refresh(end);
    Equal("compressed history alone", 1104L, restarted.Read(end, false, UsagePeriod.Last30Days).Total.Tokens);
    Equal("midnight rolls to empty", 0L, restarted.Read(midnight, false, UsagePeriod.Today).Total.Calls);
}

string CreateLog(string kind, string originator = "Codex Desktop", DirectoryInfo? folder = null, DateTimeOffset? since = null)
{
    var id = Guid.NewGuid().ToString();
    var created = (since ?? start).AddMinutes(-1);
    var path = Path.Combine((folder ?? sessions).FullName, $"rollout-{created:yyyy-MM-ddTHH-mm-ss}-{id}.jsonl");
    object source = kind == "user" ? "vscode" : new { subagent = kind };
    File.WriteAllText(path, Line(created, "session_meta", new { id, originator, source, thread_source = kind }));
    return path;
}

static string Record(string path, DateTimeOffset timestamp, int n) =>
    Line(timestamp, "token_usage_record", new
    {
        thread_id = Path.GetFileNameWithoutExtension(path)[^36..], turn_id = $"turn-{n}",
        response_id = $"resp_{n}", usage = Usage(n)
    });

string Forwarded(int n) => Line(now.AddMinutes(-30), "event_msg", new
{
    type = "raw_response_completed", guardian = new { }, response_id = $"resp_{n}", token_usage = Usage(n)
});

static object Usage(int n) => new
{
    input_tokens = 10 * n, cached_input_tokens = 4 * n, output_tokens = 2 * n,
    reasoning_output_tokens = n, total_tokens = 12 * n
};

static string Line(DateTimeOffset timestamp, string type, object payload) =>
    JsonSerializer.Serialize(new { timestamp = timestamp.UtcDateTime, type, payload }) + "\n";

static void Equal<T>(string label, T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"{label}: expected {expected}, got {actual}");
}
