using CommunityToolkit.Mvvm.ComponentModel;
using OnyxNet.Core.Common;
using OnyxNet.Core.Models;

namespace OnyxNet.App.ViewModels;

/// <summary>Row in the Connections grid. Updated in place so selection and scroll position survive refreshes.</summary>
public sealed partial class ConnectionRowViewModel : ObservableObject
{
    public ConnectionRowViewModel(ConnectionEntry entry)
    {
        Key = entry.Connection.Key;
        Entry = entry;
    }

    public string Key { get; }
    public ConnectionEntry Entry { get; private set; }

    public string Process => Entry.Process.Name;
    public int Pid => Entry.Connection.ProcessId;
    public string LocalIp => Entry.Connection.LocalAddress.ToString();
    public int LocalPort => Entry.Connection.LocalPort;
    public string RemoteIp => Entry.Connection.RemoteAddress?.ToString() ?? "—";
    public int? RemotePort => Entry.Connection.RemoteAddress is null ? null : Entry.Connection.RemotePort;
    public string Protocol => (Entry.Connection.Protocol == TransportProtocol.Tcp ? "TCP" : "UDP") + (Entry.Connection.IsIPv6 ? " (v6)" : "");
    public string State => StateText(Entry.Connection);
    public DateTimeOffset FirstObserved => Entry.FirstObserved;
    public string FirstObservedText => Entry.FirstObserved.ToString("HH:mm:ss");
    public string Path => Entry.Process.ExecutablePath ?? (Entry.Process.AccessDenied ? "Access denied" : "Unavailable");
    public string Scope => Entry.Connection.RemoteAddress is null
        ? "Local endpoint (no remote peer reported)"
        : IpClassifier.IsLocalOrPrivate(Entry.Connection.RemoteAddress) ? "Local or private network" : "Public internet address";

    public void Update(ConnectionEntry entry)
    {
        var stateChanged = StateText(entry.Connection) != State;
        var pathChanged = entry.Process.ExecutablePath != Entry.Process.ExecutablePath;
        Entry = entry;
        if (stateChanged) OnPropertyChanged(nameof(State));
        if (pathChanged) OnPropertyChanged(nameof(Path));
    }

    public static string StateText(ConnectionRecord c) => c.State switch
    {
        null => "Bound", // UDP endpoint: bound locally, no connection state exists
        TcpConnectionState.Listen => "Listen",
        TcpConnectionState.Established => "Established",
        TcpConnectionState.TimeWait => "Time Wait",
        TcpConnectionState.CloseWait => "Close Wait",
        TcpConnectionState.SynSent => "Syn Sent",
        TcpConnectionState.SynReceived => "Syn Received",
        TcpConnectionState.FinWait1 => "Fin Wait 1",
        TcpConnectionState.FinWait2 => "Fin Wait 2",
        TcpConnectionState.Closing => "Closing",
        TcpConnectionState.LastAck => "Last Ack",
        TcpConnectionState.Closed => "Closed",
        TcpConnectionState.DeleteTcb => "Delete TCB",
        _ => c.State.ToString()!,
    };
}
