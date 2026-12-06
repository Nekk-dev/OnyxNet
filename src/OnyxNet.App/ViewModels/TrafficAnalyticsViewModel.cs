using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OnyxNet.App.Navigation;
using OnyxNet.App.Services;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.App.ViewModels;

/// <summary>Row of the live adapter table; updated in place so the grid does not flicker.</summary>
public sealed partial class AdapterTrafficRowViewModel : ObservableObject
{
    public AdapterTrafficRowViewModel(AdapterTraffic t) { AdapterId = t.AdapterId; Update(t); }

    public string AdapterId { get; }
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _type = "";
    [ObservableProperty] private string _linkSpeed = "";
    [ObservableProperty] private string _download = "";
    [ObservableProperty] private string _upload = "";
    [ObservableProperty] private string _sessionDown = "";
    [ObservableProperty] private string _sessionUp = "";
    [ObservableProperty] private string _description = "";

    public void Update(AdapterTraffic t)
    {
        Name = t.Name;
        Description = t.Description;
        Type = t.Type;
        LinkSpeed = ByteFormat.LinkSpeed(t.LinkSpeedBitsPerSecond);
        Download = ByteFormat.Rate(t.DownloadBytesPerSecond);
        Upload = ByteFormat.Rate(t.UploadBytesPerSecond);
        SessionDown = ByteFormat.Size(t.SessionBytesDown);
        SessionUp = ByteFormat.Size(t.SessionBytesUp);
    }
}

public sealed record HistoryRow(string Period, string Download, string Upload);

public sealed record AdapterTotalRow(string Name, string Download, string Upload);

public sealed partial class ProcessTrafficRowViewModel : ObservableObject
{
    public ProcessTrafficRowViewModel(ProcessTraffic t) { ProcessId = t.ProcessId; Update(t); }

    public int ProcessId { get; }
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _path = "";
    [ObservableProperty] private string _download = "";
    [ObservableProperty] private string _upload = "";
    [ObservableProperty] private string _sessionDown = "";
    [ObservableProperty] private string _sessionUp = "";

    public void Update(ProcessTraffic t)
    {
        Name = t.Name;
        Path = t.ExecutablePath ?? "Unavailable";
        Download = ByteFormat.Rate(t.DownloadBytesPerSecond);
        Upload = ByteFormat.Rate(t.UploadBytesPerSecond);
        SessionDown = ByteFormat.Size(t.SessionBytesDown);
        SessionUp = ByteFormat.Size(t.SessionBytesUp);
    }
}

public sealed record ProcessTotalRow(string Name, string Download, string Upload);

public sealed record ProtocolRow(string Protocol, string Download, string Upload, string Share);

public sealed record EndpointRow(string Address, string Download, string Upload, string Total);

public sealed partial class TrafficAnalyticsViewModel : PageViewModelBase, INavigationAware
{
    private readonly ITrafficMonitor _monitor;
    private readonly ITrafficRepository _repo;
    private readonly ISettingsStore _settings;
    private readonly IUiDispatcher _ui;
    private readonly IDialogService _dialogs;
    private readonly IProcessTrafficMonitor _processes;
    private readonly IElevationService _elevation;
    private readonly IFlowSummary _flows;
    private readonly IPrivacySettings _privacy;
    private int _flowTick;
    private readonly Dictionary<int, ProcessTrafficRowViewModel> _processRows = new();
    private readonly Dictionary<string, AdapterTrafficRowViewModel> _byId = new(StringComparer.OrdinalIgnoreCase);
    private int _historyVersion;
    private readonly System.ComponentModel.ICollectionView _processView;

