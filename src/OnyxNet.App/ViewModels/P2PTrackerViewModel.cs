using System.IO;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OnyxNet.App.Navigation;
using OnyxNet.App.Services;
using OnyxNet.Core.Common;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;
using OnyxNet.P2P;

namespace OnyxNet.App.ViewModels;

public sealed record ProgramChoice(RunningProgram Program)
{
    public string Display => $"{Program.ProcessName}   ·   {Program.ConnectionCount:N0} connection{(Program.ConnectionCount == 1 ? "" : "s")}";
}

public sealed partial class EndpointRowViewModel : ObservableObject
{
    private readonly IPrivacySettings _privacy;
    private P2PEndpoint _endpoint;

    public EndpointRowViewModel(P2PEndpoint e, IPrivacySettings privacy)
    {
        _privacy = privacy;
        _endpoint = e;
        Key = KeyOf(e);
        Apply();
    }

    public static string KeyOf(P2PEndpoint e) => $"{e.Protocol}|{e.RemoteAddress}|{e.RemotePort}";

    public string Key { get; }
    public string RealAddress => _endpoint.RemoteAddress;
    public int ProcessId => _endpoint.ProcessId;

    [ObservableProperty] private string _address = "";
    [ObservableProperty] private int _port;
    [ObservableProperty] private string _protocol = "";
    [ObservableProperty] private string _classText = "";
    [ObservableProperty] private string _confidenceText = "";
    [ObservableProperty] private int _confidence;
    [ObservableProperty] private double _confidenceFraction;
    [ObservableProperty] private string _firstSeen = "";
    [ObservableProperty] private string _duration = "";
    [ObservableProperty] private string _download = "";
    [ObservableProperty] private string _upload = "";
    [ObservableProperty] private long _totalBytes;
    [ObservableProperty] private string _source = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _active;
    [ObservableProperty] private string _reason = "";
    [ObservableProperty] private string _scope = "";
    [ObservableProperty] private bool _isP2P;

    public void Update(P2PEndpoint e)
    {
        _endpoint = e;
        Apply();
    }

    public void Refresh() => Apply();

    private void Apply()
    {
        var e = _endpoint;
        Address = _privacy.Address(e.RemoteAddress);
        Port = e.RemotePort;
        Protocol = e.Protocol.ToString().ToUpperInvariant();
        ClassText = EndpointClassifier.ClassText(e.Classification.Class);
        Confidence = e.Classification.Confidence;
        ConfidenceFraction = e.Classification.Confidence / 100.0;
        ConfidenceText = e.Classification.Class == EndpointClass.Unknown ? "—" : $"{EndpointClassifier.LevelText(e.Classification)} ({e.Classification.Confidence}%)";
        FirstSeen = e.FirstSeen.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture);
        Duration = FormatDuration(e.LastSeen - e.FirstSeen);
        Download = e.HasByteCounts ? ByteFormat.Size(e.BytesDown) : "Needs administrator";
        Upload = e.HasByteCounts ? ByteFormat.Size(e.BytesUp) : "Needs administrator";
        TotalBytes = e.BytesDown + e.BytesUp;
        Source = e.Source switch
        {
            EndpointSource.ConnectionTable => "Connection table",
            EndpointSource.NetworkTrace => "Network trace",
            _ => "Table + trace",
        };
        Active = e.Active;
        Status = e.Active ? "Active" : "Ended";
        Reason = e.Classification.Reason;
        Scope = e.IsLocalNetwork ? "Local network" : "Internet";
        IsP2P = e.Classification.Class == EndpointClass.PossibleDirectP2P;
    }

    public static string FormatDuration(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes:00}m" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes}m {t.Seconds:00}s" : $"{(int)t.TotalSeconds}s";
    }
}

public sealed class SessionRowViewModel
{
    public SessionRowViewModel(P2PSession s) => Session = s;

    public P2PSession Session { get; }
    public string Name => Session.Name;
    public string Started => Session.StartedAt.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
    public string Ended => Session.EndedAt is { } e ? e.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : "Not closed properly";
    public string Duration => Session.EndedAt is null ? "—" : EndpointRowViewModel.FormatDuration(Session.Duration);
    public int Endpoints => Session.EndpointCount;
    public string Protocols => $"TCP {Session.TcpEndpoints:N0} · UDP {Session.UdpEndpoints:N0}";
    public int PossibleP2P => Session.PossibleP2PEndpoints;
    public string Download => Session.HasByteCounts ? ByteFormat.Size(Session.BytesDown) : "Not measured";
    public string Upload => Session.HasByteCounts ? ByteFormat.Size(Session.BytesUp) : "Not measured";
}

