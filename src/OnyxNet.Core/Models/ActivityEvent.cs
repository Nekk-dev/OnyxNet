namespace OnyxNet.Core.Models;

public enum ActivityKind
{
    ConnectionEstablished,
    ListeningPortDetected,
    ProcessStartedNetworkActivity,
    EngineStateChanged,
}

/// <summary>Entry in the recent activity feed. <see cref="ConnectionKey"/> lets the UI open the related detail page.</summary>
public sealed record ActivityEvent(
    DateTimeOffset Timestamp,
    ActivityKind Kind,
    string Description,
    string? ConnectionKey = null);
