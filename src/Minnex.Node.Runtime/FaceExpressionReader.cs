using System.Buffers;
using Microsoft.ML.OnnxRuntime;

namespace Minnex.Node.Runtime;

/// <summary>
/// A face reading of the face landmarker: how closed each eye is, the smile, the sideways and upward gaze (percent)
/// and the head's turn and tilt (degrees).
/// </summary>
public readonly record struct ExpressionReading(int BlinkLeft, int BlinkRight, int Smile, int Sideways, int Up, int Turn, int Tilt);

/// <summary>What the face landmarker read of one face: seven values, or none when it fitted no face in the crop.</summary>
/// <param name="Values">
/// Blink left, blink right, smile, sideways gaze (toward the person's own left) and upward gaze in
/// percent; head turn and head tilt in degrees.
/// </param>
public sealed record FaceExpression(double[]? Values)
{
    public static FaceExpression NotFitted { get; } = new((double[]?)null);

    public bool Fitted => Values is not null;

    /// <summary>The stored reading: each value rounded half to even to a whole percent or degree.</summary>
    public ExpressionReading? Reading => Values is { } values
            ? new ExpressionReading(Whole(values[0]), Whole(values[1]), Whole(values[2]), Whole(values[3]), Whole(values[4]), Whole(values[5]), Whole(values[6]))
            : null;

    private static int Whole(double value) => (int)Math.Round(value, MidpointRounding.ToEven);
}

/// <summary>
/// Reads the expression of faces with the MediaPipe face landmarker's models in ONNX Runtime, as
/// MediaPipe's FaceLandmarker reads a face crop: BlazeFace finds up to four faces in the crop; each
/// region (the face's box 1.5 times, turned by the line from one eye to the other) is sampled at
/// 256 px for the face mesh; among the faces present, the one whose landmarks centre within 0.2 of
/// the crop's centre, nearest first, is read. Its blendshapes (from 146 of its landmarks) give how
/// closed each eye is, the smile and the gaze; the geometry pipeline gives the head's turn and tilt.
/// </summary>
/// <remarks>
/// The three models run on the model runtime's lanes, each as one request for all the faces of a
/// picture; the crops, samples and geometry are made on the caller's thread.
/// </remarks>
internal sealed class FaceExpressionReader
{
    public const int DetectorSize = 128;
    public const int LandmarkSize = 256;
    public const int LandmarkPoints = 478;
    public const int MaximumFaces = 4;
    public const float DetectionThreshold = 0.4f;
    public const double PresenceThreshold = 0.4;
    public const double SuppressionThreshold = 0.3;
    public const double RegionScale = 1.5;
    public const double CentreDistance = 0.2;
    private const int Anchors = 896;
    private const int BoxValues = 16;
    private const int Blendshapes = 52;
    private const int DetectorValues = DetectorSize * DetectorSize * 3;
    private const int LandmarkValues = LandmarkSize * LandmarkSize * 3;

    /// <summary>
    /// The landmarks the blendshape model reads, in its order (MediaPipe's face blendshapes graph):
    /// eyes, brows, nose, lips and the iris points.
    /// </summary>
    public static readonly int[] BlendshapeLandmarks =
    {
        0, 1, 4, 5, 6, 7, 8, 10, 13, 14, 17, 21, 33, 37, 39, 40, 46, 52, 53, 54, 55, 58, 61, 63, 65, 66, 67, 70, 78, 80,
        81, 82, 84, 87, 88, 91, 93, 95, 103, 105, 107, 109, 127, 132, 133, 136, 144, 145, 146, 148, 149, 150, 152, 153,
        154, 155, 157, 158, 159, 160, 161, 162, 163, 168, 172, 173, 176, 178, 181, 185, 191, 195, 197, 234, 246, 249,
        251, 263, 267, 269, 270, 276, 282, 283, 284, 285, 288, 291, 293, 295, 296, 297, 300, 308, 310, 311, 312, 314,
        317, 318, 321, 323, 324, 332, 334, 336, 338, 356, 361, 362, 365, 373, 374, 375, 377, 378, 379, 380, 381, 382,
        384, 385, 386, 387, 388, 389, 390, 397, 398, 400, 402, 405, 409, 415, 454, 466, 468, 469, 470, 471, 472, 473,
        474, 475, 476, 477,
    };

