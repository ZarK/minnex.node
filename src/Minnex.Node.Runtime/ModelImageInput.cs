using System.Text.Json;

namespace Minnex.Node.Runtime;

/// <summary>Decoded 8-bit RGB pixels, interleaved, row after row.</summary>
public sealed record RgbPixels(int Width, int Height, byte[] Data)
{
    public int Stride => Width * 3;
}

/// <summary>
/// How a model's image processor turns a picture into its input, read from its
/// preprocessor_config.json: squeeze to the input size with the bilinear filter, rescale the
/// 8-bit values and normalize each channel. Only the settings the image models use are
/// supported; any other value is rejected when the file is read.
/// </summary>
public sealed class ImagePreprocessor
{
    private const int BilinearResample = 2;
    private const int BicubicResample = 3;

    private readonly float[][] lookup;

    private ImagePreprocessor(int width, int height, double rescaleFactor, bool normalize, float[] mean, float[] std)
    {
        Width = width;
        Height = height;
        lookup = new float[3][];
        for (var channel = 0; channel < 3; channel++)
        {
            lookup[channel] = new float[256];
            for (var value = 0; value < 256; value++)
            {
                var scaled = (float)(value * rescaleFactor);
                lookup[channel][value] = normalize ? (scaled - mean[channel]) / std[channel] : scaled;
            }
        }
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Floats in one image's input tensor: three channels of the input size.</summary>
    public int TensorLength => 3 * Width * Height;

    public static ImagePreprocessor Load(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = document.RootElement;
        var type = root.TryGetProperty("image_processor_type", out var typeElement) ? typeElement.GetString() : null;
        Require(!root.TryGetProperty("do_resize", out var doResize) || doResize.GetBoolean(), "the image must be resized");
        var size = root.GetProperty("size");
        var width = size.GetProperty("width").GetInt32();
        var height = size.GetProperty("height").GetInt32();

        // A missing resample takes the processor's default: bilinear for ViT, bicubic for SigLIP.
        var resample = root.TryGetProperty("resample", out var resampleElement) && resampleElement.ValueKind == JsonValueKind.Number
                ? resampleElement.GetInt32()
                : type == "SiglipImageProcessor" ? BicubicResample : BilinearResample;
        Require(resample == BilinearResample, $"resample {resample} is not supported; only bilinear (2) is");
        Require(!root.TryGetProperty("do_center_crop", out var crop) || crop.ValueKind == JsonValueKind.Null || !crop.GetBoolean(), "center cropping is not supported");
        var rescale = !root.TryGetProperty("do_rescale", out var doRescale) || doRescale.GetBoolean();
        var rescaleFactor = rescale
                ? root.TryGetProperty("rescale_factor", out var factor) ? factor.GetDouble() : 1.0 / 255.0
                : 1.0;
        var normalize = !root.TryGetProperty("do_normalize", out var doNormalize) || doNormalize.GetBoolean();
        var mean = normalize ? ReadTriple(root, "image_mean") : new[] { 0f, 0f, 0f };
        var std = normalize ? ReadTriple(root, "image_std") : new[] { 1f, 1f, 1f };
        return new ImagePreprocessor(width, height, rescaleFactor, normalize, mean, std);
    }

    /// <summary>The model input of a decoded picture, channels first.</summary>
    public void Write(RgbPixels source, Span<float> destination)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (destination.Length < TensorLength)
        {
            throw new ArgumentException($"The destination holds {destination.Length} floats; the input needs {TensorLength}.", nameof(destination));
        }

        var squeezed = ModelImageInput.Resize(source, Width, Height);
        var plane = Width * Height;
        var data = squeezed.Data;
        for (var pixel = 0; pixel < plane; pixel++)
        {
            var offset = pixel * 3;
            destination[pixel] = lookup[0][data[offset]];
            destination[plane + pixel] = lookup[1][data[offset + 1]];
            destination[(2 * plane) + pixel] = lookup[2][data[offset + 2]];
        }
    }

    private static float[] ReadTriple(JsonElement root, string name)
    {
        var values = root.GetProperty(name).EnumerateArray().Select(value => (float)value.GetDouble()).ToArray();
        Require(values.Length == 3, $"{name} must have three values");
        return values;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new NotSupportedException($"preprocessor_config.json is not supported: {message}.");
        }
    }
}

/// <summary>
/// Pictures for image models. The caller decodes the picture to <see cref="RgbPixels"/>; the squeeze to a model's
/// input uses the bilinear filter with the arithmetic of the reference image processor (an
/// antialiased triangle filter, a horizontal then a vertical pass, 22-bit fixed-point weights and
/// 8-bit rounding after each pass), so the model sees the same pixels as in its reference setup.
/// </summary>
public static class ModelImageInput
{
    private const int PrecisionBits = 32 - 8 - 2;

