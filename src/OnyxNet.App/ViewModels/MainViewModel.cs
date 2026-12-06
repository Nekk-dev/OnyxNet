using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using OnyxNet.App.Navigation;

namespace OnyxNet.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly INavigationService _navigation;
    private readonly IReadOnlyDictionary<PageId, PageViewModelBase> _pages;
    private bool _syncing;

    public MainViewModel(INavigationService navigation, IEnumerable<PageViewModelBase> pages, StatusBarViewModel statusBar, string version)
    {
        _navigation = navigation;
        _pages = pages.ToDictionary(p => p.Id);
        StatusBar = statusBar;
        Version = version;

        // The nine pages of the product specification come first, in its order; the Network Optimizer was added later, before Settings.
        Items = new ObservableCollection<NavigationItem>
        {
            new(PageId.Dashboard, "Dashboard"),
            new(PageId.Connections, "Connections"),
            new(PageId.NetworkMap, "Network Map"),
            new(PageId.PortInspector, "Port Inspector"),
            new(PageId.Devices, "Devices"),
            new(PageId.SecurityCenter, "Security Center"),
            new(PageId.P2PTracker, "P2P Tracker"),
            new(PageId.TrafficAnalytics, "Traffic Analytics"),
            new(PageId.NetworkOptimizer, "Network Optimizer"),
            new(PageId.Settings, "Settings"),
        };

        _navigation.Navigated += (_, _) => ShowCurrent();
        ShowCurrent();
    }

    public ObservableCollection<NavigationItem> Items { get; }
    public StatusBarViewModel StatusBar { get; }
    public string Version { get; }

    [ObservableProperty] private NavigationItem? _selectedItem;
    [ObservableProperty] private PageViewModelBase? _currentPage;

    partial void OnSelectedItemChanged(NavigationItem? value)
    {
        if (_syncing || value is null) return;
        _navigation.NavigateTo(value.Id);
    }

    private void ShowCurrent()
    {
        _syncing = true;
        try
        {
            SelectedItem = Items.First(i => i.Id == _navigation.Current);
            CurrentPage = _pages[_navigation.Current];
        }
        finally { _syncing = false; }

        (CurrentPage as INavigationAware)?.OnNavigatedTo(_navigation.CurrentParameter);
    }
}
