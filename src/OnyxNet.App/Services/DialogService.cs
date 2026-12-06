using System.Windows;
using OnyxNet.App.Views;

namespace OnyxNet.App.Services;

public sealed class DialogService : IDialogService
{
    public bool Confirm(string title, string message, string confirmText, IEnumerable<DialogField>? fields = null, string? command = null)
    {
        var w = new DialogWindow(title, message, fields, confirmText, command) { Owner = Application.Current.MainWindow };
        return w.ShowDialog() == true;
    }

    public void Show(string title, string message, IEnumerable<DialogField>? fields = null)
    {
        var w = new DialogWindow(title, message, fields, null, null) { Owner = Application.Current.MainWindow };
        w.ShowDialog();
    }

    public string? PickExecutable()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Choose a program to track", Filter = "Programs (*.exe)|*.exe", CheckFileExists = true };
        return dlg.ShowDialog(Application.Current.MainWindow) == true ? dlg.FileName : null;
    }

    public string? PickOpenPath(string title, string filter)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true };
        return dlg.ShowDialog(Application.Current.MainWindow) == true ? dlg.FileName : null;
    }

    public string? PickSavePath(string suggestedName, string filter)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { FileName = suggestedName, Filter = filter, OverwritePrompt = true };
        return dlg.ShowDialog(Application.Current.MainWindow) == true ? dlg.FileName : null;
    }
}
