using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;
using OnyxNet.Network.Ports;
using OnyxNet.Security;
using OnyxNet.Storage;
using OnyxNet.Storage.Repositories;
using OnyxNet.Traffic;

namespace OnyxNet.Tests;

internal static class SecurityFixtures
{
    public static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    public static ConnectionEntry Listener(string name, string path, int port, string local = "0.0.0.0", int pid = 100) =>
        new(new ConnectionRecord(TransportProtocol.Tcp, IPAddress.Parse(local), port, null, 0, TcpConnectionState.Listen, pid),
            new ProcessDetails(pid, name, path, false), Now);

    public static ConnectionEntry Established(string name, string path, string remote, int remotePort, int localPort = 50000, int pid = 200) =>
        new(new ConnectionRecord(TransportProtocol.Tcp, IPAddress.Parse("192.168.1.5"), localPort, IPAddress.Parse(remote), remotePort, TcpConnectionState.Established, pid),
            new ProcessDetails(pid, name, path, false), Now);

    public static ConnectionSnapshot Snapshot(params ConnectionEntry[] entries) => new(Now, entries, true, true, null);

    public static SecurityContext Ctx(ConnectionSnapshot s, FirewallSnapshot? fw = null, params string[] trusted) =>
        new(s, trusted.Select(t => t.ToLowerInvariant()).ToHashSet(), fw);

    public static FirewallSnapshot Firewall(bool domain = true, bool priv = true, bool pub = true, params FirewallRuleInfo[] allow) =>
        new(true, null, [new("Domain", domain), new("Private", priv), new("Public", pub)], allow);
}

public class SecurityRuleEngineTests
{
    private static SecurityRuleEngine Engine() => new();

    [Fact]
    public void Quiet_system_produces_no_findings()
    {
        var s = SecurityFixtures.Snapshot(
            SecurityFixtures.Listener("svchost", @"C:\Windows\System32\svchost.exe", 135),
            SecurityFixtures.Established("chrome", @"C:\Program Files\Google\Chrome\chrome.exe", "142.250.1.1", 443));
        Assert.Empty(Engine().Evaluate(SecurityFixtures.Ctx(s, SecurityFixtures.Firewall())));
    }

    [Theory]
    [InlineData(false, true, true, "FW001|Domain", RiskLevel.Medium)]
    [InlineData(true, false, true, "FW001|Private", RiskLevel.Medium)]
    [InlineData(true, true, false, "FW001|Public", RiskLevel.High)]
    public void Disabled_firewall_profile_is_reported_with_the_right_risk(bool domain, bool priv, bool pub, string key, RiskLevel risk)
    {
        var f = Assert.Single(Engine().Evaluate(SecurityFixtures.Ctx(SecurityFixtures.Snapshot(), SecurityFixtures.Firewall(domain, priv, pub))));
        Assert.Equal(key, f.Key);
        Assert.Equal(risk, f.Risk);
        Assert.False(string.IsNullOrWhiteSpace(f.Why));
        Assert.False(string.IsNullOrWhiteSpace(f.Recommendation));
    }

    [Fact]
    public void Unknown_firewall_state_never_creates_a_firewall_alert()
    {
        var unavailable = new FirewallSnapshot(false, "no access", [], []);
        Assert.Empty(Engine().Evaluate(SecurityFixtures.Ctx(SecurityFixtures.Snapshot(), unavailable)));
        Assert.Empty(Engine().Evaluate(SecurityFixtures.Ctx(SecurityFixtures.Snapshot(), null)));
    }

