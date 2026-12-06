using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OnyxNet.App.Navigation;
using OnyxNet.App.Services;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.App.ViewModels;

public sealed record MapConnectionRow(string Process, string Protocol, string Ports, string State, string Since);

public sealed partial class NetworkMapViewModel : PageViewModelBase
{
    private const string AllPrograms = "All programs";
    private static readonly TimeSpan AdapterRefresh = TimeSpan.FromSeconds(15);

    private readonly IConnectionMonitor _connections;
    private readonly IDeviceMonitor _devices;
    private readonly IAdapterProvider _adapters;
    private readonly IPrivacySettings _privacy;
    private readonly INavigationService _navigation;
    private readonly IUiDispatcher _ui;
    private IReadOnlyList<AdapterInfo> _adapterCache = [];
    private DateTimeOffset _adaptersRead = DateTimeOffset.MinValue;
    private DateTimeOffset _lastBuild = DateTimeOffset.MinValue;
    private bool _active;
    private bool _syncingOptions;
    private CancellationTokenSource? _toastCts;

    public NetworkMapViewModel(IConnectionMonitor connections, IDeviceMonitor devices, IAdapterProvider adapters, IPrivacySettings privacy,
        INavigationService navigation, IUiDispatcher ui)
    {
        _connections = connections;
        _devices = devices;
        _adapters = adapters;
        _privacy = privacy;
        _navigation = navigation;
        _ui = ui;

        ProtocolOptions = ["All protocols", "TCP", "UDP"];
        _selectedProtocol = ProtocolOptions[0];
        ProcessOptions.Add(AllPrograms);
        _selectedProcess = AllPrograms;

        _connections.SnapshotUpdated += (_, _) => _ui.Post(() => Rebuild(throttle: true));
        _devices.DevicesUpdated += (_, _) => _ui.Post(() => Rebuild(throttle: true));
        _privacy.Changed += (_, _) => _ui.Post(() => Rebuild(throttle: false));
    }

    public override PageId Id => PageId.NetworkMap;
    public override string Title => "Network Map";
    public override string Subtitle => "Visualize devices and observed connections across your network.";

    public IReadOnlyList<string> ProtocolOptions { get; }
    public ObservableCollection<string> ProcessOptions { get; } = [];
    public ObservableCollection<MapConnectionRow> SelectedConnections { get; } = [];

    [ObservableProperty] private NetworkMapGraph _graph = NetworkMapGraph.Empty;
    [ObservableProperty] private string? _selectedNodeId;
    [ObservableProperty] private MapNode? _selectedNode;
    [ObservableProperty] private string _selectedProtocol;
    [ObservableProperty] private string _selectedProcess;
    [ObservableProperty] private bool _showLan = true;
    [ObservableProperty] private bool _showExternal = true;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private string _summary = "Waiting for the first reading…";
    [ObservableProperty] private string? _note;
    [ObservableProperty] private string _pauseText = "";
    [ObservableProperty] private string _nodeKindText = "";
    [ObservableProperty] private string _nodeAddress = "";
    [ObservableProperty] private string _nodePrograms = "";
    [ObservableProperty] private bool _canOpenDevice;
    [ObservableProperty] private bool _canOpenConnection;
    [ObservableProperty] private string? _toast;

    /// <summary>Set by the view while the page is on screen, so the map is not rebuilt in the background.</summary>
    public void SetActive(bool active)
    {
        _active = active;
        if (active) Rebuild(throttle: false);
    }

    partial void OnSelectedProtocolChanged(string value) => Rebuild(throttle: false, force: true);
    partial void OnSelectedProcessChanged(string value) { if (!_syncingOptions) Rebuild(throttle: false, force: true); }
    partial void OnShowLanChanged(bool value) => Rebuild(throttle: false, force: true);
    partial void OnShowExternalChanged(bool value) => Rebuild(throttle: false, force: true);
    partial void OnSelectedNodeIdChanged(string? value) => UpdateSelection();

    partial void OnIsPausedChanged(bool value)
    {
        PauseText = value ? $"Paused at {DateTime.Now:HH:mm:ss}. The map does not change until you resume." : "";
        if (!value) Rebuild(throttle: false);
    }

    [RelayCommand] private void TogglePause() => IsPaused = !IsPaused;

