using System.Text;

namespace Minnex.Node.Runtime;

/// <summary>One image's embedding, or why the image could not be read.</summary>
/// <param name="Vector">The L2-normalized embedding, or null when <paramref name="Error"/> says why not.</param>
public sealed record ImageEmbedding(float[]? Vector, string? Error)
{
    public bool Succeeded => Vector is not null;
}

/// <summary>
/// The image side of a SigLIP 2 model. A stored thumbnail tier is decoded and squeezed to the
/// model's square input on the caller's thread; the inference runs in the model lane, in batches.
/// Embeddings come back L2-normalized; <see cref="EmbeddingVectors.Quantize"/> gives their stored
/// int8 form.
/// </summary>
public sealed class SiglipImageEncoder
{
    public const string InputName = "pixel_values";
    public const string OutputName = "pooler_output";

    private readonly ModelRuntime runtime;

    /// <param name="batchSize">Images per inference; <see cref="DefaultBatchSize"/> when not given.</param>
    public SiglipImageEncoder(ModelRuntime runtime, SiglipModel model, int? batchSize = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(model);
        this.runtime = runtime;
        Model = model;
        BatchSize = batchSize is > 0 ? batchSize.Value : DefaultBatchSize(model.InputSize);
    }

    public SiglipModel Model { get; }

    public int BatchSize { get; }

    /// <summary>Starts creating the session of the vision model, so the first batch does not wait for it.</summary>
    public void PrepareSession() => runtime.PrepareSession(Model.VisionModelPath);

    /// <summary>
    /// Images per inference: 8 for inputs up to 256 px, 12 above. On WebGPU (an RTX 4090) the 224 px
    /// model ran 338 to 354 images a second in batches of 8 and no faster in larger ones (346 at 16
    /// and 32, 328 at 64); on the CPU the batch size made no measurable difference.
    /// </summary>
    public static int DefaultBatchSize(int inputSize) => inputSize <= 256 ? 8 : 12;

    /// <summary>The model input of decoded pixels.</summary>
    public float[] Prepare(RgbPixels pixels)
    {
        var input = new float[Model.Preprocessor.TensorLength];
        Model.Preprocessor.Write(pixels, input);
        return input;
    }

    /// <summary>The L2-normalized embeddings of prepared inputs, in their order.</summary>
    /// <param name="onCpu">Runs on the CPU, also when the model has a graphics adapter.</param>
    public Task<float[][]> EmbedAsync(IReadOnlyList<float[]> inputs, ModelWorkPriority priority, CancellationToken cancellationToken = default, bool onCpu = false) =>
            ModelBatchRunner.RunAsync(runtime, Model.VisionModelPath, InputName, OutputName, inputs, Model.Preprocessor.TensorLength, new long[] { 3, Model.InputSize, Model.InputSize }, BatchSize, Model.Dimension, priority, cancellationToken, normalize: true);

    /// <summary>
    /// Decodes image files with <paramref name="decode"/> and embeds them. A file that cannot be decoded gets an error instead of an
    /// embedding; the others are embedded.
    /// </summary>
    public async Task<IReadOnlyList<ImageEmbedding>> EmbedFilesAsync(IReadOnlyList<string> paths, Func<string, RgbPixels> decode, ModelWorkPriority priority, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(decode);
        var results = new ImageEmbedding[paths.Count];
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
                results[index] = new ImageEmbedding(null, $"The image could not be decoded: {ex.Message.Trim()}");
            }
        }

        var vectors = await EmbedAsync(inputs, priority, cancellationToken).ConfigureAwait(false);
        for (var index = 0; index < vectors.Length; index++)
        {
            results[positions[index]] = new ImageEmbedding(vectors[index], null);
        }

        return results;
    }
}

/// <summary>
/// The text side of a SigLIP 2 model. Texts are tokenized in C# from the model's tokenizer.json,
/// padded to the model's text length, and embedded; embeddings come back L2-normalized. Text work
/// runs on the CPU unless the caller asks for the batch device, for example for a large
/// vocabulary.
/// </summary>
public sealed class SiglipTextEncoder
{
    public const string InputName = "input_ids";
    public const string OutputName = "pooler_output";

