using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;
using OnyxNet.Network.Connections;

namespace OnyxNet.Tests;

public class ConnectionMonitorTests
{
    private sealed class FakeReader : IConnectionTableReader
    {
        public List<ConnectionRecord> Records { get; } = [];
        public string? Error { get; set; }
        public bool Throw { get; set; }
        public ConnectionTableResult Read()
            => Throw ? throw new InvalidOperationException("boom") : new(Records.ToList(), true, true, Error);
    }

    private sealed class FakeProcesses : IProcessInfoProvider
    {
        public ProcessDetails Resolve(int pid) => new(pid, $"proc{pid}", $@"C:\proc{pid}.exe", false);
        public void Prune(IReadOnlySet<int> livePids) { }
    }

    private static ConnectionRecord Established(int pid, int lport, string remote)
        => new(TransportProtocol.Tcp, IPAddress.Parse("10.0.0.2"), lport, IPAddress.Parse(remote), 443, TcpConnectionState.Established, pid);

    private static (ConnectionMonitorService svc, AppStatusService status, FakeReader reader) Create()
    {
        var reader = new FakeReader();
        var status = new AppStatusService(PrivilegeLevel.StandardUser, "1.0.0");
        return (new ConnectionMonitorService(reader, new FakeProcesses(), status, NullLogger<ConnectionMonitorService>.Instance), status, reader);
    }

    [Fact]
    public async Task First_cycle_does_not_flood_activity_but_later_new_connections_do()
    {
        var (svc, status, reader) = Create();
        var events = new List<ActivityEvent>();
        svc.ActivityRaised += (_, e) => events.Add(e);

        reader.Records.Add(Established(1, 50000, "1.1.1.1"));
        await svc.RefreshNowAsync();
        Assert.Empty(events);
        Assert.Equal(AppState.Monitoring, status.State);
        Assert.Equal(EngineState.Running, status.Engine);
        Assert.Single(svc.Latest!.Entries);

        reader.Records.Add(Established(2, 50001, "2.2.2.2"));
        await svc.RefreshNowAsync();
        Assert.Contains(events, e => e.Kind == ActivityKind.ConnectionEstablished && e.Description.Contains("2.2.2.2"));
        Assert.Contains(events, e => e.Kind == ActivityKind.ProcessStartedNetworkActivity && e.Description.Contains("proc2"));
    }

    [Fact]
    public async Task First_observed_time_is_stable_across_cycles()
    {
        var (svc, _, reader) = Create();
        reader.Records.Add(Established(1, 50000, "1.1.1.1"));
        await svc.RefreshNowAsync();
        var first = svc.Latest!.Entries[0].FirstObserved;
        await Task.Delay(30);
        await svc.RefreshNowAsync();
        Assert.Equal(first, svc.Latest!.Entries[0].FirstObserved);
    }

    [Fact]
    public async Task New_listener_raises_listening_port_event()
    {
        var (svc, _, reader) = Create();
        var events = new List<ActivityEvent>();
        svc.ActivityRaised += (_, e) => events.Add(e);
        await svc.RefreshNowAsync();
        reader.Records.Add(new ConnectionRecord(TransportProtocol.Tcp, IPAddress.Any, 9000, null, 0, TcpConnectionState.Listen, 5));
        await svc.RefreshNowAsync();
        Assert.Contains(events, e => e.Kind == ActivityKind.ListeningPortDetected && e.Description.Contains("9000"));
    }

    [Fact]
    public async Task Access_denied_is_reported_as_limited_permissions()
    {
        var (svc, status, reader) = Create();
        reader.Error = "UDP/IPv4: access denied";
        await svc.RefreshNowAsync();
        Assert.Equal(AppState.LimitedPermissions, status.State);
    }

    [Fact]
    public async Task Pause_and_resume_update_status()
    {
        var (svc, status, _) = Create();
        await svc.RefreshNowAsync();
        svc.Pause();
        Assert.Equal(AppState.Paused, status.State);
        Assert.Equal(EngineState.Paused, status.Engine);
        svc.Resume();
        Assert.Equal(AppState.Monitoring, status.State);
    }

    [Fact]
    public void Interval_is_clamped()
    {
        var (svc, _, _) = Create();
        svc.Interval = TimeSpan.FromMilliseconds(1);
        Assert.Equal(500, svc.Interval.TotalMilliseconds);
        svc.Interval = TimeSpan.FromHours(1);
        Assert.Equal(30000, svc.Interval.TotalMilliseconds);
    }
}
