using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OnyxNet.App.Navigation;
using OnyxNet.App.Services;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;
using OnyxNet.Network.Optimizer;

namespace OnyxNet.App.ViewModels;

public sealed record LatencyRowViewModel(
    string Target, string Sent, string Min, string Avg, string Max, string Jitter, string Loss, bool HasLoss, string Change);

public sealed record DnsRowViewModel(string Server, string Answered, string Median, bool IsCurrent, bool IsFastest);

public sealed record LoadRowViewModel(string Phase, string Replies, string Average, string Worst, string Loss, string Speed, bool HasLoss);

public sealed class SnapshotRowViewModel
{
    public SnapshotRowViewModel(SettingsSnapshot s) => Snapshot = s;
    public SettingsSnapshot Snapshot { get; }
    public string Label => Snapshot.Label;
    public string When => Snapshot.At.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
    public string Adapter => string.IsNullOrEmpty(Snapshot.AdapterName) ? "—" : Snapshot.AdapterName;
    public string Count => $"{Snapshot.Tweaks.Count} setting(s)";
}

public sealed partial class TweakCardViewModel : ObservableObject
{
    private readonly NetworkOptimizerViewModel _owner;

    public TweakCardViewModel(TweakInfo info, NetworkOptimizerViewModel owner)
    {
        Info = info;
        _owner = owner;
        SelectedOption = info.Options.FirstOrDefault();
    }

    public TweakInfo Info { get; }
    public string Id => Info.Id;
    public string Title => Info.Title;
    public string What => Info.What;
    public string Limits => Info.Limits;
    public string Risk => Info.Risk;
    public string Current => Info.Current;
    public string? Detail => Info.Detail;
    public string ExactChange => Info.ExactChange;
    public bool RequiresRestart => Info.RequiresRestart;
    public IReadOnlyList<TweakOption> Options => Info.Options;
    public bool HasOptions => Info.Options.Count > 0 && Info.Status is TweakStatus.Available or TweakStatus.AlreadyOptimal or TweakStatus.Applied;
    public bool IsAction => Info.Id == NetworkTweakService.FlushDnsId;
    public string ApplyText => IsAction ? "Clear now…" : "Apply…";
    public bool CanApply => Info.Status == TweakStatus.Available || (Info.Options.Count > 0 && Info.Status is TweakStatus.AlreadyOptimal or TweakStatus.Applied);
    public bool CanRevert => Info.CanRevert;
    public bool IsApplied => Info.Status == TweakStatus.Applied;
    public bool IsGood => Info.Status is TweakStatus.AlreadyOptimal or TweakStatus.Applied;

    public string StatusText => Info.Status switch
    {
        TweakStatus.Available => IsAction ? "Action" : "Can be changed",
        TweakStatus.AlreadyOptimal => "Already fine",
        TweakStatus.Applied => "Changed by ONYXNET",
        TweakStatus.NotApplicable => "Not available here",
        _ => "Could not be read",
    };

    [ObservableProperty] private TweakOption? _selectedOption;
    [ObservableProperty] private string? _hint;

    [RelayCommand(CanExecute = nameof(CanUse))]
    private Task ApplyAsync() => _owner.ApplyAsync(this);

    [RelayCommand(CanExecute = nameof(CanUse))]
    private Task RevertAsync() => _owner.RevertAsync(this);

    private bool CanUse() => _owner.CanChange && !_owner.IsBusy;

    public void RaiseCanExecute()
    {
        ApplyCommand.NotifyCanExecuteChanged();
        RevertCommand.NotifyCanExecuteChanged();
    }
}

public sealed partial class NetworkOptimizerViewModel : PageViewModelBase, INavigationAware
{
    private readonly INetworkDiagnostics _diagnostics;
    private readonly INetworkLoadTest _loadTest;
    private readonly INetworkTweaks _tweaks;
    private readonly IAppStatusService _status;
    private readonly IUiDispatcher _ui;
    private readonly IDialogService _dialogs;
    private readonly IElevationService _elevation;
    private CancellationTokenSource? _testCts;
    private DiagnosticsReport? _previous;
    private DiagnosticsReport? _latest;

