using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OnyxNet.App.Navigation;
using OnyxNet.App.Services;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.App.ViewModels;

public sealed record AdapterChoice(AdapterInfo Adapter)
{
    public string Label => $"{Adapter.Name}  ·  {Adapter.PrimaryIPv4?.Address}";
}

public sealed record ScanSpeed(string Label, int TimeoutMs, int Parallel);

/// <summary>One menu entry of the result action menu. A null entry in the list is a separator.</summary>
public sealed record ScanAction(string Header, Func<Task> Run);

public sealed class PortResultRow
{
    public PortResultRow(PortScanResult r) => Result = r;
    public PortScanResult Result { get; }
    public string Host => Result.Host.ToString();
    public int Port => Result.Port;
    public bool IsOpen => Result.State == PortState.Open;
    public string Service => Result.TypicalService ?? "Unknown";
    public string StateText => Result.State switch
    {
        PortState.Open => "Open",
        PortState.Closed => "Closed",
        PortState.Filtered => "Filtered / no answer",
        _ => "Unreachable",
    };
}

public sealed partial class ScannerViewModel : ObservableObject
{
    private readonly IAdapterProvider _adapters;
    private readonly IPortScanner _scanner;
    private readonly IAppStatusService _status;
    private readonly IUiDispatcher _ui;
    private readonly IDialogService _dialogs;
    private readonly INavigationService _navigation;
    private readonly ICollectionView _resultsView;
    private CancellationTokenSource? _cts;
    private PortScanSummary? _lastSummary;
    private string _lastTargetText = "";
    private string _lastPortText = "";

    public ScannerViewModel(IAdapterProvider adapters, IPortScanner scanner, IAppStatusService status, IUiDispatcher ui, IDialogService dialogs, INavigationService navigation)
    {
        _adapters = adapters;
        _scanner = scanner;
        _status = status;
        _ui = ui;
        _dialogs = dialogs;
        _navigation = navigation;
        _resultsView = CollectionViewSource.GetDefaultView(Results);
        _resultsView.Filter = o => !ShowOpenOnly || o is PortResultRow { IsOpen: true };
        _selectedSpeed = Speeds[0];
        _portsText = string.Join(", ", WellKnownPorts.DefaultScanPorts);
        ReloadAdapters();
    }

    public ObservableCollection<AdapterChoice> Adapters { get; } = [];
    public ObservableCollection<PortResultRow> Results { get; } = [];
    public ICollectionView ResultsView => _resultsView;

    public IReadOnlyList<ScanSpeed> Speeds { get; } =
    [
        new("Conservative (800 ms timeout, 16 at a time)", 800, 16),
        new("Balanced (500 ms timeout, 32 at a time)", 500, 32),
    ];

    [ObservableProperty] private AdapterChoice? _selectedAdapter;
    [ObservableProperty] private string _subnetText = "No active private network adapter found.";
    [ObservableProperty] private string _targetText = "";
    [ObservableProperty] private string _portsText;
    [ObservableProperty] private ScanSpeed _selectedSpeed;
    [ObservableProperty] private bool _isAuthorized;
    [ObservableProperty] private bool _showOpenOnly;
    [ObservableProperty] private string _resultsSummary = "";
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private string? _progressText;
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private string? _resultText;
    [ObservableProperty] private string? _toast;

    /// <summary>The button stays clickable until a scan runs; a missing confirmation is explained on click instead of greying it out.</summary>
    public bool CanStart => !IsScanning;
    public bool CanExport => Results.Count > 0 && !IsScanning;

    partial void OnShowOpenOnlyChanged(bool value) => _resultsView.Refresh();

    partial void OnIsAuthorizedChanged(bool value) { if (value) ErrorText = null; }
    partial void OnIsScanningChanged(bool value) { OnPropertyChanged(nameof(CanStart)); OnPropertyChanged(nameof(CanExport)); }

    partial void OnSelectedAdapterChanged(AdapterChoice? value)
    {
        if (value?.Adapter.PrimaryIPv4 is not { } v4)
        {
            SubnetText = "No active private network adapter found.";
            return;
        }
        SubnetText = $"Local subnet {SubnetCalculator.NetworkText(v4.Address, v4.PrefixLength)} · this computer is {v4.Address}"
                     + (value.Adapter.Gateways.Count > 0 ? $" · gateway {string.Join(", ", value.Adapter.Gateways)}" : "");
        // Prefill only if the user has not typed their own target.
        if (string.IsNullOrWhiteSpace(TargetText) || TargetText == _lastTargetText) UseAdapterSubnet();
    }

