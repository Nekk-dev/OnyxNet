using System.Net;
using OnyxNet.Core.Models;

namespace OnyxNet.Core.Common;

/// <summary>
/// Builds the network map from data this computer already has: the TCP connection table, the neighbor table (devices) and the
/// adapter settings (gateways). It never invents nodes, paths or locations. UDP sockets have no remote address in Windows, so they
/// cannot appear as remote nodes.
/// </summary>
public static class NetworkMapBuilder
{
    public const string PcId = "pc";
    public const string OverflowId = "more";
    public const int MaxRemoteNodes = 120;

    public static NetworkMapGraph Build(
        ConnectionSnapshot? snapshot,
        IReadOnlyList<DeviceSnapshot> devices,
        IReadOnlyList<AdapterInfo> adapters,
        MapFilter filter,
        string machineName,
        Func<string, string>? mask = null)
    {
        mask ??= static s => s;
        var all = snapshot?.Entries ?? [];

        var names = all.Select(e => e.Process.Name).Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();

        // Observed remote hosts: established-style TCP connections with a real remote address.
        var observed = all
            .Where(e => e.Connection.Protocol == TransportProtocol.Tcp
                        && !e.Connection.IsListening
                        && e.Connection.RemoteAddress is { } r
                        && !IPAddress.IsLoopback(r) && !r.Equals(IPAddress.Any) && !r.Equals(IPAddress.IPv6Any)
                        && e.Connection.State is not (TcpConnectionState.Closed or TcpConnectionState.DeleteTcb))
            .ToList();
        if (filter.Protocol == MapProtocolFilter.Udp) observed = [];
        if (filter.Process is not null) observed = observed.Where(e => string.Equals(e.Process.Name, filter.Process, StringComparison.OrdinalIgnoreCase)).ToList();

        var nodes = new List<MapNode> { new(PcId, MapNodeKind.ThisPc, machineName, "This computer", null, null, false, [], []) };
        var edges = new List<MapEdge>();

        // Connections grouped by remote address, then matched to a known LAN device or gateway when the address belongs to one.
        var byRemote = observed.GroupBy(e => NormalizeAddress(e.Connection.RemoteAddress!)).ToDictionary(g => g.Key, g => g.ToList());

        var gatewayIps = adapters.Where(a => a.IsUp && !a.IsLoopback).SelectMany(a => a.Gateways).Distinct().ToList();
        var claimed = new HashSet<string>();
        var lanNodes = 0;

        if (filter.ShowLan)
        {
            var consumedDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var gw in gatewayIps)
            {
                var device = devices.FirstOrDefault(d => d.Addresses.Contains(gw));
                if (device is not null) consumedDevices.Add(device.MacAddress);
                var conns = byRemote.GetValueOrDefault(gw) ?? [];
                claimed.Add(gw);
                if (filter.IsActive && conns.Count == 0) continue;
                var detail = string.Join(" · ", new[] { device?.Hostname, device?.Vendor }.Where(s => !string.IsNullOrWhiteSpace(s)));
                nodes.Add(MakeNode("gw:" + gw, MapNodeKind.Gateway, "Gateway", Join(mask(gw), detail), gw, device?.MacAddress, false, conns));
                edges.Add(new MapEdge("gw:" + gw, conns.Count, conns.Count > 0));
                lanNodes++;
            }

            foreach (var d in devices.Where(d => !d.IsThisComputer && d.Status != DeviceStatus.Offline && !consumedDevices.Contains(d.MacAddress)))
            {
                var ips = d.Addresses.Where(byRemote.ContainsKey).ToList();
                var conns = ips.SelectMany(ip => byRemote[ip]).ToList();
                foreach (var ip in ips) claimed.Add(ip);
                if (filter.IsActive && conns.Count == 0) continue;
                var label = d.Hostname ?? d.Vendor ?? d.PrimaryAddress ?? d.MacAddress;
                var detail = d.PrimaryAddress is null ? d.Type.ToString() : Join(mask(d.PrimaryAddress), d.Type == DeviceType.Unknown ? null : d.Type.ToString());
                nodes.Add(MakeNode("dev:" + d.MacAddress, MapNodeKind.LanDevice, label, detail, d.PrimaryAddress, d.MacAddress, false, conns));
                edges.Add(new MapEdge("dev:" + d.MacAddress, conns.Count, conns.Count > 0));
                lanNodes++;
            }
        }

        // Remaining observed hosts: private ones are LAN hosts that are not in the device list, the rest are remote endpoints.
        var rest = byRemote.Where(p => !claimed.Contains(p.Key)).ToList();
        var lanRest = rest.Where(p => IpClassifier.IsLocalOrPrivate(IPAddress.Parse(p.Key))).OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
        var external = rest.Where(p => !IpClassifier.IsLocalOrPrivate(IPAddress.Parse(p.Key)))
            .OrderByDescending(p => p.Value.Count).ThenBy(p => p.Key, StringComparer.Ordinal).ToList();

