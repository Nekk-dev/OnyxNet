using System.Globalization;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Security;

public sealed record SecurityContext(
    ConnectionSnapshot Connections,
    IReadOnlySet<string> TrustedProcesses,
    FirewallSnapshot? Firewall);

/// <summary>
/// Explainable, rule-based checks over what Windows reports right now. There is no scoring model and no reputation lookup:
/// each rule states what it looked at and why that can matter. Rules deliberately stay conservative, because most unusual
/// looking activity on a normal PC is harmless. Trusted processes are skipped.
/// </summary>
public sealed class SecurityRuleEngine
{
    public const int FanOutThreshold = 100;

    private static readonly Dictionary<int, (string Service, RiskLevel Risk, string Note)> RiskyPorts = new()
    {
        [23] = ("Telnet", RiskLevel.High, "Telnet has no encryption, so logins can be read by anyone on the path."),
        [21] = ("FTP", RiskLevel.Medium, "Plain FTP sends passwords without encryption."),
        [3389] = ("Remote Desktop", RiskLevel.Medium, "Exposed Remote Desktop is a common target for password guessing."),
        [5900] = ("VNC", RiskLevel.Medium, "VNC screen sharing is often weakly protected."),
        [1433] = ("SQL Server", RiskLevel.Medium, "Databases normally should not accept connections from other devices."),
        [3306] = ("MySQL", RiskLevel.Medium, "Databases normally should not accept connections from other devices."),
        [5432] = ("PostgreSQL", RiskLevel.Medium, "Databases normally should not accept connections from other devices."),
        [6379] = ("Redis", RiskLevel.Medium, "Redis often runs without a password and should not accept outside connections."),
        [27017] = ("MongoDB", RiskLevel.Medium, "Databases normally should not accept connections from other devices."),
    };

    private static readonly Dictionary<int, (string Service, RiskLevel Risk)> CleartextRemotePorts = new()
    {
        [23] = ("Telnet", RiskLevel.Medium),
        [21] = ("FTP", RiskLevel.Medium),
        [110] = ("POP3 mail", RiskLevel.Low),
        [143] = ("IMAP mail", RiskLevel.Low),
    };

    private static readonly string[] UnusualFolders =
    [
        @"\appdata\local\temp\", @"\windows\temp\", @"\users\public\", @"\$recycle.bin\", @"\downloads\",
    ];

    private HashSet<string>? _listenerBaseline;

    public IReadOnlyList<SecurityRuleInfo> Rules { get; } =
    [
        new("FW001", RiskLevel.High, "Windows Firewall turned off", "Raised when Windows Defender Firewall reports a profile as disabled. The Public profile is rated higher. A third-party firewall can make this harmless."),
        new("PORT001", RiskLevel.High, "Sensitive service reachable from the network", "A process listens on all or a specific network interface on a port used by Telnet, FTP, Remote Desktop, VNC or a database. Rated lower when no matching inbound firewall allow rule was found."),
        new("PORT002", RiskLevel.Low, "New listening port", "A process started listening on a network interface after ONYXNET started. Many apps do this normally, so it is only rated Low."),
        new("CONN001", RiskLevel.Medium, "Unencrypted protocol to an internet host", "An established connection to a public address on the Telnet, FTP, POP3 or IMAP port, which send logins without encryption."),
        new("PROC001", RiskLevel.Medium, "Network activity from a temporary or download folder", "A program running from a temp, Downloads, Public or Recycle Bin folder has an established connection to a public address. Installers and portable apps do this too."),
        new("CONN002", RiskLevel.Low, "Very many different remote hosts", $"One process holds established connections to {FanOutThreshold} or more different public addresses. Browsers and file-sharing apps can do this normally."),
        new("DEV001", RiskLevel.Low, "New device on your network", "A device that was not in the device history appeared on the local network. Created from the Devices discovery."),
    ];

