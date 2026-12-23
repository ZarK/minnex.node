using System.Buffers;
using Microsoft.ML.OnnxRuntime;

namespace Minnex.Node.Runtime;

/// <summary>One 640 px tile of a detection pass as the detector reads it, and where it lies.</summary>
/// <param name="Input">Planar BGR values of the tile; past the picture they are zero.</param>
/// <param name="Scale">The pass's size over the picture's: 1 for the picture, 0.5 for its half-size copy.</param>
public sealed record FaceDetectorTile(float[] Input, int Left, int Top, float Scale);

/// <summary>A detector output in pixels of the detection picture, before the face record is made.</summary>
/// <param name="Landmarks">Left eye, right eye, nose, left and right mouth corner as x, y pairs.</param>
public sealed record FaceDetection(float X, float Y, float Width, float Height, float[] Landmarks, float Score);

/// <summary>
/// Thresholds of face detection. Pixel thresholds were measured on detection pictures of
/// <see cref="ReferenceLongEdge"/> px; <see cref="FacePixelScale"/> scales them to the picture the
/// engine detects on.
/// </summary>
public sealed record FaceDetectionOptions(
                float ScoreThreshold = 0.75f,
                float NmsThreshold = 0.3f,
                float OverlapOfSmaller = 0.4f,
                double MinimumSidePixels = 24)
{
    public const int ReferenceLongEdge = 1280;
}

public static class FacePixelScale
{
    /// <summary>
    /// The factor from pixel thresholds measured at <see cref="FaceDetectionOptions.ReferenceLongEdge"/>
    /// to the detection picture. The reference pictures were the original shrunk to at most 1280 px,
    /// so a picture that was not shrunk needs no scaling; one shrunk to the tier is scaled by its long
    /// edge over the reference picture's. Without the original's size, a picture below the tier size is
    /// taken as not shrunk.
    /// </summary>
    public static double For(int pictureLongEdge, int? originalLongEdge, int tierLongEdge)
    {
        if (pictureLongEdge <= 0 || tierLongEdge <= 0)
        {
            throw new ArgumentException("Picture and tier long edges must be positive.");
        }

        var original = originalLongEdge is > 0
                        ? Math.Max(originalLongEdge.Value, pictureLongEdge)
                        : pictureLongEdge < tierLongEdge ? pictureLongEdge : int.MaxValue;
        var reference = Math.Min(original, FaceDetectionOptions.ReferenceLongEdge);
        return Math.Min(1.0, pictureLongEdge / (double)reference);
    }
}

/// <summary>
/// YuNet 2023mar face detection. The model takes exactly 640 x 640, so each pass reads tiles of
/// 640 px at steps of 480 px, zero-padded past the picture. Two passes, the picture and a half-size
/// copy, find both small faces in a group and a close selfie. Each tile's candidates are decoded from
/// the model's anchor grid and reduced by non-maximum suppression; across tiles and passes a face that
/// overlaps a stronger one by more than 40% of the smaller box is dropped.
/// </summary>
public sealed class FaceDetector : IDisposable
{
    public const int TileSize = 640;
    public const int TileStep = 480;
    private const int TopK = 5000;
    private const int TileValues = 3 * TileSize * TileSize;
    private static readonly int[] Strides = { 8, 16, 32 };
    private static readonly long[] InputShape = { 1, 3, TileSize, TileSize };
    private static readonly string[] OutputNames = Strides.SelectMany(stride => new[] { $"cls_{stride}", $"obj_{stride}", $"bbox_{stride}", $"kps_{stride}" }).ToArray();

    private readonly InferenceSession session;
    private readonly string inputName;
    private readonly string[] outputNames;
    private readonly RunOptions runOptions = new();

    /// <summary>A detector with its own CPU session. The engine's stages run the detector on the model lane instead.</summary>
    public FaceDetector(VerifiedModel model, int intraOpThreads = 0)
    {
        ArgumentNullException.ThrowIfNull(model);
        ModelVersion = model.Id;
        session = FaceModelException.OpenCpuSession(model.PathOf(ModelFileRole.Model), intraOpThreads);
        inputName = session.InputNames.Single();
        outputNames = OutputNames;
        foreach (var name in outputNames)
        {
            if (!session.OutputMetadata.ContainsKey(name))
            {
                session.Dispose();
                throw new FaceModelException("model_invalid", $"The face detector has no output {name}.");
            }
        }
    }

    public string ModelVersion { get; }

