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

public sealed partial class DevicesViewModel : PageViewModelBase, INavigationAware
{
    private readonly IDeviceMonitor _monitor;
    private readonly IAdapterProvider _adapters;
    private readonly IVendorLookup _vendors;
    private readonly IUiDispatcher _ui;
    private readonly IDialogService _dialogs;
    private readonly Dictionary<string, DeviceRowViewModel> _byKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly ICollectionView _view;
    private CancellationTokenSource? _probeCts;
    private CancellationTokenSource? _toastCts;
    private string? _pendingSelect;

    public DevicesViewModel(IDeviceMonitor monitor, IAdapterProvider adapters, IVendorLookup vendors, IUiDispatcher ui, IDialogService dialogs)
    {
        _monitor = monitor;
        _adapters = adapters;
        _vendors = vendors;
        _ui = ui;
        _dialogs = dialogs;

        _view = CollectionViewSource.GetDefaultView(Rows);
        _view.Filter = Matches;
        StatusFilters = ["All devices", "Online", "Recently seen", "Not visible"];
        _selectedStatusFilter = StatusFilters[0];

        _monitor.DevicesUpdated += (_, _) => _ui.Post(Apply);
        Apply();
    }

    public override PageId Id => PageId.Devices;
    public override string Title => "Devices";
    public override string Subtitle => "Discover and monitor devices on your local network.";

    public ObservableCollection<DeviceRowViewModel> Rows { get; } = [];
    public ICollectionView View => _view;
    public IReadOnlyList<string> StatusFilters { get; }
    public string VendorStatus => _vendors.StatusText;

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _selectedStatusFilter;
    [ObservableProperty] private DeviceRowViewModel? _selectedRow;
    [ObservableProperty] private bool _isLoading = true;
    [ObservableProperty] private bool _isProbing;
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private string _summary = "Reading the neighbor table…";
    [ObservableProperty] private string? _probeProgress;
    [ObservableProperty] private string? _toast;
    [ObservableProperty] private bool _showNoMatches;

    partial void OnSearchTextChanged(string value) => Refilter();
    partial void OnSelectedStatusFilterChanged(string value) => Refilter();

    public void OnNavigatedTo(object? parameter)
    {
        if (parameter is not string mac) return;
        SearchText = "";
        SelectedStatusFilter = StatusFilters[0];
        _pendingSelect = mac;
        TrySelectPending();
        _pendingSelect = null;
    }

    private void TrySelectPending()
    {
        if (_pendingSelect is not null && _byKey.TryGetValue(_pendingSelect, out var row)) SelectedRow = row;
    }

    private bool Matches(object o)
    {
        if (o is not DeviceRowViewModel r) return false;
        var s = r.Snapshot.Status;
        if (SelectedStatusFilter == "Online" && s != DeviceStatus.Online) return false;
        if (SelectedStatusFilter == "Recently seen" && s != DeviceStatus.RecentlySeen) return false;
        if (SelectedStatusFilter == "Not visible" && s != DeviceStatus.Offline) return false;
        var t = SearchText?.Trim();
        if (string.IsNullOrEmpty(t)) return true;
        return r.Name.Contains(t, StringComparison.OrdinalIgnoreCase) || r.AllAddresses.Contains(t, StringComparison.OrdinalIgnoreCase)
               || r.Mac.Contains(t, StringComparison.OrdinalIgnoreCase) || r.Vendor.Contains(t, StringComparison.OrdinalIgnoreCase)
               || r.Type.Contains(t, StringComparison.OrdinalIgnoreCase);
    }

    private void Apply()
    {
        IsLoading = false;
        ErrorText = _monitor.NeighborTableAvailable ? null : _monitor.LastError ?? "The neighbor table could not be read.";

        var devices = _monitor.Devices;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in devices)
        {
            seen.Add(d.MacAddress);
            if (_byKey.TryGetValue(d.MacAddress, out var row)) row.Update(d);
            else
            {
                var created = new DeviceRowViewModel(d);
                _byKey[d.MacAddress] = created;
                Rows.Add(created);
            }
        }
        foreach (var key in _byKey.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            if (ReferenceEquals(SelectedRow, _byKey[key])) SelectedRow = null;
            Rows.Remove(_byKey[key]);
            _byKey.Remove(key);
        }

