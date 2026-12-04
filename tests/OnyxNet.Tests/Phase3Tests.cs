using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;
using OnyxNet.Network.Devices;
using OnyxNet.Network.Native;
using OnyxNet.Network.Connections;
using OnyxNet.Network.Ports;
using OnyxNet.Storage;
using OnyxNet.Storage.Repositories;

namespace OnyxNet.Tests;

public class NeighborTableParserTests
{
    private static byte[] Table(params (string ip, byte[] mac, NeighborState state, byte flags)[] rows)
    {
        var buf = new byte[NeighborTableParser.HeaderSize + rows.Length * NeighborTableParser.RowSize];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)rows.Length);
        for (var i = 0; i < rows.Length; i++)
        {
            var row = buf.AsSpan(NeighborTableParser.HeaderSize + i * NeighborTableParser.RowSize, NeighborTableParser.RowSize);
            var ip = IPAddress.Parse(rows[i].ip);
            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(row, 2);
                ip.TryWriteBytes(row[4..], out _);
            }
            else
            {
                BinaryPrimitives.WriteUInt16LittleEndian(row, 23);
                ip.TryWriteBytes(row[8..], out _);
            }
            BinaryPrimitives.WriteUInt32LittleEndian(row[28..], 12); // interface index
            rows[i].mac.CopyTo(row[40..]);
            BinaryPrimitives.WriteUInt32LittleEndian(row[72..], (uint)rows[i].mac.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(row[76..], (uint)rows[i].state);
            row[80] = rows[i].flags;
        }
        return buf;
    }

    private static readonly byte[] MacA = [0x3C, 0x22, 0xFB, 0x01, 0x02, 0x03];

    [Fact]
    public void Row_layout_matches_documented_88_bytes() => Assert.Equal(88, NeighborTableParser.RowSize);

    [Fact]
    public void Ipv4_and_ipv6_reachable_entries_are_parsed()
    {
        var entries = NeighborTableParser.Parse(Table(
            ("192.168.1.1", MacA, NeighborState.Reachable, 0),
            ("fe80::1234", MacA, NeighborState.Stale, 1)));
        Assert.Equal(2, entries.Count);
        Assert.Equal(IPAddress.Parse("192.168.1.1"), entries[0].Address);
        Assert.Equal("3C-22-FB-01-02-03", entries[0].MacAddress);
        Assert.Equal(NeighborState.Reachable, entries[0].State);
        Assert.False(entries[0].IsRouter);
        Assert.Equal(IPAddress.Parse("fe80::1234"), entries[1].Address);
        Assert.True(entries[1].IsRouter);
        Assert.Equal(12, entries[1].InterfaceIndex);
    }

    [Fact]
    public void Non_devices_are_filtered_out()
    {
        var entries = NeighborTableParser.Parse(Table(
            ("192.168.1.9", MacA, NeighborState.Incomplete, 0),            // no MAC resolved yet
            ("192.168.1.10", MacA, NeighborState.Unreachable, 0),          // failed
            ("224.0.0.22", [0x01, 0x00, 0x5E, 0, 0, 0x16], NeighborState.Permanent, 0), // multicast
            ("255.255.255.255", [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF], NeighborState.Permanent, 0), // broadcast
            ("ff02::1", [0x33, 0x33, 0, 0, 0, 1], NeighborState.Permanent, 0), // IPv6 multicast
            ("192.168.1.20", [1, 2, 3], NeighborState.Reachable, 0),       // not a 6 byte address
            ("192.168.1.30", MacA, NeighborState.Reachable, 0)));
        Assert.Equal("192.168.1.30", Assert.Single(entries).Address.ToString());
    }

    [Fact]
    public void Truncated_buffers_do_not_throw()
    {
        Assert.Empty(NeighborTableParser.Parse([]));
        var t = Table(("192.168.1.1", MacA, NeighborState.Reachable, 0));
        BinaryPrimitives.WriteUInt32LittleEndian(t, 50); // claims 50 rows
        Assert.Single(NeighborTableParser.Parse(t));
    }
}

