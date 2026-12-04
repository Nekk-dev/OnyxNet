using System.Buffers.Binary;
using System.Net;
using OnyxNet.Core.Models;
using OnyxNet.Network.Native;

namespace OnyxNet.Tests;

public class IpHelperTableParserTests
{
    private static void U32(byte[] b, int off, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(off), v);
    // Port in network byte order, low word of the DWORD.
    private static void PortAt(byte[] b, int off, ushort port) => BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(off), port);

    [Fact]
    public void Tcp4_established_row_is_parsed()
    {
        var t = new byte[4 + IpHelperTableParser.Tcp4RowSize];
        U32(t, 0, 1);
        U32(t, 4, (uint)TcpConnectionState.Established);
        IPAddress.Parse("192.168.1.20").TryWriteBytes(t.AsSpan(8), out _);
        PortAt(t, 12, 51234);
        IPAddress.Parse("93.184.216.34").TryWriteBytes(t.AsSpan(16), out _);
        PortAt(t, 20, 443);
        U32(t, 24, 4242);

        var r = Assert.Single(IpHelperTableParser.ParseTcp4(t));
        Assert.Equal(TransportProtocol.Tcp, r.Protocol);
        Assert.Equal(TcpConnectionState.Established, r.State);
        Assert.Equal(IPAddress.Parse("192.168.1.20"), r.LocalAddress);
        Assert.Equal(51234, r.LocalPort);
        Assert.Equal(IPAddress.Parse("93.184.216.34"), r.RemoteAddress);
        Assert.Equal(443, r.RemotePort);
        Assert.Equal(4242, r.ProcessId);
        Assert.False(r.IsIPv6);
    }

    [Fact]
    public void Tcp4_listener_has_no_remote_endpoint()
    {
        var t = new byte[4 + IpHelperTableParser.Tcp4RowSize];
        U32(t, 0, 1);
        U32(t, 4, (uint)TcpConnectionState.Listen);
        PortAt(t, 12, 8080);
        U32(t, 24, 7);

        var r = Assert.Single(IpHelperTableParser.ParseTcp4(t));
        Assert.True(r.IsListening);
        Assert.Null(r.RemoteAddress);
        Assert.Equal(8080, r.LocalPort);
    }

    [Fact]
    public void Tcp6_row_is_parsed_including_scope_id()
    {
        var t = new byte[4 + IpHelperTableParser.Tcp6RowSize];
        U32(t, 0, 1);
        IPAddress.Parse("::1").TryWriteBytes(t.AsSpan(4), out _);
        U32(t, 20, 0);
        PortAt(t, 24, 5000);
        IPAddress.Parse("2001:db8::5").TryWriteBytes(t.AsSpan(28), out _);
        U32(t, 44, 0);
        PortAt(t, 48, 443);
        U32(t, 52, (uint)TcpConnectionState.TimeWait);
        U32(t, 56, 99);

        var r = Assert.Single(IpHelperTableParser.ParseTcp6(t));
        Assert.True(r.IsIPv6);
        Assert.Equal(TcpConnectionState.TimeWait, r.State);
        Assert.Equal(5000, r.LocalPort);
        Assert.Equal(IPAddress.Parse("2001:db8::5"), r.RemoteAddress);
        Assert.Equal(443, r.RemotePort);
        Assert.Equal(99, r.ProcessId);
    }

    [Fact]
    public void Udp_rows_never_get_a_remote_endpoint()
    {
        var t4 = new byte[4 + IpHelperTableParser.Udp4RowSize];
        U32(t4, 0, 1);
        PortAt(t4, 8, 5353);
        U32(t4, 12, 1234);
        var r4 = Assert.Single(IpHelperTableParser.ParseUdp4(t4));
        Assert.Equal(TransportProtocol.Udp, r4.Protocol);
        Assert.Null(r4.RemoteAddress);
        Assert.Null(r4.State);
        Assert.Equal(5353, r4.LocalPort);
        Assert.Equal(1234, r4.ProcessId);

        var t6 = new byte[4 + IpHelperTableParser.Udp6RowSize];
        U32(t6, 0, 1);
        PortAt(t6, 24, 1900);
        U32(t6, 28, 55);
        var r6 = Assert.Single(IpHelperTableParser.ParseUdp6(t6));
        Assert.True(r6.IsIPv6);
        Assert.Null(r6.RemoteAddress);
        Assert.Equal(1900, r6.LocalPort);
        Assert.Equal(55, r6.ProcessId);
    }

    [Fact]
    public void Truncated_or_empty_buffers_do_not_throw()
    {
        Assert.Empty(IpHelperTableParser.ParseTcp4([]));
        Assert.Empty(IpHelperTableParser.ParseTcp4(new byte[3]));

        // Declares 5 rows but only holds 1: only the complete row is returned.
        var t = new byte[4 + IpHelperTableParser.Tcp4RowSize];
        U32(t, 0, 5);
        U32(t, 4, (uint)TcpConnectionState.Established);
        Assert.Single(IpHelperTableParser.ParseTcp4(t));
    }

    [Fact]
    public void Multiple_rows_are_returned_in_order()
    {
        var t = new byte[4 + 3 * IpHelperTableParser.Udp4RowSize];
        U32(t, 0, 3);
        for (var i = 0; i < 3; i++)
        {
            PortAt(t, 4 + i * 12 + 4, (ushort)(1000 + i));
            U32(t, 4 + i * 12 + 8, (uint)(10 + i));
        }
        var rows = IpHelperTableParser.ParseUdp4(t);
        Assert.Equal([1000, 1001, 1002], rows.Select(r => r.LocalPort));
        Assert.Equal([10, 11, 12], rows.Select(r => r.ProcessId));
    }
}
