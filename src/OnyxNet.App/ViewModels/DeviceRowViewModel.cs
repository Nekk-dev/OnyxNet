using CommunityToolkit.Mvvm.ComponentModel;
using OnyxNet.Core.Models;

namespace OnyxNet.App.ViewModels;

public sealed class DeviceRowViewModel : ObservableObject
{
    public DeviceRowViewModel(DeviceSnapshot s) => Snapshot = s;

    public DeviceSnapshot Snapshot { get; private set; }
    public string Key => Snapshot.MacAddress;

    public string Name => !string.IsNullOrWhiteSpace(Snapshot.Hostname) ? Snapshot.Hostname! + (Snapshot.IsThisComputer ? " (this computer)" : "") : "—";
    public string Ip => Snapshot.PrimaryAddress ?? "—";
    public string Mac => Snapshot.MacAddress;
    public string Vendor => Snapshot.Vendor ?? (Snapshot.RandomizedMac ? "Private address" : "Unknown");
    public string Type => Snapshot.Type == DeviceType.Unknown ? "Unknown" : Snapshot.Type.ToString();
    public string Status => Snapshot.Status switch
    {
        DeviceStatus.Online => "Online",
        DeviceStatus.RecentlySeen => "Recently seen",
        _ => "Not visible",
    };
    public string StatusLevel => Snapshot.Status switch { DeviceStatus.Online => "ok", DeviceStatus.RecentlySeen => "warn", _ => "off" };
    public DateTimeOffset FirstSeen => Snapshot.FirstSeen;
    public DateTimeOffset LastSeen => Snapshot.LastSeen;
    public string FirstSeenText => Snapshot.FirstSeen.ToString("yyyy-MM-dd HH:mm");
    public string LastSeenText => Snapshot.Status == DeviceStatus.Online && Snapshot.IsThisComputer ? "Now" : Snapshot.LastSeen.ToString("yyyy-MM-dd HH:mm:ss");
    public string TrustedText => Snapshot.IsTrusted ? "Trusted" : "";
    public bool IsTrusted => Snapshot.IsTrusted;
    public string AllAddresses => string.Join(", ", Snapshot.Addresses);

    public string VendorNote => Snapshot.Vendor is not null ? "From the local IEEE vendor list."
        : Snapshot.RandomizedMac ? "This MAC address is locally administered (randomized or private), so it does not identify a manufacturer."
        : "Vendor not known. Install the IEEE oui.csv list in the data folder to look it up.";

    public string TypeNote => Snapshot.TypeBasis is not null ? $"Basis: {Snapshot.TypeBasis}."
        : "ONYXNET does not guess device types without evidence.";

    public void Update(DeviceSnapshot s)
    {
        Snapshot = s;
        OnPropertyChanged(string.Empty);
    }
}