    public IReadOnlyList<SecurityFinding> Evaluate(SecurityContext ctx)
    {
        var findings = new Dictionary<string, SecurityFinding>(StringComparer.OrdinalIgnoreCase);
        void Add(SecurityFinding f) => findings.TryAdd(f.Key, f);

        FirewallRules(ctx, Add);

        var snapshot = ctx.Connections;
        if (snapshot.TcpAvailable || snapshot.UdpAvailable)
        {
            var entries = snapshot.Entries.Where(e => !IsTrusted(ctx, e.Process)).ToList();
            SensitiveListeners(ctx, entries, Add);
            NewListeners(ctx, snapshot, Add);
            CleartextConnections(entries, Add);
            UnusualLocation(entries, Add);
            FanOut(entries, Add);
        }
        return findings.Values.ToList();
    }

    // ---------- helpers ----------

    public static string? ProcessKey(ProcessDetails p) =>
        p.ExecutablePath ?? (p.Name.StartsWith("PID ", StringComparison.Ordinal) ? null : p.Name);

    private static bool IsTrusted(SecurityContext ctx, ProcessDetails p)
    {
        if (p.ExecutablePath is { } path && ctx.TrustedProcesses.Contains(path.ToLowerInvariant())) return true;
        return ctx.TrustedProcesses.Contains(p.Name.ToLowerInvariant());
    }

    private static string Describe(ConnectionEntry e) => $"{e.Process.Name} (PID {e.Connection.ProcessId})";

    private static bool IsExternal(ConnectionRecord c) =>
        c.RemoteAddress is { } r && !IpClassifier.IsLocalOrPrivate(r);

    // ---------- rules ----------

    private static void FirewallRules(SecurityContext ctx, Action<SecurityFinding> add)
    {
        if (ctx.Firewall is not { Available: true } fw) return;
        foreach (var p in fw.Profiles.Where(p => !p.Enabled))
        {
            var isPublic = p.Profile.Contains("Public", StringComparison.OrdinalIgnoreCase);
            add(new SecurityFinding(
                $"FW001|{p.Profile}", "FW001", isPublic ? RiskLevel.High : RiskLevel.Medium, "Firewall",
                $"Windows Firewall is off for the {p.Profile} profile",
                "Windows Firewall blocks unsolicited inbound connections. With a profile switched off, services listening on this computer can be reached by other devices on networks of that type, unless another firewall protects you.",
                $"Windows Defender Firewall reports the {p.Profile} profile as disabled.",
                "If you did not turn it off on purpose, switch it back on in Windows Security under Firewall & network protection. If you use a third-party firewall this can be expected. ONYXNET never changes firewall settings on its own."));
        }
    }

    private static void SensitiveListeners(SecurityContext ctx, List<ConnectionEntry> entries, Action<SecurityFinding> add)
    {
        foreach (var e in entries.Where(e => e.Connection.IsListening))
        {
            if (!RiskyPorts.TryGetValue(e.Connection.LocalPort, out var info)) continue;
            var scope = ExposureAnalyzer.ScopeOf(e.Connection);
            if (scope is not (BindingScope.AllInterfaces or BindingScope.SpecificAddress)) continue;

            var risk = info.Risk;
            string firewallText;
            if (ctx.Firewall is { Available: true } fw)
            {
                var ports = new HashSet<int> { e.Connection.LocalPort };
                var paths = new HashSet<string>();
                if (e.Process.ExecutablePath is { } path) paths.Add(path.ToLowerInvariant());
                var allowed = fw.InboundAllowRules.Any(r => FirewallRuleMatcher.IsRelevant(r, ports, paths));
                if (allowed) firewallText = "An inbound Windows Firewall allow rule matches this port or program, so outside devices may be able to connect.";
                else
                {
                    risk = (RiskLevel)Math.Max((int)RiskLevel.Low, (int)risk - 1);
                    firewallText = "No inbound Windows Firewall allow rule matching this port or program was found, so Windows will probably block outside connections.";
                }
            }
            else firewallText = "Firewall rules could not be read, so it is unknown whether outside devices can connect.";

            var proc = ProcessKey(e.Process);
            add(new SecurityFinding(
                $"PORT001|{e.Connection.LocalPort}|{proc}", "PORT001", risk, "Exposure",
                $"{info.Service} port {e.Connection.LocalPort} is open to the network",
                $"{info.Note} The port is bound to a network interface instead of loopback only, so it is potentially reachable from other devices.",
                $"{Describe(e)} listens on {e.Connection.LocalAddress}:{e.Connection.LocalPort} ({ExposureAnalyzer.DescribeScope(e.Connection)}). {firewallText}",
                "If you do not use this service, close it in the application or disable the Windows feature. If you need it, restrict it to your local network or a VPN and use strong authentication. If you know and trust the program, mark it as trusted.",
                e.Process.Name, e.Connection.ProcessId, e.Process.ExecutablePath, null, null, "TCP", e.Connection.Key, null, proc));
        }
    }

