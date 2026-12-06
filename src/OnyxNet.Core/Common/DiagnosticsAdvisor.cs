using System.Globalization;
using OnyxNet.Core.Models;

namespace OnyxNet.Core.Common;

/// <summary>
/// Turns measurements into plain statements. The main job is to say <i>where</i> a problem is, because most packet loss is not on
/// the PC: if the loss is already there on the way to the router, or only beyond it, no setting on this computer can fix it.
/// </summary>
public static class DiagnosticsAdvisor
{
    public const double LossThresholdPercent = 1.0;
    public const double HighLatencyMs = 100;
    public const double HighJitterMs = 30;

    public static IReadOnlyList<string> Advise(IReadOnlyList<LatencyResult> latency, IReadOnlyList<DnsTimingResult> dns, string? adapterType)
    {
        var f = new List<string>();
        var gateway = latency.FirstOrDefault(l => l.Target.IsGateway);
        var internet = latency.Where(l => !l.Target.IsGateway).ToList();
        var wireless = adapterType is not null && adapterType.Contains("Wireless", StringComparison.OrdinalIgnoreCase);
        var inv = CultureInfo.InvariantCulture;

        if (gateway is null)
            f.Add("No router (default gateway) was found, so the test could not tell whether a problem is inside your home network or beyond it.");

        var gatewayLossy = gateway is not null && gateway.LossPercent >= LossThresholdPercent;
        var internetLossy = internet.Count > 0 && internet.All(i => i.LossPercent >= LossThresholdPercent);
        var internetAnswered = internet.Any(i => i.Received > 0);

        if (gatewayLossy)
            f.Add(string.Format(inv, "{0:0.#}% of the packets to your router were lost. The problem is between this PC and your router" + (wireless ? " (you are on Wi-Fi: signal, distance, interference, or a crowded channel are the usual causes; a network cable removes this)." : " (check the cable, the port and the router)."),
                gateway!.LossPercent) + " No setting on this PC can fix that.");
        else if (internetLossy)
            f.Add("Your router answers without loss, but packets to the internet are being lost. The loss starts beyond your router, on your internet line or at your provider. Restarting the router can help; otherwise this is a matter for your provider. Settings on this PC will not fix it.");
        else if (internet.Count > 0 && !internetAnswered)
            f.Add("None of the internet test addresses answered. They may be blocked by your network (some networks drop ping), or the connection is down.");
        else if (internet.Any(i => i.LossPercent >= LossThresholdPercent))
            f.Add("Some packets to one internet address were lost while the others were fine. That points to that route or to the target dropping ping, not to this PC.");
        else if (gateway is not null && internet.Count > 0)
            f.Add("No packet loss was measured in this test. If you still see lag in a game, it may come from the game server, the game's own settings, or loss that happens only at certain times: run the test again when it happens.");

        foreach (var i in internet.Where(i => i.AvgMs is > HighLatencyMs))
            f.Add(string.Format(inv, "{0} answered slowly ({1:0} ms on average). Latency is mostly distance and routing; this PC cannot reduce it much.", i.Target.Label, i.AvgMs));

        var shaky = latency.Where(l => l.JitterMs is > HighJitterMs).ToList();
        if (shaky.Count > 0)
            f.Add(string.Format(inv, "Reply times vary a lot ({0}). Jitter hurts voice calls and fast games more than a high average does. On Wi-Fi this is often interference or a distant access point.",
                string.Join(", ", shaky.Select(s => $"{s.Target.Label} {s.JitterMs:0} ms"))));

        if (gateway is { AvgMs: > 20 } && !gatewayLossy)
            f.Add(string.Format(inv, "Your router needed {0:0} ms on average, which is slow for a router next to you. " + (wireless ? "Wi-Fi is the likely reason." : "The router or the link may be busy."), gateway.AvgMs));

        var answered = dns.Where(d => d.MedianMs.HasValue).OrderBy(d => d.MedianMs).ToList();
        var current = dns.FirstOrDefault(d => d.IsCurrent && d.MedianMs.HasValue);
        if (answered.Count > 0 && current is not null && answered[0].Address != current.Address && current.MedianMs - answered[0].MedianMs >= 10)
            f.Add(string.Format(inv, "{0} answered DNS queries {1:0} ms faster than your current server. DNS speed only affects how long it takes to look up a name, not game ping or loss.",
                answered[0].Label, current.MedianMs - answered[0].MedianMs));
        else if (dns.Any(d => d.IsCurrent && d.Answered == 0))
            f.Add("Your current DNS server did not answer the test queries. If websites fail to load by name, try another DNS server below.");

        return f;
    }
}