    public TrafficAnalyticsViewModel(ITrafficMonitor monitor, ITrafficRepository repo, ISettingsStore settings, IUiDispatcher ui, IDialogService dialogs,
        IProcessTrafficMonitor processes, IElevationService elevation, IFlowSummary flows, IPrivacySettings privacy)
    {
        _flows = flows;
        _privacy = privacy;
        _monitor = monitor;
        _repo = repo;
        _settings = settings;
        _ui = ui;
        _dialogs = dialogs;
        _processes = processes;
        _elevation = elevation;
        _processView = System.Windows.Data.CollectionViewSource.GetDefaultView(ProcessRows);
        _processView.Filter = o => o is ProcessTrafficRowViewModel r
            && (string.IsNullOrWhiteSpace(ProcessFilter) || r.Name.Contains(ProcessFilter.Trim(), StringComparison.OrdinalIgnoreCase)
                || r.Path.Contains(ProcessFilter.Trim(), StringComparison.OrdinalIgnoreCase));
        _processes.Updated += (_, _) => _ui.Post(ApplyProcesses);
        _privacy.Changed += (_, _) => _ui.Post(ApplyFlows);
        ApplyProcesses();
        _monitor.SnapshotUpdated += (_, s) => _ui.Post(() => Apply(s));
        if (_monitor.Latest is { } latest) Apply(latest);
    }

    public override PageId Id => PageId.TrafficAnalytics;
    public override string Title => "Traffic Analytics";
    public override string Subtitle => "Understand how your network adapters use bandwidth over time.";

    public ObservableCollection<AdapterTrafficRowViewModel> Adapters { get; } = [];
    public ObservableCollection<HistoryRow> History { get; } = [];
    public ObservableCollection<AdapterTotalRow> AdapterTotals { get; } = [];
    public ObservableCollection<ProcessTrafficRowViewModel> ProcessRows { get; } = [];
    public ObservableCollection<ProcessTotalRow> ProcessTotals { get; } = [];
    public ObservableCollection<ProtocolRow> ProtocolRows { get; } = [];
    public ObservableCollection<EndpointRow> EndpointRows { get; } = [];

    [ObservableProperty] private string _processFilter = "";
    [ObservableProperty] private string _flowNote = "";
    partial void OnProcessFilterChanged(string value) => _processView.Refresh();

    private void ApplyFlows()
    {
        if (!ProcessRunning)
        {
            ProtocolRows.Clear();
            EndpointRows.Clear();
            FlowNote = "";
            return;
        }
        var snap = _flows.Snapshot(25);
        var total = Math.Max(1, snap.Protocols.Sum(p => p.BytesDown + p.BytesUp));
        ProtocolRows.Clear();
        foreach (var p in snap.Protocols)
            ProtocolRows.Add(new ProtocolRow(p.Protocol.ToString().ToUpperInvariant(), ByteFormat.Size(p.BytesDown), ByteFormat.Size(p.BytesUp),
                ((p.BytesDown + p.BytesUp) * 100.0 / total).ToString("0.#", System.Globalization.CultureInfo.CurrentCulture) + "%"));
        EndpointRows.Clear();
        foreach (var e in snap.TopEndpoints)
            EndpointRows.Add(new EndpointRow(_privacy.Address(e.Address), ByteFormat.Size(e.BytesDown), ByteFormat.Size(e.BytesUp), ByteFormat.Size(e.BytesDown + e.BytesUp)));
        FlowNote = $"Since ONYXNET started at {snap.Since.ToLocalTime():HH:mm}, {snap.EndpointCount:N0} remote address(es) seen. Kept in memory only and never saved.";
    }

    // Per application (needs administrator)
    [ObservableProperty] private bool _processRequiresAdmin;
    [ObservableProperty] private bool _processRunning;
    [ObservableProperty] private bool _processFailed;
    [ObservableProperty] private string _processStatusText = "";
    [ObservableProperty] private string? _processToast;

    // Live
    [ObservableProperty] private bool _hasLiveData;
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private string _downloadRate = "…";
    [ObservableProperty] private string _downloadMbps = "Measuring…";
    [ObservableProperty] private string _uploadRate = "…";
    [ObservableProperty] private string _uploadMbps = "Measuring…";
    [ObservableProperty] private string _sessionDown = "…";
    [ObservableProperty] private string _sessionUp = "…";
    [ObservableProperty] private string _sessionSince = "";
    [ObservableProperty] private IReadOnlyList<double>? _downloadSeries;
    [ObservableProperty] private IReadOnlyList<double>? _uploadSeries;