    [Fact]
    public void Telnet_listener_is_high_with_an_allow_rule_and_lower_without_one()
    {
        var s = SecurityFixtures.Snapshot(SecurityFixtures.Listener("telnetd", @"C:\tools\telnetd.exe", 23));

        var withoutRule = Assert.Single(Engine().Evaluate(SecurityFixtures.Ctx(s, SecurityFixtures.Firewall())));
        Assert.Equal("PORT001", withoutRule.RuleId);
        Assert.Equal(RiskLevel.Medium, withoutRule.Risk);
        Assert.Contains("No inbound", withoutRule.Evidence);

        var rule = new FirewallRuleInfo("Telnet", null, "TCP", "23", "All");
        var withRule = Assert.Single(Engine().Evaluate(SecurityFixtures.Ctx(s, SecurityFixtures.Firewall(allow: rule))));
        Assert.Equal(RiskLevel.High, withRule.Risk);
        Assert.Contains("allow rule matches", withRule.Evidence);
    }

    [Fact]
    public void Loopback_only_listener_is_not_reported_as_exposed()
    {
        var s = SecurityFixtures.Snapshot(SecurityFixtures.Listener("mysqld", @"C:\mysql\mysqld.exe", 3306, local: "127.0.0.1"));
        Assert.Empty(Engine().Evaluate(SecurityFixtures.Ctx(s, SecurityFixtures.Firewall())));
    }

    [Fact]
    public void Ipv4_and_ipv6_listener_of_the_same_program_give_one_alert()
    {
        var v6 = new ConnectionEntry(new ConnectionRecord(TransportProtocol.Tcp, IPAddress.IPv6Any, 3389, null, 0, TcpConnectionState.Listen, 7),
            new ProcessDetails(7, "svchost", @"C:\Windows\System32\svchost.exe", false), SecurityFixtures.Now);
        var s = SecurityFixtures.Snapshot(SecurityFixtures.Listener("svchost", @"C:\Windows\System32\svchost.exe", 3389, pid: 7), v6);
        Assert.Single(Engine().Evaluate(SecurityFixtures.Ctx(s, SecurityFixtures.Firewall())));
    }

    [Fact]
    public void Trusted_processes_are_skipped_by_path_or_by_name()
    {
        var s = SecurityFixtures.Snapshot(
            SecurityFixtures.Listener("vncserver", @"C:\Tools\vnc.exe", 5900),
            SecurityFixtures.Established("odd", @"C:\Users\a\Downloads\odd.exe", "8.8.8.8", 443));

        Assert.Equal(2, Engine().Evaluate(SecurityFixtures.Ctx(s, SecurityFixtures.Firewall())).Count);
        Assert.Empty(Engine().Evaluate(SecurityFixtures.Ctx(s, SecurityFixtures.Firewall(), @"c:\tools\vnc.exe", "odd")));
    }

    [Fact]
    public void Cleartext_protocols_to_public_hosts_are_reported_but_private_hosts_are_not()
    {
        var s = SecurityFixtures.Snapshot(
            SecurityFixtures.Established("putty", @"C:\putty.exe", "203.0.113.9", 23),
            SecurityFixtures.Established("ftpclient", @"C:\ftp.exe", "192.168.1.20", 21, localPort: 50001, pid: 201),
            SecurityFixtures.Established("mail", @"C:\mail.exe", "198.51.100.2", 143, localPort: 50002, pid: 202));

        var findings = Engine().Evaluate(SecurityFixtures.Ctx(s, SecurityFixtures.Firewall()));
        Assert.Equal(2, findings.Count);
        Assert.Equal(RiskLevel.Medium, findings.Single(f => f.RemotePort == 23).Risk);
        Assert.Equal(RiskLevel.Low, findings.Single(f => f.RemotePort == 143).Risk);
    }

    [Theory]
    [InlineData(@"C:\Users\Sam\AppData\Local\Temp\x\setup.exe", true)]
    [InlineData(@"C:\Users\Sam\Downloads\tool.exe", true)]
    [InlineData(@"C:\Users\Public\a.exe", true)]
    [InlineData(@"C:\Program Files\App\app.exe", false)]
    [InlineData(@"C:\Users\Sam\AppData\Local\Programs\App\app.exe", false)]
    public void Programs_running_from_unusual_folders_with_internet_connections_are_reported(string path, bool expected)
    {
        var s = SecurityFixtures.Snapshot(SecurityFixtures.Established("app", path, "8.8.4.4", 443));
        var findings = Engine().Evaluate(SecurityFixtures.Ctx(s, SecurityFixtures.Firewall()));
        Assert.Equal(expected, findings.Any(f => f.RuleId == "PROC001"));
    }

