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

public sealed record PortScanProgress(int Completed, int Total, int OpenFound, string? CurrentHost);

public sealed record PortScanSummary(
    IReadOnlyList<PortScanHit> Hits,
    int HostsScanned,
    int PortsPerHost,
    bool Cancelled,
    TimeSpan Elapsed);
