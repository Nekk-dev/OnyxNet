namespace OnyxNet.Core.Models;

/// <summary>Raw byte counters of one network interface as reported by Windows (monotonic since the adapter came up).</summary>
public sealed record InterfaceCounters(
    string AdapterId, string Name, string Description, string Type, bool IsUp, bool IsLoopback,
    long BytesReceived, long BytesSent, long? LinkSpeedBitsPerSecond);

/// <summary>Current measured rate and session totals of one adapter.</summary>
public sealed record AdapterTraffic(
    string AdapterId, string Name, string Description, string Type, bool IsUp,
    double DownloadBytesPerSecond, double UploadBytesPerSecond,
    long SessionBytesDown, long SessionBytesUp, long? LinkSpeedBitsPerSecond);

/// <summary>
/// One traffic reading. Totals are the sum over all non-loopback adapters that are up. Traffic that is carried by
/// more than one adapter (for example a VPN adapter on top of Wi-Fi) is counted once per adapter.
/// </summary>
public sealed record TrafficSnapshot(
    DateTimeOffset Timestamp,
    bool Available,
    string? Error,
    double DownloadBytesPerSecond,
    double UploadBytesPerSecond,
    long SessionBytesDown,
    long SessionBytesUp,
    DateTimeOffset SessionStarted,
    IReadOnlyList<AdapterTraffic> Adapters);

/// <summary>Bytes transferred by one adapter during one UTC minute. Measured from interface counters.</summary>
public sealed record TrafficBucket(DateTimeOffset MinuteStart, string AdapterId, long BytesDown, long BytesUp, string? AdapterName = null);

public sealed record TrafficPoint(DateTimeOffset Start, long BytesDown, long BytesUp);

public sealed record AdapterTrafficTotal(string AdapterId, string Name, long BytesDown, long BytesUp);

public enum TrafficRange { LastHour, Last24Hours, Last7Days, Last30Days }
