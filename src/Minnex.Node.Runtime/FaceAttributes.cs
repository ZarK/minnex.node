using System.Globalization;
using System.Numerics.Tensors;

namespace Minnex.Node.Runtime;

/// <summary>
/// The image and text encoder that reads face attributes zero-shot. Both sides give unit-length
/// vectors in one space; the image side resizes each square face crop to its square input.
/// </summary>
public interface IFaceAttributeEncoder
{
    string ModelVersion { get; }

    /// <summary>The factor the model's logits apply to a cosine.</summary>
    float LogitScale { get; }

    /// <summary>The crops' vectors, asked of the model lane with <paramref name="priority"/>, the priority of the job's step that reads them.</summary>
    IReadOnlyList<float[]> EmbedImages(IReadOnlyList<FacePicture> crops, ModelWorkPriority priority);

    IReadOnlyList<float[]> EmbedTexts(IReadOnlyList<string> texts);
}

/// <summary>One attribute value and the prompts that describe it.</summary>
public sealed record FaceAttributeValue(string Value, IReadOnlyList<string> Prompts);

/// <summary>
/// An attribute and the prompt-bearing values scored for it. For <c>expression</c> and <c>eyewear</c>,
/// <see cref="FaceAttributeReading.Value"/> is one of <see cref="Values"/>; for <c>age</c>, <see cref="Values"/>
/// holds the 13 ordinal <see cref="FaceAttributeLabels.AgeBands"/> whose probabilities roll up onto
/// <see cref="FaceAttributeLabels.CoarseAgeLabels"/> in <see cref="FaceAttributeReading.Value"/>.
/// </summary>
public sealed record FaceAttributeGroup(string Attribute, IReadOnlyList<FaceAttributeValue> Values);

/// <summary>
/// One band on the ordinal age scale: its band label, the canonical coarse age class it rolls into,
/// its inclusive/exclusive span and midpoint in years, and its neutral prompt phrases.
/// </summary>
public sealed record FaceAgeBand(
    string Value,
    string CoarseLabel,
    float MinYears,
    float MaxYears,
    float MidpointYears,
    IReadOnlyList<string> Prompts)
{
    /// <summary>The width of this band in years.</summary>
    public float SpanYears => MaxYears - MinYears;

    public FaceAttributeValue ToAttributeValue() => new(Value, Prompts);
}

/// <summary>
/// One face to read attributes from: its normalized box and optional five-point landmarks
/// (left eye, right eye, nose, left mouth corner, right mouth corner) as x, y fractions of the picture.
/// </summary>
public sealed record FaceAttributeTarget(FaceBox Box, float[]? Landmarks = null);

/// <summary>
/// Ordinal age reading of one face: the winning canonical coarse age class and its rolled-up probability,
/// continuous expected age and standard deviation in years, the calibrated band probability distribution
/// aligned with <see cref="FaceAttributeLabels.AgeBands"/>, and optional raw 9-band FairFace logits from
/// a dedicated age model.
/// </summary>
public sealed record FaceAgeReading(
    string Age,
    float AgeP,
    float AgeEst,
    float AgeSd,
    float[] AgeProbs,
    float[]? BandLogits = null)
{
    /// <summary>Compact uint8 encoding of <see cref="AgeProbs"/> (0..255, rounded half to even) for storage.</summary>
    public byte[] QuantizedProbs() => FaceAttributeReader.QuantizeAgeProbs(AgeProbs);

    /// <summary>Converts this age reading into a <see cref="FaceAttributeReading"/> for the <c>age</c> attribute.</summary>
    public FaceAttributeReading ToAttributeReading() =>
        new("age", Age, AgeP, AgeEst, AgeSd, (float[])AgeProbs.Clone());

    /// <summary>
    /// Replaces the age fields of <paramref name="reading"/> when its attribute is <c>age</c>,
    /// and returns non-age readings (such as <c>expression</c> and <c>eyewear</c>) unchanged.
    /// </summary>
    public FaceAttributeReading MergeInto(FaceAttributeReading reading)
    {
        ArgumentNullException.ThrowIfNull(reading);
        return string.Equals(reading.Attribute, "age", StringComparison.Ordinal)
            ? reading with { Value = Age, Probability = AgeP, AgeEst = AgeEst, AgeSd = AgeSd, AgeProbs = (float[])AgeProbs.Clone() }
            : reading;
    }

    /// <summary>
    /// Returns a copy of <paramref name="readings"/> with its <c>age</c> entry replaced by this reading,
    /// keeping <c>expression</c>, <c>eyewear</c>, and other attribute readings intact. Appends an <c>age</c>
    /// entry when none is present.
    /// </summary>
    public IReadOnlyList<FaceAttributeReading> MergeInto(IReadOnlyList<FaceAttributeReading> readings)
    {
        ArgumentNullException.ThrowIfNull(readings);
        var merged = new List<FaceAttributeReading>(readings.Count + 1);
        var replaced = false;
        for (var i = 0; i < readings.Count; i++)
        {
            var entry = readings[i] ?? throw new ArgumentException($"Reading {i} must not be null.", nameof(readings));
            if (string.Equals(entry.Attribute, "age", StringComparison.Ordinal))
            {
                merged.Add(MergeInto(entry));
                replaced = true;
            }
            else
            {
                merged.Add(entry);
            }
        }

        if (!replaced)
        {
            merged.Add(ToAttributeReading());
        }

        return merged;
    }

    /// <summary>
    /// Returns a copy of <paramref name="result"/> with its age reading and <c>age</c> attribute entry
    /// replaced by this reading, keeping expression, eyewear, and crop embedding intact.
    /// </summary>
    public FaceAttributesResult MergeInto(FaceAttributesResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result with
        {
            Readings = MergeInto(result.Readings),
            AgeReading = this,
        };
    }
}

