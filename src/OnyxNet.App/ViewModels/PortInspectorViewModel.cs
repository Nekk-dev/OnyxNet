using CommunityToolkit.Mvvm.ComponentModel;
using OnyxNet.App.Navigation;

namespace OnyxNet.App.ViewModels;

public sealed partial class PortInspectorViewModel : PageViewModelBase, INavigationAware
{
    public PortInspectorViewModel(LocalPortsViewModel local, ScannerViewModel scanner, ExposureViewModel exposure)
    {
        Local = local;
        Scanner = scanner;
        Exposure = exposure;
    }

    public override PageId Id => PageId.PortInspector;
    public override string Title => "Port Inspector";
    public override string Subtitle => "Inspect listening ports, network services and authorized network endpoints.";

    public LocalPortsViewModel Local { get; }
    public ScannerViewModel Scanner { get; }
    public ExposureViewModel Exposure { get; }

    [ObservableProperty] private int _selectedTab;

    partial void OnSelectedTabChanged(int value)
    {
        if (value == 1) Scanner.ReloadAdapters();
        if (value == 2) _ = Exposure.RefreshAsync();
    }

    public void OnNavigatedTo(object? parameter)
    {
        if (SelectedTab == 2) _ = Exposure.RefreshAsync();
    }
}
