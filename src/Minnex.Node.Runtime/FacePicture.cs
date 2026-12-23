namespace Minnex.Node.Runtime;

/// <summary>
/// The detection picture: 8-bit sRGB pixels, three interleaved bands, rows top to bottom, upright. The caller
/// decodes it, turns it by its orientation tag and flattens alpha on black. Face boxes and landmarks are fractions of this frame.
/// </summary>
public sealed class FacePicture
{
    public FacePicture(int width, int height, byte[] rgb)
    {
        ArgumentNullException.ThrowIfNull(rgb);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentException("A face picture must have a positive width and height.");
        }

        if (rgb.Length != checked(width * height * 3))
        {
            throw new ArgumentException($"A {width}x{height} face picture needs {width * height * 3} RGB bytes; got {rgb.Length}.", nameof(rgb));
        }

        Width = width;
        Height = height;
        Rgb = rgb;
    }

    public int Width { get; }

    public int Height { get; }

    public byte[] Rgb { get; }

    public int LongEdge => Math.Max(Width, Height);

    /// <summary>
    /// A resized copy by bilinear interpolation on pixel centres, in the 11-bit fixed point of
    /// OpenCV's linear resize, which the detector's half-size pass was measured with. The result is
    /// the same to the byte.
    /// </summary>
    public FacePicture Resize(int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentException("A resized face picture must have a positive width and height.");
        }

        var (columns, columnWeights) = ResizeTaps(width, Width);
        var (rows, rowWeights) = ResizeTaps(height, Height);
        var output = new byte[checked(width * height * 3)];
        var upper = new int[width * 3];
        var lower = new int[width * 3];
        for (var y = 0; y < height; y++)
        {
            HorizontalPass(rows[y], columns, columnWeights, width, upper);
            HorizontalPass(Math.Min(rows[y] + 1, Height - 1), columns, columnWeights, width, lower);
            int b0 = rowWeights[y * 2], b1 = rowWeights[(y * 2) + 1];
            var target = y * width * 3;
            for (var x = 0; x < width * 3; x++)
            {
                var value = (((b0 * (upper[x] >> 4)) >> 16) + ((b1 * (lower[x] >> 4)) >> 16) + 2) >> 2;
                output[target + x] = (byte)Math.Clamp(value, 0, 255);
            }
        }

        return new FacePicture(width, height, output);
    }

    private void HorizontalPass(int row, int[] columns, short[] weights, int width, int[] buffer)
    {
        var source = row * Width * 3;
        for (var x = 0; x < width; x++)
        {
            var left = source + (columns[x] * 3);
            var right = source + (Math.Min(columns[x] + 1, Width - 1) * 3);
            int a0 = weights[x * 2], a1 = weights[(x * 2) + 1];
            for (var band = 0; band < 3; band++)
            {
                buffer[(x * 3) + band] = (Rgb[left + band] * a0) + (Rgb[right + band] * a1);
            }
        }
    }

    /// <summary>Source index and the two 11-bit weights of each output position, as OpenCV computes them.</summary>
    private static (int[] Index, short[] Weights) ResizeTaps(int outputSize, int inputSize)
    {
        var scale = 1.0 / (outputSize / (double)inputSize);
        var index = new int[outputSize];
        var weights = new short[outputSize * 2];
        for (var position = 0; position < outputSize; position++)
        {
            var f = (float)(((position + 0.5) * scale) - 0.5);
            var start = (int)MathF.Floor(f);
            f -= start;
            if (start < 0)
            {
                f = 0;
                start = 0;
            }

            if (start >= inputSize - 1)
            {
                f = 0;
                start = inputSize - 1;
            }

            index[position] = start;
            weights[position * 2] = (short)MathF.Round((1f - f) * 2048f, MidpointRounding.ToEven);
            weights[(position * 2) + 1] = (short)MathF.Round(f * 2048f, MidpointRounding.ToEven);
        }

        return (index, weights);
    }
}
