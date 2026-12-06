using System.Net;
using System.Net.Sockets;
using OnyxNet.Core.Models;

namespace OnyxNet.Core.Common;

public static class WellKnownPorts
{
    // Typical use of the port number. A listening port does not prove which service runs behind it.
    private static readonly Dictionary<int, string> Names = new()
    {
        [21] = "FTP", [22] = "SSH", [23] = "Telnet", [25] = "SMTP", [53] = "DNS", [67] = "DHCP", [80] = "HTTP",
        [110] = "POP3", [123] = "NTP", [135] = "Windows RPC", [137] = "NetBIOS name", [139] = "NetBIOS session",
        [143] = "IMAP", [161] = "SNMP", [389] = "LDAP", [443] = "HTTPS", [445] = "SMB", [515] = "LPD printing",
        [548] = "AFP", [554] = "RTSP", [631] = "IPP printing", [993] = "IMAPS", [995] = "POP3S", [1433] = "SQL Server",
        [1723] = "PPTP", [1900] = "UPnP / SSDP", [3306] = "MySQL", [3389] = "Remote Desktop", [5000] = "UPnP / dev server",
        [5353] = "mDNS", [5432] = "PostgreSQL", [5900] = "VNC", [8080] = "HTTP (alternate)", [8443] = "HTTPS (alternate)",
        [9100] = "Raw printing (JetDirect)", [49152] = "Dynamic / RPC range",
    };

    public static string? Lookup(int port) => Names.GetValueOrDefault(port);

    // Plain-language notes for the port info dialog. They describe the port number's typical use, not what really runs there.
    private static readonly Dictionary<int, string> Notes = new()
    {
        [21] = "File transfer. Plain FTP sends passwords unencrypted. Prefer SFTP or FTPS and do not expose it to the internet.",
        [22] = "Secure Shell for remote command lines and file copy. Normal on servers and routers; use keys or strong passwords.",
        [23] = "Telnet: remote command line with no encryption. Almost nothing should still use it. If this is open on a router or camera, check it.",
        [25] = "Mail delivery between servers. A normal PC rarely needs this open.",
        [53] = "DNS name resolution. Routers commonly answer DNS for the local network.",
        [80] = "Unencrypted web (HTTP). Often a router or device admin page, or a local web server.",
        [110] = "Old unencrypted mailbox access (POP3).",
        [135] = "Windows RPC endpoint mapper. Normal on Windows; should not be reachable from the internet.",
        [139] = "NetBIOS session service for old Windows file sharing. Should not be reachable from the internet.",
        [143] = "Mailbox access (IMAP), unencrypted unless upgraded.",
        [443] = "Encrypted web (HTTPS). Websites, device admin pages and many APIs.",
        [445] = "Windows file sharing (SMB). Fine on a trusted LAN, risky on the internet.",
        [515] = "Legacy network printing (LPD).",
        [631] = "Internet Printing Protocol. Printers and print servers.",
        [993] = "Encrypted mailbox access (IMAPS).",
        [995] = "Encrypted mailbox access (POP3S).",
        [1433] = "Microsoft SQL Server database. Databases should not be exposed to the internet.",
        [1723] = "PPTP VPN, considered weak today.",
        [3306] = "MySQL database. Databases should not be exposed to the internet.",
        [3389] = "Windows Remote Desktop. Often targeted by password guessing when exposed to the internet; keep it behind a VPN.",
        [5900] = "VNC remote screen sharing. Often weakly protected; do not expose to the internet.",
        [8080] = "Alternative web port, often an admin page, proxy or development server.",
        [8443] = "Alternative encrypted web port.",
        [9100] = "Raw network printing (JetDirect).",
    };

    /// <summary>A short explanation of what a port number is typically used for, with a caution where one is warranted.</summary>
    public static string Describe(int port)
    {
        var name = Lookup(port);
        if (name is null) return $"Port {port} has no well-known use. A connect scan cannot tell what runs behind it.";
        return Notes.TryGetValue(port, out var note) ? $"{name}: {note}" : $"{name}: typical use of this port number.";
    }

    /// <summary>Conservative default set for the LAN scanner.</summary>
    public static IReadOnlyList<int> DefaultScanPorts { get; } =
        [21, 22, 23, 25, 53, 80, 110, 135, 139, 143, 443, 445, 515, 631, 993, 995, 1433, 1723, 3306, 3389, 5900, 8080, 8443, 9100];
}

