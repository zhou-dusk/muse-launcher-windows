using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>
/// 账号自定义图片头像存储与统一渲染器（静态图自动居中裁方存为 128×128 PNG；
/// 动图 GIF/WebP 保留原文件，侧栏与账号列表循环播放），
/// 同时支持双中文/组合 Emoji 自适应单行文字头像，不裁切不溢出。
/// </summary>
public static class AvatarStore
{
    private const int AvatarSizePx = 128;
    private static readonly ConcurrentDictionary<string, BitmapSource> Cache = new(StringComparer.OrdinalIgnoreCase);
    // 动图帧缓存：键含路径+长度+修改时间，文件被替换后自动失效；值为 null 表示非动图。
    private static readonly ConcurrentDictionary<string, (BitmapSource[] Frames, int[] DelaysMs)?> AnimatedCache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>是否播放动图头像（全局设置「动态头像」）；关时只显示第一帧。主窗口启动/切换时同步。</summary>
    public static bool AnimationEnabled { get; set; } = true;

    public static string AvatarsRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MuseLauncher", "avatars");

    public static string ResolvePath(string fileName) =>
        AccountConfigTransfer.ResolvePathWithinDirectory(AvatarsRoot, Path.GetFileName(fileName));

    /// <summary>读取用户选择的图片，居中裁成正方形并缩放到 128×128 PNG 原子保存，返回文件名。</summary>
    public static string ImportImage(long accountId, string sourceFilePath)
    {
        if (!File.Exists(sourceFilePath))
            throw new FileNotFoundException("找不到所选图片文件", sourceFilePath);

        var source = new BitmapImage();
        source.BeginInit();
        source.CacheOption = BitmapCacheOption.OnLoad;
        source.UriSource = new Uri(sourceFilePath, UriKind.Absolute);
        source.EndInit();
        source.Freeze();

        var (png, resized) = EncodeSquarePng(source);
        Directory.CreateDirectory(AvatarsRoot);
        var fileName = $"acct_{accountId}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.png";
        var targetPath = AccountConfigTransfer.ResolvePathWithinDirectory(AvatarsRoot, fileName);
        WriteAtomic(targetPath, png);
        Cache[targetPath] = resized;
        return fileName;
    }

    /// <summary>
    /// 自动读取的头像字节：动图 GIF/WebP 保留原文件（侧栏循环播放）；
    /// 静态图居中裁方缩到 128×128 PNG。存入账号头像目录，
    /// 文件名含内容哈希（同图同名，重复读取不产生新文件），返回完整路径。
    /// 近乎全透明的空白图拒绝保存（页面占位图），抛 InvalidDataException 由调用方静默保留原头像。
    /// </summary>
    public static string ImportBytes(string directory, long accountId, byte[] bytes)
    {
        var animatedExtension = AnimatedExtensionOf(bytes);
        if (animatedExtension != null)
        {
            Directory.CreateDirectory(directory);
            var animatedHash = Convert.ToHexString(SHA256.HashData(bytes))[..16].ToLowerInvariant();
            var animatedPath = AccountConfigTransfer.ResolvePathWithinDirectory(
                directory, $"acct{accountId}-auto-{animatedHash}{animatedExtension}");
            if (!File.Exists(animatedPath)) WriteAtomic(animatedPath, bytes);
            return animatedPath;
        }
        var source = new BitmapImage();
        source.BeginInit();
        source.CacheOption = BitmapCacheOption.OnLoad;
        using (var ms = new MemoryStream(bytes))
        {
            source.StreamSource = ms;
            source.EndInit();
        }
        source.Freeze();
        if (IsMostlyTransparent(source))
            throw new InvalidDataException("头像图片近乎全透明，疑似页面占位图");
        var (png, resized) = EncodeSquarePng(source);
        Directory.CreateDirectory(directory);
        var hash = Convert.ToHexString(SHA256.HashData(png))[..16].ToLowerInvariant();
        var targetPath = AccountConfigTransfer.ResolvePathWithinDirectory(
            directory, $"acct{accountId}-auto-{hash}.png");
        if (!File.Exists(targetPath)) WriteAtomic(targetPath, png);
        Cache[targetPath] = resized;
        return targetPath;
    }

