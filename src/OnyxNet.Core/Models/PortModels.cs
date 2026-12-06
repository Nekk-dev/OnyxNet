using System.Net;

namespace OnyxNet.Core.Models;

public enum PortKind
{
    ListeningTcp,
    BoundUdp,
    Established,
    OtherTcp,
}

/// <summary>How far a bound local endpoint could be reached. This is about the binding only, not about firewalls, NAT or routers.</summary>
public enum BindingScope
{
    NotApplicable,
    LoopbackOnly,
    AllInterfaces,
    SpecificAddress,
}

public sealed record PortScanHit(IPAddress Host, int Port, string? TypicalService);

/// <summary>
/// Result of one TCP connect attempt. Closed means the host actively refused (a reset came back). Filtered means no answer
/// before the timeout, which is what a firewall or an offline host looks like. Unreachable means the network said it cannot be reached.
/// </summary>
public enum PortState { Open, Closed, Filtered, Unreachable }

public sealed record PortScanResult(IPAddress Host, int Port, PortState State, string? TypicalService);

public sealed record PortScanProgress(int Completed, int Total, int OpenFound, string? CurrentHost);

public sealed record PortScanSummary(
    IReadOnlyList<PortScanHit> Hits,
    int HostsScanned,
    int PortsPerHost,
    bool Cancelled,
    TimeSpan Elapsed,
    IReadOnlyList<PortScanResult> Results);
