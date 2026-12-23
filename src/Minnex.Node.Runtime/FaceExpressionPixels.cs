using System.Buffers;

namespace Minnex.Node.Runtime;

/// <summary>
/// The crop a face is read from: a square around the face's centre with twice its larger side, black
/// where it runs past the picture, resized to 320 px. The resize is Pillow's bicubic filter in its
/// 8-bit fixed point (a horizontal then a vertical pass, each with the filter widened by the scale
/// when shrinking), so a crop is the same to the byte as the one the readings were measured on.
/// </summary>
public static class ExpressionCrop
{
    public const int Size = 320;

    /// <summary>Fixed-point bits of the resize weights: 32 bits minus 8 for the value and 2 for the filter's overshoot.</summary>
    private const int PrecisionBits = 32 - 8 - 2;

    /// <summary>
    /// The crop of a face in pixels of a picture: from the centre minus the face's larger side to the
    /// centre plus it, each edge cut to a whole pixel toward zero. It may run past the picture.
    /// </summary>
    public static PixelRectangle RectangleOf(FaceBox box, int pictureWidth, int pictureHeight)
    {
        var centreX = box.CenterX * pictureWidth;
        var centreY = box.CenterY * pictureHeight;
        var half = Math.Max(box.Width * pictureWidth, box.Height * pictureHeight);
        return new PixelRectangle((int)(centreX - half), (int)(centreY - half), (int)(centreX + half), (int)(centreY + half));
    }

    /// <summary>The number of bytes of a crop.</summary>
    public const int Bytes = Size * Size * 3;

    /// <summary>The crop of a picture resized to <see cref="Size"/> px square: RGB bytes, rows top to bottom.</summary>
    public static byte[] Cut(FacePicture picture, PixelRectangle crop)
    {
        var output = new byte[Bytes];
        Cut(picture, crop, output);
        return output;
    }

