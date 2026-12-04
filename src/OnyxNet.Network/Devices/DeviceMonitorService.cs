using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Network.Devices;

/// <summary>
/// Passive LAN device discovery from the Windows neighbor table (ARP + IPv6 Neighbor Discovery), merged with local history.
/// It only lists devices Windows has talked to recently; the optional probe (ICMP echo to private addresses) can wake up more of them.
/// Discovery is never complete, and nothing here claims it is.
/// </summary>
public sealed class DeviceMonitorService : BackgroundService, IDeviceMonitor
{
    private const int GraceMisses = 2;
    private const int MaxNameLookupsPerCycle = 16;
    private static readonly TimeSpan NameRetry = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PersistEvery = TimeSpan.FromMinutes(5);

    private readonly INeighborTableReader _neighbors;
    private readonly IAdapterProvider _adapters;
    private readonly IVendorLookup _vendors;
    private readonly IDeviceRepository _repo;
    private readonly ITrustedItemStore _trusted;
    private readonly IAppStatusService _status;
    private readonly ILogger<DeviceMonitorService> _log;

    private readonly SemaphoreSlim _cycleLock = new(1, 1);
    private readonly Dictionary<string, StoredDevice> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _online = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _misses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _hostnames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _nameTried = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTimeOffset> _lastPersist = new(StringComparer.OrdinalIgnoreCase);
    private bool _historyLoaded;
    private bool _firstCycleDone;
    private IReadOnlyList<DeviceSnapshot> _devices = [];

    public DeviceMonitorService(
        INeighborTableReader neighbors, IAdapterProvider adapters, IVendorLookup vendors, IDeviceRepository repo,
        ITrustedItemStore trusted, IAppStatusService status, ILogger<DeviceMonitorService> log)
    {
        _neighbors = neighbors;
        _adapters = adapters;
        _vendors = vendors;
        _repo = repo;
        _trusted = trusted;
        _status = status;
        _log = log;
    }

    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(15);
    public IReadOnlyList<DeviceSnapshot> Devices => _devices;
    public bool IsScanning { get; private set; }
    public string? LastError { get; private set; }
    public bool NeighborTableAvailable { get; private set; } = true;