/// <summary>
/// The value read for one attribute and its probability among the group's values.
/// For <c>age</c>, <see cref="Value"/> and <see cref="Probability"/> hold the winning canonical coarse age class
/// rolled up from the ordinal age bands, while <see cref="AgeEst"/>, <see cref="AgeSd"/>, and <see cref="AgeProbs"/>
/// carry the continuous age expectation, uncertainty in years, and full ordinal band probabilities.
/// </summary>
public sealed record FaceAttributeReading(
    string Attribute,
    string Value,
    double Probability,
    float? AgeEst = null,
    float? AgeSd = null,
    float[]? AgeProbs = null);

/// <summary>
/// Complete attribute output for one face: attribute readings in group order, the structured ordinal age reading,
/// and the L2-normalized face-crop embedding produced by the attribute encoder in the same inference pass.
/// </summary>
public sealed record FaceAttributesResult(
    IReadOnlyList<FaceAttributeReading> Readings,
    FaceAgeReading AgeReading,
    float[] CropEmbedding);

/// <summary>The zero-shot label sets of face attributes: expression, ordinal age bands, and eyewear.</summary>
public static class FaceAttributeLabels
{
    /// <summary>Two phrasings per prompt, averaged: steadier than one caption template.</summary>
    public static readonly IReadOnlyList<string> Templates = new[] { "this is a photo of {0}.", "a photo showing {0}." };

    /// <summary>The seven canonical coarse age classes in ascending age order.</summary>
    public static readonly IReadOnlyList<string> CoarseAgeLabels = new[]
    {
        "baby",
        "toddler",
        "child",
        "teen",
        "adult",
        "middle",
        "senior",
    };

    /// <summary>
    /// Thirteen balanced ordinal age bands spanning infancy through late old age.
    /// Every band has two neutral, non-era-biased prompts so no age class receives extra prompt weight.
    /// </summary>
    public static readonly IReadOnlyList<FaceAgeBand> AgeBands = new[]
    {
        new FaceAgeBand("0-1", "baby", 0f, 1f, 0.5f, new[] { "a baby", "an infant under one year old" }),
        new FaceAgeBand("1-2", "toddler", 1f, 3f, 2f, new[] { "a toddler", "a two-year-old toddler" }),
        new FaceAgeBand("3-5", "child", 3f, 6f, 4.5f, new[] { "a small child", "a four-year-old child" }),
        new FaceAgeBand("6-9", "child", 6f, 10f, 8f, new[] { "a child", "an eight-year-old child" }),
        new FaceAgeBand("10-13", "child", 10f, 14f, 12f, new[] { "a preteen", "a twelve-year-old child" }),
        new FaceAgeBand("14-17", "teen", 14f, 18f, 16f, new[] { "a teenager", "a sixteen-year-old teenager" }),
        new FaceAgeBand("18-24", "adult", 18f, 25f, 21.5f, new[] { "a young adult in their early twenties", "a twenty-one-year-old adult" }),
        new FaceAgeBand("25-34", "adult", 25f, 35f, 30f, new[] { "an adult around thirty", "a thirty-year-old adult" }),
        new FaceAgeBand("35-44", "middle", 35f, 45f, 40f, new[] { "an adult around forty", "a forty-year-old adult" }),
        new FaceAgeBand("45-54", "middle", 45f, 55f, 50f, new[] { "a middle-aged person around fifty", "a fifty-year-old person" }),
        new FaceAgeBand("55-64", "middle", 55f, 65f, 60f, new[] { "an older middle-aged adult around sixty", "a sixty-year-old person" }),
        new FaceAgeBand("65-74", "senior", 65f, 75f, 70f, new[] { "a senior adult around seventy", "a seventy-year-old senior" }),
        new FaceAgeBand("75+", "senior", 75f, 90f, 82.5f, new[] { "an elderly person in their eighties", "a very elderly senior" }),
    };

    /// <summary>
    /// All prompt-bearing attribute groups embedded by <see cref="FaceAttributeReader"/>.
    /// For <c>age</c>, the group lists the 13 ordinal <see cref="AgeBands"/> scored at text-embedding time;
    /// <see cref="FaceAttributeReader.Classify"/> sums their calibrated probabilities onto
    /// <see cref="CoarseAgeLabels"/> for <see cref="FaceAttributeReading.Value"/>.
    /// </summary>
    public static readonly IReadOnlyList<FaceAttributeGroup> Groups = new[]
    {
        new FaceAttributeGroup("expression", new[]
        {
            new FaceAttributeValue("smiling", new[] { "a smiling face", "a person laughing" }),
            new FaceAttributeValue("neutral", new[] { "a face with a neutral expression", "a serious face" }),
        }),
        new FaceAttributeGroup("age", AgeBands.Select(band => band.ToAttributeValue()).ToArray()),
        new FaceAttributeGroup("eyewear", new[]
        {
            new FaceAttributeValue("glasses", new[] { "a person wearing glasses" }),
            new FaceAttributeValue("sunglasses", new[] { "a person wearing sunglasses" }),
            new FaceAttributeValue("none", new[] { "a person without glasses" }),
        }),
    };

