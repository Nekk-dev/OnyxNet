using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Network.Optimizer;

public interface IPinger
{
    /// <summary>Round trip in milliseconds, or null when there was no reply.</summary>
    Task<double?> PingAsync(IPAddress address, int timeoutMs, CancellationToken ct);
}

public interface IDnsTransport
{
    /// <summary>Sends the query and returns the time to the matching reply in milliseconds, or null if none arrived.</summary>
    Task<double?> QueryAsync(IPAddress server, byte[] query, ushort id, int timeoutMs, CancellationToken ct);
}

public sealed class SystemPinger : IPinger, IMtuPinger
{
    private static readonly byte[] Payload = new byte[32];

    public async Task<double?> PingAsync(IPAddress address, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(address, TimeSpan.FromMilliseconds(timeoutMs), Payload, new PingOptions(64, true), ct).ConfigureAwait(false);
            return reply.Status == IPStatus.Success ? Math.Max(0.01, reply.RoundtripTime) : null;
        }
        catch (Exception ex) when (ex is PingException or SocketException or InvalidOperationException) { return null; }
    }

    public async Task<DontFragmentResult> PingAsync(IPAddress address, int payloadBytes, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var ping = new Ping();
            var reply = await ping.SendPingAsync(address, TimeSpan.FromMilliseconds(timeoutMs), new byte[payloadBytes], new PingOptions(64, true), ct).ConfigureAwait(false);
            return reply.Status switch
            {
                IPStatus.Success => DontFragmentResult.Reply,
                IPStatus.PacketTooBig => DontFragmentResult.TooBig,
                _ => DontFragmentResult.NoReply,
            };
        }
        catch (Exception ex) when (ex is PingException or SocketException or InvalidOperationException) { return DontFragmentResult.NoReply; }
    }
}

public sealed class UdpDnsTransport : IDnsTransport
{
    public async Task<double?> QueryAsync(IPAddress server, byte[] query, ushort id, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var udp = new UdpClient(server.AddressFamily);
            udp.Connect(server, 53);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await udp.SendAsync(query, ct).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(timeoutMs);
            while (true)
            {
                var r = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                if (DnsWire.IsResponseTo(r.Buffer, id, out _)) return sw.Elapsed.TotalMilliseconds;
            }
        }
        catch (OperationCanceledException) { return null; }
        catch (SocketException) { return null; }
    }
}

/// <summary>
/// Measures the connection: a series of pings to the router and to two public addresses, and the answer time of the current and a few
/// well-known DNS servers. Nothing is changed. It talks to external servers only when called, and the caller asks the user first.
/// </summary>
public sealed class NetworkDiagnostics : INetworkDiagnostics
{
    public const int PingCount = 20;
    public const int PingIntervalMs = 250;
    public const int PingTimeoutMs = 1000;
    public const int DnsAttempts = 6;
    public const string DnsTestName = "www.example.com";

    public static readonly IReadOnlyList<(string Label, string Address)> InternetPingTargets =
        [("Cloudflare (1.1.1.1)", "1.1.1.1"), ("Google (8.8.8.8)", "8.8.8.8")];

    public static readonly IReadOnlyList<(string Label, string Address)> PublicDnsServers =
        [("Cloudflare 1.1.1.1", "1.1.1.1"), ("Google 8.8.8.8", "8.8.8.8"), ("Quad9 9.9.9.9", "9.9.9.9")];

    private readonly IAdapterProvider _adapters;
    private readonly IPinger _pinger;
    private readonly IDnsTransport _dns;
    private readonly ILogger<NetworkDiagnostics> _log;
    private readonly int _pingIntervalMs;
    private int _dnsId = Environment.TickCount;

    public NetworkDiagnostics(IAdapterProvider adapters, ILogger<NetworkDiagnostics> log, IPinger? pinger = null, IDnsTransport? dns = null, int pingIntervalMs = PingIntervalMs)
    {
        _pingIntervalMs = pingIntervalMs;
        _adapters = adapters;
        _log = log;
        _pinger = pinger ?? new SystemPinger();
        _dns = dns ?? new UdpDnsTransport();
    }

