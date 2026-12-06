using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;
using OnyxNet.P2P;
using OnyxNet.Storage;
using OnyxNet.Storage.Repositories;

namespace OnyxNet.Tests;

public class EndpointClassifierTests
{
    private static EndpointEvidence Udp(string ip, int port, long down = 5000, long up = 5000, int peers = 1, int seconds = 5) =>
        new(TransportProtocol.Udp, IPAddress.Parse(ip), port, down, up, TimeSpan.FromSeconds(seconds), peers);

    [Fact]
    public void Private_addresses_are_never_classified_as_internet_peers()
    {
        var c = EndpointClassifier.Classify(Udp("192.168.1.20", 50000, peers: 8));
        Assert.Equal(EndpointClass.Unknown, c.Class);
        Assert.Equal(ConfidenceLevel.None, c.Level);
    }

    [Fact]
    public void Stun_and_turn_ports_are_relays_with_modest_confidence()
    {
        var c = EndpointClassifier.Classify(Udp("203.0.113.9", 3478));
        Assert.Equal(EndpointClass.Relay, c.Class);
        Assert.InRange(c.Confidence, 40, EndpointClassifier.MaxConfidence);
        Assert.Contains("3478", c.Reason);
    }

    [Fact]
    public void Tcp_to_https_is_a_server_not_a_peer()
    {
        var c = EndpointClassifier.Classify(new(TransportProtocol.Tcp, IPAddress.Parse("198.51.100.4"), 443, 10, 10, TimeSpan.FromSeconds(1), 0));
        Assert.Equal(EndpointClass.DedicatedServer, c.Class);
    }

    [Fact]
    public void Many_simultaneous_high_port_udp_partners_look_like_p2p()
    {
        var few = EndpointClassifier.Classify(Udp("203.0.113.9", 51234, peers: 2));
        var many = EndpointClassifier.Classify(Udp("203.0.113.9", 51234, peers: 6, seconds: 60));
        Assert.Equal(EndpointClass.PossibleDirectP2P, few.Class);
        Assert.Equal(EndpointClass.PossibleDirectP2P, many.Class);
        Assert.True(many.Confidence > few.Confidence);
        Assert.True(many.Confidence <= EndpointClassifier.MaxConfidence);
    }

    [Fact]
    public void A_single_high_port_udp_partner_looks_like_a_game_server_with_low_confidence()
    {
        var c = EndpointClassifier.Classify(Udp("203.0.113.9", 27015, peers: 1));
        Assert.Equal(EndpointClass.DedicatedServer, c.Class);
        Assert.Equal(ConfidenceLevel.Low, c.Level);
    }

    [Fact]
    public void One_directional_udp_is_unknown_instead_of_guessed()
    {
        var c = EndpointClassifier.Classify(Udp("203.0.113.9", 51234, down: 4000, up: 0, peers: 5));
        Assert.Equal(EndpointClass.Unknown, c.Class);
    }

    [Theory]
    [InlineData("203.0.113.45", "203.0.•.•")]
    [InlineData("2001:db8:85a3::1", "2001:db8:••••")]
    public void Privacy_mask_hides_the_host_part(string input, string expected) => Assert.Equal(expected, AddressMask.Mask(input));
}

