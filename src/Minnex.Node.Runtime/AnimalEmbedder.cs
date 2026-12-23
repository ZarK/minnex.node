using Microsoft.ML.OnnxRuntime;

namespace Minnex.Node.Runtime;

/// <summary>A crop of a picture in whole pixels.</summary>
public readonly record struct AnimalCrop(int Left, int Top, int Width, int Height);

/// <summary>
/// DINOv2 small embeddings of animal crops: the class token of the last hidden state, 384 values of unit length, up to
/// <see cref="BatchSize"/> crops per run. A crop is the animal's box with a margin of 10% of its longer side on each
/// side, made square where the picture allows, and squeezed to 224 px.
/// </summary>
public sealed class AnimalEmbedder : IDisposable
{
    public const int Dimensions = 384;
    public const int CropSize = 224;
    public const int BatchSize = 8;
    private const string InputName = "pixel_values";
    private const string OutputName = "last_hidden_state";

    /// <summary>The tokens of a 224 px picture in patches of 14 px, and the class token before them.</summary>
    private const int Tokens = ((CropSize / 14) * (CropSize / 14)) + 1;

    /// <summary>The input values of one crop.</summary>
    public const int CropValues = 3 * CropSize * CropSize;

    /// <summary>The margin around the box, as a share of its longer side.</summary>
    public const double CropMargin = 0.1;

    private static readonly float[] Mean = { 0.485f, 0.456f, 0.406f };
    private static readonly float[] Std = { 0.229f, 0.224f, 0.225f };
    private static readonly float[][] Lookup = Enumerable.Range(0, 3)
            .Select(band => Enumerable.Range(0, 256).Select(value => ((value / 255f) - Mean[band]) / Std[band]).ToArray())
            .ToArray();

    private readonly InferenceSession session;
    private readonly RunOptions runOptions = new();

    /// <summary>An embedder with its own CPU session. The lane analyzer runs the embedder on the model lane instead.</summary>
    public AnimalEmbedder(VerifiedModel model, int intraOpThreads = 0)
    {
        ArgumentNullException.ThrowIfNull(model);
        ModelVersion = model.Id;
        session = AnimalModelException.OpenCpuSession(model.PathOf(ModelFileRole.Model), intraOpThreads);
        if (!HasGraph(session))
        {
            session.Dispose();
            throw new AnimalModelException("model_invalid", "The animal embedder must read 'pixel_values' and give 'last_hidden_state'.");
        }
    }

    public string ModelVersion { get; }

    /// <summary>The unit-length embeddings of the animals in the boxes of the picture, in order.</summary>
    public IReadOnlyList<float[]> Embed(RgbPixels picture, IReadOnlyList<AnimalBox> boxes)
    {
        ArgumentNullException.ThrowIfNull(picture);
        ArgumentNullException.ThrowIfNull(boxes);
        var embeddings = new List<float[]>(boxes.Count);
        for (var start = 0; start < boxes.Count; start += BatchSize)
        {
            var count = Math.Min(BatchSize, boxes.Count - start);
            var input = new float[count * CropValues];
            for (var k = 0; k < count; k++)
            {
                FillInput(picture, boxes[start + k], input.AsSpan(k * CropValues, CropValues));
            }

            embeddings.AddRange(RunRows(session, runOptions, input, count));
        }

        return embeddings;
    }

    /// <summary>
    /// The crop of a box: a square of the box's longer side plus the margin on both sides, centred on the box and moved
    /// into the picture. A side that is longer than the picture is cut to the picture, so the crop is then not square.
    /// </summary>
    public static AnimalCrop CropRegion(AnimalBox box, int pictureWidth, int pictureHeight)
    {
        ArgumentNullException.ThrowIfNull(box);
        ArgumentOutOfRangeException.ThrowIfLessThan(pictureWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pictureHeight, 1);
        var side = Math.Max(box.Width, box.Height) * (1 + (2 * CropMargin));
        var width = Math.Min(side, pictureWidth);
        var height = Math.Min(side, pictureHeight);
        var left = Math.Clamp(box.X + (box.Width / 2.0) - (width / 2), 0, pictureWidth - width);
        var top = Math.Clamp(box.Y + (box.Height / 2.0) - (height / 2), 0, pictureHeight - height);
        var first = (int)Math.Floor(left);
        var upper = (int)Math.Floor(top);
        var last = Math.Min(pictureWidth, (int)Math.Ceiling(left + width));
        var lower = Math.Min(pictureHeight, (int)Math.Ceiling(top + height));
        return new AnimalCrop(first, upper, Math.Max(1, last - first), Math.Max(1, lower - upper));
    }

