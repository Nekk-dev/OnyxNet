using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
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

public sealed record ScaleOption(string Label, int Percent);

public sealed record RiskOption(string Label, string Explanation, RiskLevel Level);

public sealed partial class SettingsViewModel : PageViewModelBase, INavigationAware
{
    private readonly ISettingsStore _settings;
    private readonly ITrustedItemStore _trusted;
    private readonly IConnectionMonitor _monitor;
    private readonly IAppStatusService _status;
    private readonly IUiDispatcher _ui;
    private readonly ITrafficRepository _traffic;
    private readonly IDialogService _dialogs;
    private readonly IStartupRegistration _startup;
    private readonly IAppearanceService _appearance;
    private readonly IPrivacySettings _privacy;
    private readonly ISecurityMonitor _security;
    private readonly IDeviceMonitor _devices;
    private readonly IGameSessionRepository _sessions;
    private readonly IDatabaseMaintenance _maintenance;
    private readonly IProcessTrafficMonitor _perApp;
    private readonly IElevationService _elevation;
    private bool _loading;

    public SettingsViewModel(ISettingsStore settings, ITrustedItemStore trusted, IConnectionMonitor monitor,
        IAppStatusService status, IUiDispatcher ui, ITrafficRepository traffic, IDialogService dialogs,
        IStartupRegistration startup, IAppearanceService appearance, IPrivacySettings privacy, ISecurityMonitor security,
        IDeviceMonitor devices, IGameSessionRepository sessions, IDatabaseMaintenance maintenance,
        IProcessTrafficMonitor perApp, IElevationService elevation)
    {
        _settings = settings;
        _trusted = trusted;
        _monitor = monitor;
        _status = status;
        _ui = ui;
        _traffic = traffic;
        _dialogs = dialogs;
        _startup = startup;
        _appearance = appearance;
        _privacy = privacy;
        _security = security;
        _devices = devices;
        _sessions = sessions;
        _maintenance = maintenance;
        _perApp = perApp;
        _elevation = elevation;

        _selectedRetention = RetentionOptions[1];
        _selectedInterval = Intervals[2];
        _selectedP2PRetention = P2PRetentionOptions[2];
        _selectedAlertRetention = RetentionOptions[1];
        _selectedScale = ScaleOptions[1];
        _selectedRisk = RiskOptions[0];
        _status.Changed += (_, _) => _ui.Post(RefreshEngineInfo);
        _perApp.Updated += (_, _) => _ui.Post(RefreshEngineInfo);
        RefreshEngineInfo();
    }

    public override PageId Id => PageId.Settings;
    public override string Title => "Settings";
    public override string Subtitle => "Configure monitoring, privacy and application behavior.";

    public IReadOnlyList<string> Categories { get; } = ["General", "Appearance", "Monitoring", "Security", "Privacy", "Notifications", "Advanced"];

    public IReadOnlyList<IntervalOption> Intervals { get; } =
    [
        new("0.5 seconds", 500), new("1 second", 1000), new("2 seconds (default)", 2000),
        new("5 seconds", 5000), new("10 seconds", 10000), new("30 seconds", 30000),
    ];

    public IReadOnlyList<RetentionOption> RetentionOptions { get; } =
    [
        new("7 days", 7), new("30 days (default)", 30), new("90 days", 90), new("1 year", 365),
    ];

    public IReadOnlyList<RetentionOption> P2PRetentionOptions { get; } =
    [
        new("7 days", 7), new("30 days", 30), new("90 days (default)", 90), new("1 year", 365),
    ];

    public IReadOnlyList<ScaleOption> ScaleOptions { get; } =
    [
        new("90%", 90), new("100% (default)", 100), new("110%", 110), new("125%", 125), new("150%", 150),
    ];

    public IReadOnlyList<RiskOption> RiskOptions { get; } =
    [
        new("Show every alert (default)", "Low, medium and high alerts are raised.", RiskLevel.Low),
        new("Medium and high only", "Low-risk observations are not raised. Alerts already stored are kept.", RiskLevel.Medium),
        new("High only", "Only alerts that most deserve attention are raised.", RiskLevel.High),
    ];