    /// <summary>
    /// Squeezes the picture to <paramref name="width"/> by <paramref name="height"/> with the
    /// bilinear filter. A picture that already has that size is returned as it is.
    /// </summary>
    public static RgbPixels Resize(RgbPixels source, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        var horizontal = source.Width != width;
        var vertical = source.Height != height;
        if (!horizontal && !vertical)
        {
            return source;
        }

        var columns = Coefficients(source.Width, width);
        var rows = Coefficients(source.Height, height);
        var firstRow = rows.Bounds[0];
        var lastRow = rows.Bounds[(height * 2) - 2] + rows.Bounds[(height * 2) - 1];
        RgbPixels stage;
        int rowOffset;
        if (horizontal)
        {
            stage = ResizeRows(source, columns, width, firstRow, lastRow);
            rowOffset = firstRow;
        }
        else
        {
            stage = source;
            rowOffset = 0;
        }

        return vertical ? ResizeColumns(stage, rows, height, rowOffset) : stage;
    }

    private static RgbPixels ResizeRows(RgbPixels source, Kernel kernel, int width, int firstRow, int lastRow)
    {
        var height = lastRow - firstRow;
        var output = new byte[width * height * 3];
        var input = source.Data;
        var inStride = source.Stride;
        for (var y = 0; y < height; y++)
        {
            var inRow = (y + firstRow) * inStride;
            var outRow = y * width * 3;
            for (var x = 0; x < width; x++)
            {
                var start = kernel.Bounds[x * 2];
                var count = kernel.Bounds[(x * 2) + 1];
                var weights = x * kernel.Size;
                int red = 1 << (PrecisionBits - 1), green = red, blue = red;
                for (var tap = 0; tap < count; tap++)
                {
                    var weight = kernel.Weights[weights + tap];
                    var offset = inRow + ((start + tap) * 3);
                    red += input[offset] * weight;
                    green += input[offset + 1] * weight;
                    blue += input[offset + 2] * weight;
                }

                var target = outRow + (x * 3);
                output[target] = Clip(red);
                output[target + 1] = Clip(green);
                output[target + 2] = Clip(blue);
            }
        }

        return new RgbPixels(width, height, output);
    }

    private static RgbPixels ResizeColumns(RgbPixels source, Kernel kernel, int height, int rowOffset)
    {
        var width = source.Width;
        var stride = source.Stride;
        var output = new byte[width * height * 3];
        var input = source.Data;
        for (var y = 0; y < height; y++)
        {
            var start = kernel.Bounds[y * 2] - rowOffset;
            var count = kernel.Bounds[(y * 2) + 1];
            var weights = y * kernel.Size;
            var outRow = y * stride;
            for (var x = 0; x < stride; x += 3)
            {
                int red = 1 << (PrecisionBits - 1), green = red, blue = red;
                for (var tap = 0; tap < count; tap++)
                {
                    var weight = kernel.Weights[weights + tap];
                    var offset = ((start + tap) * stride) + x;
                    red += input[offset] * weight;
                    green += input[offset + 1] * weight;
                    blue += input[offset + 2] * weight;
                }

                output[outRow + x] = Clip(red);
                output[outRow + x + 1] = Clip(green);
                output[outRow + x + 2] = Clip(blue);
            }
        }

        return new RgbPixels(width, height, output);
    }

    /// <summary>
    /// Triangle-filter weights for each output position: the filter widens with the reduction, the
    /// taps are centred on the output pixel's centre, and the weights are normalized and then fixed
    /// to <see cref="PrecisionBits"/> bits with rounding away from zero.
    /// </summary>
    private static Kernel Coefficients(int inSize, int outSize)
    {
        var scale = (double)inSize / outSize;
        var filterScale = Math.Max(scale, 1.0);
        var support = filterScale;
        var size = ((int)Math.Ceiling(support) * 2) + 1;
        var bounds = new int[outSize * 2];
        var weights = new double[outSize * size];
        for (var position = 0; position < outSize; position++)
        {
            var center = (position + 0.5) * scale;
            var total = 0.0;
            var inverse = 1.0 / filterScale;
            var min = (int)(center - support + 0.5);
            if (min < 0)
            {
                min = 0;
            }

            var max = (int)(center + support + 0.5);
            if (max > inSize)
            {
                max = inSize;
            }

            max -= min;
            var row = position * size;
            for (var tap = 0; tap < max; tap++)
            {
                var weight = Triangle((tap + min - center + 0.5) * inverse);
                weights[row + tap] = weight;
                total += weight;
            }

            for (var tap = 0; tap < max; tap++)
            {
                if (total != 0.0)
                {
                    weights[row + tap] /= total;
                }
            }

            bounds[position * 2] = min;
            bounds[(position * 2) + 1] = max;
        }

        var fixedWeights = new int[weights.Length];
        for (var index = 0; index < weights.Length; index++)
        {
            fixedWeights[index] = weights[index] < 0
                    ? (int)(-0.5 + (weights[index] * (1 << PrecisionBits)))
                    : (int)(0.5 + (weights[index] * (1 << PrecisionBits)));
        }

        return new Kernel(bounds, fixedWeights, size);
    }

    private static double Triangle(double x)
    {
        if (x < 0.0)
        {
            x = -x;
        }

        return x < 1.0 ? 1.0 - x : 0.0;
    }

    private static byte Clip(int value)
    {
        if (value >= (1 << PrecisionBits << 8))
        {
            return 255;
        }

        return value <= 0 ? (byte)0 : (byte)(value >> PrecisionBits);
    }

    private sealed record Kernel(int[] Bounds, int[] Weights, int Size);
}
