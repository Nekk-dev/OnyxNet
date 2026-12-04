using OnyxNet.Core.Models;

namespace OnyxNet.Core.Common;

public enum EndpointScope
{
    Any,
    /// <summary>Remote endpoint is on this machine or a private/link-local network.</summary>
    LocalOnly,
    /// <summary>Remote endpoint is a public (routable) address.</summary>
    ExternalOnly,
}

/// <summary>User-selected criteria for the Connections table. All criteria are combined with AND.</summary>
public sealed class ConnectionFilter
{
    public string ProcessText { get; set; } = "";
    public string IpText { get; set; } = "";
    public string PortText { get; set; } = "";
    public TransportProtocol? Protocol { get; set; }
    public TcpConnectionState? State { get; set; }
    /// <summary>Exact process name, as listed in the application drop-down. Null = all.</summary>
    public string? Application { get; set; }
    public EndpointScope Scope { get; set; } = EndpointScope.Any;

    public bool IsEmpty =>
        string.IsNullOrWhiteSpace(ProcessText) && string.IsNullOrWhiteSpace(IpText) &&
        string.IsNullOrWhiteSpace(PortText) && Protocol is null && State is null &&
        Application is null && Scope == EndpointScope.Any;

    public bool Matches(ConnectionEntry e)
    {
        var c = e.Connection;

        if (Protocol is { } p && c.Protocol != p) return false;
        if (State is { } s && c.State != s) return false;
        if (Application is { } app && !string.Equals(e.Process.Name, app, StringComparison.OrdinalIgnoreCase)) return false;

        if (!string.IsNullOrWhiteSpace(ProcessText))
        {
            var t = ProcessText.Trim();
            var pidMatch = int.TryParse(t, out var pid) && pid == c.ProcessId;
            if (!pidMatch &&
                !e.Process.Name.Contains(t, StringComparison.OrdinalIgnoreCase) &&
                !(e.Process.ExecutablePath?.Contains(t, StringComparison.OrdinalIgnoreCase) ?? false))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(IpText))
        {
            var t = IpText.Trim();
            var local = c.LocalAddress.ToString();
            var remote = c.RemoteAddress?.ToString() ?? "";
            if (!local.Contains(t, StringComparison.OrdinalIgnoreCase) &&
                !remote.Contains(t, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (!string.IsNullOrWhiteSpace(PortText))
        {
            var t = PortText.Trim();
            if (!c.LocalPort.ToString().Contains(t, StringComparison.Ordinal) &&
                !(c.RemoteAddress is not null && c.RemotePort.ToString().Contains(t, StringComparison.Ordinal)))
                return false;
        }

        switch (Scope)
        {
            case EndpointScope.LocalOnly:
                // Entries without a remote peer (listeners, UDP endpoints) are local by definition.
                if (c.RemoteAddress is not null && !IpClassifier.IsLocalOrPrivate(c.RemoteAddress)) return false;
                break;
            case EndpointScope.ExternalOnly:
                if (c.RemoteAddress is null || IpClassifier.IsLocalOrPrivate(c.RemoteAddress)) return false;
                break;
        }

        return true;
    }
}
