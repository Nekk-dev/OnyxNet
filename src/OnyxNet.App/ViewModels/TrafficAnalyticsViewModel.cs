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

public sealed partial class TrafficAnalyticsViewModel : PageViewModelBase, INavigationAware
{
    private readonly ITrafficMonitor _monitor;
    private readonly ITrafficRepository _repo;
    private readonly ISettingsStore _settings;
    private readonly IUiDispatcher _ui;
    private readonly IDialogService _dialogs;
    private readonly Dictionary<string, AdapterTrafficRowViewModel> _byId = new(StringComparer.OrdinalIgnoreCase);
    private int _historyVersion;

    public TrafficAnalyticsViewModel(ITrafficMonitor monitor, ITrafficRepository repo, ISettingsStore settings, IUiDispatcher ui, IDialogService dialogs)
    {
        _monitor = monitor;
        _repo = repo;
        _settings = settings;
        _ui = ui;
        _dialogs = dialogs;
        _monitor.SnapshotUpdated += (_, s) => _ui.Post(() => Apply(s));
        if (_monitor.Latest is { } latest) Apply(latest);
    }

    public override PageId Id => PageId.TrafficAnalytics;
    public override string Title => "Traffic Analytics";
    public override string Subtitle => "Understand how your network adapters use bandwidth over time.";

    public ObservableCollection<AdapterTrafficRowViewModel> Adapters { get; } = [];
    public ObservableCollection<HistoryRow> History { get; } = [];
    public ObservableCollection<AdapterTotalRow> AdapterTotals { get; } = [];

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
            var now = DateTimeOffset.UtcNow;
            var tz = TimeZoneInfo.Local;
            var from = TrafficAggregator.WindowStart(range, now, tz);
            var minutes = await _repo.GetMinutesAsync(from, now);
            var totals = await _repo.GetAdapterTotalsAsync(from, now);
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
