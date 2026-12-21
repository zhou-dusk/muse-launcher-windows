using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MuseLauncher;

/// <summary>侧栏背景预设：纵向渐变（From=To 即纯色）。Dark 表示背景偏深、侧栏文字转白。</summary>
public sealed record SidebarBackgroundPreset(string Id, string NameZh, string NameEn, string From, string To, bool Dark)
{
    public string Name => Strings.IsChinese ? NameZh : NameEn;
    public Brush CreateBrush() => Appearance.GradientBrush(From, To);
}

/// <summary>
/// 外观选项：侧栏背景预设（默认 E 雾灰→冰蓝）、账号机身色、颜色解析。
/// 整体色调参考 iPhone 官网：#F5F5F7 底、白卡、#1D1D1F 文字、#0066CC 强调。
/// </summary>
public static class Appearance
{
    public const string DefaultBackgroundId = "gradient-e";
    public const string ImageBackgroundId = "image";

    public static IReadOnlyList<SidebarBackgroundPreset> Gradients { get; } = new[]
    {
        new SidebarBackgroundPreset("gradient-a", "A 奶油→雾蓝", "A Cream → Mist Blue", "#FFEDD5", "#DBEAFE", false),
        new SidebarBackgroundPreset("gradient-b", "B 樱粉→薰衣草", "B Sakura → Lavender", "#FCE7F3", "#E0E7FF", false),
        new SidebarBackgroundPreset("gradient-c", "C 薄荷→天蓝", "C Mint → Sky", "#D1FAE5", "#E0F2FE", false),
        new SidebarBackgroundPreset("gradient-d", "D 暖杏→玫瑰", "D Apricot → Rose", "#FFEDD5", "#FEE2E2", false),
        new SidebarBackgroundPreset("gradient-e", "E 雾灰→冰蓝（默认）", "E Mist Gray → Ice Blue (Default)", "#F1F5F9", "#DBEAFE", false),
        new SidebarBackgroundPreset("gradient-f", "F 深空蓝→紫", "F Deep Blue → Purple", "#1E293B", "#4C1D95", true),
    };

    public static IReadOnlyList<SidebarBackgroundPreset> Solids { get; } = new[]
    {
        new SidebarBackgroundPreset("solid-mist", "纯色 · 雾灰", "Solid · Mist", "#F5F5F7", "#F5F5F7", false),
        new SidebarBackgroundPreset("solid-white", "纯色 · 白", "Solid · White", "#FFFFFF", "#FFFFFF", false),
        new SidebarBackgroundPreset("solid-cream", "纯色 · 奶油", "Solid · Cream", "#FFEDD5", "#FFEDD5", false),
        new SidebarBackgroundPreset("solid-ice", "纯色 · 冰蓝", "Solid · Ice Blue", "#DBEAFE", "#DBEAFE", false),
        new SidebarBackgroundPreset("solid-mint", "纯色 · 薄荷", "Solid · Mint", "#D1FAE5", "#D1FAE5", false),
        new SidebarBackgroundPreset("solid-ink", "纯色 · 墨黑", "Solid · Ink", "#1D1D1F", "#1D1D1F", true),
    };

    public static SidebarBackgroundPreset? FindPreset(string? id)
        => Gradients.Concat(Solids).FirstOrDefault(p => p.Id == id);

    public static bool IsKnownBackground(string? id)
        => id == ImageBackgroundId || FindPreset(id) != null;

    /// <summary>iPhone 机身色：账号未单独选色时按列表顺序循环。</summary>
    public static IReadOnlyList<string> AccountColors { get; } = new[]
    {
        "#435058", // 钛灰
        "#1D1D1F", // 黑
        "#D68A50", // 沙漠金
        "#8E8E93", // 银灰
        "#E8B4BC", // 粉
        "#506EA0", // 蓝
    };

    /// <summary>账号色块颜色：优先账号自选色，否则按序机身色。</summary>
    public static Color AccountColor(string? customHex, int index)
    {
        if (TryParseHex(customHex, out var custom)) return custom;
        var i = ((index % AccountColors.Count) + AccountColors.Count) % AccountColors.Count;
        TryParseHex(AccountColors[i], out var fallback);
        return fallback;
    }

    public static bool TryParseHex(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        var value = hex.Trim();
        if (value.Length != 7 || value[0] != '#') return false;
        try
        {
            color = Color.FromRgb(
                Convert.ToByte(value.Substring(1, 2), 16),
                Convert.ToByte(value.Substring(3, 2), 16),
                Convert.ToByte(value.Substring(5, 2), 16));
            return true;
        }
        catch (FormatException) { return false; }
    }

    /// <summary>规范化为 #RRGGBB 大写；无效返回空（表示按序自动配色）。</summary>
    public static string NormalizeHex(string? hex)
        => TryParseHex(hex, out var c) ? $"#{c.R:X2}{c.G:X2}{c.B:X2}" : "";

    public static SolidColorBrush Solid(string hex, byte alpha = 0xFF)
    {
        TryParseHex(hex, out var c);
        var brush = new SolidColorBrush(Color.FromArgb(alpha, c.R, c.G, c.B));
        brush.Freeze();
        return brush;
    }

    public static Brush GradientBrush(string fromHex, string toHex)
    {
        if (string.Equals(fromHex, toHex, StringComparison.OrdinalIgnoreCase))
            return Solid(fromHex);
        TryParseHex(fromHex, out var from);
        TryParseHex(toHex, out var to);
        var brush = new LinearGradientBrush(from, to, new Point(0, 0), new Point(0, 1));
        brush.Freeze();
        return brush;
    }

    /// <summary>背景图片 Brush（UniformToFill）；文件缺失/损坏返回 null，调用方回退默认渐变。</summary>
    public static Brush? ImageBrush(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(Path.GetFullPath(path), UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();
            var brush = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(brush, BitmapScalingMode.HighQuality);
            brush.Freeze();
            return brush;
        }
        catch (Exception ex)
        {
            Log.I("Appearance", "background image load failed: " + ex.GetType().Name);
            return null;
        }
    }
}
