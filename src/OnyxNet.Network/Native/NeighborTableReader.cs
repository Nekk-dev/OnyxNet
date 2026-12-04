using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using OnyxNet.Core.Interfaces;

namespace OnyxNet.Network.Native;

/// <summary>Reads the Windows neighbor table with GetIpNetTable2 (IPv4 ARP cache and IPv6 Neighbor Discovery). Works without administrator rights.</summary>
public sealed class NeighborTableReader : INeighborTableReader
{
    private const uint NO_ERROR = 0;
    private readonly ILogger<NeighborTableReader> _log;

    public NeighborTableReader(ILogger<NeighborTableReader> log) => _log = log;

    public unsafe NeighborTableResult Read()
    {
        if (!OperatingSystem.IsWindows())
            return new NeighborTableResult([], false, "Device discovery requires Windows.");

        IntPtr table = IntPtr.Zero;
        try
        {
            var rc = IpHlpApi.GetIpNetTable2(IpHlpApi.AF_UNSPEC, out table);
            if (rc != NO_ERROR)
            {
                _log.LogWarning("GetIpNetTable2 failed with Win32 error {Code}", rc);
                return new NeighborTableResult([], false, $"Neighbor table could not be read (Win32 error {rc}).");
            }

            var count = Marshal.ReadInt32(table);
            if (count < 0 || count > 100_000) return new NeighborTableResult([], false, "Neighbor table returned an unexpected size.");

            var length = NeighborTableParser.HeaderSize + count * NeighborTableParser.RowSize;
            var span = new ReadOnlySpan<byte>((void*)table, length);
            return new NeighborTableResult(NeighborTableParser.Parse(span), true, null);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return new NeighborTableResult([], false, "The Windows neighbor table API is not available on this system.");
        }
        finally
        {
            if (table != IntPtr.Zero) IpHlpApi.FreeMibTable(table);
        }
    }
}
