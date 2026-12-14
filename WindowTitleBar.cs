using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LandingRecorder;

/// <summary>
/// Colors the native caption bar of every window to match the app's dark blue theme, via DWM window attributes.
/// Windows 11 takes the exact caption/text/border colors; Windows 10 only knows the dark mode flag (a plain dark
/// caption). Failures are ignored: the bar then just stays the system default.
/// </summary>
internal static class WindowTitleBar
{
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaBorderColor = 34;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    // COLORREF is 0x00BBGGRR.
    private const int CaptionColor = 0x3b2211; // #11223b, the status pills' background
    private const int TextColor = 0xfff4ea;    // #eaf4ff
    private const int BorderColor = 0x50311f;  // #1f3150, the panels' border

    /// <summary>Applies the theme to every window the app opens (call once at startup).</summary>
    public static void ApplyToAllWindows()
    {
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent,
            new RoutedEventHandler((sender, _) => Apply((Window)sender)));
    }

    private static void Apply(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            return;
        }

        int on = 1;
        if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref on, sizeof(int)) != 0)
        {
            DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref on, sizeof(int));
        }

        int caption = CaptionColor, text = TextColor, border = BorderColor;
        DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref caption, sizeof(int));
        DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref text, sizeof(int));
        DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref border, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
