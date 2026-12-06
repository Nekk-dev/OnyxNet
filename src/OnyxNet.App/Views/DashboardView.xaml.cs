using System.Windows.Controls;
using System.Windows.Input;
using OnyxNet.App.ViewModels;

namespace OnyxNet.App.Views;

public partial class DashboardView : UserControl
{
    public DashboardView()
    {
        InitializeComponent();
        // Six cards in a row need about 1250 px; below that, two rows of three stay readable.
        SizeChanged += (_, e) => StatsGrid.Columns = e.NewSize.Width < 1250 ? 3 : 6;
    }

    private void OnActivityClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBoxItem { DataContext: ActivityItem item } && DataContext is DashboardViewModel vm)
            vm.OpenActivityCommand.Execute(item);
    }
}
