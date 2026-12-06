using OnyxNet.Core.Models;

namespace OnyxNet.Core.Interfaces;

/// <summary>Reads the OS connection tables. Implemented on top of the IP Helper API on Windows.</summary>
public interface IConnectionTableReader
{
    /// <summary>Returns raw TCP/UDP records. Never throws for expected failures; reports them via the result.</summary>
    ConnectionTableResult Read();
}

public sealed record ConnectionTableResult(
    IReadOnlyList<ConnectionRecord> Records,
    bool TcpAvailable,
    bool UdpAvailable,
    string? Error,
    bool AccessDenied = false);

public interface IProcessInfoProvider
{
    ProcessDetails Resolve(int processId);

    /// <summary>Drops cache entries for processes that are no longer present.</summary>
    void Prune(IReadOnlySet<int> livePids);
}

public interface IConnectionMonitor
{
    ConnectionSnapshot? Latest { get; }
    EngineState EngineState { get; }
    TimeSpan Interval { get; set; }
    bool IsPaused { get; }
    void Pause();
    void Resume();
    Task RefreshNowAsync(CancellationToken cancellationToken = default);
    event EventHandler<ConnectionSnapshot>? SnapshotUpdated;
    event EventHandler<ActivityEvent>? ActivityRaised;
    event EventHandler? StateChanged;
}

/// <summary>Application-wide state shown in the status bar. Written by services, read by the UI.</summary>
public interface IAppStatusService
{
    AppState State { get; }
    string? Detail { get; }
    PrivilegeLevel Privilege { get; }
    string Version { get; }
    EngineState Engine { get; }
    void SetState(AppState state, string? detail = null);
    void SetEngine(EngineState engine);
    event EventHandler? Changed;
}

public interface ITrustedItemStore
{
    Task<bool> IsTrustedAsync(string kind, string key, CancellationToken ct = default);
    Task AddAsync(string kind, string key, string? note, CancellationToken ct = default);
    Task RemoveAsync(string kind, string key, CancellationToken ct = default);
    Task<IReadOnlyList<TrustedItem>> ListAsync(string? kind = null, CancellationToken ct = default);
}

public sealed record TrustedItem(string Kind, string Key, string? Note, DateTimeOffset AddedAt);

public static class TrustedKinds
{
    public const string Process = "process";
    public const string Device = "device";
}

public interface ISettingsStore
{
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task SetAsync(string key, string value, CancellationToken ct = default);
}

public interface INeighborTableReader
{
    NeighborTableResult Read();
}

public sealed record NeighborTableResult(IReadOnlyList<NeighborEntry> Entries, bool Available, string? Error);

public interface IAdapterProvider
{
    IReadOnlyList<AdapterInfo> GetAdapters();
}

public interface IVendorLookup
{
    /// <summary>True when an OUI database has been loaded.</summary>
    bool IsLoaded { get; }
    string StatusText { get; }
    string? Lookup(string macAddress);
}

public interface IDeviceRepository
{
    Task<IReadOnlyList<StoredDevice>> LoadAllAsync(CancellationToken ct = default);
    Task UpsertAsync(StoredDevice device, CancellationToken ct = default);
    Task DeleteAsync(string macAddress, CancellationToken ct = default);
    Task ClearAsync(CancellationToken ct = default);
}

public interface IDeviceMonitor
{
    IReadOnlyList<DeviceSnapshot> Devices { get; }
    bool IsScanning { get; }
    string? LastError { get; }
    bool NeighborTableAvailable { get; }
    event EventHandler? DevicesUpdated;
    event EventHandler<ActivityEvent>? ActivityRaised;
    Task RefreshNowAsync(CancellationToken ct = default);
    /// <summary>Probes the given hosts with ICMP echo to populate the neighbor cache. Private addresses only.</summary>
    Task<int> ProbeAsync(IReadOnlyList<System.Net.IPAddress> hosts, IProgress<(int Done, int Total)>? progress, CancellationToken ct);
    Task SetTrustedAsync(string macAddress, bool trusted);
    Task RemoveAsync(string macAddress);
    Task ClearHistoryAsync();
}

