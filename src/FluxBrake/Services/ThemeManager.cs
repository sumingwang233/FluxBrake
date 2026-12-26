using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace FluxBrake.Services;

public static class ThemeManager
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;
    private const int DwmwcpRound = 2;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    private static readonly Dictionary<string, string> DarkPalette = new()
    {
        ["BgWindowBrush"] = "#0E1117",
        ["GlassSurfaceBrush"] = "#BA1A212C",
        ["BgPanelBrush"] = "#941E2530",
        ["BgInputBrush"] = "#B8252E3C",
        ["PopupBgBrush"] = "#F21E2633",
        ["BgHoverBrush"] = "#CC323E50",
        ["BgButtonBrush"] = "#B8283242",
        ["BgPressedBrush"] = "#CC3A475B",
        ["BorderBrushTheme"] = "#33FFFFFF",
        ["BorderHoverBrush"] = "#66FFFFFF",
        ["TextPrimaryBrush"] = "#F4F7FB",
        ["TextMutedBrush"] = "#A8B4C4",
        ["BannerBgBrush"] = "#A813303E",
        ["BannerBorderBrush"] = "#6638BDF8",
        ["BannerTextBrush"] = "#E2F5FF",
        ["BadgeBgBrush"] = "#A813314A",
        ["BadgeBorderBrush"] = "#6638BDF8",
        ["BadgeTextBrush"] = "#CBEAFF",
        ["PreviewBgBrush"] = "#A6112433",
        ["PreviewBorderBrush"] = "#4D5BB5F5",
        ["PreviewTextBrush"] = "#A6DCFF",
        ["GridRowBrush"] = "#521A222D",
        ["GridAltRowBrush"] = "#73222B38",
        ["GridHeaderBrush"] = "#D41F2735",
        ["GridSelectedBrush"] = "#CC1B5470",
        ["GridSelectedTextBrush"] = "#FFFFFF",
        ["GridHoverBrush"] = "#8C2C3D4B",
        ["GridLineBrush"] = "#1FFFFFFF",
        ["ConsoleBgBrush"] = "#C20F141B",
        ["TabSelectedBgBrush"] = "#CC2C3848",
        ["TabSelectedTextBrush"] = "#6FE3C0",
        ["ProgressTrackBrush"] = "#3DFFFFFF",
        ["CheckboxBoxBorderBrush"] = "#59FFFFFF",
        ["ChipBtnBgBrush"] = "#A6344052"
    };

    private static readonly Dictionary<string, string> LightPalette = new()
    {
        ["BgWindowBrush"] = "#EEF3F9",
        ["GlassSurfaceBrush"] = "#C7FFFFFF",
        ["BgPanelBrush"] = "#ABFFFFFF",
        ["BgInputBrush"] = "#DBFFFFFF",
        ["PopupBgBrush"] = "#F7FFFFFF",
        ["BgHoverBrush"] = "#E8EAF1FA",
        ["BgButtonBrush"] = "#D1FFFFFF",
        ["BgPressedBrush"] = "#E8D5DFEC",
        ["BorderBrushTheme"] = "#361E293B",
        ["BorderHoverBrush"] = "#730EA5E9",
        ["TextPrimaryBrush"] = "#111827",
        ["TextMutedBrush"] = "#4B5869",
        ["BannerBgBrush"] = "#BFE3F4FA",
        ["BannerBorderBrush"] = "#800EA5E9",
        ["BannerTextBrush"] = "#0C4A6E",
        ["BadgeBgBrush"] = "#CCE5F2FF",
        ["BadgeBorderBrush"] = "#8038BDF8",
        ["BadgeTextBrush"] = "#0C4A6E",
        ["PreviewBgBrush"] = "#D1EAF4FC",
        ["PreviewBorderBrush"] = "#7060A5FA",
        ["PreviewTextBrush"] = "#0C4A6E",
        ["GridRowBrush"] = "#85FFFFFF",
        ["GridAltRowBrush"] = "#ABF1F5F9",
        ["GridHeaderBrush"] = "#E0EBF1F7",
        ["GridSelectedBrush"] = "#CCE0F2FE",
        ["GridSelectedTextBrush"] = "#0C3B54",
        ["GridHoverBrush"] = "#BCE6F4FA",
        ["GridLineBrush"] = "#1A0F172A",
        ["ConsoleBgBrush"] = "#D4F3F6FA",
        ["TabSelectedBgBrush"] = "#EBFFFFFF",
        ["TabSelectedTextBrush"] = "#0369A1",
        ["ProgressTrackBrush"] = "#260F172A",
        ["CheckboxBoxBorderBrush"] = "#591E293B",
        ["ChipBtnBgBrush"] = "#CCE2E8F0"
    };

    private static Color Hex(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static RadialGradientBrush MakeOrb(string centerHex, string midHex, string edgeHex)
    {
        var brush = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.5),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        brush.GradientStops.Add(new GradientStop(Hex(centerHex), 0.0));
        brush.GradientStops.Add(new GradientStop(Hex(midHex), 0.52));
        brush.GradientStops.Add(new GradientStop(Hex(edgeHex), 1.0));
        brush.Freeze();
        return brush;
    }

    public static void ApplyTheme(string themeName, Window? window = null)
    {
        var isLight = string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase);
        var palette = isLight ? LightPalette : DarkPalette;

        if (Application.Current is not null)
        {
            var res = Application.Current.Resources;
            foreach (var (key, hex) in palette)
            {
                var brush = new SolidColorBrush(Hex(hex));
                brush.Freeze();
                res[key] = brush;
            }

            var winBg = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1)
            };
            if (isLight)
            {
                winBg.GradientStops.Add(new GradientStop(Hex("#EDF2F8"), 0.0));
                winBg.GradientStops.Add(new GradientStop(Hex("#F5F8FC"), 0.48));
                winBg.GradientStops.Add(new GradientStop(Hex("#E8F2F4"), 1.0));
            }
            else
            {
                winBg.GradientStops.Add(new GradientStop(Hex("#0D1016"), 0.0));
                winBg.GradientStops.Add(new GradientStop(Hex("#111722"), 0.5));
                winBg.GradientStops.Add(new GradientStop(Hex("#0C1418"), 1.0));
            }
            winBg.Freeze();
            res["WindowBgBrush"] = winBg;

            var sheen = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            if (isLight)
            {
                sheen.GradientStops.Add(new GradientStop(Hex("#D9FFFFFF"), 0.0));
                sheen.GradientStops.Add(new GradientStop(Hex("#4DFFFFFF"), 0.45));
                sheen.GradientStops.Add(new GradientStop(Hex("#00FFFFFF"), 1.0));
            }
            else
            {
                sheen.GradientStops.Add(new GradientStop(Hex("#29FFFFFF"), 0.0));
                sheen.GradientStops.Add(new GradientStop(Hex("#0DFFFFFF"), 0.38));
                sheen.GradientStops.Add(new GradientStop(Hex("#00FFFFFF"), 1.0));
            }
            sheen.Freeze();
            res["GlassSheenBrush"] = sheen;

            if (isLight)
            {
                res["Orb1Brush"] = MakeOrb("#47FB923C", "#1DFDBA74", "#00FB923C");
                res["Orb2Brush"] = MakeOrb("#4D38BDF8", "#207DD3FC", "#0038BDF8");
                res["Orb3Brush"] = MakeOrb("#3F34D399", "#186EE7B7", "#0034D399");
            }
            else
            {
                res["Orb1Brush"] = MakeOrb("#54F97316", "#22FB923C", "#00F97316");
                res["Orb2Brush"] = MakeOrb("#570EA5E9", "#2238BDF8", "#000EA5E9");
                res["Orb3Brush"] = MakeOrb("#4210B981", "#1A34D399", "#0010B981");
            }
        }

        if (window is not null)
            ApplyTitleBarMode(window, isDark: !isLight);
    }

    public static void ApplyFont(string? fontSetting, string? renderingMode, Window? window = null)
    {
        var resolved = string.IsNullOrWhiteSpace(fontSetting) || string.Equals(fontSetting, "auto", StringComparison.OrdinalIgnoreCase)
            ? "Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI"
            : $"{fontSetting.Trim()}, Segoe UI, Microsoft YaHei UI";

        if (Application.Current is not null)
            Application.Current.Resources["AppFontFamily"] = new FontFamily(resolved);

        if (window is not null)
        {
            var isIdeal = string.Equals(renderingMode, "ideal", StringComparison.OrdinalIgnoreCase);
            TextOptions.SetTextFormattingMode(window, isIdeal ? TextFormattingMode.Ideal : TextFormattingMode.Display);
            TextOptions.SetTextRenderingMode(window, isIdeal ? TextRenderingMode.Grayscale : TextRenderingMode.ClearType);
            RenderOptions.SetClearTypeHint(window, ClearTypeHint.Enabled);
        }
    }

    public static void ApplyTitleBarMode(Window window, bool isDark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
                return;
            var darkVal = isDark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref darkVal, sizeof(int));

            var roundVal = DwmwcpRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref roundVal, sizeof(int));

            static int ToColorRef(string hex) { var c = Hex(hex); return c.R | (c.G << 8) | (c.B << 16); }
            var capCol = ToColorRef(isDark ? "#0D1016" : "#EDF2F8");
            _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref capCol, sizeof(int));
            var txtCol = ToColorRef(isDark ? "#F4F7FB" : "#111827");
            _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref txtCol, sizeof(int));
        }
        catch { }
    }
}