    public NetworkOptimizerViewModel(INetworkDiagnostics diagnostics, INetworkLoadTest loadTest, INetworkTweaks tweaks, IAppStatusService status,
        IUiDispatcher ui, IDialogService dialogs, IElevationService elevation)
    {
        _diagnostics = diagnostics;
        _loadTest = loadTest;
        _tweaks = tweaks;
        _status = status;
        _ui = ui;
        _dialogs = dialogs;
        _elevation = elevation;
        UpdatePrivilege();
    }

    public override PageId Id => PageId.NetworkOptimizer;
    public override string Title => "Network Optimizer";
    public override string Subtitle => "Measure your connection first, then change only what the measurements and Windows documentation support.";

    public ObservableCollection<LatencyRowViewModel> Latency { get; } = [];
    public ObservableCollection<DnsRowViewModel> Dns { get; } = [];
    public ObservableCollection<string> Findings { get; } = [];
    public ObservableCollection<LoadRowViewModel> LoadRows { get; } = [];
    public ObservableCollection<string> LoadFindings { get; } = [];
    public ObservableCollection<TweakCardViewModel> Tweaks { get; } = [];
    public ObservableCollection<SnapshotRowViewModel> Snapshots { get; } = [];

    [ObservableProperty] private bool _canChange;
    [ObservableProperty] private bool _canElevate;
    [ObservableProperty] private bool _isTesting;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _testProgress = "";
    [ObservableProperty] private string _testSummary = "No test has been run yet.";
    [ObservableProperty] private string? _adapterText;
    [ObservableProperty] private string? _notice;
    [ObservableProperty] private bool _hasResults;
    [ObservableProperty] private bool _hasPrevious;
    [ObservableProperty] private bool _hasApplied;
    [ObservableProperty] private bool _needsAdapterRestart;
    [ObservableProperty] private string? _unavailableText;
    [ObservableProperty] private bool _hasLoadResults;
    [ObservableProperty] private string _loadGrade = "";
    [ObservableProperty] private string? _mtuText;
    [ObservableProperty] private SnapshotRowViewModel? _selectedSnapshot;