    /// <summary>The cut-out pixels of a crop.</summary>
    public static RgbPixels Cut(RgbPixels picture, AnimalCrop crop)
    {
        ArgumentNullException.ThrowIfNull(picture);
        if (crop.Left < 0 || crop.Top < 0 || crop.Width < 1 || crop.Height < 1 || crop.Left + crop.Width > picture.Width || crop.Top + crop.Height > picture.Height)
        {
            throw new ArgumentException("The crop must lie inside the picture.", nameof(crop));
        }

        var data = new byte[crop.Width * crop.Height * 3];
        for (var row = 0; row < crop.Height; row++)
        {
            Buffer.BlockCopy(picture.Data, (((crop.Top + row) * picture.Width) + crop.Left) * 3, data, row * crop.Width * 3, crop.Width * 3);
        }

        return new RgbPixels(crop.Width, crop.Height, data);
    }

    /// <summary>The input of one animal, for a run that other crops join (<see cref="RunRows"/>).</summary>
    public static float[] CropInput(RgbPixels picture, AnimalBox box)
    {
        var input = new float[CropValues];
        FillInput(picture, box, input);
        return input;
    }

    /// <summary>Planar RGB of the crop squeezed to 224 px, each value scaled to 0..1 and normalized with the ImageNet mean and deviation.</summary>
    public static void FillInput(RgbPixels picture, AnimalBox box, Span<float> input)
    {
        ArgumentNullException.ThrowIfNull(picture);
        ArgumentNullException.ThrowIfNull(box);
        if (input.Length != CropValues)
        {
            throw new ArgumentException($"An animal crop has {CropValues} input values.");
        }

        const int plane = CropSize * CropSize;
        var data = ModelImageInput.Resize(Cut(picture, CropRegion(box, picture.Width, picture.Height)), CropSize, CropSize).Data;
        for (var index = 0; index < plane; index++)
        {
            input[index] = Lookup[0][data[index * 3]];
            input[plane + index] = Lookup[1][data[(index * 3) + 1]];
            input[(2 * plane) + index] = Lookup[2][data[(index * 3) + 2]];
        }
    }

    /// <summary>
    /// The unit-length embeddings of <paramref name="count"/> crops laid out one after another in
    /// <paramref name="input"/>, on a session of the embedder model that another owner runs.
    /// </summary>
    public static float[][] RunRows(InferenceSession session, RunOptions runOptions, float[] input, int count)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(input);
        if (!HasGraph(session) || input.Length != count * CropValues)
        {
            throw new AnimalModelException("model_invalid", "The animal embedder must read 'pixel_values' and give 'last_hidden_state'.");
        }

        using var tensor = OrtValue.CreateTensorValueFromMemory(input, new long[] { count, 3, CropSize, CropSize });
        using var outputs = session.Run(runOptions, new[] { InputName }, new[] { tensor }, new[] { OutputName });
        return ClassTokens(outputs[0].GetTensorDataAsSpan<float>(), count);
    }

    /// <summary>
    /// The class token (the first of the 257 tokens of 384 values) of each of <paramref name="count"/> crops in the last
    /// hidden state, scaled to unit length.
    /// </summary>
    public static float[][] ClassTokens(ReadOnlySpan<float> hiddenState, int count)
    {
        if (hiddenState.Length != count * Tokens * Dimensions)
        {
            throw new AnimalModelException("model_invalid", $"The animal embedder gave {hiddenState.Length} values for {count} crops; expected {Tokens} tokens of {Dimensions} each.");
        }

        var embeddings = new float[count][];
        for (var k = 0; k < count; k++)
        {
            embeddings[k] = FaceEmbedder.Normalize(hiddenState.Slice(k * Tokens * Dimensions, Dimensions).ToArray());
        }

        return embeddings;
    }

    private static bool HasGraph(InferenceSession session) =>
            session.InputMetadata.ContainsKey(InputName) && session.OutputMetadata.ContainsKey(OutputName);

    public void Dispose()
    {
        session.Dispose();
        runOptions.Dispose();
    }
}