        if (filter.ShowLan)
        {
            foreach (var p in lanRest)
            {
                nodes.Add(MakeNode("lan:" + p.Key, MapNodeKind.LanDevice, mask(p.Key), "Not in the device list", p.Key, null, false, p.Value));
                edges.Add(new MapEdge("lan:" + p.Key, p.Value.Count, true));
                lanNodes++;
            }
        }

        var hidden = 0;
        var shownExternal = 0;
        if (filter.ShowExternal)
        {
            foreach (var p in external.Take(MaxRemoteNodes))
            {
                nodes.Add(MakeNode("ext:" + p.Key, MapNodeKind.RemoteEndpoint, mask(p.Key),
                    string.Join(", ", p.Value.Select(e => e.Connection.RemotePort).Distinct().OrderBy(x => x).Take(4).Select(x => ":" + x)),
                    p.Key, null, true, p.Value));
                edges.Add(new MapEdge("ext:" + p.Key, p.Value.Count, true));
                shownExternal++;
            }
            hidden = Math.Max(0, external.Count - MaxRemoteNodes);
            if (hidden > 0)
            {
                var more = external.Skip(MaxRemoteNodes).SelectMany(p => p.Value).ToList();
                nodes.Add(MakeNode(OverflowId, MapNodeKind.Overflow, $"+{hidden:N0} more", "Left out to keep the map readable", null, null, true, more));
                edges.Add(new MapEdge(OverflowId, more.Count, true));
            }
        }

        return new NetworkMapGraph(nodes, edges, hidden, shownExternal + hidden, lanNodes, observed.Count, names);
    }

    private static string Join(string a, string? b) => string.IsNullOrWhiteSpace(b) ? a : $"{a} · {b}";

    private static string NormalizeAddress(IPAddress a) => (a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a).ToString();

    private static MapNode MakeNode(string id, MapNodeKind kind, string label, string? detail, string? address, string? deviceKey, bool external, List<ConnectionEntry> conns)
    {
        var list = conns
            .Select(e => new MapConnection(e.Connection.Key, e.Process.Name, "TCP", e.Connection.LocalPort, e.Connection.RemotePort,
                e.Connection.State?.ToString() ?? "", e.FirstObserved))
            .OrderBy(c => c.Process, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.RemotePort).ToList();
        var procs = list.Select(c => c.Process).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        return new MapNode(id, kind, label, detail, address, deviceKey, external, list, procs);
    }
}

/// <summary>Deterministic radial layout: this PC in the middle, the local network on an inner ring, remote hosts on outer rings.</summary>
public static class NetworkMapLayout
{
    public const double InnerRadius = 190;
    public const double OuterRadius = 380;
    public const double RingStep = 70;
    public const int PerRing = 28;

    public static IReadOnlyDictionary<string, (double X, double Y)> Compute(NetworkMapGraph graph)
    {
        var result = new Dictionary<string, (double X, double Y)> { [NetworkMapBuilder.PcId] = (0, 0) };

        var inner = graph.Nodes.Where(n => n.Kind is MapNodeKind.Gateway or MapNodeKind.LanDevice).ToList();
        PlaceRing(result, inner, InnerRadius, startAngle: -Math.PI / 2);

        // Remote hosts are grouped by their main program, so related hosts sit next to each other.
        var outer = graph.Nodes
            .Where(n => n.Kind is MapNodeKind.RemoteEndpoint or MapNodeKind.Overflow)
            .OrderBy(n => n.Kind == MapNodeKind.Overflow ? 1 : 0)
            .ThenBy(n => n.Processes.FirstOrDefault() ?? "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(n => n.Id, StringComparer.Ordinal)
            .ToList();
        var ring = 0;
        for (var i = 0; i < outer.Count; i += PerRing, ring++)
        {
            var chunk = outer.Skip(i).Take(PerRing).ToList();
            PlaceRing(result, chunk, OuterRadius + ring * RingStep, startAngle: -Math.PI / 2 + (ring % 2) * Math.PI / PerRing);
        }
        return result;
    }

    private static void PlaceRing(Dictionary<string, (double X, double Y)> result, List<MapNode> nodes, double radius, double startAngle)
    {
        if (nodes.Count == 0) return;
        // A ring with few nodes keeps its radius; the angle step is always an even share of the circle.
        for (var i = 0; i < nodes.Count; i++)
        {
            var a = startAngle + 2 * Math.PI * i / nodes.Count;
            result[nodes[i].Id] = (Math.Cos(a) * radius, Math.Sin(a) * radius);
        }
    }
}