    public ObservableCollection<TrustedItem> TrustedProcesses { get; } = [];
    public ObservableCollection<TrustedItem> TrustedDevices { get; } = [];

    public string DataDirectory => AppPaths.DataDirectory;
    public string DatabasePath => AppPaths.DatabasePath;
    public string LogDirectory => AppPaths.LogDirectory;
    public string VersionText => $"ONYXNET {_status.Version}";

    [ObservableProperty] private int _selectedCategory;
    [ObservableProperty] private RetentionOption _selectedRetention;
    [ObservableProperty] private RetentionOption _selectedP2PRetention;
    [ObservableProperty] private RetentionOption _selectedAlertRetention;
    [ObservableProperty] private ScaleOption _selectedScale;
    [ObservableProperty] private RiskOption _selectedRisk;
    [ObservableProperty] private string? _privacyNote;
    [ObservableProperty] private string? _generalNote;
    [ObservableProperty] private string? _advancedNote;
    [ObservableProperty] private IntervalOption _selectedInterval;
    [ObservableProperty] private string _engineText = "";
    [ObservableProperty] private string _privilegeText = "";
    [ObservableProperty] private string _perAppText = "";
    [ObservableProperty] private bool _canElevate;
    [ObservableProperty] private bool _hasTrusted;
    [ObservableProperty] private bool _hasTrustedDevices;
    [ObservableProperty] private bool _startWithWindows;
    [ObservableProperty] private bool _maskAddresses;
    [ObservableProperty] private bool _debugLogging;
    [ObservableProperty] private string _databaseSize = "";

    public async Task LoadAsync()
    {
        _loading = true;
        try
        {
            if (int.TryParse(await _settings.GetAsync(SettingKeys.RefreshIntervalMs), out var ms))
            {
                var match = Intervals.FirstOrDefault(i => i.Milliseconds == ms);
                if (match is not null) SelectedInterval = match;
                _monitor.Interval = TimeSpan.FromMilliseconds(ms);
            }
            if (int.TryParse(await _settings.GetAsync(SettingKeys.TrafficRetentionDays), out var days))
                SelectedRetention = RetentionOptions.FirstOrDefault(o => o.Days == days) ?? SelectedRetention;
            if (int.TryParse(await _settings.GetAsync(SettingKeys.P2PRetentionDays), out var p2p))
                SelectedP2PRetention = P2PRetentionOptions.FirstOrDefault(o => o.Days == p2p) ?? SelectedP2PRetention;
            if (int.TryParse(await _settings.GetAsync(SettingKeys.AlertRetentionDays), out var alerts))
                SelectedAlertRetention = RetentionOptions.FirstOrDefault(o => o.Days == alerts) ?? SelectedAlertRetention;
            if (int.TryParse(await _settings.GetAsync(SettingKeys.UiScalePercent), out var scale))
            {
                SelectedScale = ScaleOptions.FirstOrDefault(o => o.Percent == scale) ?? SelectedScale;
                _appearance.SetScale(SelectedScale.Percent);
            }
            if (Enum.TryParse<RiskLevel>(await _settings.GetAsync(SettingKeys.MinimumRisk), out var risk))
                SelectedRisk = RiskOptions.FirstOrDefault(o => o.Level == risk) ?? SelectedRisk;
            if (bool.TryParse(await _settings.GetAsync(SettingKeys.DebugLogging), out var debug))
            {
                DebugLogging = debug;
                LogControl.SetDebug(debug);
            }
            MaskAddresses = _privacy.MaskAddresses || bool.TryParse(await _settings.GetAsync(SettingKeys.MaskAddresses), out var mask) && mask;
            StartWithWindows = _startup.IsEnabled();
        }
        finally { _loading = false; }
        await ReloadTrustedAsync();
        RefreshDatabaseSize();
    }

    public void OnNavigatedTo(object? parameter)
    {
        _loading = true;
        try { StartWithWindows = _startup.IsEnabled(); }
        finally { _loading = false; }
        RefreshDatabaseSize();
        _ = ReloadTrustedAsync();
    }