    public void ReloadAdapters()
    {
        Adapters.Clear();
        foreach (var a in _adapters.GetAdapters().Where(a => a.IsUp && !a.IsLoopback && a.Type != "Tunnel" && a.PrimaryIPv4 is not null))
            Adapters.Add(new AdapterChoice(a));
        SelectedAdapter = Adapters.FirstOrDefault(a => a.Adapter.Gateways.Count > 0) ?? Adapters.FirstOrDefault();
    }

    [RelayCommand]
    private void UseAdapterSubnet()
    {
        if (SelectedAdapter?.Adapter.PrimaryIPv4 is not { } v4) return;
        var text = SubnetCalculator.NetworkText(v4.Address, v4.PrefixLength);
        // Subnets larger than /22 would exceed the per-scan limit; fall back to the /24 around the adapter.
        if (v4.PrefixLength < 22) text = SubnetCalculator.NetworkText(v4.Address, 24);
        TargetText = text;
        _lastTargetText = text;
    }

    [RelayCommand]
    private void ResetPorts() => PortsText = string.Join(", ", WellKnownPorts.DefaultScanPorts);

    [RelayCommand]
    private async Task StartAsync()
    {
        ErrorText = null;
        ResultText = null;
        if (!IsAuthorized) { ErrorText = "Confirm that you own this network or are authorized to scan it."; return; }
        if (!SubnetCalculator.TryParseTargets(TargetText, out var hosts, out var error, allowPublic: true)) { ErrorText = error; return; }
        if (!PortListParser.TryParse(PortsText, OnyxNet.Network.Ports.PortScanner.MaxPorts, out var ports, out error)) { ErrorText = error; return; }
        if ((long)hosts.Count * ports.Count > OnyxNet.Network.Ports.PortScanner.MaxTotalAttempts)
        { ErrorText = "This scan is too large. Reduce the number of hosts or ports."; return; }

        var external = hosts.Where(h => !SubnetCalculator.IsAllowedScanTarget(h)).ToList();
        if (external.Count > 0)
        {
            var shown = external.Count <= 3 ? string.Join(", ", external) : $"{external[0]} and {external.Count - 1:N0} more";
            if (!_dialogs.Confirm("Scan a target outside your local network?",
                    $"You are about to run a TCP port scan against {shown}. This sends connection attempts across the internet. " +
                    "Only continue if you own this system or have the owner's permission to test it; unauthorized scanning can be illegal and may be logged or blocked by the target. " +
                    "ONYXNET will scan slowly (at most 16 connections at a time) and sends no data beyond the TCP handshake.",
                    "I am authorized, start scan"))
            {
                ErrorText = "Scan not started.";
                return;
            }
        }

        Results.Clear();
        ResultsSummary = "";
        OnPropertyChanged(nameof(CanExport));
        IsScanning = true;
        ProgressValue = 0;
        ProgressText = "Starting…";
        var previous = _status.State;
        _status.SetState(AppState.Scanning, $"Port scan of {hosts.Count:N0} host(s)");
        _cts = new CancellationTokenSource();
        var progress = new Progress<PortScanProgress>(p =>
        {
            ProgressValue = p.Total == 0 ? 0 : (double)p.Completed / p.Total * 100;
            ProgressText = $"{p.Completed:N0} of {p.Total:N0} checks · {p.OpenFound:N0} open port(s) found";
        });

        try
        {
            var speed = SelectedSpeed;
            _lastSummary = await _scanner.ScanAsync(hosts, ports, TimeSpan.FromMilliseconds(speed.TimeoutMs), speed.Parallel, progress, _cts.Token, allowPublicTargets: external.Count > 0);
            foreach (var r in _lastSummary.Results) Results.Add(new PortResultRow(r));
            var counts = _lastSummary.Results.GroupBy(r => r.State).ToDictionary(g => g.Key, g => g.Count());
            ResultsSummary = $"{counts.GetValueOrDefault(PortState.Open):N0} open · {counts.GetValueOrDefault(PortState.Closed):N0} closed · "
                           + $"{counts.GetValueOrDefault(PortState.Filtered):N0} filtered / no answer · {counts.GetValueOrDefault(PortState.Unreachable):N0} unreachable";
            _lastTargetText = TargetText;
            _lastPortText = PortsText;
            ResultText = $"{(_lastSummary.Cancelled ? "Scan cancelled. " : "")}Checked {_lastSummary.HostsScanned:N0} host(s) × {_lastSummary.PortsPerHost:N0} port(s) in {_lastSummary.Elapsed.TotalSeconds:N1} s: {_lastSummary.Hits.Count:N0} open port(s). "
                         + "Closed and filtered ports look the same to a connect scan, and a missing host is not proof it is absent.";
        }
        catch (ArgumentException ex) { ErrorText = ex.Message; }
        finally
        {
            IsScanning = false;
            ProgressValue = 0;
            ProgressText = null;
            _cts?.Dispose();
            _cts = null;
            _status.SetState(previous == AppState.Scanning ? AppState.Monitoring : previous);
            OnPropertyChanged(nameof(CanExport));
        }
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    [RelayCommand]
    private void Export()
    {
        if (Results.Count == 0) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Export scan results",
            FileName = $"onyxnet-scan-{DateTime.Now:yyyyMMdd-HHmm}.csv",
            Filter = "CSV file (*.csv)|*.csv",
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, BuildCsv(Results.Select(r => r.Result)), new UTF8Encoding(true));
            Toast = $"Exported {Results.Count:N0} rows";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _dialogs.Show("Export failed", $"The file could not be written: {ex.Message}");
        }
    }

    public static string BuildCsv(IEnumerable<PortScanResult> results)
    {
        var sb = new StringBuilder("Host,Port,Protocol,State,Typical service for this port\r\n");
        foreach (var r in results)
            sb.Append(r.Host).Append(',').Append(r.Port).Append(",TCP,").Append(r.State).Append(',').Append(Csv(r.TypicalService ?? "")).Append("\r\n");
        return sb.ToString();
    }

    /// <summary>Actions offered for a result row. Network-wide actions only make sense for local addresses.</summary>
    public IReadOnlyList<ScanAction?> ActionsFor(PortResultRow row)
    {
        var host = row.Result.Host;
        var local = SubnetCalculator.IsAllowedScanTarget(host);
        var actions = new List<ScanAction?>
        {
            new("Port info", () => { ShowPortInfo(row); return Task.CompletedTask; }),
            new($"Scan this host (default ports)", () => ScanAsync(host.ToString(), string.Join(", ", WellKnownPorts.DefaultScanPorts))),
            new($"Scan this host (ports 1-100)", () => ScanAsync(host.ToString(), "1-100")),
        };
        if (local)
        {
            var subnet = SubnetCalculator.NetworkText(host, 24);
            actions.Add(null);
            actions.Add(new($"Scan whole network {subnet} (default ports)", () => ScanAsync(subnet, string.Join(", ", WellKnownPorts.DefaultScanPorts))));
            actions.Add(new($"Find other hosts with port {row.Port} open in {subnet}", () => ScanAsync(subnet, row.Port.ToString())));
            actions.Add(new("Show devices on this network", () => { _navigation.NavigateTo(PageId.Devices); return Task.CompletedTask; }));
        }
        actions.Add(null);
        actions.Add(new("Copy host:port", () =>
        {
            Toast = SystemActions.TryCopy($"{row.Host}:{row.Port}") ? $"Copied {row.Host}:{row.Port}" : "Clipboard is busy. Try again.";
            return Task.CompletedTask;
        }));
        return actions;
    }

    private async Task ScanAsync(string target, string ports)
    {
        if (IsScanning) { Toast = "A scan is already running."; return; }
        TargetText = target;
        PortsText = ports;
        await StartAsync();
    }

    private void ShowPortInfo(PortResultRow row)
    {
        var sameElsewhere = Results.Where(r => r.IsOpen && r.Port == row.Port && r.Host != row.Host).Select(r => r.Host).Take(10).ToList();
        var fields = new List<DialogField>
        {
            new("Host", row.Host),
            new("Port", $"{row.Port}/TCP"),
            new("State in this scan", row.StateText),
            new("Typical use", WellKnownPorts.Describe(row.Port)),
        };
        if (sameElsewhere.Count > 0) fields.Add(new("Also open on", string.Join(", ", sameElsewhere)));
        _dialogs.Show($"Port {row.Port}", "The service name comes from the port number only. ONYXNET sends no data and reads no banners, so it cannot confirm what is really running.", fields);
    }

    private static string Csv(string s) => s.Contains(',') || s.Contains('"') ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
}
