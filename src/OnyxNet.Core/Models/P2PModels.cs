using System.Net;

namespace OnyxNet.Core.Models;

/// <summary>One packet-level observation from the kernel network trace: which process talked to which remote endpoint, and how much.</summary>
public sealed record NetworkFlow(int ProcessId, TransportProtocol Protocol, IPAddress RemoteAddress, int RemotePort, int Bytes, bool IsSend);

/// <summary>What the evidence suggests about a remote endpoint. These are heuristics, never a statement about who is behind the address.</summary>
public enum EndpointClass
{
    Unknown,
    PossibleDirectP2P,
    DedicatedServer,
    Relay,
}

public enum ConfidenceLevel { None, Low, Medium, High }

/// <summary>Everything the classifier looks at for one endpoint. All values were observed on this computer.</summary>
public sealed record EndpointEvidence(
    TransportProtocol Protocol,
    IPAddress RemoteAddress,
    int RemotePort,
    long BytesDown,
    long BytesUp,
    TimeSpan Observed,
    int PublicUdpHighPortPeers);

public sealed record EndpointClassification(EndpointClass Class, int Confidence, string Reason)
{
    public ConfidenceLevel Level => Class == EndpointClass.Unknown ? ConfidenceLevel.None
        : Confidence >= 70 ? ConfidenceLevel.High
        : Confidence >= 40 ? ConfidenceLevel.Medium
        : ConfidenceLevel.Low;
}

/// <summary>How ONYXNET learned about the endpoint.</summary>
public enum EndpointSource
{
    /// <summary>The Windows TCP connection table (needs no special rights; UDP peers are never listed there).</summary>
    ConnectionTable,
    /// <summary>The kernel network trace (administrator): includes UDP peers and byte counts.</summary>
    NetworkTrace,
    Both,
}

public sealed record P2PEndpoint(
    TransportProtocol Protocol,
    string RemoteAddress,
    int RemotePort,
    int ProcessId,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen,
    bool Active,
    long BytesDown,
    long BytesUp,
    bool HasByteCounts,
    bool IsLocalNetwork,
    EndpointSource Source,
    EndpointClassification Classification);

public enum P2PTrackerState
{
    Idle,
    Tracking,
}

public sealed record P2PTarget(string ProcessName, string? ExecutablePath);

public sealed record RunningProgram(string ProcessName, string? ExecutablePath, int ProcessCount, int ConnectionCount);

public sealed record P2PSession(
    long Id,
    string Name,
    string? ExecutablePath,
    DateTimeOffset StartedAt,
    DateTimeOffset? EndedAt,
    int EndpointCount,
    int TcpEndpoints,
    int UdpEndpoints,
    int PossibleP2PEndpoints,
    long BytesDown,
    long BytesUp,
    bool HasByteCounts)
{
    public TimeSpan Duration => (EndedAt ?? DateTimeOffset.UtcNow) - StartedAt;
}

/// <summary>Endpoint row stored with a finished session. The address is kept so the user can look back; it can be deleted any time.</summary>
public sealed record StoredEndpoint(
    string Protocol, string RemoteAddress, int RemotePort,
    DateTimeOffset FirstSeen, DateTimeOffset LastSeen,
    long BytesDown, long BytesUp, string Classification, int Confidence);