public class SubnetAndPortTests
{
    [Theory]
    [InlineData("192.168.1.0/24", 254)]
    [InlineData("192.168.1.10-192.168.1.19", 10)]
    [InlineData("10.0.0.5", 1)]
    [InlineData("10.0.0.5, 10.0.0.6,10.0.0.5", 2)]
    [InlineData("192.168.1.0/30", 2)]
    [InlineData("127.0.0.1", 1)]
    public void Private_targets_are_accepted(string text, int count)
    {
        Assert.True(SubnetCalculator.TryParseTargets(text, out var hosts, out var error), error);
        Assert.Equal(count, hosts.Count);
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("192.168.1.1, 1.1.1.1")]
    [InlineData("172.15.0.1")]
    [InlineData("10.0.0.0/8")]            // too large
    [InlineData("192.168.0.0/16")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("example.com")]
    [InlineData("")]
    [InlineData("10.1")]
    [InlineData("192.168.1.50-192.168.1.10")]
    public void Public_oversized_or_invalid_targets_are_refused(string text)
    {
        Assert.False(SubnetCalculator.TryParseTargets(text, out var hosts, out var error));
        Assert.Empty(hosts);
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void Subnet_hosts_exclude_own_address() => Assert.DoesNotContain(
        IPAddress.Parse("192.168.1.5"), SubnetCalculator.SubnetHosts(IPAddress.Parse("192.168.1.5"), 24));

    [Fact]
    public void Network_text_is_masked() => Assert.Equal("192.168.1.0/24", SubnetCalculator.NetworkText(IPAddress.Parse("192.168.1.77"), 24));

    [Fact]
    public void Port_lists_parse_ranges_and_reject_garbage()
    {
        Assert.True(PortListParser.TryParse("80, 443,8000-8002", 100, out var ports, out _));
        Assert.Equal([80, 443, 8000, 8001, 8002], ports);
        Assert.False(PortListParser.TryParse("0", 100, out _, out _));
        Assert.False(PortListParser.TryParse("70000", 100, out _, out _));
        Assert.False(PortListParser.TryParse("abc", 100, out _, out _));
        Assert.False(PortListParser.TryParse("1-500", 100, out _, out _));
        Assert.False(PortListParser.TryParse("", 100, out _, out _));
    }

    [Theory]
    [InlineData("127.0.0.1", BindingScope.LoopbackOnly)]
    [InlineData("::1", BindingScope.LoopbackOnly)]
    [InlineData("0.0.0.0", BindingScope.AllInterfaces)]
    [InlineData("::", BindingScope.AllInterfaces)]
    [InlineData("192.168.1.5", BindingScope.SpecificAddress)]
    public void Binding_scope_for_listeners(string addr, BindingScope expected)
    {
        var rec = new ConnectionRecord(TransportProtocol.Tcp, IPAddress.Parse(addr), 8080, null, 0, TcpConnectionState.Listen, 1);
        Assert.Equal(expected, ExposureAnalyzer.ScopeOf(rec));
        Assert.Equal(PortKind.ListeningTcp, ExposureAnalyzer.KindOf(rec));
    }

    [Fact]
    public void Established_connections_are_not_classified_as_exposure()
    {
        var rec = new ConnectionRecord(TransportProtocol.Tcp, IPAddress.Parse("10.0.0.2"), 50000, IPAddress.Parse("1.1.1.1"), 443, TcpConnectionState.Established, 1);
        Assert.Equal(BindingScope.NotApplicable, ExposureAnalyzer.ScopeOf(rec));
        Assert.Equal(PortKind.Established, ExposureAnalyzer.KindOf(rec));
    }

    [Fact]
    public void Mac_helpers()
    {
        Assert.True(MacHelper.IsLocallyAdministered("DA-A1-19-00-00-00"));
        Assert.False(MacHelper.IsLocallyAdministered("3C-22-FB-00-00-00"));
        Assert.Equal("3C22FB", MacHelper.Oui("3c:22:fb:01:02:03"));
    }
}

public class PortScannerTests
{
    [Fact]
    public async Task Finds_an_open_loopback_port_and_ignores_closed_ones()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var open = ((IPEndPoint)listener.LocalEndpoint).Port;
        var closed = FreePort();

        var summary = await new PortScanner().ScanAsync([IPAddress.Loopback], [open, closed], TimeSpan.FromMilliseconds(800), 4, null, CancellationToken.None);

        var hit = Assert.Single(summary.Hits);
        Assert.Equal(open, hit.Port);
        Assert.False(summary.Cancelled);
        Assert.Equal(1, summary.HostsScanned);
    }

    [Fact]
    public async Task Refuses_public_addresses_even_when_called_directly()
        => await Assert.ThrowsAsync<ArgumentException>(() =>
            new PortScanner().ScanAsync([IPAddress.Parse("8.8.8.8")], [80], TimeSpan.FromSeconds(1), 4, null, CancellationToken.None));

    [Fact]
    public async Task Refuses_oversized_scans()
        => await Assert.ThrowsAsync<ArgumentException>(() =>
            new PortScanner().ScanAsync([IPAddress.Loopback], Enumerable.Range(1, 101).ToList(), TimeSpan.FromSeconds(1), 4, null, CancellationToken.None));

    [Fact]
    public async Task Cancellation_returns_a_cancelled_summary()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var summary = await new PortScanner().ScanAsync([IPAddress.Loopback], [FreePort()], TimeSpan.FromSeconds(1), 2, null, cts.Token);
        Assert.True(summary.Cancelled);
    }

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }
}