public sealed record StoredEndpointRow(string Protocol, string Address, int Port, string ClassText, string Confidence, string Duration, string Download, string Upload);

public sealed partial class P2PTrackerViewModel : PageViewModelBase, INavigationAware
{
    private readonly IP2PTracker _tracker;
    private readonly IGameSessionRepository _repo;
    private readonly IPrivacySettings _privacy;
    private readonly IProcessTrafficMonitor _trace;
    private readonly IAppStatusService _status;
    private readonly IUiDispatcher _ui;
    private readonly IDialogService _dialogs;
    private readonly IElevationService _elevation;
    private readonly Dictionary<string, EndpointRowViewModel> _byKey = new();
    private string? _browsedPath;
    private CancellationTokenSource? _toastCts;

    public P2PTrackerViewModel(IP2PTracker tracker, IGameSessionRepository repo, IPrivacySettings privacy, IProcessTrafficMonitor trace,
        IAppStatusService status, IUiDispatcher ui, IDialogService dialogs, IElevationService elevation)
    {
        _tracker = tracker;
        _repo = repo;
        _privacy = privacy;
        _trace = trace;
        _status = status;
        _ui = ui;
        _dialogs = dialogs;
        _elevation = elevation;

        _tracker.Updated += (_, _) => _ui.Post(Apply);
        _privacy.Changed += (_, _) => _ui.Post(() => { foreach (var r in Endpoints) r.Refresh(); OnPropertyChanged(nameof(Privacy)); });
        RefreshPrograms();
        Apply();
    }

    public override PageId Id => PageId.P2PTracker;
    public override string Title => "P2P Tracker";
    public override string Subtitle => "Analyze peer-related network activity of a program or game, using only what this computer observes.";

    public ObservableCollection<ProgramChoice> Programs { get; } = [];
    public ObservableCollection<EndpointRowViewModel> Endpoints { get; } = [];
    public ObservableCollection<SessionRowViewModel> Sessions { get; } = [];
    public ObservableCollection<StoredEndpointRow> SessionEndpoints { get; } = [];
    public IPrivacySettings Privacy => _privacy;

    [ObservableProperty] private int _selectedTab;
    [ObservableProperty] private ProgramChoice? _selectedProgram;
    [ObservableProperty] private string _manualName = "";
    [ObservableProperty] private bool _isTracking;
    [ObservableProperty] private string _stateText = "Not tracking";
    [ObservableProperty] private string _targetText = "";
    [ObservableProperty] private string _elapsedText = "";
    [ObservableProperty] private string? _notice;
    [ObservableProperty] private string _traceText = "";
    [ObservableProperty] private bool _canElevate;
    [ObservableProperty] private int _endpointCount;
    [ObservableProperty] private int _activeCount;
    [ObservableProperty] private string _protocolText = "—";
    [ObservableProperty] private int _p2pCount;
    [ObservableProperty] private string _downloadText = "—";
    [ObservableProperty] private string _uploadText = "—";
    [ObservableProperty] private EndpointRowViewModel? _selectedEndpoint;
    [ObservableProperty] private SessionRowViewModel? _selectedSession;
    [ObservableProperty] private string? _toast;
    [ObservableProperty] private bool _hasSessions;
    [ObservableProperty] private bool _showEndpointDetail;

    partial void OnSelectedProgramChanged(ProgramChoice? value)
    {
        if (value is not null) { ManualName = value.Program.ProcessName; _browsedPath = value.Program.ExecutablePath; }
    }

    partial void OnManualNameChanged(string value) => StartCommand.NotifyCanExecuteChanged();
    partial void OnIsTrackingChanged(bool value) { StartCommand.NotifyCanExecuteChanged(); StopCommand.NotifyCanExecuteChanged(); }

    partial void OnSelectedTabChanged(int value) => ShowEndpointDetail = value == 0 && SelectedEndpoint is not null;
    partial void OnSelectedEndpointChanged(EndpointRowViewModel? value) => ShowEndpointDetail = SelectedTab == 0 && value is not null;

    partial void OnSelectedSessionChanged(SessionRowViewModel? value) => _ = LoadSessionEndpointsAsync(value);

    public void OnNavigatedTo(object? parameter)
    {
        if (!IsTracking) RefreshPrograms();
        _ = LoadHistoryAsync();
    }

