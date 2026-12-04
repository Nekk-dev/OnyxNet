using System.Windows;
using OnyxNet.App.Services;
using OnyxNet.App.ViewModels;

namespace OnyxNet.App;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        WindowChrome.ApplyDark(this);
        DataContext = viewModel;
    }
}
