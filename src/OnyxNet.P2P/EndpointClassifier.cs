using OnyxNet.Core.Common;
using OnyxNet.Core.Models;

namespace OnyxNet.P2P;

/// <summary>
/// Evidence-based guess of what a remote endpoint is. Every verdict carries a confidence (0-100, never above 85) and a plain
/// explanation of the evidence used. It looks only at what this computer observed: the remote port, the protocol, whether data
/// flowed both ways, how long it lasted and how many similar endpoints the program talks to. It never contacts the endpoint,
/// never looks up who owns an address and cannot see through a relay or VPN.
/// </summary>
public static class EndpointClassifier
{
    public const int MaxConfidence = 85;

    /// <summary>STUN / TURN: the standard ports of NAT-traversal and relay services.</summary>
    private static readonly HashSet<int> RelayPorts = [3478, 3479, 3480, 3481, 5349, 5350, 19302, 19303, 19304, 19305, 19306, 19307, 19308, 19309];

    private static readonly HashSet<int> WebPorts = [80, 443, 8080, 8443];

    private static readonly Dictionary<int, string> InfrastructureUdp = new()
    {
        [53] = "DNS", [123] = "NTP (time)", [443] = "QUIC (HTTP/3)", [853] = "DNS over TLS", [5353] = "mDNS",
    };

    /// <summary>True for a public UDP endpoint on a high port that is not a known service: the shape peer-to-peer traffic has.</summary>
    public static bool IsPeerLikeUdp(EndpointEvidence e) =>
        e.Protocol == TransportProtocol.Udp
        && !IpClassifier.IsLocalOrPrivate(e.RemoteAddress)
        && e.RemotePort >= 1024
        && !RelayPorts.Contains(e.RemotePort);

    public static EndpointClassification Classify(EndpointEvidence e)
    {
        if (IpClassifier.IsLocalOrPrivate(e.RemoteAddress))
            return new(EndpointClass.Unknown, 0, "This address is on your local network (or this computer). It is not an internet peer.");

        var both = e.BytesDown > 0 && e.BytesUp > 0;
        var total = e.BytesDown + e.BytesUp;

        if (RelayPorts.Contains(e.RemotePort))
        {
            var c = 50 + (both ? 15 : 0);
            return new(EndpointClass.Relay, c,
                $"Port {e.RemotePort} is the standard port of STUN/TURN services, which help two players connect or forward their traffic. " +
                "This is a hint from the port number only. If it is a relay, the real peer behind it cannot be seen.");
        }

        if (e.Protocol == TransportProtocol.Tcp && WebPorts.Contains(e.RemotePort))
            return new(EndpointClass.DedicatedServer, 55,
                $"A TCP connection to the web port {e.RemotePort} of a public address. Programs use this for central services such as login, " +
                "matchmaking, updates or content delivery, not for direct connections to other players.");

        if (e.Protocol == TransportProtocol.Udp && InfrastructureUdp.TryGetValue(e.RemotePort, out var service))
            return new(EndpointClass.DedicatedServer, 55,
                $"UDP port {e.RemotePort} is used by {service}, a service run by a server, not by another player.");

        if (e.Protocol == TransportProtocol.Udp && e.RemotePort >= 1024)
        {
            if (!both)
                return new(EndpointClass.Unknown, 0,
                    "Data has only been seen in one direction so far, which is not enough to tell a game server from a peer.");

            var peers = Math.Max(1, e.PublicUdpHighPortPeers);
            var sustained = e.Observed >= TimeSpan.FromSeconds(30);

            if (peers == 1)
            {
                var c = 30 + (sustained ? 10 : 0) + (total >= 100_000 ? 5 : 0);
                return new(EndpointClass.DedicatedServer, Math.Min(c, MaxConfidence),
                    $"The program exchanges UDP data both ways with exactly one public address on port {e.RemotePort}. " +
                    "That is the usual pattern of a game server, but a single direct peer looks the same.");
            }

            var score = 25 + 10 * Math.Min(peers - 1, 4) + (sustained ? 10 : 0) + (total >= 20_000 ? 5 : 0);
            return new(EndpointClass.PossibleDirectP2P, Math.Min(score, MaxConfidence),
                $"UDP data flows both ways with a public address on port {e.RemotePort}, and the program talks to {peers} such addresses at the same time. " +
                "Many simultaneous high-port UDP partners is typical of peer-to-peer games. It is not proof: relays and some servers look the same.");
        }

        return new(EndpointClass.Unknown, 0, "There is not enough evidence to classify this endpoint. Custom ports on their own say little.");
    }

    public static string LevelText(EndpointClassification c) => c.Level switch
    {
        ConfidenceLevel.High => "High",
        ConfidenceLevel.Medium => "Medium",
        ConfidenceLevel.Low => "Low",
        _ => "—",
    };

    public static string ClassText(EndpointClass c) => c switch
    {
        EndpointClass.PossibleDirectP2P => "Possible Direct P2P",
        EndpointClass.DedicatedServer => "Dedicated Server",
        EndpointClass.Relay => "Relay",
        _ => "Unknown",
    };
}