    [RelayCommand]
    private void RefreshPrograms()
    {
        var keep = ManualName;
        Programs.Clear();
        foreach (var p in _tracker.GetRunningPrograms()) Programs.Add(new ProgramChoice(p));
        if (!string.IsNullOrEmpty(keep)) SelectedProgram = Programs.FirstOrDefault(p => string.Equals(p.Program.ProcessName, keep, StringComparison.OrdinalIgnoreCase));
    }

    [RelayCommand]
    private void Browse()
    {
        var path = _dialogs.PickExecutable();
        if (path is null) return;
        SelectedProgram = null;
        _browsedPath = path;
        ManualName = Path.GetFileNameWithoutExtension(path);
    }

    private bool CanStart() => !IsTracking && !string.IsNullOrWhiteSpace(ManualName);

    [RelayCommand(CanExecute = nameof(CanStart))]
    private void Start()
    {
        var name = ManualName.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        string? path = _browsedPath is not null && string.Equals(Path.GetFileNameWithoutExtension(_browsedPath), name, StringComparison.OrdinalIgnoreCase) ? _browsedPath : null;
        _byKey.Clear();
        Endpoints.Clear();
        SelectedEndpoint = null;
        _tracker.Start(new P2PTarget(name, path));
        SelectedTab = 0;
    }

    [RelayCommand(CanExecute = nameof(IsTracking))]
    private async Task StopAsync()
    {
        var s = await _tracker.StopAsync();
        await LoadHistoryAsync();
        if (s is not null)
        {
            ShowToast($"Session saved: {s.EndpointCount:N0} endpoint(s) in {EndpointRowViewModel.FormatDuration(s.Duration)}.");
            SelectedSession = Sessions.FirstOrDefault(r => r.Session.Id == s.Id);
        }
    }

    [RelayCommand]
    private void RestartAsAdministrator()
    {
        if (!_dialogs.Confirm("Restart as administrator?",
                "Windows only gives the network trace to administrators. The trace is what shows UDP peers and byte counts, which most games rely on. " +
                "ONYXNET will close and start again with administrator rights after you confirm the Windows prompt. Any running tracking session is saved first.",
                "Restart as administrator")) return;
        _ = RestartAsync();
    }

    private async Task RestartAsync()
    {
        await _tracker.StopAsync();
        if (_elevation.RestartAsAdministrator() is { } error) _dialogs.Show("Could not restart", error);
    }

    private void Apply()
    {
        var target = _tracker.Target;
        IsTracking = target is not null;
        TargetText = target?.ProcessName ?? "";
        StateText = target is null ? "Not tracking" : _tracker.TargetRunning ? "Tracking" : "Waiting for the program to start";
        ElapsedText = _tracker.StartedAt is { } t ? EndpointRowViewModel.FormatDuration(DateTimeOffset.UtcNow - t) : "";
        Notice = _tracker.Notice;
        CanElevate = _status.Privilege != PrivilegeLevel.Administrator;
        TraceText = _tracker.NetworkTraceAvailable
            ? "Network trace: running. UDP peers and byte counts are available."
            : _status.Privilege == PrivilegeLevel.Administrator
                ? $"Network trace: {_trace.State}{(string.IsNullOrEmpty(_trace.Detail) ? "" : " — " + _trace.Detail)}"
                : "Network trace: permission required (administrator). Only TCP connections are listed.";

        var list = _tracker.Endpoints;
        var seen = new HashSet<string>();
        foreach (var e in list)
        {
            var key = EndpointRowViewModel.KeyOf(e);
            seen.Add(key);
            if (_byKey.TryGetValue(key, out var row)) row.Update(e);
            else { row = new EndpointRowViewModel(e, _privacy); _byKey[key] = row; Endpoints.Add(row); }
        }
        foreach (var gone in _byKey.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            if (ReferenceEquals(SelectedEndpoint, _byKey[gone])) SelectedEndpoint = null;
            Endpoints.Remove(_byKey[gone]);
            _byKey.Remove(gone);
        }

        EndpointCount = list.Count;
        ActiveCount = list.Count(e => e.Active);
        var tcp = list.Count(e => e.Protocol == TransportProtocol.Tcp);
        var udp = list.Count - tcp;
        ProtocolText = list.Count == 0 ? "—" : $"TCP {tcp:N0} · UDP {udp:N0}";
        P2pCount = list.Count(e => e.Classification.Class == EndpointClass.PossibleDirectP2P);
        if (_tracker.NetworkTraceAvailable && IsTracking)
        {
            DownloadText = ByteFormat.Size(list.Sum(e => e.BytesDown));
            UploadText = ByteFormat.Size(list.Sum(e => e.BytesUp));
        }
        else { DownloadText = "—"; UploadText = "—"; }
    }

