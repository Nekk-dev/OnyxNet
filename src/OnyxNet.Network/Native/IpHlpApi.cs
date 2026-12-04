using System.Runtime.InteropServices;

namespace OnyxNet.Network.Native;

/// <summary>P/Invoke declarations for iphlpapi.dll. Callers must check OperatingSystem.IsWindows().</summary>
internal static partial class IpHlpApi
{
    public const int AF_UNSPEC = 0;
    public const int AF_INET = 2;
    public const int AF_INET6 = 23;

    public const int ERROR_SUCCESS = 0;
    public const int ERROR_ACCESS_DENIED = 5;
    public const int ERROR_INSUFFICIENT_BUFFER = 122;

    /// <summary>TCP_TABLE_OWNER_PID_ALL: all connections with the owning PID.</summary>
    public const int TCP_TABLE_OWNER_PID_ALL = 5;

    /// <summary>UDP_TABLE_OWNER_PID: all bound UDP endpoints with the owning PID.</summary>
    public const int UDP_TABLE_OWNER_PID = 1;

    [LibraryImport("iphlpapi.dll")]
    public static unsafe partial uint GetExtendedTcpTable(
        byte* pTcpTable, ref uint pdwSize, [MarshalAs(UnmanagedType.Bool)] bool bOrder, int ulAf, int tableClass, uint reserved);

    [LibraryImport("iphlpapi.dll")]
    public static unsafe partial uint GetExtendedUdpTable(
        byte* pUdpTable, ref uint pdwSize, [MarshalAs(UnmanagedType.Bool)] bool bOrder, int ulAf, int tableClass, uint reserved);

    /// <summary>Retrieves the IPv4 + IPv6 neighbor table (ARP cache and Neighbor Discovery cache). The memory must be released with FreeMibTable.</summary>
    [LibraryImport("iphlpapi.dll")]
    public static partial uint GetIpNetTable2(int family, out IntPtr table);

    [LibraryImport("iphlpapi.dll")]
    public static partial void FreeMibTable(IntPtr memory);
}
