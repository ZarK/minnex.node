namespace Minnex.Node.Runtime;

/// <summary>
/// Finds and embeds the faces of a detection picture on the shared model lane: the detector and
/// the recognizer run where the model runtime runs them (the graphics adapter, or the CPU when there
/// is none), in the lane's priority order beside the other model stages. The tiles, the alignment
/// and the crops are prepared on the caller's thread; the lane only runs the models. The faces are
/// the ones <see cref="FaceAnalyzer"/> finds, in the same order.
/// </summary>
public sealed class FaceLaneAnalyzer
{
    private readonly ModelRuntime runtime;
    private readonly string detectorPath;
    private readonly string recognizerPath;
    private readonly ModelWorkPriority priority;
    private readonly FaceDetectionOptions options;

    /// <summary>The most face crops one recognizer run holds.</summary>
    private const int RecognizerRows = 32;

    public FaceLaneAnalyzer(ModelRuntime runtime, VerifiedModel detector, VerifiedModel recognizer, ModelWorkPriority priority, FaceDetectionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(detector);
        ArgumentNullException.ThrowIfNull(recognizer);
        this.runtime = runtime;
        detectorPath = detector.PathOf(ModelFileRole.Model);
        recognizerPath = recognizer.PathOf(ModelFileRole.Model);
        DetectorModel = detector.Id;
        EmbeddingModel = recognizer.Id;
        this.priority = priority;
        this.options = options ?? new FaceDetectionOptions();
    }

    public string DetectorModel { get; }

    public string EmbeddingModel { get; }

    /// <summary>
    /// Verifies the pinned face models and opens an analyzer on them. Throws
    /// <see cref="ModelUnavailableException"/> when a model is not installed or does not match its pin.
    /// </summary>
    public static FaceLaneAnalyzer Open(ModelRuntime runtime, ModelWorkPriority priority, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        return new FaceLaneAnalyzer(
                runtime,
                runtime.Registry.Verify(ModelCatalog.YunetFaceDetectorId, cancellationToken),
                runtime.Registry.Verify(ModelCatalog.AuraFaceId, cancellationToken),
                priority);
    }

    /// <param name="pixelScale">The factor that scales the pixel thresholds to this picture (<see cref="FacePixelScale"/>).</param>
    public FacePictureFaces Analyze(FacePicture picture, double pixelScale, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(picture);
        if (!(pixelScale > 0 && pixelScale <= 1))
        {
            throw new ArgumentOutOfRangeException(nameof(pixelScale), "The pixel scale must be above 0 and at most 1.");
        }

        var tiles = FaceDetector.PrepareTiles(picture);
        List<FaceDetection> candidates;
        try
        {
            // The WebGPU plugin reads each of the detector's twelve outputs back to the CPU in a round
            // trip of its own, so a 640 px tile took 12 to 23 ms there against 3 to 7 ms on the CPU, and
            // detection alone held the graphics adapter at about ten pictures a second. With WebGPU the
            // detector runs on the CPU lane, beside the recognizer on the graphics adapter.
            var onCpu = runtime.DeviceFor(detectorPath).Kind == ModelDeviceKind.WebGpu;
            candidates = runtime.RunAsync(detectorPath, priority, (session, runOptions) => FaceDetector.RunTiles(session, runOptions, tiles, options), cancellationToken, onCpu)
                    .GetAwaiter().GetResult();
        }
        finally
        {
            FaceDetector.ReturnTiles(tiles);
        }

        var detections = FaceDetector.Merge(candidates, options, options.MinimumSidePixels * pixelScale)
                .OrderBy(face => face.X)
                .ThenBy(face => face.Y)
                .ToList();
        if (detections.Count == 0)
        {
            return new FacePictureFaces(picture.Width, picture.Height, pixelScale, DetectorModel, EmbeddingModel, Array.Empty<DetectedFace>());
        }

        var crops = detections.Select(detection => FaceAlignment.Warp(picture, FaceAlignment.EstimateSimilarity(detection.Landmarks))).ToList();
        cancellationToken.ThrowIfCancellationRequested();

        // The crops of the pictures in flight join fuller runs of the recognizer.
        var embeddings = runtime.Rows<float[]>(Path.GetFullPath(recognizerPath), FaceEmbedder.CropValues, RecognizerRows, (input, count, runPriority, token) =>
                        runtime.RunAsync(recognizerPath, runPriority, (session, runOptions) => FaceEmbedder.RunRows(session, runOptions, input, count), token))
                .RunAsync(crops.Select(FaceEmbedder.CropInput).ToArray(), priority, cancellationToken)
                .GetAwaiter().GetResult();
        var faces = detections.Select((detection, index) => FaceAnalyzer.Describe(picture, detection, crops[index], embeddings[index])).ToList();
        return new FacePictureFaces(picture.Width, picture.Height, pixelScale, DetectorModel, EmbeddingModel, faces);
    }
}
