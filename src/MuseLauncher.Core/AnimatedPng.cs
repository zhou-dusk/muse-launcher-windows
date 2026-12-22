namespace MuseLauncher.Core;

/// <summary>APNG 的一帧：可独立解码的 PNG 字节、延迟与在画布上的位置/处置/混合方式。</summary>
public sealed record ApngFrame(
    byte[] PngBytes, int DelayMs, int X, int Y, int Width, int Height,
    int DisposeOp, int BlendOp);

/// <summary>APNG 解码结果：画布尺寸与全部帧。</summary>
public sealed record ApngImage(int CanvasWidth, int CanvasHeight, IReadOnlyList<ApngFrame> Frames);

/// <summary>
/// APNG（动图 PNG）编解码，无第三方依赖。
/// 编码：把多张同尺寸 PNG 帧拼成 APNG（视频/canvas 序列帧保存用）。
/// 解码：拆出每帧为独立 PNG，供上层用系统解码器解像素后合成。
/// </summary>
public static class AnimatedPng
{
    private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };

    public static bool IsAnimatedPng(byte[]? bytes)
        => TryDecode(bytes) is { Frames.Count: > 1 };

    /// <summary>把多张 PNG 帧编码为 APNG；帧尺寸/格式不一致或少于 2 帧返回 null。</summary>
    public static byte[]? Encode(IReadOnlyList<byte[]> pngFrames, int delayMs)
    {
        if (pngFrames.Count < 2) return null;
        var parsed = new List<(byte[] Ihdr, byte[] Idat)>();
        foreach (var frame in pngFrames)
        {
            var item = ParsePng(frame);
            if (item == null) return null;
            if (parsed.Count > 0 && !item.Value.Ihdr.AsSpan().SequenceEqual(parsed[0].Ihdr))
                return null;
            parsed.Add(item.Value);
        }
        var width = ReadBE32(parsed[0].Ihdr, 0);
        var height = ReadBE32(parsed[0].Ihdr, 4);
        if (width <= 0 || height <= 0) return null;

        using var ms = new MemoryStream();
        ms.Write(Signature);
        WriteChunk(ms, "IHDR", parsed[0].Ihdr);
        var acTl = new byte[8];
        WriteBE32(acTl, 0, parsed.Count);
        WriteBE32(acTl, 4, 0); // 无限循环
        WriteChunk(ms, "acTL", acTl);
        var sequence = 0;
        for (var i = 0; i < parsed.Count; i++)
        {
            var fcTl = new byte[26];
            WriteBE32(fcTl, 0, sequence++);
            WriteBE32(fcTl, 4, width);
            WriteBE32(fcTl, 8, height);
            WriteBE32(fcTl, 12, 0);
            WriteBE32(fcTl, 16, 0);
            var delay = Math.Clamp(delayMs, 20, 1000) / 10; // 以 1/100 秒为单位
            fcTl[20] = (byte)(delay >> 8);
            fcTl[21] = (byte)delay;
            fcTl[22] = 0;
            fcTl[23] = 100;
            fcTl[24] = 0; // dispose: none
            fcTl[25] = 0; // blend: source
            WriteChunk(ms, "fcTL", fcTl);
            if (i == 0)
            {
                WriteChunk(ms, "IDAT", parsed[i].Idat);
            }
            else
            {
                var fdAt = new byte[4 + parsed[i].Idat.Length];
                WriteBE32(fdAt, 0, sequence++);
                Array.Copy(parsed[i].Idat, 0, fdAt, 4, parsed[i].Idat.Length);
                WriteChunk(ms, "fdAT", fdAt);
            }
        }
        WriteChunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    /// <summary>拆解 APNG 为逐帧独立 PNG；非 APNG/损坏返回 null。</summary>
    public static ApngImage? TryDecode(byte[]? bytes)
    {
        if (bytes is not { Length: > 8 } || !bytes.AsSpan(0, 8).SequenceEqual(Signature))
            return null;
        try
        {
            return Decode(bytes);
        }
        catch (Exception ex) when (ex is InvalidDataException or IndexOutOfRangeException
            or ArgumentOutOfRangeException or OverflowException)
        {
            return null;
        }
    }

    private static ApngImage? Decode(byte[] bytes)
    {
        byte[]? ihdr = null;
        var canvasW = 0;
        var canvasH = 0;
        var frames = new List<ApngFrame>();
        (int W, int H, int X, int Y, int DelayMs, int Dispose, int Blend)? pending = null;
        var pendingData = new MemoryStream();
        var pos = 8;
        while (pos + 8 <= bytes.Length)
        {
            var length = ReadBE32(bytes, pos);
            if (length < 0 || pos + 12 + length > bytes.Length) return null;
            var type = System.Text.Encoding.ASCII.GetString(bytes, pos + 4, 4);
            var data = new byte[length];
            Array.Copy(bytes, pos + 8, data, 0, length);
            pos += 12 + length;
            switch (type)
            {
                case "IHDR":
                    ihdr = data;
                    canvasW = ReadBE32(data, 0);
                    canvasH = ReadBE32(data, 4);
                    break;
                case "fcTL":
                    FlushFrame();
                    if (data.Length < 26) return null;
                    var delayNum = (data[20] << 8) | data[21];
                    var delayDen = (data[22] << 8) | data[23];
                    if (delayDen == 0) delayDen = 100;
                    pending = (ReadBE32(data, 4), ReadBE32(data, 8), ReadBE32(data, 12),
                        ReadBE32(data, 16), Math.Clamp(delayNum * 1000 / delayDen, 20, 1000),
                        data[24], data[25]);
                    break;
                case "IDAT":
                    if (pending != null) pendingData.Write(data);
                    break;
                case "fdAT":
                    if (pending != null && data.Length > 4)
                        pendingData.Write(data, 4, data.Length - 4);
                    break;
                case "IEND":
                    FlushFrame();
                    return frames.Count > 1 && canvasW > 0
                        ? new ApngImage(canvasW, canvasH, frames)
                        : null;
            }
        }
        return null;

        void FlushFrame()
        {
            if (pending == null || ihdr == null) return;
            var (w, h, x, y, delayMs, dispose, blend) = pending.Value;
            if (w > 0 && h > 0 && pendingData.Length > 0)
            {
                var frameIhdr = (byte[])ihdr.Clone();
                WriteBE32(frameIhdr, 0, w);
                WriteBE32(frameIhdr, 4, h);
                using var ms = new MemoryStream();
                ms.Write(Signature);
                WriteChunk(ms, "IHDR", frameIhdr);
                WriteChunk(ms, "IDAT", pendingData.ToArray());
                WriteChunk(ms, "IEND", Array.Empty<byte>());
                frames.Add(new ApngFrame(ms.ToArray(), delayMs, x, y, w, h, dispose, blend));
            }
            pending = null;
            pendingData.SetLength(0);
        }
    }

    private static (byte[] Ihdr, byte[] Idat)? ParsePng(byte[] bytes)
    {
        if (bytes.Length <= 8 || !bytes.AsSpan(0, 8).SequenceEqual(Signature)) return null;
        byte[]? ihdr = null;
        using var idat = new MemoryStream();
        var pos = 8;
        while (pos + 8 <= bytes.Length)
        {
            var length = ReadBE32(bytes, pos);
            if (length < 0 || pos + 12 + length > bytes.Length) return null;
            var type = System.Text.Encoding.ASCII.GetString(bytes, pos + 4, 4);
            if (type == "IHDR")
            {
                ihdr = new byte[length];
                Array.Copy(bytes, pos + 8, ihdr, 0, length);
            }
            else if (type == "IDAT")
            {
                idat.Write(bytes, pos + 8, length);
            }
            else if (type == "IEND")
            {
                break;
            }
            pos += 12 + length;
        }
        return ihdr != null && idat.Length > 0 ? (ihdr, idat.ToArray()) : null;
    }

    private static int ReadBE32(byte[] bytes, int offset)
        => (bytes[offset] << 24) | (bytes[offset + 1] << 16)
            | (bytes[offset + 2] << 8) | bytes[offset + 3];

    private static void WriteBE32(byte[] bytes, int offset, int value)
    {
        bytes[offset] = (byte)(value >> 24);
        bytes[offset + 1] = (byte)(value >> 16);
        bytes[offset + 2] = (byte)(value >> 8);
        bytes[offset + 3] = (byte)value;
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var header = new byte[4];
        WriteBE32(header, 0, data.Length);
        stream.Write(header);
        var typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(data);
        var crc = Crc32(typeBytes, data);
        var crcBytes = new byte[4];
        WriteBE32(crcBytes, 0, (int)crc);
        stream.Write(crcBytes);
    }

    private static uint Crc32(byte[] type, byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in type) crc = Update(crc, b);
        foreach (var b in data) crc = Update(crc, b);
        return crc ^ 0xFFFFFFFFu;

        static uint Update(uint crc, byte b)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            return crc;
        }
    }
}
