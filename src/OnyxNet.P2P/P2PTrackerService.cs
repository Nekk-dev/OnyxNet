using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.P2P;

/// <summary>
/// Watches the network endpoints of one program chosen by the user. TCP peers come from the Windows connection table, UDP peers and
/// byte counts from the kernel network trace (administrator only). It reports only what this computer observed, never identifies
/// people, never reads payloads and never tries to see behind a relay or VPN. Sessions are saved locally and can be deleted.
/// </summary>
public sealed class P2PTrackerService : BackgroundService, IP2PTracker
{
    public static readonly TimeSpan ActiveWindow = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan AutoEndAfter = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CheckpointEvery = TimeSpan.FromSeconds(30);
    private const int MaxEndpoints = 2000;

    private readonly IConnectionMonitor _connections;
    private readonly IProcessTrafficMonitor _trace;
    private readonly IProcessInfoProvider _processes;
    private readonly IRunningProcessLister _lister;
    private readonly IGameSessionRepository _repo;
    private readonly ISettingsStore _settings;
    private readonly ILogger<P2PTrackerService> _log;

    private readonly object _gate = new();
    private readonly Dictionary<string, Ep> _eps = new(StringComparer.Ordinal);
    private readonly Dictionary<int, bool> _pidMatch = new();
    private readonly SemaphoreSlim _persist = new(1, 1);
    private P2PTarget? _target;
    private DateTimeOffset? _startedAt;
    private long? _sessionId;
    private DateTimeOffset _lastCheckpoint;
    private DateTimeOffset? _notRunningSince;
    private DateTimeOffset _lastRunningCheck;
    private bool _targetRunning = true;
    private int _openUdp;
    private string? _notice;
    private bool _sawTrace;
    private IReadOnlyList<P2PEndpoint> _snapshot = [];

    private sealed class Ep
    {
        public required TransportProtocol Protocol;
        public required IPAddress Address;
        public required int Port;
        public int Pid;
        public DateTimeOffset First, Last;
        public DateTimeOffset LastTable;
        public long Down, Up;
        public bool FromTable, FromTrace;
    }

    public P2PTrackerService(IConnectionMonitor connections, IProcessTrafficMonitor trace, IProcessInfoProvider processes,
        IRunningProcessLister lister, IGameSessionRepository repo, ISettingsStore settings, ILogger<P2PTrackerService> log)
    {
        _connections = connections;
        _trace = trace;
        _processes = processes;
        _lister = lister;
        _repo = repo;
        _settings = settings;
        _log = log;
    }

