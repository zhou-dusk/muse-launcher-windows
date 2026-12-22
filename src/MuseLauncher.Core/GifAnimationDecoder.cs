namespace MuseLauncher.Core;

/// <summary>解码后的一帧动图：BGRA 像素（已合成、居中裁方、缩放到目标尺寸）与帧延迟。</summary>
public sealed record AnimatedFrame(byte[] Bgra, int DelayMs);

/// <summary>解码后的动图：方形边长与全部帧。</summary>
public sealed record AnimatedImage(int Size, IReadOnlyList<AnimatedFrame> Frames);

/// <summary>
/// GIF 动图解码（无第三方依赖）：解析 GIF87a/89a、LZW 解压、按处置方式合成帧，
/// 输出居中裁方并缩放到至多 maxSize 的 BGRA 帧序列，供头像循环播放。
/// 只接受合理尺寸/帧数的头像级 GIF，异常或超限返回 null，调用方回退静态图。
/// </summary>
public static class GifAnimationDecoder
{
    private const int MaxCanvasSide = 1024;
    private const int MaxFrames = 300;
    private const long MaxTotalFramePixels = 96L * 1024 * 1024;

    public static AnimatedImage? TryDecode(byte[]? bytes, int maxSize = 128)
    {
        if (bytes is not { Length: >= 13 } || maxSize <= 0) return null;
        try
        {
            return Decode(bytes, maxSize);
        }
        catch (Exception ex) when (ex is InvalidDataException or IndexOutOfRangeException
            or ArgumentOutOfRangeException or OverflowException)
        {
            return null;
        }
    }

    private static AnimatedImage? Decode(byte[] bytes, int maxSize)
    {
        var pos = 0;
        if (bytes[0] != (byte)'G' || bytes[1] != (byte)'I' || bytes[2] != (byte)'F'
            || bytes[3] != (byte)'8' || (bytes[4] != (byte)'7' && bytes[4] != (byte)'9')
            || bytes[5] != (byte)'a')
            return null;
        pos = 6;
        var canvasW = ReadU16(bytes, ref pos);
        var canvasH = ReadU16(bytes, ref pos);
        if (canvasW is <= 0 or > MaxCanvasSide || canvasH is <= 0 or > MaxCanvasSide) return null;
        var packed = bytes[pos++];
        pos += 2; // 背景色索引 + 宽高比
        byte[]? globalPalette = null;
        if ((packed & 0x80) != 0)
            globalPalette = ReadPalette(bytes, ref pos, 1 << ((packed & 0x07) + 1));

        var canvas = new byte[canvasW * canvasH * 4]; // BGRA，初始全透明
        var frames = new List<AnimatedFrame>();
        long totalPixels = 0;
        var delayMs = 100;
        var disposal = 0;
        var transparentIndex = -1;

        while (pos < bytes.Length)
        {
            var marker = bytes[pos++];
            if (marker == 0x3B) break; // trailer
            if (marker == 0x21) // extension
            {
                if (pos >= bytes.Length) return null;
                var label = bytes[pos++];
                if (label == 0xF9) // Graphic Control Extension
                {
                    var blockSize = bytes[pos++];
                    if (blockSize < 4 || pos + blockSize > bytes.Length) return null;
                    var gcePacked = bytes[pos];
                    disposal = (gcePacked >> 2) & 0x07;
                    delayMs = (bytes[pos + 1] | (bytes[pos + 2] << 8)) * 10;
                    transparentIndex = (gcePacked & 0x01) != 0 ? bytes[pos + 3] : -1;
                    pos += blockSize;
                    SkipSubBlocks(bytes, ref pos);
                }
                else
                {
                    SkipSubBlocks(bytes, ref pos);
                }
                continue;
            }
            if (marker != 0x2C) return null;

            // Image Descriptor
            var left = ReadU16(bytes, ref pos);
            var top = ReadU16(bytes, ref pos);
            var width = ReadU16(bytes, ref pos);
            var height = ReadU16(bytes, ref pos);
            if (width <= 0 || height <= 0 || left + width > canvasW || top + height > canvasH)
                return null;
            var imagePacked = bytes[pos++];
            var palette = globalPalette;
            if ((imagePacked & 0x80) != 0)
                palette = ReadPalette(bytes, ref pos, 1 << ((imagePacked & 0x07) + 1));
            if (palette == null) return null;
            var interlaced = (imagePacked & 0x40) != 0;
            var minCodeSize = bytes[pos++];
            var compressed = ReadSubBlocks(bytes, ref pos);
            var indices = LzwDecode(compressed, minCodeSize, width * height);
            if (indices == null) return null;

            var beforeFrame = disposal == 3 ? (byte[])canvas.Clone() : null;
            var rowOrder = InterlaceRowOrder(height, interlaced);
            for (var row = 0; row < height; row++)
            {
                var y = top + rowOrder[row];
                for (var x = 0; x < width; x++)
                {
                    var index = indices[row * width + x];
                    if (index == transparentIndex) continue;
                    var p = index * 3;
                    if (p + 2 >= palette.Length) return null;
                    var o = (y * canvasW + left + x) * 4;
                    canvas[o] = palette[p + 2];
                    canvas[o + 1] = palette[p + 1];
                    canvas[o + 2] = palette[p];
                    canvas[o + 3] = 255;
                }
            }

            totalPixels += (long)canvasW * canvasH;
            if (frames.Count >= MaxFrames || totalPixels > MaxTotalFramePixels) return null;
            frames.Add(new AnimatedFrame(
                CropSquareResize(canvas, canvasW, canvasH, maxSize, out _),
                Math.Clamp(delayMs, 20, 1000)));

            // 处置方式决定下一帧的画布起点。
            if (disposal == 2)
            {
                for (var y = top; y < top + height; y++)
                    Array.Clear(canvas, (y * canvasW + left) * 4, width * 4);
            }
            else if (disposal == 3 && beforeFrame != null)
            {
                canvas = beforeFrame;
            }
            delayMs = 100;
            disposal = 0;
            transparentIndex = -1;
        }

        if (frames.Count <= 1) return null;
        var side = Math.Min(Math.Min(canvasW, canvasH), maxSize);
        return new AnimatedImage(side, frames);
    }