    [Fact]
    public void Unusual_folder_without_an_internet_connection_is_not_reported()
    {
        var s = SecurityFixtures.Snapshot(SecurityFixtures.Established("app", @"C:\Users\Sam\Downloads\tool.exe", "192.168.1.9", 443));
        Assert.Empty(Engine().Evaluate(SecurityFixtures.Ctx(s, SecurityFixtures.Firewall())));
    }

    [Fact]
    public void Fan_out_needs_the_full_threshold_of_distinct_public_hosts()
    {
        ConnectionEntry[] Many(int n) => Enumerable.Range(0, n)
            .Select(i => SecurityFixtures.Established("torrent", @"C:\Program Files\t\t.exe", $"203.0.{i / 250}.{i % 250 + 1}", 6881, localPort: 40000 + i))
            .ToArray();

        var below = SecurityFixtures.Snapshot(Many(SecurityRuleEngine.FanOutThreshold - 1));
        Assert.DoesNotContain(Engine().Evaluate(SecurityFixtures.Ctx(below, SecurityFixtures.Firewall())), f => f.RuleId == "CONN002");

        var at = SecurityFixtures.Snapshot(Many(SecurityRuleEngine.FanOutThreshold));
        var f = Assert.Single(Engine().Evaluate(SecurityFixtures.Ctx(at, SecurityFixtures.Firewall())));
        Assert.Equal(RiskLevel.Low, f.Risk);
    }

    [Fact]
    public void New_listening_ports_are_only_reported_after_the_first_baseline_snapshot()
    {
        var engine = Engine();
        var first = SecurityFixtures.Snapshot(SecurityFixtures.Listener("svc", @"C:\svc.exe", 8000));
        Assert.Empty(engine.Evaluate(SecurityFixtures.Ctx(first, SecurityFixtures.Firewall())));

        var second = SecurityFixtures.Snapshot(
            SecurityFixtures.Listener("svc", @"C:\svc.exe", 8000),
            SecurityFixtures.Listener("newapp", @"C:\Program Files\n\n.exe", 9999, pid: 300));
        var f = Assert.Single(engine.Evaluate(SecurityFixtures.Ctx(second, SecurityFixtures.Firewall())));
        Assert.Equal("PORT002", f.RuleId);
        Assert.Equal(RiskLevel.Low, f.Risk);
    }

    [Fact]
    public void Every_rule_that_can_fire_is_listed_for_the_user()
    {
        var ids = Engine().Rules.Select(r => r.Id).ToHashSet();
        foreach (var id in new[] { "FW001", "PORT001", "PORT002", "CONN001", "PROC001", "CONN002", "DEV001" }) Assert.Contains(id, ids);
    }

    [Fact]
    public void New_device_finding_explains_randomized_addresses()
    {
        var f = SecurityRuleEngine.NewDevice("AA:BB:CC:DD:EE:FF", "Phone", null, true, "192.168.1.44");
        Assert.Equal("DEV001|AA:BB:CC:DD:EE:FF", f.Key);
        Assert.Contains("randomized", f.Evidence);
        Assert.Equal(RiskLevel.Low, f.Risk);
    }
}

public class SecurityAlertRepositoryTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"onyxnet-sec-{Guid.NewGuid():N}.db");
    private readonly SecurityAlertRepository _repo;

    public SecurityAlertRepositoryTests()
    {
        var db = new Database(_path, NullLogger<Database>.Instance);
        db.Initialize();
        _repo = new SecurityAlertRepository(db);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) File.Delete(f);
    }

    private static SecurityFinding Finding(string key = "K1") => new(key, "PORT001", RiskLevel.Medium, "Exposure", "Title", "Why", "Evidence", "Do this",
        "proc", 12, @"C:\p.exe", "8.8.8.8", 443, "TCP", "conn", null, @"c:\p.exe");

    [Fact]
    public async Task Alerts_round_trip_with_all_explanation_fields()
    {
        var t = SecurityFixtures.Now;
        var id = await _repo.InsertAsync(Finding(), t);
        var loaded = Assert.Single(await _repo.LoadAsync(t.AddDays(-1)));

        Assert.Equal(id, loaded.Id);
        Assert.Equal(AlertStatus.New, loaded.Status);
        Assert.Equal(RiskLevel.Medium, loaded.Finding.Risk);
        Assert.Equal(("Why", "Evidence", "Do this"), (loaded.Finding.Why, loaded.Finding.Evidence, loaded.Finding.Recommendation));
        Assert.Equal(("proc", 12, 443), (loaded.Finding.ProcessName, loaded.Finding.Pid, loaded.Finding.RemotePort));
        Assert.Equal(@"c:\p.exe", loaded.Finding.TrustKey);
    }

    [Fact]
    public async Task Same_key_never_creates_a_second_row()
    {
        var a = await _repo.InsertAsync(Finding(), SecurityFixtures.Now);
        var b = await _repo.InsertAsync(Finding(), SecurityFixtures.Now.AddMinutes(5));
        Assert.Equal(a, b);
        Assert.Single(await _repo.LoadAsync(SecurityFixtures.Now.AddDays(-1)));
    }

    [Fact]
    public async Task Status_survives_reload_and_old_alerts_are_removed()
    {
        var t = SecurityFixtures.Now;
        var id = await _repo.InsertAsync(Finding("A"), t);
        await _repo.InsertAsync(Finding("OLD"), t.AddDays(-40));
        await _repo.SetStatusAsync(id, AlertStatus.Dismissed);

        Assert.Equal(1, await _repo.DeleteOlderThanAsync(t.AddDays(-30)));
        var loaded = Assert.Single(await _repo.LoadAsync(t.AddDays(-30)));
        Assert.Equal(AlertStatus.Dismissed, loaded.Status);

        await _repo.ClearAsync();
        Assert.Empty(await _repo.LoadAsync(t.AddDays(-30)));
    }
}

public class SecurityMonitorTests
{
    private sealed class FakeConnections : IConnectionMonitor
    {
        public ConnectionSnapshot? Latest { get; set; }
        public EngineState EngineState => EngineState.Running;
        public TimeSpan Interval { get; set; }
        public bool IsPaused => false;
        public void Pause() { }
        public void Resume() { }
        public Task RefreshNowAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public event EventHandler<ConnectionSnapshot>? SnapshotUpdated { add { } remove { } }
        public event EventHandler<ActivityEvent>? ActivityRaised { add { } remove { } }
        public event EventHandler? StateChanged { add { } remove { } }
    }

    private sealed class FakeDevices : IDeviceMonitor
    {
        public IReadOnlyList<DeviceSnapshot> Devices => [];
        public bool IsScanning => false;
        public string? LastError => null;
        public bool NeighborTableAvailable => true;
        public event EventHandler? DevicesUpdated { add { } remove { } }
        public event EventHandler<ActivityEvent>? ActivityRaised { add { } remove { } }
        public Task RefreshNowAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> ProbeAsync(IReadOnlyList<IPAddress> hosts, IProgress<(int Done, int Total)>? progress, CancellationToken ct) => Task.FromResult(0);
        public Task SetTrustedAsync(string macAddress, bool trusted) => Task.CompletedTask;
        public Task RemoveAsync(string macAddress) => Task.CompletedTask;
        public Task ClearHistoryAsync() => Task.CompletedTask;
    }

    private sealed class FakeFirewall : IFirewallInspector
    {
        public FirewallSnapshot Snapshot = SecurityFixtures.Firewall();
        public Task<FirewallSnapshot> ReadAsync(CancellationToken ct = default) => Task.FromResult(Snapshot);
    }