    public P2PTrackerState State { get { lock (_gate) return _target is null ? P2PTrackerState.Idle : P2PTrackerState.Tracking; } }
    public P2PTarget? Target { get { lock (_gate) return _target; } }
    public DateTimeOffset? StartedAt { get { lock (_gate) return _startedAt; } }
    public IReadOnlyList<P2PEndpoint> Endpoints => Volatile.Read(ref _snapshot);
    public bool NetworkTraceAvailable => _trace.State == ProcessTrafficState.Running;
    public string? Notice { get { lock (_gate) return _notice; } }
    public int OpenUdpSockets { get { lock (_gate) return _openUdp; } }
    public bool TargetRunning { get { lock (_gate) return _targetRunning; } }
    public event EventHandler? Updated;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        try { await ApplyRetentionAsync(stoppingToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Could not apply the game session retention"); }

        _trace.FlowObserved += OnFlowEvent;
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                try { await TickAsync(DateTimeOffset.UtcNow, stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { _log.LogError(ex, "P2P tracker cycle failed"); }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            _trace.FlowObserved -= OnFlowEvent;
            try { await StopAsync().ConfigureAwait(false); } catch (Exception ex) { _log.LogWarning(ex, "Could not save the running game session"); }
        }
    }

    private async Task ApplyRetentionAsync(CancellationToken ct)
    {
        var days = SettingKeys.DefaultP2PRetentionDays;
        if (int.TryParse(await _settings.GetAsync(SettingKeys.P2PRetentionDays, ct).ConfigureAwait(false), out var v))
            days = Math.Clamp(v, SettingKeys.MinRetentionDays, SettingKeys.MaxRetentionDays);
        await _repo.DeleteOlderThanAsync(DateTimeOffset.UtcNow.AddDays(-days), ct).ConfigureAwait(false);
    }

    public IReadOnlyList<RunningProgram> GetRunningPrograms()
    {
        var snap = _connections.Latest;
        if (snap is null) return [];
        return snap.Entries
            .Where(e => e.Process.ProcessId > 4 && !string.IsNullOrWhiteSpace(e.Process.Name))
            .GroupBy(e => e.Process.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new RunningProgram(
                g.Key,
                g.Select(e => e.Process.ExecutablePath).FirstOrDefault(p => p is not null),
                g.Select(e => e.Process.ProcessId).Distinct().Count(),
                g.Count(e => !e.Connection.IsListening)))
            .Where(p => p.ConnectionCount > 0)
            .OrderByDescending(p => p.ConnectionCount)
            .ThenBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public void Start(P2PTarget target)
    {
        lock (_gate)
        {
            if (_target is not null) return;
            _eps.Clear();
            _pidMatch.Clear();
            _target = target;
            _startedAt = DateTimeOffset.UtcNow;
            _sessionId = null;
            _lastCheckpoint = DateTimeOffset.UtcNow;
            _notRunningSince = null;
            _targetRunning = true;
            _lastRunningCheck = DateTimeOffset.MinValue;
            _openUdp = 0;
            _sawTrace = false;
            _notice = null;
            _snapshot = [];
        }
        Updated?.Invoke(this, EventArgs.Empty);
    }

    public async Task<P2PSession?> StopAsync()
    {
        P2PSession? session;
        List<StoredEndpoint> stored;
        lock (_gate)
        {
            if (_target is null) return null;
            var now = DateTimeOffset.UtcNow;
            (session, stored) = BuildSession(now, ended: true);
            _target = null;
            _startedAt = null;
            _notice = null;
            _snapshot = [];
            _eps.Clear();
            _pidMatch.Clear();
        }
        Updated?.Invoke(this, EventArgs.Empty);
        return await SaveAsync(session, stored).ConfigureAwait(false);
    }

    private (P2PSession Session, List<StoredEndpoint> Endpoints) BuildSession(DateTimeOffset now, bool ended)
    {
        // Caller holds _gate.
        var list = Classify(now);
        var session = new P2PSession(
            _sessionId ?? 0, _target!.ProcessName, _target.ExecutablePath, _startedAt!.Value, ended ? now : null,
            list.Count,
            list.Count(e => e.Protocol == TransportProtocol.Tcp),
            list.Count(e => e.Protocol == TransportProtocol.Udp),
            list.Count(e => e.Classification.Class == EndpointClass.PossibleDirectP2P),
            list.Sum(e => e.BytesDown), list.Sum(e => e.BytesUp), _sawTrace);
        var stored = list.Select(e => new StoredEndpoint(
            e.Protocol.ToString().ToUpperInvariant(), e.RemoteAddress, e.RemotePort, e.FirstSeen, e.LastSeen, e.BytesDown, e.BytesUp,
            EndpointClassifier.ClassText(e.Classification.Class), e.Classification.Confidence)).ToList();
        return (session, stored);
    }

    private async Task<P2PSession?> SaveAsync(P2PSession session, List<StoredEndpoint> endpoints)
    {
        await _persist.WaitAsync().ConfigureAwait(false);
        try
        {
            long id;
            lock (_gate) id = session.Id != 0 ? session.Id : _sessionId ?? 0;
            if (id == 0)
            {
                id = await _repo.InsertAsync(session).ConfigureAwait(false);
                lock (_gate) { if (_startedAt == session.StartedAt) _sessionId = id; }
            }
            session = session with { Id = id };
            await _repo.UpdateAsync(session, endpoints).ConfigureAwait(false);
            return session;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Could not save the game session");
            lock (_gate) { if (_target is not null) _notice = "The session could not be saved to the local database."; }
            return session;
        }
        finally { _persist.Release(); }
    }

    private void OnFlowEvent(NetworkFlow f) => OnFlow(f, DateTimeOffset.UtcNow);

    /// <summary>Handles one packet observation from the network trace. Public so tests can drive it.</summary>
    public void OnFlow(NetworkFlow f, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_target is null) return;
            if (!_pidMatch.TryGetValue(f.ProcessId, out var match))
            {
                match = MatchesTarget(_processes.Resolve(f.ProcessId));
                _pidMatch[f.ProcessId] = match;
            }
            if (!match) return;

            var ep = GetOrAdd(f.Protocol, f.RemoteAddress, f.RemotePort, f.ProcessId, now);
            if (ep is null) return;
            ep.Last = now;
            ep.FromTrace = true;
            _sawTrace = true;
            if (f.IsSend) ep.Up += f.Bytes; else ep.Down += f.Bytes;
        }
    }

    private bool MatchesTarget(ProcessDetails p) =>
        _target is not null
        && (string.Equals(p.Name, _target.ProcessName, StringComparison.OrdinalIgnoreCase)
            || (_target.ExecutablePath is not null && string.Equals(p.ExecutablePath, _target.ExecutablePath, StringComparison.OrdinalIgnoreCase)));

    private Ep? GetOrAdd(TransportProtocol proto, IPAddress addr, int port, int pid, DateTimeOffset now)
    {
        if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
        var key = $"{(proto == TransportProtocol.Tcp ? 'T' : 'U')}|{addr}|{port}";
        if (_eps.TryGetValue(key, out var ep)) { ep.Pid = pid; return ep; }
        if (_eps.Count >= MaxEndpoints)
        {
            // Drop the longest-idle endpoint so a program that scans thousands of peers cannot grow memory without bound.
            var oldest = _eps.MinBy(p => p.Value.Last);
            _eps.Remove(oldest.Key);
        }
        ep = new Ep { Protocol = proto, Address = addr, Port = port, Pid = pid, First = now, Last = now };
        _eps[key] = ep;
        return ep;
    }

    /// <summary>One cycle: reads the connection table, classifies, publishes and saves a checkpoint. Public for tests.</summary>
    public async Task TickAsync(DateTimeOffset now, CancellationToken ct)
    {
        (P2PSession Session, List<StoredEndpoint> Endpoints)? checkpoint = null;
        var autoEnd = false;
        lock (_gate)
        {
            if (_target is null) return;

            var snap = _connections.Latest;
            var udp = 0;
            if (snap is not null)
            {
                foreach (var e in snap.Entries)
                {
                    if (!MatchesTarget(e.Process)) continue;
                    var c = e.Connection;
                    if (c.Protocol == TransportProtocol.Udp) { udp++; continue; }
                    if (c.RemoteAddress is null || c.IsListening) continue;
                    if (IPAddress.IsLoopback(c.RemoteAddress) || c.RemoteAddress.Equals(IPAddress.Any) || c.RemoteAddress.Equals(IPAddress.IPv6Any)) continue;
                    if (c.State is TcpConnectionState.TimeWait or TcpConnectionState.Closed or TcpConnectionState.DeleteTcb) continue;
                    var ep = GetOrAdd(c.Protocol, c.RemoteAddress, c.RemotePort, c.ProcessId, now);
                    if (ep is null) continue;
                    ep.FromTable = true;
                    ep.LastTable = now;
                    ep.Last = now;
                }
                _openUdp = udp;
            }

            if (now - _lastRunningCheck >= TimeSpan.FromSeconds(5))
            {
                _lastRunningCheck = now;
                _targetRunning = _lister.FindByName(_target.ProcessName).Count > 0;
                _notRunningSince = _targetRunning ? null : _notRunningSince ?? now;
            }
            if (_notRunningSince is { } since && now - since >= AutoEndAfter) autoEnd = true;

            _notice = BuildNotice();
            _snapshot = Classify(now);

            if (!autoEnd && now - _lastCheckpoint >= CheckpointEvery)
            {
                _lastCheckpoint = now;
                checkpoint = BuildSession(now, ended: false);
            }
        }

        Updated?.Invoke(this, EventArgs.Empty);
        if (autoEnd) { await StopAsync().ConfigureAwait(false); return; }
        if (checkpoint is { } cp) await SaveAsync(cp.Session, cp.Endpoints).ConfigureAwait(false);
    }

    private string? BuildNotice()
    {
        if (_target is null) return null;
        if (!_targetRunning)
            return $"{_target.ProcessName} is not running. Tracking ends by itself if it stays closed for {AutoEndAfter.TotalMinutes:0} minutes.";
        if (!NetworkTraceAvailable)
            return "Without administrator rights only TCP connections can be seen. Most games send their peer-to-peer data over UDP, and Windows lists no remote address for UDP sockets. "
                 + (_openUdp > 0 ? $"{_openUdp} UDP socket(s) of this program are open, but their peers are not visible." : "");
        return null;
    }

    private List<P2PEndpoint> Classify(DateTimeOffset now)
    {
        // Caller holds _gate.
        var peers = _eps.Values.Count(e => now - e.Last <= TimeSpan.FromSeconds(30) && e.Down > 0 && e.Up > 0 && EndpointClassifier.IsPeerLikeUdp(Evidence(e, now, 0)));
        var list = new List<P2PEndpoint>(_eps.Count);
        foreach (var e in _eps.Values)
        {
            var evidence = Evidence(e, now, peers);
            var cls = EndpointClassifier.Classify(evidence);
            var active = now - e.Last <= ActiveWindow;
            list.Add(new P2PEndpoint(
                e.Protocol, e.Address.ToString(), e.Port, e.Pid, e.First, e.Last, active,
                e.Down, e.Up, e.FromTrace, IpClassifier.IsLocalOrPrivate(e.Address),
                e.FromTable && e.FromTrace ? EndpointSource.Both : e.FromTrace ? EndpointSource.NetworkTrace : EndpointSource.ConnectionTable,
                cls));
        }
        return list
            .OrderByDescending(e => e.Active)
            .ThenByDescending(e => e.BytesDown + e.BytesUp)
            .ThenByDescending(e => e.LastSeen)
            .ToList();
    }

    private static EndpointEvidence Evidence(Ep e, DateTimeOffset now, int peers) =>
        new(e.Protocol, e.Address, e.Port, e.Down, e.Up, e.Last - e.First, peers);
}
