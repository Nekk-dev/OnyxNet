using System.Globalization;
using OnyxNet.Core.Models;

namespace OnyxNet.Core.Common;

/// <summary>One display period of the traffic history. Bytes are null when nothing was recorded (ONYXNET was not running).</summary>
public sealed record TrafficPeriod(DateTime LocalStart, string Label, long? BytesDown, long? BytesUp);

public static class TrafficAggregator
{
    public static (int Count, TimeSpan Step) Layout(TrafficRange range) => range switch
    {
        TrafficRange.LastHour => (60, TimeSpan.FromMinutes(1)),
        TrafficRange.Last24Hours => (24, TimeSpan.FromHours(1)),
        TrafficRange.Last7Days => (7, TimeSpan.FromDays(1)),
        _ => (30, TimeSpan.FromDays(1)),
    };

    /// <summary>Start of the oldest period shown, as a UTC instant, so the repository can be queried for exactly that window.</summary>
    public static DateTimeOffset WindowStart(TrafficRange range, DateTimeOffset now, TimeZoneInfo tz)
    {
        var (count, step) = Layout(range);
        var first = Step(Floor(TimeZoneInfo.ConvertTime(now, tz).DateTime, step), step, -(count - 1));
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(first, tz), TimeSpan.Zero);
    }

    /// <summary>Groups per-minute records into local-time periods ending with the one that contains <paramref name="now"/>.</summary>
    public static IReadOnlyList<TrafficPeriod> Aggregate(IReadOnlyList<TrafficPoint> minutes, TrafficRange range, DateTimeOffset now, TimeZoneInfo tz)
    {
        var (count, step) = Layout(range);
        var last = Floor(TimeZoneInfo.ConvertTime(now, tz).DateTime, step);
        var sums = new Dictionary<DateTime, (long Down, long Up)>();
        foreach (var m in minutes)
        {
            var key = Floor(TimeZoneInfo.ConvertTime(m.Start, tz).DateTime, step);
            sums.TryGetValue(key, out var cur);
            sums[key] = (cur.Down + m.BytesDown, cur.Up + m.BytesUp);
        }

        var list = new List<TrafficPeriod>(count);
        for (var i = count - 1; i >= 0; i--)
        {
            var start = Step(last, step, -i);
            var label = step.TotalDays >= 1 ? start.ToString("ddd d MMM", CultureInfo.CurrentCulture)
                      : step.TotalHours >= 1 ? start.ToString("ddd HH:mm", CultureInfo.CurrentCulture)
                      : start.ToString("HH:mm", CultureInfo.CurrentCulture);
            list.Add(sums.TryGetValue(start, out var v)
                ? new TrafficPeriod(start, label, v.Down, v.Up)
                : new TrafficPeriod(start, label, null, null));
        }
        return list;
    }

    private static DateTime Floor(DateTime t, TimeSpan step) =>
        step.TotalDays >= 1 ? t.Date
        : step.TotalHours >= 1 ? new DateTime(t.Year, t.Month, t.Day, t.Hour, 0, 0, DateTimeKind.Unspecified)
        : new DateTime(t.Year, t.Month, t.Day, t.Hour, t.Minute, 0, DateTimeKind.Unspecified);

    private static DateTime Step(DateTime t, TimeSpan step, int n) =>
        step.TotalDays >= 1 ? t.AddDays(n) : step.TotalHours >= 1 ? t.AddHours(n) : t.AddMinutes(n);
}
