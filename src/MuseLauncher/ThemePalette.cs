using System.Windows.Media;

namespace MuseLauncher;

/// <summary>日间 / 夜间模式统一调色板（iPhone 官网配色：#F5F5F7 底 + 白卡 + #0066CC 强调；深色为 Apple 深色）。</summary>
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
        WindowBg = Brush(0x1C, 0x1C, 0x1E),
        RailBg = Brush(0x1C, 0x1C, 0x1E),
        DrawerBg = Brush(0x1C, 0x1C, 0x1E),
        SurfaceBg = Brush(0x1C, 0x1C, 0x1E),
        CardBg = Brush(0x2C, 0x2C, 0x2E),
        InputBg = Brush(0x2C, 0x2C, 0x2E),
        RowBg = Brush(0x2C, 0x2C, 0x2E),
        RowActiveBg = Brush(0x3A, 0x3A, 0x3C),
        TileBg = Brush(0x3A, 0x3A, 0x3C),
        BorderBrush = Brush(0x38, 0x38, 0x3A),
        ButtonBg = Brush(0x2C, 0x2C, 0x2E),
        ButtonHoverBg = Brush(0x3A, 0x3A, 0x3C),
        Foreground = Brush(0xFF, 0xFF, 0xFF),
        SecondaryText = Brush(0xEB, 0xEB, 0xF5),
        MutedText = Brush(0x98, 0x98, 0x9F),
        Accent = Brush(0x0A, 0x84, 0xFF),
        StatusLogged = Brush(0x30, 0xD1, 0x58),
        StatusOffline = Brush(0x63, 0x63, 0x66),
        SplashOverlayBg = BrushA(0xE6, 0x1C, 0x1C, 0x1E),
        ErrorBadgeBg = Brush(0x3A, 0x1D, 0x1F),
        ErrorBadgeFg = Brush(0xFF, 0x45, 0x3A),
        ExternalBarBg = Brush(0x1C, 0x1C, 0x1E),
        ToastBg = BrushA(0xF0, 0x2C, 0x2C, 0x2E),
        ToastBorder = Brush(0x38, 0x38, 0x3A),
        WebViewBgColor = System.Drawing.Color.FromArgb(255, 0x1C, 0x1C, 0x1E),
    };

    public static ThemePalette Light { get; } = new()
    {
        IsDark = false,
        WindowBg = Brush(0xF5, 0xF5, 0xF7),
        RailBg = Brush(0xF5, 0xF5, 0xF7),
        DrawerBg = Brush(0xF5, 0xF5, 0xF7),
        SurfaceBg = Brush(0xF5, 0xF5, 0xF7),
        CardBg = Brush(0xFF, 0xFF, 0xFF),
        InputBg = Brush(0xE8, 0xE8, 0xED),
        RowBg = Brush(0xFF, 0xFF, 0xFF),
        RowActiveBg = Brush(0xFF, 0xFF, 0xFF),
        TileBg = Brush(0xE8, 0xE8, 0xED),
        BorderBrush = Brush(0xD2, 0xD2, 0xD7),
        ButtonBg = Brush(0xE8, 0xE8, 0xED),
        ButtonHoverBg = Brush(0xD2, 0xD2, 0xD7),
        Foreground = Brush(0x1D, 0x1D, 0x1F),
        SecondaryText = Brush(0x42, 0x42, 0x45),
        MutedText = Brush(0x6E, 0x6E, 0x73),
        Accent = Brush(0x00, 0x66, 0xCC),
        StatusLogged = Brush(0x30, 0xD1, 0x58),
        StatusOffline = Brush(0xAE, 0xAE, 0xB2),
        SplashOverlayBg = BrushA(0xEB, 0xF5, 0xF5, 0xF7),
        ErrorBadgeBg = Brush(0xFF, 0xE5, 0xE5),
        ErrorBadgeFg = Brush(0xD7, 0x00, 0x15),
        ExternalBarBg = Brush(0xF5, 0xF5, 0xF7),
        ToastBg = BrushA(0xF0, 0x1D, 0x1D, 0x1F),
        ToastBorder = Brush(0x42, 0x42, 0x45),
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