    private sealed class FakeTrusted : ITrustedItemStore
    {
        public List<TrustedItem> Items = [];
        public Task<bool> IsTrustedAsync(string kind, string key, CancellationToken ct = default) => Task.FromResult(Items.Any(i => i.Key == key));
        public Task AddAsync(string kind, string key, string? note, CancellationToken ct = default) { Items.Add(new TrustedItem(kind, key.ToLowerInvariant(), note, DateTimeOffset.UtcNow)); return Task.CompletedTask; }
        public Task RemoveAsync(string kind, string key, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<TrustedItem>> ListAsync(string? kind = null, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TrustedItem>>(Items);
    }

    private sealed class MemoryRepo : ISecurityAlertRepository
    {
        public Dictionary<long, (SecurityFinding F, AlertStatus S)> Rows = [];
        private long _next = 1;
        public Task<IReadOnlyList<SecurityAlert>> LoadAsync(DateTimeOffset since, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<SecurityAlert>>([]);
        public Task<long> InsertAsync(SecurityFinding f, DateTimeOffset now, CancellationToken ct = default) { Rows[_next] = (f, AlertStatus.New); return Task.FromResult(_next++); }
        public Task TouchAsync(long id, DateTimeOffset lastSeen, CancellationToken ct = default) => Task.CompletedTask;
        public Task SetStatusAsync(long id, AlertStatus status, CancellationToken ct = default) { Rows[id] = (Rows[id].F, status); return Task.CompletedTask; }
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default) => Task.FromResult(0);
        public Task ClearAsync(CancellationToken ct = default) { Rows.Clear(); return Task.CompletedTask; }
    }

    private static (SecurityMonitorService Svc, FakeConnections Conn, MemoryRepo Repo, FakeTrusted Trusted) Create()
    {
        var conn = new FakeConnections();
        var repo = new MemoryRepo();
        var trusted = new FakeTrusted();
        var svc = new SecurityMonitorService(conn, new FakeDevices(), new FakeFirewall(), trusted, repo, NullLogger<SecurityMonitorService>.Instance);
        return (svc, conn, repo, trusted);
    }

    private static ConnectionSnapshot Risky() => SecurityFixtures.Snapshot(SecurityFixtures.Established("odd", @"C:\Users\a\Downloads\odd.exe", "8.8.8.8", 443));

    [Fact]
    public async Task Condition_creates_one_alert_that_stays_after_the_condition_ends()
    {
        var (svc, _, repo, _) = Create();
        var t = SecurityFixtures.Now;

        await svc.EvaluateAsync(Risky(), t, true, default);
        await svc.EvaluateAsync(Risky(), t.AddMinutes(1), true, default);
        var alert = Assert.Single(svc.Alerts);
        Assert.True(alert.IsActive);
        Assert.Single(repo.Rows);

        await svc.EvaluateAsync(SecurityFixtures.Snapshot(), t.AddMinutes(2), true, default);
        alert = Assert.Single(svc.Alerts);
        Assert.False(alert.IsActive);                 // history is kept
        Assert.Equal(t.AddMinutes(1), alert.LastSeen);
    }

    [Fact]
    public async Task Dismissed_alerts_stay_dismissed_when_the_condition_returns()
    {
        var (svc, _, repo, _) = Create();
        var t = SecurityFixtures.Now;
        await svc.EvaluateAsync(Risky(), t, true, default);
        var key = svc.Alerts[0].Finding.Key;

        await svc.SetStatusAsync(key, AlertStatus.Dismissed);
        await svc.EvaluateAsync(Risky(), t.AddMinutes(1), true, default);

        Assert.Equal(AlertStatus.Dismissed, svc.Alerts[0].Status);
        Assert.Equal(AlertStatus.Dismissed, repo.Rows.Values.Single().S);
    }

    [Fact]
    public async Task Trusting_a_process_stops_its_alerts_from_being_active()
    {
        var (svc, conn, _, trusted) = Create();
        conn.Latest = Risky();
        var t = SecurityFixtures.Now;
        await svc.EvaluateAsync(Risky(), t, true, default);
        Assert.True(svc.Alerts[0].IsActive);

        await svc.TrustProcessAsync(@"C:\Users\a\Downloads\odd.exe", "test");

        Assert.Single(trusted.Items);
        Assert.False(svc.Alerts[0].IsActive);
    }

    [Fact]
    public async Task Alerts_are_sorted_active_first_then_by_risk()
    {
        var (svc, _, _, _) = Create();
        var snapshot = SecurityFixtures.Snapshot(
            SecurityFixtures.Established("putty", @"C:\putty.exe", "203.0.113.9", 23),                    // Medium
            SecurityFixtures.Established("mail", @"C:\mail.exe", "198.51.100.2", 143, localPort: 50002, pid: 202)); // Low
        await svc.EvaluateAsync(snapshot, SecurityFixtures.Now, true, default);

        Assert.Equal([RiskLevel.Medium, RiskLevel.Low], svc.Alerts.Select(a => a.Finding.Risk));
    }

    [Fact]
    public async Task Alert_sensitivity_hides_lower_risk_alerts_and_brings_them_back()
    {
        var (svc, conn, _, _) = Create();
        var snapshot = SecurityFixtures.Snapshot(
            SecurityFixtures.Established("putty", @"C:\putty.exe", "203.0.113.9", 23),                    // Medium
            SecurityFixtures.Established("mail", @"C:\mail.exe", "198.51.100.2", 143, localPort: 50002, pid: 202)); // Low
        conn.Latest = snapshot;
        await svc.EvaluateAsync(snapshot, SecurityFixtures.Now, true, default);
        Assert.Equal(2, svc.Alerts.Count(a => a.IsActive));

        await svc.SetMinimumRiskAsync(RiskLevel.Medium);
        Assert.Equal(RiskLevel.Medium, svc.MinimumRisk);
        Assert.Equal([RiskLevel.Medium], svc.Alerts.Where(a => a.IsActive).Select(a => a.Finding.Risk));

        await svc.SetMinimumRiskAsync(RiskLevel.High);
        Assert.DoesNotContain(svc.Alerts, a => a.IsActive);

        await svc.SetMinimumRiskAsync(RiskLevel.Low);
        Assert.Equal(2, svc.Alerts.Count(a => a.IsActive));
    }

    [Fact]
    public async Task Clear_history_removes_everything_and_re_evaluates()
    {
        var (svc, conn, repo, _) = Create();
        conn.Latest = Risky();
        await svc.EvaluateAsync(Risky(), SecurityFixtures.Now, true, default);

        await svc.ClearHistoryAsync();

        Assert.Single(svc.Alerts);   // the condition still exists, so it is raised again from scratch
        Assert.Single(repo.Rows);
    }
}

public class ScanStateTests
{
    [Fact]
    public async Task Scan_reports_closed_ports_for_every_port_checked()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var open = ((IPEndPoint)listener.LocalEndpoint).Port;
        var closedSocket = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        closedSocket.Start();
        var closed = ((IPEndPoint)closedSocket.LocalEndpoint).Port;
        closedSocket.Stop();

