using System.IO.Compression;

namespace Minnex.Node.Host.Tray;

/// <summary>
/// Draws the Minnex mark for the system tray without any image library. The shapes follow the dashboard mark:
/// a rounded square with the "M" stroke and the accent dot.
/// </summary>
public static class TrayIcon
{
    // The "M" stroke of the mark in a 24 by 24 grid, as straight pieces that come from the curves of the SVG.
    static readonly Lazy<(double X, double Y)[]> Stroke = new(BuildStroke);

    /// <summary>Optical stroke half-width in 24-unit grid coordinates across icon size tiers.</summary>
    public static double OpticalStrokeHalfWidth(int size) => size <= 32 ? 0.95 : size <= 64 ? 0.8 : 0.65;

    /// <summary>Returns <paramref name="size"/> by <paramref name="size"/> pixels as 0xAARRGGBB, row by row from the top.</summary>
    /// <param name="template">When true, draws black on a clear background, for macOS template images.</param>
    public static uint[] RenderArgb(int size, bool template = false)
    {
        if (size is < 8 or > 512) throw new ArgumentOutOfRangeException(nameof(size), "size must be 8 to 512.");

        const int samples = 4;
        var pixels = new uint[size * size];
        var stroke = Stroke.Value;
        var halfWidth = OpticalStrokeHalfWidth(size); // grid units
        for (var py = 0; py < size; py++)
        {
            for (var px = 0; px < size; px++)
            {
                double a = 0, r = 0, g = 0, b = 0;
                for (var sy = 0; sy < samples; sy++)
                {
                    for (var sx = 0; sx < samples; sx++)
                    {
                        var u = (px + (sx + 0.5) / samples) / size; // 0..1
                        var v = (py + (sy + 0.5) / samples) / size;
                        var (cr, cg, cb, ca) = Shade(u, v, stroke, halfWidth, template);
                        a += ca; r += cr * ca; g += cg * ca; b += cb * ca;
                    }
                }

                var count = samples * samples;
                var alpha = a / count;
                if (alpha <= 0) { pixels[py * size + px] = 0; continue; }
                // Shade gives channels in 0..1, so scale them to bytes.
                var red = ToByte(r / a);
                var green = ToByte(g / a);
                var blue = ToByte(b / a);
                pixels[py * size + px] = ((uint)Math.Round(alpha * 255) << 24) | ((uint)red << 16) | ((uint)green << 8) | blue;
            }
        }

        return pixels;
    }

    static byte ToByte(double unit) => (byte)Math.Clamp(Math.Round(unit * 255), 0, 255);

    /// <summary>Returns the icon as network-order ARGB bytes (A, R, G, B for each pixel), as the StatusNotifierItem IconPixmap needs.</summary>
    public static byte[] RenderArgbBytes(int size)
    {
        var pixels = RenderArgb(size);
        var bytes = new byte[pixels.Length * 4];
        for (var i = 0; i < pixels.Length; i++)
        {
            var p = pixels[i];
            bytes[i * 4] = (byte)(p >> 24);
            bytes[i * 4 + 1] = (byte)(p >> 16);
            bytes[i * 4 + 2] = (byte)(p >> 8);
            bytes[i * 4 + 3] = (byte)p;
        }

        return bytes;
    }

