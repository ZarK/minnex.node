using System.Buffers;

namespace Minnex.Node.Runtime;

/// <summary>A cat or a dog found in a picture, with its embedding.</summary>
/// <param name="Box">In pixels of the picture.</param>
/// <param name="Embedding">The unit-length embedding of the animal's crop (<see cref="AnimalEmbedder"/>).</param>
public sealed record Animal(AnimalSpecies Species, float Score, AnimalBox Box, float[] Embedding);

/// <summary>The cats and dogs of a picture, and the boxes of the people the detector found in it, in pixels of the picture.</summary>
public sealed record AnimalPicture(IReadOnlyList<Animal> Animals, IReadOnlyList<AnimalBox> Persons);

/// <summary>
/// Finds and embeds the cats and dogs of a picture on the shared model lane: the detector and the embedder run where
/// the model runtime runs them (the graphics adapter, or the CPU when there is none), in the lane's priority order
/// beside the other model stages. The letterbox and the crops are prepared on the caller's thread; the lane only runs
/// the models. A picture without a cat or a dog gives an empty list, and no picture gives more than
/// <see cref="AnimalDetectionOptions.MaximumAnimals"/> animals, the strongest.
/// </summary>
public sealed class AnimalLaneAnalyzer
{
    private readonly ModelRuntime runtime;
    private readonly string detectorPath;
    private readonly string embedderPath;
    private readonly AnimalDetectionOptions options;

    public AnimalLaneAnalyzer(ModelRuntime runtime, VerifiedModel detector, VerifiedModel embedder, AnimalDetectionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(detector);
        ArgumentNullException.ThrowIfNull(embedder);
        this.runtime = runtime;
        detectorPath = detector.PathOf(ModelFileRole.Model);
        embedderPath = embedder.PathOf(ModelFileRole.Model);
        DetectorModel = detector.Id;
        EmbeddingModel = embedder.Id;
        this.options = options ?? new AnimalDetectionOptions();
    }

    public string DetectorModel { get; }

    public string EmbeddingModel { get; }

    /// <summary>
    /// Verifies the pinned animal models and opens an analyzer on them. Throws
    /// <see cref="ModelUnavailableException"/> when a model is not installed or does not match its pin.
    /// </summary>
    public static AnimalLaneAnalyzer Open(ModelRuntime runtime, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return new AnimalLaneAnalyzer(
                runtime,
                runtime.Registry.Verify(ModelCatalog.YoloxAnimalDetectorId, cancellationToken),
                runtime.Registry.Verify(ModelCatalog.Dinov2SmallId, cancellationToken));
    }

    /// <summary>The animals of the picture, strongest first, each with its box and embedding, and the people's boxes.</summary>
    public AnimalPicture Analyze(RgbPixels pixels, ModelWorkPriority priority, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        var letterbox = AnimalDetector.Letterbox(pixels.Width, pixels.Height);
        AnimalDetectorOutput candidates;
        var input = ArrayPool<float>.Shared.Rent(AnimalDetector.InputValues);
        try
        {
            AnimalDetector.FillInput(pixels, letterbox, input);
            cancellationToken.ThrowIfCancellationRequested();
            candidates = runtime.RunAsync(detectorPath, priority, (session, runOptions) => AnimalDetector.RunInput(session, runOptions, input, options), cancellationToken)
                    .GetAwaiter().GetResult();
        }
        finally
        {
            ArrayPool<float>.Shared.Return(input);
        }

        var detections = AnimalDetector.InPicture(candidates.Animals, letterbox, pixels.Width, pixels.Height, options.MaximumAnimals);
        if (detections.Count == 0)
        {
            return new AnimalPicture(Array.Empty<Animal>(), Array.Empty<AnimalBox>());
        }

        var persons = AnimalDetector.PersonsInPicture(candidates.Persons, letterbox, pixels.Width, pixels.Height);

        var crops = detections.Select(detection => AnimalEmbedder.CropInput(pixels, detection.Box)).ToArray();
        cancellationToken.ThrowIfCancellationRequested();

        // The crops of the pictures in flight join fuller runs of the embedder.
        var embeddings = runtime.Rows<float[]>(Path.GetFullPath(embedderPath), AnimalEmbedder.CropValues, AnimalEmbedder.BatchSize, (rows, count, runPriority, token) =>
                        runtime.RunAsync(embedderPath, runPriority, (session, runOptions) => AnimalEmbedder.RunRows(session, runOptions, rows, count), token))
                .RunAsync(crops, priority, cancellationToken)
                .GetAwaiter().GetResult();
        return new AnimalPicture(detections.Select((detection, index) => new Animal(detection.Species, detection.Score, detection.Box, embeddings[index])).ToList(), persons);
    }
}
