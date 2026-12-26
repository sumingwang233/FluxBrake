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
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmwcpRound = 2;
    private const int DwmsbtNone = 1;
    private const int DwmsbtTransientWindow = 3; // Acrylic
    private const int DwmwaColorDefault = unchecked((int)0xFFFFFFFF);

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left;
        public int Right;
        public int Top;
        public int Bottom;
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins pMarInset);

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

    private static readonly HashSet<string> ScaledSurfaceKeys =
    [
        "BgButtonBrush", "BgHoverBrush", "BgPressedBrush",
        "BannerBgBrush", "BadgeBgBrush", "PreviewBgBrush", "TabSelectedBgBrush"
    ];

    private static Color Hex(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static Color WithAlpha(string rgbHex, byte a)
    {
        var c = Hex(rgbHex);
        return Color.FromArgb(a, c.R, c.G, c.B);
    }

    private static byte LerpByte(byte min, byte max, double f)
        => (byte)Math.Clamp((int)Math.Round(min + (max - min) * f), 0, 255);

    private static SolidColorBrush FrozenBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static RadialGradientBrush MakeOrb(string centerHex, string midHex, string edgeHex, double scale)
    {
        Color ScaleA(string h)
        {
            var c = Hex(h);
            return Color.FromArgb((byte)Math.Clamp((int)Math.Round(c.A * scale), 0, 255), c.R, c.G, c.B);
        }

        var brush = new RadialGradientBrush
        {
            GradientOrigin = new Point(0.5, 0.5),
            Center = new Point(0.5, 0.5),
            RadiusX = 0.5,
            RadiusY = 0.5
        };
        brush.GradientStops.Add(new GradientStop(ScaleA(centerHex), 0.0));
        brush.GradientStops.Add(new GradientStop(ScaleA(midHex), 0.52));
        brush.GradientStops.Add(new GradientStop(Hex(edgeHex), 1.0));
        brush.Freeze();
        return brush;
    }

    public static void ApplyTheme(string themeName, Window? window = null, int backgroundOpacity = 82)
    {
        var isLight = string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase);
        var palette = isLight ? LightPalette : DarkPalette;
        var opacity = Math.Clamp(backgroundOpacity, 35, 100);
        var isOpaque = opacity >= 100;
        var t = (opacity - 35.0) / 65.0;
        var gentleScale = 0.72 + 0.28 * t;

        if (Application.Current is not null)
        {
            var res = Application.Current.Resources;
            foreach (var (key, hex) in palette)
            {
                var c = Hex(hex);
                if (ScaledSurfaceKeys.Contains(key) && !isOpaque)
                    c = Color.FromArgb((byte)Math.Clamp((int)Math.Round(c.A * gentleScale), 0, 255), c.R, c.G, c.B);
                res[key] = FrozenBrush(c);
            }

            if (isLight)
            {
                res["GlassSurfaceBrush"] = FrozenBrush(WithAlpha("#FFFFFF", isOpaque ? (byte)235 : LerpByte(66, 200, t)));
                res["BgPanelBrush"] = FrozenBrush(WithAlpha("#FFFFFF", isOpaque ? (byte)228 : LerpByte(58, 182, t)));
                res["BgInputBrush"] = FrozenBrush(WithAlpha("#FFFFFF", isOpaque ? (byte)246 : LerpByte(175, 242, t)));
                res["GridRowBrush"] = FrozenBrush(WithAlpha("#FFFFFF", isOpaque ? (byte)205 : LerpByte(40, 132, t)));
                res["GridAltRowBrush"] = FrozenBrush(WithAlpha("#F1F5F9", isOpaque ? (byte)228 : LerpByte(60, 158, t)));
                res["GridHeaderBrush"] = FrozenBrush(WithAlpha("#EBF1F7", isOpaque ? (byte)245 : LerpByte(108, 210, t)));
                res["ConsoleBgBrush"] = FrozenBrush(WithAlpha("#F3F6FA", isOpaque ? (byte)242 : LerpByte(165, 235, t)));
            }
            else
            {
                res["GlassSurfaceBrush"] = FrozenBrush(WithAlpha("#1A212C", isOpaque ? (byte)230 : LerpByte(52, 188, t)));
                res["BgPanelBrush"] = FrozenBrush(WithAlpha("#1E2530", isOpaque ? (byte)215 : LerpByte(48, 172, t)));
                res["BgInputBrush"] = FrozenBrush(WithAlpha("#252E3C", isOpaque ? (byte)232 : LerpByte(145, 225, t)));
                res["GridRowBrush"] = FrozenBrush(WithAlpha("#1A222D", isOpaque ? (byte)150 : LerpByte(26, 108, t)));
                res["GridAltRowBrush"] = FrozenBrush(WithAlpha("#222B38", isOpaque ? (byte)185 : LerpByte(42, 134, t)));
                res["GridHeaderBrush"] = FrozenBrush(WithAlpha("#1F2735", isOpaque ? (byte)238 : LerpByte(88, 198, t)));
                res["ConsoleBgBrush"] = FrozenBrush(WithAlpha("#0F141B", isOpaque ? (byte)232 : LerpByte(145, 225, t)));
            }

            var winBg = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 1)
            };
            if (isLight)
            {
                var a = isOpaque ? (byte)255 : LerpByte(34, 188, t);
                winBg.GradientStops.Add(new GradientStop(WithAlpha("#EDF2F8", a), 0.0));
                winBg.GradientStops.Add(new GradientStop(WithAlpha("#F5F8FC", a), 0.48));
                winBg.GradientStops.Add(new GradientStop(WithAlpha("#E8F2F4", a), 1.0));
            }
            else
            {
                var a = isOpaque ? (byte)255 : LerpByte(26, 180, t);
                winBg.GradientStops.Add(new GradientStop(WithAlpha("#0D1016", a), 0.0));
                winBg.GradientStops.Add(new GradientStop(WithAlpha("#111722", a), 0.5));
                winBg.GradientStops.Add(new GradientStop(WithAlpha("#0C1418", a), 1.0));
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

            var orbScale = isOpaque ? 1.0 : (0.60 + 0.40 * t);
            if (isLight)
            {
                res["Orb1Brush"] = MakeOrb("#47FB923C", "#1DFDBA74", "#00FB923C", orbScale);
                res["Orb2Brush"] = MakeOrb("#4D38BDF8", "#207DD3FC", "#0038BDF8", orbScale);
                res["Orb3Brush"] = MakeOrb("#3F34D399", "#186EE7B7", "#0034D399", orbScale);
            }
            else
            {
                res["Orb1Brush"] = MakeOrb("#54F97316", "#22FB923C", "#00F97316", orbScale);
                res["Orb2Brush"] = MakeOrb("#570EA5E9", "#2238BDF8", "#000EA5E9", orbScale);
                res["Orb3Brush"] = MakeOrb("#4210B981", "#1A34D399", "#0010B981", orbScale);
            }
        }

        if (window is not null)
            ApplyWindowBackdrop(window, isDark: !isLight, opacity);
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

    public static void ApplyWindowBackdrop(Window window, bool isDark, int backgroundOpacity)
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

            var opacity = Math.Clamp(backgroundOpacity, 35, 100);
            var hwndSource = HwndSource.FromHwnd(hwnd);
            var opaqueColor = Hex(isDark ? "#0D1016" : "#EDF2F8");

            static int ToColorRef(string hex) { var c = Hex(hex); return c.R | (c.G << 8) | (c.B << 16); }

            if (opacity < 100)
            {
                var backdrop = DwmsbtTransientWindow; // Acrylic
                var hr = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int));
                if (hr == 0)
                {
                    if (hwndSource?.CompositionTarget is not null)
                        hwndSource.CompositionTarget.BackgroundColor = Colors.Transparent;
                    var m = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
                    _ = DwmExtendFrameIntoClientArea(hwnd, ref m);

                    if (isDark)
                    {
                        var def = DwmwaColorDefault;
                        _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref def, sizeof(int));
                        _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref def, sizeof(int));
                    }
                    else
                    {
                        var capCol = ToColorRef("#EDF2F8");
                        _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref capCol, sizeof(int));
                        var txtCol = ToColorRef("#111827");
                        _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref txtCol, sizeof(int));
                    }

                    window.Background = Brushes.Transparent;
                    window.Opacity = 1.0;
                }
                else
                {
                    // Windows 10 graceful fallback
                    var m = new Margins();
                    _ = DwmExtendFrameIntoClientArea(hwnd, ref m);
                    if (hwndSource?.CompositionTarget is not null)
                        hwndSource.CompositionTarget.BackgroundColor = opaqueColor;
                    window.Background = (Brush)(Application.Current?.Resources["BgWindowBrush"] ?? Brushes.Black);
                    window.Opacity = Math.Clamp(0.65 + 0.35 * ((opacity - 35.0) / 65.0), 0.65, 1.0);
                }
            }
            else
            {
                var backdrop = DwmsbtNone;
                _ = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int));
                var m = new Margins();
                _ = DwmExtendFrameIntoClientArea(hwnd, ref m);
                if (hwndSource?.CompositionTarget is not null)
                    hwndSource.CompositionTarget.BackgroundColor = opaqueColor;

                var capCol = ToColorRef(isDark ? "#0D1016" : "#EDF2F8");
                _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref capCol, sizeof(int));
                var txtCol = ToColorRef(isDark ? "#F4F7FB" : "#111827");
                _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref txtCol, sizeof(int));

                window.Background = Brushes.Transparent;
                window.Opacity = 1.0;
            }
        }
        catch { }
    }

    public static void ApplyTitleBarMode(Window window, bool isDark)
        => ApplyWindowBackdrop(window, isDark, 100);
}