using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace MuseLauncher;

/// <summary>
/// Lucide 线性图标（https://lucide.dev，ISC 许可，Copyright Lucide Contributors）。
/// 以 WPF Path 矢量绘制，24 网格、2px 描边、圆角端点，不依赖图标字体。
/// </summary>
internal static class LucideIcons
{
    private static readonly Dictionary<string, string[]> Paths = new()
    {
        ["moon"] = new[] { "M12 3a6 6 0 0 0 9 9 9 9 0 1 1-9-9Z" },
        ["sun"] = new[]
        {
            "M12 8a4 4 0 1 0 0 8 4 4 0 0 0 0-8Z",
            "M12 2v2", "M12 20v2", "m4.93 4.93 1.41 1.41", "m17.66 17.66 1.41 1.41",
            "M2 12h2", "M20 12h2", "m6.34 17.66-1.41 1.41", "m19.07 4.93-1.41 1.41",
        },
        ["maximize"] = new[]
        {
            "M8 3H5a2 2 0 0 0-2 2v3", "M21 8V5a2 2 0 0 0-2-2h-3",
            "M3 16v3a2 2 0 0 0 2 2h3", "M16 21h3a2 2 0 0 0 2-2v-3",
        },
        ["chevron-left"] = new[] { "m15 18-6-6 6-6" },
        ["chevron-right"] = new[] { "m9 18 6-6-6-6" },
        ["panel-left-close"] = new[]
        {
            "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2Z",
            "M9 3v18", "m16 15-3-3 3-3",
        },
        ["menu"] = new[] { "M4 6h16", "M4 12h16", "M4 18h16" },
        ["search"] = new[] { "M11 3a8 8 0 1 0 0 16 8 8 0 0 0 0-16Z", "m21 21-4.3-4.3" },
        ["ellipsis"] = new[]
        {
            "M12 11a1 1 0 1 0 0 2 1 1 0 0 0 0-2Z",
            "M19 11a1 1 0 1 0 0 2 1 1 0 0 0 0-2Z",
            "M5 11a1 1 0 1 0 0 2 1 1 0 0 0 0-2Z",
        },
        ["plus"] = new[] { "M5 12h14", "M12 5v14" },
        ["arrow-up-down"] = new[]
        {
            "m21 16-4 4-4-4", "M17 20V4", "m3 8 4-4 4 4", "M7 4v16",
        },
        ["pin"] = new[]
        {
            "M12 17v5",
            "M9 10.8a2 2 0 0 1-1.1 1.8l-1.8.9A2 2 0 0 0 5 15.2V16a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-.8a2 2 0 0 0-1.1-1.8l-1.8-.9A2 2 0 0 1 15 10.8V6h1a2 2 0 0 0 0-4H8a2 2 0 0 0 0 4h1z",
        },
        ["settings"] = new[]
        {
            "M12.22 2h-.44a2 2 0 0 0-2 2v.18a2 2 0 0 1-1 1.73l-.43.25a2 2 0 0 1-2 0l-.15-.08a2 2 0 0 0-2.73.73l-.22.38a2 2 0 0 0 .73 2.73l.15.1a2 2 0 0 1 1 1.72v.51a2 2 0 0 1-1 1.74l-.15.09a2 2 0 0 0-.73 2.73l.22.38a2 2 0 0 0 2.73.73l.15-.08a2 2 0 0 1 2 0l.43.25a2 2 0 0 1 1 1.73V20a2 2 0 0 0 2 2h.44a2 2 0 0 0 2-2v-.18a2 2 0 0 1 1-1.73l.43-.25a2 2 0 0 1 2 0l.15.08a2 2 0 0 0 2.73-.73l.22-.39a2 2 0 0 0-.73-2.73l-.15-.08a2 2 0 0 1-1-1.74v-.5a2 2 0 0 1 1-1.74l.15-.09a2 2 0 0 0 .73-2.73l-.22-.38a2 2 0 0 0-2.73-.73l-.15.08a2 2 0 0 1-2 0l-.43-.25a2 2 0 0 1-1-1.73V4a2 2 0 0 0-2-2z",
            "M12 9a3 3 0 1 0 0 6 3 3 0 0 0 0-6Z",
        },
        ["lock"] = new[]
        {
            "M5 11h14a2 2 0 0 1 2 2v7a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-7a2 2 0 0 1 2-2Z",
            "M7 11V7a5 5 0 0 1 10 0v4",
        },
        ["x"] = new[] { "M18 6 6 18", "m6 6 12 12" },
        ["check"] = new[] { "M20 6 9 17l-5-5" },
        ["pencil"] = new[]
        {
            "M21.174 6.812a1 1 0 0 0-3.986-3.987L3.842 16.174a2 2 0 0 0-.5.83l-1.321 4.352a.5.5 0 0 0 .623.622l4.353-1.32a2 2 0 0 0 .83-.497z",
            "m15 5 4 4",
        },
        ["trash-2"] = new[]
        {
            "M3 6h18",
            "M19 6v14a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6",
            "M8 6V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2",
            "M10 11v6", "M14 11v6",
        },
    };

    /// <summary>创建一个 Lucide 图标元素，size 为显示边长（px），描边按比例缩放。</summary>
    public static FrameworkElement Create(string name, double size, Brush stroke)
    {
        var grid = new Grid { Width = size, Height = size, IsHitTestVisible = false };
        // 竖三点菜单：实心圆点（描边小圆渲染不清，2026-12-24 换图标定版）。
        if (name == "ellipsis-vertical")
        {
            var dot = Math.Max(3, size * 0.19);
            foreach (var y in new[] { 0.18, 0.5, 0.82 })
            {
                grid.Children.Add(new Ellipse
                {
                    Width = dot, Height = dot, Fill = stroke,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, size * y - dot / 2, 0, 0),
                });
            }
            return grid;
        }
        if (!Paths.TryGetValue(name, out var paths)) return grid;
        foreach (var data in paths)
        {
            grid.Children.Add(new Path
            {
                Data = Geometry.Parse(data),
                Stroke = stroke,
                StrokeThickness = 2.0 * size / 24.0,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Stretch = Stretch.Uniform,
                Width = size,
                Height = size,
            });
        }
        return grid;
    }
}