    // Blendshape indices in the model's output (MediaPipe's category order).
    private const int EyeBlinkLeft = 9;
    private const int EyeBlinkRight = 10;
    private const int EyeLookDownLeft = 11;
    private const int EyeLookDownRight = 12;
    private const int EyeLookInLeft = 13;
    private const int EyeLookInRight = 14;
    private const int EyeLookOutLeft = 15;
    private const int EyeLookOutRight = 16;
    private const int EyeLookUpLeft = 17;
    private const int EyeLookUpRight = 18;
    private const int MouthSmileLeft = 44;
    private const int MouthSmileRight = 45;

    /// <summary>The detector's anchors: 16 x 16 cells with 2 anchors each, then 8 x 8 cells with 6, centred in their cells.</summary>
    private static readonly (double X, double Y)[] AnchorCentres = BuildAnchors();

    private readonly ModelRuntime runtime;
    private readonly FaceLandmarkerModel model;

    public FaceExpressionReader(ModelRuntime runtime, FaceLandmarkerModel model)
    {
        this.runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        this.model = model ?? throw new ArgumentNullException(nameof(model));
    }

    /// <summary>The model id readings record.</summary>
    public string ModelId => model.Id;

    /// <summary>
    /// Reads each face of a picture from its crop (<see cref="ExpressionCrop"/>), in order, asking the model lanes with
    /// <paramref name="priority"/>, the priority of the job's step that reads them.
    /// </summary>
    public IReadOnlyList<FaceExpression> Read(FacePicture picture, IReadOnlyList<FaceBox> faces, ModelWorkPriority priority, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(picture);
        ArgumentNullException.ThrowIfNull(faces);
        var crops = new List<byte[]>(faces.Count);
        try
        {
            foreach (var face in faces)
            {
                var crop = ArrayPool<byte>.Shared.Rent(ExpressionCrop.Bytes);
                crops.Add(crop);
                ExpressionCrop.Cut(picture, ExpressionCrop.RectangleOf(face, picture.Width, picture.Height), crop);
            }

            return ReadCrops(crops, priority, cancellationToken);
        }
        finally
        {
            crops.ForEach(crop => ArrayPool<byte>.Shared.Return(crop));
        }
    }