    partial void OnIsTestingChanged(bool value)
    {
        RunTestCommand.NotifyCanExecuteChanged();
        RunLoadTestCommand.NotifyCanExecuteChanged();
        RunMtuCommand.NotifyCanExecuteChanged();
        CancelTestCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsBusyChanged(bool value) => RefreshCommands();
    partial void OnCanChangeChanged(bool value) => RefreshCommands();
    partial void OnHasAppliedChanged(bool value) => RestoreAllCommand.NotifyCanExecuteChanged();
    partial void OnSelectedSnapshotChanged(SnapshotRowViewModel? value)
    {
        RestoreSnapshotCommand.NotifyCanExecuteChanged();
        ExportSnapshotCommand.NotifyCanExecuteChanged();
    }

    public void OnNavigatedTo(object? parameter)
    {
        UpdatePrivilege();
        _ = ReloadTweaksAsync();
        _ = ReloadSnapshotsAsync();
    }

    private void UpdatePrivilege()
    {
        CanChange = _tweaks.CanChangeSystem;
        CanElevate = _status.Privilege != PrivilegeLevel.Administrator;
    }

    private void RefreshCommands()
    {
        foreach (var t in Tweaks) t.RaiseCanExecute();
        RestoreAllCommand.NotifyCanExecuteChanged();
        RestoreSnapshotCommand.NotifyCanExecuteChanged();
        ImportSnapshotCommand.NotifyCanExecuteChanged();
        SaveSnapshotCommand.NotifyCanExecuteChanged();
        CreateRestorePointCommand.NotifyCanExecuteChanged();
        RestartAdapterCommand.NotifyCanExecuteChanged();
    }

    // ---- measuring ----

    private bool CanRunTest() => !IsTesting;

    [RelayCommand(CanExecute = nameof(CanRunTest))]
    private async Task RunTestAsync()
    {
        var targets = _diagnostics.PlannedTargets();
        var fields = targets.Select(t => new DialogField(t.IsGateway ? "Your router" : "Public server", t.Address)).ToList();
        fields.Add(new DialogField("DNS test", "Asks the DNS servers listed in the results for www.example.com (6 small queries each)"));
        if (!_dialogs.Confirm("Run the connection test?",
                $"ONYXNET will send {NetworkDiagnostics.PingCount} small ping packets to each address below over about {NetworkDiagnostics.PingCount * NetworkDiagnostics.PingIntervalMs / 1000} seconds, " +
                "and time a few DNS servers. The public servers learn this computer's public IP address, as with any website. Nothing is changed and nothing is stored.",
                "Run test", fields)) return;

        _testCts = new CancellationTokenSource();
        IsTesting = true;
        Notice = null;
        TestProgress = "Starting…";
        try
        {
            var progress = new Progress<string>(m => TestProgress = m);
            var report = await _diagnostics.RunAsync(progress, _testCts.Token);
            _previous = _latest;
            _latest = report;
            ShowReport(report);
            ApplyDnsHint(report);
        }
        catch (OperationCanceledException) { TestSummary = "The test was cancelled."; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            TestSummary = "The test could not be completed.";
            Notice = ex.Message;
        }
        finally { EndTest(); }
    }

    private void EndTest()
    {
        IsTesting = false;
        TestProgress = "";
        _testCts?.Dispose();
        _testCts = null;
    }

    [RelayCommand(CanExecute = nameof(IsTesting))]
    private void CancelTest() => _testCts?.Cancel();

    [RelayCommand(CanExecute = nameof(CanRunTest))]
    private async Task RunLoadTestAsync()
    {
        if (!_dialogs.Confirm("Test latency under load?",
                "This keeps your connection busy on purpose for about 20 seconds (download, then upload) and measures how much the delay grows. " +
                "That is the most common hidden cause of lag and loss at home. It uses some of your data allowance, other programs on your network will feel it for a moment, and the servers below learn your public IP address. Nothing is changed.",
                "Run test", _loadTest.Contacts.Select((c, i) => new DialogField(i == 0 ? "Load" : "Ping", c)))) return;

        _testCts = new CancellationTokenSource();
        IsTesting = true;
        Notice = null;
        try
        {
            var progress = new Progress<string>(m => TestProgress = m);
            var r = await _loadTest.RunBufferbloatAsync(progress, _testCts.Token);
            LoadRows.Clear();
            foreach (var p in new[] { r.Idle, r.Download, r.Upload })
                LoadRows.Add(new LoadRowViewModel(p.Name, $"{p.Received}/{p.Sent}", Ms(p.AvgMs), Ms(p.MaxMs), $"{p.LossPercent:0.#} %",
                    p.ThroughputMbps is { } s ? $"{s:0.#} Mbit/s" : p.Name == "Idle" ? "—" : p.Error is null ? "—" : "failed", p.LossPercent > 0));
            LoadFindings.Clear();
            foreach (var f in r.Findings) LoadFindings.Add(f);
            LoadGrade = r.Grade == "Unknown" ? "Result: could not be graded" : $"Grade {r.Grade}  ·  delay under load: {GradeText(r.Grade)}";
            HasLoadResults = true;
        }
        catch (OperationCanceledException) { Notice = "The load test was cancelled."; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Notice = "The load test could not be completed: " + ex.Message; }
        finally { EndTest(); }
    }

    private static string GradeText(string g) => g switch
    {
        "A" => "excellent", "B" => "good", "C" => "noticeable", "D" => "poor", _ => "severe",
    };

    [RelayCommand(CanExecute = nameof(CanRunTest))]
    private async Task RunMtuAsync()
    {
        if (!_dialogs.Confirm("Check the packet size limit?",
                "ONYXNET sends about 10 small ping packets of different sizes to 1.1.1.1 (flagged so they must not be split) to find the largest packet your connection passes whole. Nothing is changed.", "Check")) return;
        _testCts = new CancellationTokenSource();
        IsTesting = true;
        TestProgress = "Probing packet sizes…";
        try
        {
            var r = await _loadTest.RunMtuAsync(_testCts.Token);
            MtuText = r.PathMtu is { } m ? $"Path MTU: {m} bytes. " + string.Join(" ", r.Notes) : r.Error;
        }
        catch (OperationCanceledException) { MtuText = "Cancelled."; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { MtuText = "The check could not be completed: " + ex.Message; }
        finally { EndTest(); }
    }

    private void ShowReport(DiagnosticsReport r)
    {
        AdapterText = r.AdapterName is null ? "No active network adapter was found." : $"{r.AdapterName} · {r.AdapterType}{(r.LinkSpeedBitsPerSecond is { } s && s > 0 ? $" · link {s / 1_000_000:N0} Mbit/s" : "")}";
        TestSummary = $"Measured {r.At.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture)}" + (_previous is null ? "." : $". Compared with the test at {_previous.At.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture)}.");
        HasPrevious = _previous is not null;
        HasResults = true;

        Latency.Clear();
        foreach (var l in r.Latency)
        {
            var before = _previous?.Latency.FirstOrDefault(p => p.Target.Id == l.Target.Id);
            Latency.Add(new LatencyRowViewModel(l.Target.Label, $"{l.Received}/{l.Sent}", Ms(l.MinMs), Ms(l.AvgMs), Ms(l.MaxMs), Ms(l.JitterMs),
                $"{l.LossPercent:0.#} %", l.LossPercent > 0, Change(l, before)));
        }

        Dns.Clear();
        var fastest = r.Dns.Where(d => d.MedianMs.HasValue).OrderBy(d => d.MedianMs).FirstOrDefault();
        foreach (var d in r.Dns)
            Dns.Add(new DnsRowViewModel(d.Label, $"{d.Answered}/{d.Attempts}", d.MedianMs.HasValue ? Ms(d.MedianMs) : d.Error ?? "—", d.IsCurrent, ReferenceEquals(d, fastest)));

        Findings.Clear();
        foreach (var f in r.Findings) Findings.Add(f);
    }

    private static string Ms(double? v) => v.HasValue ? $"{v.Value:0.#} ms" : "—";

    private static string Change(LatencyResult now, LatencyResult? before)
    {
        if (before is null) return "";
        var parts = new List<string>();
        if (now.AvgMs.HasValue && before.AvgMs.HasValue) parts.Add($"avg {Signed(now.AvgMs.Value - before.AvgMs.Value)} ms");
        if (now.JitterMs.HasValue && before.JitterMs.HasValue) parts.Add($"jitter {Signed(now.JitterMs.Value - before.JitterMs.Value)} ms");
        parts.Add($"loss {Signed(now.LossPercent - before.LossPercent)} pts");
        return string.Join(" · ", parts);
    }

    private static string Signed(double d) => Math.Abs(d) < 0.05 ? "±0" : (d > 0 ? "+" : "−") + Math.Abs(d).ToString("0.#", CultureInfo.CurrentCulture);

    private void ApplyDnsHint(DiagnosticsReport r)
    {
        var card = Tweaks.FirstOrDefault(t => t.Id == NetworkTweakService.DnsId);
        if (card is null) return;
        var best = NetworkTweakService.DnsProviders
            .Select(p => (p.Key, p.Value, T: r.Dns.FirstOrDefault(d => d.Address == p.Value.Servers[0] && d.MedianMs.HasValue)))
            .Where(x => x.T is not null)
            .OrderBy(x => x.T!.MedianMs)
            .FirstOrDefault();
        if (best.T is null) { card.Hint = null; return; }
        card.SelectedOption = card.Options.FirstOrDefault(o => o.Value == best.Key) ?? card.SelectedOption;
        var current = r.Dns.Where(d => d.IsCurrent && d.MedianMs.HasValue).OrderBy(d => d.MedianMs).FirstOrDefault();
        card.Hint = current is null
            ? $"Fastest of the three in your test: {best.Value.Label.Split('(')[0].Trim()} ({Ms(best.T.MedianMs)})."
            : $"In your test: current server {Ms(current.MedianMs)}, {best.Value.Label.Split('(')[0].Trim()} {Ms(best.T.MedianMs)}. Differences of a few milliseconds are not noticeable.";
    }

    // ---- changing ----

    private async Task ReloadTweaksAsync()
    {
        try
        {
            var list = await Task.Run(() => _tweaks.ReadAsync());
            _ui.Post(() =>
            {
                var previousOptions = Tweaks.ToDictionary(t => t.Id, t => (t.SelectedOption?.Value, t.Hint));
                Tweaks.Clear();
                foreach (var info in list.Where(i => i.Status != TweakStatus.NotApplicable))
                {
                    var card = new TweakCardViewModel(info, this);
                    if (previousOptions.TryGetValue(info.Id, out var p))
                    {
                        card.SelectedOption = card.Options.FirstOrDefault(o => o.Value == p.Value) ?? card.SelectedOption;
                        card.Hint = p.Hint;
                    }
                    Tweaks.Add(card);
                }
                var na = list.Where(i => i.Status == TweakStatus.NotApplicable).Select(i => i.Title).ToList();
                UnavailableText = na.Count == 0 ? null : "Not offered on this computer or adapter: " + string.Join(", ", na) + ".";
                HasApplied = Tweaks.Any(t => t.IsApplied);
                NeedsAdapterRestart = Tweaks.Any(t => t.IsApplied && t.RequiresRestart);
                if (_latest is not null) ApplyDnsHint(_latest);
                RefreshCommands();
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _ui.Post(() => Notice = "The current settings could not be read: " + ex.Message);
        }
    }

    internal async Task ApplyAsync(TweakCardViewModel card)
    {
        var option = card.SelectedOption;
        if (card.HasOptions && option is null) { Notice = "Choose an option first."; return; }

        var fields = new List<DialogField>();
        if (option is not null) fields.Add(new DialogField("Chosen", option.Label));
        fields.Add(new DialogField("Right now", card.Current));
        fields.Add(new DialogField("Exact change", card.ExactChange));
        fields.Add(new DialogField("What it can't do", card.Limits));
        fields.Add(new DialogField("Risk", card.Risk));
        fields.Add(new DialogField("Undo", card.IsAction ? "Nothing to undo" : "ONYXNET saves a snapshot of all affected settings and the original value first. Use Restore on this card to put it back."));
        if (card.RequiresRestart) fields.Add(new DialogField("Takes effect", "After the adapter is restarted (a button appears after the change; the connection drops for a few seconds) or after a restart of Windows"));

        if (!_dialogs.Confirm(card.IsAction ? $"{card.Title}?" : $"Change: {card.Title}?", card.What, card.IsAction ? "Clear now" : "Change setting", fields)) return;
        await RunChangeAsync(() => _tweaks.ApplyAsync(card.Id, option?.Value));
    }

    internal async Task RevertAsync(TweakCardViewModel card)
    {
        if (!_dialogs.Confirm($"Restore: {card.Title}?", "ONYXNET will put back the value it saved before it changed this setting.", "Restore original",
                [new DialogField("Right now", card.Current), new DialogField("Original", card.Detail ?? "Saved by ONYXNET")])) return;
        await RunChangeAsync(() => _tweaks.RevertAsync(card.Id));
    }

    private bool CanRestoreAll() => CanChange && !IsBusy && HasApplied;

    [RelayCommand(CanExecute = nameof(CanRestoreAll))]
    private async Task RestoreAllAsync()
    {
        var applied = Tweaks.Where(t => t.IsApplied).ToList();
        if (applied.Count == 0) return;
        if (!_dialogs.Confirm("Restore everything ONYXNET changed?", "Each setting below goes back to the value ONYXNET saved before changing it.", "Restore all",
                applied.Select(t => new DialogField(t.Title, t.Detail ?? t.Current)))) return;

        IsBusy = true;
        try
        {
            var messages = new List<string>();
            foreach (var t in applied) messages.Add((await _tweaks.RevertAsync(t.Id)).Message);
            Notice = string.Join(" ", messages);
        }
        finally { IsBusy = false; }
        await ReloadTweaksAsync();
    }

    private async Task RunChangeAsync(Func<Task<TweakResult>> action)
    {
        IsBusy = true;
        Notice = null;
        try
        {
            var result = await action();
            Notice = result.Message;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Notice = "The change failed: " + ex.Message;
        }
        finally { IsBusy = false; }
        await ReloadTweaksAsync();
        await ReloadSnapshotsAsync();
    }

    [RelayCommand]
    private void RestartAsAdministrator()
    {
        if (!_dialogs.Confirm("Restart as administrator?",
                "Changing network settings needs administrator rights. ONYXNET will close and start again with them after you confirm the Windows prompt. Nothing is changed by the restart itself.",
                "Restart as administrator")) return;
        if (_elevation.RestartAsAdministrator() is { } error) _dialogs.Show("Could not restart", error);
    }

    // ---- backup ----

    private async Task ReloadSnapshotsAsync()
    {
        try
        {
            var list = await _tweaks.ListSnapshotsAsync();
            _ui.Post(() =>
            {
                var keep = SelectedSnapshot?.Snapshot.Id;
                Snapshots.Clear();
                foreach (var s in list) Snapshots.Add(new SnapshotRowViewModel(s));
                SelectedSnapshot = Snapshots.FirstOrDefault(r => r.Snapshot.Id == keep) ?? Snapshots.FirstOrDefault();
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _ui.Post(() => Notice = "Snapshots could not be read: " + ex.Message); }
    }

    private bool CanSave() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveSnapshotAsync()
    {
        IsBusy = true;
        try
        {
            var s = await _tweaks.CreateSnapshotAsync("Manual snapshot");
            Notice = $"Snapshot saved: {s.Tweaks.Count} setting(s) of {(string.IsNullOrEmpty(s.AdapterName) ? "no adapter" : s.AdapterName)}. It is stored in ONYXNET's local database; use Export to keep a file.";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Notice = "The snapshot could not be saved: " + ex.Message; }
        finally { IsBusy = false; }
        await ReloadSnapshotsAsync();
    }

    private static string Describe(string id, IReadOnlyDictionary<string, string?> state)
    {
        string V(string k) => state.GetValueOrDefault(k) ?? "not set";
        return id switch
        {
            NetworkTweakService.DnsId => state.GetValueOrDefault("static") == "1" ? "set manually: " + V("servers").Replace(",", ", ") : "automatic (from your router)",
            NetworkTweakService.NicPowerId => "PnPCapabilities = " + V("value"),
            NetworkTweakService.TcpAutoTuneId => V("level"),
            NetworkTweakService.NagleId => $"TcpAckFrequency = {V("TcpAckFrequency")}, TCPNoDelay = {V("TCPNoDelay")}",
            _ => state.ContainsKey("keyword") ? $"{V("keyword")} = {V("value")}" : $"{V("displayName")} = {V("value")}",
        };
    }

    private static IEnumerable<DialogField> SnapshotFields(SettingsSnapshot s) =>
        NetworkTweakService.Order.Where(s.Tweaks.ContainsKey)
            .Select(id => new DialogField(NetworkTweakService.Texts[id].Title, Describe(id, s.Tweaks[id])))
            .Prepend(new DialogField("Adapter", string.IsNullOrEmpty(s.AdapterName) ? "—" : s.AdapterName));

    private bool CanRestoreSnapshot() => CanChange && !IsBusy && SelectedSnapshot is not null;

    [RelayCommand(CanExecute = nameof(CanRestoreSnapshot))]
    private async Task RestoreSnapshotAsync()
    {
        if (SelectedSnapshot?.Snapshot is not { } s) return;
        if (!_dialogs.Confirm($"Restore the snapshot \"{s.Label}\"?",
                "Every setting below is set back to the value it had when the snapshot was taken (" + s.At.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) + "). A new snapshot of the current state is saved first, so this can be undone.",
                "Restore snapshot", SnapshotFields(s))) return;
        await RunChangeAsync(() => _tweaks.RestoreSnapshotAsync(s));
    }

    private bool CanExportSnapshot() => SelectedSnapshot is not null;

    [RelayCommand(CanExecute = nameof(CanExportSnapshot))]
    private void ExportSnapshot()
    {
        if (SelectedSnapshot?.Snapshot is not { } s) return;
        var path = _dialogs.PickSavePath("onyxnet-network-snapshot.json", "ONYXNET snapshot (*.json)|*.json");
        if (path is null) return;
        try
        {
            File.WriteAllText(path, SnapshotFile.Serialize(s));
            Notice = $"Snapshot exported to {path}. The file contains only setting names and values for the adapter '{s.AdapterName}', no personal data.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Notice = "The file could not be written: " + ex.Message; }
    }

    private bool CanImport() => CanChange && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanImport))]
    private async Task ImportSnapshotAsync()
    {
        var path = _dialogs.PickOpenPath("Choose an ONYXNET snapshot", "ONYXNET snapshot (*.json)|*.json");
        if (path is null) return;
        string text;
        try
        {
            if (new FileInfo(path).Length > SnapshotFile.MaxBytes) { _dialogs.Show("Not a snapshot", "The file is too large to be an ONYXNET snapshot."); return; }
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _dialogs.Show("Could not read the file", ex.Message); return; }

        var s = SnapshotFile.TryParse(text, out var error);
        if (s is null) { _dialogs.Show("Not a usable snapshot", error); return; }
        if (!_dialogs.Confirm($"Restore settings from \"{s.Label}\"?",
                "This file will be checked again before every value is written, and only ONYXNET's own settings can be changed by it. A snapshot of the current state is saved first.",
                "Restore from file", SnapshotFields(s))) return;
        await RunChangeAsync(() => _tweaks.RestoreSnapshotAsync(s));
    }

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task CreateRestorePointAsync()
    {
        if (!CanChange) { Notice = "Administrator rights are needed to create a restore point. Use 'Restart as administrator'."; return; }
        if (!_dialogs.Confirm("Create a System Restore point?",
                "Windows will save a restore point named 'ONYXNET before network changes'. It can take up to a minute. It needs System Protection to be turned on for the system drive, and Windows normally allows one restore point per 24 hours. Nothing else is changed.",
                "Create restore point")) return;
        await RunChangeAsync(() => _tweaks.CreateRestorePointAsync());
    }

    private bool CanRestartAdapter() => CanChange && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRestartAdapter))]
    private async Task RestartAdapterAsync()
    {
        if (!_dialogs.Confirm("Restart the network adapter?",
                "The adapter is switched off and on again so that changed adapter settings take effect. Your connection drops for a few seconds; downloads, calls and games in progress may disconnect.",
                "Restart adapter")) return;
        await RunChangeAsync(() => _tweaks.RestartAdapterAsync());
    }
}
