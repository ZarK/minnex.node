namespace Minnex.Node.Runtime;

/// <summary>An 8-bit picture in blue, green, red order, three bytes per pixel, row after row.</summary>
public sealed record BgrPixels(int Width, int Height, byte[] Data)
{
    public int Stride => Width * 3;

    public static BgrPixels Create(int width, int height) => new(width, height, new byte[checked(width * height * 3)]);
}

/// <summary>
/// The pixel operations of text reading, with the arithmetic of the reference pipeline (OpenCV):
/// the bilinear resize of 8-bit pictures (11-bit fixed-point weights), the cubic perspective warp that
/// cuts a text line out of a picture (sample positions in 1/32 pixel, 15-bit fixed-point weights, edge
/// pixels repeated past the border), and quarter and half turns.
/// </summary>
public static class TextLinePixels
{
    private const int ResizeCoefficientScale = 1 << 11;
    private const int WarpSteps = 32;
    private const int WarpCoefficientBits = 15;
    private const int WarpCoefficientScale = 1 << WarpCoefficientBits;

    /// <summary>The fixed-point cubic weights of every 1/32-pixel position pair, 16 per pair, summing to 2^15.</summary>
    private static readonly int[] CubicWeights = BuildCubicWeights();

    /// <summary>
    /// The picture resized to <paramref name="width"/> x <paramref name="height"/> with the bilinear
    /// filter: each output pixel samples the two nearest source pixels in each direction at the
    /// position of its centre, with 11-bit weights, edge pixels repeated.
    /// </summary>
    public static BgrPixels Resize(BgrPixels source, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        if (source.Width == width && source.Height == height)
        {
            return source;
        }

        var scaleX = source.Width / (double)width;
        var scaleY = source.Height / (double)height;
        var sourceColumn = new int[width];
        var columnWeights = new int[width * 2];
        for (var x = 0; x < width; x++)
        {
            var position = (float)(((x + 0.5) * scaleX) - 0.5);
            var column = (int)Math.Floor(position);
            var fraction = position - column;
            if (column < 0)
            {
                fraction = 0;
                column = 0;
            }

            if (column >= source.Width - 1)
            {
                fraction = 0;
                column = source.Width - 1;
            }

            sourceColumn[x] = column;
            columnWeights[2 * x] = RoundToShort((1f - fraction) * ResizeCoefficientScale);
            columnWeights[(2 * x) + 1] = RoundToShort(fraction * ResizeCoefficientScale);
        }

        // Rows of horizontally resized values, kept while the output rows need them.
        var target = BgrPixels.Create(width, height);
        var above = new int[width * 3];
        var below = new int[width * 3];
        var aboveRow = int.MinValue;
        var belowRow = int.MinValue;
        for (var y = 0; y < height; y++)
        {
            var position = (float)(((y + 0.5) * scaleY) - 0.5);
            var row = (int)Math.Floor(position);
            var fraction = position - row;
            var top = Math.Clamp(row, 0, source.Height - 1);
            var bottom = Math.Clamp(row + 1, 0, source.Height - 1);
            var topWeight = RoundToShort((1f - fraction) * ResizeCoefficientScale);
            var bottomWeight = RoundToShort(fraction * ResizeCoefficientScale);
            if (aboveRow != top)
            {
                if (belowRow == top)
                {
                    (above, below) = (below, above);
                    (aboveRow, belowRow) = (belowRow, aboveRow);
                }
                else
                {
                    ResizeRow(source, top, sourceColumn, columnWeights, above);
                    aboveRow = top;
                }
            }

            if (belowRow != bottom)
            {
                if (bottom == aboveRow)
                {
                    Array.Copy(above, below, above.Length);
                }
                else
                {
                    ResizeRow(source, bottom, sourceColumn, columnWeights, below);
                }

                belowRow = bottom;
            }

            var output = target.Data.AsSpan(y * target.Stride, target.Stride);
            for (var index = 0; index < output.Length; index++)
            {
                // (top >> 4) x weight >> 16, twice, then a rounding shift by 2: the 8-bit bilinear rows of the reference.
                var value = (((above[index] >> 4) * topWeight) >> 16) + (((below[index] >> 4) * bottomWeight) >> 16);
                output[index] = (byte)Math.Clamp((value + 2) >> 2, 0, 255);
            }
        }

        return target;
    }

