using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Session;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Traffic;

/// <summary>
/// Receives per-process network byte counts from the Windows kernel network trace (ETW, TCP and UDP over IPv4 and IPv6).
/// Only the size, owning process id and remote endpoint of each send or receive are used; no payload is available. Per-application
/// traffic keeps only byte counts; remote endpoints are used live by the P2P Tracker for the program the user chose.
/// Starting a kernel trace session needs administrator rights, so this is created only for an elevated process.
/// </summary>
public sealed class EtwNetworkSource : INetworkByteSource
{
    private TraceEventSession? _session;
    private Task? _pump;

    public event Action<NetworkBytes>? BytesTransferred;
    public event Action<NetworkFlow>? FlowObserved;

    public void Start()
    {
        if (!OperationSystem.IsWindows) throw new PlatformNotSupportedException("Per-application traffic needs Windows event tracing.");

        // A previous run that crashed can leave the kernel session behind; stop it so this run can start cleanly.
        try { TraceEventSession.GetActiveSession(KernelTraceEventParser.KernelSessionName)?.Stop(); } catch { /* not ours, or already gone */ }

        var session = new TraceEventSession(KernelTraceEventParser.KernelSessionName) { StopOnDispose = true };
        try
        {
            session.EnableKernelProvider(KernelTraceEventParser.Keywords.NetworkTCPIP);
            var kernel = session.Source.Kernel;
            // The kernel reports the remote endpoint in daddr/dport for receives as well as sends (checked on Windows: using saddr on a
            // receive returned this computer's own address).
            kernel.TcpIpSend += d => Emit(d.ProcessID, d.size, true, TransportProtocol.Tcp, d.daddr, d.dport);
            kernel.TcpIpRecv += d => Emit(d.ProcessID, d.size, false, TransportProtocol.Tcp, d.daddr, d.dport);
            kernel.UdpIpSend += d => Emit(d.ProcessID, d.size, true, TransportProtocol.Udp, d.daddr, d.dport);
            kernel.UdpIpRecv += d => Emit(d.ProcessID, d.size, false, TransportProtocol.Udp, d.daddr, d.dport);
            kernel.TcpIpSendIPV6 += d => Emit(d.ProcessID, d.size, true, TransportProtocol.Tcp, d.daddr, d.dport);
            kernel.TcpIpRecvIPV6 += d => Emit(d.ProcessID, d.size, false, TransportProtocol.Tcp, d.daddr, d.dport);
            kernel.UdpIpSendIPV6 += d => Emit(d.ProcessID, d.size, true, TransportProtocol.Udp, d.daddr, d.dport);
            kernel.UdpIpRecvIPV6 += d => Emit(d.ProcessID, d.size, false, TransportProtocol.Udp, d.daddr, d.dport);
        }
        catch
        {
            session.Dispose();
            throw;
        }
        _session = session;
        _pump = Task.Factory.StartNew(() => session.Source.Process(), TaskCreationOptions.LongRunning);
    }

    private void Emit(int pid, int size, bool isSend, TransportProtocol protocol, System.Net.IPAddress? remote, int remotePort)
    {
        if (size <= 0 || pid < 0) return;
        // Traffic between programs on this computer never touches the network and would be counted twice.
        if (remote is not null && System.Net.IPAddress.IsLoopback(remote)) return;
        BytesTransferred?.Invoke(new NetworkBytes(pid, size, isSend));
        if (remote is not null) FlowObserved?.Invoke(new NetworkFlow(pid, protocol, remote, remotePort, size, isSend));
    }

    public void Dispose()
    {
        try { _session?.Dispose(); } catch { /* shutting down */ }
        try { _pump?.Wait(TimeSpan.FromSeconds(2)); } catch { /* the pump ends with an exception when the session stops */ }
        _session = null;
    }
}

internal static class OperationSystem
{
    public static bool IsWindows => OperatingSystem.IsWindows();
}