public static class PortListParser
{
    /// <summary>Parses "80,443,8000-8010". Returns false with a user-readable error for invalid or oversized input.</summary>
    public static bool TryParse(string? text, int maxPorts, out IReadOnlyList<int> ports, out string? error)
    {
        var set = new SortedSet<int>();
        ports = [];
        error = null;
        if (string.IsNullOrWhiteSpace(text)) { error = "Enter at least one port."; return false; }

        foreach (var raw in text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dash = raw.IndexOf('-');
            if (dash > 0)
            {
                if (!TryPort(raw[..dash], out var a) || !TryPort(raw[(dash + 1)..], out var b) || b < a)
                { error = $"\"{raw}\" is not a valid port range."; return false; }
                if (b - a + 1 > maxPorts) { error = $"A range may not exceed {maxPorts} ports."; return false; }
                for (var p = a; p <= b; p++) set.Add(p);
            }
            else
            {
                if (!TryPort(raw, out var p)) { error = $"\"{raw}\" is not a valid port (1-65535)."; return false; }
                set.Add(p);
            }
            if (set.Count > maxPorts) { error = $"Select at most {maxPorts} ports per scan."; return false; }
        }

        ports = set.ToList();
        return true;

        static bool TryPort(string s, out int p) => int.TryParse(s, out p) && p is >= 1 and <= 65535;
    }
}

public static class SubnetCalculator
{
    public const int MaxScanHosts = 1024;
    /// <summary>Scans of addresses outside the private ranges are kept small on purpose.</summary>
    public const int MaxPublicScanHosts = 256;

    /// <summary>
    /// Parses scan targets: single IPv4, CIDR ("192.168.1.0/24"), or range ("192.168.1.10-192.168.1.50"), separated by commas.
    /// Private, loopback and link-local IPv4 addresses are always accepted. Public unicast addresses are accepted only
    /// when <paramref name="allowPublic"/> is set (the caller must have the user's explicit per-scan confirmation) and
    /// then at most <see cref="MaxPublicScanHosts"/> addresses per scan.
    /// </summary>
    public static bool TryParseTargets(string? text, out IReadOnlyList<IPAddress> hosts, out string? error, int maxHosts = MaxScanHosts, bool allowPublic = false)
    {
        hosts = [];
        error = null;
        if (string.IsNullOrWhiteSpace(text)) { error = "Enter a target IP address or subnet."; return false; }

        var list = new List<IPAddress>();
        var seen = new HashSet<uint>();

        foreach (var part in text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            IEnumerable<uint> range;
            var slash = part.IndexOf('/');
            var dash = part.IndexOf('-');

            if (slash > 0)
            {
                if (!TryV4(part[..slash], out var baseIp) || !int.TryParse(part[(slash + 1)..], out var prefix) || prefix is < 0 or > 32)
                { error = $"\"{part}\" is not a valid subnet (example: 192.168.1.0/24)."; return false; }
                if (prefix < 22) { error = $"{part} is too large. The scanner is limited to {maxHosts} addresses per scan (/22 or smaller)."; return false; }
                range = CidrHosts(baseIp, prefix);
            }
            else if (dash > 0)
            {
                if (!TryV4(part[..dash], out var a) || !TryV4(part[(dash + 1)..], out var b) || b < a)
                { error = $"\"{part}\" is not a valid address range."; return false; }
                if ((long)b - a + 1 > maxHosts) { error = $"A range may not exceed {maxHosts} addresses."; return false; }
                range = Enumerable.Range(0, (int)(b - a + 1)).Select(i => a + (uint)i);
            }
            else
            {
                if (!TryV4(part, out var single)) { error = $"\"{part}\" is not a valid IPv4 address."; return false; }
                range = [single];
            }

            foreach (var v in range)
            {
                var ip = FromUInt(v);
                if (!IsAllowedScanTarget(ip) && !(allowPublic && IsPublicScannable(ip)))
                {
                    error = allowPublic
                        ? $"{ip} is not a valid scan target (multicast, broadcast and reserved addresses cannot be scanned)."
                        : $"{ip} is not a private or local address. Public addresses can only be scanned after an explicit confirmation.";
                    return false;
                }
                if (seen.Add(v)) list.Add(ip);
                if (list.Count > maxHosts) { error = $"At most {maxHosts} addresses can be scanned at once."; return false; }
            }
        }

        if (list.Count == 0) { error = "No scannable addresses in the target."; return false; }
        if (list.Count > MaxPublicScanHosts && list.Any(h => !IsAllowedScanTarget(h)))
        { error = $"Scans that include public addresses are limited to {MaxPublicScanHosts} addresses."; return false; }
        hosts = list;
        return true;
    }

