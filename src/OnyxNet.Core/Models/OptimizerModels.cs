namespace OnyxNet.Core.Models;

public sealed record PingTarget(string Id, string Label, string Address, bool IsGateway);

/// <summary>Result of sending a series of echo requests to one target. Times are round trips in milliseconds.</summary>
public sealed record LatencyResult(
    PingTarget Target, int Sent, int Received,
    double? MinMs, double? AvgMs, double? MaxMs, double? JitterMs, double LossPercent, string? Error);

/// <summary>How fast one DNS server answered a repeated query. The query is the same each time, so the server's cache answers and the time is essentially the network round trip.</summary>
public sealed record DnsTimingResult(string Label, string Address, bool IsCurrent, int Attempts, int Answered, double? MedianMs, string? Error);

public sealed record DiagnosticsReport(
    DateTimeOffset At,
    string? AdapterName,
    string? AdapterType,
    long? LinkSpeedBitsPerSecond,
    IReadOnlyList<LatencyResult> Latency,
    IReadOnlyList<DnsTimingResult> Dns,
    IReadOnlyList<string> Findings);

public enum TweakStatus
{
    /// <summary>This computer or adapter has no such setting.</summary>
    NotApplicable,
    /// <summary>Already in the state the tweak would set (or in its default). Nothing to do.</summary>
    AlreadyOptimal,
    Available,
    /// <summary>ONYXNET changed it and holds the original value, so it can be restored.</summary>
    Applied,
    /// <summary>The state could not be read.</summary>
    Unknown,
}

public sealed record TweakOption(string Value, string Label);

public sealed record TweakInfo(
    string Id,
    string Title,
    string What,
    string Limits,
    string Risk,
    TweakStatus Status,
    string Current,
    string? Detail,
    bool RequiresRestart,
    string ExactChange,
    IReadOnlyList<TweakOption> Options)
{
    public bool CanApply => Status == TweakStatus.Available;
    public bool CanRevert => Status == TweakStatus.Applied;
}

public sealed record TweakResult(bool Success, string Message);

public sealed record CommandResult(int ExitCode, string Output, string Error)
{
    public bool Ok => ExitCode == 0;
}

/// <summary>The original state of every setting ONYXNET can change, for the active adapter, at one moment. Values are kept as text; null means "no value was set".</summary>
public sealed record SettingsSnapshot(
    string Id,
    DateTimeOffset At,
    string Label,
    string AdapterId,
    string AdapterName,
    IReadOnlyDictionary<string, IReadOnlyDictionary<string, string?>> Tweaks);

public sealed record LoadPhaseResult(
    string Name, int Sent, int Received, double? AvgMs, double? MaxMs, double LossPercent, double? ThroughputMbps, string? Error);

/// <summary>Latency of the same target while idle and while the line is kept busy (download, then upload).</summary>
public sealed record BufferbloatReport(
    DateTimeOffset At,
    string Target,
    LoadPhaseResult Idle,
    LoadPhaseResult Download,
    LoadPhaseResult Upload,
    string Grade,
    IReadOnlyList<string> Findings);

public sealed record MtuResult(int? PathMtu, string? Error, IReadOnlyList<string> Notes);
