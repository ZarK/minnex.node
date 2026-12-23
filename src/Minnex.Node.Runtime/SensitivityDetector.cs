using System.Globalization;
using System.Text.Json;

namespace Minnex.Node.Runtime;

/// <summary>One image's reading of the sensitivity check, or why the image could not be read.</summary>
/// <param name="Score">The probability that the image is sensitive, or null when <paramref name="Error"/> says why not.</param>
public sealed record SensitivityReading(double? Score, string? Error);

/// <summary>
/// The detector of the sensitivity check: an image classifier (ViT) with its own 384 px input that detects sensitive
/// images. Its score is the softmax probability of the class that the model's config.json names as the sensitive one.
/// </summary>
public sealed class SensitivityDetector
{
    public const string InputName = "pixel_values";
    public const string OutputName = "logits";
    public const int DefaultBatchSize = 32;

    /// <summary>The label of the sensitive class in the upstream config.json (id2label). It is the model's data, not a name of ours.</summary>
    private const string SensitiveLabel = "nsfw";

    private readonly ModelRuntime runtime;
    private readonly string modelPath;
    private readonly int classCount;
    private readonly int sensitiveClass;

    private SensitivityDetector(ModelRuntime runtime, VerifiedModel model, ImagePreprocessor preprocessor, int classCount, int sensitiveClass, int batchSize)
    {
        this.runtime = runtime;
        Model = model;
        Preprocessor = preprocessor;
        modelPath = model.PathOf(ModelFileRole.Model);
        this.classCount = classCount;
        this.sensitiveClass = sensitiveClass;
        BatchSize = batchSize;
    }

    public VerifiedModel Model { get; }

    /// <summary>Starts creating the detector's session, so the first batch does not wait for it.</summary>
    public void PrepareSession() => runtime.PrepareSession(modelPath);

    public ImagePreprocessor Preprocessor { get; }

    public int BatchSize { get; }

    public static SensitivityDetector Load(ModelRuntime runtime, VerifiedModel model, int batchSize = DefaultBatchSize)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(model);
        if (model.Definition.Kind != ModelKind.SensitivityDetector)
        {
            throw new ArgumentException($"Model '{model.Id}' is not a sensitivity detector.", nameof(model));
        }

        var preprocessor = ImagePreprocessor.Load(model.PathOf(ModelFileRole.Preprocessor));
        using var config = JsonDocument.Parse(File.ReadAllBytes(model.PathOf(ModelFileRole.Config)));
        var labels = config.RootElement.GetProperty("id2label").EnumerateObject()
                .ToDictionary(label => int.Parse(label.Name, CultureInfo.InvariantCulture), label => label.Value.GetString());
        var sensitiveClass = labels.Single(label => string.Equals(label.Value, SensitiveLabel, StringComparison.Ordinal)).Key;
        return new SensitivityDetector(runtime, model, preprocessor, labels.Count, sensitiveClass, Math.Max(1, batchSize));
    }

    public float[] Prepare(RgbPixels pixels)
    {
        var input = new float[Preprocessor.TensorLength];
        Preprocessor.Write(pixels, input);
        return input;
    }

    /// <summary>The sensitivity score of each prepared input, in their order.</summary>
    public async Task<double[]> ReadAsync(IReadOnlyList<float[]> inputs, ModelWorkPriority priority, CancellationToken cancellationToken = default)
    {
        var logits = await ModelBatchRunner.RunAsync(runtime, modelPath, InputName, OutputName, inputs, Preprocessor.TensorLength, new long[] { 3, Preprocessor.Height, Preprocessor.Width }, BatchSize, classCount, priority, cancellationToken, normalize: false).ConfigureAwait(false);
        return logits.Select(Score).ToArray();
    }

    /// <summary>Decodes image files with <paramref name="decode"/> and reads them. A file that cannot be decoded gets an error instead of a reading.</summary>
    public async Task<IReadOnlyList<SensitivityReading>> ReadFilesAsync(IReadOnlyList<string> paths, Func<string, RgbPixels> decode, ModelWorkPriority priority, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(decode);
        var results = new SensitivityReading[paths.Count];
        var inputs = new List<float[]>(paths.Count);
        var positions = new List<int>(paths.Count);
        for (var index = 0; index < paths.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                inputs.Add(Prepare(decode(paths[index])));
                positions.Add(index);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                results[index] = new SensitivityReading(null, $"The image could not be decoded: {ex.Message.Trim()}");
            }
        }

        var scores = await ReadAsync(inputs, priority, cancellationToken).ConfigureAwait(false);
        for (var index = 0; index < scores.Length; index++)
        {
            results[positions[index]] = new SensitivityReading(scores[index], null);
        }

        return results;
    }

    /// <summary>Softmax of the logits, in double precision, at the sensitive class.</summary>
    private double Score(float[] logits)
    {
        var max = logits.Max();
        var total = 0.0;
        for (var index = 0; index < logits.Length; index++)
        {
            total += Math.Exp(logits[index] - max);
        }

        return Math.Exp(logits[sensitiveClass] - max) / total;
    }
}
