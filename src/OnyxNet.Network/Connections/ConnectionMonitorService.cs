using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Network.Connections;

/// <summary>
/// Single background loop that polls the OS connection tables. One timer for the whole app (no thread per
/// connection). Each cycle is diffed against the previous one to record first-observed times and to raise
/// activity events. The loop never throws: failures are logged and surfaced through engine/app status.
/// </summary>
public sealed class ConnectionMonitorService : BackgroundService, IConnectionMonitor
{
    private const int MaxTrackedFirstSeen = 50_000;

    private readonly IConnectionTableReader _reader;
    private readonly IProcessInfoProvider _processes;
    private readonly IAppStatusService _status;
    private readonly ILogger<ConnectionMonitorService> _log;
    private readonly SemaphoreSlim _cycleLock = new(1, 1);
    private readonly Dictionary<string, DateTimeOffset> _firstSeen = new();
    private readonly HashSet<int> _pidsSeenWithNetwork = new();
    private readonly HashSet<string> _knownListeners = new();
    private bool _firstCycleDone;
    private volatile bool _paused;
    private TimeSpan _interval = TimeSpan.FromMilliseconds(SettingKeys.DefaultRefreshIntervalMs);
    private CancellationTokenSource _wake = new();

    public ConnectionMonitorService(
        IConnectionTableReader reader, IProcessInfoProvider processes, IAppStatusService status,
        ILogger<ConnectionMonitorService> log)
    {
        _reader = reader;
        _processes = processes;
        _status = status;
        _log = log;
    }

    public ConnectionSnapshot? Latest { get; private set; }
    public EngineState EngineState { get; private set; } = EngineState.Stopped;
    public bool IsPaused => _paused;

    public TimeSpan Interval
    {
        get => _interval;
        set
        {
            var ms = Math.Clamp((int)value.TotalMilliseconds, SettingKeys.MinRefreshIntervalMs, SettingKeys.MaxRefreshIntervalMs);
            _interval = TimeSpan.FromMilliseconds(ms);
            // Wake the loop so the new interval applies immediately.
            try { _wake.Cancel(); } catch (ObjectDisposedException) { }
        }
    }

    public event EventHandler<ConnectionSnapshot>? SnapshotUpdated;
    public event EventHandler<ActivityEvent>? ActivityRaised;
    public event EventHandler? StateChanged;

    public void Pause()
    {
        _paused = true;
        SetEngine(EngineState.Paused);
        _status.SetState(AppState.Paused);
    }

    public void Resume()
    {
        _paused = false;
        SetEngine(EngineState.Running);
        _status.SetState(AppState.Monitoring);
        try { _wake.Cancel(); } catch (ObjectDisposedException) { }
    }