    /// <summary>
    /// Cuts the quadrilateral <paramref name="corners"/> (top left, top right, bottom right, bottom
    /// left, in pixels of <paramref name="source"/>) out as a <paramref name="width"/> x
    /// <paramref name="height"/> picture: the perspective transform that takes the corners to the
    /// picture's corners, sampled with the cubic filter at 1/32-pixel positions, edge pixels repeated.
    /// </summary>
    public static BgrPixels Warp(BgrPixels source, IReadOnlyList<TextPoint> corners, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        var forward = PerspectiveTransform(
                corners,
                new[] { new TextPoint(0, 0), new TextPoint(width, 0), new TextPoint(width, height), new TextPoint(0, height) });
        var m = Invert(forward);
        var target = BgrPixels.Create(width, height);
        var data = source.Data;
        var stride = source.Stride;
        var lastColumn = source.Width - 1;
        var lastRow = source.Height - 1;
        Span<int> offsets = stackalloc int[16];
        for (var y = 0; y < height; y++)
        {
            var x0 = (m[1] * y) + m[2];
            var y0 = (m[4] * y) + m[5];
            var w0 = (m[7] * y) + m[8];
            var output = target.Data.AsSpan(y * target.Stride, target.Stride);
            for (var x = 0; x < width; x++)
            {
                var w = w0 + (m[6] * x);
                w = w != 0 ? WarpSteps / w : 0;
                var fx = Math.Clamp((x0 + (m[0] * x)) * w, int.MinValue, int.MaxValue);
                var fy = Math.Clamp((y0 + (m[3] * x)) * w, int.MinValue, int.MaxValue);
                var ix = (int)Math.Round(fx, MidpointRounding.ToEven);
                var iy = (int)Math.Round(fy, MidpointRounding.ToEven);
                var column = ix >> 5;
                var row = iy >> 5;
                var weights = CubicWeights.AsSpan(((iy & (WarpSteps - 1)) * WarpSteps * 16) + ((ix & (WarpSteps - 1)) * 16), 16);
                for (var i = 0; i < 4; i++)
                {
                    var sampleRow = Math.Clamp(row - 1 + i, 0, lastRow) * stride;
                    for (var j = 0; j < 4; j++)
                    {
                        offsets[(i * 4) + j] = sampleRow + (Math.Clamp(column - 1 + j, 0, lastColumn) * 3);
                    }
                }

                for (var channel = 0; channel < 3; channel++)
                {
                    var sum = 0;
                    for (var k = 0; k < 16; k++)
                    {
                        sum += data[offsets[k] + channel] * weights[k];
                    }

                    output[(x * 3) + channel] = (byte)Math.Clamp((sum + (1 << (WarpCoefficientBits - 1))) >> WarpCoefficientBits, 0, 255);
                }
            }
        }

        return target;
    }

    /// <summary>The picture turned a quarter counter-clockwise: its right column becomes its top row.</summary>
    public static BgrPixels RotateCounterClockwise(BgrPixels source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var target = BgrPixels.Create(source.Height, source.Width);
        for (var y = 0; y < target.Height; y++)
        {
            for (var x = 0; x < target.Width; x++)
            {
                var from = (x * source.Stride) + ((source.Width - 1 - y) * 3);
                var to = (y * target.Stride) + (x * 3);
                target.Data[to] = source.Data[from];
                target.Data[to + 1] = source.Data[from + 1];
                target.Data[to + 2] = source.Data[from + 2];
            }
        }

        return target;
    }

    /// <summary>The picture turned half a turn.</summary>
    public static BgrPixels RotateHalfTurn(BgrPixels source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var target = BgrPixels.Create(source.Width, source.Height);
        var pixels = source.Width * source.Height;
        for (var pixel = 0; pixel < pixels; pixel++)
        {
            var from = pixel * 3;
            var to = (pixels - 1 - pixel) * 3;
            target.Data[to] = source.Data[from];
            target.Data[to + 1] = source.Data[from + 1];
            target.Data[to + 2] = source.Data[from + 2];
        }

        return target;
    }

    /// <summary>
    /// The 3 x 3 perspective transform, row after row, that takes the four <paramref name="from"/>
    /// points to the four <paramref name="to"/> points, with its last element 1.
    /// </summary>
    internal static double[] PerspectiveTransform(IReadOnlyList<TextPoint> from, IReadOnlyList<TextPoint> to)
    {
        // Eight equations in the eight unknowns a..h of x' = (a x + b y + c) / (g x + h y + 1), y' = (d x + e y + f) / (g x + h y + 1).
        var a = new double[8, 9];
        for (var i = 0; i < 4; i++)
        {
            var (x, y) = (from[i].X, from[i].Y);
            var (u, v) = (to[i].X, to[i].Y);
            a[i, 0] = x;
            a[i, 1] = y;
            a[i, 2] = 1;
            a[i, 6] = -x * u;
            a[i, 7] = -y * u;
            a[i, 8] = u;
            a[i + 4, 3] = x;
            a[i + 4, 4] = y;
            a[i + 4, 5] = 1;
            a[i + 4, 6] = -x * v;
            a[i + 4, 7] = -y * v;
            a[i + 4, 8] = v;
        }

        for (var column = 0; column < 8; column++)
        {
            var pivot = column;
            for (var row = column + 1; row < 8; row++)
            {
                if (Math.Abs(a[row, column]) > Math.Abs(a[pivot, column]))
                {
                    pivot = row;
                }
            }

            if (a[pivot, column] == 0)
            {
                throw new ArgumentException("The points do not define a perspective transform.");
            }

            for (var k = 0; k < 9; k++)
            {
                (a[column, k], a[pivot, k]) = (a[pivot, k], a[column, k]);
            }

            for (var row = 0; row < 8; row++)
            {
                if (row == column || a[row, column] == 0)
                {
                    continue;
                }

                var factor = a[row, column] / a[column, column];
                for (var k = column; k < 9; k++)
                {
                    a[row, k] -= factor * a[column, k];
                }
            }
        }

        var m = new double[9];
        for (var i = 0; i < 8; i++)
        {
            m[i] = a[i, 8] / a[i, i];
        }

        m[8] = 1;
        return m;
    }

