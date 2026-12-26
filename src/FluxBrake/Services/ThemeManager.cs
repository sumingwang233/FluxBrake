using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace FluxBrake.Services;

public static class ThemeManager
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private static readonly Dictionary<string, string> DarkPalette = new()
    {
        ["BgWindowBrush"] = "#1E1E1E",
        ["BgPanelBrush"] = "#252526",
        ["BgInputBrush"] = "#2D2D30",
        ["BgHoverBrush"] = "#38383C",
        ["BgButtonBrush"] = "#333337",
        ["BgPressedBrush"] = "#424246",
        ["BorderBrushTheme"] = "#3E3E42",
        ["BorderHoverBrush"] = "#5A5A62",
        ["TextPrimaryBrush"] = "#F0F0F0",
        ["TextMutedBrush"] = "#A6A6A6",
        ["BannerBgBrush"] = "#1D2C33",
        ["BannerBorderBrush"] = "#2A5769",
        ["BannerTextBrush"] = "#CBEBF5",
        ["BadgeBgBrush"] = "#182A38",
        ["BadgeBorderBrush"] = "#2E668B",
        ["BadgeTextBrush"] = "#B8E3FF",
        ["PreviewBgBrush"] = "#1A252E",
        ["PreviewBorderBrush"] = "#2B4A62",
        ["PreviewTextBrush"] = "#93D5FF",
        ["GridRowBrush"] = "#252526",
        ["GridAltRowBrush"] = "#2A2A2D",
        ["GridHeaderBrush"] = "#2D2D30",
        ["GridSelectedBrush"] = "#1B4659",
        ["GridSelectedTextBrush"] = "#FFFFFF",
        ["GridHoverBrush"] = "#30393E",
        ["GridLineBrush"] = "#333337",
        ["ConsoleBgBrush"] = "#18181A",
        ["TabSelectedBgBrush"] = "#2D2D30",
        ["TabSelectedTextBrush"] = "#FFFFFF",
        ["ProgressTrackBrush"] = "#323236",
        ["CheckboxBoxBorderBrush"] = "#66666C",
        ["ChipBtnBgBrush"] = "#3B3B40"
    };

    private static readonly Dictionary<string, string> LightPalette = new()
    {
        ["BgWindowBrush"] = "#F3F4F6",
        ["BgPanelBrush"] = "#FFFFFF",
        ["BgInputBrush"] = "#FFFFFF",
        ["BgHoverBrush"] = "#E5E7EB",
        ["BgButtonBrush"] = "#F0F2F5",
        ["BgPressedBrush"] = "#DDE1E6",
        ["BorderBrushTheme"] = "#D0D5DD",
        ["BorderHoverBrush"] = "#98A2B3",
        ["TextPrimaryBrush"] = "#181A1F",
        ["TextMutedBrush"] = "#5C6470",
        ["BannerBgBrush"] = "#EAF6FA",
        ["BannerBorderBrush"] = "#A8DBE8",
        ["BannerTextBrush"] = "#124B5E",
        ["BadgeBgBrush"] = "#EAF4FF",
        ["BadgeBorderBrush"] = "#93C5FD",
        ["BadgeTextBrush"] = "#0C4A6E",
        ["PreviewBgBrush"] = "#F0F7FC",
        ["PreviewBorderBrush"] = "#BBD8F0",
        ["PreviewTextBrush"] = "#0C5482",
        ["GridRowBrush"] = "#FFFFFF",
        ["GridAltRowBrush"] = "#F8FAFC",
        ["GridHeaderBrush"] = "#EEF1F5",
        ["GridSelectedBrush"] = "#CDEAF5",
        ["GridSelectedTextBrush"] = "#0C364A",
        ["GridHoverBrush"] = "#EBF5F8",
        ["GridLineBrush"] = "#E4E7EC",
        ["ConsoleBgBrush"] = "#F8F9FA",
        ["TabSelectedBgBrush"] = "#FFFFFF",
        ["TabSelectedTextBrush"] = "#0E7490",
        ["ProgressTrackBrush"] = "#E2E6EC",
        ["CheckboxBoxBorderBrush"] = "#8E96A3",
        ["ChipBtnBgBrush"] = "#E6E9EF"
    };

    public static void ApplyTheme(string themeName, Window? window = null)
    {
        var isLight = string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase);
        var palette = isLight ? LightPalette : DarkPalette;

        if (Application.Current is not null)
        {
            var res = Application.Current.Resources;
            foreach (var (key, hex) in palette)
            {
                var color = (Color)ColorConverter.ConvertFromString(hex);
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                res[key] = brush;
            }
        }

        if (window is not null)
            ApplyTitleBarMode(window, isDark: !isLight);
    }

    public static void ApplyTitleBarMode(Window window, bool isDark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
                return;
            var value = isDark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref value, sizeof(int));
        }
        catch { }
    }
}