    /// <summary>
    /// Faces in the picture, strongest first, with boxes and landmarks in picture pixels. Faces whose
    /// shorter side is under <paramref name="minimumSidePixels"/> are left out.
    /// </summary>
    public IReadOnlyList<FaceDetection> Detect(FacePicture picture, FaceDetectionOptions options, double minimumSidePixels, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(picture);
        ArgumentNullException.ThrowIfNull(options);
        var found = new List<FaceDetection>();
        var input = ArrayPool<float>.Shared.Rent(TileValues);
        try
        {
            DetectTiles(picture, 1.0f, options, input, found, cancellationToken);
            var half = picture.Resize(Math.Max(1, picture.Width / 2), Math.Max(1, picture.Height / 2));
            DetectTiles(half, 0.5f, options, input, found, cancellationToken);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(input);
        }

        return Merge(found, options, minimumSidePixels);
    }

    /// <summary>
    /// Orders candidates by score (stable, so equal scores keep tile order) and drops each one that
    /// overlaps a kept face by more than the given share of the smaller box, then the small ones.
    /// </summary>
    public static IReadOnlyList<FaceDetection> Merge(IReadOnlyList<FaceDetection> candidates, FaceDetectionOptions options, double minimumSidePixels)
    {
        var ordered = candidates.Select((face, index) => (face, index))
                        .OrderByDescending(entry => entry.face.Score)
                        .ThenBy(entry => entry.index)
                        .Select(entry => entry.face);
        var kept = new List<FaceDetection>();
        foreach (var face in ordered)
        {
            var overlaps = false;
            foreach (var other in kept)
            {
                var width = Math.Max(0f, Math.Min(face.X + face.Width, other.X + other.Width) - Math.Max(face.X, other.X));
                var height = Math.Max(0f, Math.Min(face.Y + face.Height, other.Y + other.Height) - Math.Max(face.Y, other.Y));
                if (width * height > options.OverlapOfSmaller * Math.Min(face.Width * face.Height, other.Width * other.Height))
                {
                    overlaps = true;
                    break;
                }
            }

            if (!overlaps)
            {
                kept.Add(face);
            }
        }

        return kept.Where(face => Math.Min(face.Width, face.Height) >= minimumSidePixels).ToList();
    }

    private void DetectTiles(FacePicture picture, float scale, FaceDetectionOptions options, float[] input, List<FaceDetection> found, CancellationToken cancellationToken)
    {
        var planes = ArrayPool<float>.Shared.Rent(picture.Width * picture.Height * 3);
        try
        {
            ToPlanarBgr(picture, planes);
            foreach (var y in TileStarts(picture.Height))
            {
                foreach (var x in TileStarts(picture.Width))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    FillTile(planes, picture.Width, picture.Height, x, y, input);
                    foreach (var face in RunTile(input, options))
                    {
                        found.Add(InPicture(face, x, y, scale));
                    }
                }
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(planes);
        }
    }

    /// <summary>
    /// The tiles of both passes of a picture, in the order <see cref="Detect"/> runs them, for a
    /// detector session that another owner runs (the model lane). The inputs come from the shared
    /// pool; <see cref="ReturnTiles"/> gives them back.
    /// </summary>
    public static IReadOnlyList<FaceDetectorTile> PrepareTiles(FacePicture picture)
    {
        ArgumentNullException.ThrowIfNull(picture);
        var tiles = new List<FaceDetectorTile>();
        try
        {
            AddTiles(picture, 1.0f, tiles);
            AddTiles(picture.Resize(Math.Max(1, picture.Width / 2), Math.Max(1, picture.Height / 2)), 0.5f, tiles);
        }
        catch
        {
            ReturnTiles(tiles);
            throw;
        }

        return tiles;
    }

    public static void ReturnTiles(IReadOnlyList<FaceDetectorTile> tiles)
    {
        ArgumentNullException.ThrowIfNull(tiles);
        foreach (var tile in tiles)
        {
            ArrayPool<float>.Shared.Return(tile.Input);
        }
    }

