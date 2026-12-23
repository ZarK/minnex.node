namespace Minnex.Node.Runtime;

/// <summary>
/// CopyNCE ViT-S/16 224 copy-detection descriptors: squeezes each tier picture to 224 x 224 with a Lanczos3 filter
/// without keeping the aspect ratio, normalizes each RGB channel with the ImageNet mean and standard deviation, runs
/// batches of 16 on the model lane, and returns one L2-normalized 512-float descriptor per picture.
/// </summary>
public sealed class CopyDescriptorEncoder
{
    public const string InputName = "image";
    public const string OutputName = "descriptor";
    public const int InputSize = 224;
    public const int Dimensions = 512;
    public const int BatchSize = 16;
    public const int TensorLength = 3 * InputSize * InputSize;

    private const int LanczosLobes = 3;
    private static readonly float[] Mean = [0.485f, 0.456f, 0.406f];
    private static readonly float[] Std = [0.229f, 0.224f, 0.225f];
    private static readonly float[][] Lookup = Enumerable.Range(0, 3)
            .Select(band => Enumerable.Range(0, 256).Select(value => ((value / 255f) - Mean[band]) / Std[band]).ToArray())
            .ToArray();

    private readonly ModelRuntime runtime;
    private readonly string modelPath;

    public CopyDescriptorEncoder(ModelRuntime runtime, VerifiedModel model)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(model);
        this.runtime = runtime;
        modelPath = model.PathOf(ModelFileRole.Model);
        ModelId = model.Id;
    }

    public string ModelId { get; }

    /// <summary>
    /// Verifies the pinned copy-detection model and opens an encoder on it. Throws
    /// <see cref="ModelUnavailableException"/> when the model is not installed or does not match its pin.
    /// </summary>
    public static CopyDescriptorEncoder Open(ModelRuntime runtime, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return new CopyDescriptorEncoder(runtime, runtime.Registry.Verify(ModelCatalog.CopyNceId, cancellationToken));
    }

    /// <summary>Starts creating the session of the descriptor model, so the first batch does not wait for it.</summary>
    public void PrepareSession() => runtime.PrepareSession(modelPath);

    /// <summary>The model input of decoded 8-bit RGB pixels, channels first.</summary>
    public static float[] Prepare(RgbPixels pixels)
    {
        var input = new float[TensorLength];
        FillInput(pixels, input);
        return input;
    }

    /// <summary>
    /// Squeezes <paramref name="pixels"/> to 224 x 224 with a separable Lanczos3 filter without keeping its aspect
    /// ratio, then writes planar RGB normalized with the ImageNet mean and standard deviation.
    /// </summary>
    public static void FillInput(RgbPixels pixels, Span<float> input)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentOutOfRangeException.ThrowIfLessThan(pixels.Width, 1, nameof(pixels));
        ArgumentOutOfRangeException.ThrowIfLessThan(pixels.Height, 1, nameof(pixels));
        ArgumentNullException.ThrowIfNull(pixels.Data);
        var expectedBytes = checked(pixels.Width * pixels.Height * 3);
        if (pixels.Data.Length < expectedBytes)
        {
            throw new ArgumentException($"The picture holds {pixels.Data.Length} bytes; {pixels.Width} x {pixels.Height} RGB needs {expectedBytes}.", nameof(pixels));
        }

        if (input.Length < TensorLength)
        {
            throw new ArgumentException($"The destination holds {input.Length} floats; the input needs {TensorLength}.", nameof(input));
        }

        var square = ResizeLanczos3(pixels, InputSize, InputSize);
        const int plane = InputSize * InputSize;
        var data = square.Data;
        for (var index = 0; index < plane; index++)
        {
            var offset = index * 3;
            input[index] = Lookup[0][data[offset]];
            input[plane + index] = Lookup[1][data[offset + 1]];
            input[(2 * plane) + index] = Lookup[2][data[offset + 2]];
        }
    }

    /// <summary>The L2-normalized 512-float descriptors of <paramref name="pictures"/>, in order.</summary>
    public Task<float[][]> DescribeAsync(IReadOnlyList<RgbPixels> pictures, ModelWorkPriority priority, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pictures);
        if (pictures.Count == 0)
        {
            return Task.FromResult(Array.Empty<float[]>());
        }

        var inputs = new float[pictures.Count][];
        for (var index = 0; index < pictures.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            inputs[index] = Prepare(pictures[index]);
        }

        return DescribeInputsAsync(inputs, priority, cancellationToken);
    }

    /// <summary>The L2-normalized 512-float descriptors of prepared inputs, in order.</summary>
    public Task<float[][]> DescribeInputsAsync(IReadOnlyList<float[]> inputs, ModelWorkPriority priority, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        if (inputs.Count == 0)
        {
            return Task.FromResult(Array.Empty<float[]>());
        }

        return ModelBatchRunner.RunAsync(
                runtime,
                modelPath,
                InputName,
                OutputName,
                inputs,
                TensorLength,
                new long[] { 3, InputSize, InputSize },
                BatchSize,
                Dimensions,
                priority,
                cancellationToken,
                normalize: true);
    }

    /// <summary>Synchronous wrapper over <see cref="DescribeAsync"/> for batch stage callers.</summary>
    public float[][] Describe(IReadOnlyList<RgbPixels> pictures, ModelWorkPriority priority, CancellationToken cancellationToken = default) =>
            DescribeAsync(pictures, priority, cancellationToken).GetAwaiter().GetResult();

    /// <summary>
    /// Squeezes <paramref name="source"/> to <paramref name="width"/> by <paramref name="height"/> with a separable
    /// antialiased Lanczos3 filter (horizontal pass, then vertical pass).
    /// </summary>
    internal static RgbPixels ResizeLanczos3(RgbPixels source, int width, int height)
    {
        if (source.Width == width && source.Height == height)
        {
            return source;
        }

        var horizontal = source.Width != width;
        var vertical = source.Height != height;
        var xKernel = horizontal ? BuildKernel(source.Width, width) : null;
        var yKernel = vertical ? BuildKernel(source.Height, height) : null;

        var firstRow = yKernel is null ? 0 : yKernel.Starts[0];
        var lastRow = yKernel is null ? source.Height : yKernel.Starts[height - 1] + yKernel.Counts[height - 1];
        var stageHeight = lastRow - firstRow;

        float[] stage;
        int stageWidth;
        if (horizontal)
        {
            stageWidth = width;
            stage = new float[width * stageHeight * 3];
            var input = source.Data;
            var inStride = source.Stride;
            for (var y = 0; y < stageHeight; y++)
            {
                var inRow = (y + firstRow) * inStride;
                var outRow = y * width * 3;
                for (var x = 0; x < width; x++)
                {
                    var start = xKernel!.Starts[x];
                    var count = xKernel.Counts[x];
                    var weightOffset = x * xKernel.Width;
                    double r = 0, g = 0, b = 0;
                    for (var tap = 0; tap < count; tap++)
                    {
                        var weight = xKernel.Weights[weightOffset + tap];
                        var offset = inRow + ((start + tap) * 3);
                        r += input[offset] * weight;
                        g += input[offset + 1] * weight;
                        b += input[offset + 2] * weight;
                    }

                    var target = outRow + (x * 3);
                    stage[target] = (float)Math.Clamp(r, 0.0, 255.0);
                    stage[target + 1] = (float)Math.Clamp(g, 0.0, 255.0);
                    stage[target + 2] = (float)Math.Clamp(b, 0.0, 255.0);
                }
            }
        }
        else
        {
            stageWidth = source.Width;
            stage = new float[stageWidth * stageHeight * 3];
            var input = source.Data;
            var inStride = source.Stride;
            var offset = firstRow * inStride;
            for (var index = 0; index < stage.Length; index++)
            {
                stage[index] = input[offset + index];
            }
        }

        var output = new byte[width * height * 3];
        if (!vertical)
        {
            for (var index = 0; index < output.Length; index++)
            {
                output[index] = ClampByte(stage[index]);
            }

            return new RgbPixels(width, height, output);
        }

        var stride = stageWidth * 3;
        for (var y = 0; y < height; y++)
        {
            var start = yKernel!.Starts[y] - firstRow;
            var count = yKernel.Counts[y];
            var weightOffset = y * yKernel.Width;
            var outRow = y * stride;
            for (var x = 0; x < stride; x += 3)
            {
                double r = 0, g = 0, b = 0;
                for (var tap = 0; tap < count; tap++)
                {
                    var weight = yKernel.Weights[weightOffset + tap];
                    var offset = ((start + tap) * stride) + x;
                    r += stage[offset] * weight;
                    g += stage[offset + 1] * weight;
                    b += stage[offset + 2] * weight;
                }

                output[outRow + x] = ClampByte(r);
                output[outRow + x + 1] = ClampByte(g);
                output[outRow + x + 2] = ClampByte(b);
            }
        }

        return new RgbPixels(width, height, output);
    }

    private static LanczosKernel BuildKernel(int inSize, int outSize)
    {
        var scale = (double)inSize / outSize;
        var filterScale = Math.Max(scale, 1.0);
        var support = LanczosLobes * filterScale;
        var maxTaps = ((int)Math.Ceiling(support) * 2) + 2;
        var starts = new int[outSize];
        var counts = new int[outSize];
        var weights = new double[outSize * maxTaps];
        var inverse = 1.0 / filterScale;

        for (var position = 0; position < outSize; position++)
        {
            var center = (position + 0.5) * scale;
            var min = Math.Max(0, (int)Math.Floor(center - support));
            var max = Math.Min(inSize, (int)Math.Ceiling(center + support));
            var count = max - min;
            var row = position * maxTaps;
            var total = 0.0;
            for (var tap = 0; tap < count; tap++)
            {
                var distance = ((min + tap + 0.5) - center) * inverse;
                var weight = Lanczos3(distance);
                weights[row + tap] = weight;
                total += weight;
            }

            if (total != 0.0)
            {
                for (var tap = 0; tap < count; tap++)
                {
                    weights[row + tap] /= total;
                }
            }

            starts[position] = min;
            counts[position] = count;
        }

        return new LanczosKernel(starts, counts, weights, maxTaps);
    }

    private static double Lanczos3(double x)
    {
        var abs = Math.Abs(x);
        if (abs < 1e-12)
        {
            return 1.0;
        }

        if (abs >= LanczosLobes)
        {
            return 0.0;
        }

        var piX = Math.PI * abs;
        var piXOverA = piX / LanczosLobes;
        return (Math.Sin(piX) / piX) * (Math.Sin(piXOverA) / piXOverA);
    }

    private static byte ClampByte(double value) => (byte)Math.Clamp((int)Math.Round(value, MidpointRounding.AwayFromZero), 0, 255);

    private sealed record LanczosKernel(int[] Starts, int[] Counts, double[] Weights, int Width);
}
