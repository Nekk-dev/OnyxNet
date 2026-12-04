using System.Net.NetworkInformation;
using System.Net.Sockets;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Network.Platform;

/// <summary>Enumerates network adapters through System.Net.NetworkInformation (which wraps GetAdaptersAddresses). Disabled or vanishing adapters never throw.</summary>
public sealed class AdapterProvider : IAdapterProvider
{
    public IReadOnlyList<AdapterInfo> GetAdapters()
    {
        NetworkInterface[] all;
        try { all = NetworkInterface.GetAllNetworkInterfaces(); }
        catch (NetworkInformationException) { return []; }

        var list = new List<AdapterInfo>();
        foreach (var nic in all)
        {
            try { list.Add(Describe(nic)); }
            catch (Exception ex) when (ex is NetworkInformationException or InvalidOperationException or PlatformNotSupportedException)
            {
                // The adapter was disabled or removed while we were reading it: skip it.
            }
        }
        return list;
    }

    private static AdapterInfo Describe(NetworkInterface nic)
    {
        var props = nic.GetIPProperties();
        var addresses = props.UnicastAddresses
            .Where(u => u.Address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6)
            .Select(u => new AdapterAddress(u.Address, u.PrefixLength))
            .ToList();

        var mac = nic.GetPhysicalAddress().GetAddressBytes();
        long? speed = null;
        try { if (nic.Speed > 0) speed = nic.Speed; } catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException) { }

        var index = 0;
        try { index = props.GetIPv4Properties()?.Index ?? 0; } catch (NetworkInformationException) { }

        return new AdapterInfo(
            nic.Id, nic.Name, nic.Description, nic.NetworkInterfaceType.ToString(),
            nic.OperationalStatus == OperationalStatus.Up,
            nic.NetworkInterfaceType == NetworkInterfaceType.Loopback,
            mac.Length == 6 ? MacHelper.Format(mac) : null,
            addresses,
            props.GatewayAddresses.Select(g => g.Address.ToString()).Where(g => g != "0.0.0.0" && g != "::").ToList(),
            props.DnsAddresses.Select(d => d.ToString()).ToList(),
            speed, index);
    }
}
