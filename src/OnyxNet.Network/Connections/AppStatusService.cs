using OnyxNet.Core.Interfaces;
using OnyxNet.Core.Models;

namespace OnyxNet.Network.Connections;

public sealed class AppStatusService : IAppStatusService
{
    private readonly object _gate = new();

    public AppStatusService(PrivilegeLevel privilege, string version)
    {
        Privilege = privilege;
        Version = version;
    }

    public AppState State { get; private set; } = AppState.Ready;
    public string? Detail { get; private set; }
    public PrivilegeLevel Privilege { get; }
    public string Version { get; }
    public EngineState Engine { get; private set; } = EngineState.Stopped;
    public event EventHandler? Changed;

    public void SetState(AppState state, string? detail = null)
    {
        lock (_gate)
        {
            if (State == state && Detail == detail) return;
            State = state;
            Detail = detail;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void SetEngine(EngineState engine)
    {
        lock (_gate)
        {
            if (Engine == engine) return;
            Engine = engine;
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
