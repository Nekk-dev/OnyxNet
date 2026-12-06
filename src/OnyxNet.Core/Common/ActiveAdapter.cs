using System.Net.Sockets;
using OnyxNet.Core.Models;

namespace OnyxNet.Core.Common;

public static class ActiveAdapter
{
    /// <summary>The adapter that carries the internet connection: up, not loopback or tunnel, with an IPv4 address and an IPv4 gateway. Wired and Wi-Fi come before anything else.</summary>
    public static AdapterInfo? Pick(IReadOnlyList<AdapterInfo> adapters) => adapters
        .Where(a => a.IsUp && !a.IsLoopback
                    && !a.Type.Contains("Tunnel", StringComparison.OrdinalIgnoreCase)
                    && a.PrimaryIPv4 is not null
                    && a.Gateways.Any(g => System.Net.IPAddress.TryParse(g, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork))
        .OrderBy(a => a.Type.Contains("Ethernet", StringComparison.OrdinalIgnoreCase) || a.Type.Contains("Wireless", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
        .ThenByDescending(a => a.SpeedBitsPerSecond ?? 0)
        .FirstOrDefault();

    public static string? IPv4Gateway(AdapterInfo a) => a.Gateways.FirstOrDefault(g => System.Net.IPAddress.TryParse(g, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork);
}