        // Windows retries a refused loopback connection for about two seconds before reporting it, so a short timeout would
        // (correctly) classify the closed port as "no answer". Give it enough time to see the refusal.
        var summary = await new PortScanner().ScanAsync([IPAddress.Loopback], [open, closed], TimeSpan.FromSeconds(6), 2, null, CancellationToken.None);
        listener.Stop();

        Assert.Equal(2, summary.Results.Count);
        Assert.Equal(PortState.Open, summary.Results.Single(r => r.Port == open).State);
        Assert.Equal(PortState.Closed, summary.Results.Single(r => r.Port == closed).State);
        Assert.Single(summary.Hits);
    }
}

public class ProcessTrafficMonitorTests
{
    private sealed class FakeSource : INetworkByteSource
    {
        public bool Started, Disposed;
        public Exception? FailWith;
        public event Action<NetworkBytes>? BytesTransferred;
        public event Action<NetworkFlow>? FlowObserved;
        public void Start() { if (FailWith is not null) throw FailWith; Started = true; }
        public void Raise(int pid, int bytes, bool send) => BytesTransferred?.Invoke(new NetworkBytes(pid, bytes, send));
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeProcesses : IProcessInfoProvider
    {
        public ProcessDetails Resolve(int processId) => new(processId, processId == 4 ? "System" : $"app{processId}", $@"C:\apps\app{processId}.exe", false);
        public void Prune(IReadOnlySet<int> livePids) { }
    }

