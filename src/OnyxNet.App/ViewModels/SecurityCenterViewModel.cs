using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OnyxNet.App.Navigation;
using OnyxNet.App.Services;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.App.ViewModels;

public sealed partial class AlertRowViewModel : ObservableObject
{
    public AlertRowViewModel(SecurityAlert alert) { Key = alert.Finding.Key; Alert = alert; }

    public string Key { get; }
    public SecurityAlert Alert { get; private set; }

    public string Risk => Alert.Finding.Risk.ToString().ToUpperInvariant();
    public int RiskValue => (int)Alert.Finding.Risk;
    public string Title => Alert.Finding.Title;
    public string Category => Alert.Finding.Category;
    public string Target => Alert.Finding.ProcessName ?? Alert.Finding.DeviceKey ?? "System";
    public string FirstSeenText => Alert.FirstSeen.ToLocalTime().ToString("g");
    public string LastSeenText => Alert.LastSeen.ToLocalTime().ToString("g");
    public bool NeedsAttention => Alert.Status == AlertStatus.New && Alert.IsActive;
    public string StatusText => Alert.Status switch
    {
        AlertStatus.Dismissed => "Dismissed",
        AlertStatus.Acknowledged => Alert.IsActive ? "Acknowledged" : "Acknowledged, ended",
        _ => Alert.IsActive ? "New" : "Ended",
    };
    public string Why => Alert.Finding.Why;
    public string Evidence => Alert.Finding.Evidence;
    public string Recommendation => Alert.Finding.Recommendation;
    public bool CanTrust => Alert.Finding.TrustKey is not null && Alert.Finding.Category != "Devices";
    public bool CanOpenConnection => Alert.Finding.ConnectionKey is not null;
    public bool CanOpenDevice => Alert.Finding.DeviceKey is not null;
    public bool IsDismissed => Alert.Status == AlertStatus.Dismissed;
    public bool CanAcknowledge => Alert.Status == AlertStatus.New;

    public void Update(SecurityAlert alert)
    {
        Alert = alert;
        OnPropertyChanged(string.Empty);
    }
}

public sealed record RuleRow(string Id, string Risk, string Title, string Description);

public sealed record FirewallRow(string Profile, string State, bool Enabled);

public sealed partial class SecurityCenterViewModel : PageViewModelBase, INavigationAware
{
    private readonly ISecurityMonitor _monitor;
    private readonly IUiDispatcher _ui;
    private readonly IDialogService _dialogs;
    private readonly INavigationService _navigation;
    private readonly Dictionary<string, AlertRowViewModel> _byKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly ICollectionView _view;
    private CancellationTokenSource? _toastCts;

    public SecurityCenterViewModel(ISecurityMonitor monitor, IUiDispatcher ui, IDialogService dialogs, INavigationService navigation)
    {
        _monitor = monitor;
        _ui = ui;
        _dialogs = dialogs;
        _navigation = navigation;

        _view = CollectionViewSource.GetDefaultView(Rows);
        _view.Filter = Matches;
        _view.SortDescriptions.Add(new SortDescription(nameof(AlertRowViewModel.NeedsAttention), ListSortDirection.Descending));
        _view.SortDescriptions.Add(new SortDescription(nameof(AlertRowViewModel.RiskValue), ListSortDirection.Descending));

        StatusFilters = ["Needs attention", "All alerts", "Dismissed"];
        RiskFilters = ["All risks", "High", "Medium", "Low"];
        _selectedStatusFilter = StatusFilters[0];
        _selectedRiskFilter = RiskFilters[0];

        Rules = _monitor.Rules.Select(r => new RuleRow(r.Id, r.MaxRisk.ToString(), r.Title, r.Description)).ToList();

        _monitor.AlertsChanged += (_, _) => _ui.Post(Apply);
        Apply();
    }

    public override PageId Id => PageId.SecurityCenter;
    public override string Title => "Security Center";
    public override string Subtitle => "Understand potential security risks and unusual network behavior.";

