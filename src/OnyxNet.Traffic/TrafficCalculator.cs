using OnyxNet.Core.Models;

namespace OnyxNet.Traffic;

public sealed record AdapterDelta(string AdapterId, string AdapterName, long BytesDown, long BytesUp);

public sealed record TrafficUpdate(TrafficSnapshot Snapshot, IReadOnlyList<AdapterDelta> Deltas);

/// <summary>
/// Turns successive raw interface counter readings into rates and byte deltas. Pure and deterministic so it can be
/// unit tested. A counter that goes backwards (adapter reset) or a long gap between readings (sleep) re-baselines the
/// adapter instead of producing a bogus spike.
/// </summary>
public sealed class TrafficCalculator
{
    /// <summary>Gaps longer than this are not trusted for rate calculation (system sleep, debugger pause).</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromSeconds(10);

    private sealed class State
    {
        public long LastDown, LastUp;
        public DateTimeOffset LastTime;
        public long SessionDown, SessionUp;
    }

    private readonly Dictionary<string, State> _adapters = new(StringComparer.OrdinalIgnoreCase);
    private readonly DateTimeOffset _sessionStarted;
    private long _retiredDown, _retiredUp; // session bytes of adapters that disappeared, so the total never goes down

    public TrafficCalculator(DateTimeOffset sessionStarted) => _sessionStarted = sessionStarted;

    /// <summary>Returns null while no adapter has a baseline to measure against yet.</summary>
    public TrafficUpdate? Update(IReadOnlyList<InterfaceCounters> counters, DateTimeOffset now)
    {
        var active = counters.Where(c => c.IsUp && !c.IsLoopback).ToList();

        // Forget adapters that went away so they get a fresh baseline when they return.
        foreach (var gone in _adapters.Keys.Where(k => active.All(a => !string.Equals(a.AdapterId, k, StringComparison.OrdinalIgnoreCase))).ToList())
        {
            _retiredDown += _adapters[gone].SessionDown;
            _retiredUp += _adapters[gone].SessionUp;
            _adapters.Remove(gone);
        }

        var rows = new List<AdapterTraffic>();
        var deltas = new List<AdapterDelta>();
        double totalDown = 0, totalUp = 0;

        foreach (var c in active)
        {
            if (!_adapters.TryGetValue(c.AdapterId, out var st))
            {
                _adapters[c.AdapterId] = new State { LastDown = c.BytesReceived, LastUp = c.BytesSent, LastTime = now };
                continue;
            }

            var elapsed = (now - st.LastTime).TotalSeconds;
            var dDown = c.BytesReceived - st.LastDown;
            var dUp = c.BytesSent - st.LastUp;
            var trusted = elapsed > 0 && elapsed <= MaxGap.TotalSeconds && dDown >= 0 && dUp >= 0;

            st.LastDown = c.BytesReceived;
            st.LastUp = c.BytesSent;
            st.LastTime = now;

            double down = 0, up = 0;
            if (trusted)
            {
                down = dDown / elapsed;
                up = dUp / elapsed;
                st.SessionDown += dDown;
                st.SessionUp += dUp;
                if (dDown > 0 || dUp > 0) deltas.Add(new AdapterDelta(c.AdapterId, c.Name, dDown, dUp));
            }

            totalDown += down;
            totalUp += up;
            rows.Add(new AdapterTraffic(c.AdapterId, c.Name, c.Description, c.Type, c.IsUp, down, up,
                st.SessionDown, st.SessionUp, c.LinkSpeedBitsPerSecond));
        }

        if (rows.Count == 0) return null;

        var snapshot = new TrafficSnapshot(
            now, true, null, totalDown, totalUp,
            _retiredDown + rows.Sum(r => r.SessionBytesDown), _retiredUp + rows.Sum(r => r.SessionBytesUp), _sessionStarted, rows);
        return new TrafficUpdate(snapshot, deltas);
    }
}
