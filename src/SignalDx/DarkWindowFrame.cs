using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace SignalDx;

/// <summary>
/// Windows 11 draws a light border and caption around WPF windows even when the
/// client area is dark. Match both to the app background so that frame is gone.
/// </summary>
static class DarkWindowFrame
{
    const int DwmwaUseImmersiveDarkMode = 20;
    const int DwmwaWindowCornerPreference = 33;
    const int DwmwaBorderColor = 34;
    const int DwmwaCaptionColor = 35;
    const int DwmwaTextColor = 36;
    const int DwmwcpDoNotRound = 1;

    // COLORREF is 0x00BBGGRR. App background #0B1220, text #E7EEF8.
    const int FrameColor = 0x0020120B;
    const int TextColor = 0x00F8EEE7;

    static readonly ConditionalWeakTable<Window, object> Applied = new();

    public static void Attach(Window window)
    {
        if (!Applied.TryAdd(window, window)) return;
        window.SourceInitialized += (_, _) => Apply(window);
        window.StateChanged += (_, _) => Apply(window);
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
            Apply(window);
    }

    public static void Apply(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        int dark = 1;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

        int square = DwmwcpDoNotRound;
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref square, sizeof(int));

        int frame = FrameColor;
        int text = TextColor;
        _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref frame, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref frame, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref text, sizeof(int));

        // The HWND composition background stays white unless set, and that white
        // shows as a line around the client area.
        var source = HwndSource.FromHwnd(hwnd);
        if (source?.CompositionTarget is not null)
            source.CompositionTarget.BackgroundColor = Color.FromRgb(0x0B, 0x12, 0x20);

        var margins = new Margins { Left = 1, Right = 1, Top = 1, Bottom = 1 };
        _ = DwmExtendFrameIntoClientArea(hwnd, ref margins);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Margins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);
}
