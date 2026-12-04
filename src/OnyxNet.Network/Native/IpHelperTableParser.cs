using System.Buffers.Binary;
using System.Net;
using OnyxNet.Core.Models;

namespace OnyxNet.Network.Native;

/// <summary>
/// Pure parsing of the tables returned by GetExtendedTcpTable / GetExtendedUdpTable.
/// Kept free of P/Invoke so the layouts can be unit tested with synthetic buffers on any OS.
///
/// Every table starts with a DWORD entry count followed by fixed-size rows (all fields little-endian):
///   MIB_TCPROW_OWNER_PID   (24 bytes): state, localAddr, localPort, remoteAddr, remotePort, owningPid
///   MIB_TCP6ROW_OWNER_PID  (56 bytes): localAddr[16], localScopeId, localPort, remoteAddr[16], remoteScopeId, remotePort, state, owningPid
///   MIB_UDPROW_OWNER_PID   (12 bytes): localAddr, localPort, owningPid
///   MIB_UDP6ROW_OWNER_PID  (28 bytes): localAddr[16], localScopeId, localPort, owningPid
/// Ports are stored in network byte order inside the low 16 bits of a DWORD.
/// </summary>
public static class IpHelperTableParser
{
    public const int Tcp4RowSize = 24;
    public const int Tcp6RowSize = 56;
    public const int Udp4RowSize = 12;
    public const int Udp6RowSize = 28;

    public static List<ConnectionRecord> ParseTcp4(ReadOnlySpan<byte> table)
        => Parse(table, Tcp4RowSize, row =>
        {
            var state = (TcpConnectionState)U32(row, 0);
            var local = new IPAddress(row.Slice(4, 4));
            var localPort = Port(row, 8);
            var remote = new IPAddress(row.Slice(12, 4));
            var remotePort = Port(row, 16);
            var pid = (int)U32(row, 20);
            return Tcp(local, localPort, remote, remotePort, state, pid);
        });

    public static List<ConnectionRecord> ParseTcp6(ReadOnlySpan<byte> table)
        => Parse(table, Tcp6RowSize, row =>
        {
            var local = new IPAddress(row.Slice(0, 16), (long)U32(row, 16));
            var localPort = Port(row, 20);
            var remote = new IPAddress(row.Slice(24, 16), (long)U32(row, 40));
            var remotePort = Port(row, 44);
            var state = (TcpConnectionState)U32(row, 48);
            var pid = (int)U32(row, 52);
            return Tcp(local, localPort, remote, remotePort, state, pid);
        });

    public static List<ConnectionRecord> ParseUdp4(ReadOnlySpan<byte> table)
        => Parse(table, Udp4RowSize, row => Udp(new IPAddress(row.Slice(0, 4)), Port(row, 4), (int)U32(row, 8)));

    public static List<ConnectionRecord> ParseUdp6(ReadOnlySpan<byte> table)
        => Parse(table, Udp6RowSize, row =>
            Udp(new IPAddress(row.Slice(0, 16), (long)U32(row, 16)), Port(row, 20), (int)U32(row, 24)));

    private delegate ConnectionRecord RowReader(ReadOnlySpan<byte> row);

    private static List<ConnectionRecord> Parse(ReadOnlySpan<byte> table, int rowSize, RowReader read)
    {
        var result = new List<ConnectionRecord>();
        if (table.Length < 4) return result;

        var declared = U32(table, 0);
        // Never trust the declared count more than the buffer we actually have (table may be incomplete/truncated).
        var available = (table.Length - 4) / rowSize;
        var count = (int)Math.Min(declared, (uint)available);

        for (var i = 0; i < count; i++)
        {
            var row = table.Slice(4 + i * rowSize, rowSize);
            result.Add(read(row));
        }
        return result;
    }

    private static ConnectionRecord Tcp(IPAddress local, int lp, IPAddress remote, int rp, TcpConnectionState state, int pid)
        // A listener has no peer: keep RemoteAddress null instead of showing 0.0.0.0:0.
        => state == TcpConnectionState.Listen
            ? new ConnectionRecord(TransportProtocol.Tcp, local, lp, null, 0, state, pid)
            : new ConnectionRecord(TransportProtocol.Tcp, local, lp, remote, rp, state, pid);

    private static ConnectionRecord Udp(IPAddress local, int lp, int pid)
        => new(TransportProtocol.Udp, local, lp, null, 0, null, pid);

    private static uint U32(ReadOnlySpan<byte> s, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(s.Slice(offset, 4));

    /// <summary>Port is network order in the low word of the DWORD.</summary>
    private static int Port(ReadOnlySpan<byte> s, int offset) => BinaryPrimitives.ReadUInt16BigEndian(s.Slice(offset, 2));
}