public class VendorLookupTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("onyxnet-oui").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void Without_a_list_vendors_stay_unknown()
    {
        var v = new VendorLookup(_dir, NullLogger<VendorLookup>.Instance);
        Assert.False(v.IsLoaded);
        Assert.Null(v.Lookup("3C-22-FB-01-02-03"));
        Assert.Contains("unavailable", v.StatusText);
    }

    [Fact]
    public void Ieee_csv_is_parsed_and_randomized_macs_have_no_vendor()
    {
        File.WriteAllText(Path.Combine(_dir, "oui.csv"),
            "Registry,Assignment,Organization Name,Organization Address\n" +
            "MA-L,3C22FB,\"Example, Inc.\",\"1 Road, Town\"\n" +
            "MA-L,DAA119,Randomized Corp,Somewhere\n");
        var v = new VendorLookup(_dir, NullLogger<VendorLookup>.Instance);
        Assert.True(v.IsLoaded);
        Assert.Equal("Example, Inc.", v.Lookup("3c:22:fb:00:00:01"));
        Assert.Null(v.Lookup("DA-A1-19-00-00-01")); // locally administered bit set: not attributed to a vendor
        Assert.Null(v.Lookup("00-11-22-33-44-55"));
    }

    [Fact]
    public void Plain_text_format_is_supported()
    {
        File.WriteAllText(Path.Combine(_dir, "oui.txt"), "# comment\n00:50:56\tVMware\tVMware, Inc.\n");
        var v = new VendorLookup(_dir, NullLogger<VendorLookup>.Instance);
        Assert.Equal("VMware", v.Lookup("00-50-56-AA-BB-CC"));
    }
}

public sealed class DeviceMonitorTests : IDisposable
{
    private sealed class FakeNeighbors : INeighborTableReader
    {
        public List<NeighborEntry> Entries { get; } = [];
        public NeighborTableResult Read() => new(Entries.ToList(), true, null);
    }

    private sealed class FakeAdapters : IAdapterProvider
    {
        public List<AdapterInfo> List { get; } = [];
        public IReadOnlyList<AdapterInfo> GetAdapters() => List;
    }

