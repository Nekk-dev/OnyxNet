using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Traffic;

/// <summary>
/// Measures adapter throughput once per second from Windows interface counters (no administrator rights needed),
/// keeps a short in-memory history for live charts and stores per-minute byte totals in SQLite.
/// This measures traffic per adapter, never per application.
/// </summary>
public sealed class TrafficMonitorService : BackgroundService, ITrafficMonitor
{
    public const int HistorySeconds = 300;
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan PruneEvery = TimeSpan.FromHours(1);

    private readonly IInterfaceCounterReader _reader;
    private readonly ITrafficRepository _repo;
    private readonly ISettingsStore _settings;
    private readonly ILogger<TrafficMonitorService> _log;

    private readonly object _gate = new();
    private readonly TrafficCalculator _calculator;
    private readonly Queue<(double Down, double Up)> _recent = new();
    private readonly Dictionary<(DateTimeOffset Minute, string Adapter), (long Down, long Up)> _pending = new();
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;
    private TrafficSnapshot? _latest;

    public TrafficMonitorService(IInterfaceCounterReader reader, ITrafficRepository repo, ISettingsStore settings, ILogger<TrafficMonitorService> log)
    {
        _reader = reader;
        _repo = repo;
        _settings = settings;
        _log = log;
        _calculator = new TrafficCalculator(DateTimeOffset.UtcNow);
    }

    public TrafficSnapshot? Latest => Volatile.Read(ref _latest);
    public int HistoryCapacity => HistorySeconds;
    public event EventHandler<TrafficSnapshot>? SnapshotUpdated;

    public IReadOnlyList<(double Down, double Up)> RecentRates
    {
        get { lock (_gate) return _recent.ToArray(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using var timer = new PeriodicTimer(Tick);
        try
        {
            do
            {
                try { await SampleAsync(DateTimeOffset.UtcNow, stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { _log.LogError(ex, "Traffic sampling failed"); }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) { }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        try { await FlushAsync(CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { _log.LogWarning(ex, "Could not save traffic history on shutdown"); }
    }

    /// <summary>One measurement cycle. Public so tests can drive it with a fake clock.</summary>
    public async Task SampleAsync(DateTimeOffset now, CancellationToken ct)
    {
        TrafficUpdate? update;
        try
        {
            update = _calculator.Update(_reader.Read(), now);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Interface counters could not be read");
            Publish(new TrafficSnapshot(now, false, ex.Message, 0, 0, 0, 0, now, []));
            return;
        }

        if (update is null) return; // first reading only sets the baseline

        List<TrafficBucket>? completed = null;
        lock (_gate)
        {
            _recent.Enqueue((update.Snapshot.DownloadBytesPerSecond, update.Snapshot.UploadBytesPerSecond));
            while (_recent.Count > HistorySeconds) _recent.Dequeue();

            var minute = Minute(now);
            foreach (var d in update.Deltas)
            {
                _names[d.AdapterId] = d.AdapterName;
                var key = (minute, d.AdapterId);
                _pending.TryGetValue(key, out var cur);
                _pending[key] = (cur.Down + d.BytesDown, cur.Up + d.BytesUp);
            }

            // Minutes that are over can be written; the open minute stays in memory.
            var old = _pending.Keys.Where(k => k.Minute < minute).ToList();
            if (old.Count > 0)
            {
                completed = [];
                foreach (var k in old)
                {
                    var v = _pending[k];
                    completed.Add(new TrafficBucket(k.Minute, k.Adapter, v.Down, v.Up, _names.GetValueOrDefault(k.Adapter)));
                    _pending.Remove(k);
                }
            }
        }

        Publish(update.Snapshot);

        if (completed is not null) await SaveAsync(completed, ct).ConfigureAwait(false);
        if (now - _lastPrune >= PruneEvery) await PruneAsync(now, ct).ConfigureAwait(false);
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        List<TrafficBucket> all;
        lock (_gate)
        {
            all = _pending.Select(p => new TrafficBucket(p.Key.Minute, p.Key.Adapter, p.Value.Down, p.Value.Up, _names.GetValueOrDefault(p.Key.Adapter))).ToList();
            _pending.Clear();
        }
        if (all.Count > 0) await SaveAsync(all, ct).ConfigureAwait(false);
    }

    private async Task SaveAsync(List<TrafficBucket> buckets, CancellationToken ct)
    {
        try { await _repo.AddAsync(buckets, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Could not save {Count} traffic buckets", buckets.Count);
        }
    }

    private async Task PruneAsync(DateTimeOffset now, CancellationToken ct)
    {
        _lastPrune = now;
        try
        {
            var days = SettingKeys.DefaultTrafficRetentionDays;
            if (int.TryParse(await _settings.GetAsync(SettingKeys.TrafficRetentionDays, ct).ConfigureAwait(false), out var d))
                days = Math.Clamp(d, SettingKeys.MinTrafficRetentionDays, SettingKeys.MaxTrafficRetentionDays);
            var removed = await _repo.DeleteOlderThanAsync(now.AddDays(-days), ct).ConfigureAwait(false);
            if (removed > 0) _log.LogInformation("Removed {Count} traffic records older than {Days} days", removed, days);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Traffic history cleanup failed");
        }
    }

    private void Publish(TrafficSnapshot snapshot)
    {
        Volatile.Write(ref _latest, snapshot);
        SnapshotUpdated?.Invoke(this, snapshot);
    }

    private static DateTimeOffset Minute(DateTimeOffset t)
    {
        var u = t.ToUniversalTime();
        return new DateTimeOffset(u.Year, u.Month, u.Day, u.Hour, u.Minute, 0, TimeSpan.Zero);
    }
}