    /// <summary>
    /// Reads prepared crops: <see cref="ExpressionCrop.Size"/> px square RGB (the first
    /// <see cref="ExpressionCrop.Bytes"/> bytes of each array), each with the face in its middle.
    /// </summary>
    public IReadOnlyList<FaceExpression> ReadCrops(IReadOnlyList<byte[]> crops, ModelWorkPriority priority, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(crops);
        if (crops.Count == 0)
        {
            return Array.Empty<FaceExpression>();
        }

        const int size = ExpressionCrop.Size;
        List<(float[] Boxes, float[] Scores)> detections;
        var detectorInputs = new List<float[]>(crops.Count);
        try
        {
            detectorInputs.AddRange(crops.Select(DetectorInput));

            // The detector runs on the CPU on every machine. The face mesh samples its region in steps of
            // 1/32 px, so a detector box a ten-thousandth of a pixel off moves some samples; on a graphics
            // adapter that alone changed extreme gaze readings by up to 3 points. On the CPU the regions are
            // the same everywhere, and the other models then differ by less than 0.01 points between devices.
            detections = runtime.RunAsync(model.Detector.Path, priority, (session, options) => RunDetector(session, options, detectorInputs), cancellationToken, onCpu: true)
                    .GetAwaiter().GetResult();
        }
        finally
        {
            detectorInputs.ForEach(input => ArrayPool<float>.Shared.Return(input));
        }

        // Every region of every crop, sampled for the face mesh.
        var regions = new List<(int Crop, Region Region)>();
        for (var crop = 0; crop < crops.Count; crop++)
        {
            regions.AddRange(RegionsOf(detections[crop], size, size).Take(MaximumFaces).Select(region => (crop, region)));
        }

        cancellationToken.ThrowIfCancellationRequested();
        List<(float[] Points, float Presence)> meshes;
        var landmarkInputs = new List<float[]>(regions.Count);
        try
        {
            landmarkInputs.AddRange(regions.Select(entry => LandmarkInput(crops[entry.Crop], size, size, entry.Region)));
            meshes = landmarkInputs.Count == 0
                    ? new List<(float[] Points, float Presence)>()
                    : runtime.RunAsync(model.Landmarks.Path, priority, (session, options) => RunLandmarks(session, options, landmarkInputs), cancellationToken)
                            .GetAwaiter().GetResult();
        }
        finally
        {
            landmarkInputs.ForEach(input => ArrayPool<float>.Shared.Return(input));
        }

        // The face nearest the middle of each crop, among the faces present.
        var chosen = new (double Distance, double[] Points)?[crops.Count];
        for (var index = 0; index < regions.Count; index++)
        {
            var (crop, region) = regions[index];
            var (raw, presence) = meshes[index];
            if (1 / (1 + Math.Exp(-presence)) < PresenceThreshold)
            {
                continue;
            }

            var points = Project(raw, region);
            double sumX = 0, sumY = 0;
            for (var point = 0; point < LandmarkPoints; point++)
            {
                sumX += points[point * 3];
                sumY += points[(point * 3) + 1];
            }

            var distance = Math.Sqrt(Math.Pow((sumX / LandmarkPoints / size) - 0.5, 2) + Math.Pow((sumY / LandmarkPoints / size) - 0.5, 2));
            if (distance < CentreDistance && (chosen[crop] is null || distance < chosen[crop]!.Value.Distance))
            {
                chosen[crop] = (distance, points);
            }
        }

        var fitted = Enumerable.Range(0, crops.Count).Where(crop => chosen[crop] is not null).ToArray();
        var blendshapeInputs = fitted.Select(crop => BlendshapeInput(chosen[crop]!.Value.Points)).ToList();
        cancellationToken.ThrowIfCancellationRequested();
        var blendshapes = blendshapeInputs.Count == 0
                ? new List<float[]>()
                : runtime.RunAsync(model.Blendshapes.Path, priority, (session, options) => RunBlendshapes(session, options, blendshapeInputs), cancellationToken)
                        .GetAwaiter().GetResult();

        var expressions = Enumerable.Repeat(FaceExpression.NotFitted, crops.Count).ToArray();
        for (var index = 0; index < fitted.Length; index++)
        {
            var points = chosen[fitted[index]]!.Value.Points;
            var count = model.Canonical.Count;
            var x = new double[count];
            var y = new double[count];
            var z = new double[count];
            for (var point = 0; point < count; point++)
            {
                x[point] = points[point * 3] / size;
                y[point] = points[(point * 3) + 1] / size;
                z[point] = points[(point * 3) + 2] / size;
            }

            var pose = FaceGeometry.Pose(x, y, z, size, size, model.Canonical);
            if (pose is not null)
            {
                expressions[fitted[index]] = ExpressionOf(blendshapes[index], pose);
            }
        }

        return expressions;
    }

    /// <summary>The seven values of a fitted face from its blendshapes and pose, as the readings were defined.</summary>
    private static FaceExpression ExpressionOf(float[] scores, double[] pose)
    {
        double Score(int index) => scores[index];
        var sideways = ((Score(EyeLookOutLeft) - Score(EyeLookInLeft)) + (Score(EyeLookInRight) - Score(EyeLookOutRight))) / 2;
        var up = (Score(EyeLookUpLeft) + Score(EyeLookUpRight) - Score(EyeLookDownLeft) - Score(EyeLookDownRight)) / 2;
        var (turn, tilt) = FaceGeometry.HeadAngles(pose);
        return new FaceExpression(new[]
        {
            Score(EyeBlinkLeft) * 100,
            Score(EyeBlinkRight) * 100,
            (Score(MouthSmileLeft) + Score(MouthSmileRight)) / 2 * 100,
            sideways * 100,
            up * 100,
            turn,
            tilt,
        });
    }

