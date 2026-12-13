using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace SignalDx;

/// <summary>
/// Windows 11 draws a caption/border around WPF windows. Match both to the current
/// app background so the frame follows Dark or Light.
/// </summary>
static class DarkWindowFrame
{
    const int DwmwaUseImmersiveDarkMode = 20;
    const int DwmwaWindowCornerPreference = 33;
    const int DwmwaBorderColor = 34;
    const int DwmwaCaptionColor = 35;
    const int DwmwaTextColor = 36;
    const int DwmwcpDoNotRound = 1;

    static readonly ConditionalWeakTable<Window, object> Applied = new();
    static readonly List<WeakReference<Window>> Windows = [];

    public static void Attach(Window window)
    {
        if (!Applied.TryAdd(window, window)) return;
        Windows.Add(new WeakReference<Window>(window));
        window.SourceInitialized += (_, _) => Apply(window);
        window.StateChanged += (_, _) => Apply(window);
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero)
            Apply(window);
    }

    public static void ApplyAll()
    {
        for (int i = Windows.Count - 1; i >= 0; i--)
        {
            if (!Windows[i].TryGetTarget(out var window))
            {
                Windows.RemoveAt(i);
                continue;
            }
            Apply(window);
        }
    }

    public static void Apply(Window window)
    {
        if (!window.Dispatcher.CheckAccess())
        {
            window.Dispatcher.BeginInvoke(() => Apply(window));
            return;
        }

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;

        int dark = ThemeService.IsLight ? 0 : 1;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));

        int square = DwmwcpDoNotRound;
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref square, sizeof(int));

        Color bg = ThemeService.ColorOf("BgBrush", Color.FromRgb(0x0B, 0x12, 0x20));
        Color text = ThemeService.ColorOf("TextBrush", Color.FromRgb(0xE7, 0xEE, 0xF8));
        int frame = ToColorRef(bg);
        int captionText = ToColorRef(text);
        _ = DwmSetWindowAttribute(hwnd, DwmwaBorderColor, ref frame, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref frame, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref captionText, sizeof(int));

        var source = HwndSource.FromHwnd(hwnd);
        if (source?.CompositionTarget is not null)
            source.CompositionTarget.BackgroundColor = bg;
    }

    static int ToColorRef(Color c) => c.R | (c.G << 8) | (c.B << 16);

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
