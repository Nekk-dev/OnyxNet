using System.Net;
using OnyxNet.Core.Common;
using OnyxNet.Core.Models;

namespace OnyxNet.Tests;

public class ConnectionFilterTests
{
    private static ConnectionEntry Tcp(string proc, int pid, string remote, int rport, TcpConnectionState state = TcpConnectionState.Established, string? path = null)
        => new(new ConnectionRecord(TransportProtocol.Tcp, IPAddress.Parse("192.168.1.2"), 50000, IPAddress.Parse(remote), rport, state, pid),
               new ProcessDetails(pid, proc, path, false), DateTimeOffset.Now);

    private static ConnectionEntry Udp(string proc, int pid, int port)
        => new(new ConnectionRecord(TransportProtocol.Udp, IPAddress.Any, port, null, 0, null, pid),
               new ProcessDetails(pid, proc, null, false), DateTimeOffset.Now);

    private readonly ConnectionEntry[] _all =
    [
        Tcp("chrome", 100, "142.250.1.1", 443),
        Tcp("steam", 200, "10.0.0.5", 27015),
        Tcp("svchost", 300, "8.8.8.8", 53, TcpConnectionState.TimeWait, @"C:\Windows\System32\svchost.exe"),
        Udp("chrome", 100, 5353),
    ];

    private IEnumerable<string> Run(ConnectionFilter f) => _all.Where(f.Matches).Select(e => $"{e.Process.Name}:{e.Connection.Protocol}");

    [Fact] public void Empty_filter_matches_everything() => Assert.Equal(4, _all.Count(new ConnectionFilter().Matches));

    [Fact] public void Process_text_matches_name_pid_or_path()
    {
        Assert.Equal(["steam:Tcp"], Run(new ConnectionFilter { ProcessText = "STEA" }));
        Assert.Equal(["svchost:Tcp"], Run(new ConnectionFilter { ProcessText = "300" }));
        Assert.Equal(["svchost:Tcp"], Run(new ConnectionFilter { ProcessText = "system32" }));
    }

    [Fact] public void Ip_search_checks_local_and_remote() => Assert.Equal(["steam:Tcp"], Run(new ConnectionFilter { IpText = "10.0.0" }));

    [Fact] public void Port_search_checks_local_and_remote()
    {
        Assert.Equal(["svchost:Tcp"], Run(new ConnectionFilter { PortText = "53" }.WithoutUdp()));
        Assert.Equal(["chrome:Udp"], Run(new ConnectionFilter { PortText = "5353" }));
    }

    [Fact] public void Protocol_and_state_filters()
    {
        Assert.Single(_all, new ConnectionFilter { Protocol = TransportProtocol.Udp }.Matches);
        Assert.Equal(["svchost:Tcp"], Run(new ConnectionFilter { State = TcpConnectionState.TimeWait }));
    }

    [Fact] public void Application_filter_is_exact() => Assert.Equal(2, _all.Count(new ConnectionFilter { Application = "chrome" }.Matches));

    [Fact] public void External_scope_excludes_private_and_endpoints_without_remote()
        => Assert.Equal(["chrome:Tcp", "svchost:Tcp"], Run(new ConnectionFilter { Scope = EndpointScope.ExternalOnly }));

    [Fact] public void Local_scope_keeps_private_remote_and_remote_less_entries()
        => Assert.Equal(["steam:Tcp", "chrome:Udp"], Run(new ConnectionFilter { Scope = EndpointScope.LocalOnly }));

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.0.1", true)]
    [InlineData("169.254.1.1", true)]
    [InlineData("8.8.8.8", false)]
    [InlineData("::1", true)]
    [InlineData("fe80::1", true)]
    [InlineData("fd12:3456::1", true)]
    [InlineData("2001:4860:4860::8888", false)]
    public void IpClassifier_classifies(string ip, bool local) => Assert.Equal(local, IpClassifier.IsLocalOrPrivate(IPAddress.Parse(ip)));
}

internal static class FilterExt
{
    public static ConnectionFilter WithoutUdp(this ConnectionFilter f) { f.Protocol = TransportProtocol.Tcp; return f; }
}
