using System.Net.NetworkInformation;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Network.Platform;

/// <summary>
/// Reads per-interface byte counters through System.Net.NetworkInformation, which uses the 64-bit counters of
/// GetIfEntry2 on Windows. Counts all traffic of the interface (IPv4 and IPv6) and needs no elevation.
/// </summary>
public sealed class InterfaceCounterReader : IInterfaceCounterReader
{
    public IReadOnlyList<InterfaceCounters> Read()
    {
        var list = new List<InterfaceCounters>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                var up = nic.OperationalStatus == OperationalStatus.Up;
                var loopback = nic.NetworkInterfaceType == NetworkInterfaceType.Loopback;
                if (!up || loopback) continue;

                var stats = nic.GetIPStatistics();
                long? speed = null;
                try { if (nic.Speed > 0) speed = nic.Speed; } catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException) { }

                list.Add(new InterfaceCounters(nic.Id, nic.Name, nic.Description, nic.NetworkInterfaceType.ToString(),
                    up, loopback, stats.BytesReceived, stats.BytesSent, speed));
            }
            catch (Exception ex) when (ex is NetworkInformationException or InvalidOperationException or PlatformNotSupportedException)
            {
                // The adapter vanished while it was being read; it simply is not part of this sample.
            }
        }
        return list;
    }
}
