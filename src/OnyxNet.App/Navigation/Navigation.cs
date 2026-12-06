using CommunityToolkit.Mvvm.ComponentModel;

namespace OnyxNet.App.Navigation;

public enum PageId
{
    Dashboard,
    Connections,
    NetworkMap,
    PortInspector,
    Devices,
    SecurityCenter,
    P2PTracker,
    TrafficAnalytics,
    NetworkOptimizer,
    Settings,
}

public sealed record NavigationItem(PageId Id, string Title);

/// <summary>Implemented by pages that want to know when they are shown (optionally with a parameter).</summary>
public interface INavigationAware
{
    void OnNavigatedTo(object? parameter);
}

public interface INavigationService
{
    PageId Current { get; }
    object? CurrentParameter { get; }
    event EventHandler? Navigated;
    void NavigateTo(PageId page, object? parameter = null);
}

public sealed class NavigationService : INavigationService
{
    public PageId Current { get; private set; } = PageId.Dashboard;
    public object? CurrentParameter { get; private set; }
    public event EventHandler? Navigated;

    public void NavigateTo(PageId page, object? parameter = null)
    {
        Current = page;
        CurrentParameter = parameter;
        Navigated?.Invoke(this, EventArgs.Empty);
    }
}

public abstract class PageViewModelBase : ObservableObject
{
    public abstract PageId Id { get; }
    public abstract string Title { get; }
    public abstract string Subtitle { get; }
}