    private static (byte[] Png, BitmapSource Resized) EncodeSquarePng(BitmapSource source)
    {
        var width = source.PixelWidth;
        var height = source.PixelHeight;
        if (width <= 0 || height <= 0)
            throw new InvalidDataException("无法解码该图片文件");
        var side = Math.Min(width, height);
        var x = (width - side) / 2;
        var y = (height - side) / 2;
        BitmapSource cropped = new CroppedBitmap(source, new Int32Rect(x, y, side, side));
        var scale = (double)AvatarSizePx / side;
        BitmapSource resized = new TransformedBitmap(cropped, new ScaleTransform(scale, scale));
        resized.Freeze();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(resized));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return (ms.ToArray(), resized);
    }

    /// <summary>文件是否为可播放的动图 GIF/WebP（供配置页预览校验，WIC 解不出 WebP 时不误判损坏）。</summary>
    public static bool IsAnimatedImageFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var bytes = File.ReadAllBytes(path);
            return GifAnimationDecoder.TryDecode(bytes, AvatarSizePx) != null
                || AvatarHelper.IsAnimatedWebP(bytes)
                || AnimatedPng.IsAnimatedPng(bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>动图字节的扩展名（.gif/.webp/.png）；静态图或解不出帧返回 null，走静态 PNG 路径。</summary>
    private static string? AnimatedExtensionOf(byte[] bytes)
    {
        if (GifAnimationDecoder.TryDecode(bytes, AvatarSizePx) != null) return ".gif";
        if (AnimatedPng.IsAnimatedPng(bytes)) return ".png";
        if (WebPAnimation.TrySplitFrames(bytes) != null) return ".webp";
        return null;
    }

    /// <summary>图片是否近乎全透明（不透明像素占比低于 2%），用于拒绝页面占位图。</summary>
    internal static bool IsMostlyTransparent(BitmapSource source)
    {
        try
        {
            var converted = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            var width = converted.PixelWidth;
            var height = converted.PixelHeight;
            if (width <= 0 || height <= 0) return true;
            var stride = width * 4;
            var pixels = new byte[stride * height];
            converted.CopyPixels(pixels, stride, 0);
            long opaque = 0, total = 0;
            var step = Math.Max(1, width * height / 16384) * 4;
            for (var i = 3; i < pixels.Length; i += step)
            {
                total++;
                if (pixels[i] > 16) opaque++;
            }
            return total == 0 || opaque * 50 < total;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException
            or ArgumentException or OutOfMemoryException)
        {
            return false;
        }
    }

    /// <summary>
    /// 读取动图帧（GIF 自研解码；APNG/WebP 拆帧后逐帧系统解码再合成）。
    /// 非动图或解码失败返回 null，调用方回退静态图/文字头像。结果按文件版本缓存。
    /// </summary>
    private static (BitmapSource[] Frames, int[] DelaysMs)? LoadAnimated(string fullPath)
    {
        try
        {
            var info = new FileInfo(fullPath);
            if (!info.Exists) return null;
            var key = $"{fullPath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
            return AnimatedCache.GetOrAdd(key, _ => DecodeAnimatedFile(fullPath));
        }
        catch (Exception ex)
        {
            Log.I("Avatar", "animated load failed: " + ex.GetType().Name);
            return null;
        }
    }

    private static (BitmapSource[] Frames, int[] DelaysMs)? DecodeAnimatedFile(string fullPath)
    {
        var bytes = File.ReadAllBytes(fullPath);
        var gif = GifAnimationDecoder.TryDecode(bytes, AvatarSizePx);
        if (gif != null)
        {
            var frames = gif.Frames.Select(frame =>
            {
                var bitmap = BitmapSource.Create(gif.Size, gif.Size, 96, 96,
                    PixelFormats.Bgra32, null, frame.Bgra, gif.Size * 4);
                bitmap.Freeze();
                return (BitmapSource)bitmap;
            }).ToArray();
            Log.I("Avatar", $"animated gif frames={frames.Length} file={Path.GetFileName(fullPath)}");
            return (frames, gif.Frames.Select(f => f.DelayMs).ToArray());
        }
        var apng = AnimatedPng.TryDecode(bytes);
        if (apng != null)
        {
            var result = CompositeFrames(apng.CanvasWidth, apng.CanvasHeight,
                apng.Frames.Select(f => (DecodeStaticImage(f.PngBytes), f.X, f.Y,
                    f.DisposeOp, f.BlendOp, f.DelayMs)));
            Log.I("Avatar", $"animated apng frames={result?.Frames.Length ?? 0} file={Path.GetFileName(fullPath)}");
            return result;
        }
        var webp = WebPAnimation.TrySplitFrames(bytes);
        if (webp != null)
        {
            // APNG dispose: 0 保留 / 1 清除 / 2 还原；WebP dispose 位: 0 保留 / 1 清除。
            // APNG blend: 0 覆盖 / 1 混合；WebP blend 位: 0 混合 / 1 覆盖。统一成 APNG 语义。
            var result = CompositeFrames(webp.CanvasWidth, webp.CanvasHeight,
                webp.Frames.Select(f => (DecodeStaticImage(f.WebPBytes), f.X, f.Y,
                    f.DisposeOp, f.BlendOp == 0 ? 1 : 0, f.DelayMs)));
            Log.I("Avatar", $"animated webp frames={result?.Frames.Length ?? 0} file={Path.GetFileName(fullPath)}");
            return result;
        }
        Log.I("Avatar", $"animated none file={Path.GetFileName(fullPath)} bytes={bytes.Length}");
        return null;
    }

    private static BitmapSource? DecodeStaticImage(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException
            or InvalidOperationException or ArgumentException or OutOfMemoryException)
        {
            return null;
        }
    }

    /// <summary>
    /// 把逐帧位图按位置/处置/混合方式合成到画布，输出居中裁方缩到 128 的帧序列。
    /// 任一帧解码失败返回 null（回退静态图）。
    /// </summary>
    private static (BitmapSource[] Frames, int[] DelaysMs)? CompositeFrames(
        int canvasW, int canvasH,
        IEnumerable<(BitmapSource? Frame, int X, int Y, int DisposeOp, int BlendOp, int DelayMs)> source)
    {
        if (canvasW <= 0 || canvasH <= 0 || canvasW > 2048 || canvasH > 2048) return null;
        var canvas = new byte[canvasW * canvasH * 4];
        var frames = new List<BitmapSource>();
        var delays = new List<int>();
        foreach (var (frame, x, y, disposeOp, blendOp, delayMs) in source)
        {
            if (frame == null) return null;
            var before = disposeOp == 2 ? (byte[])canvas.Clone() : null;
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var fw = converted.PixelWidth;
            var fh = converted.PixelHeight;
            var pixels = new byte[fw * fh * 4];
            converted.CopyPixels(pixels, fw * 4, 0);
            for (var row = 0; row < fh; row++)
            {
                var cy = y + row;
                if (cy < 0 || cy >= canvasH) continue;
                for (var col = 0; col < fw; col++)
                {
                    var cx = x + col;
                    if (cx < 0 || cx >= canvasW) continue;
                    var si = (row * fw + col) * 4;
                    var di = (cy * canvasW + cx) * 4;
                    var sa = pixels[si + 3];
                    if (blendOp == 0 || sa == 255)
                    {
                        canvas[di] = pixels[si];
                        canvas[di + 1] = pixels[si + 1];
                        canvas[di + 2] = pixels[si + 2];
                        canvas[di + 3] = sa;
                    }
                    else if (sa > 0)
                    {
                        var da = canvas[di + 3];
                        var outA = sa + da * (255 - sa) / 255;
                        if (outA > 0)
                        {
                            for (var c = 0; c < 3; c++)
                                canvas[di + c] = (byte)((pixels[si + c] * sa
                                    + canvas[di + c] * da * (255 - sa) / 255) / outA);
                        }
                        canvas[di + 3] = (byte)outA;
                    }
                }
            }
            var side = Math.Min(canvasW, canvasH);
            var offsetX = (canvasW - side) / 2;
            var offsetY = (canvasH - side) / 2;
            var cropped = new byte[side * side * 4];
            for (var row = 0; row < side; row++)
                Array.Copy(canvas, ((offsetY + row) * canvasW + offsetX) * 4,
                    cropped, row * side * 4, side * 4);
            BitmapSource bitmap = BitmapSource.Create(side, side, 96, 96,
                PixelFormats.Bgra32, null, cropped, side * 4);
            if (side != AvatarSizePx)
            {
                var scale = (double)AvatarSizePx / side;
                bitmap = new TransformedBitmap(bitmap, new ScaleTransform(scale, scale));
            }
            bitmap.Freeze();
            frames.Add(bitmap);
            delays.Add(Math.Clamp(delayMs, 20, 1000));
            if (disposeOp == 1)
            {
                for (var row = 0; row < fh; row++)
                {
                    var cy = y + row;
                    if (cy < 0 || cy >= canvasH) continue;
                    var clearX = Math.Clamp(x, 0, canvasW);
                    var clearW = Math.Clamp(x + fw, 0, canvasW) - clearX;
                    if (clearW > 0) Array.Clear(canvas, (cy * canvasW + clearX) * 4, clearW * 4);
                }
            }
            else if (disposeOp == 2 && before != null)
            {
                canvas = before;
            }
        }
        return frames.Count > 1 ? (frames.ToArray(), delays.ToArray()) : null;
    }

    private static void WriteAtomic(string targetPath, byte[] bytes)
    {
        var tempPath = targetPath + ".tmp";
        File.WriteAllBytes(tempPath, bytes);
        File.Move(tempPath, targetPath, overwrite: true);
    }

    private static string? ResolveAvatarPath(string? pathOrFileName)
    {
        if (string.IsNullOrWhiteSpace(pathOrFileName)) return null;
        var trimmed = pathOrFileName.Trim();
        return Path.IsPathRooted(trimmed)
            ? trimmed
            : Path.Combine(AvatarsRoot, Path.GetFileName(trimmed));
    }

    private static (BitmapSource[] Frames, int[] DelaysMs)? LoadAnimatedFor(string? pathOrFileName)
    {
        var fullPath = ResolveAvatarPath(pathOrFileName);
        return fullPath == null ? null : LoadAnimated(fullPath);
    }

    /// <summary>头像块循环播放动图帧：挂载时启动、卸载时停止，不可见时不推进。</summary>
    private static void AttachAnimation(
        Border border, ImageBrush brush, BitmapSource[] frames, int[] delaysMs)
    {
        var index = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delaysMs[0]) };
        timer.Tick += (_, _) =>
        {
            if (!border.IsVisible) return;
            index = (index + 1) % frames.Length;
            brush.ImageSource = frames[index];
            timer.Interval = TimeSpan.FromMilliseconds(delaysMs[index]);
        };
        border.Loaded += (_, _) => timer.Start();
        border.Unloaded += (_, _) => timer.Stop();
    }

    public static BitmapSource? LoadImage(string? pathOrFileName)
    {
        var fullPath = ResolveAvatarPath(pathOrFileName);
        if (string.IsNullOrEmpty(fullPath)) return null;
        if (Cache.TryGetValue(fullPath, out var cached)) return cached;
        if (!File.Exists(fullPath)) return null;
        try
        {
            var bytes = File.ReadAllBytes(fullPath);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            // 旧版本可能存入过近乎全透明的占位图：回退文字头像，不显示空白块。
            if (Path.GetFileName(fullPath).Contains("-auto-", StringComparison.Ordinal)
                && IsMostlyTransparent(bmp))
                return null;
            Cache[fullPath] = bmp;
            return bmp;
        }
        catch (Exception ex)
        {
            Log.I("Avatar", "load failed: " + ex.GetType().Name);
            return null;
        }
    }

    /// <summary>仅删除由 AvatarStore 托管在 avatars 目录内的文件，绝不删除用户外部路径文件。</summary>
    public static void DeleteImage(string? pathOrFileName)
    {
        if (string.IsNullOrWhiteSpace(pathOrFileName)) return;
        var trimmed = pathOrFileName.Trim();
        if (Path.IsPathRooted(trimmed)) return;
        var safeName = Path.GetFileName(trimmed);
        if (string.IsNullOrEmpty(safeName)) return;
        string fullPath;
        try { fullPath = AccountConfigTransfer.ResolvePathWithinDirectory(AvatarsRoot, safeName); }
        catch (InvalidDataException) { return; }
        Cache.TryRemove(fullPath, out _);
        Cache.TryRemove(safeName, out _);
        try
        {
            if (File.Exists(fullPath)) File.Delete(fullPath);
        }
        catch (Exception ex)
        {
            Log.I("Avatar", "delete failed: " + ex.GetType().Name);
        }
    }

    /// <summary>
    /// 创建圆角头像块：优先显示自定义图片，否则按字符数与宽字符（中文/Emoji）自适应字号单行居中显示。
    /// </summary>
    public static Border MakeAvatarTile(double size, string? text, string? avatarImage, ThemePalette palette)
        => MakeAvatarTile(size, text, avatarImage, palette, null, 0);

    /// <summary>带账号颜色的头像块：色块底 = 自选色或按序机身色，文字白色（粉色底用深字保可读）。</summary>
    public static Border MakeAvatarTile(double size, string? text, string? avatarImage, ThemePalette palette,
        string? colorHex, int index)
    {
        var corner = size * 0.28;
        var animated = AnimationEnabled ? LoadAnimatedFor(avatarImage) : null;
        var bitmap = animated?.Frames[0] ?? LoadImage(avatarImage);
        if (bitmap != null)
        {
            var imageBrush = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(imageBrush, BitmapScalingMode.HighQuality);
            var border = new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(corner),
                Background = imageBrush,
            };
            if (animated is { Frames.Length: > 1 })
                AttachAnimation(border, imageBrush, animated.Value.Frames, animated.Value.DelaysMs);
            return border;
        }

        var tileColor = Appearance.AccountColor(colorHex, index);
        var tileBrush = new SolidColorBrush(tileColor); tileBrush.Freeze();
        // 浅色底（粉/沙漠金）用深字，其余白字。
        var luminance = 0.299 * tileColor.R + 0.587 * tileColor.G + 0.114 * tileColor.B;
        var tileFg = luminance > 150 ? Appearance.Solid("#1D1D1F") : Brushes.White;
        var display = string.IsNullOrWhiteSpace(text) ? "m" : text.Trim();
        var (fontSize, isDefaultM, isWideOrMulti) = ComputeAdaptiveTypography(size, display);
        var textBlock = new TextBlock
        {
            Text = display,
            FontFamily = isDefaultM ? new FontFamily("Georgia") : new FontFamily("Segoe UI Emoji, Microsoft YaHei UI, Segoe UI"),
            FontWeight = FontWeights.Bold,
            FontStyle = isDefaultM ? FontStyles.Italic : FontStyles.Normal,
            FontSize = fontSize,
            Foreground = tileFg,
            TextWrapping = TextWrapping.NoWrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = isDefaultM ? new Thickness(0, 0, 0, size * 0.1) : new Thickness(0),
        };
        if (isWideOrMulti)
        {
            // Viewbox 兜底：极端宽组合 Emoji 也绝不截断
            return new Border
            {
                Width = size,
                Height = size,
                CornerRadius = new CornerRadius(corner),
                Background = tileBrush,
                Padding = new Thickness(size * 0.08),
                Child = new Viewbox
                {
                    StretchDirection = StretchDirection.DownOnly,
                    Stretch = Stretch.Uniform,
                    Child = textBlock,
                },
            };
        }

        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(corner),
            Background = tileBrush,
            Child = textBlock,
        };
    }

    private static (double FontSize, bool IsDefaultM, bool NeedsViewbox) ComputeAdaptiveTypography(double size, string text)
    {
        if (text == "m") return (size * 0.54, true, false);
        var count = new StringInfo(text).LengthInTextElements;
        var hasWide = text.Any(ch => ch > 0x2E7F || char.IsSurrogate(ch));
        if (count <= 1)
            return (size * (hasWide ? 0.46 : 0.50), false, hasWide);
        return (size * (hasWide ? 0.34 : 0.40), false, true);
    }
}