    /// <summary>A routable unicast IPv4 address that is not private. Never multicast, broadcast, 0.x or reserved space.</summary>
    public static bool IsPublicScannable(IPAddress ip)
        => ip.AddressFamily == AddressFamily.InterNetwork
           && ip.GetAddressBytes() is { } b && b[0] is not (0 or 127) && b[0] < 224
           && !ip.Equals(IPAddress.Broadcast);

    public static bool IsAllowedScanTarget(IPAddress ip)
        => ip.AddressFamily == AddressFamily.InterNetwork
           && !ip.Equals(IPAddress.Any) && !ip.Equals(IPAddress.Broadcast)
           && ip.GetAddressBytes()[0] < 224
           && IpClassifier.IsLocalOrPrivate(ip);

    public static IEnumerable<uint> CidrHosts(uint baseIp, int prefix)
    {
        var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        var network = baseIp & mask;
        var broadcast = network | ~mask;
        if (prefix >= 31)
        {
            for (var a = network; a <= broadcast; a++) { yield return a; if (a == uint.MaxValue) yield break; }
            yield break;
        }
        for (var a = network + 1; a < broadcast; a++) yield return a;
    }

    /// <summary>Usable host addresses of an adapter's subnet, excluding the adapter's own address.</summary>
    public static IReadOnlyList<IPAddress> SubnetHosts(IPAddress address, int prefix, int maxHosts = MaxScanHosts)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork || prefix < 22) return [];
        var self = ToUInt(address);
        return CidrHosts(self, prefix).Where(h => h != self).Take(maxHosts).Select(FromUInt).ToList();
    }

    public static string NetworkText(IPAddress address, int prefix)
    {
        var mask = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
        return $"{FromUInt(ToUInt(address) & mask)}/{prefix}";
    }

    private static bool TryV4(string s, out uint value)
    {
        value = 0;
        if (!IPAddress.TryParse(s.Trim(), out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return false;
        // IPAddress.TryParse accepts shorthand like "1" or "10.1"; require four dotted parts.
        if (s.Trim().Count(c => c == '.') != 3) return false;
        value = ToUInt(ip);
        return true;
    }

    private static uint ToUInt(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    private static IPAddress FromUInt(uint v) => new([(byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v]);
}

public static class ExposureAnalyzer
{
    public static PortKind KindOf(ConnectionRecord c) => c.Protocol switch
    {
        TransportProtocol.Udp => PortKind.BoundUdp,
        _ when c.IsListening => PortKind.ListeningTcp,
        _ when c.IsEstablished => PortKind.Established,
        _ => PortKind.OtherTcp,
    };

    /// <summary>
    /// Classifies only how the socket is bound. "AllInterfaces" or "SpecificAddress" means the socket could accept traffic
    /// from other devices; whether it actually can depends on the Windows firewall, NAT and the router.
    /// </summary>
    public static BindingScope ScopeOf(ConnectionRecord c)
    {
        if (c.Protocol == TransportProtocol.Tcp && !c.IsListening) return BindingScope.NotApplicable;
        var a = c.LocalAddress;
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (IPAddress.IsLoopback(a)) return BindingScope.LoopbackOnly;
        if (a.Equals(IPAddress.Any) || a.Equals(IPAddress.IPv6Any)) return BindingScope.AllInterfaces;
        return BindingScope.SpecificAddress;
    }

    public static string DescribeScope(ConnectionRecord c) => ScopeOf(c) switch
    {
        BindingScope.LoopbackOnly => "Local only (loopback)",
        BindingScope.AllInterfaces => "Potentially reachable on all interfaces",
        BindingScope.SpecificAddress => $"Potentially reachable via {c.LocalAddress}",
        _ => "Not applicable",
    };

    public static string DescribeKind(PortKind k) => k switch
    {
        PortKind.ListeningTcp => "Listening TCP port",
        PortKind.BoundUdp => "Bound UDP endpoint",
        PortKind.Established => "Established connection",
        _ => "TCP connection (other state)",
    };
}

public static class MacHelper
{
    /// <summary>Formats 6 bytes as AA-BB-CC-DD-EE-FF.</summary>
    public static string Format(ReadOnlySpan<byte> bytes) => string.Join('-', bytes.ToArray().Select(b => b.ToString("X2")));

    /// <summary>Locally administered bit set: typically a randomized/private address (phones, modern OSes), which has no meaningful vendor.</summary>
    public static bool IsLocallyAdministered(string mac)
        => mac.Length >= 2 && byte.TryParse(mac.AsSpan(0, 2), System.Globalization.NumberStyles.HexNumber, null, out var b) && (b & 0x02) != 0;

    public static string? Oui(string mac)
    {
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        return hex.Length >= 6 ? hex[..6] : null;
    }
}