    internal static double[] Invert(double[] m)
    {
        var determinant = (m[0] * ((m[4] * m[8]) - (m[5] * m[7]))) - (m[1] * ((m[3] * m[8]) - (m[5] * m[6]))) + (m[2] * ((m[3] * m[7]) - (m[4] * m[6])));
        if (determinant == 0)
        {
            throw new ArgumentException("The transform cannot be inverted.");
        }

        var scale = 1 / determinant;
        return new[]
        {
            ((m[4] * m[8]) - (m[5] * m[7])) * scale,
            ((m[2] * m[7]) - (m[1] * m[8])) * scale,
            ((m[1] * m[5]) - (m[2] * m[4])) * scale,
            ((m[5] * m[6]) - (m[3] * m[8])) * scale,
            ((m[0] * m[8]) - (m[2] * m[6])) * scale,
            ((m[2] * m[3]) - (m[0] * m[5])) * scale,
            ((m[3] * m[7]) - (m[4] * m[6])) * scale,
            ((m[1] * m[6]) - (m[0] * m[7])) * scale,
            ((m[0] * m[4]) - (m[1] * m[3])) * scale,
        };
    }

    private static void ResizeRow(BgrPixels source, int row, int[] sourceColumn, int[] columnWeights, int[] output)
    {
        var data = source.Data.AsSpan(row * source.Stride, source.Stride);
        var last = source.Width - 1;
        for (var x = 0; x < sourceColumn.Length; x++)
        {
            var left = sourceColumn[x] * 3;
            var right = Math.Min(sourceColumn[x] + 1, last) * 3;
            var leftWeight = columnWeights[2 * x];
            var rightWeight = columnWeights[(2 * x) + 1];
            for (var channel = 0; channel < 3; channel++)
            {
                output[(x * 3) + channel] = (data[left + channel] * leftWeight) + (data[right + channel] * rightWeight);
            }
        }
    }

    private static int RoundToShort(float value) => Math.Clamp((int)Math.Round(value, MidpointRounding.ToEven), short.MinValue, short.MaxValue);

    private static int[] BuildCubicWeights()
    {
        var oneDimensional = new float[WarpSteps * 4];
        for (var step = 0; step < WarpSteps; step++)
        {
            var x = step / (float)WarpSteps;
            const float A = -0.75f;
            var c0 = ((((A * (x + 1)) - (5 * A)) * (x + 1)) + (8 * A)) * (x + 1) - (4 * A);
            var c1 = ((((A + 2) * x) - (A + 3)) * x * x) + 1;
            var c2 = ((((A + 2) * (1 - x)) - (A + 3)) * (1 - x) * (1 - x)) + 1;
            oneDimensional[(step * 4) + 0] = c0;
            oneDimensional[(step * 4) + 1] = c1;
            oneDimensional[(step * 4) + 2] = c2;
            oneDimensional[(step * 4) + 3] = 1f - c0 - c1 - c2;
        }

        var weights = new int[WarpSteps * WarpSteps * 16];
        for (var i = 0; i < WarpSteps; i++)
        {
            for (var j = 0; j < WarpSteps; j++)
            {
                var table = weights.AsSpan(((i * WarpSteps) + j) * 16, 16);
                var sum = 0;
                for (var k1 = 0; k1 < 4; k1++)
                {
                    var vy = oneDimensional[(i * 4) + k1];
                    for (var k2 = 0; k2 < 4; k2++)
                    {
                        var v = vy * oneDimensional[(j * 4) + k2];
                        table[(k1 * 4) + k2] = RoundToShort(v * WarpCoefficientScale);
                        sum += table[(k1 * 4) + k2];
                    }
                }

                // The weights must sum to one exactly: the difference goes to the largest (or the smallest)
                // weight of the reference's correction block, taps +1 and +2 in both directions.
                if (sum != WarpCoefficientScale)
                {
                    var difference = sum - WarpCoefficientScale;
                    int largest = 10, smallest = 10;
                    for (var k1 = 2; k1 < 4; k1++)
                    {
                        for (var k2 = 2; k2 < 4; k2++)
                        {
                            var index = (k1 * 4) + k2;
                            if (table[index] < table[smallest])
                            {
                                smallest = index;
                            }
                            else if (table[index] > table[largest])
                            {
                                largest = index;
                            }
                        }
                    }

                    if (difference < 0)
                    {
                        table[largest] -= difference;
                    }
                    else
                    {
                        table[smallest] -= difference;
                    }
                }
            }
        }

        return weights;
    }
}