    partial void OnSelectedIntervalChanged(IntervalOption value)
    {
        if (_loading || value is null) return;
        _monitor.Interval = TimeSpan.FromMilliseconds(value.Milliseconds);
        _ = _settings.SetAsync(SettingKeys.RefreshIntervalMs, value.Milliseconds.ToString(CultureInfo.InvariantCulture));
    }

    partial void OnSelectedRetentionChanged(RetentionOption value)
    {
        if (_loading || value is null) return;
        _ = _settings.SetAsync(SettingKeys.TrafficRetentionDays, value.Days.ToString(CultureInfo.InvariantCulture));
        PrivacyNote = $"Traffic history will be kept for {Plain(value)}. Older records are removed automatically.";
    }

    partial void OnSelectedP2PRetentionChanged(RetentionOption value)
    {
        if (_loading || value is null) return;
        _ = _settings.SetAsync(SettingKeys.P2PRetentionDays, value.Days.ToString(CultureInfo.InvariantCulture));
        PrivacyNote = $"Game sessions will be kept for {Plain(value)}. The cleanup runs the next time ONYXNET starts.";
    }

    partial void OnSelectedAlertRetentionChanged(RetentionOption value)
    {
        if (_loading || value is null) return;
        _ = _settings.SetAsync(SettingKeys.AlertRetentionDays, value.Days.ToString(CultureInfo.InvariantCulture));
        PrivacyNote = $"Security alerts will be kept for {Plain(value)}. The cleanup runs the next time ONYXNET starts.";
    }

    partial void OnSelectedScaleChanged(ScaleOption value)
    {
        if (_loading || value is null) return;
        _appearance.SetScale(value.Percent);
        _ = _settings.SetAsync(SettingKeys.UiScalePercent, value.Percent.ToString(CultureInfo.InvariantCulture));
    }

    partial void OnSelectedRiskChanged(RiskOption value)
    {
        if (_loading || value is null) return;
        _ = _security.SetMinimumRiskAsync(value.Level);
    }

    partial void OnMaskAddressesChanged(bool value)
    {
        if (_loading) return;
        _ = _privacy.SetMaskAddressesAsync(value);
    }