    /// <summary>A search query is cut to this many characters.</summary>
    public const int MaxQueryCharacters = 200;

    /// <summary>A search query of this many words or fewer is read as a caption.</summary>
    public const int CaptionWordLimit = 6;

    private readonly ModelRuntime runtime;

    public SiglipTextEncoder(ModelRuntime runtime, SiglipModel model, int batchSize = 32)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(model);
        this.runtime = runtime;
        Model = model;
        BatchSize = Math.Max(1, batchSize);
    }

    public SiglipModel Model { get; }

    public int BatchSize { get; }

    /// <summary>
    /// The prompt a search query becomes: trimmed, cut to <see cref="MaxQueryCharacters"/>
    /// characters and lower-cased; a query of <see cref="CaptionWordLimit"/> words or fewer is read
    /// as the caption "this is a photo of {query}.", the way the model was trained.
    /// </summary>
    public static string SearchPrompt(string query)
    {
        ArgumentNullException.ThrowIfNull(query);
        var trimmed = query.Trim();
        var cut = new StringBuilder(Math.Min(trimmed.Length, MaxQueryCharacters * 2));
        var characters = 0;
        foreach (var rune in trimmed.EnumerateRunes())
        {
            if (characters++ == MaxQueryCharacters)
            {
                break;
            }

            cut.Append(rune.ToString());
        }

        var text = cut.ToString();
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        return (words > CaptionWordLimit ? text : $"this is a photo of {text}.").ToLowerInvariant();
    }

    /// <summary>Token ids of each text, cut to the model's text length and padded to it.</summary>
    public long[] Tokenize(IReadOnlyList<string> texts)
    {
        ArgumentNullException.ThrowIfNull(texts);
        var length = Model.TextLength;
        var ids = new long[texts.Count * length];
        for (var row = 0; row < texts.Count; row++)
        {
            var encoded = Model.Tokenizer.Encode(texts[row], length);
            for (var column = 0; column < length; column++)
            {
                ids[(row * length) + column] = encoded[column];
            }
        }

        return ids;
    }

    /// <summary>The L2-normalized embeddings of <paramref name="texts"/> as given.</summary>
    public Task<float[][]> EmbedAsync(IReadOnlyList<string> texts, ModelWorkPriority priority, CancellationToken cancellationToken = default, bool onCpu = true)
    {
        ArgumentNullException.ThrowIfNull(texts);
        var length = Model.TextLength;
        var inputs = new List<long[]>(texts.Count);
        for (var index = 0; index < texts.Count; index++)
        {
            inputs.Add(Tokenize(new[] { texts[index] }));
        }

        return ModelBatchRunner.RunAsync(runtime, Model.TextModelPath, InputName, OutputName, inputs, length, new long[] { length }, BatchSize, Model.Dimension, priority, cancellationToken, normalize: true, onCpu: onCpu, padRows: false);
    }

    /// <summary>
    /// The embedding of a search query, ahead of background work. It runs on the CPU unless
    /// <paramref name="onCpu"/> is false; then it runs on the graphics adapter when there is one,
    /// which the larger model needs to keep a query short.
    /// </summary>
    public async Task<float[]> EmbedSearchQueryAsync(string query, CancellationToken cancellationToken = default, bool onCpu = true)
    {
        var vectors = await EmbedAsync(new[] { SearchPrompt(query) }, ModelWorkPriority.Interactive("search.photos"), cancellationToken, onCpu).ConfigureAwait(false);
        return vectors[0];
    }

    /// <summary>
    /// Loads the tokenizer and the text session with one query, so that a person's first search
    /// does not wait for them. The lane keeps the session while queries come and closes it after
    /// its idle timeout.
    /// </summary>
    public Task PrepareSearchAsync(CancellationToken cancellationToken = default, bool onCpu = true) => EmbedSearchQueryAsync(string.Empty, cancellationToken, onCpu);
}