    public async Task RefreshNowAsync(CancellationToken cancellationToken = default)
        => await RunCycleAsync(cancellationToken).ConfigureAwait(false);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        SetEngine(EngineState.Starting);
        // Yield so host startup is never blocked by the first (synchronous) table read.
        await Task.Yield();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!_paused)
                    await RunCycleAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Connection monitoring cycle failed");
                SetEngine(EngineState.Faulted);
                _status.SetState(AppState.Error, ex.Message);
            }

            try
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _wake.Token);
                await Task.Delay(_interval, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                // Woken by an interval change, pause/resume, or manual refresh: swap in a fresh wake source.
                var old = Interlocked.Exchange(ref _wake, new CancellationTokenSource());
                old.Dispose();
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        SetEngine(EngineState.Stopped);
    }

    private async Task RunCycleAsync(CancellationToken ct)
    {
        await _cycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // The native calls are synchronous; run them off the caller's thread.
            var snapshot = await Task.Run(() => BuildSnapshot(), ct).ConfigureAwait(false);
            Latest = snapshot;

            if (snapshot.Error is not null && !snapshot.TcpAvailable && !snapshot.UdpAvailable)
            {
                SetEngine(EngineState.Faulted);
                _status.SetState(AppState.Error, snapshot.Error);
            }
            else if (snapshot.Error is not null && snapshot.Error.Contains("access denied", StringComparison.OrdinalIgnoreCase))
            {
                SetEngine(EngineState.Running);
                _status.SetState(AppState.LimitedPermissions, snapshot.Error);
            }
            else if (!_paused)
            {
                SetEngine(EngineState.Running);
                _status.SetState(AppState.Monitoring);
            }

            SnapshotUpdated?.Invoke(this, snapshot);
        }
        finally
        {
            _cycleLock.Release();
        }
    }

    private ConnectionSnapshot BuildSnapshot()
    {
        var now = DateTimeOffset.Now;
        var table = _reader.Read();

        var entries = new List<ConnectionEntry>(table.Records.Count);
        var live = new HashSet<string>(table.Records.Count);
        var livePids = new HashSet<int>();
        var activity = new List<ActivityEvent>();

        foreach (var rec in table.Records)
        {
            var key = rec.Key;
            live.Add(key);
            livePids.Add(rec.ProcessId);

            var isNew = !_firstSeen.TryGetValue(key, out var first);
            if (isNew)
            {
                first = now;
                _firstSeen[key] = now;
            }

            var proc = _processes.Resolve(rec.ProcessId);
            entries.Add(new ConnectionEntry(rec, proc, first));

            // Do not flood the feed with the initial population on startup.
            if (_firstCycleDone && isNew)
                activity.AddRange(DescribeNew(rec, proc, now));
            else if (!_firstCycleDone && rec.IsListening)
                _knownListeners.Add($"{rec.Protocol}|{rec.LocalPort}|{rec.ProcessId}");

            if (rec.Protocol == TransportProtocol.Tcp && rec.RemoteAddress is not null)
                _pidsSeenWithNetwork.Add(rec.ProcessId);
        }

        // Forget entries that disappeared; bound memory in case of very large tables.
        if (_firstSeen.Count > live.Count)
            foreach (var gone in _firstSeen.Keys.Where(k => !live.Contains(k)).ToList())
                _firstSeen.Remove(gone);
        if (_firstSeen.Count > MaxTrackedFirstSeen) _firstSeen.Clear();

        _pidsSeenWithNetwork.IntersectWith(livePids);
        _processes.Prune(livePids);
        _firstCycleDone = true;

        foreach (var ev in activity.Take(50)) ActivityRaised?.Invoke(this, ev);

        return new ConnectionSnapshot(now, entries, table.TcpAvailable, table.UdpAvailable, table.Error);
    }

    private IEnumerable<ActivityEvent> DescribeNew(ConnectionRecord rec, ProcessDetails proc, DateTimeOffset now)
    {
        if (rec.IsListening)
        {
            var lk = $"{rec.Protocol}|{rec.LocalPort}|{rec.ProcessId}";
            if (_knownListeners.Add(lk))
                yield return new ActivityEvent(now, ActivityKind.ListeningPortDetected,
                    $"{proc.Name} (PID {proc.ProcessId}) started listening on TCP port {rec.LocalPort}.", rec.Key);
        }
        else if (rec.IsEstablished && rec.RemoteAddress is not null)
        {
            if (!_pidsSeenWithNetwork.Contains(rec.ProcessId))
                yield return new ActivityEvent(now, ActivityKind.ProcessStartedNetworkActivity,
                    $"{proc.Name} (PID {proc.ProcessId}) started network communication.", rec.Key);
            yield return new ActivityEvent(now, ActivityKind.ConnectionEstablished,
                $"{proc.Name} (PID {proc.ProcessId}) connected to {rec.RemoteAddress}:{rec.RemotePort} over TCP.", rec.Key);
        }
    }

    private void SetEngine(EngineState state)
    {
        if (EngineState == state) return;
        EngineState = state;
        _status.SetEngine(state);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public override void Dispose()
    {
        _wake.Dispose();
        _cycleLock.Dispose();
        base.Dispose();
    }
}
