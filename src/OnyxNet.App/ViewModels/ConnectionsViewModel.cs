using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OnyxNet.App.Navigation;
using OnyxNet.App.Services;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.App.ViewModels;

public sealed record Option<T>(string Label, T? Value);

public sealed partial class ConnectionsViewModel : PageViewModelBase, INavigationAware
{
    private const string AllApplications = "All applications";

    private readonly IConnectionMonitor _monitor;
    private readonly IUiDispatcher _ui;
    private readonly ITrustedItemStore _trusted;
    private readonly IDialogService _dialogs;
    private readonly Dictionary<string, ConnectionRowViewModel> _rowsByKey = new();
    private readonly ConnectionFilter _filter = new();
    private readonly ICollectionView _view;
    private CancellationTokenSource? _toastCts;
    private string? _pendingSelectKey;

    public ConnectionsViewModel(IConnectionMonitor monitor, IUiDispatcher ui, ITrustedItemStore trusted, IDialogService dialogs)
    {
        _monitor = monitor;
        _ui = ui;
        _trusted = trusted;
        _dialogs = dialogs;

        _view = CollectionViewSource.GetDefaultView(Rows);
        _view.Filter = o => o is ConnectionRowViewModel r && _filter.Matches(r.Entry);
        // Default order: newest first, so new activity is visible without scrolling.
        _view.SortDescriptions.Add(new SortDescription(nameof(ConnectionRowViewModel.FirstObserved), ListSortDirection.Descending));

        Applications.Add(AllApplications);
        _selectedApplication = AllApplications;

        _monitor.SnapshotUpdated += (_, s) => _ui.Post(() => Apply(s));
        _monitor.StateChanged += (_, _) => _ui.Post(() => IsPaused = _monitor.IsPaused);
        InitializeSelections();
        if (_monitor.Latest is { } latest) Apply(latest);
    }

    public override PageId Id => PageId.Connections;
    public override string Title => "Connections";
    public override string Subtitle => "Monitor active network connections and processes communicating with external endpoints.";

    public ObservableCollection<ConnectionRowViewModel> Rows { get; } = [];
    public ICollectionView View => _view;
    public ObservableCollection<string> Applications { get; } = [];

    public IReadOnlyList<Option<TransportProtocol?>> ProtocolOptions { get; } =
    [
        new("All protocols", null), new("TCP", TransportProtocol.Tcp), new("UDP", TransportProtocol.Udp),
    ];

    public IReadOnlyList<Option<TcpConnectionState?>> StateOptions { get; } =
    [
        new("All states", null),
        new("Established", TcpConnectionState.Established), new("Listen", TcpConnectionState.Listen),
        new("Time Wait", TcpConnectionState.TimeWait), new("Close Wait", TcpConnectionState.CloseWait),
        new("Syn Sent", TcpConnectionState.SynSent), new("Syn Received", TcpConnectionState.SynReceived),
        new("Fin Wait 1", TcpConnectionState.FinWait1), new("Fin Wait 2", TcpConnectionState.FinWait2),
    ];

    public IReadOnlyList<Option<EndpointScope>> ScopeOptions { get; } =
    [
        new("Local and remote", EndpointScope.Any),
        new("Local network only", EndpointScope.LocalOnly),
        new("External only", EndpointScope.ExternalOnly),
    ];

    [ObservableProperty] private string _processText = "";
    [ObservableProperty] private string _ipText = "";
    [ObservableProperty] private string _portText = "";
    [ObservableProperty] private Option<TransportProtocol?> _selectedProtocol = null!;
    [ObservableProperty] private Option<TcpConnectionState?> _selectedState = null!;
    [ObservableProperty] private Option<EndpointScope> _selectedScope = null!;
    [ObservableProperty] private string _selectedApplication;
    [ObservableProperty] private ConnectionRowViewModel? _selectedRow;
    [ObservableProperty] private ConnectionDetailViewModel? _detail;
    [ObservableProperty] private bool _isLoading = true;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private string? _warningText;
    [ObservableProperty] private string _summary = "Reading connections…";
    [ObservableProperty] private bool _showNoMatches;
    [ObservableProperty] private string? _toast;

    // Initialise combo selections to the "all" entries.
    partial void OnProcessTextChanged(string value) { _filter.ProcessText = value; Refilter(); }
    partial void OnIpTextChanged(string value) { _filter.IpText = value; Refilter(); }
    partial void OnPortTextChanged(string value) { _filter.PortText = value; Refilter(); }
    partial void OnSelectedProtocolChanged(Option<TransportProtocol?> value) { _filter.Protocol = value?.Value; Refilter(); }
    partial void OnSelectedStateChanged(Option<TcpConnectionState?> value) { _filter.State = value?.Value; Refilter(); }
    partial void OnSelectedScopeChanged(Option<EndpointScope> value) { _filter.Scope = value?.Value ?? EndpointScope.Any; Refilter(); }
    partial void OnSelectedApplicationChanged(string value)
    {
        _filter.Application = value is null or AllApplications ? null : value;
        Refilter();
    }

