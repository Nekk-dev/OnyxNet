namespace OnyxNet.Core.Models;

public enum MapNodeKind
{
    ThisPc,
    Gateway,
    LanDevice,
    RemoteEndpoint,
    /// <summary>Stands for remote hosts that were left out to keep the map readable.</summary>
    Overflow,
}

public sealed record MapConnection(string Key, string Process, string Protocol, int LocalPort, int RemotePort, string State, DateTimeOffset Since);

/// <summary>One node of the map. Everything in it was observed on this computer (connection table, neighbor table, adapter settings).</summary>
public sealed record MapNode(
    string Id,
    MapNodeKind Kind,
    string Label,
    string? Detail,
    string? Address,
    string? DeviceKey,
    bool IsExternal,
    IReadOnlyList<MapConnection> Connections,
    IReadOnlyList<string> Processes)
{
    public int ConnectionCount => Connections.Count;
}

/// <summary>A link from this PC to a node. It exists because a connection was observed, or because the node is a neighbor on the local network.</summary>
public sealed record MapEdge(string ToId, int ConnectionCount, bool Observed);

public sealed record NetworkMapGraph(
    IReadOnlyList<MapNode> Nodes,
    IReadOnlyList<MapEdge> Edges,
    int HiddenRemoteHosts,
    int RemoteHosts,
    int LanNodes,
    int TotalConnections,
    IReadOnlyList<string> ProcessNames)
{
    public static NetworkMapGraph Empty { get; } = new([], [], 0, 0, 0, 0, []);
    public MapNode? Find(string? id) => id is null ? null : Nodes.FirstOrDefault(n => n.Id == id);
}

public enum MapProtocolFilter { All, Tcp, Udp }

public sealed record MapFilter(MapProtocolFilter Protocol = MapProtocolFilter.All, string? Process = null, bool ShowLan = true, bool ShowExternal = true)
{
    public bool IsActive => Protocol != MapProtocolFilter.All || Process is not null;
}