    /// <summary>A region of a crop in its pixels: centre, width, height and the turn in radians.</summary>
    internal readonly record struct Region(double CentreX, double CentreY, double Width, double Height, double Rotation);

    /// <summary>The detector's input: the crop sampled at 128 px (corner to corner, black past it) in -1..1, NHWC, in a pooled array.</summary>
    private static float[] DetectorInput(byte[] crop)
    {
        var sampled = ArrayPool<byte>.Shared.Rent(DetectorValues);
        try
        {
            Sample(crop, sampled);
            var input = ArrayPool<float>.Shared.Rent(DetectorValues);
            for (var index = 0; index < DetectorValues; index++)
            {
                input[index] = (sampled[index] - 127.5f) / 127.5f;
            }

            return input;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(sampled);
        }
    }

    /// <summary>
    /// The faces the detector found in one crop, strongest first: scores of 0.4 or more after the sigmoid,
    /// merged by weighted non-maximum suppression (boxes overlapping the strongest by more than 0.3
    /// intersection over union are averaged into it by score), each as the region the face mesh reads.
    /// </summary>
    internal static IEnumerable<Region> RegionsOf((float[] Boxes, float[] Scores) detection, int width, int height)
    {
        var candidates = new List<(float Score, double[] Box, double[] Keypoints)>();
        for (var anchor = 0; anchor < Anchors; anchor++)
        {
            var score = 1f / (1f + MathF.Exp(-Math.Clamp(detection.Scores[anchor], -100f, 100f)));
            if (!(score >= DetectionThreshold))
            {
                continue;
            }

            var values = detection.Boxes.AsSpan(anchor * BoxValues, BoxValues);
            var (anchorX, anchorY) = AnchorCentres[anchor];
            var centreX = (values[0] / 128f) + anchorX;
            var centreY = (values[1] / 128f) + anchorY;
            double boxWidth = values[2] / 128f;
            double boxHeight = values[3] / 128f;
            var keypoints = new double[12];
            for (var point = 0; point < 6; point++)
            {
                keypoints[point * 2] = (values[4 + (point * 2)] / 128f) + anchorX;
                keypoints[(point * 2) + 1] = (values[5 + (point * 2)] / 128f) + anchorY;
            }

            candidates.Add((score, new[] { centreX - (boxWidth / 2), centreY - (boxHeight / 2), centreX + (boxWidth / 2), centreY + (boxHeight / 2) }, keypoints));
        }

        // Strongest first; equal scores keep the anchor order.
        var remaining = candidates.OrderByDescending(candidate => candidate.Score).ToList();
        while (remaining.Count > 0)
        {
            var top = remaining[0];
            var group = new List<(float Score, double[] Box, double[] Keypoints)> { top };
            var rest = new List<(float Score, double[] Box, double[] Keypoints)>();
            foreach (var candidate in remaining.Skip(1))
            {
                (Overlap(top.Box, candidate.Box) > SuppressionThreshold ? group : rest).Add(candidate);
            }

            var box = new double[4];
            var keypoints = new double[12];
            var total = 0f;
            foreach (var (score, candidateBox, candidateKeypoints) in group)
            {
                total += score;
                for (var index = 0; index < 4; index++)
                {
                    box[index] += candidateBox[index] * score;
                }

                for (var index = 0; index < 12; index++)
                {
                    keypoints[index] += candidateKeypoints[index] * score;
                }
            }

            for (var index = 0; index < 4; index++)
            {
                box[index] /= total;
            }

            for (var index = 0; index < 12; index++)
            {
                keypoints[index] /= total;
            }

            // The eyes' line turns the region; the box grows by half.
            var rotation = -Math.Atan2(-((keypoints[3] * height) - (keypoints[1] * height)), (keypoints[2] * width) - (keypoints[0] * width));
            yield return new Region(
                    (box[0] + box[2]) / 2 * width,
                    (box[1] + box[3]) / 2 * height,
                    RegionScale * ((box[2] - box[0]) * width),
                    RegionScale * ((box[3] - box[1]) * height),
                    rotation);
            remaining = rest;
        }
    }