    partial void OnSelectedRowChanged(ConnectionRowViewModel? value)
        => Detail = value is null ? null : new ConnectionDetailViewModel(value, _trusted, _dialogs, ShowToast);

    public void InitializeSelections()
    {
        SelectedProtocol = ProtocolOptions[0];
        SelectedState = StateOptions[0];
        SelectedScope = ScopeOptions[0];
    }

    public void OnNavigatedTo(object? parameter)
    {
        if (parameter is not string key) return;
        // Coming from a dashboard event: clear filters so the target is visible, then select it.
        ClearFilters();
        _pendingSelectKey = key;
        TrySelectPending();
        if (_pendingSelectKey is not null)
            ShowToast("That connection has already closed.");
        _pendingSelectKey = null;
    }

    private void TrySelectPending()
    {
        if (_pendingSelectKey is not null && _rowsByKey.TryGetValue(_pendingSelectKey, out var row))
        {
            SelectedRow = row;
            _pendingSelectKey = null;
        }
    }

    private void Apply(ConnectionSnapshot s)
    {
        IsLoading = false;
        IsPaused = _monitor.IsPaused;
        ErrorText = s.Error is not null && !s.TcpAvailable && !s.UdpAvailable ? s.Error : null;
        WarningText = s.Error is not null && ErrorText is null
            ? $"Some data could not be read ({s.Error}). Showing what Windows returned."
            : null;

        // Diff by key: update existing rows in place, add new ones, drop closed ones.
        var seen = new HashSet<string>(s.Entries.Count);
        foreach (var e in s.Entries)
        {
            var key = e.Connection.Key;
            seen.Add(key);
            if (_rowsByKey.TryGetValue(key, out var row)) row.Update(e);
            else
            {
                var created = new ConnectionRowViewModel(e);
                _rowsByKey[key] = created;
                Rows.Add(created);
            }
        }

        if (_rowsByKey.Count != seen.Count)
        {
            foreach (var key in _rowsByKey.Keys.Where(k => !seen.Contains(k)).ToList())
            {
                var row = _rowsByKey[key];
                _rowsByKey.Remove(key);
                Rows.Remove(row);
            }
        }

        // Application drop-down: keep it in sync and preserve the current choice.
        var names = s.Entries.Select(e => e.Process.Name).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        var current = SelectedApplication;
        if (!Applications.Skip(1).SequenceEqual(names))
        {
            Applications.Clear();
            Applications.Add(AllApplications);
            foreach (var n in names) Applications.Add(n);
            if (current != AllApplications && !names.Contains(current, StringComparer.OrdinalIgnoreCase))
                Applications.Add(current); // keep the user's filter visible even if that app has no connections now
            SelectedApplication = current;
        }

        TrySelectPending();
        _view.Refresh();
        UpdateSummary(s.Timestamp);
    }

    private void Refilter()
    {
        _view.Refresh();
        UpdateSummary(_monitor.Latest?.Timestamp);
    }

    private void UpdateSummary(DateTimeOffset? at)
    {
        var shown = _view.Cast<object>().Count();
        var total = Rows.Count;
        var established = Rows.Count(r => r.Entry.Connection.IsEstablished);
        var listening = Rows.Count(r => r.Entry.Connection.IsListening);
        var udp = Rows.Count(r => r.Entry.Connection.Protocol == TransportProtocol.Udp);
        Summary = $"Showing {shown:N0} of {total:N0} · {established:N0} established · {listening:N0} listening · {udp:N0} UDP endpoints"
                  + (at is null ? "" : $" · updated {at:HH:mm:ss}");
        ShowNoMatches = total > 0 && shown == 0;
    }

    [RelayCommand]
    private void ClearFilters()
    {
        ProcessText = "";
        IpText = "";
        PortText = "";
        SelectedProtocol = ProtocolOptions[0];
        SelectedState = StateOptions[0];
        SelectedScope = ScopeOptions[0];
        SelectedApplication = AllApplications;
    }

    [RelayCommand]
    private void TogglePause()
    {
        if (_monitor.IsPaused) _monitor.Resume(); else _monitor.Pause();
        IsPaused = _monitor.IsPaused;
    }

    [RelayCommand]
    private async Task RefreshNowAsync()
    {
        try { await _monitor.RefreshNowAsync(); }
        catch (OperationCanceledException) { }
    }

    [RelayCommand]
    private void CloseDetail() => SelectedRow = null;

    private async void ShowToast(string message)
    {
        _toastCts?.Cancel();
        var cts = _toastCts = new CancellationTokenSource();
        Toast = message;
        try
        {
            await Task.Delay(3500, cts.Token);
            Toast = null;
        }
        catch (OperationCanceledException) { }
    }
}
