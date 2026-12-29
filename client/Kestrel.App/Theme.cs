using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Kestrel.App;

/// <summary>Window helpers for the dark theme.</summary>
public static class Theme
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Ask Windows to draw the title bar in dark mode.</summary>
    public static void UseDarkTitleBar(Window window)
    {
        window.SourceInitialized += (_, _) =>
        {
            try
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd == IntPtr.Zero) return;
                int on = 1;
                // 20 is the current attribute, 19 is the older Windows 10 name.
                if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0)
                    DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int));
            }
            catch
            {
                // The normal title bar stays if the system does not support it.
            }
        };
    }
}