    private void NewListeners(SecurityContext ctx, ConnectionSnapshot snapshot, Action<SecurityFinding> add)
    {
        var listeners = snapshot.Entries
            .Where(e => e.Connection.IsListening && ExposureAnalyzer.ScopeOf(e.Connection) is BindingScope.AllInterfaces or BindingScope.SpecificAddress)
            .Select(e => (Entry: e, Key: $"{ProcessKey(e.Process)}|{e.Connection.LocalPort}"))
            .ToList();

        if (_listenerBaseline is null)
        {
            if (snapshot.TcpAvailable) _listenerBaseline = listeners.Select(l => l.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return;
        }

        foreach (var (e, key) in listeners)
        {
            if (_listenerBaseline.Contains(key) || IsTrusted(ctx, e.Process)) continue;
            // Sensitive ports already have their own, more specific rule.
            if (RiskyPorts.ContainsKey(e.Connection.LocalPort)) continue;
            add(new SecurityFinding(
                $"PORT002|{key}", "PORT002", RiskLevel.Low, "Exposure",
                $"{e.Process.Name} started listening on port {e.Connection.LocalPort}",
                "A program opened a port that other devices could connect to, after ONYXNET had started. Many programs do this normally (media servers, game launchers, sync tools), which is why this is only rated Low.",
                $"{Describe(e)} listens on {e.Connection.LocalAddress}:{e.Connection.LocalPort}. Path: {e.Process.ExecutablePath ?? "unavailable"}.",
                "If you recognise the program, nothing needs to be done. Otherwise check where it is installed from, and keep the firewall on. Mark it as trusted to stop these notices.",
                e.Process.Name, e.Connection.ProcessId, e.Process.ExecutablePath, null, null, "TCP", e.Connection.Key, null, ProcessKey(e.Process)));
        }
    }

    private static void CleartextConnections(List<ConnectionEntry> entries, Action<SecurityFinding> add)
    {
        foreach (var e in entries.Where(e => e.Connection.IsEstablished && IsExternal(e.Connection)))
        {
            if (!CleartextRemotePorts.TryGetValue(e.Connection.RemotePort, out var info)) continue;
            var proc = ProcessKey(e.Process);
            add(new SecurityFinding(
                $"CONN001|{proc}|{e.Connection.RemoteAddress}|{e.Connection.RemotePort}", "CONN001", info.Risk, "Connections",
                $"{e.Process.Name} uses unencrypted {info.Service} to the internet",
                $"{info.Service} sends logins and data without encryption, so anyone on the network path can read them. Many servers now offer an encrypted variant.",
                $"{Describe(e)} is connected to {e.Connection.RemoteAddress}:{e.Connection.RemotePort}.",
                "If this is a program you use on purpose, check whether it can use the encrypted variant (SFTP/FTPS, IMAPS/POP3S). If you do not recognise it, look at the program on the Connections page.",
                e.Process.Name, e.Connection.ProcessId, e.Process.ExecutablePath, e.Connection.RemoteAddress?.ToString(), e.Connection.RemotePort, "TCP", e.Connection.Key, null, proc));
        }
    }

    private static void UnusualLocation(List<ConnectionEntry> entries, Action<SecurityFinding> add)
    {
        foreach (var group in entries
                     .Where(e => e.Connection.IsEstablished && IsExternal(e.Connection) && e.Process.ExecutablePath is not null)
                     .GroupBy(e => e.Process.ExecutablePath!, StringComparer.OrdinalIgnoreCase))
        {
            var path = group.Key;
            var lower = path.ToLowerInvariant();
            if (!UnusualFolders.Any(f => lower.Contains(f))) continue;

            var first = group.First();
            var remotes = group.Select(e => $"{e.Connection.RemoteAddress}:{e.Connection.RemotePort}").Distinct().ToList();
            add(new SecurityFinding(
                $"PROC001|{lower}", "PROC001", RiskLevel.Medium, "Processes",
                $"{first.Process.Name} talks to the internet from an unusual folder",
                "Programs that run straight from a temp, Downloads, Public or Recycle Bin folder are not installed in the usual way. Legitimate installers and portable apps do this too, but so does some unwanted software, which is why it is worth a look.",
                $"{path} has {remotes.Count:N0} established connection(s) to public addresses, for example {string.Join(", ", remotes.Take(3))}.",
                "Check that you started this program and know where it came from. Look at its digital signature in the Connections detail panel. If you trust it, mark it as trusted. ONYXNET will not stop or remove it for you.",
                first.Process.Name, first.Connection.ProcessId, path, first.Connection.RemoteAddress?.ToString(), first.Connection.RemotePort, "TCP", first.Connection.Key, null, path));
        }
    }

    private static void FanOut(List<ConnectionEntry> entries, Action<SecurityFinding> add)
    {
        foreach (var group in entries
                     .Where(e => e.Connection.IsEstablished && IsExternal(e.Connection))
                     .GroupBy(e => ProcessKey(e.Process) ?? "?", StringComparer.OrdinalIgnoreCase))
        {
            var hosts = group.Select(e => e.Connection.RemoteAddress!.ToString()).Distinct().ToList();
            if (hosts.Count < FanOutThreshold) continue;
            var first = group.First();
            add(new SecurityFinding(
                $"CONN002|{group.Key.ToLowerInvariant()}", "CONN002", RiskLevel.Low, "Connections",
                $"{first.Process.Name} is connected to {hosts.Count.ToString("N0", CultureInfo.CurrentCulture)} different hosts",
                "Having open connections to this many different public addresses at once is unusual for most programs. Web browsers with many tabs and file-sharing or game clients can do it normally.",
                $"{first.Process.Name} (PID {first.Connection.ProcessId}) has established connections to {hosts.Count:N0} distinct public addresses right now.",
                "If this is a browser, a game or a download client you are using, nothing needs to be done. Otherwise look at the program on the Connections page. Mark it as trusted to stop these notices.",
                first.Process.Name, first.Connection.ProcessId, first.Process.ExecutablePath, null, null, "TCP", first.Connection.Key, null, ProcessKey(first.Process)));
        }
    }

    public static SecurityFinding NewDevice(string mac, string label, string? vendor, bool randomized, string? address) => new(
        $"DEV001|{mac}", "DEV001", RiskLevel.Low, "Devices",
        $"New device on your network: {label}",
        "A device that was not in the history appeared on your local network. Phones, laptops and smart devices of visitors or family appear like this, so most of the time it is harmless.",
        $"MAC {mac}{(address is null ? "" : $", address {address}")}{(vendor is null ? "" : $", vendor {vendor}")}."
        + (randomized ? " The MAC address is randomized, which phones and laptops use for privacy, so the vendor cannot be determined." : ""),
        "If you recognise the device, mark it as trusted on the Devices page. If you do not, compare with the device list in your router and consider changing your Wi-Fi password.",
        null, null, null, null, null, null, null, mac);
}
