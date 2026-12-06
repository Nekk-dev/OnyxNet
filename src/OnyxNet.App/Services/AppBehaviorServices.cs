using System.IO;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Serilog.Core;
using Serilog.Events;

namespace OnyxNet.App.Services;

/// <summary>Starts ONYXNET when the user signs in to Windows, through the per-user Run key. No administrator rights and no service.</summary>
public interface IStartupRegistration
{
    bool IsEnabled();
    /// <summary>Returns an error text, or null on success.</summary>
    string? SetEnabled(bool enabled);
}

public sealed class StartupRegistration : IStartupRegistration
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "ONYXNET";

    public bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            return key?.GetValue(ValueName) is string s && !string.IsNullOrWhiteSpace(s);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return false; }
    }

    public string? SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(KeyPath, writable: true);
            if (enabled)
            {
                var path = Environment.ProcessPath;
                if (string.IsNullOrEmpty(path)) return "The program path could not be determined.";
                key.SetValue(ValueName, $"\"{path}\"", RegistryValueKind.String);
            }
            else key.DeleteValue(ValueName, throwOnMissingValue: false);
            return null;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { return ex.Message; }
    }
}

/// <summary>Scales the whole window content (Settings → Appearance → Interface size).</summary>
public interface IAppearanceService
{
    int ScalePercent { get; }
    void SetScale(int percent);
    void Attach(Window window);
}

public sealed class AppearanceService : IAppearanceService
{
    public static readonly int[] Allowed = [90, 100, 110, 125, 150];
    private Window? _window;

    public int ScalePercent { get; private set; } = 100;

    public void SetScale(int percent)
    {
        ScalePercent = Allowed.Contains(percent) ? percent : 100;
        Apply();
    }

    public void Attach(Window window)
    {
        _window = window;
        Apply();
    }

    private void Apply()
    {
        if (_window?.Content is not FrameworkElement root) return;
        var s = ScalePercent / 100.0;
        root.LayoutTransform = s == 1.0 ? Transform.Identity : new ScaleTransform(s, s);
    }
}

/// <summary>Debug logging switch: Information by default, Debug when the user turns it on in Advanced settings.</summary>
public static class LogControl
{
    public static readonly LoggingLevelSwitch Level = new(LogEventLevel.Information);

    public static void SetDebug(bool on) => Level.MinimumLevel = on ? LogEventLevel.Debug : LogEventLevel.Information;
}
