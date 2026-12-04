using System.Net;

namespace OnyxNet.Core.Models;

public enum TransportProtocol
{
    Tcp,
    Udp,
}

/// <summary>TCP states as defined by MIB_TCP_STATE (values match the native enumeration).</summary>
public enum TcpConnectionState
{
    Closed = 1,
    Listen = 2,
    SynSent = 3,
    SynReceived = 4,
    Established = 5,
    FinWait1 = 6,
    FinWait2 = 7,
    CloseWait = 8,
    Closing = 9,
    LastAck = 10,
    TimeWait = 11,
    DeleteTcb = 12,
}

/// <summary>
/// One TCP connection / listener or one bound UDP endpoint as reported by the operating system.
/// For UDP the OS only reports the local endpoint, so <see cref="RemoteAddress"/> stays null:
/// ONYXNET never invents a remote peer for UDP.
/// </summary>
public sealed record ConnectionRecord(
    TransportProtocol Protocol,
    IPAddress LocalAddress,
    int LocalPort,
    IPAddress? RemoteAddress,
    int RemotePort,
    TcpConnectionState? State,
    int ProcessId)
{
    public bool IsIPv6 => LocalAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;

    public bool IsListening => Protocol == TransportProtocol.Tcp && State == TcpConnectionState.Listen;

    public bool IsEstablished => Protocol == TransportProtocol.Tcp && State == TcpConnectionState.Established;

    /// <summary>Stable identity used to diff consecutive snapshots.</summary>
    public string Key => string.Create(
        System.Globalization.CultureInfo.InvariantCulture,
        $"{(Protocol == TransportProtocol.Tcp ? 'T' : 'U')}|{LocalAddress}|{LocalPort}|{RemoteAddress}|{RemotePort}|{ProcessId}");
}

/// <summary>Process information resolved for a PID. Fields are null when Windows denied access.</summary>
public sealed record ProcessDetails(int ProcessId, string Name, string? ExecutablePath, bool AccessDenied);

/// <summary>A connection enriched with process details and first-observed time.</summary>
public sealed record ConnectionEntry(
    ConnectionRecord Connection,
    ProcessDetails Process,
    DateTimeOffset FirstObserved);

public sealed record ConnectionSnapshot(
    DateTimeOffset Timestamp,
    IReadOnlyList<ConnectionEntry> Entries,
    bool TcpAvailable,
    bool UdpAvailable,
    string? Error);
