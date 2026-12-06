using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OnyxNet.App.Navigation;
using OnyxNet.App.Services;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;
using OnyxNet.Network.Optimizer;

namespace OnyxNet.App.ViewModels;

public sealed record LatencyRowViewModel(
    string Target, string Sent, string Min, string Avg, string Max, string Jitter, string Loss, bool HasLoss, string Change);

public sealed record DnsRowViewModel(string Server, string Answered, string Median, bool IsCurrent, bool IsFastest);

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
    public bool CanApply => Info.Status == TweakStatus.Available || (Info.Id == NetworkTweakService.DnsId && Info.Status is TweakStatus.AlreadyOptimal or TweakStatus.Applied);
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
    private readonly INetworkTweaks _tweaks;
    private readonly IAppStatusService _status;
    private readonly IUiDispatcher _ui;
    private readonly IDialogService _dialogs;
    private readonly IElevationService _elevation;
    private CancellationTokenSource? _testCts;
    private DiagnosticsReport? _previous;
    private DiagnosticsReport? _latest;

    public NetworkOptimizerViewModel(INetworkDiagnostics diagnostics, INetworkTweaks tweaks, IAppStatusService status,
        IUiDispatcher ui, IDialogService dialogs, IElevationService elevation)
    {
        _diagnostics = diagnostics;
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
    public ObservableCollection<TweakCardViewModel> Tweaks { get; } = [];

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

    partial void OnIsTestingChanged(bool value) { RunTestCommand.NotifyCanExecuteChanged(); CancelTestCommand.NotifyCanExecuteChanged(); }
    partial void OnIsBusyChanged(bool value) => RefreshCommands();
    partial void OnCanChangeChanged(bool value) => RefreshCommands();

    public void OnNavigatedTo(object? parameter)
    {
        UpdatePrivilege();
        _ = ReloadTweaksAsync();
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
        finally
        {
            IsTesting = false;
            TestProgress = "";
            _testCts?.Dispose();
            _testCts = null;
        }
    }

    [RelayCommand(CanExecute = nameof(IsTesting))]
    private void CancelTest() => _testCts?.Cancel();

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
                foreach (var info in list)
                {
                    var card = new TweakCardViewModel(info, this);
                    if (previousOptions.TryGetValue(info.Id, out var p))
                    {
                        card.SelectedOption = card.Options.FirstOrDefault(o => o.Value == p.Value) ?? card.SelectedOption;
                        card.Hint = p.Hint;
                    }
                    Tweaks.Add(card);
                }
                HasApplied = Tweaks.Any(t => t.IsApplied);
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
        fields.Add(new DialogField("Undo", card.IsAction ? "Nothing to undo" : "ONYXNET saves the original value first. Use Restore on this card to put it back."));
        if (card.RequiresRestart) fields.Add(new DialogField("Takes effect", "After the adapter is disabled and enabled again, or after a restart"));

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
    partial void OnHasAppliedChanged(bool value) => RestoreAllCommand.NotifyCanExecuteChanged();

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
    }

    [RelayCommand]
    private void RestartAsAdministrator()
    {
        if (!_dialogs.Confirm("Restart as administrator?",
                "Changing network settings needs administrator rights. ONYXNET will close and start again with them after you confirm the Windows prompt. Nothing is changed by the restart itself.",
                "Restart as administrator")) return;
        if (_elevation.RestartAsAdministrator() is { } error) _dialogs.Show("Could not restart", error);
    }
}