    // History
    [ObservableProperty] private int _selectedRange = 1;
    [ObservableProperty] private bool _historyLoading;
    [ObservableProperty] private string _historyDown = "—";
    [ObservableProperty] private string _historyUp = "—";
    [ObservableProperty] private string _historyNote = "";
    [ObservableProperty] private IReadOnlyList<double>? _historyDownSeries;
    [ObservableProperty] private IReadOnlyList<double>? _historyUpSeries;
    [ObservableProperty] private string _historyColumnTitle = "Hour";
    [ObservableProperty] private string _retentionText = "";

    private static TrafficRange RangeOf(int i) => (TrafficRange)Math.Clamp(i, 0, 3);

    private void Apply(TrafficSnapshot s)
    {
        if (!s.Available)
        {
            HasLiveData = false;
            ErrorText = s.Error ?? "Interface statistics are not available.";
            DownloadRate = UploadRate = "Unavailable";
            DownloadMbps = UploadMbps = "";
            return;
        }

        HasLiveData = true;
        ErrorText = null;
        DownloadRate = ByteFormat.Rate(s.DownloadBytesPerSecond);
        UploadRate = ByteFormat.Rate(s.UploadBytesPerSecond);
        DownloadMbps = ByteFormat.Megabits(s.DownloadBytesPerSecond);
        UploadMbps = ByteFormat.Megabits(s.UploadBytesPerSecond);
        SessionDown = ByteFormat.Size(s.SessionBytesDown);
        SessionUp = ByteFormat.Size(s.SessionBytesUp);
        SessionSince = $"since ONYXNET started at {s.SessionStarted.ToLocalTime():HH:mm}";

        var recent = _monitor.RecentRates;
        DownloadSeries = recent.Select(r => r.Down).ToArray();
        UploadSeries = recent.Select(r => r.Up).ToArray();

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in s.Adapters)
        {
            seen.Add(a.AdapterId);
            if (_byId.TryGetValue(a.AdapterId, out var row)) row.Update(a);
            else
            {
                row = new AdapterTrafficRowViewModel(a);
                _byId[a.AdapterId] = row;
                Adapters.Add(row);
            }
        }
        foreach (var gone in _byId.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            Adapters.Remove(_byId[gone]);
            _byId.Remove(gone);
        }
    }

    private void ApplyProcesses()
    {
        var state = _processes.State;
        ProcessRequiresAdmin = state == ProcessTrafficState.RequiresAdministrator;
        ProcessRunning = state == ProcessTrafficState.Running;
        ProcessFailed = state == ProcessTrafficState.Failed;
        ProcessStatusText = state switch
        {
            ProcessTrafficState.Running => "Running. Counting bytes sent and received per program from Windows network events.",
            ProcessTrafficState.Starting => "Starting the Windows network trace…",
            ProcessTrafficState.Failed => "The Windows network trace could not be started: " + _processes.Detail,
            ProcessTrafficState.RequiresAdministrator => _processes.Detail ?? "Needs administrator rights.",
            _ => "Not running.",
        };

        if (++_flowTick % 3 == 0 || ProtocolRows.Count == 0) ApplyFlows();

        var seen = new HashSet<int>();
        foreach (var p in _processes.Current)
        {
            seen.Add(p.ProcessId);
            if (_processRows.TryGetValue(p.ProcessId, out var row)) row.Update(p);
            else
            {
                row = new ProcessTrafficRowViewModel(p);
                _processRows[p.ProcessId] = row;
                ProcessRows.Add(row);
            }
        }
        foreach (var gone in _processRows.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            ProcessRows.Remove(_processRows[gone]);
            _processRows.Remove(gone);
        }
    }

    [RelayCommand]
    private void EnableProcessTraffic()
    {
        if (!_dialogs.Confirm("Restart ONYXNET as administrator?",
                "Windows reports how many bytes each program sends and receives only to administrators. ONYXNET will close and start again with administrator rights (Windows asks you to confirm). " +
                "It then counts bytes per program from Windows network events: no addresses, no content, and nothing leaves this computer. ONYXNET still never changes the firewall or stops programs by itself. " +
                "To go back to a standard user, simply start ONYXNET normally again.",
                "Restart as administrator")) return;
        var error = _elevation.RestartAsAdministrator();
        if (error is not null) ProcessToast = error;
    }

    partial void OnSelectedRangeChanged(int value) => _ = RefreshHistoryAsync();

    public void OnNavigatedTo(object? parameter) => _ = RefreshHistoryAsync();

    [RelayCommand]
    private Task RefreshAsync() => RefreshHistoryAsync();

    private async Task RefreshHistoryAsync()
    {
        var version = ++_historyVersion;
        var range = RangeOf(SelectedRange);
        HistoryLoading = true;
        try
        {
            await _monitor.FlushAsync();
            await _processes.FlushAsync();
            var now = DateTimeOffset.UtcNow;
            var tz = TimeZoneInfo.Local;
            var from = TrafficAggregator.WindowStart(range, now, tz);
            var minutes = await _repo.GetMinutesAsync(from, now);
            var totals = await _repo.GetAdapterTotalsAsync(from, now);
            var processTotals = await _repo.GetProcessTotalsAsync(from, now, 25);
            var periods = TrafficAggregator.Aggregate(minutes, range, now, tz);
            if (version != _historyVersion) return; // a newer request superseded this one

            var days = SettingKeys.DefaultTrafficRetentionDays;
            if (int.TryParse(await _settings.GetAsync(SettingKeys.TrafficRetentionDays), out var d)) days = d;

            HistoryColumnTitle = range switch { TrafficRange.LastHour => "Minute", TrafficRange.Last24Hours => "Hour", _ => "Day" };
            HistoryDownSeries = periods.Select(p => (double)(p.BytesDown ?? 0)).ToArray();
            HistoryUpSeries = periods.Select(p => (double)(p.BytesUp ?? 0)).ToArray();
            HistoryDown = ByteFormat.Size(minutes.Sum(m => m.BytesDown));
            HistoryUp = ByteFormat.Size(minutes.Sum(m => m.BytesUp));

            History.Clear();
            foreach (var p in periods.Reverse())
                History.Add(new HistoryRow(p.Label,
                    p.BytesDown is { } bd ? ByteFormat.Size(bd) : "—",
                    p.BytesUp is { } bu ? ByteFormat.Size(bu) : "—"));

            ProcessTotals.Clear();
            foreach (var t in processTotals) ProcessTotals.Add(new ProcessTotalRow(t.Name, ByteFormat.Size(t.BytesDown), ByteFormat.Size(t.BytesUp)));

            AdapterTotals.Clear();
            foreach (var t in totals) AdapterTotals.Add(new AdapterTotalRow(t.Name, ByteFormat.Size(t.BytesDown), ByteFormat.Size(t.BytesUp)));

            var first = minutes.Count > 0 ? minutes[0].Start.ToLocalTime() : (DateTimeOffset?)null;
            HistoryNote = minutes.Count == 0
                ? "No traffic has been recorded for this period yet. ONYXNET only records while it is running."
                : $"Recorded while ONYXNET was running, earliest record in this period: {first:g}. A '—' means nothing was recorded for that period.";
            RetentionText = $"History is kept for {days} days and stays on this computer. You can change this in Settings.";
        }
        catch (Exception ex)
        {
            if (version == _historyVersion) HistoryNote = "Traffic history could not be read: " + ex.Message;
        }
        finally
        {
            if (version == _historyVersion) HistoryLoading = false;
        }
    }

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        if (!_dialogs.Confirm("Clear traffic history",
                "This permanently deletes the recorded traffic totals stored on this computer. Live measurements are not affected.",
                "Clear history")) return;
        await _repo.ClearAsync();
        await RefreshHistoryAsync();
    }
}