    /// <summary>Every prompt in every template, lower-cased as the model's training text is.</summary>
    public static IReadOnlyList<string> Texts(FaceAttributeValue value) =>
                    value.Prompts.SelectMany(prompt => Templates.Select(template => string.Format(CultureInfo.InvariantCulture, template, prompt).ToLowerInvariant())).ToList();

    /// <summary>Every prompt of an ordinal age band in every template, lower-cased.</summary>
    public static IReadOnlyList<string> Texts(FaceAgeBand band) => Texts(band.ToAttributeValue());
}

/// <summary>A rectangle of picture pixels: left and top inclusive, right and bottom exclusive.</summary>
public readonly record struct PixelRectangle(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;

    public int Height => Bottom - Top;
}

/// <summary>
/// Reads face attributes from an edge-padded square crop around each face, 1.5 times the face's larger side,
/// deskewing head roll when valid five-point landmarks are supplied. Faces under 40 px (measured at 1280 px,
/// scaled to the picture) get no reading. Expression and eyewear take the softmax winner of the scaled cosines
/// between the crop and each value's normalized prompt mean; age scores the balanced ordinal age bands with a
/// calibrated softmax temperature, computes continuous expected age and uncertainty in years, and rolls band
/// probabilities onto the seven canonical coarse age classes.
/// </summary>
public sealed class FaceAttributeReader
{
    public const int MinimumPixels = 40;
    public const double CropSideOverFace = 1.5;

    /// <summary>Head roll angles smaller than half a degree skip bilinear resampling and use the crisp unrotated crop.</summary>
    public const double MinDeskewAngleRadians = 0.5 * Math.PI / 180.0;

    /// <summary>Maximum absolute head roll angle corrected during deskewing (45 degrees).</summary>
    public const double MaxDeskewAngleRadians = Math.PI / 4.0;

    /// <summary>
    /// Softmax temperature applied to scaled age logits so SigLIP 2's high binary logit scale (~112.67) does not
    /// collapse ordinal age probabilities onto a single spiky bin while preserving sharp band discrimination
    /// across infancy through late old age.
    /// </summary>
    public const double DefaultAgeSoftmaxTemperature = 1.5;

    /// <summary>
    /// Revision tag appended to <see cref="IFaceAttributeEncoder.ModelVersion"/> so stores invalidate and re-read
    /// attributes when cropping, alignment, or ordinal age calibration changes.
    /// </summary>
    public const string ReaderVersion = "v3";

    /// <summary>Hard upper bound on crop side length in pixels so oversized inputs cannot exhaust memory.</summary>
    public const int MaxCropSidePixels = 16384;

    /// <summary>Maximum crop side length relative to the source picture's longer edge.</summary>
    public const double MaxCropSideOverLongEdge = 2.5;

    private const int MaxNonAgeGroupValues = 8;
    private const int MaxCropPixelExtent = 1 << 19;
    internal static readonly int[] BandCoarseIndices = BuildBandCoarseIndices();

    private readonly IFaceAttributeEncoder encoder;
    private readonly IReadOnlyList<(FaceAttributeGroup Group, float[][] Vectors)> labels;
    private readonly float[][] ageBandVectors;

    public FaceAttributeReader(IFaceAttributeEncoder encoder)
        : this(encoder, DefaultAgeSoftmaxTemperature)
    {
    }

    public FaceAttributeReader(IFaceAttributeEncoder encoder, double ageSoftmaxTemperature)
    {
        this.encoder = encoder ?? throw new ArgumentNullException(nameof(encoder));
        if (!double.IsFinite(ageSoftmaxTemperature) || ageSoftmaxTemperature <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(ageSoftmaxTemperature), "The age softmax temperature must be finite and positive.");
        }

