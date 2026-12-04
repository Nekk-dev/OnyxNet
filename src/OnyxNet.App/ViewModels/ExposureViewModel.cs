using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OnyxNet.App.Services;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.App.ViewModels;

public sealed record AdapterRow(string Name, string Type, string Status, string Addresses, string Gateway, string Dns, string Mac, string Speed);

public sealed partial class ExposureViewModel : ObservableObject
{
    private readonly IConnectionMonitor _monitor;
    private readonly IAdapterProvider _adapters;
    private readonly IFirewallInspector _firewall;
    private readonly IPublicIpLookup _publicIp;
    private readonly IDialogService _dialogs;
    private readonly IUiDispatcher _ui;
    private int _refreshing;

    public ExposureViewModel(IConnectionMonitor monitor, IAdapterProvider adapters, IFirewallInspector firewall, IPublicIpLookup publicIp,
        IDialogService dialogs, IUiDispatcher ui)
    {
        _monitor = monitor;
        _adapters = adapters;
        _firewall = firewall;
        _publicIp = publicIp;
        _dialogs = dialogs;
        _ui = ui;
        _monitor.SnapshotUpdated += (_, s) => _ui.Post(() => ApplyServices(s));
        if (_monitor.Latest is { } l) ApplyServices(l);
    }

    public ObservableCollection<PortRowViewModel> ExposedServices { get; } = [];
    public ObservableCollection<AdapterRow> Interfaces { get; } = [];
    public ObservableCollection<FirewallRuleInfo> RelevantRules { get; } = [];
    public ObservableCollection<FirewallProfileState> FirewallProfiles { get; } = [];

    [ObservableProperty] private string _listeningSummary = "Reading local services…";
    [ObservableProperty] private string _gatewayText = "—";
    [ObservableProperty] private string _dnsText = "—";
    [ObservableProperty] private string _firewallStatus = "Not loaded yet.";
    [ObservableProperty] private string _publicIpText = "Not looked up. This needs an internet request and asks you first.";
    [ObservableProperty] private bool _isLoadingFirewall;
    [ObservableProperty] private bool _isLookingUpIp;
    [ObservableProperty] private int _loopbackCount;
    [ObservableProperty] private int _potentiallyReachableCount;

    private IReadOnlySet<int> _listeningPorts = new HashSet<int>();
    private IReadOnlySet<string> _listeningPaths = new HashSet<string>();
    private FirewallSnapshot? _lastFirewall;

    private void ApplyServices(ConnectionSnapshot s)
    {
        var listeners = s.Entries.Where(e => e.Connection.Protocol == TransportProtocol.Udp || e.Connection.IsListening).ToList();
        var reachable = listeners.Where(e => ExposureAnalyzer.ScopeOf(e.Connection) is BindingScope.AllInterfaces or BindingScope.SpecificAddress).ToList();

        PotentiallyReachableCount = reachable.Count;
        LoopbackCount = listeners.Count(e => ExposureAnalyzer.ScopeOf(e.Connection) == BindingScope.LoopbackOnly);
        ListeningSummary = $"{listeners.Count(e => e.Connection.IsListening):N0} listening TCP ports and {listeners.Count(e => e.Connection.Protocol == TransportProtocol.Udp):N0} bound UDP endpoints";

        _listeningPorts = listeners.Select(e => e.Connection.LocalPort).ToHashSet();
        _listeningPaths = listeners.Select(e => e.Process.ExecutablePath).Where(p => p is not null).Select(p => p!.ToLowerInvariant()).ToHashSet();

        // Replace wholesale: this list is small and only shown on one tab.
        ExposedServices.Clear();
        foreach (var e in reachable.OrderBy(e => e.Connection.LocalPort).ThenBy(e => e.Connection.Protocol).Take(500))
            ExposedServices.Add(new PortRowViewModel(e));
        RebuildRules();
    }

    public void RefreshInterfaces()
    {
        var list = _adapters.GetAdapters().Where(a => !a.IsLoopback).OrderByDescending(a => a.IsUp).ThenBy(a => a.Name).ToList();
        Interfaces.Clear();
        foreach (var a in list)
            Interfaces.Add(new AdapterRow(
                a.Name, a.Type, a.IsUp ? "Up" : "Down",
                a.Addresses.Count == 0 ? "—" : string.Join(", ", a.Addresses.Select(x => x.Address.ToString())),
                a.Gateways.Count == 0 ? "—" : string.Join(", ", a.Gateways),
                a.DnsServers.Count == 0 ? "—" : string.Join(", ", a.DnsServers),
                a.MacAddress ?? "—",
                a.SpeedBitsPerSecond is { } bps ? FormatSpeed(bps) : "—"));

        var gateways = list.Where(a => a.IsUp).SelectMany(a => a.Gateways).Distinct().ToList();
        GatewayText = gateways.Count == 0 ? "No default gateway found (no active network, or a network without a router)." : string.Join(", ", gateways);
        var dns = list.Where(a => a.IsUp).SelectMany(a => a.DnsServers).Distinct().ToList();
        DnsText = dns.Count == 0 ? "—" : string.Join(", ", dns);
    }

    public async Task RefreshAsync()
    {
        RefreshInterfaces();
        await LoadFirewallAsync();
    }

    [RelayCommand]
    private async Task LoadFirewallAsync()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;
        IsLoadingFirewall = true;
        FirewallStatus = "Reading Windows Firewall…";
        try
        {
            _lastFirewall = await _firewall.ReadAsync();
            FirewallProfiles.Clear();
            foreach (var p in _lastFirewall.Profiles) FirewallProfiles.Add(p);
            RebuildRules();
        }
        catch (OperationCanceledException) { }
        finally
        {
            IsLoadingFirewall = false;
            Interlocked.Exchange(ref _refreshing, 0);
        }
    }

    private void RebuildRules()
    {
        RelevantRules.Clear();
        if (_lastFirewall is null) return;
        if (!_lastFirewall.Available)
        {
            FirewallStatus = _lastFirewall.Error ?? "Firewall information is unavailable.";
            return;
        }
        foreach (var r in _lastFirewall.InboundAllowRules.Where(r => FirewallRuleMatcher.IsRelevant(r, _listeningPorts, _listeningPaths))
                     .OrderBy(r => r.Name).Take(300))
            RelevantRules.Add(r);
        FirewallStatus = $"{RelevantRules.Count:N0} enabled inbound allow rule(s) match a listening port or program (of {_lastFirewall.InboundAllowRules.Count:N0} inbound allow rules). Read only: ONYXNET never edits rules here.";
    }

    [RelayCommand]
    private async Task LookupPublicIpAsync()
    {
        if (!_dialogs.Confirm("Look up your public IP address?",
                $"This sends one HTTPS request to {_publicIp.ServiceHost}, which will see your public IP address. Nothing else is sent. ONYXNET does this only when you ask.",
                "Look up"))
            return;
        IsLookingUpIp = true;
        PublicIpText = "Looking up…";
        try { PublicIpText = await _publicIp.LookupAsync(); }
        finally { IsLookingUpIp = false; }
    }

    private static string FormatSpeed(long bps) => bps >= 1_000_000_000 ? $"{bps / 1_000_000_000.0:0.#} Gbps" : $"{bps / 1_000_000.0:0.#} Mbps";
}