    public event EventHandler? DevicesUpdated;
    public event EventHandler<ActivityEvent>? ActivityRaised;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try { await RefreshNowAsync(stoppingToken).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.LogError(ex, "Device discovery cycle failed");
                LastError = ex.Message;
            }
        }
        while (await WaitNextAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    private static async Task<bool> WaitNextAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try { return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return false; }
    }

    public async Task RefreshNowAsync(CancellationToken ct = default)
    {
        await _cycleLock.WaitAsync(ct).ConfigureAwait(false);
        try { await RefreshCoreAsync(ct).ConfigureAwait(false); }
        finally { _cycleLock.Release(); }
    }

    private async Task RefreshCoreAsync(CancellationToken ct)
    {
        if (!_historyLoaded)
        {
            foreach (var d in await _repo.LoadAllAsync(ct).ConfigureAwait(false)) _known[d.MacAddress] = d;
            _historyLoaded = true;
        }

        var now = DateTimeOffset.Now;
        var adapters = _adapters.GetAdapters();
        var gateways = adapters.Where(a => a.IsUp).SelectMany(a => a.Gateways).ToHashSet();
        var table = await Task.Run(_neighbors.Read, ct).ConfigureAwait(false);
        NeighborTableAvailable = table.Available;
        LastError = table.Error;

        var trusted = (await _trusted.ListAsync(TrustedKinds.Device, ct).ConfigureAwait(false))
            .Select(t => t.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 1) Current devices from the neighbor table, grouped by MAC.
        var current = new Dictionary<string, Live>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in table.Entries.GroupBy(e => e.MacAddress, StringComparer.OrdinalIgnoreCase))
        {
            var addrs = g.Select(e => e.Address).Distinct().OrderBy(a => a.AddressFamily != AddressFamily.InterNetwork).ThenBy(a => a.IsIPv6LinkLocal).ToList();
            var online = g.Any(e => e.State is NeighborState.Reachable or NeighborState.Permanent);
            var isRouter = addrs.Any(a => gateways.Contains(a.ToString()));
            var routerBasis = isRouter ? "Default gateway of an active adapter"
                : g.Any(e => e.IsRouter) ? "Announces itself as an IPv6 router" : null;
            current[g.Key] = new Live(addrs.Select(a => a.ToString()).ToList(), online, routerBasis, false);
        }

        // 2) This computer: derived from its own adapters, not from the neighbor table.
        foreach (var a in adapters.Where(a => a.IsUp && !a.IsLoopback && a.MacAddress is not null && a.PrimaryIPv4 is not null && a.Type != "Tunnel"))
        {
            current[a.MacAddress!] = new Live(
                a.Addresses.Where(x => !x.Address.IsIPv6LinkLocal || x.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(x => x.Address.ToString()).ToList(), true, null, true);
        }

        // 3) Names (reverse DNS on private addresses) for devices still unnamed.
        await ResolveNamesAsync(current, now, ct).ConfigureAwait(false);

        // 4) Lifecycle events and persistence.
        var events = new List<ActivityEvent>();
        foreach (var (mac, live) in current)
        {
            var primary = live.Addresses.FirstOrDefault();
            if (primary is null) continue;
            var name = _hostnames.GetValueOrDefault(mac);
            var vendor = _vendors.Lookup(mac);
            var type = live.IsThisComputer ? DeviceType.Computer : live.RouterBasis is not null ? DeviceType.Router : DeviceType.Unknown;
            var label = Describe(name, primary, mac, vendor);

            if (!_known.TryGetValue(mac, out var stored))
            {
                stored = new StoredDevice(mac, primary, name, vendor, type, now, now);
                _known[mac] = stored;
                _lastPersist[mac] = now;
                await _repo.UpsertAsync(stored, ct).ConfigureAwait(false);
                if (_firstCycleDone && !live.IsThisComputer)
                    events.Add(new ActivityEvent(now, ActivityKind.DeviceDiscovered, $"New device discovered: {label}.", null, mac));
            }
            else
            {
                var changed = false;
                if (_firstCycleDone && !live.IsThisComputer)
                {
                    if (!_online.Contains(mac) && live.Online)
                        events.Add(new ActivityEvent(now, ActivityKind.DeviceAvailable, $"Previously known device is available again: {label}.", null, mac));
                    if (SameFamily(stored.IpAddress, primary) && stored.IpAddress != primary)
                        events.Add(new ActivityEvent(now, ActivityKind.DeviceAddressChanged, $"IP address of {label} changed from {stored.IpAddress} to {primary}.", null, mac));
                    if (stored.Hostname is not null && name is not null && !string.Equals(stored.Hostname, name, StringComparison.OrdinalIgnoreCase))
                        events.Add(new ActivityEvent(now, ActivityKind.DeviceInfoChanged, $"Name of {mac} changed from {stored.Hostname} to {name}.", null, mac));
                }
                if (stored.IpAddress != primary || (name is not null && stored.Hostname != name) || (vendor is not null && stored.Vendor != vendor) || stored.Type != type)
                    changed = true;

                var next = stored with
                {
                    IpAddress = SameFamily(stored.IpAddress, primary) || stored.IpAddress.Length == 0 ? primary : stored.IpAddress,
                    Hostname = name ?? stored.Hostname,
                    Vendor = vendor ?? stored.Vendor,
                    Type = type != DeviceType.Unknown ? type : stored.Type,
                    LastSeen = now,
                };
                _known[mac] = next;
                // Write on change, and otherwise at most every few minutes, so the database does not grow or churn.
                if (changed || !_lastPersist.TryGetValue(mac, out var last) || now - last > PersistEvery)
                {
                    _lastPersist[mac] = now;
                    await _repo.UpsertAsync(next, ct).ConfigureAwait(false);
                }
            }
            _misses[mac] = 0;
            _online.Add(mac);
        }

        // Devices that were online and are no longer in the table: wait a couple of cycles before calling them gone.
        foreach (var mac in _online.Where(m => !current.ContainsKey(m)).ToList())
        {
            _misses[mac] = _misses.GetValueOrDefault(mac) + 1;
            if (_misses[mac] < GraceMisses) continue;
            _online.Remove(mac);
            _misses.Remove(mac);
            if (_firstCycleDone && _known.TryGetValue(mac, out var s))
                events.Add(new ActivityEvent(now, ActivityKind.DeviceDisappeared,
                    $"Device is no longer visible: {Describe(_hostnames.GetValueOrDefault(mac) ?? s.Hostname, s.IpAddress, mac, s.Vendor)}.", null, mac));
        }

        // 5) Snapshots.
        var snapshots = new List<DeviceSnapshot>();
        foreach (var (mac, stored) in _known)
        {
            current.TryGetValue(mac, out var live);
            var type = live is null ? stored.Type : live.IsThisComputer ? DeviceType.Computer : live.RouterBasis is not null ? DeviceType.Router : stored.Type;
            var basis = live?.IsThisComputer == true ? "This computer"
                : live?.RouterBasis ?? (type == DeviceType.Router ? "Seen as a gateway earlier" : null);
            var addresses = live?.Addresses ?? [stored.IpAddress];
            snapshots.Add(new DeviceSnapshot(
                mac, addresses, addresses.FirstOrDefault(), _hostnames.GetValueOrDefault(mac) ?? stored.Hostname, stored.Vendor ?? _vendors.Lookup(mac),
                MacHelper.IsLocallyAdministered(mac), type, basis,
                live is null ? DeviceStatus.Offline : live.Online ? DeviceStatus.Online : DeviceStatus.RecentlySeen,
                stored.FirstSeen, stored.LastSeen, live?.IsThisComputer == true, trusted.Contains(mac)));
        }
        _devices = snapshots
            .OrderBy(d => d.Status == DeviceStatus.Offline).ThenByDescending(d => d.IsThisComputer).ThenBy(d => IpSortKey(d.PrimaryAddress))
            .ToList();

        _firstCycleDone = true;
        foreach (var e in events) ActivityRaised?.Invoke(this, e);
        DevicesUpdated?.Invoke(this, EventArgs.Empty);
    }

    private async Task ResolveNamesAsync(Dictionary<string, Live> current, DateTimeOffset now, CancellationToken ct)
    {
        foreach (var (mac, live) in current.Where(c => c.Value.IsThisComputer))
            _hostnames[mac] = Environment.MachineName;

        var targets = current
            .Where(c => !c.Value.IsThisComputer && !_hostnames.ContainsKey(c.Key) && (!_nameTried.TryGetValue(c.Key, out var t) || now - t > NameRetry))
            .Select(c => (Mac: c.Key, Ip: c.Value.Addresses.FirstOrDefault(a => IPAddress.TryParse(a, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork)))
            .Where(c => c.Ip is not null)
            .Take(MaxNameLookupsPerCycle)
            .ToList();
        if (targets.Count == 0) return;

        var lookups = targets.Select(async t =>
        {
            _nameTried[t.Mac] = now;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(1.5));
                // Private addresses only: this asks your own router/DNS server, never the internet.
                var entry = await Dns.GetHostEntryAsync(t.Ip!, cts.Token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(entry.HostName) && entry.HostName != t.Ip)
                    _hostnames[t.Mac] = entry.HostName.Split('.')[0];
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException) { }
        });
        await Task.WhenAll(lookups).ConfigureAwait(false);
    }

    public async Task<int> ProbeAsync(IReadOnlyList<IPAddress> hosts, IProgress<(int Done, int Total)>? progress, CancellationToken ct)
    {
        var refused = hosts.FirstOrDefault(h => !SubnetCalculator.IsAllowedScanTarget(h));
        if (refused is not null) throw new ArgumentException($"{refused} is not a private or local address and will not be probed.");
        if (hosts.Count > SubnetCalculator.MaxScanHosts) throw new ArgumentException("Too many addresses to probe at once.");

        var previous = _status.State;
        IsScanning = true;
        _status.SetState(AppState.Scanning, "Probing local network");
        var done = 0;
        var replies = 0;
        try
        {
            await Parallel.ForEachAsync(hosts, new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = ct }, async (host, token) =>
            {
                // One echo request per address. Even if the host blocks ICMP, resolving its MAC fills the neighbor cache.
                using var ping = new Ping();
                try
                {
                    var reply = await ping.SendPingAsync(host, 600).ConfigureAwait(false);
                    if (reply.Status == IPStatus.Success) Interlocked.Increment(ref replies);
                }
                catch (PingException) { }
                var d = Interlocked.Increment(ref done);
                if (d % 8 == 0 || d == hosts.Count) progress?.Report((d, hosts.Count));
            }).ConfigureAwait(false);
        }
        finally
        {
            IsScanning = false;
            _status.SetState(previous == AppState.Scanning ? AppState.Monitoring : previous);
        }

        await Task.Delay(500, CancellationToken.None).ConfigureAwait(false);
        await RefreshNowAsync(ct).ConfigureAwait(false);
        return replies;
    }

    public async Task SetTrustedAsync(string macAddress, bool trusted)
    {
        if (trusted) await _trusted.AddAsync(TrustedKinds.Device, macAddress, "Trusted from Devices").ConfigureAwait(false);
        else await _trusted.RemoveAsync(TrustedKinds.Device, macAddress).ConfigureAwait(false);
        await RefreshNowAsync().ConfigureAwait(false);
    }

    public async Task RemoveAsync(string macAddress)
    {
        await _repo.DeleteAsync(macAddress).ConfigureAwait(false);
        await _cycleLock.WaitAsync().ConfigureAwait(false);
        try { Forget(macAddress); }
        finally { _cycleLock.Release(); }
        await RefreshNowAsync().ConfigureAwait(false);
    }

    public async Task ClearHistoryAsync()
    {
        await _repo.ClearAsync().ConfigureAwait(false);
        await _cycleLock.WaitAsync().ConfigureAwait(false);
        try { foreach (var mac in _known.Keys.ToList()) Forget(mac); }
        finally { _cycleLock.Release(); }
        await RefreshNowAsync().ConfigureAwait(false);
    }

    private void Forget(string mac)
    {
        _known.Remove(mac);
        _online.Remove(mac);
        _misses.Remove(mac);
        _hostnames.Remove(mac);
        _nameTried.Remove(mac);
        _lastPersist.Remove(mac);
    }

    private static string Describe(string? name, string ip, string mac, string? vendor)
        => $"{(string.IsNullOrWhiteSpace(name) ? ip : $"{name} ({ip})")}, {mac}{(vendor is null ? "" : $", {vendor}")}";

    private static bool SameFamily(string a, string b)
        => IPAddress.TryParse(a, out var x) && IPAddress.TryParse(b, out var y) && x.AddressFamily == y.AddressFamily;

    private static string IpSortKey(string? ip)
    {
        if (ip is not null && IPAddress.TryParse(ip, out var a) && a.AddressFamily == AddressFamily.InterNetwork)
            return string.Concat(a.GetAddressBytes().Select(b => b.ToString("D3")));
        return "999" + ip;
    }

    private sealed record Live(List<string> Addresses, bool Online, string? RouterBasis, bool IsThisComputer);

    public override void Dispose()
    {
        _cycleLock.Dispose();
        base.Dispose();
    }
}
