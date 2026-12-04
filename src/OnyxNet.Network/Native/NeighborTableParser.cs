using System.Buffers.Binary;
using System.Net;
using OnyxNet.Core.Common;
using OnyxNet.Core.Models;

namespace OnyxNet.Network.Native;

/// <summary>
/// Parses MIB_IPNET_TABLE2 as returned by GetIpNetTable2. Pure and OS independent so it can be tested with synthetic buffers.
///
/// Layout (x86 and x64 are identical because NET_LUID forces 8-byte alignment):
///   header: ULONG NumEntries, 4 bytes padding            -> rows start at offset 8
///   MIB_IPNET_ROW2 (88 bytes):
///     0   SOCKADDR_INET Address (28)       family at 0; IPv4 address at 4; IPv6 address at 8
///     28  NET_IFINDEX InterfaceIndex (4)
///     32  NET_LUID InterfaceLuid (8)
///     40  UCHAR PhysicalAddress[32]
///     72  ULONG PhysicalAddressLength
///     76  NL_NEIGHBOR_STATE State
///     80  UCHAR Flags (bit0 IsRouter, bit1 IsUnreachable)
///     84  ULONG ReachabilityTime
/// </summary>
public static class NeighborTableParser
{
    public const int HeaderSize = 8;
    public const int RowSize = 88;
    private const int AF_INET = 2;
    private const int AF_INET6 = 23;

    public static List<NeighborEntry> Parse(ReadOnlySpan<byte> table)
    {
        var result = new List<NeighborEntry>();
        if (table.Length < HeaderSize) return result;

        var declared = BinaryPrimitives.ReadUInt32LittleEndian(table);
        var count = (int)Math.Min(declared, (uint)((table.Length - HeaderSize) / RowSize));

        for (var i = 0; i < count; i++)
        {
            var row = table.Slice(HeaderSize + i * RowSize, RowSize);
            if (TryReadRow(row, out var entry)) result.Add(entry);
        }
        return result;
    }

    private static bool TryReadRow(ReadOnlySpan<byte> row, out NeighborEntry entry)
    {
        entry = null!;
        var family = BinaryPrimitives.ReadUInt16LittleEndian(row);
        IPAddress address;
        if (family == AF_INET) address = new IPAddress(row.Slice(4, 4));
        else if (family == AF_INET6) address = new IPAddress(row.Slice(8, 16), (long)BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(24, 4)));
        else return false;

        var ifIndex = (int)BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(28, 4));
        var macLen = (int)BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(72, 4));
        var state = (NeighborState)BinaryPrimitives.ReadUInt32LittleEndian(row.Slice(76, 4));
        var flags = row[80];

        // Only Ethernet-style 6 byte addresses identify a device. Entries without a resolved MAC are not devices.
        if (macLen != 6 || state is NeighborState.Unreachable or NeighborState.Incomplete) return false;
        var mac = row.Slice(40, 6);
        if (!mac.ContainsAnyExcept((byte)0xFF) || !mac.ContainsAnyExcept((byte)0x00)) return false;

        // Multicast / broadcast "neighbors" (224.0.0.0/4, 255.255.255.255, ff00::/8) are bookkeeping entries, not devices.
        if (IsMulticastOrBroadcast(address)) return false;
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return false;

        entry = new NeighborEntry(address, MacHelper.Format(mac), ifIndex, state, (flags & 0x01) != 0);
        return true;
    }

    private static bool IsMulticastOrBroadcast(IPAddress a)
    {
        if (a.IsIPv6Multicast) return true;
        if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
            return a.GetAddressBytes()[0] >= 224;
        return false;
    }
}
