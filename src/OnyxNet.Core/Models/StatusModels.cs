namespace OnyxNet.Core.Models;

public enum AppState
{
    Ready,
    Monitoring,
    Scanning,
    Paused,
    LimitedPermissions,
    Error,
}

public enum PrivilegeLevel
{
    Unknown,
    StandardUser,
    Administrator,
}

public enum EngineState
{
    Stopped,
    Starting,
    Running,
    Paused,
    Faulted,
}