    private sealed class NoVendors : IVendorLookup
    {
        public bool IsLoaded => false;
        public string StatusText => "";
        public string? Lookup(string macAddress) => null;
    }

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"onyxnet-dev-{Guid.NewGuid():N}.db");
    private readonly Database _db;
    private readonly FakeNeighbors _neighbors = new();
    private readonly FakeAdapters _adapters = new();
    private readonly List<ActivityEvent> _events = [];
    private readonly DeviceMonitorService _monitor;
    private readonly TrustedItemStore _trusted;
    private readonly DeviceRepository _repo;

    public DeviceMonitorTests()
    {
        _db = new Database(_path, NullLogger<Database>.Instance);
        _db.Initialize();
        _repo = new DeviceRepository(_db);
        _trusted = new TrustedItemStore(_db);
        _monitor = new DeviceMonitorService(_neighbors, _adapters, new NoVendors(), _repo, _trusted,
            new AppStatusService(PrivilegeLevel.StandardUser, "1.0.0"), NullLogger<DeviceMonitorService>.Instance);
        _monitor.ActivityRaised += (_, e) => _events.Add(e);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        foreach (var f in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(_path) + "*")) File.Delete(f);
    }

    private static NeighborEntry N(string ip, string mac, NeighborState s = NeighborState.Reachable)
        => new(IPAddress.Parse(ip), mac, 1, s, false);

    [Fact]
    public async Task First_cycle_stores_devices_silently_then_new_devices_raise_events()
    {
        _neighbors.Entries.Add(N("192.168.1.20", "AA-AA-AA-00-00-01"));
        await _monitor.RefreshNowAsync();
        Assert.Empty(_events);
        Assert.Single(_monitor.Devices);
        Assert.Single(await _repo.LoadAllAsync());

        _neighbors.Entries.Add(N("192.168.1.21", "AA-AA-AA-00-00-02"));
        await _monitor.RefreshNowAsync();
        var ev = Assert.Single(_events);
        Assert.Equal(ActivityKind.DeviceDiscovered, ev.Kind);
        Assert.Equal("AA-AA-AA-00-00-02", ev.DeviceKey);
        Assert.Equal(2, (await _repo.LoadAllAsync()).Count);
    }

    [Fact]
    public async Task Gateway_is_a_router_and_unknown_devices_stay_unknown()
    {
        _adapters.List.Add(new AdapterInfo("a", "Wi-Fi", "Wi-Fi", "Wireless80211", true, false, "BB-BB-BB-00-00-09",
            [new AdapterAddress(IPAddress.Parse("192.168.1.5"), 24)], ["192.168.1.1"], [], null, 1));
        _neighbors.Entries.Add(N("192.168.1.1", "AA-AA-AA-00-00-01"));
        _neighbors.Entries.Add(N("192.168.1.30", "AA-AA-AA-00-00-03"));
        await _monitor.RefreshNowAsync();

        Assert.Equal(DeviceType.Router, _monitor.Devices.Single(d => d.PrimaryAddress == "192.168.1.1").Type);
        Assert.Equal(DeviceType.Unknown, _monitor.Devices.Single(d => d.PrimaryAddress == "192.168.1.30").Type);
        var self = _monitor.Devices.Single(d => d.IsThisComputer);
        Assert.Equal(DeviceType.Computer, self.Type);
        Assert.Equal(DeviceStatus.Online, self.Status);
    }

    [Fact]
    public async Task Disappearing_and_returning_devices_raise_events_after_a_grace_period()
    {
        var entry = N("192.168.1.40", "AA-AA-AA-00-00-04");
        _neighbors.Entries.Add(entry);
        await _monitor.RefreshNowAsync();

        _neighbors.Entries.Clear();
        await _monitor.RefreshNowAsync();
        Assert.Empty(_events);                       // one missed cycle is tolerated
        await _monitor.RefreshNowAsync();
        Assert.Equal(ActivityKind.DeviceDisappeared, Assert.Single(_events).Kind);
        Assert.Equal(DeviceStatus.Offline, _monitor.Devices.Single().Status);

        _events.Clear();
        _neighbors.Entries.Add(entry);
        await _monitor.RefreshNowAsync();
        Assert.Equal(ActivityKind.DeviceAvailable, Assert.Single(_events).Kind);
        Assert.Equal(DeviceStatus.Online, _monitor.Devices.Single().Status);
    }

    [Fact]
    public async Task Ip_changes_are_reported()
    {
        _neighbors.Entries.Add(N("192.168.1.50", "AA-AA-AA-00-00-05"));
        await _monitor.RefreshNowAsync();
        _neighbors.Entries.Clear();
        _neighbors.Entries.Add(N("192.168.1.77", "AA-AA-AA-00-00-05"));
        await _monitor.RefreshNowAsync();
        var ev = Assert.Single(_events, e => e.Kind == ActivityKind.DeviceAddressChanged);
        Assert.Contains("192.168.1.50", ev.Description);
        Assert.Contains("192.168.1.77", ev.Description);
    }

    [Fact]
    public async Task Stale_entries_are_recently_seen_not_online()
    {
        _neighbors.Entries.Add(N("192.168.1.60", "AA-AA-AA-00-00-06", NeighborState.Stale));
        await _monitor.RefreshNowAsync();
        Assert.Equal(DeviceStatus.RecentlySeen, _monitor.Devices.Single().Status);
    }

    [Fact]
    public async Task Trust_remove_and_clear_history_work()
    {
        _neighbors.Entries.Add(N("192.168.1.70", "AA-AA-AA-00-00-07"));
        _neighbors.Entries.Add(N("192.168.1.71", "AA-AA-AA-00-00-08"));
        await _monitor.RefreshNowAsync();

        await _monitor.SetTrustedAsync("AA-AA-AA-00-00-07", true);
        Assert.True(_monitor.Devices.Single(d => d.MacAddress == "AA-AA-AA-00-00-07").IsTrusted);
        Assert.False(_monitor.Devices.Single(d => d.MacAddress == "AA-AA-AA-00-00-08").IsTrusted);

        // A device that is still in the neighbor cache would simply be discovered again, so it must be gone from the network first.
        _neighbors.Entries.RemoveAll(e => e.MacAddress == "AA-AA-AA-00-00-08");
        await _monitor.RemoveAsync("AA-AA-AA-00-00-08");
        Assert.Single(_monitor.Devices);

        _neighbors.Entries.Clear();
        await _monitor.ClearHistoryAsync();
        Assert.Empty(_monitor.Devices);
        Assert.Empty(await _repo.LoadAllAsync());
    }

    [Fact]
    public async Task History_survives_a_restart_as_offline_devices()
    {
        _neighbors.Entries.Add(N("192.168.1.80", "AA-AA-AA-00-00-09"));
        await _monitor.RefreshNowAsync();

        var second = new DeviceMonitorService(new FakeNeighbors(), _adapters, new NoVendors(), _repo, _trusted,
            new AppStatusService(PrivilegeLevel.StandardUser, "1.0.0"), NullLogger<DeviceMonitorService>.Instance);
        await second.RefreshNowAsync();
        var d = Assert.Single(second.Devices);
        Assert.Equal(DeviceStatus.Offline, d.Status);
        Assert.Equal("192.168.1.80", d.PrimaryAddress);
    }

    [Fact]
    public async Task Probe_refuses_public_addresses()
        => await Assert.ThrowsAsync<ArgumentException>(() => _monitor.ProbeAsync([IPAddress.Parse("8.8.8.8")], null, CancellationToken.None));
}