    private void Rebuild(bool throttle, bool force = false)
    {
        if (!_active && !force) return;
        if (IsPaused && !force) return;
        var now = DateTimeOffset.UtcNow;
        if (throttle && now - _lastBuild < TimeSpan.FromSeconds(1)) return;
        _lastBuild = now;

        if (now - _adaptersRead > AdapterRefresh)
        {
            try { _adapterCache = _adapters.GetAdapters(); } catch (Exception) { /* keep the previous reading */ }
            _adaptersRead = now;
        }

        var snapshot = _connections.Latest;
        var filter = new MapFilter(
            SelectedProtocol switch { "TCP" => MapProtocolFilter.Tcp, "UDP" => MapProtocolFilter.Udp, _ => MapProtocolFilter.All },
            SelectedProcess == AllPrograms ? null : SelectedProcess, ShowLan, ShowExternal);

        var graph = NetworkMapBuilder.Build(snapshot, _devices.Devices, _adapterCache, filter, Environment.MachineName, _privacy.Address);
        SyncProcessOptions(graph.ProcessNames);
        Graph = graph;

        var lan = graph.LanNodes;
        Summary = snapshot is null
            ? "Waiting for the first reading…"
            : $"{graph.RemoteHosts:N0} remote host{(graph.RemoteHosts == 1 ? "" : "s")} · {lan:N0} local device{(lan == 1 ? "" : "s")} · {graph.TotalConnections:N0} observed TCP connection{(graph.TotalConnections == 1 ? "" : "s")}";
        Note = SelectedProtocol == "UDP"
            ? "Windows reports no remote address for UDP sockets, so UDP peers cannot be drawn. Nothing is guessed."
            : graph.HiddenRemoteHosts > 0
                ? $"{graph.HiddenRemoteHosts:N0} more remote hosts are grouped into one node. Filter by program to see them."
                : null;
        UpdateSelection();
    }

    private void SyncProcessOptions(IReadOnlyList<string> names)
    {
        var wanted = new List<string> { AllPrograms };
        wanted.AddRange(names);
        // Keep the filtered program in the list even when it has no connection right now.
        if (SelectedProcess != AllPrograms && !wanted.Contains(SelectedProcess, StringComparer.OrdinalIgnoreCase)) wanted.Add(SelectedProcess);
        if (wanted.SequenceEqual(ProcessOptions)) return;
        _syncingOptions = true;
        try
        {
            var keep = SelectedProcess;
            ProcessOptions.Clear();
            foreach (var w in wanted) ProcessOptions.Add(w);
            SelectedProcess = keep;
        }
        finally { _syncingOptions = false; }
    }

    private void UpdateSelection()
    {
        var node = Graph.Find(SelectedNodeId);
        SelectedNode = node;
        SelectedConnections.Clear();
        if (node is null) return;

        NodeKindText = node.Kind switch
        {
            MapNodeKind.ThisPc => "THIS COMPUTER",
            MapNodeKind.Gateway => "GATEWAY (ROUTER)",
            MapNodeKind.LanDevice => "LOCAL NETWORK",
            MapNodeKind.Overflow => "GROUPED HOSTS",
            _ => "REMOTE HOST",
        };
        NodeAddress = node.Address is null ? "Not applicable" : _privacy.Address(node.Address);
        NodePrograms = node.Processes.Count == 0 ? "None observed" : string.Join(", ", node.Processes);
        foreach (var c in node.Connections.Take(200))
            SelectedConnections.Add(new MapConnectionRow(c.Process, c.Protocol, $"{c.LocalPort} → {c.RemotePort}", c.State, c.Since.ToLocalTime().ToString("HH:mm:ss")));
        CanOpenDevice = node.DeviceKey is not null;
        CanOpenConnection = node.Connections.Count > 0;
    }

    [RelayCommand] private void CloseDetail() => SelectedNodeId = null;

    [RelayCommand]
    private void OpenConnection()
    {
        if (SelectedNode?.Connections.FirstOrDefault() is { } c) _navigation.NavigateTo(PageId.Connections, c.Key);
    }

    [RelayCommand]
    private void OpenDevice()
    {
        if (SelectedNode?.DeviceKey is { } mac) _navigation.NavigateTo(PageId.Devices, mac);
    }

    [RelayCommand]
    private void CopyAddress()
    {
        if (SelectedNode?.Address is not { } a) return;
        ShowToast(SystemActions.TryCopy(a) ? "Address copied" : "Clipboard is busy. Try again.");
    }

    [RelayCommand]
    private void ResetFilters()
    {
        SelectedProtocol = ProtocolOptions[0];
        SelectedProcess = AllPrograms;
        ShowLan = true;
        ShowExternal = true;
    }

    private void ShowToast(string text)
    {
        _toastCts?.Cancel();
        _toastCts = new CancellationTokenSource();
        var token = _toastCts.Token;
        Toast = text;
        _ = Task.Delay(TimeSpan.FromSeconds(3), token).ContinueWith(t => { if (!t.IsCanceled) _ui.Post(() => Toast = null); }, TaskScheduler.Default);
    }
}
