using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Traffic;

/// <summary>
/// Per-application bandwidth from kernel network events. It runs only when ONYXNET itself runs as administrator (Windows
/// refuses the kernel trace to standard users) and says so otherwise: it never estimates or guesses per-application numbers.
/// Only byte counts per process are kept, never addresses or content.
/// </summary>
public sealed class ProcessTrafficMonitor : BackgroundService, IProcessTrafficMonitor
{
    private const int MaxRows = 100;
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(1);

    private readonly IAppStatusService _status;
    private readonly IProcessInfoProvider _processes;
    private readonly ITrafficRepository _repo;
    private readonly Func<INetworkByteSource> _sourceFactory;
    private readonly ILogger<ProcessTrafficMonitor> _log;

    private readonly object _gate = new();
    private readonly Dictionary<int, (long Down, long Up)> _window = new();
    private readonly Dictionary<int, Entry> _entries = new();
    private readonly Dictionary<(DateTimeOffset Minute, string Name), (long Down, long Up)> _pending = new();
    private INetworkByteSource? _source;
    private DateTimeOffset _lastSample;
    private IReadOnlyList<ProcessTraffic> _current = [];
    private ProcessTrafficState _state = ProcessTrafficState.Stopped;
    private string? _detail;

    private sealed class Entry
    {
        public required string Name;
        public string? Path;
        public long SessionDown, SessionUp;
        public double RateDown, RateUp;
    }

    public ProcessTrafficMonitor(IAppStatusService status, IProcessInfoProvider processes, ITrafficRepository repo,
        Func<INetworkByteSource> sourceFactory, ILogger<ProcessTrafficMonitor> log)
    {
        _status = status;
        _processes = processes;
        _repo = repo;
        _sourceFactory = sourceFactory;
        _log = log;
    }

    public ProcessTrafficState State { get { lock (_gate) return _state; } }
    public string? Detail { get { lock (_gate) return _detail; } }
    public IReadOnlyList<ProcessTraffic> Current => Volatile.Read(ref _current);
    public event EventHandler? Updated;
    public event Action<NetworkFlow>? FlowObserved;

    private void SetState(ProcessTrafficState state, string? detail = null)
    {
        lock (_gate) { _state = state; _detail = detail; }
        Updated?.Invoke(this, EventArgs.Empty);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        if (_status.Privilege != PrivilegeLevel.Administrator)
        {
            SetState(ProcessTrafficState.RequiresAdministrator,
                "Windows only allows the kernel network trace for administrators. ONYXNET runs as a standard user, so per-application traffic is off.");
            return;
        }

        SetState(ProcessTrafficState.Starting);
        try
        {
            var source = _sourceFactory();
            source.BytesTransferred += OnBytes;
            source.FlowObserved += f => FlowObserved?.Invoke(f);
            source.Start();
            _source = source;
            _lastSample = DateTimeOffset.UtcNow;
            SetState(ProcessTrafficState.Running);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Per-application traffic could not be started");
            SetState(ProcessTrafficState.Failed, ex.Message.Length > 0 ? ex.Message : ex.GetType().Name);
            return;
        }

        try
        {
            using var timer = new PeriodicTimer(Tick);
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try { await SampleAsync(DateTimeOffset.UtcNow, stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { _log.LogError(ex, "Per-application traffic sampling failed"); }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            try { _source?.Dispose(); } catch (Exception ex) { _log.LogDebug(ex, "Trace session shutdown"); }
            SetState(ProcessTrafficState.Stopped);
            try { await FlushAsync(CancellationToken.None).ConfigureAwait(false); } catch (Exception ex) { _log.LogWarning(ex, "Could not save per-application traffic"); }
        }
    }

    /// <summary>Entry point for byte events (called from the trace thread).</summary>
    public void OnBytes(NetworkBytes b)
    {
        lock (_gate)
        {
            _window.TryGetValue(b.ProcessId, out var cur);
            _window[b.ProcessId] = b.IsSend ? (cur.Down, cur.Up + b.Bytes) : (cur.Down + b.Bytes, cur.Up);
        }
    }

    /// <summary>One measurement cycle. Public so tests can drive it with a fake clock.</summary>
    public async Task SampleAsync(DateTimeOffset now, CancellationToken ct)
    {
        Dictionary<int, (long Down, long Up)> window;
        double elapsed;
        lock (_gate)
        {
            window = new Dictionary<int, (long, long)>(_window);
            _window.Clear();
            elapsed = _lastSample == default ? 1 : Math.Max(0.001, (now - _lastSample).TotalSeconds);
            _lastSample = now;
        }

        List<TrafficBucket>? completed = null;
        lock (_gate)
        {
            foreach (var e in _entries.Values) { e.RateDown = 0; e.RateUp = 0; }

            var minute = Minute(now);
            foreach (var (pid, bytes) in window)
            {
                if (!_entries.TryGetValue(pid, out var entry))
                {
                    var info = _processes.Resolve(pid);
                    entry = new Entry { Name = info.Name, Path = info.ExecutablePath };
                    _entries[pid] = entry;
                }
                entry.SessionDown += bytes.Down;
                entry.SessionUp += bytes.Up;
                entry.RateDown = bytes.Down / elapsed;
                entry.RateUp = bytes.Up / elapsed;

                var key = (minute, entry.Name.ToLowerInvariant());
                _pending.TryGetValue(key, out var cur);
                _pending[key] = (cur.Down + bytes.Down, cur.Up + bytes.Up);
            }

            var old = _pending.Keys.Where(k => k.Minute < minute).ToList();
            if (old.Count > 0)
            {
                completed = [];
                foreach (var k in old)
                {
                    completed.Add(new TrafficBucket(k.Minute, k.Name, _pending[k].Down, _pending[k].Up, k.Name, "process"));
                    _pending.Remove(k);
                }
            }

            _current = _entries
                .Select(p => new ProcessTraffic(p.Key, p.Value.Name, p.Value.Path, p.Value.RateDown, p.Value.RateUp, p.Value.SessionDown, p.Value.SessionUp))
                .OrderByDescending(p => p.DownloadBytesPerSecond + p.UploadBytesPerSecond)
                .ThenByDescending(p => p.SessionBytesDown + p.SessionBytesUp)
                .Take(MaxRows)
                .ToList();
        }

        Updated?.Invoke(this, EventArgs.Empty);
        if (completed is not null) await SaveAsync(completed, ct).ConfigureAwait(false);
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        List<TrafficBucket> all;
        lock (_gate)
        {
            all = _pending.Select(p => new TrafficBucket(p.Key.Minute, p.Key.Name, p.Value.Down, p.Value.Up, p.Key.Name, "process")).ToList();
            _pending.Clear();
        }
        if (all.Count > 0) await SaveAsync(all, ct).ConfigureAwait(false);
    }

    private async Task SaveAsync(List<TrafficBucket> buckets, CancellationToken ct)
    {
        try { await _repo.AddAsync(buckets, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Could not save {Count} per-application buckets", buckets.Count); }
    }

    private static DateTimeOffset Minute(DateTimeOffset t)
    {
        var u = t.ToUniversalTime();
        return new DateTimeOffset(u.Year, u.Month, u.Day, u.Hour, u.Minute, 0, TimeSpan.Zero);
    }
}