    private static int ReadU16(byte[] bytes, ref int pos)
    {
        if (pos + 2 > bytes.Length) throw new InvalidDataException("truncated");
        var value = bytes[pos] | (bytes[pos + 1] << 8);
        pos += 2;
        return value;
    }

    private static byte[] ReadPalette(byte[] bytes, ref int pos, int colors)
    {
        var length = colors * 3;
        if (pos + length > bytes.Length) throw new InvalidDataException("truncated palette");
        var palette = new byte[length];
        Array.Copy(bytes, pos, palette, 0, length);
        pos += length;
        return palette;
    }

    private static void SkipSubBlocks(byte[] bytes, ref int pos)
    {
        while (pos < bytes.Length)
        {
            var size = bytes[pos++];
            if (size == 0) return;
            pos += size;
            if (pos > bytes.Length) throw new InvalidDataException("truncated sub-block");
        }
        throw new InvalidDataException("unterminated sub-blocks");
    }

    private static byte[] ReadSubBlocks(byte[] bytes, ref int pos)
    {
        using var ms = new MemoryStream();
        while (pos < bytes.Length)
        {
            var size = bytes[pos++];
            if (size == 0) return ms.ToArray();
            if (pos + size > bytes.Length) throw new InvalidDataException("truncated sub-block");
            ms.Write(bytes, pos, size);
            pos += size;
        }
        throw new InvalidDataException("unterminated sub-blocks");
    }

    private static int[] InterlaceRowOrder(int height, bool interlaced)
    {
        var order = new int[height];
        if (!interlaced)
        {
            for (var i = 0; i < height; i++) order[i] = i;
            return order;
        }
        var row = 0;
        foreach (var (start, step) in new[] { (0, 8), (4, 8), (2, 4), (1, 2) })
            for (var y = start; y < height; y += step)
                order[row++] = y;
        return order;
    }

