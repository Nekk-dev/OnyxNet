using CommunityToolkit.Mvvm.ComponentModel;
using OnyxNet.Core.Common;
using OnyxNet.Core.Models;

namespace OnyxNet.App.ViewModels;

public sealed class PortRowViewModel : ObservableObject
{
    public PortRowViewModel(ConnectionEntry entry)
    {
        Key = entry.Connection.Key;
        Entry = entry;
    }

    public string Key { get; }
    public ConnectionEntry Entry { get; private set; }

    public int Port => Entry.Connection.LocalPort;
    public string Protocol => (Entry.Connection.Protocol == TransportProtocol.Tcp ? "TCP" : "UDP") + (Entry.Connection.IsIPv6 ? " (v6)" : "");
    public string Process => Entry.Process.Name;
    public int Pid => Entry.Connection.ProcessId;
    public string LocalAddress => Entry.Connection.LocalAddress.ToString();
    public string State => ConnectionRowViewModel.StateText(Entry.Connection);
    public string Path => Entry.Process.ExecutablePath ?? (Entry.Process.AccessDenied ? "Access denied" : "Unavailable");
    public PortKind Kind => ExposureAnalyzer.KindOf(Entry.Connection);
    public string KindText => ExposureAnalyzer.DescribeKind(Kind);
    public BindingScope Scope => ExposureAnalyzer.ScopeOf(Entry.Connection);
    public string Reachability => ExposureAnalyzer.DescribeScope(Entry.Connection);
    public string TypicalService => WellKnownPorts.Lookup(Port) ?? "—";

    public void Update(ConnectionEntry entry)
    {
        var changed = entry.Connection.State != Entry.Connection.State || entry.Process.ExecutablePath != Entry.Process.ExecutablePath;
        Entry = entry;
        if (changed) OnPropertyChanged(string.Empty);
    }
}
