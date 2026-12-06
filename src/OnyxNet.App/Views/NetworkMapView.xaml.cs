using System.Windows;
using System.Windows.Controls;
using OnyxNet.App.ViewModels;

namespace OnyxNet.App.Views;

public partial class NetworkMapView : UserControl
{
    public NetworkMapView()
    {
        InitializeComponent();
        // The map is only rebuilt while this page is visible.
        IsVisibleChanged += (_, e) => (DataContext as NetworkMapViewModel)?.SetActive((bool)e.NewValue);
        DataContextChanged += (_, _) => { if (IsVisible) (DataContext as NetworkMapViewModel)?.SetActive(true); };
    }

    private void OnZoomIn(object sender, RoutedEventArgs e) => Map.ZoomIn();
    private void OnZoomOut(object sender, RoutedEventArgs e) => Map.ZoomOut();
    private void OnFit(object sender, RoutedEventArgs e) => Map.FitToView();
}
