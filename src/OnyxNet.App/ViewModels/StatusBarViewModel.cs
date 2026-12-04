using CommunityToolkit.Mvvm.ComponentModel;
using OnyxNet.App.Services;
using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.App.ViewModels;

/// <summary>Reflects <see cref="IAppStatusService"/>; nothing here is decorative.</summary>
public sealed partial class StatusBarViewModel : ObservableObject
{
    private readonly IAppStatusService _status;
    private readonly IUiDispatcher _ui;

    public StatusBarViewModel(IAppStatusService status, IUiDispatcher ui)
    {
        _status = status;
        _ui = ui;
        _status.Changed += (_, _) => _ui.Post(Refresh);
        Refresh();
    }

    [ObservableProperty] private string _stateText = "Ready";
    [ObservableProperty] private string? _stateDetail;
    [ObservableProperty] private string _stateLevel = "neutral"; // neutral | ok | warn | error
    [ObservableProperty] private string _privilegeText = "";
    [ObservableProperty] private string _versionText = "";
    [ObservableProperty] private string _engineText = "";

    private void Refresh()
    {
        (StateText, StateLevel) = _status.State switch
        {
            AppState.Ready => ("Ready", "neutral"),
            AppState.Monitoring => ("Monitoring", "ok"),
            AppState.Scanning => ("Scanning", "ok"),
            AppState.Paused => ("Paused", "warn"),
            AppState.LimitedPermissions => ("Limited permissions", "warn"),
            AppState.Error => ("Error", "error"),
            _ => ("Ready", "neutral"),
        };
        StateDetail = _status.Detail;

        PrivilegeText = _status.Privilege switch
        {
            PrivilegeLevel.Administrator => "Administrator",
            PrivilegeLevel.StandardUser => "Standard user",
            _ => "Privilege unknown",
        };
        VersionText = $"v{_status.Version}";
        EngineText = "Network engine: " + _status.Engine switch
        {
            EngineState.Running => "Running",
            EngineState.Starting => "Starting",
            EngineState.Paused => "Paused",
            EngineState.Faulted => "Faulted",
            _ => "Stopped",
        };
    }
}