    private static double Overlap(double[] a, double[] b)
    {
        var width = Math.Max(0, Math.Min(a[2], b[2]) - Math.Max(a[0], b[0]));
        var height = Math.Max(0, Math.Min(a[3], b[3]) - Math.Max(a[1], b[1]));
        var intersection = width * height;
        var union = ((a[2] - a[0]) * (a[3] - a[1])) + ((b[2] - b[0]) * (b[3] - b[1])) - intersection;
        return union > 0 ? intersection / union : 0;
    }

    /// <summary>
    /// The face mesh's input: the region sampled at 256 px (its corners on the output's corners, turned
    /// with it, edge pixels repeated past the crop) in 0..1, NHWC.
    /// </summary>
    private static float[] LandmarkInput(byte[] crop, int width, int height, Region region)
    {
        var sampled = ArrayPool<byte>.Shared.Rent(LandmarkValues);
        try
        {
            BilinearWarp.Sample(crop.AsSpan(0, width * height * 3), width, height, RegionMap(region), LandmarkSize, LandmarkSize, replicateEdges: true, sampled);
            var input = ArrayPool<float>.Shared.Rent(LandmarkValues);
            for (var index = 0; index < LandmarkValues; index++)
            {
                input[index] = sampled[index] / 255f;
            }

            return input;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(sampled);
        }
    }

    /// <summary>
    /// The affine map from the face mesh's input pixels to the crop: the input's corners on the region's
    /// corners, the region turned by its rotation about its centre.
    /// </summary>
    internal static double[] RegionMap(Region region)
    {
        var (c, s) = (Math.Cos(region.Rotation), Math.Sin(region.Rotation));
        var kx = region.Width / LandmarkSize;
        var ky = region.Height / LandmarkSize;
        const double half = LandmarkSize / 2.0;
        return new[]
        {
            c * kx, -s * ky, region.CentreX + (c * kx * -half) - (s * ky * -half),
            s * kx, c * ky, region.CentreY + (s * kx * -half) + (c * ky * -half),
        };
    }

    /// <summary>The detector's input sampled from a crop, before it is scaled to -1..1.</summary>
    internal static byte[] DetectorSample(byte[] crop)
    {
        var sampled = new byte[DetectorValues];
        Sample(crop, sampled);
        return sampled;
    }

    private static void Sample(byte[] crop, Span<byte> sampled)
    {
        const int size = ExpressionCrop.Size;
        const double scale = (double)size / DetectorSize;
        BilinearWarp.Sample(crop.AsSpan(0, ExpressionCrop.Bytes), size, size, new[] { scale, 0, 0, 0, scale, 0 }, DetectorSize, DetectorSize, replicateEdges: false, sampled);
    }

    /// <summary>The mesh's 478 points (x, y, z) in pixels of the crop; z is scaled like x by the region's width.</summary>
    private static double[] Project(float[] raw, Region region)
    {
        var (c, s) = (Math.Cos(region.Rotation), Math.Sin(region.Rotation));
        var points = new double[LandmarkPoints * 3];
        for (var point = 0; point < LandmarkPoints; point++)
        {
            var u = ((raw[point * 3] / (double)LandmarkSize) - 0.5) * region.Width;
            var v = ((raw[(point * 3) + 1] / (double)LandmarkSize) - 0.5) * region.Height;
            points[point * 3] = (c * u) - (s * v) + region.CentreX;
            points[(point * 3) + 1] = (s * u) + (c * v) + region.CentreY;
            points[(point * 3) + 2] = raw[(point * 3) + 2] / (double)LandmarkSize * region.Width;
        }

        return points;
    }