    public IReadOnlyList<PingTarget> PlannedTargets()
    {
        var list = new List<PingTarget>();
        var a = ActiveAdapter.Pick(_adapters.GetAdapters());
        if (a is not null && ActiveAdapter.IPv4Gateway(a) is { } gw) list.Add(new PingTarget("gateway", "Your router (" + gw + ")", gw, true));
        foreach (var (label, address) in InternetPingTargets) list.Add(new PingTarget(address, label, address, false));
        return list;
    }

    public async Task<DiagnosticsReport> RunAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var adapter = ActiveAdapter.Pick(_adapters.GetAdapters());
        var targets = PlannedTargets();

        progress?.Report($"Sending {PingCount} pings to each of {targets.Count} address(es)…");
        var latency = await Task.WhenAll(targets.Select(t => PingSeriesAsync(t, ct))).ConfigureAwait(false);

        progress?.Report("Timing DNS servers…");
        var dns = new List<DnsTimingResult>();
        var servers = new List<(string Label, string Address, bool Current)>();
        if (adapter is not null)
            foreach (var d in adapter.DnsServers.Where(s => IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork).Distinct())
                servers.Add(("Current: " + d, d, true));
        foreach (var (label, address) in PublicDnsServers)
            if (servers.All(s => s.Address != address)) servers.Add((label, address, false));
        foreach (var s in servers) dns.Add(await TimeDnsAsync(s.Label, s.Address, s.Current, ct).ConfigureAwait(false));

        var report = new DiagnosticsReport(DateTimeOffset.UtcNow, adapter?.Name, adapter?.Type, adapter?.SpeedBitsPerSecond, latency, dns,
            DiagnosticsAdvisor.Advise(latency, dns, adapter?.Type));
        _log.LogInformation("Network test finished: {Targets} targets, {Dns} DNS servers", latency.Length, dns.Count);
        return report;
    }

    private async Task<LatencyResult> PingSeriesAsync(PingTarget target, CancellationToken ct)
    {
        if (!IPAddress.TryParse(target.Address, out var ip)) return LatencyStats.From(target, [], "Invalid address");
        var replies = new List<double?>(PingCount);
        for (var i = 0; i < PingCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            var started = Environment.TickCount64;
            replies.Add(await _pinger.PingAsync(ip, PingTimeoutMs, ct).ConfigureAwait(false));
            var wait = _pingIntervalMs - (int)(Environment.TickCount64 - started);
            if (wait > 0 && i < PingCount - 1) await Task.Delay(wait, ct).ConfigureAwait(false);
        }
        return LatencyStats.From(target, replies);
    }

    private async Task<DnsTimingResult> TimeDnsAsync(string label, string address, bool current, CancellationToken ct)
    {
        if (!IPAddress.TryParse(address, out var ip)) return new DnsTimingResult(label, address, current, 0, 0, null, "Invalid address");
        var times = new List<double>();
        for (var i = 0; i < DnsAttempts; i++)
        {
            ct.ThrowIfCancellationRequested();
            var id = (ushort)(Interlocked.Increment(ref _dnsId) & 0xFFFF);
            var t = await _dns.QueryAsync(ip, DnsWire.BuildQuery(id, DnsTestName), id, 1500, ct).ConfigureAwait(false);
            // The first answer may have to be looked up by the server; later ones come from its cache and show the network round trip.
            if (t.HasValue && i > 0) times.Add(t.Value);
            else if (t.HasValue) times.Add(double.NaN);
        }
        var answered = times.Count;
        var timed = times.Where(t => !double.IsNaN(t)).ToList();
        return new DnsTimingResult(label, address, current, DnsAttempts, answered, LatencyStats.Median(timed), answered == 0 ? "No answer" : null);
    }
}
