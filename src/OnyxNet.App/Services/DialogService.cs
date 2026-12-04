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
}