    partial void OnDebugLoggingChanged(bool value)
    {
        if (_loading) return;
        LogControl.SetDebug(value);
        _ = _settings.SetAsync(SettingKeys.DebugLogging, value.ToString());
        AdvancedNote = value ? "Debug logging is on. The log files grow faster; turn it off when you are done." : "Debug logging is off.";
    }

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (_loading) return;
        if (_startup.SetEnabled(value) is { } error)
        {
            GeneralNote = "Windows did not accept the change: " + error;
            _loading = true;
            try { StartWithWindows = _startup.IsEnabled(); }
            finally { _loading = false; }
            return;
        }
        GeneralNote = value ? "ONYXNET will start when you sign in to Windows, with your normal (non-administrator) rights." : "ONYXNET will no longer start with Windows.";
    }

    private static string Plain(RetentionOption o) => o.Label.Replace(" (default)", "");

    [RelayCommand]
    private async Task ClearTrafficHistoryAsync()
    {
        if (!_dialogs.Confirm("Clear traffic history",
                "This permanently deletes the recorded traffic totals stored on this computer.", "Clear history")) return;
        await _traffic.ClearAsync();
        PrivacyNote = "Traffic history was cleared.";
    }

    [RelayCommand]
    private async Task ExportTrafficAsync()
    {
        var path = _dialogs.PickSavePath($"onyxnet-traffic-{DateTime.Now:yyyyMMdd}.csv", "CSV file (*.csv)|*.csv");
        if (path is null) return;
        try
        {
            var to = DateTimeOffset.UtcNow;
            var from = to.AddDays(-SelectedRetention.Days);
            var points = await _traffic.GetMinutesAsync(from, to);
            var sb = new StringBuilder("MinuteStartUtc,BytesDown,BytesUp\r\n");
            foreach (var p in points)
                sb.Append(p.Start.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)).Append(',').Append(p.BytesDown).Append(',').Append(p.BytesUp).Append("\r\n");
            await File.WriteAllTextAsync(path, sb.ToString(), new UTF8Encoding(true));
            PrivacyNote = $"Exported {points.Count:N0} minute record(s) to {path}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { PrivacyNote = "Could not write the file: " + ex.Message; }
    }

    [RelayCommand]
    private async Task DeleteAllDataAsync()
    {
        if (!_dialogs.Confirm("Delete all stored history?",
                "This permanently deletes traffic history, security alerts, device history and game sessions from this computer. " +
                "Your settings and the trusted lists are kept. Monitoring continues and starts collecting again.",
                "Delete everything")) return;
        await _traffic.ClearAsync();
        await _security.ClearHistoryAsync();
        await _devices.ClearHistoryAsync();
        await _sessions.ClearAsync();
        RefreshDatabaseSize();
        PrivacyNote = "All stored history was deleted.";
    }

    [RelayCommand]
    private async Task CompactDatabaseAsync()
    {
        try
        {
            var (before, after) = await _maintenance.CompactAsync();
            AdvancedNote = $"Database compacted: {ByteFormat.Size(before)} → {ByteFormat.Size(after)}.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { AdvancedNote = "The database could not be compacted: " + ex.Message; }
        RefreshDatabaseSize();
    }

    [RelayCommand]
    private void RestartAsAdministrator()
    {
        if (!_dialogs.Confirm("Restart as administrator?",
                "Per-application traffic and UDP peers in the P2P Tracker need the Windows network trace, which only administrators can start. " +
                "ONYXNET will close and start again after you confirm the Windows prompt.", "Restart as administrator")) return;
        if (_elevation.RestartAsAdministrator() is { } error) _dialogs.Show("Could not restart", error);
    }

    private void RefreshDatabaseSize() => DatabaseSize = ByteFormat.Size(_maintenance.SizeBytes);

    private void RefreshEngineInfo()
    {
        EngineText = _status.Engine.ToString() + (_status.Detail is { Length: > 0 } d ? $" ({d})" : "");
        PrivilegeText = _status.Privilege switch
        {
            PrivilegeLevel.Administrator => "Administrator",
            PrivilegeLevel.StandardUser => "Standard user (elevation is requested only for individual actions)",
            _ => "Unknown",
        };
        CanElevate = _status.Privilege != PrivilegeLevel.Administrator;
        PerAppText = _perApp.State switch
        {
            ProcessTrafficState.Running => "Running",
            ProcessTrafficState.Starting => "Starting",
            ProcessTrafficState.RequiresAdministrator => "Permission required (administrator)",
            ProcessTrafficState.Failed => "Failed" + (string.IsNullOrEmpty(_perApp.Detail) ? "" : ": " + _perApp.Detail),
            _ => "Stopped",
        };
    }

    private async Task ReloadTrustedAsync()
    {
        var items = await _trusted.ListAsync(TrustedKinds.Process);
        var devices = await _trusted.ListAsync(TrustedKinds.Device);
        _ui.Post(() =>
        {
            TrustedProcesses.Clear();
            foreach (var i in items) TrustedProcesses.Add(i);
            HasTrusted = TrustedProcesses.Count > 0;
            TrustedDevices.Clear();
            foreach (var i in devices) TrustedDevices.Add(i);
            HasTrustedDevices = TrustedDevices.Count > 0;
        });
    }

    [RelayCommand]
    private async Task RemoveTrustedAsync(TrustedItem? item)
    {
        if (item is null) return;
        if (item.Kind == TrustedKinds.Device) await _devices.SetTrustedAsync(item.Key, false);
        else await _trusted.RemoveAsync(item.Kind, item.Key);
        await ReloadTrustedAsync();
    }

    [RelayCommand] private void OpenDataFolder() => SystemActions.OpenFolder(AppPaths.DataDirectory);
    [RelayCommand] private void OpenLogFolder() => SystemActions.OpenFolder(AppPaths.LogDirectory);
}
