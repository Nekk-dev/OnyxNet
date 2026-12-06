using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Network.Ports;

/// <summary>
/// TCP connect scanner for networks the user owns. It only completes the TCP handshake and closes the socket at once:
/// no payload is sent, no banners are read. Private/local IPv4 targets are always allowed; public targets only when the
/// caller passes allowPublicTargets after the user confirmed authorization, and then with stricter limits (enforced here, not only in the UI).
/// </summary>
public sealed class PortScanner : IPortScanner
{
    public const int MaxPorts = 100;
    public const int MaxTotalAttempts = 60_000;
    public const int MaxParallelLimit = 64;
    public const int PublicMaxParallel = 16;
    public static readonly TimeSpan PublicMinTimeout = TimeSpan.FromMilliseconds(1500);

    public async Task<PortScanSummary> ScanAsync(
        IReadOnlyList<IPAddress> hosts, IReadOnlyList<int> ports, TimeSpan connectTimeout, int maxParallel,
        IProgress<PortScanProgress>? progress, CancellationToken ct, bool allowPublicTargets = false)
    {
        if (hosts.Count == 0 || ports.Count == 0) throw new ArgumentException("Nothing to scan.");
        if (hosts.Count > SubnetCalculator.MaxScanHosts) throw new ArgumentException($"At most {SubnetCalculator.MaxScanHosts} hosts per scan.");
        if (ports.Count > MaxPorts) throw new ArgumentException($"At most {MaxPorts} ports per scan.");
        if ((long)hosts.Count * ports.Count > MaxTotalAttempts) throw new ArgumentException("This scan is too large. Reduce the hosts or ports.");
        var refused = hosts.FirstOrDefault(h => !SubnetCalculator.IsAllowedScanTarget(h) && !(allowPublicTargets && SubnetCalculator.IsPublicScannable(h)));
        if (refused is not null)
            throw new ArgumentException(allowPublicTargets
                ? $"{refused} is not a valid scan target."
                : $"{refused} is not a private or local address and will not be scanned without explicit confirmation.");

        var parallel = Math.Clamp(maxParallel, 1, MaxParallelLimit);
        var timeout = connectTimeout < TimeSpan.FromMilliseconds(100) ? TimeSpan.FromMilliseconds(100) : connectTimeout;
        if (hosts.Any(h => !SubnetCalculator.IsAllowedScanTarget(h)))
        {
            // Targets outside the local network: stay gentle and allow for internet latency.
            if (hosts.Count > SubnetCalculator.MaxPublicScanHosts) throw new ArgumentException($"At most {SubnetCalculator.MaxPublicScanHosts} addresses per scan when public addresses are included.");
            parallel = Math.Min(parallel, PublicMaxParallel);
            if (timeout < PublicMinTimeout) timeout = PublicMinTimeout;
        }
        var total = hosts.Count * ports.Count;
        var all = new System.Collections.Concurrent.ConcurrentBag<PortScanResult>();
        var completed = 0;
        var open = 0;
        var sw = Stopwatch.StartNew();

        // Host-major order so results for one host appear together and slow hosts do not starve the queue.
        IEnumerable<(IPAddress Host, int Port)> Pairs() { foreach (var h in hosts) foreach (var p in ports) yield return (h, p); }

        var cancelled = false;
        try
        {
            await Parallel.ForEachAsync(Pairs(), new ParallelOptions { MaxDegreeOfParallelism = parallel, CancellationToken = ct },
                async (pair, token) =>
                {
                    var state = await ProbeAsync(pair.Host, pair.Port, timeout, token).ConfigureAwait(false);
                    all.Add(new PortScanResult(pair.Host, pair.Port, state, WellKnownPorts.Lookup(pair.Port)));
                    if (state == PortState.Open) Interlocked.Increment(ref open);
                    var done = Interlocked.Increment(ref completed);
                    if (done % 20 == 0 || done == total)
                        progress?.Report(new PortScanProgress(done, total, Volatile.Read(ref open), pair.Host.ToString()));
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        var results = all.OrderBy(h => h.Host.GetAddressBytes(), ByteArrayComparer.Instance).ThenBy(h => h.Port).ToList();
        var hits = results.Where(r => r.State == PortState.Open).Select(r => new PortScanHit(r.Host, r.Port, r.TypicalService)).ToList();
        return new PortScanSummary(hits, hosts.Count, ports.Count, cancelled, sw.Elapsed, results);
    }

    private static async ValueTask<PortState> ProbeAsync(IPAddress host, int port, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        using var client = new TcpClient(host.AddressFamily);
        try
        {
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return PortState.Open; // handshake completed; the socket is closed by Dispose without sending anything
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return PortState.Filtered; // no answer before the timeout: firewall drop or no host
        }
        catch (SocketException ex)
        {
            return ex.SocketErrorCode switch
            {
                SocketError.ConnectionRefused => PortState.Closed,
                SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.HostDown or SocketError.NetworkDown => PortState.Unreachable,
                _ => PortState.Filtered,
            };
        }
    }

    private sealed class ByteArrayComparer : IComparer<byte[]>
    {
        public static readonly ByteArrayComparer Instance = new();
        public int Compare(byte[]? x, byte[]? y) => x.AsSpan().SequenceCompareTo(y);
    }
}
