using System.Windows;
using OnyxNet.App.Services;

namespace OnyxNet.App.Views;

/// <summary>Dark modal used for confirmations (e.g. firewall changes) and read-only detail views.</summary>
public partial class DialogWindow : Window
{
    public DialogWindow(string title, string message, IEnumerable<DialogField>? fields, string? confirmText, string? command)
    {
        InitializeComponent();
        WindowChrome.ApplyDark(this);
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        MessageText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        FieldList.ItemsSource = fields?.ToList();
        if (!string.IsNullOrEmpty(command))
        {
            CommandText.Text = command;
            CommandBox.Visibility = Visibility.Visible;
        }

        if (confirmText is null)
        {
            // Informational dialog: a single Close button.
            CancelButton.Visibility = Visibility.Collapsed;
            ConfirmButton.Content = "Close";
        }
        else
        {
            ConfirmButton.Content = confirmText;
        }
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