    private sealed class Repo : ITrafficRepository
    {
        public List<TrafficBucket> Saved = [];
        public Task AddAsync(IReadOnlyList<TrafficBucket> buckets, CancellationToken ct = default) { Saved.AddRange(buckets); return Task.CompletedTask; }
        public Task<IReadOnlyList<TrafficPoint>> GetMinutesAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<TrafficPoint>>([]);
        public Task<IReadOnlyList<AdapterTrafficTotal>> GetAdapterTotalsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<AdapterTrafficTotal>>([]);
        public Task<IReadOnlyList<ProcessTrafficTotal>> GetProcessTotalsAsync(DateTimeOffset from, DateTimeOffset to, int top, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<ProcessTrafficTotal>>([]);
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default) => Task.FromResult(0);
        public Task ClearAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private static ProcessTrafficMonitor Create(PrivilegeLevel level, FakeSource source, Repo repo) =>
        new(new OnyxNet.Network.Connections.AppStatusService(level, "1.0.0"), new FakeProcesses(), repo, () => source, NullLogger<ProcessTrafficMonitor>.Instance);

    private static readonly DateTimeOffset T0 = new(2026, 12, 6, 12, 0, 10, TimeSpan.Zero);

    [Fact]
    public async Task Standard_user_gets_an_honest_requires_administrator_state_and_no_trace_is_started()
    {
        var source = new FakeSource();
        var monitor = Create(PrivilegeLevel.StandardUser, source, new Repo());

        await monitor.StartAsync(default);
        await Task.Delay(200);
        await monitor.StopAsync(default);

        Assert.Equal(ProcessTrafficState.RequiresAdministrator, monitor.State);
        Assert.False(source.Started);
        Assert.Empty(monitor.Current);
    }

    [Fact]
    public async Task Administrator_starts_the_trace_and_stops_it_again()
    {
        var source = new FakeSource();
        var monitor = Create(PrivilegeLevel.Administrator, source, new Repo());

        await monitor.StartAsync(default);
        for (var i = 0; i < 50 && monitor.State != ProcessTrafficState.Running; i++) await Task.Delay(50);
        Assert.Equal(ProcessTrafficState.Running, monitor.State);
        Assert.True(source.Started);

        await monitor.StopAsync(default);
        Assert.True(source.Disposed);
    }

    [Fact]
    public async Task A_failing_trace_session_is_reported_as_failed_with_the_reason()
    {
        var source = new FakeSource { FailWith = new InvalidOperationException("kernel session busy") };
        var monitor = Create(PrivilegeLevel.Administrator, source, new Repo());

        await monitor.StartAsync(default);
        for (var i = 0; i < 50 && monitor.State != ProcessTrafficState.Failed; i++) await Task.Delay(50);
        await monitor.StopAsync(default);

        Assert.Equal(ProcessTrafficState.Failed, monitor.State);
        Assert.Contains("kernel session busy", monitor.Detail);
    }

