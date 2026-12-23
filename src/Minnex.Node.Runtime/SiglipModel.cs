using System.Collections.Concurrent;
using System.Numerics.Tensors;

namespace Minnex.Node.Runtime;

/// <summary>
/// A SigLIP 2 model whose files matched their pins: the image and text encoder files, the image
/// input the model expects, its tokenizer, and the logit scale and bias of the catalog that turn a
/// cosine into a match probability.
/// </summary>
public sealed class SiglipModel
{
    /// <summary>Tokenizers by the checksum of their file; the SigLIP 2 models share one.</summary>
    private static readonly ConcurrentDictionary<string, Lazy<SiglipTokenizer>> Tokenizers = new(StringComparer.Ordinal);

    private readonly Lazy<SiglipTokenizer> tokenizer;

    private SiglipModel(VerifiedModel model, ImagePreprocessor preprocessor, double logitScale, double logitBias, Lazy<SiglipTokenizer> tokenizer)
    {
        Definition = model.Definition;
        VisionModelPath = model.PathOf(ModelFileRole.VisionModel);
        TextModelPath = model.PathOf(ModelFileRole.TextModel);
        Preprocessor = preprocessor;
        LogitScale = logitScale;
        LogitBias = logitBias;
        this.tokenizer = tokenizer;
    }

    public ModelDefinition Definition { get; }

    public string Id => Definition.Id;

    public string VisionModelPath { get; }

    public string TextModelPath { get; }

    public ImagePreprocessor Preprocessor { get; }

    public int InputSize => Preprocessor.Width;

    public int Dimension => Definition.EmbeddingDimension!.Value;

    public double LogitScale { get; }

    public double LogitBias { get; }

    /// <summary>The tokenizer, read from tokenizer.json on first use.</summary>
    public SiglipTokenizer Tokenizer => tokenizer.Value;

    /// <summary>Token ids per text: the length the text encoder was trained with.</summary>
    public int TextLength => Tokenizer.PaddedLength ?? 64;

    public static SiglipModel Load(VerifiedModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (model.Definition.Kind != ModelKind.ImageTextEncoder || model.Definition.EmbeddingDimension is null)
        {
            throw new ArgumentException($"Model '{model.Id}' is not a SigLIP 2 image and text encoder.", nameof(model));
        }

        var preprocessor = ImagePreprocessor.Load(model.PathOf(ModelFileRole.Preprocessor));
        if (preprocessor.Width != model.Definition.InputSize || preprocessor.Height != model.Definition.InputSize)
        {
            throw new InvalidDataException($"{model.Definition.DisplayName}: the preprocessor input is {preprocessor.Width}x{preprocessor.Height}, not {model.Definition.InputSize} px square.");
        }

        if (model.Definition.LogitScale is not { } scale || model.Definition.LogitBias is not { } bias)
        {
            throw new ArgumentException($"Model '{model.Id}' has no logit scale and bias.", nameof(model));
        }

        var tokenizerPath = model.PathOf(ModelFileRole.Tokenizer);
        var tokenizer = Tokenizers.GetOrAdd(
                model.Definition.File(ModelFileRole.Tokenizer).Sha256,
                _ => new Lazy<SiglipTokenizer>(() => SiglipTokenizer.Load(tokenizerPath), LazyThreadSafetyMode.ExecutionAndPublication));
        return new SiglipModel(model, preprocessor, scale, bias, tokenizer);
    }

    /// <summary>The model's match probability of a text for an image: sigmoid(scale × cosine + bias).</summary>
    public double MatchProbability(double cosine) => 1.0 / (1.0 + Math.Exp(-((LogitScale * cosine) + LogitBias)));
}

/// <summary>Embedding vector arithmetic shared by the encoders and their readers.</summary>
public static class EmbeddingVectors
{
    /// <summary>Scales <paramref name="vector"/> to unit length. A zero vector stays zero.</summary>
    public static void Normalize(Span<float> vector)
    {
        var norm = TensorPrimitives.Norm(vector);
        if (norm > 0f)
        {
            TensorPrimitives.Divide(vector, norm, vector);
        }
    }

    /// <summary>
    /// The stored form of a unit vector: each value times 127, rounded half to even and clipped to
    /// −127..127.
    /// </summary>
    public static sbyte[] Quantize(ReadOnlySpan<float> unit)
    {
        var quantized = new sbyte[unit.Length];
        for (var index = 0; index < unit.Length; index++)
        {
            quantized[index] = (sbyte)Math.Clamp(MathF.Round(unit[index] * 127f, MidpointRounding.ToEven), -127f, 127f);
        }

        return quantized;
    }

    public static float Cosine(ReadOnlySpan<float> left, ReadOnlySpan<float> right) => TensorPrimitives.CosineSimilarity(left, right);

    /// <summary>The cosine of a stored int8 embedding with a unit query vector: the dot product over 127.</summary>
    public static float Cosine(ReadOnlySpan<sbyte> stored, ReadOnlySpan<float> unitQuery)
    {
        if (stored.Length != unitQuery.Length)
        {
            throw new ArgumentException("The vectors differ in length.", nameof(unitQuery));
        }

        var sum = 0f;
        for (var index = 0; index < stored.Length; index++)
        {
            sum += stored[index] * unitQuery[index];
        }

        return sum / 127f;
    }
}
