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

    /// <summary>Lets the user pick a program file. Returns null when cancelled.</summary>
    string? PickExecutable();

    /// <summary>Lets the user choose where to save a file. Returns null when cancelled.</summary>
    string? PickSavePath(string suggestedName, string filter);

    /// <summary>Lets the user choose an existing file to open. Returns null when cancelled.</summary>
    string? PickOpenPath(string title, string filter);
}

/// <summary>Restarts ONYXNET with administrator rights, only when the user asks for a feature that needs it.</summary>
public interface IElevationService
{
    /// <summary>Starts an elevated copy of this program (Windows shows the UAC prompt) and closes this one. Returns an error text, or null if the new copy was started.</summary>
    string? RestartAsAdministrator();
}

public sealed class ElevationService : IElevationService
{
    public string? RestartAsAdministrator()
    {
        var path = Environment.ProcessPath;
        if (string.IsNullOrEmpty(path)) return "The program path could not be determined.";
        try
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path)
            {
                UseShellExecute = true,
                Verb = "runas",
                WorkingDirectory = System.IO.Path.GetDirectoryName(path) ?? Environment.CurrentDirectory,
            });
            if (p is null) return "Windows did not start the elevated copy.";
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return "The administrator prompt was cancelled. ONYXNET keeps running as a standard user.";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return ex.Message;
        }
        Application.Current.Dispatcher.BeginInvoke(() => Application.Current.Shutdown());
        return null;
    }
}