    /// <summary>
    /// Runs prepared tiles on a session of the detector model and returns the candidates of every
    /// tile in picture pixels, each tile's reduced by non-maximum suppression, before
    /// <see cref="Merge"/>. It reads the outputs of each run before the next, so a caller may hand
    /// it a session that runs one inference at a time. The outputs are bound once to buffers that
    /// every tile reuses, which saves an output allocation and copy per run.
    /// </summary>
    public static List<FaceDetection> RunTiles(InferenceSession session, RunOptions runOptions, IReadOnlyList<FaceDetectorTile> tiles, FaceDetectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(tiles);
        ArgumentNullException.ThrowIfNull(options);
        var inputName = session.InputNames.Single();
        var found = new List<FaceDetection>();
        var outputs = new float[OutputNames.Length][];
        var values = new OrtValue?[OutputNames.Length];
        using var binding = session.CreateIoBinding();
        try
        {
            for (var k = 0; k < OutputNames.Length; k++)
            {
                var shape = session.OutputMetadata[OutputNames[k]].Dimensions.Select(dimension => (long)dimension).ToArray();
                outputs[k] = new float[shape.Aggregate(1L, (product, dimension) => product * dimension)];
                values[k] = OrtValue.CreateTensorValueFromMemory(outputs[k], shape);
                binding.BindOutput(OutputNames[k], values[k]!);
            }

            foreach (var tile in tiles)
            {
                using var tensor = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, tile.Input.AsMemory(0, TileValues), InputShape);
                binding.BindInput(inputName, tensor);
                session.RunWithBinding(runOptions, binding);
                var candidates = new List<FaceDetection>();
                for (var s = 0; s < Strides.Length; s++)
                {
                    Decode(Strides[s], outputs[(s * 4) + 0], outputs[(s * 4) + 1], outputs[(s * 4) + 2], outputs[(s * 4) + 3], options.ScoreThreshold, candidates);
                }

                foreach (var face in SuppressNonMaxima(candidates, options.ScoreThreshold, options.NmsThreshold))
                {
                    found.Add(InPicture(face, tile.Left, tile.Top, tile.Scale));
                }
            }
        }
        finally
        {
            foreach (var value in values)
            {
                value?.Dispose();
            }
        }