public class P2PTrackerTests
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

    private sealed class FakeTrace : IProcessTrafficMonitor
    {
        public ProcessTrafficState State { get; set; } = ProcessTrafficState.RequiresAdministrator;
        public string? Detail => null;
        public IReadOnlyList<ProcessTraffic> Current => [];
        public event EventHandler? Updated { add { } remove { } }
        public event Action<NetworkFlow>? FlowObserved;
        public Task FlushAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Raise(NetworkFlow f) => FlowObserved?.Invoke(f);
    }

    private sealed class FakeProcesses : IProcessInfoProvider
    {
        public ProcessDetails Resolve(int pid) => new(pid, pid == 100 ? "game" : "other", $@"C:\{(pid == 100 ? "game" : "other")}.exe", false);
        public void Prune(IReadOnlySet<int> livePids) { }
    }

    private sealed class FakeLister : IRunningProcessLister
    {
        public bool Running = true;
        public IReadOnlyList<int> FindByName(string processName) => Running ? [100] : [];
    }

    private sealed class MemoryRepo : IGameSessionRepository
    {
        public List<P2PSession> Sessions = [];
        public Dictionary<long, IReadOnlyList<StoredEndpoint>> Endpoints = new();
        public Task<long> InsertAsync(P2PSession s, CancellationToken ct = default) { var id = Sessions.Count + 1; Sessions.Add(s with { Id = id }); return Task.FromResult((long)id); }
        public Task UpdateAsync(P2PSession s, IReadOnlyList<StoredEndpoint> e, CancellationToken ct = default) { Sessions[(int)s.Id - 1] = s; Endpoints[s.Id] = e; return Task.CompletedTask; }
        public Task<IReadOnlyList<P2PSession>> LoadAsync(int limit, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<P2PSession>>(Sessions);
        public Task<IReadOnlyList<StoredEndpoint>> LoadEndpointsAsync(long id, CancellationToken ct = default) => Task.FromResult(Endpoints.GetValueOrDefault(id) ?? []);
        public Task DeleteAsync(long id, CancellationToken ct = default) => Task.CompletedTask;
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default) => Task.FromResult(0);
        public Task ClearAsync(CancellationToken ct = default) { Sessions.Clear(); return Task.CompletedTask; }
    }

    private sealed class Settings : ISettingsStore
    {
        public Task<string?> GetAsync(string key, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task SetAsync(string key, string value, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static ConnectionEntry Tcp(string name, int pid, string remote, int port, TcpConnectionState state = TcpConnectionState.Established) =>
        new(new ConnectionRecord(TransportProtocol.Tcp, IPAddress.Parse("10.0.0.5"), 50000 + port % 1000, IPAddress.Parse(remote), port, state, pid),
            new ProcessDetails(pid, name, $@"C:\{name}.exe", false), T0);

    private static ConnectionEntry UdpSocket(string name, int pid, int local) =>
        new(new ConnectionRecord(TransportProtocol.Udp, IPAddress.Any, local, null, 0, null, pid), new ProcessDetails(pid, name, $@"C:\{name}.exe", false), T0);

    private static ConnectionSnapshot Snap(params ConnectionEntry[] entries) => new(T0, entries, true, true, null);

    private (P2PTrackerService Svc, FakeConnections Conn, FakeTrace Trace, MemoryRepo Repo, FakeLister Lister) Create()
    {
        var conn = new FakeConnections();
        var trace = new FakeTrace();
        var repo = new MemoryRepo();
        var lister = new FakeLister();
        var svc = new P2PTrackerService(conn, trace, new FakeProcesses(), lister, repo, new Settings(), NullLogger<P2PTrackerService>.Instance);
        return (svc, conn, trace, repo, lister);
    }

    [Fact]
    public void Running_programs_list_only_programs_with_connections()
    {
        var (svc, conn, _, _, _) = Create();
        conn.Latest = Snap(Tcp("game", 100, "203.0.113.5", 443), Tcp("game", 100, "203.0.113.6", 443),
            Tcp("idle", 200, "0.0.0.0", 0, TcpConnectionState.Listen), Tcp("other", 300, "198.51.100.2", 443));
        var list = svc.GetRunningPrograms();
        Assert.Equal(["game", "other"], list.Select(p => p.ProcessName).ToArray());
        Assert.Equal(2, list[0].ConnectionCount);
    }

    [Fact]
    public async Task Only_the_chosen_program_is_tracked_and_tcp_peers_come_from_the_connection_table()
    {
        var (svc, conn, _, _, _) = Create();
        svc.Start(new P2PTarget("game", null));
        conn.Latest = Snap(Tcp("game", 100, "203.0.113.5", 443), Tcp("other", 300, "198.51.100.2", 443), UdpSocket("game", 100, 40000), UdpSocket("game", 100, 40001));
        await svc.TickAsync(T0, default);

        var e = Assert.Single(svc.Endpoints);
        Assert.Equal("203.0.113.5", e.RemoteAddress);
        Assert.Equal(EndpointSource.ConnectionTable, e.Source);
        Assert.False(e.HasByteCounts);
        Assert.Equal(2, svc.OpenUdpSockets);
        Assert.Contains("Without administrator", svc.Notice);
    }

    [Fact]
    public async Task Network_trace_flows_add_udp_peers_with_byte_counts_and_classify_p2p()
    {
        var (svc, conn, trace, _, _) = Create();
        trace.State = ProcessTrafficState.Running;
        svc.Start(new P2PTarget("game", null));
        conn.Latest = Snap(UdpSocket("game", 100, 40000));

        for (var i = 0; i < 4; i++)
        {
            var ip = IPAddress.Parse($"203.0.113.{10 + i}");
            svc.OnFlow(new NetworkFlow(100, TransportProtocol.Udp, ip, 50000 + i, 1200, true), T0);
            svc.OnFlow(new NetworkFlow(100, TransportProtocol.Udp, ip, 50000 + i, 900, false), T0.AddSeconds(1));
        }
        svc.OnFlow(new NetworkFlow(300, TransportProtocol.Udp, IPAddress.Parse("198.51.100.1"), 50000, 500, true), T0); // another program
        await svc.TickAsync(T0.AddSeconds(2), default);

        Assert.Equal(4, svc.Endpoints.Count);
        Assert.All(svc.Endpoints, e =>
        {
            Assert.Equal(TransportProtocol.Udp, e.Protocol);
            Assert.True(e.HasByteCounts);
            Assert.Equal(1200, e.BytesUp);
            Assert.Equal(900, e.BytesDown);
            Assert.Equal(EndpointClass.PossibleDirectP2P, e.Classification.Class);
        });
        Assert.Null(svc.Notice);
    }

    [Fact]
    public async Task Endpoints_become_inactive_after_the_active_window()
    {
        var (svc, conn, trace, _, _) = Create();
        trace.State = ProcessTrafficState.Running;
        svc.Start(new P2PTarget("game", null));
        conn.Latest = Snap();
        svc.OnFlow(new NetworkFlow(100, TransportProtocol.Udp, IPAddress.Parse("203.0.113.10"), 50000, 100, true), T0);
        await svc.TickAsync(T0.AddSeconds(1), default);
        Assert.True(svc.Endpoints.Single().Active);
        await svc.TickAsync(T0.AddSeconds(30), default);
        Assert.False(svc.Endpoints.Single().Active);
    }

    [Fact]
    public async Task Stopping_saves_a_session_with_protocol_distribution_and_endpoints()
    {
        var (svc, conn, trace, repo, _) = Create();
        trace.State = ProcessTrafficState.Running;
        svc.Start(new P2PTarget("game", @"C:\game.exe"));
        conn.Latest = Snap(Tcp("game", 100, "203.0.113.5", 443));
        svc.OnFlow(new NetworkFlow(100, TransportProtocol.Udp, IPAddress.Parse("203.0.113.10"), 50000, 100, true), T0);
        await svc.TickAsync(T0, default);

        var session = await svc.StopAsync();
        Assert.NotNull(session);
        Assert.Equal(P2PTrackerState.Idle, svc.State);
        var saved = Assert.Single(repo.Sessions);
        Assert.Equal("game", saved.Name);
        Assert.NotNull(saved.EndedAt);
        Assert.Equal(2, saved.EndpointCount);
        Assert.Equal(1, saved.TcpEndpoints);
        Assert.Equal(1, saved.UdpEndpoints);
        Assert.Equal(2, repo.Endpoints[saved.Id].Count);
        Assert.Null(await svc.StopAsync()); // nothing left to stop
    }

    [Fact]
    public async Task Tracking_ends_by_itself_after_the_program_stayed_closed()
    {
        var (svc, conn, _, repo, lister) = Create();
        svc.Start(new P2PTarget("game", null));
        conn.Latest = Snap();
        lister.Running = false;
        await svc.TickAsync(T0, default);
        Assert.False(svc.TargetRunning);
        Assert.Equal(P2PTrackerState.Tracking, svc.State);
        await svc.TickAsync(T0 + P2PTrackerService.AutoEndAfter + TimeSpan.FromSeconds(6), default);
        Assert.Equal(P2PTrackerState.Idle, svc.State);
        Assert.Single(repo.Sessions);
    }
}

public class GameSessionRepositoryTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"onyxnet-p2p-{Guid.NewGuid():N}.db");
    private readonly GameSessionRepository _repo;

    public GameSessionRepositoryTests()
    {
        var db = new Database(_path, NullLogger<Database>.Instance);
        db.Initialize();
        _repo = new GameSessionRepository(db);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) File.Delete(f);
    }

    private static readonly DateTimeOffset T = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Sessions_and_endpoints_round_trip_and_delete_cascades()
    {
        var id = await _repo.InsertAsync(new P2PSession(0, "game", @"C:\g.exe", T, null, 0, 0, 0, 0, 0, 0, false));
        var s = new P2PSession(id, "game", @"C:\g.exe", T, T.AddMinutes(20), 2, 1, 1, 1, 5000, 3000, true);
        await _repo.UpdateAsync(s, [
            new("TCP", "203.0.113.5", 443, T, T.AddMinutes(20), 100, 50, "Dedicated Server", 55),
            new("UDP", "203.0.113.9", 50000, T, T.AddMinutes(10), 4900, 2950, "Possible Direct P2P", 45)]);

        var loaded = Assert.Single(await _repo.LoadAsync(10));
        Assert.Equal(2, loaded.EndpointCount);
        Assert.Equal(1, loaded.TcpEndpoints);
        Assert.Equal(1, loaded.PossibleP2PEndpoints);
        Assert.Equal(5000, loaded.BytesDown);
        Assert.True(loaded.HasByteCounts);
        Assert.Equal(TimeSpan.FromMinutes(20), loaded.Duration);
        Assert.Equal(2, (await _repo.LoadEndpointsAsync(id)).Count);

        await _repo.DeleteAsync(id);
        Assert.Empty(await _repo.LoadAsync(10));
        Assert.Empty(await _repo.LoadEndpointsAsync(id));
    }

    [Fact]
    public async Task Bytes_are_not_stored_when_the_trace_was_not_available()
    {
        var id = await _repo.InsertAsync(new P2PSession(0, "game", null, T, null, 0, 0, 0, 0, 0, 0, false));
        await _repo.UpdateAsync(new P2PSession(id, "game", null, T, T.AddMinutes(1), 1, 1, 0, 0, 0, 0, false), []);
        Assert.False((await _repo.LoadAsync(1)).Single().HasByteCounts);
    }

    [Fact]
    public async Task Retention_removes_only_old_sessions()
    {
        await _repo.InsertAsync(new P2PSession(0, "old", null, T.AddDays(-100), null, 0, 0, 0, 0, 0, 0, false));
        await _repo.InsertAsync(new P2PSession(0, "new", null, T, null, 0, 0, 0, 0, 0, 0, false));
        Assert.Equal(1, await _repo.DeleteOlderThanAsync(T.AddDays(-90)));
        Assert.Equal("new", Assert.Single(await _repo.LoadAsync(10)).Name);
    }
}

