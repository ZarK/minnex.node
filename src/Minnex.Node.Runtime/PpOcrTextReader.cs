using System.Buffers;
using System.Numerics;
using System.Numerics.Tensors;
using System.Text;
using Microsoft.ML.OnnxRuntime;

namespace Minnex.Node.Runtime;

/// <summary>
/// One line as the reader read it: its box in reading order, the text kept and its score, whether it
/// was read turned by half a turn, the orientation classifier's probability of a turned line, both
/// readings, the angle of its reading direction (degrees, clockwise) and its length in pixels.
/// </summary>
public sealed record TextLineReading(
        TextBox Box,
        string Text,
        double Score,
        bool Turned,
        double TurnProbability,
        string UprightText,
        double UprightScore,
        string? TurnedText,
        double? TurnedScore,
        double Angle,
        double Length);

/// <summary>Every line the reader read in a picture, before the minimum line score, and the size the detector read it at.</summary>
public sealed record TextPictureReading(IReadOnlyList<TextLineReading> Lines, int DetectionWidth, int DetectionHeight);

/// <summary>
/// Reads text with PP-OCRv6 on the model runtime: the text detector finds the lines, each line is
/// cut out upright, the text-line orientation classifier and the recognizer read it, and the lines
/// that read with a score of at least <see cref="MinimumLineScore"/> and hold at least
/// <see cref="MinimumLineCharacters"/> letters or digits are the picture's text. On public photos
/// the lines below either bar were almost all misreadings of shapes that are not text: a single
/// character, or a garbled string, read in a tree, a pattern or a face.
/// <list type="number">
/// <item>Detection reads the picture at its own size in multiples of 32 (sides of at least 64 and at
/// most 4,000 pixels), channels in blue, green, red order normalised with the ImageNet mean and
/// deviation, on every device alike: the detector averages its features over the whole input, so
/// padding the input would change the map everywhere.</item>
/// <item>The boxes (<see cref="TextBoxDetection"/>) are cut out as the minimum-area rectangle of each
/// box with a cubic perspective warp (<see cref="TextLinePixels"/>); a cut-out 1.5 times taller
/// than wide is turned a quarter counter-clockwise.</item>
/// <item>The orientation classifier reads each line at 160 x 80 in red, green, blue order.</item>
/// <item>The recognizer reads each line as it would read it alone: 48 pixels high at its own width
/// (squeezed to 3,200 when wider), normalised to -1..1, zero-padded on the right to the next of the
/// widths 320, 480, 640 .. 3,200. On a graphics adapter the lines of one width share a run, with
/// empty rows up to a power of two, so a session meets few shapes; on the CPU each line runs alone.
/// Each time step keeps its most probable class; repeats collapse, blanks drop, and the line's score
/// is the mean probability of the characters kept.</item>
/// <item>A line the classifier takes for upside down, or whose reading scores below 0.9, is read
/// again turned half a turn; the turned reading is kept when it scores higher. A line that runs
/// mostly across the picture is turned only when the classifier says so, or when its turned reading
/// scores 0.1 higher: text upside down in a level line is rare, while text running up or down the
/// picture reads either way equally often.</item>
/// </list>
/// The text angle is the length-weighted median angle of the lines kept. A reader holds no state
/// between pictures, so a lane reads several pictures with it at once.
/// </summary>
public sealed class PpOcrTextReader : ITextReader
{
    public const string EngineName = "PP-OCRv6";

    /// <summary>The rules of this reader, recorded with each reading after the models' identity.</summary>
    public const string RulesVersion = "reading-1";

    /// <summary>The languages of the recognizer's dictionary: Latin scripts, Greek, Chinese and Japanese.</summary>
    public const string Languages = "mul";

    public const int MaxDimension = 4000;
    public const double DefaultMinimumLineScore = 0.7;

    /// <summary>A line with fewer letters or digits than this is not text.</summary>
    public const int MinimumLineCharacters = 2;

    private const int DetectionMinimumSide = 64;
    private const int DetectionStride = 32;
    private const int OrientationWidth = 160;
    private const int OrientationHeight = 80;
    private const int OrientationBatchSize = 8;
    private const int LineHeight = 48;
    private const int LineMinimumWidth = 320;
    private const int LineMaximumWidth = 3200;
    private const int LineWidthStep = 160;
    /// <summary>The most lines one recognizer run on a graphics adapter holds.</summary>
    private const int RecognitionRows = 16;

