using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using OnyxNet.App.ViewModels;

namespace OnyxNet.App.Views;

public partial class PortInspectorView : UserControl
{
    public PortInspectorView() => InitializeComponent();

    private void OnResultActionsClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: PortResultRow row } button) ShowMenu(row, button);
    }

    private void OnResultsRightClick(object sender, MouseButtonEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d is not null; d = VisualTreeHelper.GetParent(d))
        {
            if (d is DataGridRow { DataContext: PortResultRow row } r)
            {
                r.IsSelected = true;
                ShowMenu(row, r);
                e.Handled = true;
                return;
            }
        }
    }

    private void ShowMenu(PortResultRow row, FrameworkElement target)
    {
        if (DataContext is not PortInspectorViewModel vm) return;
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom };
        foreach (var action in vm.Scanner.ActionsFor(row))
        {
            if (action is null) { menu.Items.Add(new Separator()); continue; }
            var item = new MenuItem { Header = action.Header };
            var run = action.Run;
            item.Click += async (_, _) => await run();
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }
}
