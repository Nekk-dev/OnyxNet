using System.Windows;
using System.Windows.Threading;

namespace OnyxNet.App.Services;

/// <summary>Marshals work from background services onto the UI thread.</summary>
public interface IUiDispatcher
{
    void Post(Action action);
}

public sealed class UiDispatcher : IUiDispatcher
{
    private Dispatcher Dispatcher => Application.Current.Dispatcher;

    public void Post(Action action)
    {
        var d = Application.Current?.Dispatcher;
        if (d is null || d.HasShutdownStarted) return;
        if (d.CheckAccess()) action();
        else d.BeginInvoke(action, DispatcherPriority.Background);
    }
}

public sealed record DialogField(string Label, string Value);

public interface IDialogService
{
    /// <summary>Modal confirmation. Returns true only if the user explicitly presses the confirm button.</summary>
    bool Confirm(string title, string message, string confirmText, IEnumerable<DialogField>? fields = null, string? command = null);

    void Show(string title, string message, IEnumerable<DialogField>? fields = null);
}