    /// <summary>The most lines one orientation run on a graphics adapter holds.</summary>
    private const int OrientationRows = 32;
    private const double TallLineRatio = 1.5;
    private const double TurnProbability = 0.5;
    private const double SureScore = 0.9;
    private const double LevelLineTurnMargin = 0.1;

    private static readonly float[][] DetectionValues = ChannelValues(value => value * (float)(1.0 / 255.0 / 0.229), value => value * (float)(1.0 / 255.0 / 0.224), value => value * (float)(1.0 / 255.0 / 0.225), -0.485 / 0.229, -0.456 / 0.224, -0.406 / 0.225);
    private static readonly float[][] OrientationValues = OrientationChannelValues();
    private static readonly float[] LineValues = Enumerable.Range(0, 256).Select(value => ((value / 255f) - 0.5f) / 0.5f).ToArray();

    private readonly ModelRuntime runtime;
    private readonly TextReadingModels models;
    private readonly ModelWorkPriority priority;
    private readonly TextDetectionSettings detection;
    private readonly string detectorPath;
    private readonly string orientationPath;
    private readonly string recognizerPath;

    public PpOcrTextReader(ModelRuntime runtime, TextReadingModels models, ModelWorkPriority priority, TextDetectionSettings? detection = null, double minimumLineScore = DefaultMinimumLineScore)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(models);
        this.runtime = runtime;
        this.models = models;
        this.priority = priority;
        this.detection = detection ?? new TextDetectionSettings();
        MinimumLineScore = minimumLineScore;
        detectorPath = models.Detector.PathOf(ModelFileRole.Model);
        orientationPath = models.Orientation.PathOf(ModelFileRole.Model);
        recognizerPath = models.Recognizer.PathOf(ModelFileRole.Model);
    }

    public string Engine => EngineName;

    public string EngineVersion => $"{models.Identity} {RulesVersion}";

    public string LanguageTag => Languages;

    public int MaxImageDimension => MaxDimension;

    /// <summary>A line whose reading scores below this is not text.</summary>
    public double MinimumLineScore { get; }

    public TextRecognition Recognize(BgrPixels picture, CancellationToken cancellationToken)
    {
        var kept = Read(picture, cancellationToken).Lines.Where(IsText).ToList();
        return new TextRecognition(kept.Select(line => line.Text).ToList(), MedianAngle(kept));
    }

    /// <summary>Whether a line is kept as text: its score and its count of letters and digits reach the bars.</summary>
    public bool IsText(TextLineReading line) =>
            line.Score >= MinimumLineScore && line.Text.EnumerateRunes().Count(rune => Rune.IsLetter(rune) || Rune.IsNumber(rune)) >= MinimumLineCharacters;

    /// <summary>Every line of the picture with both readings and the choice between them.</summary>
    public TextPictureReading Read(BgrPixels picture, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(picture);
        if (picture.Width > MaxDimension || picture.Height > MaxDimension)
        {
            throw new ArgumentException($"The text reader reads pictures of at most {MaxDimension} pixels on each side.", nameof(picture));
        }

        var (map, mapWidth, mapHeight) = Detect(picture, cancellationToken);
        var boxes = TextBoxDetection.ReadingOrder(TextBoxDetection.FindBoxes(map, mapWidth, mapHeight, picture.Width, picture.Height, detection));
        var lines = new List<(TextBox Box, BgrPixels Pixels, TextPoint Direction)>(boxes.Count);
        foreach (var box in boxes)
        {
            if (Cut(picture, box) is { } cut)
            {
                lines.Add((box, cut.Pixels, cut.Direction));
            }
        }

        if (lines.Count == 0)
        {
            return new TextPictureReading(Array.Empty<TextLineReading>(), mapWidth, mapHeight);
        }

        var turnProbabilities = ReadOrientation(lines.Select(line => line.Pixels).ToList(), cancellationToken);
        var upright = ReadLines(lines.Select(line => line.Pixels).ToList(), cancellationToken);
        var again = Enumerable.Range(0, lines.Count).Where(index => ReadsTurnedToo(turnProbabilities[index], upright[index].Score)).ToList();
        var turnedReadings = ReadLines(again.Select(index => TextLinePixels.RotateHalfTurn(lines[index].Pixels)).ToList(), cancellationToken);
        var turned = new Dictionary<int, (string Text, double Score)>();
        for (var position = 0; position < again.Count; position++)
        {
            turned[again[position]] = turnedReadings[position];
        }

        var readings = new List<TextLineReading>(lines.Count);
        for (var index = 0; index < lines.Count; index++)
        {
            var (box, _, direction) = lines[index];
            var steep = Math.Abs(direction.Y) > Math.Abs(direction.X);
            var hasTurned = turned.TryGetValue(index, out var turnedReading);
            var turn = hasTurned && KeepsTurnedReading(turnProbabilities[index], upright[index].Score, turnedReading.Score, steep);
            var (text, score) = turn ? turnedReading : upright[index];
            var angle = (Math.Atan2(direction.Y, direction.X) * 180 / Math.PI) + (turn ? 180 : 0);
            angle = angle > 180 ? angle - 360 : angle <= -180 ? angle + 360 : angle;
            readings.Add(new TextLineReading(
                    box,
                    text,
                    score,
                    turn,
                    turnProbabilities[index],
                    upright[index].Text,
                    upright[index].Score,
                    hasTurned ? turnedReading.Text : null,
                    hasTurned ? turnedReading.Score : null,
                    angle,
                    Math.Sqrt((direction.X * direction.X) + (direction.Y * direction.Y))));
        }

        return new TextPictureReading(readings, mapWidth, mapHeight);
    }

    /// <summary>Whether a line is read again turned half a turn: the classifier takes it for upside down, or its reading scores below 0.9.</summary>
    internal static bool ReadsTurnedToo(double turnProbability, double uprightScore) =>
            turnProbability >= TurnProbability || uprightScore < SureScore;

    /// <summary>
    /// Whether a line's turned reading is kept: when it scores higher than the upright reading, and 0.1
    /// higher for a line that runs mostly across the picture and that the classifier takes for upright.
    /// </summary>
    internal static bool KeepsTurnedReading(double turnProbability, double uprightScore, double turnedScore, bool steep)
    {
        var margin = steep || turnProbability >= TurnProbability ? 0 : LevelLineTurnMargin;
        return turnedScore > uprightScore + margin;
    }

    /// <summary>
    /// The detector's input size for a picture: the picture scaled so its short side is at least 64
    /// and its long side at most 4,000, each side rounded to a multiple of 32 (halves to even), at least 32.
    /// </summary>
    internal static (int Width, int Height) DetectionSize(int width, int height)
    {
        var ratio = Math.Min(width, height) < DetectionMinimumSide ? DetectionMinimumSide / (double)(height < width ? height : width) : 1.0;
        var resizedHeight = (int)(height * ratio);
        var resizedWidth = (int)(width * ratio);
        if (Math.Max(resizedHeight, resizedWidth) > MaxDimension)
        {
            ratio = MaxDimension / (double)Math.Max(resizedHeight, resizedWidth);
            (resizedHeight, resizedWidth) = ((int)(resizedHeight * ratio), (int)(resizedWidth * ratio));
        }

        return (
                Math.Max((int)Math.Round(resizedWidth / (double)DetectionStride, MidpointRounding.ToEven) * DetectionStride, DetectionStride),
                Math.Max((int)Math.Round(resizedHeight / (double)DetectionStride, MidpointRounding.ToEven) * DetectionStride, DetectionStride));
    }

    /// <summary>The probability map over the picture, and its size.</summary>
    internal (float[] Map, int Width, int Height) Detect(BgrPixels picture, CancellationToken cancellationToken)
    {
        // A picture whose sides add up to less than 64 is padded with black to at least 32 x 32 first.
        var source = picture.Width + picture.Height < 2 * DetectionStride ? Pad(picture, Math.Max(DetectionStride, picture.Width), Math.Max(DetectionStride, picture.Height)) : picture;
        var (width, height) = DetectionSize(source.Width, source.Height);
        var resized = TextLinePixels.Resize(source, width, height);
        var plane = width * height;
        var length = 3 * plane;
        var tensor = ArrayPool<float>.Shared.Rent(length);
        try
        {
            var data = resized.Data;
            for (var y = 0; y < height; y++)
            {
                var row = y * resized.Stride;
                var at = y * width;
                for (var x = 0; x < width; x++)
                {
                    var pixel = row + (x * 3);
                    tensor[at + x] = DetectionValues[0][data[pixel]];
                    tensor[plane + at + x] = DetectionValues[1][data[pixel + 1]];
                    tensor[(2 * plane) + at + x] = DetectionValues[2][data[pixel + 2]];
                }
            }

            var map = runtime.RunAsync(
                    detectorPath,
                    priority,
                    (session, options) =>
                    {
                        using var input = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, tensor.AsMemory(0, length), new long[] { 1, 3, height, width });
                        using var outputs = session.Run(options, new[] { session.InputNames[0] }, new[] { input }, new[] { session.OutputNames[0] });
                        var shape = outputs[0].GetTensorTypeAndShape().Shape;
                        if (shape.Length != 4 || shape[2] != height || shape[3] != width)
                        {
                            throw new InvalidDataException($"The text detector returned a map of [{string.Join(", ", shape)}] for an input of {width} x {height}.");
                        }

                        return outputs[0].GetTensorDataAsSpan<float>().ToArray();
                    },
                    cancellationToken).GetAwaiter().GetResult();
            return (map, width, height);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(tensor);
        }
    }

    /// <summary>
    /// The upright cut-out of a box: its minimum-area rectangle warped to its own size, turned a
    /// quarter when it stands, and the direction the line reads in on the picture; none for a box of
    /// no size.
    /// </summary>
    private static (BgrPixels Pixels, TextPoint Direction)? Cut(BgrPixels picture, TextBox box)
    {
        var corners = Enumerable.Range(0, 4).Select(corner => ((int)box[corner].X, (int)box[corner].Y)).ToList();
        var (ordered, _) = TextBoxDetection.Box(OpenCvRectangles.MinAreaRect(corners));
        var width = (int)MathF.Max(Distance(ordered[0], ordered[1]), Distance(ordered[2], ordered[3]));
        var height = (int)MathF.Max(Distance(ordered[0], ordered[3]), Distance(ordered[1], ordered[2]));
        if (width < 1 || height < 1)
        {
            return null;
        }

        var pixels = TextLinePixels.Warp(picture, ordered, width, height);
        if (height / (double)width >= TallLineRatio)
        {
            // Turned a quarter counter-clockwise, the line reads down the picture.
            return (TextLinePixels.RotateCounterClockwise(pixels), new TextPoint(ordered[3].X - ordered[0].X, ordered[3].Y - ordered[0].Y));
        }

        return (pixels, new TextPoint(ordered[1].X - ordered[0].X, ordered[1].Y - ordered[0].Y));
    }

    /// <summary>The orientation classifier's probability that each line is upside down.</summary>
    private double[] ReadOrientation(IReadOnlyList<BgrPixels> lines, CancellationToken cancellationToken)
    {
        var plane = OrientationWidth * OrientationHeight;
        var inputs = new float[lines.Count][];
        for (var line = 0; line < lines.Count; line++)
        {
            var resized = TextLinePixels.Resize(lines[line], OrientationWidth, OrientationHeight);
            var input = new float[3 * plane];
            for (var pixel = 0; pixel < plane; pixel++)
            {
                input[pixel] = OrientationValues[0][resized.Data[(pixel * 3) + 2]];
                input[plane + pixel] = OrientationValues[1][resized.Data[(pixel * 3) + 1]];
                input[(2 * plane) + pixel] = OrientationValues[2][resized.Data[pixel * 3]];
            }

            inputs[line] = input;
        }

        var turnedClass = models.TurnedClass;
        double[] Run(InferenceSession session, RunOptions options, float[] tensor, int rows)
        {
            using var input = OrtValue.CreateTensorValueFromMemory(tensor, new long[] { rows, 3, OrientationHeight, OrientationWidth });
            using var outputs = session.Run(options, new[] { session.InputNames[0] }, new[] { input }, new[] { session.OutputNames[0] });
            var output = outputs[0].GetTensorDataAsSpan<float>();
            var classes = (int)outputs[0].GetTensorTypeAndShape().Shape[^1];
            var result = new double[rows];
            for (var row = 0; row < rows; row++)
            {
                result[row] = output[(row * classes) + turnedClass];
            }

            return result;
        }

        if (runtime.DeviceFor(orientationPath).IsGpu)
        {
            // On a graphics adapter the lines of the pictures in flight join fuller runs.
            return runtime.Rows<double>($"{Path.GetFullPath(orientationPath)}|orientation", 3 * plane, OrientationRows, (tensor, rows, runPriority, token) =>
                            runtime.RunAsync(orientationPath, runPriority, (session, options) => Run(session, options, tensor, rows), token))
                    .RunAsync(inputs, priority, cancellationToken)
                    .GetAwaiter().GetResult();
        }

        var probabilities = new double[lines.Count];
        for (var start = 0; start < lines.Count; start += OrientationBatchSize)
        {
            var count = Math.Min(OrientationBatchSize, lines.Count - start);
            var tensor = new float[count * 3 * plane];
            for (var row = 0; row < count; row++)
            {
                inputs[start + row].CopyTo(tensor, row * 3 * plane);
            }

            runtime.RunAsync(orientationPath, priority, (session, options) => Run(session, options, tensor, count), cancellationToken)
                    .GetAwaiter().GetResult()
                    .CopyTo(probabilities, start);
        }

        return probabilities;
    }

    /// <summary>
    /// The reading and score of each line. Every line is read as it would be alone (<see cref="LineInput"/>):
    /// on a graphics adapter the lines of one padded width, from every picture in flight, go through the
    /// recognizer together, up to <see cref="RecognitionRows"/> at a time; on the CPU each line runs alone.
    /// No line is padded for another.
    /// </summary>
    private (string Text, double Score)[] ReadLines(IReadOnlyList<BgrPixels> lines, CancellationToken cancellationToken)
    {
        var results = new (string Text, double Score)[lines.Count];
        var inputs = lines.Select(LineInput).ToArray();
        var characters = models.Characters;
        var onGpu = runtime.DeviceFor(recognizerPath).IsGpu;

        // The best class and its score at every time step of each row.
        (int[] Best, float[] Probability)[] Run(InferenceSession session, RunOptions options, float[] tensor, int rows, int width)
        {
            using var input = OrtValue.CreateTensorValueFromMemory(tensor, new long[] { rows, 3, LineHeight, width });
            using var outputs = session.Run(options, new[] { session.InputNames[0] }, new[] { input }, new[] { session.OutputNames[0] });
            var shape = outputs[0].GetTensorTypeAndShape().Shape;
            if (shape.Length != 3 || shape[2] != characters.ClassCount)
            {
                throw new InvalidDataException($"The text recognizer returned [{string.Join(", ", shape)}]; its dictionary has {characters.ClassCount} classes.");
            }

            var output = outputs[0].GetTensorDataAsSpan<float>();
            var timeSteps = (int)shape[1];
            var classes = (int)shape[2];
            var result = new (int[] Best, float[] Probability)[rows];
            for (var row = 0; row < rows; row++)
            {
                var best = new int[timeSteps];
                var probability = new float[timeSteps];
                for (var step = 0; step < timeSteps; step++)
                {
                    var scores = output.Slice(((row * timeSteps) + step) * classes, classes);
                    var index = TensorPrimitives.IndexOfMax(scores);
                    best[step] = index;
                    probability[step] = scores[index];
                }

                result[row] = (best, probability);
            }

            return result;
        }

        foreach (var group in Enumerable.Range(0, lines.Count).GroupBy(index => inputs[index].Width).OrderBy(group => group.Key))
        {
            var width = group.Key;
            if (onGpu)
            {
                var read = runtime.Rows<(int[] Best, float[] Probability)>($"{Path.GetFullPath(recognizerPath)}|{width}", 3 * LineHeight * width, RecognitionRows, (tensor, rows, runPriority, token) =>
                                runtime.RunAsync(recognizerPath, runPriority, (session, options) => Run(session, options, tensor, rows, width), token))
                        .RunAsync(group.Select(index => inputs[index].Values).ToArray(), priority, cancellationToken)
                        .GetAwaiter().GetResult();
                var at = 0;
                foreach (var index in group)
                {
                    results[index] = Decode(read[at].Best, read[at].Probability, characters);
                    at++;
                }

                continue;
            }

            foreach (var index in group)
            {
                var tensor = inputs[index].Values.ToArray();
                var (best, probability) = runtime.RunAsync(recognizerPath, priority, (session, options) => Run(session, options, tensor, 1, width), cancellationToken)
                        .GetAwaiter().GetResult()[0];
                results[index] = Decode(best, probability, characters);
            }
        }

        return results;
    }

    /// <summary>
    /// A line as the recognizer reads it: 48 pixels high at its own width over height (squeezed to
    /// 3,200 wide when wider), normalised to -1..1, planar, and zero-padded on the right to the next of
    /// the widths 320, 480 .. 3,200, so lines of one width share a model shape.
    /// </summary>
    internal static (float[] Values, int Width) LineInput(BgrPixels line)
    {
        var ratio = line.Width / (double)line.Height;
        var natural = (int)(LineHeight * Math.Max(LineMinimumWidth / (double)LineHeight, ratio));
        int resizedWidth;
        if (natural > LineMaximumWidth)
        {
            resizedWidth = LineMaximumWidth;
        }
        else
        {
            var wanted = Math.Ceiling(LineHeight * ratio);
            resizedWidth = wanted > natural ? natural : (int)wanted;
        }

        var width = Math.Min(LineMaximumWidth, (Math.Max(LineMinimumWidth, Math.Min(natural, LineMaximumWidth)) + LineWidthStep - 1) / LineWidthStep * LineWidthStep);
        var resized = TextLinePixels.Resize(line, resizedWidth, LineHeight);
        var values = new float[3 * LineHeight * width];
        var plane = LineHeight * width;
        for (var y = 0; y < LineHeight; y++)
        {
            for (var x = 0; x < resizedWidth; x++)
            {
                var pixel = (y * resized.Stride) + (x * 3);
                for (var channel = 0; channel < 3; channel++)
                {
                    values[(channel * plane) + (y * width) + x] = LineValues[resized.Data[pixel + channel]];
                }
            }
        }

        return (values, width);
    }

    /// <summary>Greedy CTC decoding: repeats collapse, blanks drop; the score is the mean probability of the classes kept.</summary>
    internal static (string Text, double Score) Decode(ReadOnlySpan<int> best, ReadOnlySpan<float> probability, TextRecognitionCharacters characters)
    {
        var text = new StringBuilder();
        var sum = 0.0;
        var count = 0;
        var previous = -1;
        for (var step = 0; step < best.Length; step++)
        {
            var index = best[step];
            if (index != 0 && index != previous)
            {
                text.Append(characters.Of(index));
                sum += probability[step];
                count++;
            }

            previous = index;
        }

        return (text.ToString(), count == 0 ? 0 : sum / count);
    }

    /// <summary>The length-weighted median of the lines' angles, or none without lines.</summary>
    internal static double? MedianAngle(IReadOnlyList<TextLineReading> lines)
    {
        if (lines.Count == 0)
        {
            return null;
        }

        var sorted = lines.OrderBy(line => line.Angle).ToList();
        var half = sorted.Sum(line => line.Length) / 2;
        var cumulative = 0.0;
        foreach (var line in sorted)
        {
            cumulative += line.Length;
            if (cumulative >= half)
            {
                return line.Angle;
            }
        }

        return sorted[^1].Angle;
    }

    public void Dispose()
    {
    }

    private static float Distance(TextPoint a, TextPoint b)
    {
        var dx = (float)a.X - (float)b.X;
        var dy = (float)a.Y - (float)b.Y;
        return MathF.Sqrt((dx * dx) + (dy * dy));
    }

    private static BgrPixels Pad(BgrPixels picture, int width, int height)
    {
        var padded = BgrPixels.Create(width, height);
        for (var y = 0; y < picture.Height; y++)
        {
            picture.Data.AsSpan(y * picture.Stride, picture.Stride).CopyTo(padded.Data.AsSpan(y * padded.Stride, picture.Stride));
        }

        return padded;
    }

    private static float[][] ChannelValues(Func<float, float> blue, Func<float, float> green, Func<float, float> red, double blueOffset, double greenOffset, double redOffset)
    {
        var scales = new[] { blue, green, red };
        var offsets = new[] { (float)blueOffset, (float)greenOffset, (float)redOffset };
        return Enumerable.Range(0, 3).Select(channel => Enumerable.Range(0, 256).Select(value => scales[channel](value) + offsets[channel]).ToArray()).ToArray();
    }

    /// <summary>The orientation classifier's values of red, green and blue: x / 255 less the ImageNet mean, over its deviation.</summary>
    private static float[][] OrientationChannelValues()
    {
        var mean = new[] { 0.485f, 0.456f, 0.406f };
        var deviation = new[] { 0.229f, 0.224f, 0.225f };
        var scale = (float)(1.0 / 255.0);
        return Enumerable.Range(0, 3).Select(channel => Enumerable.Range(0, 256).Select(value => ((value * scale) - mean[channel]) / deviation[channel]).ToArray()).ToArray();
    }
}
