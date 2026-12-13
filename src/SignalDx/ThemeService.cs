using System.Windows;
using System.Windows.Media;
using SignalDx.Services;

namespace SignalDx;

/// <summary>
/// Applies Dark (default) or Light chrome.
/// WPF freezes the brushes loaded from App.xaml, so a theme change replaces each
/// frozen brush. DynamicResource consumers pick up the replacement. Unfrozen
/// brushes are recolored in place so existing bindings keep updating.
/// Decode highlight colors stay distinct in both themes.
/// </summary>
static class ThemeService
{
    public const string Dark = "Dark";
    public const string Light = "Light";

    public static event Action? Changed;

    public static bool IsLight { get; private set; }

    static readonly Dictionary<string, Color> DarkColors = new(StringComparer.Ordinal)
    {
        ["BgBrush"] = Rgb(0x0B, 0x12, 0x20),
        ["PanelBrush"] = Rgb(0x12, 0x1A, 0x2B),
        ["PanelAltBrush"] = Rgb(0x18, 0x23, 0x38),
        ["BorderBrush"] = Rgb(0x1E, 0x2C, 0x44),
        ["TextBrush"] = Rgb(0xE7, 0xEE, 0xF8),
        ["MutedBrush"] = Rgb(0x8F, 0xA3, 0xBF),
        ["AccentBrush"] = Rgb(0x3F, 0xC0, 0xE0),
        ["WarnBrush"] = Rgb(0xE0, 0x6C, 0x3F),
        ["CqBrush"] = Rgb(0xF0, 0xC1, 0x4A),
        ["WorkingCallBrush"] = Rgb(0xFF, 0xD4, 0x00),
        ["GoodBrush"] = Rgb(0x4F, 0xCF, 0x8A),
        ["FieldBrush"] = Rgb(0x0E, 0x16, 0x26),
        ["FocusBorderBrush"] = Rgb(0x1A, 0x6F, 0x86),
        ["ComboHoverBorderBrush"] = Rgb(0x2A, 0x3A, 0x55),
        ["HoverBrush"] = Rgb(0x14, 0x34, 0x47),
        ["SelectedBrush"] = Rgb(0x1A, 0x52, 0x70),
        ["WhiteTextBrush"] = Rgb(0xFF, 0xFF, 0xFF),
        ["HoverTextBrush"] = Rgb(0xE7, 0xEE, 0xF8),
        ["ButtonBrush"] = Rgb(0x1C, 0x2A, 0x44),
        ["ButtonHoverBrush"] = Rgb(0x27, 0x40, 0x66),
        ["TabSelectedBrush"] = Rgb(0x1C, 0x2A, 0x44),
        ["ScrollThumbBrush"] = Rgb(0x2A, 0x3A, 0x55),
        ["TxButtonBrush"] = Rgb(0x3A, 0x24, 0x18),
        ["TxButtonHoverBrush"] = Rgb(0x4A, 0x30, 0x20),
        ["TxOnBrush"] = Rgb(0x8B, 0x1E, 0x1E),
        ["TxOnHoverBrush"] = Rgb(0xA8, 0x28, 0x28),
        ["DangerBrush"] = Rgb(0xFF, 0x45, 0x45),
        ["TxOnTextBrush"] = Rgb(0xFF, 0xEC, 0xEC),
        ["AccentHoverBrush"] = Rgb(0x1A, 0x52, 0x68),
        ["WantedRowBrush"] = Rgb(0x4A, 0x12, 0x12),
        ["CqRowBrush"] = Rgb(0x33, 0x28, 0x0A),
        ["ChromeBrush"] = Rgb(0x05, 0x08, 0x0F),
        ["ScaleMutedBrush"] = Rgb(0x6F, 0x86, 0xA8),
        ["UpdateButtonBrush"] = Rgb(0x1F, 0x5E, 0x38),
        ["UpdateBorderBrush"] = Rgb(0x3F, 0xB9, 0x50),
        ["ToMeBrush"] = Rgb(0xFF, 0xD4, 0x00),
        ["TxRowBrush"] = Rgb(0x4F, 0xCF, 0x8A),
        ["WorkedCallBrush"] = Rgb(0x6B, 0x7C, 0x92),
        ["WantedTextBrush"] = Rgb(0xFF, 0x45, 0x45),
        ["ScaleBgBrush"] = Rgb(0x0A, 0x12, 0x20),
        ["ScaleTickBrush"] = Rgb(0xC8, 0xD6, 0xE8),
        ["PlotBgBrush"] = Rgb(0x08, 0x10, 0x1C),
        ["RxLowBrush"] = Rgb(0xE3, 0xB3, 0x41),
        ["RxHotBrush"] = Rgb(0xE0, 0x4F, 0x3F)
    };

