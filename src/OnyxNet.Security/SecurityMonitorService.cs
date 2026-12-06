using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Security;

/// <summary>
/// Runs the rule engine over every connection snapshot, keeps the resulting alerts (deduplicated by key) in memory and in SQLite,
/// and reads the Windows Firewall state every few minutes. It only observes: it never blocks, kills or changes anything.
/// </summary>
public sealed class SecurityMonitorService : BackgroundService, ISecurityMonitor
{
    public static readonly TimeSpan MinEvaluationGap = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FirewallEvery = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan TouchEvery = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan TrustedCacheFor = TimeSpan.FromSeconds(30);

    private readonly IConnectionMonitor _connections;
    private readonly IDeviceMonitor _devices;
    private readonly IFirewallInspector _firewallInspector;
    private readonly ITrustedItemStore _trusted;
    private readonly ISecurityAlertRepository _repo;
    private readonly ILogger<SecurityMonitorService> _log;
    private readonly ISettingsStore? _settings;
    private TimeSpan _retention = TimeSpan.FromDays(SettingKeys.DefaultAlertRetentionDays);
    private volatile int _minRisk = (int)RiskLevel.Low;
    private readonly SecurityRuleEngine _engine = new();

    private readonly object _gate = new();
    private readonly Dictionary<string, SecurityAlert> _alerts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _lastTouched = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _evalLock = new(1, 1);
    private IReadOnlySet<string> _trustedCache = new HashSet<string>();
    private DateTimeOffset _trustedLoaded = DateTimeOffset.MinValue;
    private DateTimeOffset _lastEval = DateTimeOffset.MinValue;
    private IReadOnlyList<SecurityAlert> _sorted = [];
    private FirewallSnapshot? _firewall;
    private bool _loaded;

    public SecurityMonitorService(IConnectionMonitor connections, IDeviceMonitor devices, IFirewallInspector firewall,
        ITrustedItemStore trusted, ISecurityAlertRepository repo, ILogger<SecurityMonitorService> log, ISettingsStore? settings = null)
    {
        _settings = settings;
        _connections = connections;
        _devices = devices;
        _firewallInspector = firewall;
        _trusted = trusted;
        _repo = repo;
        _log = log;
    }

