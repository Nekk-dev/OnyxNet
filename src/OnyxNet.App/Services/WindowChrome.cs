using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace OnyxNet.App.Services;

/// <summary>Keeps the native Windows title bar but switches it to the dark variant (Windows 10 20H1+ / Windows 11).</summary>
public static partial class WindowChrome
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_CAPTION_COLOR = 35; // Windows 11 only
    private const int DWMWA_TEXT_COLOR = 36;

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void ApplyDark(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                var dark = 1;
                DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
                // COLORREF is 0x00BBGGRR. Unsupported on Windows 10: the call just fails and is ignored.
                var caption = 0x00050505;
                DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref caption, sizeof(int));
                var text = 0x00F2F2F2;
                DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref text, sizeof(int));
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                // Title bar simply stays light on very old systems.
            }
        };
    }
}