    static readonly Dictionary<string, Color> LightColors = new(StringComparer.Ordinal)
    {
        ["BgBrush"] = Rgb(0xF3, 0xF6, 0xFA),
        ["PanelBrush"] = Rgb(0xFF, 0xFF, 0xFF),
        ["PanelAltBrush"] = Rgb(0xEE, 0xF3, 0xF8),
        ["BorderBrush"] = Rgb(0xC3, 0xCE, 0xDC),
        ["TextBrush"] = Rgb(0x11, 0x11, 0x11),
        ["MutedBrush"] = Rgb(0x3A, 0x47, 0x58),
        ["AccentBrush"] = Rgb(0x0C, 0x6F, 0x8A),
        ["WarnBrush"] = Rgb(0xB8, 0x4A, 0x16),
        ["CqBrush"] = Rgb(0x8A, 0x68, 0x00),
        ["WorkingCallBrush"] = Rgb(0x8A, 0x68, 0x00),
        ["GoodBrush"] = Rgb(0x1A, 0x7A, 0x42),
        ["FieldBrush"] = Rgb(0xFF, 0xFF, 0xFF),
        ["FocusBorderBrush"] = Rgb(0x0C, 0x6F, 0x8A),
        ["ComboHoverBorderBrush"] = Rgb(0x8A, 0x9C, 0xB0),
        ["HoverBrush"] = Rgb(0xD6, 0xE7, 0xF0),
        ["SelectedBrush"] = Rgb(0x1F, 0x6F, 0x8B),
        ["WhiteTextBrush"] = Rgb(0xFF, 0xFF, 0xFF),
        ["HoverTextBrush"] = Rgb(0x11, 0x11, 0x11),
        ["ButtonBrush"] = Rgb(0xE4, 0xEB, 0xF3),
        ["ButtonHoverBrush"] = Rgb(0xD2, 0xDD, 0xE9),
        ["TabSelectedBrush"] = Rgb(0xD6, 0xE4, 0xF0),
        ["ScrollThumbBrush"] = Rgb(0x9A, 0xAB, 0xBE),
        ["TxButtonBrush"] = Rgb(0xF6, 0xE4, 0xD8),
        ["TxButtonHoverBrush"] = Rgb(0xEF, 0xD4, 0xC2),
        ["TxOnBrush"] = Rgb(0x8B, 0x1E, 0x1E),
        ["TxOnHoverBrush"] = Rgb(0xA8, 0x28, 0x28),
        ["DangerBrush"] = Rgb(0xC6, 0x28, 0x28),
        ["TxOnTextBrush"] = Rgb(0xFF, 0xEC, 0xEC),
        ["AccentHoverBrush"] = Rgb(0xC5, 0xE4, 0xEE),
        ["WantedRowBrush"] = Rgb(0xF8, 0xD4, 0xD4),
        ["CqRowBrush"] = Rgb(0xFF, 0xF1, 0xC2),
        ["ChromeBrush"] = Rgb(0xE7, 0xED, 0xF4),
        ["ScaleMutedBrush"] = Rgb(0x4E, 0x5E, 0x72),
        ["UpdateButtonBrush"] = Rgb(0x1F, 0x5E, 0x38),
        ["UpdateBorderBrush"] = Rgb(0x2E, 0x8B, 0x4A),
        ["ToMeBrush"] = Rgb(0x8A, 0x68, 0x00),
        ["TxRowBrush"] = Rgb(0x14, 0x6B, 0x38),
        ["WorkedCallBrush"] = Rgb(0x5A, 0x6A, 0x7C),
        ["WantedTextBrush"] = Rgb(0xB4, 0x23, 0x18),
        ["ScaleBgBrush"] = Rgb(0xE7, 0xED, 0xF4),
        ["ScaleTickBrush"] = Rgb(0x2A, 0x3A, 0x4C),
        ["PlotBgBrush"] = Rgb(0x08, 0x10, 0x1C),
        ["RxLowBrush"] = Rgb(0x9A, 0x6B, 0x00),
        ["RxHotBrush"] = Rgb(0xC6, 0x28, 0x28)
    };

    public static string Normalize(string? theme) =>
        string.Equals(theme, Light, StringComparison.OrdinalIgnoreCase) ? Light : Dark;

    public static void ApplySaved()
    {
        try
        {
            Apply(new SettingsStore().Load().UiTheme);
        }
        catch
        {
            Apply(Dark);
        }
    }

    public static void Apply(string? theme)
    {
        string name = Normalize(theme);
        IsLight = name == Light;
        var colors = IsLight ? LightColors : DarkColors;
        var app = Application.Current;
        if (app is null) return;

        foreach (var (key, color) in colors)
        {
            if (app.Resources[key] is SolidColorBrush brush)
            {
                if (brush.IsFrozen)
                    app.Resources[key] = new SolidColorBrush(color);
                else
                    brush.Color = color;
            }
            else
            {
                app.Resources[key] = new SolidColorBrush(color);
            }
        }

        DarkWindowFrame.ApplyAll();
        Changed?.Invoke();
    }

    public static Color ColorOf(string key, Color fallback)
    {
        if (Application.Current?.Resources[key] is SolidColorBrush brush)
            return brush.Color;
        return fallback;
    }

    static Color Rgb(byte r, byte g, byte b) => Color.FromRgb(r, g, b);
}
