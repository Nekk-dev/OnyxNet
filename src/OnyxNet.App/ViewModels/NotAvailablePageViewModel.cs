using OnyxNet.App.Navigation;

namespace OnyxNet.App.ViewModels;

/// <summary>
/// Honest placeholder for pages whose engine is not implemented yet. It states what is planned and in which
/// phase instead of showing invented data.
/// </summary>
public sealed class NotAvailablePageViewModel : PageViewModelBase
{
    public NotAvailablePageViewModel(PageId id, string title, string subtitle, string phase, IReadOnlyList<string> planned, string? note = null)
    {
        Id = id;
        Title = title;
        Subtitle = subtitle;
        Phase = phase;
        Planned = planned;
        Note = note;
    }

    public override PageId Id { get; }
    public override string Title { get; }
    public override string Subtitle { get; }
    public string Phase { get; }
    public IReadOnlyList<string> Planned { get; }
    public string? Note { get; }

    public static IEnumerable<NotAvailablePageViewModel> CreateAll() =>
    [
        new(PageId.NetworkMap, "Network Map", "Visualize devices and observed connections across your network.",
            "Planned for Phase 6",
            ["Live topology centred on this PC", "Gateway, LAN devices and remote endpoints from observed data only",
             "Zoom, pan, node details, filters and pause/resume"],
            "The map will show only what this computer actually observed. Locations and network paths will never be guessed."),
        new(PageId.PortInspector, "Port Inspector", "Inspect listening ports, network services and authorized network endpoints.",
            "Planned for Phase 3",
            ["Local listening TCP ports and bound UDP endpoints", "LAN port scanner limited to private ranges",
             "Exposure overview with firewall rules and interfaces"],
            "Listening TCP ports and UDP endpoints are already visible on the Connections page."),
        new(PageId.Devices, "Devices", "Discover and monitor devices on your local network.",
            "Planned for Phase 3",
            ["Discovery through the neighbour table, ARP cache and IPv6 Neighbor Discovery", "Device history and change events",
             "Trusted devices"]),
        new(PageId.SecurityCenter, "Security Center", "Understand potential security risks and unusual network behavior.",
            "Planned for Phase 5",
            ["Explainable rule-based alerts with LOW / MEDIUM / HIGH risk", "Trusted processes and firewall inspection",
             "No automatic blocking and no malware verdicts"],
            "Trusted processes can already be added from the Connections page."),
        new(PageId.P2PTracker, "P2P Tracker", "Analyze peer-related network activity of selected applications and games.",
            "Planned for Phase 6",
            ["Per-process endpoint monitoring with evidence-based classification and confidence",
             "Local game session history"]),
        new(PageId.TrafficAnalytics, "Traffic Analytics", "Understand how your applications and network interfaces use bandwidth.",
            "Planned for Phase 4",
            ["Adapter throughput measured from Windows interface statistics",
             "Per-application attribution only where a reliable method (ETW) is available",
             "Clear labels for measured, aggregated and estimated data"]),
    ];
}