    public IReadOnlyList<SecurityAlert> Alerts => Volatile.Read(ref _sorted);
    public FirewallSnapshot? Firewall => Volatile.Read(ref _firewall);
    public DateTimeOffset? LastEvaluated => _lastEval == DateTimeOffset.MinValue ? null : _lastEval;
    public IReadOnlyList<SecurityRuleInfo> Rules => _engine.Rules;
    public RiskLevel MinimumRisk => (RiskLevel)_minRisk;
    public event EventHandler? AlertsChanged;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        try { await LoadAsync(stoppingToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Could not load stored security alerts"); }

        _connections.SnapshotUpdated += OnSnapshot;
        _devices.ActivityRaised += OnDeviceActivity;
        try
        {
            using var timer = new PeriodicTimer(FirewallEvery);
            do
            {
                await RefreshFirewallAsync(stoppingToken).ConfigureAwait(false);
                if (_connections.Latest is { } latest) await EvaluateAsync(latest, DateTimeOffset.UtcNow, force: true, stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) { }
        finally
        {
            _connections.SnapshotUpdated -= OnSnapshot;
            _devices.ActivityRaised -= OnDeviceActivity;
        }
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (_settings is not null)
        {
            if (int.TryParse(await _settings.GetAsync(SettingKeys.AlertRetentionDays, ct).ConfigureAwait(false), out var days))
                _retention = TimeSpan.FromDays(Math.Clamp(days, SettingKeys.MinRetentionDays, SettingKeys.MaxRetentionDays));
            if (Enum.TryParse<RiskLevel>(await _settings.GetAsync(SettingKeys.MinimumRisk, ct).ConfigureAwait(false), out var min) && Enum.IsDefined(min))
                _minRisk = (int)min;
        }
        await _repo.DeleteOlderThanAsync(now - _retention, ct).ConfigureAwait(false);
        var stored = await _repo.LoadAsync(now - _retention, ct).ConfigureAwait(false);
        lock (_gate)
        {
            foreach (var a in stored) _alerts[a.Finding.Key] = a with { IsActive = false };
            _loaded = true;
            Resort();
        }
        AlertsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnSnapshot(object? sender, ConnectionSnapshot snapshot)
    {
        if (!_loaded || DateTimeOffset.UtcNow - _lastEval < MinEvaluationGap) return;
        _ = Task.Run(async () =>
        {
            try { await EvaluateAsync(snapshot, DateTimeOffset.UtcNow, force: false, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { _log.LogError(ex, "Security evaluation failed"); }
        });
    }

    /// <summary>Runs all rules once. Public so tests can drive it with a fake clock.</summary>
    public async Task EvaluateAsync(ConnectionSnapshot snapshot, DateTimeOffset now, bool force, CancellationToken ct)
    {
        if (!await _evalLock.WaitAsync(force ? 5000 : 0, ct).ConfigureAwait(false)) return;
        try
        {
            if (!force && now - _lastEval < MinEvaluationGap) return;
            _lastEval = now;

            var trusted = await GetTrustedAsync(now, ct).ConfigureAwait(false);
            var min = (RiskLevel)_minRisk;
            var findings = _engine.Evaluate(new SecurityContext(snapshot, trusted, Firewall)).Where(f => f.Risk >= min).ToList();
            await ApplyFindingsAsync(findings, now, ct).ConfigureAwait(false);
        }
        finally { _evalLock.Release(); }
    }

    private async Task ApplyFindingsAsync(IReadOnlyList<SecurityFinding> findings, DateTimeOffset now, CancellationToken ct)
    {
        var changed = false;
        var present = new HashSet<string>(findings.Select(f => f.Key), StringComparer.OrdinalIgnoreCase);

        foreach (var f in findings)
        {
            SecurityAlert? existing;
            lock (_gate) _alerts.TryGetValue(f.Key, out existing);

            if (existing is null)
            {
                var id = await _repo.InsertAsync(f, now, ct).ConfigureAwait(false);
                lock (_gate) _alerts[f.Key] = new SecurityAlert(id, f, now, now, AlertStatus.New, true);
                _lastTouched[f.Key] = now;
                changed = true;
                continue;
            }

            if (!existing.IsActive) changed = true; // condition is back
            var updated = existing with { Finding = f with { }, LastSeen = now, IsActive = true };
            lock (_gate) _alerts[f.Key] = updated;
            if (!_lastTouched.TryGetValue(f.Key, out var t) || now - t >= TouchEvery)
            {
                _lastTouched[f.Key] = now;
                await _repo.TouchAsync(existing.Id, now, ct).ConfigureAwait(false);
            }
        }

        lock (_gate)
        {
            foreach (var key in _alerts.Keys.ToList())
            {
                var a = _alerts[key];
                // Device alerts are event-based and stay "active" until handled; rule alerts go inactive when the condition ends.
                var belowSensitivity = a.Finding.Risk < (RiskLevel)_minRisk;
                if (a.IsActive && (belowSensitivity || (!present.Contains(key) && !a.Finding.Key.StartsWith("DEV001|", StringComparison.Ordinal))))
                {
                    _alerts[key] = a with { IsActive = false };
                    changed = true;
                }
            }
            Resort();
        }
        if (changed) AlertsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnDeviceActivity(object? sender, ActivityEvent e)
    {
        if (e.Kind != ActivityKind.DeviceDiscovered || e.DeviceKey is not { } mac) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var device = _devices.Devices.FirstOrDefault(d => string.Equals(d.MacAddress, mac, StringComparison.OrdinalIgnoreCase));
                if (device is { IsTrusted: true } or { IsThisComputer: true }) return;
                var label = device?.Hostname ?? device?.PrimaryAddress ?? mac;
                var finding = SecurityRuleEngine.NewDevice(mac, label, device?.Vendor, device?.RandomizedMac ?? false, device?.PrimaryAddress);
                if (finding.Risk < (RiskLevel)_minRisk) return;
                await _evalLock.WaitAsync().ConfigureAwait(false);
                try { await ApplyFindingsExtraAsync(finding, e.Timestamp).ConfigureAwait(false); }
                finally { _evalLock.Release(); }
            }
            catch (Exception ex) { _log.LogError(ex, "Could not record the new-device alert"); }
        });
    }

    private async Task ApplyFindingsExtraAsync(SecurityFinding finding, DateTimeOffset now)
    {
        lock (_gate) { if (_alerts.ContainsKey(finding.Key)) return; }
        var id = await _repo.InsertAsync(finding, now, CancellationToken.None).ConfigureAwait(false);
        lock (_gate)
        {
            _alerts[finding.Key] = new SecurityAlert(id, finding, now, now, AlertStatus.New, true);
            Resort();
        }
        AlertsChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task<IReadOnlySet<string>> GetTrustedAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (now - _trustedLoaded < TrustedCacheFor) return _trustedCache;
        var items = await _trusted.ListAsync(TrustedKinds.Process, ct).ConfigureAwait(false);
        _trustedCache = items.Select(i => i.Key.ToLowerInvariant()).ToHashSet();
        _trustedLoaded = now;
        return _trustedCache;
    }

    public async Task RefreshFirewallAsync(CancellationToken ct = default)
    {
        try
        {
            var snap = await _firewallInspector.ReadAsync(ct).ConfigureAwait(false);
            Volatile.Write(ref _firewall, snap);
            AlertsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Firewall state could not be read");
        }
    }

    public async Task SetMinimumRiskAsync(RiskLevel level)
    {
        _minRisk = (int)level;
        if (_settings is not null) await _settings.SetAsync(SettingKeys.MinimumRisk, level.ToString()).ConfigureAwait(false);
        if (_connections.Latest is { } latest) await EvaluateAsync(latest, DateTimeOffset.UtcNow, force: true, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task SetStatusAsync(string alertKey, AlertStatus status)
    {
        SecurityAlert? a;
        lock (_gate) _alerts.TryGetValue(alertKey, out a);
        if (a is null) return;
        await _repo.SetStatusAsync(a.Id, status).ConfigureAwait(false);
        lock (_gate)
        {
            _alerts[alertKey] = a with { Status = status };
            Resort();
        }
        AlertsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task TrustProcessAsync(string trustKey, string? note)
    {
        await _trusted.AddAsync(TrustedKinds.Process, trustKey, note).ConfigureAwait(false);
        _trustedLoaded = DateTimeOffset.MinValue; // pick up the change on the next evaluation
        if (_connections.Latest is { } latest) await EvaluateAsync(latest, DateTimeOffset.UtcNow, force: true, CancellationToken.None).ConfigureAwait(false);
    }

    public async Task ClearHistoryAsync()
    {
        await _repo.ClearAsync().ConfigureAwait(false);
        lock (_gate)
        {
            _alerts.Clear();
            _lastTouched.Clear();
            Resort();
        }
        AlertsChanged?.Invoke(this, EventArgs.Empty);
        if (_connections.Latest is { } latest) await EvaluateAsync(latest, DateTimeOffset.UtcNow, force: true, CancellationToken.None).ConfigureAwait(false);
    }

    private void Resort() =>
        Volatile.Write(ref _sorted, _alerts.Values
            .OrderByDescending(a => a.IsActive)
            .ThenByDescending(a => a.Finding.Risk)
            .ThenByDescending(a => a.LastSeen)
            .ToList());
}
