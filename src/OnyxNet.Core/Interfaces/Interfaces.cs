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
