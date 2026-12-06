using OnyxNet.Core.Models;

namespace OnyxNet.Core.Common;

public static class LatencyStats
{
    /// <summary>Summarizes round-trip times of the replies (null = no reply) of one ping series.</summary>
    public static LatencyResult From(PingTarget target, IReadOnlyList<double?> replies, string? error = null)
    {
        var rtts = replies.Where(r => r.HasValue).Select(r => r!.Value).ToList();
        var sent = replies.Count;
        var loss = sent == 0 ? 0 : (sent - rtts.Count) * 100.0 / sent;
        if (rtts.Count == 0) return new LatencyResult(target, sent, 0, null, null, null, null, sent == 0 ? 0 : 100, error);

        // Jitter: mean absolute difference between consecutive replies (the figure calls and games care about).
        double? jitter = null;
        if (rtts.Count > 1)
        {
            double sum = 0;
            for (var i = 1; i < rtts.Count; i++) sum += Math.Abs(rtts[i] - rtts[i - 1]);
            jitter = sum / (rtts.Count - 1);
        }
        return new LatencyResult(target, sent, rtts.Count, rtts.Min(), rtts.Average(), rtts.Max(), jitter, loss, error);
    }

    public static double? Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0) return null;
        var s = values.OrderBy(v => v).ToList();
        return s.Count % 2 == 1 ? s[s.Count / 2] : (s[s.Count / 2 - 1] + s[s.Count / 2]) / 2;
    }
}
