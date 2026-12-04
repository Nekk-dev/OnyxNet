using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OnyxNet.App.Services;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.App.ViewModels;

public sealed partial class LocalPortsViewModel : ObservableObject
{
    private readonly IConnectionMonitor _monitor;
    private readonly IUiDispatcher _ui;
    private readonly Dictionary<string, PortRowViewModel> _byKey = new();
    private readonly ICollectionView _view;

    public LocalPortsViewModel(IConnectionMonitor monitor, IUiDispatcher ui)
    {
        _monitor = monitor;
        _ui = ui;
        _view = CollectionViewSource.GetDefaultView(Rows);
        _view.Filter = Matches;
        _view.SortDescriptions.Add(new SortDescription(nameof(PortRowViewModel.Port), ListSortDirection.Ascending));

        _selectedKind = KindOptions[0];
        _selectedProtocol = ProtocolOptions[0];
        _selectedIpVersion = IpVersionOptions[0];
        _selectedState = StateOptions[0];

        _monitor.SnapshotUpdated += (_, s) => _ui.Post(() => Apply(s));
        if (_monitor.Latest is { } latest) Apply(latest);
    }

    public ObservableCollection<PortRowViewModel> Rows { get; } = [];
    public ICollectionView View => _view;

    // Kind options make the distinction between listeners, UDP endpoints and live connections explicit.
    public IReadOnlyList<string> KindOptions { get; } =
        ["Listening and bound only", "Listening TCP ports", "Bound UDP endpoints", "Established connections", "Everything"];
    public IReadOnlyList<string> ProtocolOptions { get; } = ["TCP and UDP", "TCP", "UDP"];
    public IReadOnlyList<string> IpVersionOptions { get; } = ["IPv4 and IPv6", "IPv4", "IPv6"];
    public IReadOnlyList<string> StateOptions { get; } = ["Any state", "Listen", "Established", "Time Wait", "Close Wait", "Bound"];

    [ObservableProperty] private string _portText = "";
    [ObservableProperty] private string _processText = "";
    [ObservableProperty] private string _selectedKind;
    [ObservableProperty] private string _selectedProtocol;
    [ObservableProperty] private string _selectedIpVersion;
    [ObservableProperty] private string _selectedState;
    [ObservableProperty] private bool _isLoading = true;
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private string _summary = "Reading local ports…";
    [ObservableProperty] private bool _showNoMatches;

    partial void OnPortTextChanged(string value) => Refilter();
    partial void OnProcessTextChanged(string value) => Refilter();
    partial void OnSelectedKindChanged(string value) => Refilter();
    partial void OnSelectedProtocolChanged(string value) => Refilter();
    partial void OnSelectedIpVersionChanged(string value) => Refilter();
    partial void OnSelectedStateChanged(string value) => Refilter();

    private bool Matches(object o)
    {
        if (o is not PortRowViewModel r) return false;
        var c = r.Entry.Connection;

        var kindOk = SelectedKind switch
        {
            "Listening TCP ports" => r.Kind == PortKind.ListeningTcp,
            "Bound UDP endpoints" => r.Kind == PortKind.BoundUdp,
            "Established connections" => r.Kind == PortKind.Established,
            "Everything" => true,
            _ => r.Kind is PortKind.ListeningTcp or PortKind.BoundUdp,
        };
        if (!kindOk) return false;
        if (SelectedProtocol == "TCP" && c.Protocol != TransportProtocol.Tcp) return false;
        if (SelectedProtocol == "UDP" && c.Protocol != TransportProtocol.Udp) return false;
        if (SelectedIpVersion == "IPv4" && c.IsIPv6) return false;
        if (SelectedIpVersion == "IPv6" && !c.IsIPv6) return false;
        if (SelectedState != "Any state" && r.State != SelectedState) return false;

        if (!string.IsNullOrWhiteSpace(PortText) && !r.Port.ToString().Contains(PortText.Trim(), StringComparison.Ordinal)) return false;
        if (!string.IsNullOrWhiteSpace(ProcessText))
        {
            var t = ProcessText.Trim();
            if (!(int.TryParse(t, out var pid) && pid == r.Pid) &&
                !r.Process.Contains(t, StringComparison.OrdinalIgnoreCase) &&
                !r.Path.Contains(t, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }

    private void Apply(ConnectionSnapshot s)
    {
        IsLoading = false;
        ErrorText = s.Error is not null && !s.TcpAvailable && !s.UdpAvailable ? s.Error : null;

        var seen = new HashSet<string>(s.Entries.Count);
        foreach (var e in s.Entries)
        {
            var key = e.Connection.Key;
            seen.Add(key);
            if (_byKey.TryGetValue(key, out var row)) row.Update(e);
            else
            {
                var created = new PortRowViewModel(e);
                _byKey[key] = created;
                Rows.Add(created);
            }
        }
        if (_byKey.Count != seen.Count)
            foreach (var key in _byKey.Keys.Where(k => !seen.Contains(k)).ToList())
            {
                Rows.Remove(_byKey[key]);
                _byKey.Remove(key);
            }
        Refilter();
    }

    private void Refilter()
    {
        _view.Refresh();
        var shown = _view.Cast<object>().Count();
        var listening = Rows.Count(r => r.Kind == PortKind.ListeningTcp);
        var udp = Rows.Count(r => r.Kind == PortKind.BoundUdp);
        var reachable = Rows.Count(r => r.Kind is PortKind.ListeningTcp or PortKind.BoundUdp && r.Scope is BindingScope.AllInterfaces or BindingScope.SpecificAddress);
        Summary = $"Showing {shown:N0} · {listening:N0} listening TCP · {udp:N0} bound UDP · {reachable:N0} bound to a network interface (potentially reachable)";
        ShowNoMatches = Rows.Count > 0 && shown == 0;
    }

    [RelayCommand]
    private void ClearFilters()
    {
        PortText = "";
        ProcessText = "";
        SelectedKind = KindOptions[0];
        SelectedProtocol = ProtocolOptions[0];
        SelectedIpVersion = IpVersionOptions[0];
        SelectedState = StateOptions[0];
    }
}
