using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Network.Optimizer;

public enum DontFragmentResult { Reply, TooBig, NoReply }

public interface IMtuPinger
{
    /// <summary>Sends an echo request with the don't-fragment flag and a payload of the given size.</summary>
    Task<DontFragmentResult> PingAsync(IPAddress address, int payloadBytes, int timeoutMs, CancellationToken ct);
}

public interface ILoadGenerator
{
    /// <summary>Keeps the downstream busy for the given time and returns the bytes received.</summary>
    Task<long> RunDownloadAsync(TimeSpan duration, CancellationToken ct);
    /// <summary>Keeps the upstream busy for the given time and returns the bytes sent.</summary>
    Task<long> RunUploadAsync(TimeSpan duration, CancellationToken ct);
}

public sealed class HttpLoadGenerator : ILoadGenerator
{
    public const string Host = "speed.cloudflare.com";
    private const int Streams = 4;
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(30) };

    public Task<long> RunDownloadAsync(TimeSpan duration, CancellationToken ct) => RunAsync(duration, ct, async (token, add) =>
    {
        using var resp = await Client.GetAsync($"https://{Host}/__down?bytes=25000000", HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using var s = await resp.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buf = new byte[64 * 1024];
        int n;
        while ((n = await s.ReadAsync(buf, token).ConfigureAwait(false)) > 0) add(n);
    });

    public Task<long> RunUploadAsync(TimeSpan duration, CancellationToken ct)
    {
        var payload = new byte[1024 * 1024];
        Random.Shared.NextBytes(payload);
        return RunAsync(duration, ct, async (token, add) =>
        {
            using var content = new ByteArrayContent(payload);
            using var resp = await Client.PostAsync($"https://{Host}/__up", content, token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            add(payload.Length);
        });
    }

    private static async Task<long> RunAsync(TimeSpan duration, CancellationToken ct, Func<CancellationToken, Action<long>, Task> one)
    {
        long total = 0;
        string? firstError = null;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(duration);
        void Add(long n) => Interlocked.Add(ref total, n);
        var workers = Enumerable.Range(0, Streams).Select(async _ =>
        {
            while (!cts.IsCancellationRequested)
            {
                try { await one(cts.Token, Add).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException)
                {
                    firstError ??= ex.Message;
                    await Task.Delay(300, CancellationToken.None).ConfigureAwait(false);
                }
            }
        }).ToArray();
        await Task.WhenAll(workers).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (total == 0 && firstError is not null) throw new IOException(firstError);
        return Interlocked.Read(ref total);
    }
}

/// <summary>
/// Latency under load ("bufferbloat"): pings one address while the line is idle, then while it is kept busy downloading, then uploading.
/// A big rise means packets wait in a queue in the modem or router, which is the usual cause of lag and loss while someone else on the network is busy.
/// Also finds the largest packet that passes without being split (path MTU).
/// </summary>
public sealed class NetworkLoadTest : INetworkLoadTest
{
    public const string Target = "1.1.1.1";
    private readonly IPinger _pinger;
    private readonly IMtuPinger _mtu;
    private readonly ILoadGenerator _load;
    private readonly ILogger<NetworkLoadTest> _log;
    private readonly TimeSpan _idle, _phase;
    private readonly int _intervalMs;

    public NetworkLoadTest(ILogger<NetworkLoadTest> log, IPinger? pinger = null, IMtuPinger? mtu = null, ILoadGenerator? load = null,
        TimeSpan? idleDuration = null, TimeSpan? loadDuration = null, int pingIntervalMs = 200)
    {
        _log = log;
        var system = new SystemPinger();
        _pinger = pinger ?? system;
        _mtu = mtu ?? system;
        _load = load ?? new HttpLoadGenerator();
        _idle = idleDuration ?? TimeSpan.FromSeconds(4);
        _phase = loadDuration ?? TimeSpan.FromSeconds(8);
        _intervalMs = pingIntervalMs;
    }

    public IReadOnlyList<string> Contacts =>
        [$"{HttpLoadGenerator.Host}: test data is downloaded for about {_phase.TotalSeconds:0} seconds and then uploaded for about {_phase.TotalSeconds:0} seconds (several MB, using your data allowance)",
         $"{Target}: ping, while the line is idle and while it is busy"];

    public async Task<BufferbloatReport> RunBufferbloatAsync(IProgress<string>? progress, CancellationToken ct)
    {
        var ip = IPAddress.Parse(Target);

        progress?.Report("Measuring latency while the line is idle…");
        var idleReplies = await PingLoopAsync(ip, _idle, ct).ConfigureAwait(false);
        var idle = Phase("Idle", idleReplies, null, null);

        progress?.Report("Measuring latency while downloading…");
        var down = await LoadPhaseAsync("Download", ip, _load.RunDownloadAsync, ct).ConfigureAwait(false);

        progress?.Report("Measuring latency while uploading…");
        var up = await LoadPhaseAsync("Upload", ip, _load.RunUploadAsync, ct).ConfigureAwait(false);

        var (grade, findings) = Evaluate(idle, down, up);
        _log.LogInformation("Bufferbloat test finished: grade {Grade}", grade);
        return new BufferbloatReport(DateTimeOffset.UtcNow, Target, idle, down, up, grade, findings);
    }

    private async Task<LoadPhaseResult> LoadPhaseAsync(string name, IPAddress ip, Func<TimeSpan, CancellationToken, Task<long>> load, CancellationToken ct)
    {
        var loadTask = load(_phase, ct);
        var pings = await PingLoopAsync(ip, _phase, ct).ConfigureAwait(false);
        string? error = null;
        double? mbps = null;
        try
        {
            var bytes = await loadTask.ConfigureAwait(false);
            mbps = bytes * 8.0 / _phase.TotalSeconds / 1_000_000;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or HttpRequestException or SocketException) { error = ex.Message; }
        return Phase(name, pings, mbps, error);
    }

    private async Task<List<double?>> PingLoopAsync(IPAddress ip, TimeSpan duration, CancellationToken ct)
    {
        var replies = new List<double?>();
        var started = Environment.TickCount64;
        while (Environment.TickCount64 - started < duration.TotalMilliseconds)
        {
            ct.ThrowIfCancellationRequested();
            var t0 = Environment.TickCount64;
            replies.Add(await _pinger.PingAsync(ip, 1000, ct).ConfigureAwait(false));
            var wait = _intervalMs - (int)(Environment.TickCount64 - t0);
            if (wait > 0) await Task.Delay(wait, ct).ConfigureAwait(false);
        }
        return replies;
    }

    private static LoadPhaseResult Phase(string name, IReadOnlyList<double?> replies, double? mbps, string? error)
    {
        var r = LatencyStats.From(new PingTarget(name, name, Target, false), replies);
        return new LoadPhaseResult(name, r.Sent, r.Received, r.AvgMs, r.MaxMs, r.LossPercent, mbps, error);
    }

    public static (string Grade, IReadOnlyList<string> Findings) Evaluate(LoadPhaseResult idle, LoadPhaseResult down, LoadPhaseResult up)
    {
        var inv = CultureInfo.InvariantCulture;
        var f = new List<string>();
        if (idle.AvgMs is null)
        {
            f.Add("The ping target did not answer while the line was idle (some networks block ping), so latency under load cannot be measured here.");
            return ("Unknown", f);
        }
        var failed = new[] { down, up }.Where(p => p.Error is not null && p.ThroughputMbps is null).ToList();
        foreach (var p in failed) f.Add($"The {p.Name.ToLowerInvariant()} load could not be generated ({p.Error}), so that part was not measured.");
        var measured = new[] { down, up }.Where(p => p.ThroughputMbps is > 0).ToList();
        if (measured.Count == 0) return ("Unknown", f);

        double Delta(LoadPhaseResult p) => p.Received == 0 ? double.PositiveInfinity : p.AvgMs!.Value - idle.AvgMs.Value;
        var worst = measured.OrderByDescending(Delta).First();
        var delta = Delta(worst);
        var grade = delta < 15 ? "A" : delta < 30 ? "B" : delta < 60 ? "C" : delta < 200 ? "D" : "F";

        foreach (var p in measured)
        {
            if (p.Received == 0) f.Add($"While {(p.Name == "Download" ? "downloading" : "uploading")} at {p.ThroughputMbps:0.#} Mbit/s, none of the pings were answered. The line was completely clogged.");
            else f.Add(string.Format(inv, "While {0} at {1:0.#} Mbit/s the delay rose from {2:0} ms to {3:0} ms on average (worst {4:0} ms), loss {5:0.#}%.",
                p.Name == "Download" ? "downloading" : "uploading", p.ThroughputMbps, idle.AvgMs, p.AvgMs, p.MaxMs, p.LossPercent));
        }

        if (grade is "A" or "B")
            f.Add("Delay stays low even when the line is full. Bufferbloat is not your problem; if you still see lag, look at Wi-Fi, the game server, or the other results.");
        else
        {
            f.Add("Delay rises a lot when the line is busy. Packets are queuing in your modem or router (bufferbloat), which causes lag and loss for games and calls whenever anything else uses the connection.");
            f.Add("What helps is on the router: turn on Smart Queue Management (SQM, fq_codel or CAKE) if it has it, or set its speed limit to about 90% of what your line really delivers. If the router has neither, ask the provider or consider a router that does. Settings on this PC cannot fix this; closing downloads and cloud sync while you play does.");
            if (down.Received > 0 && up.Received > 0 && Delta(up) > Delta(down) * 2 && Delta(up) > 30)
                f.Add("Uploading hurts much more than downloading, which is typical for cable and DSL lines with a small upstream.");
        }
        foreach (var p in measured.Where(p => p.LossPercent >= DiagnosticsAdvisor.LossThresholdPercent && p.Received > 0))
            f.Add($"Some pings were lost while {(p.Name == "Download" ? "downloading" : "uploading")} ({p.LossPercent:0.#}%). Loss that appears only under load is a full queue dropping packets, not a fault of this PC.");
        return (grade, f);
    }

    public async Task<MtuResult> RunMtuAsync(CancellationToken ct)
    {
        var ip = IPAddress.Parse(Target);
        async Task<bool> Passes(int payload)
        {
            for (var i = 0; i < 2; i++)
            {
                var r = await _mtu.PingAsync(ip, payload, 1500, ct).ConfigureAwait(false);
                if (r == DontFragmentResult.Reply) return true;
                if (r == DontFragmentResult.TooBig) return false;
            }
            return false;
        }

        const int header = 28; // 20 bytes IP + 8 bytes ICMP
        if (await Passes(1472).ConfigureAwait(false))
            return new MtuResult(1500, null, ["Full-size packets (1500 bytes) pass without being split. Nothing to change."]);
        if (!await Passes(548).ConfigureAwait(false))
            return new MtuResult(null, "No ping reply arrived, so the packet size limit cannot be measured here (some networks block ping).", []);

        int lo = 548, hi = 1472;
        while (hi - lo > 1)
        {
            ct.ThrowIfCancellationRequested();
            var mid = (lo + hi) / 2;
            if (await Passes(mid).ConfigureAwait(false)) lo = mid; else hi = mid;
        }
        var mtu = lo + header;
        var notes = new List<string>();
        if (mtu >= 1450) notes.Add($"The largest packet that passes whole is {mtu} bytes. Values like 1492 are normal on DSL (PPPoE) and some fibre lines. Windows finds this limit by itself, so nothing needs changing.");
        else notes.Add($"The largest packet that passes whole is only {mtu} bytes. That is unusual and typical of a tunnel or VPN on the path. Windows adapts automatically; if big pages stall while small ones load, tell your provider.");
        notes.Add("ONYXNET never changes the MTU: a wrong value breaks connections, and Windows already handles this.");
        return new MtuResult(mtu, null, notes);
    }
}