    [Fact]
    public async Task Rates_and_session_totals_are_attributed_per_process()
    {
        var repo = new Repo();
        var monitor = Create(PrivilegeLevel.Administrator, new FakeSource(), repo);

        await monitor.SampleAsync(T0, default);   // sets the window start
        monitor.OnBytes(new NetworkBytes(10, 3000, false));
        monitor.OnBytes(new NetworkBytes(10, 1000, false));
        monitor.OnBytes(new NetworkBytes(10, 200, true));
        monitor.OnBytes(new NetworkBytes(20, 50, true));
        await monitor.SampleAsync(T0.AddSeconds(2), default);

        var a = monitor.Current.Single(p => p.ProcessId == 10);
        Assert.Equal(2000, a.DownloadBytesPerSecond, 3);
        Assert.Equal(100, a.UploadBytesPerSecond, 3);
        Assert.Equal((4000, 200), (a.SessionBytesDown, a.SessionBytesUp));
        Assert.Equal("app10", a.Name);
        Assert.Equal("app10", monitor.Current[0].Name);          // busiest first

        await monitor.SampleAsync(T0.AddSeconds(3), default);     // nothing new: rate drops to zero, totals stay
        a = monitor.Current.Single(p => p.ProcessId == 10);
        Assert.Equal(0, a.DownloadBytesPerSecond);
        Assert.Equal(4000, a.SessionBytesDown);
    }

    [Fact]
    public async Task Finished_minutes_are_stored_by_program_name_with_the_process_scope()
    {
        var repo = new Repo();
        var monitor = Create(PrivilegeLevel.Administrator, new FakeSource(), repo);

        await monitor.SampleAsync(T0, default);
        monitor.OnBytes(new NetworkBytes(10, 500, false));
        await monitor.SampleAsync(T0.AddSeconds(1), default);
        Assert.Empty(repo.Saved);                                 // 12:00 is still open

        monitor.OnBytes(new NetworkBytes(10, 100, false));
        await monitor.SampleAsync(T0.AddSeconds(55), default);    // 12:01 starts, 12:00 is written
        var saved = Assert.Single(repo.Saved);
        Assert.Equal("process", saved.Scope);
        Assert.Equal("app10", saved.AdapterId);
        Assert.Equal(500, saved.BytesDown);
    }
}

public class ProcessTrafficRepositoryTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"onyxnet-ptraffic-{Guid.NewGuid():N}.db");
    private readonly TrafficRepository _repo;

    public ProcessTrafficRepositoryTests()
    {
        var db = new Database(_path, NullLogger<Database>.Instance);
        db.Initialize();
        _repo = new TrafficRepository(db);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) File.Delete(f);
    }

    private static readonly DateTimeOffset M = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Process_totals_are_separate_from_adapter_totals_and_sorted_by_volume()
    {
        await _repo.AddAsync(
        [
            new TrafficBucket(M, "chrome", 5000, 100, "chrome", "process"),
            new TrafficBucket(M.AddMinutes(1), "chrome", 1000, 0, "chrome", "process"),
            new TrafficBucket(M, "steam", 100, 20, "steam", "process"),
            new TrafficBucket(M, "adapter-1", 9999, 9999, "Wi-Fi"),
        ]);

        var processes = await _repo.GetProcessTotalsAsync(M, M.AddHours(1), 10);
        Assert.Equal(["chrome", "steam"], processes.Select(p => p.Name));
        Assert.Equal(6000, processes[0].BytesDown);

        // adapter history is not polluted by per-process rows
        var minutes = await _repo.GetMinutesAsync(M, M.AddHours(1));
        Assert.Equal(9999, minutes.Sum(m => m.BytesDown));
        Assert.Equal(["Wi-Fi"], (await _repo.GetAdapterTotalsAsync(M, M.AddHours(1))).Select(a => a.Name));
    }

    [Fact]
    public async Task Top_limit_is_applied()
    {
        await _repo.AddAsync(Enumerable.Range(0, 5).Select(i => new TrafficBucket(M, $"p{i}", 100 + i, 0, $"p{i}", "process")).ToList());
        Assert.Equal(2, (await _repo.GetProcessTotalsAsync(M, M.AddHours(1), 2)).Count);
    }
}