        AgeSoftmaxTemperature = ageSoftmaxTemperature;
        labels = FaceAttributeLabels.Groups
                        .Select(group => (group, group.Values.Select(value => MeanDirection(encoder.EmbedTexts(FaceAttributeLabels.Texts(value)))).ToArray()))
                        .ToList();
        ageBandVectors = labels.First(entry => entry.Group.Attribute == "age").Vectors;
    }

    public string ModelVersion => $"{encoder.ModelVersion}/{ReaderVersion}";

    public double AgeSoftmaxTemperature { get; }

    public static bool IsReadable(DetectedFace face, double pixelScale)
    {
        ArgumentNullException.ThrowIfNull(face);
        return face.Px >= MinimumPixels * pixelScale;
    }

    /// <summary>
    /// The square crop around a face: <paramref name="cropScale"/> times its larger side (default 1.5), centred
    /// on the box, with box width and height fractions clamped to <c>[0, 1]</c> of the picture and capped at
    /// <see cref="MaxCropSidePixels"/>. May extend past the picture's edges;
    /// <see cref="Crop(FacePicture, PixelRectangle)"/> pads out-of-bounds pixels by edge clamping so faces near
    /// borders never lose their aspect ratio.
    /// </summary>
    public static PixelRectangle CropOf(FaceBox box, int pictureWidth, int pictureHeight, double cropScale = CropSideOverFace)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pictureWidth, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pictureHeight, 0);
        if (!double.IsFinite(cropScale) || cropScale <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(cropScale), "The crop scale must be finite and positive.");
        }

        if (!double.IsFinite(box.CenterX) || !double.IsFinite(box.CenterY) || !double.IsFinite(box.Width) || !double.IsFinite(box.Height))
        {
            throw new ArgumentException("A face box must have finite coordinates and dimensions.", nameof(box));
        }

        var clampedWidth = Math.Clamp(box.Width, 0.0, 1.0) * pictureWidth;
        var clampedHeight = Math.Clamp(box.Height, 0.0, 1.0) * pictureHeight;
        var sidePixels = Math.Min(Math.Max(clampedWidth, clampedHeight) * cropScale, MaxCropSidePixels);
        var size = Math.Max(1, (int)Math.Round(sidePixels, MidpointRounding.ToEven));
        var centreX = box.CenterX * pictureWidth;
        var centreY = box.CenterY * pictureHeight;
        if (Math.Abs(centreX) > MaxCropPixelExtent || Math.Abs(centreY) > MaxCropPixelExtent)
        {
            throw new ArgumentOutOfRangeException(nameof(box), "The face crop centre exceeds the maximum supported pixel range.");
        }

        var left = (int)Math.Round(centreX - (size / 2.0), MidpointRounding.ToEven);
        var top = (int)Math.Round(centreY - (size / 2.0), MidpointRounding.ToEven);
        return new PixelRectangle(left, top, left + size, top + size);
    }

    internal static int MaxAllowedCropSide(FacePicture picture) =>
        (int)Math.Clamp((long)Math.Ceiling(picture.LongEdge * MaxCropSideOverLongEdge), 1L, MaxCropSidePixels);

    /// <summary>
    /// Cuts <paramref name="rectangle"/> from <paramref name="picture"/>, clamping coordinates past any picture
    /// edge to the nearest border pixel so out-of-bounds crops preserve their square geometry without aspect squashing.
    /// </summary>
    public static FacePicture Crop(FacePicture picture, PixelRectangle rectangle)
    {
        ArgumentNullException.ThrowIfNull(picture);
        if (rectangle.Width <= 0 || rectangle.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(rectangle), "A face crop must have positive width and height.");
        }

        var maxAllowedSide = MaxAllowedCropSide(picture);
        if (rectangle.Width > maxAllowedSide || rectangle.Height > maxAllowedSide)
        {
            throw new ArgumentOutOfRangeException(nameof(rectangle), $"A face crop side must be at most {maxAllowedSide} pixels for a {picture.Width}x{picture.Height} picture.");
        }

        var dstWidth = rectangle.Width;
        var dstHeight = rectangle.Height;
        var rgb = new byte[checked(dstWidth * dstHeight * 3)];
        var srcWidth = picture.Width;
        var srcHeight = picture.Height;
        var src = picture.Rgb;

        if (rectangle.Left >= 0 && rectangle.Top >= 0 && rectangle.Right <= srcWidth && rectangle.Bottom <= srcHeight)
        {
            for (var row = 0; row < dstHeight; row++)
            {
                Buffer.BlockCopy(src, (((rectangle.Top + row) * srcWidth) + rectangle.Left) * 3, rgb, row * dstWidth * 3, dstWidth * 3);
            }

            return new FacePicture(dstWidth, dstHeight, rgb);
        }

        var overlapLeft = (int)Math.Clamp(-(long)rectangle.Left, 0L, dstWidth);
        var overlapRight = (int)Math.Clamp((long)srcWidth - rectangle.Left, 0L, dstWidth);
        var leftPadEnd = overlapLeft;
        var rightPadStart = overlapRight;
        for (var row = 0; row < dstHeight; row++)
        {
            var sourceY = (int)Math.Clamp((long)rectangle.Top + row, 0L, srcHeight - 1);
            var srcRowOffset = sourceY * srcWidth * 3;
            var dstRowOffset = row * dstWidth * 3;

            if (leftPadEnd > 0)
            {
                var r = src[srcRowOffset];
                var g = src[srcRowOffset + 1];
                var b = src[srcRowOffset + 2];
                for (var col = 0; col < leftPadEnd; col++)
                {
                    var dst = dstRowOffset + (col * 3);
                    rgb[dst] = r;
                    rgb[dst + 1] = g;
                    rgb[dst + 2] = b;
                }
            }

            if (overlapRight > overlapLeft)
            {
                Buffer.BlockCopy(
                    src,
                    srcRowOffset + ((rectangle.Left + overlapLeft) * 3),
                    rgb,
                    dstRowOffset + (overlapLeft * 3),
                    (overlapRight - overlapLeft) * 3);
            }

            if (rightPadStart < dstWidth)
            {
                var edgeOffset = srcRowOffset + ((srcWidth - 1) * 3);
                var r = src[edgeOffset];
                var g = src[edgeOffset + 1];
                var b = src[edgeOffset + 2];
                for (var col = rightPadStart; col < dstWidth; col++)
                {
                    var dst = dstRowOffset + (col * 3);
                    rgb[dst] = r;
                    rgb[dst + 1] = g;
                    rgb[dst + 2] = b;
                }
            }
        }

        return new FacePicture(dstWidth, dstHeight, rgb);
    }

    /// <summary>
    /// Computes the clockwise head roll angle in radians clamped to <c>[-pi/4, pi/4]</c> from normalized five-point
    /// landmarks (left eye at indices 0..1, right eye at 2..3, nose at 4..5, mouth corners at 6..9). Returns <c>0</c>
    /// when landmarks are absent, incomplete, non-finite, collapsed, far from <paramref name="box"/>, or inconsistent
    /// with the mouth orientation.
    /// </summary>
    public static double RollRadians(FaceBox box, ReadOnlySpan<float> landmarks, int pictureWidth, int pictureHeight)
    {
        if (pictureWidth <= 0 || pictureHeight <= 0 || landmarks.Length != 10)
        {
            return 0.0;
        }

        if (!double.IsFinite(box.CenterX) || !double.IsFinite(box.CenterY) || !double.IsFinite(box.Width) || !double.IsFinite(box.Height))
        {
            return 0.0;
        }

        for (var i = 0; i < landmarks.Length; i++)
        {
            if (!float.IsFinite(landmarks[i]))
            {
                return 0.0;
            }
        }

        double leftEyeX = landmarks[0] * pictureWidth;
        double leftEyeY = landmarks[1] * pictureHeight;
        double rightEyeX = landmarks[2] * pictureWidth;
        double rightEyeY = landmarks[3] * pictureHeight;
        double dx = rightEyeX - leftEyeX;
        double dy = rightEyeY - leftEyeY;
        double eyeDistance = double.Hypot(dx, dy);
        double boxWidth = Math.Max(0.0, box.Width) * pictureWidth;
        double boxHeight = Math.Max(0.0, box.Height) * pictureHeight;
        double minBoxSide = Math.Min(boxWidth, boxHeight);
        if (!double.IsFinite(eyeDistance) || eyeDistance < Math.Max(1.0, minBoxSide * 0.05))
        {
            return 0.0;
        }

        double eyeMidX = (leftEyeX + rightEyeX) * 0.5;
        double eyeMidY = (leftEyeY + rightEyeY) * 0.5;
        double boxCentreX = box.CenterX * pictureWidth;
        double boxCentreY = box.CenterY * pictureHeight;
        double maxAllowedOffset = Math.Max(Math.Max(boxWidth, boxHeight) * 1.5, 4.0);
        if (double.Hypot(eyeMidX - boxCentreX, eyeMidY - boxCentreY) > maxAllowedOffset)
        {
            return 0.0;
        }

        var roll = Math.Atan2(dy, dx);
        if (!(landmarks[6] == 0f && landmarks[7] == 0f && landmarks[8] == 0f && landmarks[9] == 0f))
        {
            double mouthMidX = (landmarks[6] + landmarks[8]) * 0.5 * pictureWidth;
            double mouthMidY = (landmarks[7] + landmarks[9]) * 0.5 * pictureHeight;
            double toMouthX = mouthMidX - eyeMidX;
            double toMouthY = mouthMidY - eyeMidY;
            double mouthDist = double.Hypot(toMouthX, toMouthY);
            if (mouthDist >= eyeDistance * 0.25)
            {
                double downX = -Math.Sin(roll);
                double downY = Math.Cos(roll);
                double dot = (toMouthX * downX) + (toMouthY * downY);
                if (dot < -0.25 * mouthDist)
                {
                    return 0.0;
                }
            }
        }

        return Math.Clamp(roll, -MaxDeskewAngleRadians, MaxDeskewAngleRadians);
    }

    /// <summary>
    /// Crops a square around <paramref name="box"/> at <paramref name="cropScale"/> times its larger side with edge
    /// clamping, deskewing head roll when valid five-point <paramref name="landmarks"/> are supplied and the roll
    /// angle reaches <see cref="MinDeskewAngleRadians"/>.
    /// </summary>
    public static FacePicture Crop(FacePicture picture, FaceBox box, float[]? landmarks = null, double cropScale = CropSideOverFace)
    {
        ArgumentNullException.ThrowIfNull(picture);
        var rectangle = CropOf(box, picture.Width, picture.Height, cropScale);
        var roll = landmarks is null ? 0.0 : RollRadians(box, landmarks, picture.Width, picture.Height);
        if (Math.Abs(roll) < MinDeskewAngleRadians)
        {
            return Crop(picture, rectangle);
        }

        var size = rectangle.Width;
        var maxAllowedSide = MaxAllowedCropSide(picture);
        if (size > maxAllowedSide)
        {
            throw new ArgumentOutOfRangeException(nameof(cropScale), $"A face crop side must be at most {maxAllowedSide} pixels for a {picture.Width}x{picture.Height} picture.");
        }

        var centreX = (box.CenterX * picture.Width) - 0.5;
        var centreY = (box.CenterY * picture.Height) - 0.5;
        var half = (size - 1) / 2.0;
        var cos = Math.Cos(roll);
        var sin = Math.Sin(roll);
        Span<double> map = stackalloc double[]
        {
            cos, -sin, centreX - (cos * half) + (sin * half),
            sin, cos, centreY - (sin * half) - (cos * half),
        };
        var rgb = BilinearWarp.Sample(picture.Rgb, picture.Width, picture.Height, map, size, size, replicateEdges: true);
        return new FacePicture(size, size, rgb);
    }

    /// <summary>Crops one <see cref="FaceAttributeTarget"/> at <paramref name="cropScale"/> times its larger side using its box and optional five-point landmarks.</summary>
    public static FacePicture Crop(FacePicture picture, FaceAttributeTarget target, double cropScale = CropSideOverFace)
    {
        ArgumentNullException.ThrowIfNull(target);
        return Crop(picture, target.Box, target.Landmarks, cropScale);
    }

    /// <summary>
    /// Scores raw scaled age logits (one per band in <see cref="FaceAttributeLabels.AgeBands"/>) with
    /// <paramref name="temperature"/>, producing the ordinal band distribution, continuous expected age and
    /// uncertainty in years, and the rolled-up canonical coarse age class.
    /// </summary>
    /// <remarks>
    /// Continuous uncertainty uses the law of total variance for a piecewise-uniform mixture over the bands:
    /// <c>Var(age) = sum(p_i * ((m_i - mu)^2 + w_i^2 / 12))</c>, where <c>m_i</c> is band midpoint and <c>w_i</c>
    /// is band width. This preserves non-zero within-band uncertainty on a single sharp band while widening cleanly
    /// on multimodal or flat distributions.
    /// </remarks>
    public static FaceAgeReading ScoreAgeLogits(ReadOnlySpan<double> logits, double temperature = DefaultAgeSoftmaxTemperature) =>
        ScoreAgeLogitsCore(logits, temperature).Reading;

    private static (FaceAgeReading Reading, double CoarseProbability) ScoreAgeLogitsCore(ReadOnlySpan<double> logits, double temperature)
    {
        var bands = FaceAttributeLabels.AgeBands;
        if (logits.Length != bands.Count)
        {
            throw new ArgumentException($"Ordinal age scoring needs {bands.Count} logits; got {logits.Length}.", nameof(logits));
        }

        if (!double.IsFinite(temperature) || temperature <= 0.0)
        {
            throw new ArgumentOutOfRangeException(nameof(temperature), "The age softmax temperature must be finite and positive.");
        }

        Span<double> scaled = stackalloc double[bands.Count];
        for (var i = 0; i < bands.Count; i++)
        {
            scaled[i] = logits[i] / temperature;
        }

        var probsDouble = (Span<double>)(stackalloc double[bands.Count]);
        Softmax(scaled, probsDouble);
        var probs = new float[bands.Count];
        var expectedAge = 0.0;
        for (var i = 0; i < bands.Count; i++)
        {
            probs[i] = (float)probsDouble[i];
            expectedAge += probsDouble[i] * bands[i].MidpointYears;
        }

        var variance = 0.0;
        for (var i = 0; i < bands.Count; i++)
        {
            var diff = bands[i].MidpointYears - expectedAge;
            var span = (double)bands[i].SpanYears;
            variance += probsDouble[i] * ((diff * diff) + (span * span / 12.0));
        }

        var standardDeviation = Math.Sqrt(Math.Max(0.0, variance));

        Span<double> coarseProbs = stackalloc double[FaceAttributeLabels.CoarseAgeLabels.Count];
        for (var i = 0; i < bands.Count; i++)
        {
            coarseProbs[BandCoarseIndices[i]] += probsDouble[i];
        }

        var bestCoarse = 0;
        for (var c = 1; c < coarseProbs.Length; c++)
        {
            if (coarseProbs[c] > coarseProbs[bestCoarse])
            {
                bestCoarse = c;
            }
        }

        var coarseProbability = Math.Clamp(coarseProbs[bestCoarse], 0.0, 1.0);
        return (
            new FaceAgeReading(
                FaceAttributeLabels.CoarseAgeLabels[bestCoarse],
                (float)coarseProbability,
                (float)expectedAge,
                (float)standardDeviation,
                probs),
            coarseProbability);
    }

    /// <summary>Quantizes probabilities in <c>[0, 1]</c> to compact uint8 weights (<c>0..255</c>, rounded half to even).</summary>
    public static byte[] QuantizeAgeProbs(ReadOnlySpan<float> probabilities)
    {
        var quantized = new byte[probabilities.Length];
        for (var i = 0; i < probabilities.Length; i++)
        {
            var value = probabilities[i];
            var clamped = float.IsFinite(value) ? Math.Clamp(value, 0f, 1f) : 0f;
            quantized[i] = (byte)Math.Clamp((int)MathF.Round(clamped * 255f, MidpointRounding.ToEven), 0, 255);
        }

        return quantized;
    }

    /// <summary>Restores a normalized probability distribution summing to 1 from uint8 quantized weights.</summary>
    public static float[] DequantizeAgeProbs(ReadOnlySpan<byte> quantized)
    {
        var probs = new float[quantized.Length];
        if (quantized.Length == 0)
        {
            return probs;
        }

        var sum = 0;
        for (var i = 0; i < quantized.Length; i++)
        {
            sum += quantized[i];
        }

        if (sum == 0)
        {
            var uniform = 1f / quantized.Length;
            Array.Fill(probs, uniform);
            return probs;
        }

        var inv = 1.0 / sum;
        for (var i = 0; i < quantized.Length; i++)
        {
            probs[i] = (float)(quantized[i] * inv);
        }

        return probs;
    }

    /// <summary>
    /// The readings of each face, in order: one per attribute. The crops are embedded with <paramref name="priority"/>,
    /// so one reader serves the steps of several jobs, each in its job's order.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<FaceAttributeReading>> Read(FacePicture picture, IReadOnlyList<FaceBox> faces, ModelWorkPriority priority) =>
        ReadCore(picture, faces, priority, static (pic, face) => Crop(pic, face), Classify);

    /// <summary>
    /// The readings of each target face, in order, applying five-point landmark roll deskewing when valid landmarks
    /// are supplied on each target.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<FaceAttributeReading>> Read(FacePicture picture, IReadOnlyList<FaceAttributeTarget> faces, ModelWorkPriority priority) =>
        ReadCore(picture, faces, priority, static (pic, face) => Crop(pic, face), Classify);

    /// <summary>
    /// Reads each face and returns attribute readings, structured ordinal age reading, and the L2-normalized
    /// face-crop embedding from the same encoder pass with no extra image inference.
    /// </summary>
    public IReadOnlyList<FaceAttributesResult> ReadWithEmbeddings(FacePicture picture, IReadOnlyList<FaceBox> faces, ModelWorkPriority priority) =>
        ReadCore(picture, faces, priority, static (pic, face) => Crop(pic, face), ClassifyWithEmbedding);

    /// <summary>
    /// Reads each target face (deskewing roll when valid landmarks are supplied) and returns attribute readings,
    /// structured ordinal age reading, and the L2-normalized face-crop embedding from the same encoder pass.
    /// </summary>
    public IReadOnlyList<FaceAttributesResult> ReadWithEmbeddings(FacePicture picture, IReadOnlyList<FaceAttributeTarget> faces, ModelWorkPriority priority) =>
        ReadCore(picture, faces, priority, static (pic, face) => Crop(pic, face), ClassifyWithEmbedding);

    private IReadOnlyList<TResult> ReadCore<TFace, TResult>(
        FacePicture picture,
        IReadOnlyList<TFace> faces,
        ModelWorkPriority priority,
        Func<FacePicture, TFace, FacePicture> cropFace,
        Func<float[], TResult> scoreVector)
    {
        ArgumentNullException.ThrowIfNull(picture);
        ArgumentNullException.ThrowIfNull(faces);
        if (faces.Count == 0)
        {
            return Array.Empty<TResult>();
        }

        var crops = new List<FacePicture>(faces.Count);
        for (var i = 0; i < faces.Count; i++)
        {
            crops.Add(cropFace(picture, faces[i]));
        }

        var images = EmbedCrops(crops, priority);
        var results = new List<TResult>(images.Count);
        for (var i = 0; i < images.Count; i++)
        {
            results.Add(scoreVector(images[i]));
        }

        return results;
    }

    /// <summary>The readings of one image vector.</summary>
    public IReadOnlyList<FaceAttributeReading> Classify(float[] image)
    {
        var (readings, _) = ClassifyCore(image);
        return readings;
    }

    /// <summary>The structured ordinal age reading of one image vector.</summary>
    public FaceAgeReading ClassifyAge(float[] image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var (ageReading, _) = ScoreAgeVector(image);
        return ageReading;
    }

    /// <summary>
    /// Classifies one image vector and returns the attribute readings, structured ordinal age reading, and an
    /// L2-normalized copy of the face-crop embedding.
    /// </summary>
    public FaceAttributesResult ClassifyWithEmbedding(float[] image)
    {
        var (readings, ageReading) = ClassifyCore(image);
        return new FaceAttributesResult(readings, ageReading, NormalizeUnit(image));
    }

    private IReadOnlyList<float[]> EmbedCrops(IReadOnlyList<FacePicture> crops, ModelWorkPriority priority)
    {
        var images = encoder.EmbedImages(crops, priority);
        if (images.Count != crops.Count)
        {
            throw new InvalidOperationException($"The attribute encoder gave {images.Count} image vectors for {crops.Count} crops.");
        }

        return images;
    }

    private (IReadOnlyList<FaceAttributeReading> Readings, FaceAgeReading AgeReading) ClassifyCore(float[] image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var readings = new List<FaceAttributeReading>(labels.Count);
        FaceAgeReading? ageReading = null;
        Span<double> logitsBuffer = stackalloc double[MaxNonAgeGroupValues];
        Span<double> probsBuffer = stackalloc double[MaxNonAgeGroupValues];
        foreach (var (group, vectors) in labels)
        {
            if (group.Attribute == "age")
            {
                var (scored, coarseProbability) = ScoreAgeVector(image);
                ageReading = scored;
                readings.Add(new FaceAttributeReading(group.Attribute, scored.Age, coarseProbability, scored.AgeEst, scored.AgeSd, (float[])scored.AgeProbs.Clone()));
                continue;
            }

            var logits = vectors.Length <= logitsBuffer.Length ? logitsBuffer[..vectors.Length] : new double[vectors.Length];
            var probs = vectors.Length <= probsBuffer.Length ? probsBuffer[..vectors.Length] : new double[vectors.Length];
            for (var i = 0; i < vectors.Length; i++)
            {
                logits[i] = (double)encoder.LogitScale * TensorPrimitives.Dot(image, vectors[i]);
            }

            Softmax(logits, probs);
            var best = 0;
            for (var i = 1; i < probs.Length; i++)
            {
                if (probs[i] > probs[best])
                {
                    best = i;
                }
            }

            readings.Add(new FaceAttributeReading(group.Attribute, group.Values[best].Value, probs[best]));
        }

        return (readings, ageReading!);
    }

    private (FaceAgeReading Reading, double CoarseProbability) ScoreAgeVector(float[] image)
    {
        Span<double> logits = stackalloc double[ageBandVectors.Length];
        for (var i = 0; i < ageBandVectors.Length; i++)
        {
            logits[i] = (double)encoder.LogitScale * TensorPrimitives.Dot(image, ageBandVectors[i]);
        }

        return ScoreAgeLogitsCore(logits, AgeSoftmaxTemperature);
    }

    private static void Softmax(ReadOnlySpan<double> scaledLogits, Span<double> destination)
    {
        var count = scaledLogits.Length;
        if (count == 0)
        {
            return;
        }

        destination.Clear();
        var positiveInfinities = 0;
        var max = double.NegativeInfinity;
        for (var i = 0; i < count; i++)
        {
            var value = scaledLogits[i];
            if (double.IsPositiveInfinity(value))
            {
                positiveInfinities++;
            }
            else if (double.IsFinite(value) && value > max)
            {
                max = value;
            }
        }

        if (positiveInfinities > 0)
        {
            var share = 1.0 / positiveInfinities;
            for (var i = 0; i < count; i++)
            {
                destination[i] = double.IsPositiveInfinity(scaledLogits[i]) ? share : 0.0;
            }

            return;
        }

        if (!double.IsFinite(max))
        {
            destination.Fill(1.0 / count);
            return;
        }

        var sum = 0.0;
        for (var i = 0; i < count; i++)
        {
            var value = scaledLogits[i];
            if (double.IsFinite(value))
            {
                var exp = Math.Exp(value - max);
                destination[i] = exp;
                sum += exp;
            }
        }

        if (!(sum > 0.0) || !double.IsFinite(sum))
        {
            destination.Fill(1.0 / count);
            return;
        }

        for (var i = 0; i < count; i++)
        {
            destination[i] /= sum;
        }
    }

    private static float[] NormalizeUnit(float[] vector)
    {
        var result = new float[vector.Length];
        if (vector.Length == 0)
        {
            return result;
        }

        var sumSquares = 0.0;
        var allFinite = true;
        for (var i = 0; i < vector.Length; i++)
        {
            var value = vector[i];
            if (float.IsFinite(value))
            {
                sumSquares += (double)value * value;
            }
            else
            {
                allFinite = false;
            }
        }

        var norm = Math.Sqrt(sumSquares);
        if (!(norm > 0.0) || !double.IsFinite(norm))
        {
            return result;
        }

        if (allFinite && Math.Abs(norm - 1.0) <= 1e-6)
        {
            Array.Copy(vector, result, vector.Length);
            return result;
        }

        var invNorm = 1.0 / norm;
        for (var i = 0; i < vector.Length; i++)
        {
            var value = vector[i];
            result[i] = float.IsFinite(value) ? (float)(value * invNorm) : 0f;
        }

        return result;
    }

    private static float[] MeanDirection(IReadOnlyList<float[]> vectors)
    {
        if (vectors.Count == 0 || vectors[0] is null || vectors[0].Length == 0)
        {
            throw new InvalidOperationException("The attribute encoder gave no text vectors.");
        }

        var mean = new float[vectors[0].Length];
        foreach (var vector in vectors)
        {
            if (vector is null || vector.Length != mean.Length)
            {
                throw new InvalidOperationException("The attribute encoder gave text vectors of inconsistent length.");
            }

            TensorPrimitives.Add(mean, vector, mean);
        }

        var norm = TensorPrimitives.Norm(mean);
        if (!(norm > 0f) || !float.IsFinite(norm))
        {
            throw new InvalidOperationException("The attribute encoder gave a degenerate text vector mean.");
        }

        TensorPrimitives.Divide(mean, norm, mean);
        return mean;
    }

    private static int[] BuildBandCoarseIndices()
    {
        var coarse = FaceAttributeLabels.CoarseAgeLabels;
        var indices = new int[FaceAttributeLabels.AgeBands.Count];
        for (var i = 0; i < FaceAttributeLabels.AgeBands.Count; i++)
        {
            var label = FaceAttributeLabels.AgeBands[i].CoarseLabel;
            var index = -1;
            for (var c = 0; c < coarse.Count; c++)
            {
                if (string.Equals(coarse[c], label, StringComparison.Ordinal))
                {
                    index = c;
                    break;
                }
            }

            if (index < 0)
            {
                throw new InvalidOperationException($"Unknown coarse age label '{label}' on age band '{FaceAttributeLabels.AgeBands[i].Value}'.");
            }

            indices[i] = index;
        }

        return indices;
    }
}
