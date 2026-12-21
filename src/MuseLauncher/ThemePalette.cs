using System.Windows.Media;

namespace MuseLauncher;

/// <summary>日间 / 夜间模式统一调色板（Muse Pods 风格：纸色底 + 深绿主色 + 墨色文字）。</summary>
public sealed class ThemePalette
{
    public bool IsDark { get; init; }
    public Brush WindowBg { get; init; } = Brushes.Black;
    public Brush RailBg { get; init; } = Brushes.Black;
    public Brush DrawerBg { get; init; } = Brushes.Black;
    public Brush SurfaceBg { get; init; } = Brushes.Black;
    public Brush CardBg { get; init; } = Brushes.Black;
    public Brush InputBg { get; init; } = Brushes.Black;
    public Brush RowBg { get; init; } = Brushes.Black;
    public Brush RowActiveBg { get; init; } = Brushes.Black;
    public Brush TileBg { get; init; } = Brushes.Black;
    public Brush BorderBrush { get; init; } = Brushes.Gray;
    public Brush ButtonBg { get; init; } = Brushes.Gray;
    public Brush ButtonHoverBg { get; init; } = Brushes.Gray;
    public Brush Foreground { get; init; } = Brushes.White;
    public Brush SecondaryText { get; init; } = Brushes.LightGray;
    public Brush MutedText { get; init; } = Brushes.Gray;
    public Brush Accent { get; init; } = Brushes.DodgerBlue;
    public Brush StatusLogged { get; init; } = Brushes.LimeGreen;
    public Brush StatusOffline { get; init; } = Brushes.Gray;
    public Brush SplashOverlayBg { get; init; } = Brushes.Black;
    public Brush ErrorBadgeBg { get; init; } = Brushes.DarkRed;
    public Brush ErrorBadgeFg { get; init; } = Brushes.Red;
    public Brush ExternalBarBg { get; init; } = Brushes.Black;
    public Brush ToastBg { get; init; } = Brushes.Black;
    public Brush ToastBorder { get; init; } = Brushes.Gray;
    public System.Drawing.Color WebViewBgColor { get; init; }

    public static ThemePalette Dark { get; } = new()
    {
        IsDark = true,
        WindowBg = Brush(0x15, 0x17, 0x14),
        RailBg = Brush(0x18, 0x1A, 0x16),
        DrawerBg = Brush(0x1C, 0x1F, 0x1A),
        SurfaceBg = Brush(0x1C, 0x1F, 0x1A),
        CardBg = Brush(0x21, 0x24, 0x1F),
        InputBg = Brush(0x18, 0x1A, 0x16),
        RowBg = Brush(0x21, 0x24, 0x1F),
        RowActiveBg = Brush(0x1F, 0x3D, 0x28),
        TileBg = Brush(0x23, 0x2B, 0x22),
        BorderBrush = Brush(0x2E, 0x33, 0x2C),
        ButtonBg = Brush(0x26, 0x2A, 0x24),
        ButtonHoverBg = Brush(0x31, 0x36, 0x2E),
        Foreground = Brush(0xF5, 0xF5, 0xF4),
        SecondaryText = Brush(0xC9, 0xC4, 0xBC),
        MutedText = Brush(0x9A, 0x95, 0x8C),
        Accent = Brush(0x7F, 0xB9, 0x8E),
        StatusLogged = Brush(0x4C, 0xBB, 0x6A),
        StatusOffline = Brush(0x5C, 0x60, 0x58),
        SplashOverlayBg = BrushA(0xE6, 0x09, 0x0A, 0x0C),
        ErrorBadgeBg = Brush(0x2A, 0x15, 0x17),
        ErrorBadgeFg = Brush(0xD9, 0x53, 0x5E),
        ExternalBarBg = Brush(0x1A, 0x1D, 0x18),
        ToastBg = BrushA(0xF0, 0x1D, 0x1F, 0x24),
        ToastBorder = Brush(0x31, 0x36, 0x2E),
        WebViewBgColor = System.Drawing.Color.FromArgb(255, 0x1C, 0x1F, 0x1A),
    };

    public static ThemePalette Light { get; } = new()
    {
        IsDark = false,
        WindowBg = Brush(0xF5, 0xF5, 0xF4),
        RailBg = Brush(0xFA, 0xFA, 0xF9),
        DrawerBg = Brush(0xFF, 0xFF, 0xFF),
        SurfaceBg = Brush(0xFF, 0xFF, 0xFF),
        CardBg = Brush(0xFF, 0xFF, 0xFF),
        InputBg = Brush(0xEE, 0xEE, 0xEC),
        RowBg = Brush(0xFA, 0xFA, 0xF9),
        RowActiveBg = Brush(0xE3, 0xED, 0xE5),
        TileBg = Brush(0xEE, 0xEE, 0xEC),
        BorderBrush = Brush(0xE7, 0xE5, 0xE4),
        ButtonBg = Brush(0xEE, 0xEE, 0xEC),
        ButtonHoverBg = Brush(0xE3, 0xED, 0xE5),
        Foreground = Brush(0x1C, 0x19, 0x17),
        SecondaryText = Brush(0x57, 0x53, 0x4E),
        MutedText = Brush(0x85, 0x7F, 0x7A),
        Accent = Brush(0x1F, 0x4D, 0x2E),
        StatusLogged = Brush(0x2E, 0x7D, 0x46),
        StatusOffline = Brush(0xC4, 0xC0, 0xBA),
        SplashOverlayBg = BrushA(0xEB, 0xF6, 0xF8, 0xFB),
        ErrorBadgeBg = Brush(0xFD, 0xEC, 0xEE),
        ErrorBadgeFg = Brush(0xC9, 0x37, 0x45),
        ExternalBarBg = Brush(0xF5, 0xF5, 0xF4),
        ToastBg = BrushA(0xF5, 0x22, 0x26, 0x2F),
        ToastBorder = Brush(0x2E, 0x33, 0x2C),
        WebViewBgColor = System.Drawing.Color.FromArgb(255, 0xFF, 0xFF, 0xFF),
    };

    public static ThemePalette For(bool isDark) => isDark ? Dark : Light;

    private static SolidColorBrush Brush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush BrushA(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}
