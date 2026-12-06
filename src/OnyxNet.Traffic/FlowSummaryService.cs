using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Traffic;

public sealed class FlowSummaryService : IFlowSummary
{
    public const int MaxEndpoints = 5000;

    private readonly object _gate = new();
    private readonly Dictionary<string, (long Down, long Up)> _endpoints = new(StringComparer.Ordinal);
    private (long Down, long Up) _tcp, _udp;
    private DateTimeOffset _since = DateTimeOffset.UtcNow;

    public FlowSummaryService(IProcessTrafficMonitor trace) => trace.FlowObserved += OnFlow;

    public void OnFlow(NetworkFlow f)
    {
        var key = (f.RemoteAddress.IsIPv4MappedToIPv6 ? f.RemoteAddress.MapToIPv4() : f.RemoteAddress).ToString();
        lock (_gate)
        {
            _endpoints.TryGetValue(key, out var cur);
            _endpoints[key] = f.IsSend ? (cur.Down, cur.Up + f.Bytes) : (cur.Down + f.Bytes, cur.Up);

            if (f.Protocol == TransportProtocol.Tcp) _tcp = f.IsSend ? (_tcp.Down, _tcp.Up + f.Bytes) : (_tcp.Down + f.Bytes, _tcp.Up);
            else _udp = f.IsSend ? (_udp.Down, _udp.Up + f.Bytes) : (_udp.Down + f.Bytes, _udp.Up);

            if (_endpoints.Count > MaxEndpoints)
            {
                // Forget the smallest hosts so a port scan or a torrent cannot grow memory without bound.
                foreach (var k in _endpoints.OrderBy(p => p.Value.Down + p.Value.Up).Take(MaxEndpoints / 10).Select(p => p.Key).ToList())
                    _endpoints.Remove(k);
            }
        }
    }

    public FlowSummarySnapshot Snapshot(int top)
    {
        lock (_gate)
        {
            var endpoints = _endpoints
                .OrderByDescending(p => p.Value.Down + p.Value.Up)
                .Take(Math.Max(0, top))
                .Select(p => new EndpointTrafficTotal(p.Key, p.Value.Down, p.Value.Up))
                .ToList();
            return new FlowSummarySnapshot(_since,
                [new ProtocolTrafficTotal(TransportProtocol.Tcp, _tcp.Down, _tcp.Up), new ProtocolTrafficTotal(TransportProtocol.Udp, _udp.Down, _udp.Up)],
                endpoints, _endpoints.Count);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _endpoints.Clear();
            _tcp = _udp = default;
            _since = DateTimeOffset.UtcNow;
        }
    }
}
