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
    /// <summary>Remote endpoint of each send/receive. Raised for the same events as <see cref="BytesTransferred"/>.</summary>
    event Action<NetworkFlow>? FlowObserved;
    void Start();
}

public interface IProcessTrafficMonitor
{
    ProcessTrafficState State { get; }
    string? Detail { get; }
    IReadOnlyList<ProcessTraffic> Current { get; }
    event EventHandler? Updated;
    /// <summary>Raised on the trace thread for every observed send/receive while the trace runs. Handlers must be fast.</summary>
    event Action<NetworkFlow>? FlowObserved;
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
    /// <summary>Alerts below this risk are not raised (alert sensitivity). Low shows everything.</summary>
    RiskLevel MinimumRisk { get; }
    Task SetMinimumRiskAsync(RiskLevel level);
    Task SetStatusAsync(string alertKey, AlertStatus status);
    /// <summary>Adds the process to the trusted list; its connections stop raising process-based alerts.</summary>
    Task TrustProcessAsync(string trustKey, string? note);
    Task RefreshFirewallAsync(CancellationToken ct = default);
    Task ClearHistoryAsync();
}

public interface IGameSessionRepository
{
    Task<long> InsertAsync(P2PSession session, CancellationToken ct = default);
    Task UpdateAsync(P2PSession session, IReadOnlyList<StoredEndpoint> endpoints, CancellationToken ct = default);
    Task<IReadOnlyList<P2PSession>> LoadAsync(int limit, CancellationToken ct = default);
    Task<IReadOnlyList<StoredEndpoint>> LoadEndpointsAsync(long sessionId, CancellationToken ct = default);
    Task DeleteAsync(long id, CancellationToken ct = default);
    Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct = default);
    Task ClearAsync(CancellationToken ct = default);
}

public interface IRunningProcessLister
{
    /// <summary>Process ids that currently run an executable with this name (without ".exe").</summary>
    IReadOnlyList<int> FindByName(string processName);
}

public interface IP2PTracker
{
    P2PTrackerState State { get; }
    P2PTarget? Target { get; }
    DateTimeOffset? StartedAt { get; }
    IReadOnlyList<P2PEndpoint> Endpoints { get; }
    /// <summary>True when the kernel network trace delivers UDP peers and byte counts.</summary>
    bool NetworkTraceAvailable { get; }
    string? Notice { get; }
    int OpenUdpSockets { get; }
    bool TargetRunning { get; }
    event EventHandler? Updated;
    IReadOnlyList<RunningProgram> GetRunningPrograms();
    void Start(P2PTarget target);
    /// <summary>Ends the current session, saves it and returns it (null when nothing was tracked).</summary>
    Task<P2PSession?> StopAsync();
}

/// <summary>Privacy Mode: hides the host part of remote addresses on the P2P Tracker and Network Map. Display only.</summary>
public interface IPrivacySettings
{
    bool MaskAddresses { get; }
    string Address(string address);
    event EventHandler? Changed;
    Task SetMaskAddressesAsync(bool value);
}

public interface IDatabaseMaintenance
{
    long SizeBytes { get; }
    /// <summary>Rewrites the database file without the free space left by deleted rows (SQLite VACUUM).</summary>
    Task<(long Before, long After)> CompactAsync(CancellationToken ct = default);
}

/// <summary>
/// Traffic by protocol and by remote address since ONYXNET started, built from the network trace. Kept in memory only and
/// never written to disk, because it would amount to a browsing log of the whole computer.
/// </summary>
public interface IFlowSummary
{
    FlowSummarySnapshot Snapshot(int top);
    void Reset();
}

public interface INetworkDiagnostics
{
    /// <summary>Measures loss, latency and jitter to the router and to public addresses and times DNS servers. Contacts external servers, so call it only after the user agreed.</summary>
    Task<DiagnosticsReport> RunAsync(IProgress<string>? progress, CancellationToken ct);
    IReadOnlyList<PingTarget> PlannedTargets();
}

public interface ISystemCommandRunner
{
    /// <summary>Runs a Windows PowerShell script. Values are passed through environment variables (never spliced into the script).</summary>
    Task<CommandResult> RunPowerShellAsync(string script, IReadOnlyDictionary<string, string>? environment, CancellationToken ct);
}

/// <summary>Read/write access to the HKEY_LOCAL_MACHINE registry, paths relative to HKLM.</summary>
public interface IMachineRegistry
{
    int? GetDword(string path, string name);
    string? GetString(string path, string name);
    void SetDword(string path, string name, int value);
    void DeleteValue(string path, string name);
    IReadOnlyList<string> GetSubKeyNames(string path);
}

/// <summary>Tests that keep the line busy or probe the path. They contact external servers, so callers ask the user first.</summary>
public interface INetworkLoadTest
{
    /// <summary>Addresses and hosts that a bufferbloat run contacts (shown to the user before it starts).</summary>
    IReadOnlyList<string> Contacts { get; }
    Task<BufferbloatReport> RunBufferbloatAsync(IProgress<string>? progress, CancellationToken ct);
    Task<MtuResult> RunMtuAsync(CancellationToken ct);
}

public interface INetworkTweaks
{
    // Snapshots: every setting ONYXNET can change, read before a change. Stored locally; exportable as a file.
    Task<IReadOnlyList<SettingsSnapshot>> ListSnapshotsAsync(CancellationToken ct = default);
    Task<SettingsSnapshot> CreateSnapshotAsync(string label, CancellationToken ct = default);
    /// <summary>Puts every setting in the snapshot back (needs administrator rights).</summary>
    Task<TweakResult> RestoreSnapshotAsync(SettingsSnapshot snapshot, CancellationToken ct = default);
    /// <summary>Asks Windows to create a System Restore point. Fails with Windows' own reason when System Protection is off.</summary>
    Task<TweakResult> CreateRestorePointAsync(CancellationToken ct = default);
    /// <summary>Restarts the active network adapter (the connection drops for a few seconds). Needs administrator rights.</summary>
    Task<TweakResult> RestartAdapterAsync(CancellationToken ct = default);

    bool CanChangeSystem { get; }
    string? ActiveAdapterName { get; }
    Task<IReadOnlyList<TweakInfo>> ReadAsync(CancellationToken ct = default);
    Task<TweakResult> ApplyAsync(string id, string? option, CancellationToken ct = default);
    Task<TweakResult> RevertAsync(string id, CancellationToken ct = default);
}
