using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OnyxNet.App.Navigation;
using OnyxNet.App.Services;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.App.ViewModels;

public sealed record IntervalOption(string Label, int Milliseconds);

public sealed record RetentionOption(string Label, int Days);

public sealed partial class SettingsViewModel : PageViewModelBase, INavigationAware
{
    private readonly ISettingsStore _settings;
    private readonly ITrustedItemStore _trusted;
    private readonly IConnectionMonitor _monitor;
    private readonly IAppStatusService _status;
    private readonly IUiDispatcher _ui;
    private readonly ITrafficRepository _traffic;
    private readonly IDialogService _dialogs;
    private bool _loading;

    public SettingsViewModel(ISettingsStore settings, ITrustedItemStore trusted, IConnectionMonitor monitor,
        IAppStatusService status, IUiDispatcher ui, ITrafficRepository traffic, IDialogService dialogs)
    {
        _settings = settings;
        _trusted = trusted;
        _monitor = monitor;
        _status = status;
        _ui = ui;
        _traffic = traffic;
        _dialogs = dialogs;
        _selectedRetention = RetentionOptions[1];
        _selectedInterval = Intervals[2];
        _status.Changed += (_, _) => _ui.Post(RefreshEngineInfo);
        RefreshEngineInfo();
    }

    public override PageId Id => PageId.Settings;
    public override string Title => "Settings";
    public override string Subtitle => "Configure monitoring, privacy and application behavior.";

    public IReadOnlyList<IntervalOption> Intervals { get; } =
    [
        new("0.5 seconds", 500), new("1 second", 1000), new("2 seconds (default)", 2000),
        new("5 seconds", 5000), new("10 seconds", 10000), new("30 seconds", 30000),
    ];

    public ObservableCollection<TrustedItem> TrustedProcesses { get; } = [];

    public string DataDirectory => AppPaths.DataDirectory;
    public string DatabasePath => AppPaths.DatabasePath;
    public string LogDirectory => AppPaths.LogDirectory;
    public string VersionText => $"ONYXNET {_status.Version}";

    public IReadOnlyList<RetentionOption> RetentionOptions { get; } =
    [
        new("7 days", 7), new("30 days (default)", 30), new("90 days", 90), new("1 year", 365),
    ];

    [ObservableProperty] private RetentionOption _selectedRetention;
    [ObservableProperty] private string? _privacyNote;
    [ObservableProperty] private IntervalOption _selectedInterval;
    [ObservableProperty] private string _engineText = "";
    [ObservableProperty] private string _privilegeText = "";
    [ObservableProperty] private bool _hasTrusted;

    public async Task LoadAsync()
    {
        _loading = true;
        try
        {
            var stored = await _settings.GetAsync(SettingKeys.RefreshIntervalMs);
            if (int.TryParse(stored, out var ms))
            {
                var match = Intervals.FirstOrDefault(i => i.Milliseconds == ms);
                if (match is not null) SelectedInterval = match;
                _monitor.Interval = TimeSpan.FromMilliseconds(ms);
            }
        }
        finally { _loading = false; }
        _loading = true;
        try
        {
            if (int.TryParse(await _settings.GetAsync(SettingKeys.TrafficRetentionDays), out var days))
                SelectedRetention = RetentionOptions.FirstOrDefault(o => o.Days == days) ?? SelectedRetention;
        }
        finally { _loading = false; }
        await ReloadTrustedAsync();
    }

    public void OnNavigatedTo(object? parameter) => _ = ReloadTrustedAsync();

    partial void OnSelectedIntervalChanged(IntervalOption value)
    {
        if (_loading || value is null) return;
        _monitor.Interval = TimeSpan.FromMilliseconds(value.Milliseconds);
        _ = _settings.SetAsync(SettingKeys.RefreshIntervalMs, value.Milliseconds.ToString());
    }

    partial void OnSelectedRetentionChanged(RetentionOption value)
    {
        if (_loading || value is null) return;
        _ = _settings.SetAsync(SettingKeys.TrafficRetentionDays, value.Days.ToString());
        PrivacyNote = $"Traffic history will be kept for {value.Label.Replace(" (default)", "")}. Older records are removed automatically.";
    }

    [RelayCommand]
    private async Task ClearTrafficHistoryAsync()
    {
        if (!_dialogs.Confirm("Clear traffic history",
                "This permanently deletes the recorded traffic totals stored on this computer.", "Clear history")) return;
        await _traffic.ClearAsync();
        PrivacyNote = "Traffic history was cleared.";
    }

    private void RefreshEngineInfo()
    {
        EngineText = _status.Engine.ToString() + (_status.Detail is { Length: > 0 } d ? $" ({d})" : "");
        PrivilegeText = _status.Privilege switch
        {
            PrivilegeLevel.Administrator => "Administrator",
            PrivilegeLevel.StandardUser => "Standard user (elevation is requested only for individual actions)",
            _ => "Unknown",
        };
    }

    private async Task ReloadTrustedAsync()
    {
        var items = await _trusted.ListAsync(TrustedKinds.Process);
        _ui.Post(() =>
        {
            TrustedProcesses.Clear();
            foreach (var i in items) TrustedProcesses.Add(i);
            HasTrusted = TrustedProcesses.Count > 0;
        });
    }

    [RelayCommand]
    private async Task RemoveTrustedAsync(TrustedItem? item)
    {
        if (item is null) return;
        await _trusted.RemoveAsync(item.Kind, item.Key);
        await ReloadTrustedAsync();
    }

    [RelayCommand] private void OpenDataFolder() => SystemActions.OpenFolder(AppPaths.DataDirectory);
    [RelayCommand] private void OpenLogFolder() => SystemActions.OpenFolder(AppPaths.LogDirectory);
}
