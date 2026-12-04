using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OnyxNet.App.Navigation;
using OnyxNet.App.Services;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.App.ViewModels;

public sealed record ActivityItem(DateTimeOffset Timestamp, string Description, string? ConnectionKey)
{
    public string Time => Timestamp.ToString("HH:mm:ss");
}

public sealed record UsageBar(string Label, int Count, double Fraction);

public sealed partial class DashboardViewModel : PageViewModelBase
{
    private const int HistoryPoints = 150;
    private const int MaxActivity = 100;

    private readonly IConnectionMonitor _monitor;
    private readonly IUiDispatcher _ui;
    private readonly INavigationService _navigation;
    private readonly Queue<double> _history = new();

    public DashboardViewModel(IConnectionMonitor monitor, IUiDispatcher ui, INavigationService navigation)
    {
        _monitor = monitor;
        _ui = ui;
        _navigation = navigation;
        _monitor.SnapshotUpdated += (_, s) => _ui.Post(() => Apply(s));
        _monitor.ActivityRaised += (_, e) => _ui.Post(() => AddActivity(e));
        if (_monitor.Latest is { } latest) Apply(latest);
    }

    public override PageId Id => PageId.Dashboard;
    public override string Title => "Dashboard";
    public override string Subtitle => "Live overview of your network activity and security status.";

    public ObservableCollection<ActivityItem> Activity { get; } = [];
    public ObservableCollection<UsageBar> TopApplications { get; } = [];

    [ObservableProperty] private bool _hasData;
    [ObservableProperty] private string _activeConnections = "…";
    [ObservableProperty] private string _activeConnectionsNote = "Waiting for first reading";
    [ObservableProperty] private string _listeningPorts = "…";
    [ObservableProperty] private string _listeningPortsNote = "Waiting for first reading";
    [ObservableProperty] private IReadOnlyList<double>? _connectionHistory;
    [ObservableProperty] private double _tcpFraction;
    [ObservableProperty] private string _tcpUdpText = "No data yet";
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private string _lastUpdated = "";

    private void Apply(ConnectionSnapshot s)
    {
        HasData = true;
        ErrorText = s.Error is not null && !s.TcpAvailable && !s.UdpAvailable ? s.Error : null;

        var established = s.Entries.Count(e => e.Connection.IsEstablished);
        var tcpListen = s.Entries.Count(e => e.Connection.IsListening);
        var udp = s.Entries.Count(e => e.Connection.Protocol == TransportProtocol.Udp);
        var tcp = s.Entries.Count(e => e.Connection.Protocol == TransportProtocol.Tcp);

        ActiveConnections = s.TcpAvailable ? established.ToString("N0") : "Unavailable";
        ActiveConnectionsNote = s.TcpAvailable ? "Established TCP connections" : "TCP table could not be read";
        ListeningPorts = (s.TcpAvailable || s.UdpAvailable) ? (tcpListen + udp).ToString("N0") : "Unavailable";
        ListeningPortsNote = $"{tcpListen:N0} TCP listening · {udp:N0} UDP bound";

        if (s.TcpAvailable)
        {
            _history.Enqueue(established);
            while (_history.Count > HistoryPoints) _history.Dequeue();
            ConnectionHistory = _history.ToList();
        }

        var total = tcp + udp;
        TcpFraction = total == 0 ? 0 : (double)tcp / total;
        TcpUdpText = total == 0 ? "No data yet" : $"TCP {tcp:N0} · UDP {udp:N0}";

        var groups = s.Entries
            .Where(e => e.Connection.IsEstablished)
            .GroupBy(e => e.Process.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Count: g.Count()))
            .OrderByDescending(g => g.Count)
            .Take(8)
            .ToList();
        var max = groups.Count == 0 ? 1 : groups.Max(g => g.Count);
        TopApplications.Clear();
        foreach (var g in groups) TopApplications.Add(new UsageBar(g.Name, g.Count, (double)g.Count / max));

        LastUpdated = $"Updated {s.Timestamp:HH:mm:ss}";
    }

    private void AddActivity(ActivityEvent e)
    {
        Activity.Insert(0, new ActivityItem(e.Timestamp, e.Description, e.ConnectionKey));
        while (Activity.Count > MaxActivity) Activity.RemoveAt(Activity.Count - 1);
    }

    [RelayCommand]
    private void OpenActivity(ActivityItem? item)
    {
        if (item is null) return;
        // Every activity currently comes from the connection engine, so its detail page is Connections.
        _navigation.NavigateTo(PageId.Connections, item.ConnectionKey);
    }
}