    /// <summary>Returns the icon as a PNG file.</summary>
    public static byte[] RenderPng(int size, bool template = false)
    {
        var pixels = RenderArgb(size, template);
        var raw = new byte[size * (size * 4 + 1)];
        var o = 0;
        for (var y = 0; y < size; y++)
        {
            raw[o++] = 0; // filter: none
            for (var x = 0; x < size; x++)
            {
                var p = pixels[y * size + x];
                raw[o++] = (byte)(p >> 16);
                raw[o++] = (byte)(p >> 8);
                raw[o++] = (byte)p;
                raw[o++] = (byte)(p >> 24);
            }
        }

        using var compressed = new MemoryStream();
        using (var z = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            z.Write(raw, 0, raw.Length);

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        WriteBigEndian(header, 0, (uint)size);
        WriteBigEndian(header, 4, (uint)size);
        header[8] = 8; // bit depth
        header[9] = 6; // RGBA
        WriteChunk(png, "IHDR", header);
        WriteChunk(png, "IDAT", compressed.ToArray());
        WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    static (double R, double G, double B, double A) Shade(double u, double v, (double X, double Y)[] stroke, double halfWidth, bool template)
    {
        // u, v in 0..1 over the icon. The mark grid is 24 by 24 with a 2 unit margin so the "M" fills the square.
        var gx = u * 24;
        var gy = v * 24;

        if (template)
        {
            var d = DistanceToPolyline(gx, gy, stroke);
            if (d <= halfWidth) return (0, 0, 0, 1);
            if (InDot(gx, gy)) return (0, 0, 0, 1);
            return (0, 0, 0, 0);
        }

        if (!InRoundedSquare(u, v, 0.2266)) return (0, 0, 0, 0);
        if (InDot(gx, gy)) return (0x95 / 255.0, 0x42 / 255.0, 0x1D / 255.0, 1);
        if (DistanceToPolyline(gx, gy, stroke) <= halfWidth) return (0x2A / 255.0, 0x21 / 255.0, 0x18 / 255.0, 1);
        return (0xF7 / 255.0, 0xF2 / 255.0, 0xE4 / 255.0, 1);
    }

    static bool InDot(double gx, double gy)
    {
        var dx = gx - 19;
        var dy = gy - 18.155;
        return dx * dx + dy * dy <= 1.4 * 1.4;
    }

    static bool InRoundedSquare(double u, double v, double radius)
    {
        var x = Math.Abs(u - 0.5) - (0.5 - radius);
        var y = Math.Abs(v - 0.5) - (0.5 - radius);
        if (x <= 0 || y <= 0) return Math.Abs(u - 0.5) <= 0.5 && Math.Abs(v - 0.5) <= 0.5;
        return x * x + y * y <= radius * radius;
    }

    static double DistanceToPolyline(double x, double y, (double X, double Y)[] line)
    {
        var best = double.MaxValue;
        for (var i = 1; i < line.Length; i++)
        {
            var (ax, ay) = line[i - 1];
            var (bx, by) = line[i];
            var dx = bx - ax;
            var dy = by - ay;
            var len2 = dx * dx + dy * dy;
            var t = len2 == 0 ? 0 : Math.Clamp(((x - ax) * dx + (y - ay) * dy) / len2, 0, 1);
            var cx = ax + t * dx - x;
            var cy = ay + t * dy - y;
            best = Math.Min(best, cx * cx + cy * cy);
        }

        return Math.Sqrt(best);
    }

    static (double X, double Y)[] BuildStroke()
    {
        var points = new List<(double, double)>();
        void Line(double x, double y) => points.Add((x, y));
        void Curve(double x0, double y0, double x1, double y1, double x2, double y2, double x3, double y3)
        {
            for (var i = 1; i <= 16; i++)
            {
                var t = i / 16.0;
                var m = 1 - t;
                points.Add((
                    m * m * m * x0 + 3 * m * m * t * x1 + 3 * m * t * t * x2 + t * t * t * x3,
                    m * m * m * y0 + 3 * m * m * t * y1 + 3 * m * t * t * y2 + t * t * t * y3));
            }
        }

        // M5 19.5 V7.2 C5 5.4 6.2 4.6 7.4 6 L13.6 14 C14.6 15.5 14.05 17 12 17 C9.95 17 9.4 15.5 10.4 14 L16.6 6 C17.8 4.6 19 5.4 19 7.2 V16
        Line(5, 19.5);
        Line(5, 7.2);
        Curve(5, 7.2, 5, 5.4, 6.2, 4.6, 7.4, 6);
        Line(13.6, 14);
        Curve(13.6, 14, 14.6, 15.5, 14.05, 17, 12, 17);
        Curve(12, 17, 9.95, 17, 9.4, 15.5, 10.4, 14);
        Line(16.6, 6);
        Curve(16.6, 6, 17.8, 4.6, 19, 5.4, 19, 7.2);
        Line(19, 16);
        return [.. points];
    }

    static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var length = new byte[4];
        WriteBigEndian(length, 0, (uint)data.Length);
        stream.Write(length);
        var body = new byte[4 + data.Length];
        for (var i = 0; i < 4; i++) body[i] = (byte)type[i];
        data.CopyTo(body, 4);
        stream.Write(body);
        var crc = new byte[4];
        WriteBigEndian(crc, 0, Crc32(body));
        stream.Write(crc);
    }

    static void WriteBigEndian(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }

        return ~crc;
    }
}
