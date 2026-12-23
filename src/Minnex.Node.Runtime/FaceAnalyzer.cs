namespace Minnex.Node.Runtime;

/// <summary>A face box as centre x, centre y, width and height, in fractions of the picture.</summary>
public readonly record struct FaceBox(double CenterX, double CenterY, double Width, double Height)
{
    public double Left => CenterX - (Width / 2);

    public double Top => CenterY - (Height / 2);

    public double Right => CenterX + (Width / 2);

    public double Bottom => CenterY + (Height / 2);

    public double IntersectionOverUnion(FaceBox other)
    {
        var width = Math.Max(0, Math.Min(Right, other.Right) - Math.Max(Left, other.Left));
        var height = Math.Max(0, Math.Min(Bottom, other.Bottom) - Math.Max(Top, other.Top));
        var intersection = width * height;
        return intersection / ((Width * Height) + (other.Width * other.Height) - intersection + 1e-9);
    }

    /// <summary>The same box after the picture is turned clockwise by the given quarter turns.</summary>
    public FaceBox TurnClockwise(int quarterTurns)
    {
        var box = this;
        for (var turn = 0; turn < ((quarterTurns % 4) + 4) % 4; turn++)
        {
            box = new FaceBox(1 - box.CenterY, box.CenterX, box.Height, box.Width);
        }

        return box;
    }
}

/// <summary>
/// One detected face of a detection picture.
/// </summary>
/// <param name="Box">The box in fractions of the picture.</param>
/// <param name="Landmarks">Left eye, right eye, nose, left and right mouth corner as x, y fractions of the picture.</param>
/// <param name="Px">The shorter side of the box in pixels of the detection picture, rounded half to even.</param>
/// <param name="Score">The detector score, 0.75 to 1.</param>
/// <param name="Sharpness">The variance of the Laplacian of the aligned 112 px grey crop, rounded half to even.</param>
/// <param name="Yaw">The nose's horizontal distance from the eye midpoint over the eye distance; 0 is frontal.</param>
/// <param name="Embedding">The unit-length recognition embedding.</param>
public sealed record DetectedFace(
                FaceBox Box,
                float[] Landmarks,
                int Px,
                double Score,
                int Sharpness,
                double Yaw,
                float[] Embedding)
{
    /// <summary>The stored embedding: 512 int8 values.</summary>
    public sbyte[] StoredEmbedding() => FaceEmbedder.Quantize(Embedding);
}

/// <param name="PixelScale">The factor that scales pixel thresholds to this picture (<see cref="FacePixelScale"/>).</param>
public sealed record FacePictureFaces(
                int PictureWidth,
                int PictureHeight,
                double PixelScale,
                string DetectorModel,
                string EmbeddingModel,
                IReadOnlyList<DetectedFace> Faces);

/// <summary>
/// Finds the faces of a detection picture and gives each one its record and embedding. Faces come in
/// reading order of their boxes' left edges, then top edges.
/// </summary>
public sealed class FaceAnalyzer
{
    private readonly FaceDetector detector;
    private readonly FaceEmbedder embedder;
    private readonly FaceDetectionOptions options;

    public FaceAnalyzer(FaceDetector detector, FaceEmbedder embedder, FaceDetectionOptions? options = null)
    {
        this.detector = detector ?? throw new ArgumentNullException(nameof(detector));
        this.embedder = embedder ?? throw new ArgumentNullException(nameof(embedder));
        this.options = options ?? new FaceDetectionOptions();
    }

    public FacePictureFaces Analyze(FacePicture picture, double pixelScale, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(picture);
        if (!(pixelScale > 0 && pixelScale <= 1))
        {
            throw new ArgumentOutOfRangeException(nameof(pixelScale), "The pixel scale must be above 0 and at most 1.");
        }

        var detections = detector.Detect(picture, options, options.MinimumSidePixels * pixelScale, cancellationToken)
                        .OrderBy(face => face.X)
                        .ThenBy(face => face.Y)
                        .ToList();
        var crops = detections.Select(detection => FaceAlignment.Warp(picture, FaceAlignment.EstimateSimilarity(detection.Landmarks))).ToList();
        cancellationToken.ThrowIfCancellationRequested();
        var embeddings = embedder.Embed(crops);
        var faces = detections.Select((detection, index) => Describe(picture, detection, crops[index], embeddings[index])).ToList();
        return new FacePictureFaces(picture.Width, picture.Height, pixelScale, detector.ModelVersion, embedder.ModelVersion, faces);
    }

    /// <summary>The face record of one detection, its aligned crop and the crop's embedding.</summary>
    public static DetectedFace Describe(FacePicture picture, FaceDetection detection, byte[] crop, float[] embedding)
    {
        var landmarks = new float[10];
        for (var k = 0; k < 10; k += 2)
        {
            landmarks[k] = detection.Landmarks[k] / picture.Width;
            landmarks[k + 1] = detection.Landmarks[k + 1] / picture.Height;
        }

        return new DetectedFace(
                        new FaceBox(
                                        (detection.X + (detection.Width / 2.0)) / picture.Width,
                                        (detection.Y + (detection.Height / 2.0)) / picture.Height,
                                        detection.Width / (double)picture.Width,
                                        detection.Height / (double)picture.Height),
                        landmarks,
                        (int)Math.Round(Math.Min(detection.Width, detection.Height), MidpointRounding.ToEven),
                        detection.Score,
                        (int)Math.Round(FaceAlignment.Sharpness(crop), MidpointRounding.ToEven),
                        FaceAlignment.Yaw(detection.Landmarks),
                        embedding);
    }
}
