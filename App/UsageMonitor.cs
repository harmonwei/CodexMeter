using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CodexMeter.Core;

namespace CodexMeter;

// All SQLite work belongs to the background loop. Watcher callbacks only queue paths.
internal sealed class UsageMonitor : IDisposable
{
    private readonly string _home;
    private readonly Action<UsageSnapshot?, string?> _publish;
    private readonly ConcurrentDictionary<string, byte> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _worker;
    private int _rescan = 1;
    private volatile bool _includeReviews;
    private volatile UsagePeriod _period;
    private volatile bool _redraw;

    public UsageMonitor(bool includeReviews, UsagePeriod period, Action<UsageSnapshot?, string?> publish)
    {
        _publish = publish;
        _includeReviews = includeReviews;
        _period = period;
        string? root = Environment.GetEnvironmentVariable("CODEX_HOME");
        _home = !string.IsNullOrWhiteSpace(root) ? Path.GetFullPath(root)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        _worker = Task.Run(RunAsync);
    }

    public void Rescan() => Interlocked.Exchange(ref _rescan, 1);

    public void SelectPeriod(UsagePeriod period)
    {
        _period = period;
        _redraw = true;
    }

    public void IncludeReviews(bool value)
    {
        _includeReviews = value;
        _redraw = true;
    }

    private void SetWatchers()
    {
        foreach (var name in new[] { "sessions", "archived_sessions" })
        {
            string path = Path.Combine(_home, name);
            if (_watchers.TryGetValue(path, out var old))
            {
                if (old.EnableRaisingEvents && Directory.Exists(path)) continue;
                old.Dispose();
                _watchers.Remove(path);
            }
            if (!Directory.Exists(path)) continue;
            var watch = new FileSystemWatcher(path, "*.jsonl*")
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName
            };
            watch.Created += Enqueue;
            watch.Changed += Enqueue;
            watch.Deleted += (_, _) => Rescan();
            watch.Renamed += (_, _) => Rescan();
            watch.Error += (_, _) => Rescan();
            _watchers.Add(path, watch);
            watch.EnableRaisingEvents = true;
        }
    }

    private void Enqueue(object sender, FileSystemEventArgs e) => _pending.TryAdd(e.FullPath, 0);

    private async Task RunAsync()
    {
        var token = _stop.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var store = new UsageStore(_home, Path.Combine(Preferences.Folder, "usage.sqlite"));
                    long nextSweep = 0, nextTick = 0;
                    UsageSnapshot? previous = null;
                    while (!token.IsCancellationRequested)
                    {
                        long tick = Environment.TickCount64;
                        bool sweep = Interlocked.Exchange(ref _rescan, 0) != 0 || tick >= nextSweep;
                        bool redraw = _redraw;
                        _redraw = false;
                        if (sweep)
                        {
                            SetWatchers();
                            store.Refresh(DateTimeOffset.UtcNow);
                            nextSweep = tick + 30_000;
                        }
                        bool dirty = !_pending.IsEmpty;
                        if (dirty)
                        {
                            foreach (var path in _pending.Keys)
                                if (_pending.TryRemove(path, out _))
                                    store.RefreshFile(path, DateTimeOffset.UtcNow);
                        }
                        if (sweep || dirty || redraw || tick >= nextTick)
                        {
                            var snap = store.Read(DateTimeOffset.UtcNow, _includeReviews, _period);
                            if (previous == null || redraw || sweep || snap.Total != previous.Total ||
                                snap.Reviews != previous.Reviews || snap.Agents != previous.Agents ||
                                snap.Warning != previous.Warning ||
                                snap.AsOf.Minute != previous.AsOf.Minute ||
                                snap.Period != previous.Period ||
                                !snap.Buckets.AsSpan().SequenceEqual(previous.Buckets))
                            {
                                _publish(snap, snap.Warning);
                                previous = snap;
                            }
                            nextTick = tick + 1000;
                        }
                        await Task.Delay(200, token).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _publish(null, $"读取用量失败（{ex.GetType().Name}），5 秒后重试");
                    await Task.Delay(5000, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            foreach (var watcher in _watchers.Values) watcher.Dispose();
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _worker.GetAwaiter().GetResult();
        _stop.Dispose();
    }
}