public class NetworkMapTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static ConnectionEntry Conn(string proc, string remote, int port, int local = 50000) =>
        new(new ConnectionRecord(TransportProtocol.Tcp, IPAddress.Parse("192.168.1.10"), local, IPAddress.Parse(remote), port, TcpConnectionState.Established, 10),
            new ProcessDetails(10, proc, $@"C:\{proc}.exe", false), T0);

    private static ConnectionEntry Udp(string proc) =>
        new(new ConnectionRecord(TransportProtocol.Udp, IPAddress.Any, 5000, null, 0, null, 11), new ProcessDetails(11, proc, null, false), T0);

    private static ConnectionSnapshot Snap(params ConnectionEntry[] e) => new(T0, e, true, true, null);

    private static AdapterInfo Wifi(string gateway = "192.168.1.1") =>
        new("a", "Wi-Fi", "Wi-Fi", "Wireless80211", true, false, null, [new AdapterAddress(IPAddress.Parse("192.168.1.10"), 24)], [gateway], [], null, 1);

    private static DeviceSnapshot Device(string mac, string ip, string? host = null, DeviceStatus status = DeviceStatus.Online, bool self = false) =>
        new(mac, [ip], ip, host, null, false, DeviceType.Computer, null, status, T0, T0, self, false);

    private static NetworkMapGraph Build(ConnectionSnapshot? snap, DeviceSnapshot[]? devices = null, MapFilter? filter = null, AdapterInfo[]? adapters = null) =>
        NetworkMapBuilder.Build(snap, devices ?? [], adapters ?? [Wifi()], filter ?? new MapFilter(), "MY-PC");

    [Fact]
    public void An_empty_reading_gives_only_this_pc_and_the_gateway()
    {
        var g = Build(null);
        Assert.Contains(g.Nodes, n => n.Kind == MapNodeKind.ThisPc && n.Label == "MY-PC");
        Assert.Contains(g.Nodes, n => n.Kind == MapNodeKind.Gateway);
        Assert.DoesNotContain(g.Nodes, n => n.Kind == MapNodeKind.RemoteEndpoint);
        Assert.False(g.Edges.Single().Observed); // a neighbor, not an observed connection
    }

    [Fact]
    public void Connections_to_one_host_share_a_node_and_count_up()
    {
        var g = Build(Snap(Conn("chrome", "93.184.216.34", 443, 50001), Conn("chrome", "93.184.216.34", 443, 50002), Conn("steam", "93.184.216.34", 27015, 50003)));
        var n = Assert.Single(g.Nodes, n => n.Kind == MapNodeKind.RemoteEndpoint);
        Assert.Equal(3, n.ConnectionCount);
        Assert.Equal(["chrome", "steam"], n.Processes);
        Assert.True(n.IsExternal);
        Assert.Equal(3, g.Edges.Single(e => e.ToId == n.Id).ConnectionCount);
    }

    [Fact]
    public void Udp_sockets_never_create_remote_nodes()
    {
        var g = Build(Snap(Udp("game")));
        Assert.DoesNotContain(g.Nodes, n => n.Kind == MapNodeKind.RemoteEndpoint);
        Assert.Equal(0, g.TotalConnections);
    }

    [Fact]
    public void Connections_to_a_known_device_land_on_that_device_not_on_a_new_node()
    {
        var g = Build(Snap(Conn("explorer", "192.168.1.50", 445)), [Device("AA:BB:CC:00:00:01", "192.168.1.50", "nas")]);
        var dev = Assert.Single(g.Nodes, n => n.Kind == MapNodeKind.LanDevice);
        Assert.Equal("nas", dev.Label);
        Assert.Equal(1, dev.ConnectionCount);
        Assert.Equal("AA:BB:CC:00:00:01", dev.DeviceKey);
        Assert.DoesNotContain(g.Nodes, n => n.Kind == MapNodeKind.RemoteEndpoint);
    }

    [Fact]
    public void A_device_with_the_gateway_address_is_merged_into_the_gateway_node()
    {
        var g = Build(Snap(Conn("dns", "192.168.1.1", 53)), [Device("AA:BB:CC:00:00:02", "192.168.1.1", "router")]);
        var gw = Assert.Single(g.Nodes, n => n.Kind == MapNodeKind.Gateway);
        Assert.Equal("AA:BB:CC:00:00:02", gw.DeviceKey);
        Assert.Equal(1, gw.ConnectionCount);
        Assert.DoesNotContain(g.Nodes, n => n.Kind == MapNodeKind.LanDevice);
    }

    [Fact]
    public void Offline_devices_and_this_computer_are_not_drawn()
    {
        var g = Build(null, [Device("AA:BB:CC:00:00:03", "192.168.1.60", status: DeviceStatus.Offline), Device("AA:BB:CC:00:00:04", "192.168.1.10", self: true)]);
        Assert.DoesNotContain(g.Nodes, n => n.Kind == MapNodeKind.LanDevice);
    }

    [Fact]
    public void Filters_by_program_protocol_and_scope_are_applied()
    {
        var snap = Snap(Conn("chrome", "93.184.216.34", 443), Conn("steam", "151.101.1.1", 443), Conn("explorer", "192.168.1.77", 445));
        var devices = new[] { Device("AA:BB:CC:00:00:05", "192.168.1.90", "idle-tv") };

        var byProcess = Build(snap, devices, new MapFilter(Process: "steam"));
        Assert.Single(byProcess.Nodes, n => n.Kind == MapNodeKind.RemoteEndpoint);
        Assert.DoesNotContain(byProcess.Nodes, n => n.Kind is MapNodeKind.LanDevice or MapNodeKind.Gateway); // a program filter hides idle neighbors

        var lanOnly = Build(snap, devices, new MapFilter(ShowExternal: false));
        Assert.DoesNotContain(lanOnly.Nodes, n => n.Kind == MapNodeKind.RemoteEndpoint);
        Assert.Contains(lanOnly.Nodes, n => n.Address == "192.168.1.77");

        var externalOnly = Build(snap, devices, new MapFilter(ShowLan: false));
        Assert.Equal(2, externalOnly.Nodes.Count(n => n.Kind == MapNodeKind.RemoteEndpoint));
        Assert.DoesNotContain(externalOnly.Nodes, n => n.Kind is MapNodeKind.LanDevice or MapNodeKind.Gateway);

        var udp = Build(snap, devices, new MapFilter(Protocol: MapProtocolFilter.Udp));
        Assert.DoesNotContain(udp.Nodes, n => n.Kind == MapNodeKind.RemoteEndpoint);
    }

    [Fact]
    public void Too_many_remote_hosts_are_grouped_into_one_overflow_node()
    {
        var entries = Enumerable.Range(1, NetworkMapBuilder.MaxRemoteNodes + 15).Select(i => Conn("app", $"8.{i / 250}.{i % 250}.7", 443, 40000 + i)).ToArray();
        var g = Build(Snap(entries));
        Assert.Equal(NetworkMapBuilder.MaxRemoteNodes, g.Nodes.Count(n => n.Kind == MapNodeKind.RemoteEndpoint));
        var more = Assert.Single(g.Nodes, n => n.Kind == MapNodeKind.Overflow);
        Assert.Equal(15, g.HiddenRemoteHosts);
        Assert.Equal(15, more.ConnectionCount);
    }

    [Fact]
    public void Privacy_mask_changes_labels_but_not_the_real_address()
    {
        var g = NetworkMapBuilder.Build(Snap(Conn("chrome", "93.184.216.34", 443)), [], [], new MapFilter(), "PC", AddressMask.Mask);
        var n = Assert.Single(g.Nodes, n => n.Kind == MapNodeKind.RemoteEndpoint);
        Assert.Equal("93.184.•.•", n.Label);
        Assert.Equal("93.184.216.34", n.Address);
    }

    [Fact]
    public void Layout_gives_every_node_a_distinct_place_with_this_pc_in_the_middle()
    {
        var entries = Enumerable.Range(1, 70).Select(i => Conn("app" + i % 3, $"8.8.{i}.1", 443, 40000 + i)).ToArray();
        var g = Build(Snap(entries), [Device("AA:BB:CC:00:00:06", "192.168.1.30"), Device("AA:BB:CC:00:00:07", "192.168.1.31")]);
        var pos = NetworkMapLayout.Compute(g);

        Assert.Equal((0, 0), pos[NetworkMapBuilder.PcId]);
        Assert.Equal(g.Nodes.Count, pos.Count);
        Assert.Equal(pos.Count, pos.Values.Select(p => (Math.Round(p.X), Math.Round(p.Y))).Distinct().Count());
        var inner = g.Nodes.Where(n => n.Kind is MapNodeKind.Gateway or MapNodeKind.LanDevice).Max(n => Math.Sqrt(pos[n.Id].X * pos[n.Id].X + pos[n.Id].Y * pos[n.Id].Y));
        var outer = g.Nodes.Where(n => n.Kind == MapNodeKind.RemoteEndpoint).Min(n => Math.Sqrt(pos[n.Id].X * pos[n.Id].X + pos[n.Id].Y * pos[n.Id].Y));
        Assert.True(inner < outer);
    }

    [Fact]
    public void Layout_is_stable_between_identical_builds()
    {
        var snap = Snap(Conn("a", "8.8.8.8", 443), Conn("b", "1.1.1.1", 443));
        Assert.Equal(NetworkMapLayout.Compute(Build(snap)), NetworkMapLayout.Compute(Build(snap)));
    }
}