        return found;
    }

    private static void AddTiles(FacePicture picture, float scale, List<FaceDetectorTile> tiles)
    {
        var planes = ArrayPool<float>.Shared.Rent(picture.Width * picture.Height * 3);
        try
        {
            ToPlanarBgr(picture, planes);
            foreach (var y in TileStarts(picture.Height))
            {
                foreach (var x in TileStarts(picture.Width))
                {
                    var input = ArrayPool<float>.Shared.Rent(TileValues);
                    FillTile(planes, picture.Width, picture.Height, x, y, input);
                    tiles.Add(new FaceDetectorTile(input, x, y, scale));
                }
            }
        }
        finally
        {
            ArrayPool<float>.Shared.Return(planes);
        }
    }

    /// <summary>A candidate of a tile of one pass, moved to pixels of the picture.</summary>
    private static FaceDetection InPicture(FaceDetection face, int x, int y, float scale)
    {
        var landmarks = new float[10];
        for (var k = 0; k < 10; k += 2)
        {
            landmarks[k] = (face.Landmarks[k] + x) / scale;
            landmarks[k + 1] = (face.Landmarks[k + 1] + y) / scale;
        }

        return new FaceDetection((face.X + x) / scale, (face.Y + y) / scale, face.Width / scale, face.Height / scale, landmarks, face.Score);
    }

    /// <summary>Tile origins along one side: every step that fits, plus one flush with the far edge.</summary>
    public static IReadOnlyList<int> TileStarts(int size)
    {
        var starts = new SortedSet<int>();
        var limit = Math.Max(1, size - TileSize + 1);
        for (var start = 0; start < limit; start += TileStep)
        {
            starts.Add(start);
        }

        starts.Add(Math.Max(0, size - TileSize));
        return starts.ToList();
    }

    /// <summary>The model reads planar BGR values from 0 to 255.</summary>
    private static void ToPlanarBgr(FacePicture picture, float[] planes)
    {
        var plane = picture.Width * picture.Height;
        var rgb = picture.Rgb;
        for (var index = 0; index < plane; index++)
        {
            planes[index] = rgb[(index * 3) + 2];
            planes[plane + index] = rgb[(index * 3) + 1];
            planes[(2 * plane) + index] = rgb[index * 3];
        }
    }

    /// <summary>Copies one tile of the planar picture; the tile past the picture is zero.</summary>
    private static void FillTile(float[] planes, int pictureWidth, int pictureHeight, int left, int top, float[] input)
    {
        const int tilePlane = TileSize * TileSize;
        var width = Math.Min(TileSize, pictureWidth - left);
        var height = Math.Min(TileSize, pictureHeight - top);
        if (width < TileSize || height < TileSize)
        {
            Array.Clear(input, 0, TileValues);
        }

        var plane = pictureWidth * pictureHeight;
        for (var band = 0; band < 3; band++)
        {
            for (var row = 0; row < height; row++)
            {
                Array.Copy(planes, (band * plane) + ((top + row) * pictureWidth) + left, input, (band * tilePlane) + (row * TileSize), width);
            }
        }
    }

    private List<FaceDetection> RunTile(float[] input, FaceDetectionOptions options)
    {
        using var tensor = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, input.AsMemory(0, TileValues), InputShape);
        var candidates = new List<FaceDetection>();
        using var outputs = session.Run(runOptions, new[] { inputName }, new[] { tensor }, outputNames);
        for (var s = 0; s < Strides.Length; s++)
        {
            Decode(
                            Strides[s],
                            outputs[(s * 4) + 0].GetTensorDataAsSpan<float>(),
                            outputs[(s * 4) + 1].GetTensorDataAsSpan<float>(),
                            outputs[(s * 4) + 2].GetTensorDataAsSpan<float>(),
                            outputs[(s * 4) + 3].GetTensorDataAsSpan<float>(),
                            options.ScoreThreshold,
                            candidates);
        }

        return SuppressNonMaxima(candidates, options.ScoreThreshold, options.NmsThreshold);
    }

    /// <summary>
    /// Decodes one stride of the anchor grid: the score is the geometric mean of the class and
    /// objectness outputs; the box centre and landmarks are offsets in grid cells, the size is
    /// exponential in cells.
    /// </summary>
    public static void Decode(int stride, ReadOnlySpan<float> cls, ReadOnlySpan<float> obj, ReadOnlySpan<float> bbox, ReadOnlySpan<float> kps, float scoreThreshold, List<FaceDetection> candidates)
    {
        var columns = TileSize / stride;
        var cells = columns * (TileSize / stride);
        if (cls.Length != cells || obj.Length != cells || bbox.Length != cells * 4 || kps.Length != cells * 10)
        {
            throw new FaceModelException("model_invalid", $"The face detector's stride {stride} outputs do not cover a {TileSize} px tile.");
        }

        for (var index = 0; index < cells; index++)
        {
            var score = MathF.Sqrt(Math.Clamp(cls[index], 0f, 1f) * Math.Clamp(obj[index], 0f, 1f));
            if (score < scoreThreshold)
            {
                continue;
            }

            var row = index / columns;
            var column = index % columns;
            var centreX = (column + bbox[(index * 4) + 0]) * stride;
            var centreY = (row + bbox[(index * 4) + 1]) * stride;
            var width = MathF.Exp(bbox[(index * 4) + 2]) * stride;
            var height = MathF.Exp(bbox[(index * 4) + 3]) * stride;
            var landmarks = new float[10];
            for (var k = 0; k < 10; k += 2)
            {
                landmarks[k] = (kps[(index * 10) + k] + column) * stride;
                landmarks[k + 1] = (kps[(index * 10) + k + 1] + row) * stride;
            }

            candidates.Add(new FaceDetection(centreX - (width / 2), centreY - (height / 2), width, height, landmarks, score));
        }
    }

    /// <summary>
    /// Greedy non-maximum suppression: candidates above the score threshold, strongest first (stable),
    /// at most 5,000; a candidate is kept when its intersection over union with every kept one is at
    /// most the threshold.
    /// </summary>
    public static List<FaceDetection> SuppressNonMaxima(IReadOnlyList<FaceDetection> candidates, float scoreThreshold, float nmsThreshold)
    {
        var ordered = candidates.Select((face, index) => (face, index))
                        .Where(entry => entry.face.Score > scoreThreshold)
                        .OrderByDescending(entry => entry.face.Score)
                        .ThenBy(entry => entry.index)
                        .Take(TopK)
                        .Select(entry => entry.face);
        var kept = new List<FaceDetection>();
        foreach (var face in ordered)
        {
            var keep = true;
            foreach (var other in kept)
            {
                if (IntersectionOverUnion(face, other) > nmsThreshold)
                {
                    keep = false;
                    break;
                }
            }

            if (keep)
            {
                kept.Add(face);
            }
        }

        return kept;
    }

    private static double IntersectionOverUnion(FaceDetection a, FaceDetection b)
    {
        var width = Math.Min((double)a.X + a.Width, (double)b.X + b.Width) - Math.Max(a.X, b.X);
        var height = Math.Min((double)a.Y + a.Height, (double)b.Y + b.Height) - Math.Max(a.Y, b.Y);
        if (width <= 0 || height <= 0)
        {
            return 0;
        }

        var intersection = width * height;
        var union = ((double)a.Width * a.Height) + ((double)b.Width * b.Height) - intersection;
        return union <= 0 ? 0 : intersection / union;
    }

    public void Dispose()
    {
        session.Dispose();
        runOptions.Dispose();
    }
}
