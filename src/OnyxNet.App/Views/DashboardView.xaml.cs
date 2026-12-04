using System.Windows.Controls;
using System.Windows.Input;
using OnyxNet.App.ViewModels;

namespace OnyxNet.App.Views;

public partial class DashboardView : UserControl
{
    public DashboardView() => InitializeComponent();

    private void OnActivityClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: ActivityItem item } && DataContext is DashboardViewModel vm)
            vm.OpenActivityCommand.Execute(item);
    }
}