        TrySelectPending();
        Refilter();
    }

    private void Refilter()
    {
        _view.Refresh();
        var shown = _view.Cast<object>().Count();
        var online = Rows.Count(r => r.Snapshot.Status == DeviceStatus.Online);
        Summary = $"Showing {shown:N0} of {Rows.Count:N0} devices · {online:N0} online";
        ShowNoMatches = Rows.Count > 0 && shown == 0;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try { await _monitor.RefreshNowAsync(); } catch (OperationCanceledException) { }
    }

    [RelayCommand]
    private async Task ScanNetworkAsync()
    {
        if (IsProbing) { _probeCts?.Cancel(); return; }

        var targets = _adapters.GetAdapters()
            .Where(a => a.IsUp && !a.IsLoopback && a.Type != "Tunnel" && a.PrimaryIPv4 is not null && a.Gateways.Count > 0)
            .SelectMany(a => SubnetCalculator.SubnetHosts(a.PrimaryIPv4!.Address, a.PrimaryIPv4.PrefixLength))
            .Where(SubnetCalculator.IsAllowedScanTarget)
            .Distinct()
            .Take(SubnetCalculator.MaxScanHosts)
            .ToList();
        if (targets.Count == 0)
        {
            ShowToast("No active private network found to scan.");
            return;
        }

        if (!_dialogs.Confirm("Scan your local network?",
                "ONYXNET will send one ICMP echo request (ping) to each address of the subnet your active adapter belongs to. " +
                "Only private addresses are probed, nothing else is sent, and nothing leaves your local network. Use this only on networks you own or are allowed to inspect.",
                "Scan network", [new("Addresses", $"{targets.Count:N0}"), new("First", targets[0].ToString()), new("Last", targets[^1].ToString())]))
            return;

        IsProbing = true;
        _probeCts = new CancellationTokenSource();
        var progress = new Progress<(int Done, int Total)>(p => ProbeProgress = $"Probing {p.Done:N0} of {p.Total:N0} addresses…");
        try
        {
            var replies = await _monitor.ProbeAsync(targets, progress, _probeCts.Token);
            ShowToast($"Probe finished: {replies:N0} hosts answered. Others may still appear if they responded to ARP.");
        }
        catch (OperationCanceledException) { ShowToast("Network probe cancelled."); }
        catch (ArgumentException ex) { ShowToast(ex.Message); }
        finally
        {
            IsProbing = false;
            ProbeProgress = null;
            _probeCts?.Dispose();
            _probeCts = null;
        }
    }

    [RelayCommand]
    private async Task ToggleTrustAsync()
    {
        if (SelectedRow is not { } row || row.Snapshot.IsThisComputer) return;
        var trust = !row.IsTrusted;
        await _monitor.SetTrustedAsync(row.Key, trust);
        ShowToast(trust ? "Device marked as trusted" : "Device is no longer trusted");
    }

    [RelayCommand]
    private void CopyIp()
    {
        if (SelectedRow is { Snapshot.PrimaryAddress: { } ip })
            ShowToast(SystemActions.TryCopy(ip) ? $"Copied {ip}" : "Clipboard is busy. Try again.");
    }

    [RelayCommand]
    private void CopyMac()
    {
        if (SelectedRow is { } r)
            ShowToast(SystemActions.TryCopy(r.Mac) ? $"Copied {r.Mac}" : "Clipboard is busy. Try again.");
    }

    [RelayCommand]
    private async Task RemoveSelectedAsync()
    {
        if (SelectedRow is not { } row) return;
        if (!_dialogs.Confirm("Remove device from history?",
                "The stored history for this device will be deleted. If it is still on your network it will be discovered again as a new device.",
                "Remove", [new("Device", row.Name == "—" ? row.Ip : row.Name), new("MAC", row.Mac)]))
            return;
        await _monitor.RemoveAsync(row.Key);
        SelectedRow = null;
    }

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        if (!_dialogs.Confirm("Clear all device history?",
                "All remembered devices, including first-seen times, will be deleted from this computer. Devices still on your network will be discovered again as new. Trusted marks are kept.",
                "Clear history", [new("Devices", $"{Rows.Count:N0}")]))
            return;
        await _monitor.ClearHistoryAsync();
        SelectedRow = null;
    }

    [RelayCommand]
    private void CloseDetail() => SelectedRow = null;

    private async void ShowToast(string message)
    {
        _toastCts?.Cancel();
        var cts = _toastCts = new CancellationTokenSource();
        Toast = message;
        try { await Task.Delay(4500, cts.Token); Toast = null; }
        catch (OperationCanceledException) { }
    }
}