    private async Task LoadHistoryAsync()
    {
        try
        {
            var all = await _repo.LoadAsync(200);
            _ui.Post(() =>
            {
                var selectedId = SelectedSession?.Session.Id;
                Sessions.Clear();
                foreach (var s in all) Sessions.Add(new SessionRowViewModel(s));
                HasSessions = Sessions.Count > 0;
                if (selectedId is { } id) SelectedSession = Sessions.FirstOrDefault(r => r.Session.Id == id);
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _ui.Post(() => ShowToast("Session history could not be read.")); }
    }

    private async Task LoadSessionEndpointsAsync(SessionRowViewModel? row)
    {
        if (row is null) { SessionEndpoints.Clear(); return; }
        try
        {
            var list = await _repo.LoadEndpointsAsync(row.Session.Id);
            _ui.Post(() =>
            {
                if (!ReferenceEquals(SelectedSession, row)) return;
                SessionEndpoints.Clear();
                foreach (var e in list)
                    SessionEndpoints.Add(new StoredEndpointRow(e.Protocol, _privacy.Address(e.RemoteAddress), e.RemotePort, e.Classification,
                        e.Classification == "Unknown" ? "—" : e.Confidence + "%", EndpointRowViewModel.FormatDuration(e.LastSeen - e.FirstSeen),
                        row.Session.HasByteCounts ? ByteFormat.Size(e.BytesDown) : "Not measured", row.Session.HasByteCounts ? ByteFormat.Size(e.BytesUp) : "Not measured"));
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _ui.Post(() => ShowToast("Session endpoints could not be read.")); }
    }

    [RelayCommand]
    private async Task DeleteSessionAsync()
    {
        if (SelectedSession is not { } s) return;
        if (!_dialogs.Confirm("Delete this session?", "The session and its endpoint list are removed from this computer.", "Delete session",
                [new DialogField("Program", s.Name), new DialogField("Started", s.Started)])) return;
        await _repo.DeleteAsync(s.Session.Id);
        SelectedSession = null;
        await LoadHistoryAsync();
    }

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        if (!_dialogs.Confirm("Delete all game sessions?", "Every saved P2P Tracker session and its endpoint list is removed from this computer. This cannot be undone.", "Delete all")) return;
        await _repo.ClearAsync();
        SelectedSession = null;
        await LoadHistoryAsync();
        ShowToast("Session history deleted");
    }

    [RelayCommand]
    private async Task ExportSessionAsync()
    {
        if (SelectedSession is not { } s) return;
        var path = _dialogs.PickSavePath($"{s.Name}-session-{s.Session.StartedAt.ToLocalTime():yyyyMMdd-HHmm}.csv", "CSV file (*.csv)|*.csv");
        if (path is null) return;
        try
        {
            var rows = await _repo.LoadEndpointsAsync(s.Session.Id);
            var sb = new StringBuilder("Protocol,RemoteAddress,RemotePort,FirstSeen,LastSeen,BytesDown,BytesUp,Classification,Confidence\r\n");
            foreach (var e in rows)
                sb.AppendLine(string.Join(",", e.Protocol, e.RemoteAddress, e.RemotePort,
                    e.FirstSeen.ToString("O", CultureInfo.InvariantCulture), e.LastSeen.ToString("O", CultureInfo.InvariantCulture),
                    s.Session.HasByteCounts ? e.BytesDown : "", s.Session.HasByteCounts ? e.BytesUp : "", e.Classification, e.Confidence));
            await File.WriteAllTextAsync(path, sb.ToString(), new UTF8Encoding(true));
            ShowToast("Session exported");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ShowToast("Could not write the file: " + ex.Message); }
    }

    [RelayCommand]
    private void CopyEndpoint()
    {
        if (SelectedEndpoint is not { } e) return;
        ShowToast(SystemActions.TryCopy($"{e.RealAddress}:{e.Port} ({e.Protocol})") ? "Address copied" : "Clipboard is busy. Try again.");
    }

    private void ShowToast(string text)
    {
        _toastCts?.Cancel();
        _toastCts = new CancellationTokenSource();
        var token = _toastCts.Token;
        Toast = text;
        _ = Task.Delay(TimeSpan.FromSeconds(4), token).ContinueWith(t => { if (!t.IsCanceled) _ui.Post(() => Toast = null); }, TaskScheduler.Default);
    }
}
