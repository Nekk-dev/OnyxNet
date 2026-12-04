using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Network.Native;

/// <summary>
/// Reads TCP and UDP tables through GetExtendedTcpTable / GetExtendedUdpTable (IPv4 and IPv6).
/// These calls work for standard users and return the owning PID for every entry.
/// The UDP table lists only locally bound endpoints; Windows does not expose UDP remote peers here.
/// </summary>
public sealed class IpHelperConnectionTableReader : IConnectionTableReader
{
    private const int MaxAttempts = 8;
    private delegate List<ConnectionRecord> TableParser(ReadOnlySpan<byte> table);

    private readonly ILogger<IpHelperConnectionTableReader> _log;

    public IpHelperConnectionTableReader(ILogger<IpHelperConnectionTableReader> log) => _log = log;

    public ConnectionTableResult Read()
    {
        if (!OperatingSystem.IsWindows())
            return new ConnectionTableResult([], false, false, "Connection monitoring requires Windows.");

        var all = new List<ConnectionRecord>();
        var errors = new List<string>();
        var denied = false;

        var tcp4 = Query(IpHlpApi.AF_INET, tcp: true, IpHelperTableParser.ParseTcp4, all, errors, ref denied);
        var tcp6 = Query(IpHlpApi.AF_INET6, tcp: true, IpHelperTableParser.ParseTcp6, all, errors, ref denied);
        var udp4 = Query(IpHlpApi.AF_INET, tcp: false, IpHelperTableParser.ParseUdp4, all, errors, ref denied);
        var udp6 = Query(IpHlpApi.AF_INET6, tcp: false, IpHelperTableParser.ParseUdp6, all, errors, ref denied);

        // IPv6 can be disabled on an adapter/OS; that is not an error as long as IPv4 worked.
        var tcpOk = tcp4 || tcp6;
        var udpOk = udp4 || udp6;
        return new ConnectionTableResult(all, tcpOk, udpOk, errors.Count == 0 ? null : string.Join("; ", errors), denied);
    }

    [SupportedOSPlatform("windows")]
    private unsafe bool Query(
        int family, bool tcp, TableParser parse,
        List<ConnectionRecord> sink, List<string> errors, ref bool denied)
    {
        var name = $"{(tcp ? "TCP" : "UDP")}/{(family == IpHlpApi.AF_INET ? "IPv4" : "IPv6")}";
        uint size = 0;
        byte[] buffer = [];

        // The table can grow between the sizing call and the real call, so retry with the size Windows reports.
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            uint rc;
            fixed (byte* p = buffer)
            {
                rc = tcp
                    ? IpHlpApi.GetExtendedTcpTable(p, ref size, false, family, IpHlpApi.TCP_TABLE_OWNER_PID_ALL, 0)
                    : IpHlpApi.GetExtendedUdpTable(p, ref size, false, family, IpHlpApi.UDP_TABLE_OWNER_PID, 0);
            }

            switch (rc)
            {
                case IpHlpApi.ERROR_SUCCESS:
                    sink.AddRange(parse(buffer.AsSpan(0, (int)size)));
                    return true;
                case IpHlpApi.ERROR_INSUFFICIENT_BUFFER:
                    // Add headroom: connections are opened constantly.
                    buffer = new byte[size + 4096];
                    size = (uint)buffer.Length;
                    continue;
                case IpHlpApi.ERROR_ACCESS_DENIED:
                    denied = true;
                    errors.Add($"{name}: access denied");
                    return false;
                default:
                    _log.LogWarning("{Table} query failed with Win32 error {Code}", name, rc);
                    errors.Add($"{name}: Win32 error {rc}");
                    return false;
            }
        }

        errors.Add($"{name}: table kept changing, giving up for this cycle");
        return false;
    }
}