    public ObservableCollection<AlertRowViewModel> Rows { get; } = [];
    public ObservableCollection<FirewallRow> FirewallProfiles { get; } = [];
    public ICollectionView View => _view;
    public IReadOnlyList<string> StatusFilters { get; }
    public IReadOnlyList<string> RiskFilters { get; }
    public IReadOnlyList<RuleRow> Rules { get; }

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _selectedStatusFilter;
    [ObservableProperty] private string _selectedRiskFilter;
    [ObservableProperty] private AlertRowViewModel? _selectedRow;
    [ObservableProperty] private int _highCount;
    [ObservableProperty] private int _mediumCount;
    [ObservableProperty] private int _lowCount;
    [ObservableProperty] private string _headline = "Checking…";
    [ObservableProperty] private string _firewallSummary = "Firewall state has not been read yet.";
    [ObservableProperty] private string _lastChecked = "";
    [ObservableProperty] private bool _showNoMatches;
    [ObservableProperty] private string? _toast;
    [ObservableProperty] private bool _showRules;

    partial void OnSearchTextChanged(string value) => Refilter();
    partial void OnSelectedStatusFilterChanged(string value) => Refilter();
    partial void OnSelectedRiskFilterChanged(string value) => Refilter();

    private void Refilter()
    {
        _view.Refresh();
        ShowNoMatches = Rows.Count > 0 && !_view.Cast<object>().Any();
    }

    private bool Matches(object o)
    {
        if (o is not AlertRowViewModel r) return false;

        var statusOk = SelectedStatusFilter switch
        {
            "Needs attention" => r.NeedsAttention,
            "Dismissed" => r.IsDismissed,
            _ => true,
        };
        if (!statusOk) return false;
        if (SelectedRiskFilter != "All risks" && !string.Equals(r.Risk, SelectedRiskFilter, StringComparison.OrdinalIgnoreCase)) return false;

        var q = SearchText?.Trim();
        if (string.IsNullOrEmpty(q)) return true;
        return r.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
            || r.Target.Contains(q, StringComparison.OrdinalIgnoreCase)
            || r.Category.Contains(q, StringComparison.OrdinalIgnoreCase)
            || r.Evidence.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private void Apply()
    {
        var alerts = _monitor.Alerts;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in alerts)
        {
            seen.Add(a.Finding.Key);
            if (_byKey.TryGetValue(a.Finding.Key, out var row)) row.Update(a);
            else
            {
                row = new AlertRowViewModel(a);
                _byKey[a.Finding.Key] = row;
                Rows.Add(row);
            }
        }
        foreach (var gone in _byKey.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            if (ReferenceEquals(SelectedRow, _byKey[gone])) SelectedRow = null;
            Rows.Remove(_byKey[gone]);
            _byKey.Remove(gone);
        }

        var attention = Rows.Where(r => r.NeedsAttention).ToList();
        HighCount = attention.Count(r => r.Alert.Finding.Risk == RiskLevel.High);
        MediumCount = attention.Count(r => r.Alert.Finding.Risk == RiskLevel.Medium);
        LowCount = attention.Count(r => r.Alert.Finding.Risk == RiskLevel.Low);
        Headline = attention.Count == 0
            ? "Nothing needs your attention right now."
            : $"{attention.Count:N0} alert{(attention.Count == 1 ? "" : "s")} need{(attention.Count == 1 ? "s" : "")} a look.";

        var fw = _monitor.Firewall;
        FirewallProfiles.Clear();
        if (fw is null) FirewallSummary = "Firewall state has not been read yet.";
        else if (!fw.Available) FirewallSummary = "Windows Firewall could not be read" + (fw.Error is null ? "." : $": {fw.Error}");
        else
        {
            foreach (var p in fw.Profiles) FirewallProfiles.Add(new FirewallRow(p.Profile, p.Enabled ? "On" : "Off", p.Enabled));
            FirewallSummary = fw.Profiles.All(p => p.Enabled)
                ? $"Windows Firewall is on for all profiles. {fw.InboundAllowRules.Count:N0} inbound allow rules are configured."
                : "Windows Firewall is off for at least one profile.";
        }
        LastChecked = _monitor.LastEvaluated is { } t ? $"Last checked {t.ToLocalTime():HH:mm:ss}" : "Not checked yet";
        Refilter();
    }