    /// <summary>Writes the crop of a picture, <see cref="Bytes"/> RGB bytes, into <paramref name="output"/>.</summary>
    public static void Cut(FacePicture picture, PixelRectangle crop, Span<byte> output)
    {
        ArgumentNullException.ThrowIfNull(picture);
        if (crop.Width <= 0 || crop.Height <= 0)
        {
            throw new ArgumentException("A face crop must have a positive size.", nameof(crop));
        }

        if (output.Length < Bytes)
        {
            throw new ArgumentException($"A crop needs {Bytes} bytes.", nameof(output));
        }

        var (columns, columnKernel, columnTaps) = Coefficients(crop.Width, Size);
        var (rows, rowKernel, rowTaps) = Coefficients(crop.Height, Size);
        var horizontal = crop.Width != Size;
        var vertical = crop.Height != Size;

        // The rows of the crop the vertical pass reads; the horizontal pass makes only those, into the output
        // when no vertical pass follows.
        var first = vertical ? rows[0] : 0;
        var last = vertical ? rows[(Size - 1) * 2] + rows[((Size - 1) * 2) + 1] : crop.Height;
        var width = horizontal ? Size : crop.Width;
        var rented = vertical ? ArrayPool<byte>.Shared.Rent((last - first) * width * 3) : null;
        try
        {
            var pass = vertical ? rented.AsSpan(0, (last - first) * width * 3) : output[..Bytes];
            pass.Clear();
            HorizontalPass(picture, crop, first, last, width, horizontal, columns, columnKernel, columnTaps, pass);
            if (vertical)
            {
                VerticalPass(pass, first, rows, rowKernel, rowTaps, output);
            }
        }
        finally
        {
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static void HorizontalPass(FacePicture picture, PixelRectangle crop, int first, int last, int width, bool horizontal, int[] columns, int[] columnKernel, int columnTaps, Span<byte> pass)
    {
        for (var y = first; y < last; y++)
        {
            var sourceY = crop.Top + y;
            var target = (y - first) * width * 3;
            if (sourceY < 0 || sourceY >= picture.Height)
            {
                // A row past the picture is black, and so is every value made from it.
                continue;
            }

            var sourceRow = sourceY * picture.Width * 3;
            if (!horizontal)
            {
                for (var x = 0; x < width; x++)
                {
                    var sourceX = crop.Left + x;
                    if (sourceX >= 0 && sourceX < picture.Width)
                    {
                        pass[target + (x * 3)] = picture.Rgb[sourceRow + (sourceX * 3)];
                        pass[target + (x * 3) + 1] = picture.Rgb[sourceRow + (sourceX * 3) + 1];
                        pass[target + (x * 3) + 2] = picture.Rgb[sourceRow + (sourceX * 3) + 2];
                    }
                }

                continue;
            }

            for (var x = 0; x < Size; x++)
            {
                // Taps past the picture read black and add nothing.
                var start = crop.Left + columns[x * 2];
                var from = Math.Max(0, -start);
                var to = Math.Min(columns[(x * 2) + 1], picture.Width - start);
                int red = 1 << (PrecisionBits - 1), green = red, blue = red;
                for (var tap = from; tap < to; tap++)
                {
                    var weight = columnKernel[(x * columnTaps) + tap];
                    var at = sourceRow + ((start + tap) * 3);
                    red += picture.Rgb[at] * weight;
                    green += picture.Rgb[at + 1] * weight;
                    blue += picture.Rgb[at + 2] * weight;
                }

                pass[target + (x * 3)] = Clip(red);
                pass[target + (x * 3) + 1] = Clip(green);
                pass[target + (x * 3) + 2] = Clip(blue);
            }
        }
    }

    private static void VerticalPass(ReadOnlySpan<byte> pass, int first, int[] rows, int[] rowKernel, int rowTaps, Span<byte> output)
    {
        for (var y = 0; y < Size; y++)
        {
            var start = rows[y * 2] - first;
            var count = rows[(y * 2) + 1];
            for (var x = 0; x < Size; x++)
            {
                int red = 1 << (PrecisionBits - 1), green = red, blue = red;
                for (var tap = 0; tap < count; tap++)
                {
                    var weight = rowKernel[(y * rowTaps) + tap];
                    var at = (((start + tap) * Size) + x) * 3;
                    red += pass[at] * weight;
                    green += pass[at + 1] * weight;
                    blue += pass[at + 2] * weight;
                }

                var target = ((y * Size) + x) * 3;
                output[target] = Clip(red);
                output[target + 1] = Clip(green);
                output[target + 2] = Clip(blue);
            }
        }
    }

    /// <summary>
    /// The taps of each output position (first input index and count, in pairs) and their weights in
    /// fixed point, <paramref name="taps"/> per position: Pillow's bicubic filter (a = -0.5, support 2)
    /// centred on the output pixel's centre, widened by the scale when shrinking, normalized to sum 1.
    /// </summary>
    private static (int[] Bounds, int[] Kernel, int Taps) Coefficients(int inputSize, int outputSize)
    {
        var scale = (double)inputSize / outputSize;
        var filterScale = Math.Max(scale, 1.0);
        var support = 2.0 * filterScale;
        var taps = ((int)Math.Ceiling(support) * 2) + 1;
        var bounds = new int[outputSize * 2];
        var kernel = new int[outputSize * taps];
        var weights = new double[taps];
        for (var position = 0; position < outputSize; position++)
        {
            var centre = (position + 0.5) * scale;
            var inverse = 1.0 / filterScale;
            var start = Math.Max(0, (int)(centre - support + 0.5));
            var end = Math.Min(inputSize, (int)(centre + support + 0.5));
            var count = end - start;
            var sum = 0.0;
            for (var tap = 0; tap < count; tap++)
            {
                var weight = Bicubic((tap + start - centre + 0.5) * inverse);
                weights[tap] = weight;
                sum += weight;
            }

            for (var tap = 0; tap < count; tap++)
            {
                var weight = sum != 0.0 ? weights[tap] / sum : weights[tap];
                kernel[(position * taps) + tap] = weight < 0
                        ? (int)(-0.5 + (weight * (1 << PrecisionBits)))
                        : (int)(0.5 + (weight * (1 << PrecisionBits)));
            }

            bounds[position * 2] = start;
            bounds[(position * 2) + 1] = count;
        }

        return (bounds, kernel, taps);
    }

    private static double Bicubic(double x)
    {
        const double a = -0.5;
        x = Math.Abs(x);
        if (x < 1.0)
        {
            return ((((a + 2.0) * x) - (a + 3.0)) * x * x) + 1;
        }

        return x < 2.0 ? ((((x - 5) * x) + 8) * x - 4) * a : 0.0;
    }

    private static byte Clip(int value) => (byte)Math.Clamp(value >> PrecisionBits, 0, 255);
}

/// <summary>
/// Bilinear sampling of an 8-bit RGB picture through an affine map from output to input pixels, as
/// OpenCV's warpAffine does it: positions in fixed point to 1/32 of a pixel, weights in 1/32768, the
/// value rounded to 8 bits. The models' inputs are sampled this way, like the pipeline the readings
/// were measured with.
/// </summary>
public static class BilinearWarp
{
    private const int InterBits = 5;
    private const int InterTabSize = 1 << InterBits;
    private const int AbBits = 10;
    private const int AbScale = 1 << AbBits;
    private const int CoefficientBits = 15;

    /// <summary>
    /// Samples <paramref name="width"/> x <paramref name="height"/> RGB pixels; output pixel (x, y) reads
    /// the input at (m0 x + m1 y + m2, m3 x + m4 y + m5). Past the picture it reads black, or the nearest
    /// edge pixel when <paramref name="replicateEdges"/> is set.
    /// </summary>
    public static byte[] Sample(ReadOnlySpan<byte> rgb, int sourceWidth, int sourceHeight, ReadOnlySpan<double> map, int width, int height, bool replicateEdges)
    {
        var output = new byte[width * height * 3];
        Sample(rgb, sourceWidth, sourceHeight, map, width, height, replicateEdges, output);
        return output;
    }

    /// <summary>Samples into <paramref name="output"/>, which must hold <paramref name="width"/> x <paramref name="height"/> x 3 bytes.</summary>
    public static void Sample(ReadOnlySpan<byte> rgb, int sourceWidth, int sourceHeight, ReadOnlySpan<double> map, int width, int height, bool replicateEdges, Span<byte> output)
    {
        if (map.Length != 6)
        {
            throw new ArgumentException("An affine map has six values.", nameof(map));
        }

        if (rgb.Length != sourceWidth * sourceHeight * 3)
        {
            throw new ArgumentException("The picture must hold three bytes per pixel.", nameof(rgb));
        }

        if (output.Length < width * height * 3)
        {
            throw new ArgumentException("The output must hold three bytes per pixel.", nameof(output));
        }

        output = output[..(width * height * 3)];
        output.Clear();
        var columnX = new int[width];
        var columnY = new int[width];
        for (var x = 0; x < width; x++)
        {
            columnX[x] = RoundToInt(map[0] * x * AbScale);
            columnY[x] = RoundToInt(map[3] * x * AbScale);
        }

        const int roundDelta = AbScale / InterTabSize / 2;
        for (var y = 0; y < height; y++)
        {
            var rowX = RoundToInt(((map[1] * y) + map[2]) * AbScale) + roundDelta;
            var rowY = RoundToInt(((map[4] * y) + map[5]) * AbScale) + roundDelta;
            for (var x = 0; x < width; x++)
            {
                var fixedX = (rowX + columnX[x]) >> (AbBits - InterBits);
                var fixedY = (rowY + columnY[x]) >> (AbBits - InterBits);
                var sourceX = fixedX >> InterBits;
                var sourceY = fixedY >> InterBits;
                var fractionX = fixedX & (InterTabSize - 1);
                var fractionY = fixedY & (InterTabSize - 1);
                var target = ((y * width) + x) * 3;
                if (!replicateEdges && (sourceX >= sourceWidth || sourceX + 1 < 0 || sourceY >= sourceHeight || sourceY + 1 < 0))
                {
                    continue;
                }

                // The weights of the four neighbours in 1/32768: (1 - fy)(1 - fx), (1 - fy) fx, fy (1 - fx), fy fx.
                var w00 = (InterTabSize - fractionY) * (InterTabSize - fractionX) * 32;
                var w01 = (InterTabSize - fractionY) * fractionX * 32;
                var w10 = fractionY * (InterTabSize - fractionX) * 32;
                var w11 = fractionY * fractionX * 32;
                if ((uint)sourceX < (uint)(sourceWidth - 1) && (uint)sourceY < (uint)(sourceHeight - 1))
                {
                    // All four neighbours inside the picture.
                    var top = ((sourceY * sourceWidth) + sourceX) * 3;
                    var bottom = top + (sourceWidth * 3);
                    for (var band = 0; band < 3; band++)
                    {
                        var sum = (rgb[top + band] * w00) + (rgb[top + 3 + band] * w01) + (rgb[bottom + band] * w10) + (rgb[bottom + 3 + band] * w11);
                        output[target + band] = (byte)((sum + (1 << (CoefficientBits - 1))) >> CoefficientBits);
                    }

                    continue;
                }

                var x0 = Edge(sourceX, sourceWidth, replicateEdges);
                var x1 = Edge(sourceX + 1, sourceWidth, replicateEdges);
                var y0 = Edge(sourceY, sourceHeight, replicateEdges);
                var y1 = Edge(sourceY + 1, sourceHeight, replicateEdges);
                for (var band = 0; band < 3; band++)
                {
                    var sum = (Value(rgb, sourceWidth, x0, y0, band) * w00) + (Value(rgb, sourceWidth, x1, y0, band) * w01)
                            + (Value(rgb, sourceWidth, x0, y1, band) * w10) + (Value(rgb, sourceWidth, x1, y1, band) * w11);
                    output[target + band] = (byte)Math.Clamp((sum + (1 << (CoefficientBits - 1))) >> CoefficientBits, 0, 255);
                }
            }
        }
    }

    /// <summary>An input index inside the picture: the nearest edge when replicating, else -1 past the picture.</summary>
    private static int Edge(int index, int size, bool replicate) =>
            index >= 0 && index < size ? index : replicate ? Math.Clamp(index, 0, size - 1) : -1;

    private static int Value(ReadOnlySpan<byte> rgb, int width, int x, int y, int band) =>
            x < 0 || y < 0 ? 0 : rgb[(((y * width) + x) * 3) + band];

    private static int RoundToInt(double value) => (int)Math.Round(value, MidpointRounding.ToEven);
}