public interface IPortScanner
{
    Task<PortScanSummary> ScanAsync(
        IReadOnlyList<System.Net.IPAddress> hosts, IReadOnlyList<int> ports, TimeSpan connectTimeout, int maxParallel,
        IProgress<PortScanProgress>? progress, CancellationToken ct, bool allowPublicTargets = false);
}

public sealed record FirewallRuleInfo(string Name, string? ProgramPath, string Protocol, string LocalPorts, string Profiles);

public sealed record FirewallProfileState(string Profile, bool Enabled);

public sealed record FirewallSnapshot(
    bool Available,
    string? Error,
    IReadOnlyList<FirewallProfileState> Profiles,
    IReadOnlyList<FirewallRuleInfo> InboundAllowRules);

/// <summary>Read-only view of Windows Defender Firewall. ONYXNET never changes rules from here.</summary>
public interface IFirewallInspector
{
    Task<FirewallSnapshot> ReadAsync(CancellationToken ct = default);
}

public interface IPublicIpLookup
{
    /// <summary>Contacts an external service. Must only be called after explicit user confirmation.</summary>
    Task<string> LookupAsync(CancellationToken ct = default);
    string ServiceHost { get; }
}

/// <summary>Reads the byte counters of every network interface. Needs no administrator rights.</summary>
public interface IInterfaceCounterReader
{
    IReadOnlyList<InterfaceCounters> Read();
}

public interface ITrafficMonitor
{
    TrafficSnapshot? Latest { get; }
    /// <summary>Recent per-second samples of the combined rate (oldest first), at most <see cref="HistoryCapacity"/>.</summary>
    IReadOnlyList<(double Down, double Up)> RecentRates { get; }
    int HistoryCapacity { get; }
    event EventHandler<TrafficSnapshot>? SnapshotUpdated;
    /// <summary>Writes the open minute to the database now (used before the UI reads history).</summary>
    Task FlushAsync(CancellationToken ct = default);
}

public interface ITrafficRepository
{
    /// <summary>Adds the bytes to the matching minute bucket, creating it if needed.</summary>
    Task AddAsync(IReadOnlyList<TrafficBucket> buckets, CancellationToken ct = default);
    Task<IReadOnlyList<TrafficPoint>> GetMinutesAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);
    Task<IReadOnlyList<AdapterTrafficTotal>> GetAdapterTotalsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);
    Task<IReadOnlyList<ProcessTrafficTotal>> GetProcessTotalsAsync(DateTimeOffset from, DateTimeOffset to, int top, CancellationToken ct = default);
    Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default);
    Task ClearAsync(CancellationToken ct = default);
}

/// <summary>A source of per-process byte counts (the Windows kernel network trace in production).</summary>
public interface INetworkByteSource : IDisposable
{
    event Action<NetworkBytes>? BytesTransferred;
    void Start();
}

public interface IProcessTrafficMonitor
{
    ProcessTrafficState State { get; }
    string? Detail { get; }
    IReadOnlyList<ProcessTraffic> Current { get; }
    event EventHandler? Updated;
    Task FlushAsync(CancellationToken ct = default);
}

public interface ISecurityAlertRepository
{
    Task<IReadOnlyList<SecurityAlert>> LoadAsync(DateTimeOffset since, CancellationToken ct = default);
    Task<long> InsertAsync(SecurityFinding finding, DateTimeOffset now, CancellationToken ct = default);
    Task TouchAsync(long id, DateTimeOffset lastSeen, CancellationToken ct = default);
    Task SetStatusAsync(long id, AlertStatus status, CancellationToken ct = default);
    Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default);
    Task ClearAsync(CancellationToken ct = default);
}

public interface ISecurityMonitor
{
    /// <summary>All alerts of the last 30 days, newest and most severe first.</summary>
    IReadOnlyList<SecurityAlert> Alerts { get; }
    FirewallSnapshot? Firewall { get; }
    DateTimeOffset? LastEvaluated { get; }
    IReadOnlyList<SecurityRuleInfo> Rules { get; }
    event EventHandler? AlertsChanged;
    Task SetStatusAsync(string alertKey, AlertStatus status);
    /// <summary>Adds the process to the trusted list; its connections stop raising process-based alerts.</summary>
    Task TrustProcessAsync(string trustKey, string? note);
    Task RefreshFirewallAsync(CancellationToken ct = default);
    Task ClearHistoryAsync();
}