    /// <summary>The blendshape model's input: the 146 landmarks' x and y in pixels of the crop.</summary>
    private static float[] BlendshapeInput(double[] points)
    {
        var input = new float[BlendshapeLandmarks.Length * 2];
        for (var index = 0; index < BlendshapeLandmarks.Length; index++)
        {
            input[index * 2] = (float)points[BlendshapeLandmarks[index] * 3];
            input[(index * 2) + 1] = (float)points[(BlendshapeLandmarks[index] * 3) + 1];
        }

        return input;
    }

    private List<(float[] Boxes, float[] Scores)> RunDetector(InferenceSession session, RunOptions options, IReadOnlyList<float[]> inputs)
    {
        var shape = new long[] { 1, DetectorSize, DetectorSize, 3 };
        var results = new List<(float[], float[])>(inputs.Count);
        foreach (var input in inputs)
        {
            using var tensor = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, input.AsMemory(0, DetectorValues), shape);
            using var outputs = session.Run(options, new[] { model.Detector.Input }, new[] { tensor }, model.Detector.Outputs);
            var boxes = outputs[0].GetTensorDataAsSpan<float>().ToArray();
            var scores = outputs[1].GetTensorDataAsSpan<float>().ToArray();
            if (boxes.Length != Anchors * BoxValues || scores.Length != Anchors)
            {
                throw new InvalidOperationException($"The face detector gave {boxes.Length} box values and {scores.Length} scores.");
            }

            results.Add((boxes, scores));
        }

        return results;
    }

    private List<(float[] Points, float Presence)> RunLandmarks(InferenceSession session, RunOptions options, IReadOnlyList<float[]> inputs)
    {
        var shape = new long[] { 1, LandmarkSize, LandmarkSize, 3 };
        var results = new List<(float[], float)>(inputs.Count);
        foreach (var input in inputs)
        {
            using var tensor = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, input.AsMemory(0, LandmarkValues), shape);
            using var outputs = session.Run(options, new[] { model.Landmarks.Input }, new[] { tensor }, model.Landmarks.Outputs);
            var points = outputs[0].GetTensorDataAsSpan<float>().ToArray();
            var presence = outputs[1].GetTensorDataAsSpan<float>();
            if (points.Length != LandmarkPoints * 3 || presence.Length != 1)
            {
                throw new InvalidOperationException($"The face mesh gave {points.Length} landmark values and {presence.Length} presence values.");
            }

            results.Add((points, presence[0]));
        }

        return results;
    }

    private List<float[]> RunBlendshapes(InferenceSession session, RunOptions options, IReadOnlyList<float[]> inputs)
    {
        var shape = new long[] { 1, BlendshapeLandmarks.Length, 2 };
        var results = new List<float[]>(inputs.Count);
        foreach (var input in inputs)
        {
            using var tensor = OrtValue.CreateTensorValueFromMemory(input, shape);
            using var outputs = session.Run(options, new[] { model.Blendshapes.Input }, new[] { tensor }, model.Blendshapes.Outputs);
            var scores = outputs[0].GetTensorDataAsSpan<float>().ToArray();
            if (scores.Length != Blendshapes)
            {
                throw new InvalidOperationException($"The blendshape model gave {scores.Length} scores.");
            }

            results.Add(scores);
        }

        return results;
    }

    private static (double X, double Y)[] BuildAnchors()
    {
        var anchors = new List<(double, double)>(Anchors);
        foreach (var (grid, perCell) in new[] { (16, 2), (8, 6) })
        {
            for (var y = 0; y < grid; y++)
            {
                for (var x = 0; x < grid; x++)
                {
                    for (var anchor = 0; anchor < perCell; anchor++)
                    {
                        anchors.Add(((x + 0.5) / grid, (y + 0.5) / grid));
                    }
                }
            }
        }

        return anchors.ToArray();
    }
}
