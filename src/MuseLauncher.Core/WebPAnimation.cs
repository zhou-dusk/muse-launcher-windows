namespace MuseLauncher.Core;

/// <summary>动图 WebP 拆出的一帧：可独立解码的静态 WebP 字节、延迟与画布位置/处置/混合方式。</summary>
public sealed record WebPFrame(
    byte[] WebPBytes, int DelayMs, int X, int Y, int Width, int Height,
    int DisposeOp, int BlendOp);

/// <summary>动图 WebP 拆帧结果：画布尺寸与全部帧。</summary>
public sealed record WebPAnimationImage(
    int CanvasWidth, int CanvasHeight, IReadOnlyList<WebPFrame> Frames);

/// <summary>
/// 动图 WebP 拆帧：系统 WIC 解码器对动图 WebP 常只给第一帧，
/// 这里把 ANMF 帧逐个重组成独立静态 WebP，交给系统解码器解像素后合成。
/// 不解 VP8/VP8L 像素本身。非动图/损坏返回 null。
/// </summary>
public static class WebPAnimation
{
    public static WebPAnimationImage? TrySplitFrames(byte[]? bytes)
    {
        if (!AvatarHelper.IsAnimatedWebP(bytes)) return null;
        try
        {
            return Split(bytes!);
        }
        catch (Exception ex) when (ex is InvalidDataException or IndexOutOfRangeException
            or ArgumentOutOfRangeException or OverflowException)
        {
            return null;
        }
    }

    private static WebPAnimationImage? Split(byte[] bytes)
    {
        var canvasW = 0;
        var canvasH = 0;
        var frames = new List<WebPFrame>();
        var pos = 12;
        while (pos + 8 <= bytes.Length)
        {
            var chunk = System.Text.Encoding.ASCII.GetString(bytes, pos, 4);
            var size = (int)BitConverter.ToUInt32(bytes, pos + 4);
            var dataStart = pos + 8;
            if (size < 0 || dataStart + size > bytes.Length) return null;
            if (chunk == "VP8X" && size >= 10)
            {
                canvasW = Read24(bytes, dataStart + 4) + 1;
                canvasH = Read24(bytes, dataStart + 7) + 1;
            }
            else if (chunk == "ANMF" && size >= 16)
            {
                var x = Read24(bytes, dataStart) * 2;
                var y = Read24(bytes, dataStart + 3) * 2;
                var w = Read24(bytes, dataStart + 6) + 1;
                var h = Read24(bytes, dataStart + 9) + 1;
                var duration = Read24(bytes, dataStart + 12);
                var flags = bytes[dataStart + 15];
                var dispose = (flags >> 0) & 1;
                var blend = (flags >> 1) & 1;
                var subChunks = new List<(string Type, int Start, int Size)>();
                var sub = dataStart + 16;
                var end = dataStart + size;
                var hasAlpha = false;
                while (sub + 8 <= end)
                {
                    var subType = System.Text.Encoding.ASCII.GetString(bytes, sub, 4);
                    var subSize = (int)BitConverter.ToUInt32(bytes, sub + 4);
                    if (subSize < 0 || sub + 8 + subSize > end) return null;
                    if (subType == "ALPH") hasAlpha = true;
                    subChunks.Add((subType, sub, 8 + subSize + (subSize % 2)));
                    sub += 8 + subSize + (subSize % 2);
                }
                if (subChunks.Count == 0) return null;
                frames.Add(new WebPFrame(
                    BuildStaticWebP(bytes, subChunks, w, h, hasAlpha),
                    Math.Clamp(duration, 20, 1000), x, y, w, h, dispose, blend));
            }
            pos = dataStart + size + (size % 2);
        }
        return frames.Count > 1 && canvasW > 0
            ? new WebPAnimationImage(canvasW, canvasH, frames)
            : null;
    }

    private static byte[] BuildStaticWebP(
        byte[] source, List<(string Type, int Start, int Size)> subChunks,
        int width, int height, bool hasAlpha)
    {
        using var ms = new MemoryStream();
        ms.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        ms.Write(new byte[4]); // 文件大小占位，稍后回填
        ms.Write(System.Text.Encoding.ASCII.GetBytes("WEBP"));
        // VP8X 头：声明画布为帧尺寸，带 alpha 标志（帧含 ALPH 时）。
        ms.Write(System.Text.Encoding.ASCII.GetBytes("VP8X"));
        ms.Write(BitConverter.GetBytes(10));
        var vp8x = new byte[10];
        vp8x[0] = hasAlpha ? (byte)0x10 : (byte)0;
        Write24(vp8x, 4, width - 1);
        Write24(vp8x, 7, height - 1);
        ms.Write(vp8x);
        foreach (var (_, start, size) in subChunks)
            ms.Write(source, start, Math.Min(size, source.Length - start));
        var result = ms.ToArray();
        BitConverter.GetBytes(result.Length - 8).CopyTo(result, 4);
        return result;
    }

    private static int Read24(byte[] bytes, int offset)
        => bytes[offset] | (bytes[offset + 1] << 8) | (bytes[offset + 2] << 16);

    private static void Write24(byte[] bytes, int offset, int value)
    {
        bytes[offset] = (byte)value;
        bytes[offset + 1] = (byte)(value >> 8);
        bytes[offset + 2] = (byte)(value >> 16);
    }
}
