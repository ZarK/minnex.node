using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Minnex.Node.Runtime;

/// <summary>Whether a text is a search query or a passage that queries look for; E5 models mark each text with it.</summary>
public enum TextEmbeddingType
{
    Query,
    Passage,
}

/// <summary>
/// Text embeddings with multilingual-e5-small (capability <c>embed.text</c>): the publisher's ONNX file, the own
/// Unigram tokenizer, the <c>query: </c> or <c>passage: </c> prefix of the model card, mean pooling over the attention
/// mask and L2 normalisation, 384 values. Spike W1.7 d matched sentence-transformers to float32 rounding on the CPU
/// and WebGPU. A text longer than 512 ids is cut.
/// </summary>
public sealed class TextEmbedder
{
    public const int MaxIds = 512;

    /// <summary>Texts in one model run. The texts of a call are run in groups of similar length, so padding stays small.</summary>
    public const int RowsPerRun = 32;

    private readonly ModelRuntime runtime;
    private readonly Lazy<(VerifiedModel Model, UnigramTokenizer Tokenizer)> loaded;

    public TextEmbedder(ModelRuntime runtime, string modelId = ModelCatalog.E5SmallId)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        this.runtime = runtime;
        Model = runtime.Registry.Definition(modelId);
        if (Model.Kind != ModelKind.TextEncoder)
        {
            throw new ArgumentException($"Model '{modelId}' is not a text encoder.", nameof(modelId));
        }

        loaded = new Lazy<(VerifiedModel, UnigramTokenizer)>(() =>
        {
            var verified = runtime.Registry.Verify(modelId);
            return (verified, new UnigramTokenizer(verified.PathOf(ModelFileRole.Tokenizer)));
        }, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public ModelDefinition Model { get; }

    public int Dimensions => Model.EmbeddingDimension ?? 384;

    /// <summary>The device the model runs on (the graphics adapter, unless its session fell back to the CPU).</summary>
    public ModelDevice Device => runtime.DeviceFor(loaded.IsValueCreated ? loaded.Value.Model.PathOf(ModelFileRole.Model) : Path.Combine(runtime.Registry.Root, Model.Folder, Model.File(ModelFileRole.Model).RelativePath));

    /// <summary>Checks the files against their pins and reads the tokenizer; throws <see cref="ModelUnavailableException"/>.</summary>
    public void Load() => _ = loaded.Value;

    public async Task<float[][]> EmbedAsync(IReadOnlyList<string> texts, TextEmbeddingType type, ModelWorkPriority priority, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(texts);
        var (model, tokenizer) = loaded.Value;
        var prefix = type == TextEmbeddingType.Query ? "query: " : "passage: ";
        var encoded = texts.Select(text => tokenizer.Encode(prefix + text, MaxIds)).ToArray();
        var order = Enumerable.Range(0, encoded.Length).OrderBy(index => encoded[index].Length).ToArray();
        var result = new float[encoded.Length][];
        var path = model.PathOf(ModelFileRole.Model);
        for (var start = 0; start < order.Length; start += RowsPerRun)
        {
            var group = order.Skip(start).Take(RowsPerRun).ToArray();
            var rows = group.Select(index => encoded[index]).ToArray();
            var vectors = await runtime.RunAsync(path, priority, (session, options) => Run(session, options, rows, tokenizer.PadId), cancellationToken).ConfigureAwait(false);
            for (var i = 0; i < group.Length; i++)
            {
                result[group[i]] = vectors[i];
            }
        }

        return result;
    }

    private static float[][] Run(InferenceSession session, RunOptions options, int[][] rows, int pad)
    {
        var length = rows.Max(row => row.Length);
        var count = rows.Length * length;
        var ids = new long[count];
        var mask = new long[count];
        var types = new long[count];
        for (var b = 0; b < rows.Length; b++)
        {
            for (var t = 0; t < length; t++)
            {
                var present = t < rows[b].Length;
                ids[(b * length) + t] = present ? rows[b][t] : pad;
                mask[(b * length) + t] = present ? 1 : 0;
            }
        }

        long[] shape = [rows.Length, length];
        using var idsValue = OrtValue.CreateTensorValueFromMemory(ids, shape);
        using var maskValue = OrtValue.CreateTensorValueFromMemory(mask, shape);
        using var typesValue = OrtValue.CreateTensorValueFromMemory(types, shape);
        using var outputs = session.Run(options, ["input_ids", "attention_mask", "token_type_ids"], [idsValue, maskValue, typesValue], ["last_hidden_state"]);
        var hidden = outputs[0].GetTensorDataAsSpan<float>();
        var dims = (int)outputs[0].GetTensorTypeAndShape().Shape[2];
        var result = new float[rows.Length][];
        for (var b = 0; b < rows.Length; b++)
        {
            var sum = new double[dims];
            var n = rows[b].Length;
            for (var t = 0; t < n; t++)
            {
                var offset = ((b * length) + t) * dims;
                for (var d = 0; d < dims; d++)
                {
                    sum[d] += hidden[offset + d];
                }
            }

            var norm = 0.0;
            for (var d = 0; d < dims; d++)
            {
                sum[d] /= n;
                norm += sum[d] * sum[d];
            }

            norm = Math.Sqrt(norm);
            var vector = new float[dims];
            for (var d = 0; d < dims; d++)
            {
                vector[d] = (float)(sum[d] / norm);
            }

            result[b] = vector;
        }

        return result;
    }
}