    public void OnNavigatedTo(object? parameter)
    {
        if (parameter is string key && _byKey.TryGetValue(key, out var row))
        {
            SelectedStatusFilter = StatusFilters[1];
            SelectedRow = row;
        }
    }

    [RelayCommand] private void CloseDetail() => SelectedRow = null;
    [RelayCommand] private void ToggleRules() => ShowRules = !ShowRules;

    [RelayCommand]
    private async Task AcknowledgeAsync()
    {
        if (SelectedRow is not { } r) return;
        await _monitor.SetStatusAsync(r.Key, AlertStatus.Acknowledged);
        ShowToast("Marked as acknowledged");
    }

    [RelayCommand]
    private async Task DismissAsync()
    {
        if (SelectedRow is not { } r) return;
        await _monitor.SetStatusAsync(r.Key, AlertStatus.Dismissed);
        ShowToast("Dismissed. It stays dismissed if the same condition appears again.");
    }

    [RelayCommand]
    private async Task RestoreAsync()
    {
        if (SelectedRow is not { } r) return;
        await _monitor.SetStatusAsync(r.Key, AlertStatus.New);
        ShowToast("Alert restored");
    }

    [RelayCommand]
    private async Task TrustProcessAsync()
    {
        if (SelectedRow is not { } r || r.Alert.Finding.TrustKey is not { } key) return;
        if (!_dialogs.Confirm("Trust this program?",
                $"ONYXNET will stop raising alerts about {r.Alert.Finding.ProcessName ?? key}. Trusting only silences ONYXNET's own rules; it does not make the program safe, and you can remove it again in Settings.",
                "Trust program",
                [new DialogField("Program", key)])) return;
        await _monitor.TrustProcessAsync(key, $"Trusted from Security Center on {DateTime.Now:g}");
        ShowToast("Program trusted. Its alerts are no longer active.");
    }

    [RelayCommand]
    private void OpenConnection()
    {
        if (SelectedRow?.Alert.Finding.ConnectionKey is { } key) _navigation.NavigateTo(PageId.Connections, key);
    }

    [RelayCommand]
    private void OpenDevice()
    {
        if (SelectedRow?.Alert.Finding.DeviceKey is { } key) _navigation.NavigateTo(PageId.Devices, key);
    }

    [RelayCommand]
    private void CopyDetails()
    {
        if (SelectedRow is not { } r) return;
        var sb = new StringBuilder()
            .AppendLine($"{r.Risk}: {r.Title}")
            .AppendLine($"Rule: {r.Alert.Finding.RuleId}")
            .AppendLine($"First seen: {r.FirstSeenText}   Last seen: {r.LastSeenText}")
            .AppendLine().AppendLine("Why: " + r.Why)
            .AppendLine().AppendLine("Evidence: " + r.Evidence)
            .AppendLine().AppendLine("Suggested next step: " + r.Recommendation);
        ShowToast(SystemActions.TryCopy(sb.ToString()) ? "Details copied" : "Clipboard is busy. Try again.");
    }

    [RelayCommand]
    private async Task RefreshFirewallAsync()
    {
        await _monitor.RefreshFirewallAsync();
        ShowToast("Firewall state refreshed");
    }

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        if (!_dialogs.Confirm("Clear alert history",
                "This deletes all stored alerts, including dismissed ones. Alerts for conditions that still exist will appear again.", "Clear history")) return;
        await _monitor.ClearHistoryAsync();
        SelectedRow = null;
    }

    private async void ShowToast(string text)
    {
        _toastCts?.Cancel();
        var cts = _toastCts = new CancellationTokenSource();
        Toast = text;
        try { await Task.Delay(3500, cts.Token); Toast = null; }
        catch (OperationCanceledException) { }
    }
}