    /// <summary>GIF LZW 解压：输出恰好 expected 个调色板索引，数据损坏返回 null。</summary>
    private static byte[]? LzwDecode(byte[] data, int minCodeSize, int expected)
    {
        if (minCodeSize is < 2 or > 8) return null;
        var clearCode = 1 << minCodeSize;
        var endCode = clearCode + 1;
        var output = new byte[expected];
        var outputPos = 0;
        var table = new List<byte[]>(4096);
        var codeSize = minCodeSize + 1;
        var bitPos = 0;
        byte[]? previous = null;

        void ResetTable()
        {
            table.Clear();
            for (var i = 0; i < clearCode; i++) table.Add(new[] { (byte)i });
            table.Add(Array.Empty<byte>()); // clear
            table.Add(Array.Empty<byte>()); // end
            codeSize = minCodeSize + 1;
            previous = null;
        }

        int ReadCode()
        {
            var bytePos = bitPos / 8;
            if (bytePos >= data.Length) return -1;
            var bits = 0;
            for (var i = 0; i < codeSize; i++)
            {
                var p = bitPos + i;
                if (p / 8 < data.Length && (data[p / 8] & (1 << (p % 8))) != 0)
                    bits |= 1 << i;
            }
            bitPos += codeSize;
            return bits;
        }

        ResetTable();
        while (outputPos < expected)
        {
            var code = ReadCode();
            if (code < 0 || code == endCode) break;
            if (code == clearCode)
            {
                ResetTable();
                continue;
            }
            byte[] entry;
            if (code < table.Count)
            {
                entry = table[code];
            }
            else if (code == table.Count && previous is { Length: > 0 })
            {
                entry = new byte[previous.Length + 1];
                Array.Copy(previous, entry, previous.Length);
                entry[^1] = previous[0];
            }
            else
            {
                return null;
            }
            if (previous is { Length: > 0 } && table.Count < 4096)
            {
                var added = new byte[previous.Length + 1];
                Array.Copy(previous, added, previous.Length);
                added[^1] = entry[0];
                table.Add(added);
                if (table.Count == (1 << codeSize) && codeSize < 12)
                    codeSize++;
            }
            var copy = Math.Min(entry.Length, expected - outputPos);
            Array.Copy(entry, 0, output, outputPos, copy);
            outputPos += copy;
            previous = entry;
        }
        return outputPos == expected ? output : null;
    }

    /// <summary>居中裁方并用面积平均缩放到至多 maxSize（不放大），返回 BGRA 像素。</summary>
    private static byte[] CropSquareResize(byte[] bgra, int width, int height, int maxSize, out int side)
    {
        var crop = Math.Min(width, height);
        side = Math.Min(crop, maxSize);
        var offsetX = (width - crop) / 2;
        var offsetY = (height - crop) / 2;
        var result = new byte[side * side * 4];
        for (var y = 0; y < side; y++)
        {
            var srcY0 = offsetY + y * crop / side;
            var srcY1 = Math.Max(srcY0 + 1, offsetY + (y + 1) * crop / side);
            for (var x = 0; x < side; x++)
            {
                var srcX0 = offsetX + x * crop / side;
                var srcX1 = Math.Max(srcX0 + 1, offsetX + (x + 1) * crop / side);
                long b = 0, g = 0, r = 0, a = 0, count = 0;
                for (var sy = srcY0; sy < srcY1; sy++)
                for (var sx = srcX0; sx < srcX1; sx++)
                {
                    var o = (sy * width + sx) * 4;
                    var alpha = bgra[o + 3];
                    b += bgra[o] * alpha;
                    g += bgra[o + 1] * alpha;
                    r += bgra[o + 2] * alpha;
                    a += alpha;
                    count++;
                }
                var d = (y * side + x) * 4;
                if (a > 0)
                {
                    result[d] = (byte)(b / a);
                    result[d + 1] = (byte)(g / a);
                    result[d + 2] = (byte)(r / a);
                }
                result[d + 3] = (byte)(a / count);
            }
        }
        return result;
    }
}
