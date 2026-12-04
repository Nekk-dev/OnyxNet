using System.Net;

namespace OnyxNet.Core.Models;

/// <summary>NL_NEIGHBOR_STATE as reported by the Windows neighbor table (ARP for IPv4, Neighbor Discovery for IPv6).</summary>
public enum NeighborState
{
    Unreachable = 0,
    Incomplete = 1,
    Probe = 2,
    Delay = 3,
    Stale = 4,
    Reachable = 5,
    Permanent = 6,
}

public sealed record NeighborEntry(IPAddress Address, string MacAddress, int InterfaceIndex, NeighborState State, bool IsRouter);

public enum DeviceType
{
    Unknown,
    Router,
    Computer,
    Laptop,
    Smartphone,
    Printer,
    Server,
}

public enum DeviceStatus
{
    /// <summary>Windows currently considers the neighbor reachable (or it is this computer).</summary>
    Online,
    /// <summary>Still in the neighbor cache but not confirmed reachable (stale / probing).</summary>
    RecentlySeen,
    /// <summary>Remembered from history; not in the neighbor cache now.</summary>
    Offline,
}

/// <summary>A LAN device keyed by MAC address, merged from the neighbor table and the local history.</summary>
public sealed record DeviceSnapshot(
    string MacAddress,
    IReadOnlyList<string> Addresses,
    string? PrimaryAddress,
    string? Hostname,
    string? Vendor,
    bool RandomizedMac,
    DeviceType Type,
    string? TypeBasis,
    DeviceStatus Status,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen,
    bool IsThisComputer,
    bool IsTrusted);

/// <summary>History row persisted for a device.</summary>
public sealed record StoredDevice(
    string MacAddress,
    string IpAddress,
    string? Hostname,
    string? Vendor,
    DeviceType Type,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastSeen);

public sealed record AdapterInfo(
    string Id,
    string Name,
    string Description,
    string Type,
    bool IsUp,
    bool IsLoopback,
    string? MacAddress,
    IReadOnlyList<AdapterAddress> Addresses,
    IReadOnlyList<string> Gateways,
    IReadOnlyList<string> DnsServers,
    long? SpeedBitsPerSecond,
    int InterfaceIndex)
{
    public AdapterAddress? PrimaryIPv4 => Addresses.FirstOrDefault(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);
}

public sealed record AdapterAddress(IPAddress Address, int PrefixLength);