public class FlowSummaryTests
{
    private sealed class Trace : IProcessTrafficMonitor
    {
        public ProcessTrafficState State => ProcessTrafficState.Running;
        public string? Detail => null;
        public IReadOnlyList<ProcessTraffic> Current => [];
        public event EventHandler? Updated { add { } remove { } }
        public event Action<NetworkFlow>? FlowObserved;
        public Task FlushAsync(CancellationToken ct = default) => Task.CompletedTask;
        public void Raise(NetworkFlow f) => FlowObserved?.Invoke(f);
    }

    private static NetworkFlow Flow(string ip, TransportProtocol p, int bytes, bool send) => new(1, p, IPAddress.Parse(ip), 443, bytes, send);

    [Fact]
    public void Totals_are_split_by_protocol_and_ranked_by_remote_address()
    {
        var trace = new Trace();
        var svc = new OnyxNet.Traffic.FlowSummaryService(trace);
        trace.Raise(Flow("203.0.113.1", TransportProtocol.Tcp, 1000, false));
        trace.Raise(Flow("203.0.113.1", TransportProtocol.Tcp, 200, true));
        trace.Raise(Flow("203.0.113.2", TransportProtocol.Udp, 5000, false));
        trace.Raise(Flow("::ffff:203.0.113.1", TransportProtocol.Tcp, 50, false)); // mapped IPv6 counts for the IPv4 address

        var s = svc.Snapshot(5);
        Assert.Equal(1050, s.Protocols.Single(p => p.Protocol == TransportProtocol.Tcp).BytesDown);
        Assert.Equal(200, s.Protocols.Single(p => p.Protocol == TransportProtocol.Tcp).BytesUp);
        Assert.Equal(5000, s.Protocols.Single(p => p.Protocol == TransportProtocol.Udp).BytesDown);
        Assert.Equal(["203.0.113.2", "203.0.113.1"], s.TopEndpoints.Select(e => e.Address));
        Assert.Equal(2, s.EndpointCount);

        svc.Reset();
        Assert.Equal(0, svc.Snapshot(5).EndpointCount);
    }

    [Fact]
    public void Memory_is_bounded_when_a_program_talks_to_thousands_of_hosts()
    {
        var trace = new Trace();
        var svc = new OnyxNet.Traffic.FlowSummaryService(trace);
        for (var i = 0; i < OnyxNet.Traffic.FlowSummaryService.MaxEndpoints + 200; i++)
            trace.Raise(Flow($"10.{i / 65536}.{i / 256 % 256}.{i % 256}", TransportProtocol.Udp, 10 + i, true));
        Assert.True(svc.Snapshot(1).EndpointCount <= OnyxNet.Traffic.FlowSummaryService.MaxEndpoints);
    }
}
