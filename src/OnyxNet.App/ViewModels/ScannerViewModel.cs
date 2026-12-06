using System.IO;
using System.Collections.ObjectModel;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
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

public sealed partial class ScannerViewModel : ObservableObject
{
    private readonly IAdapterProvider _adapters;
    private readonly IPortScanner _scanner;
    private readonly IAppStatusService _status;
    private readonly IUiDispatcher _ui;
    private readonly IDialogService _dialogs;
    private CancellationTokenSource? _cts;
    private PortScanSummary? _lastSummary;
    private string _lastTargetText = "";
    private string _lastPortText = "";

    public ScannerViewModel(IAdapterProvider adapters, IPortScanner scanner, IAppStatusService status, IUiDispatcher ui, IDialogService dialogs)
    {
        _adapters = adapters;
        _scanner = scanner;
        _status = status;
        _ui = ui;
        _dialogs = dialogs;
        _selectedSpeed = Speeds[0];
        _portsText = string.Join(", ", WellKnownPorts.DefaultScanPorts);
        ReloadAdapters();
    }

    public ObservableCollection<AdapterChoice> Adapters { get; } = [];
    public ObservableCollection<PortScanHit> Results { get; } = [];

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
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private string? _progressText;
    [ObservableProperty] private string? _errorText;
    [ObservableProperty] private string? _resultText;
    [ObservableProperty] private string? _toast;

    /// <summary>The button stays clickable until a scan runs; a missing confirmation is explained on click instead of greying it out.</summary>
    public bool CanStart => !IsScanning;
    public bool CanExport => Results.Count > 0 && !IsScanning;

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
            foreach (var h in _lastSummary.Hits) Results.Add(h);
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
            File.WriteAllText(dialog.FileName, BuildCsv(Results), new UTF8Encoding(true));
            Toast = $"Exported {Results.Count:N0} rows";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _dialogs.Show("Export failed", $"The file could not be written: {ex.Message}");
        }
    }

    public static string BuildCsv(IEnumerable<PortScanHit> hits)
    {
        var sb = new StringBuilder("Host,Port,Protocol,Typical service for this port\r\n");
        foreach (var h in hits)
            sb.Append(h.Host).Append(',').Append(h.Port).Append(",TCP,").Append(Csv(h.TypicalService ?? "")).Append("\r\n");
        return sb.ToString();
    }

    private static string Csv(string s) => s.Contains(',') || s.Contains('"') ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
}
