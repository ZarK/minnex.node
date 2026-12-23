using System.Security.Cryptography;
using Minnex.Node.Runtime;
using static Minnex.Node.Runtime.Tests.ModelTestSupport;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// The face code without models: the detector's tiles, decoding and merging, alignment, sharpness and yaw against
/// OpenCV's own results, stored embeddings, the quality of a face, the crops of the attributes and the expressions, the
/// attribute reading over zero-shot prompts, and the stored expression readings. The picture stages that use them stay
/// in Minnex Photos.
/// </summary>
public sealed class FaceTests
{
    [Fact]
    public void TilesCoverThePictureAtStepsOf480()
    {
        Require(FaceDetector.TileStarts(1024).SequenceEqual(new[] { 0, 384 }), "A 1024 px side needs tiles at 0 and 384.");
        Require(FaceDetector.TileStarts(768).SequenceEqual(new[] { 0, 128 }), "A 768 px side needs tiles at 0 and 128.");
        Require(FaceDetector.TileStarts(640).SequenceEqual(new[] { 0 }), "A 640 px side is one tile.");
        Require(FaceDetector.TileStarts(250).SequenceEqual(new[] { 0 }), "A side under 640 px is one padded tile.");
        Require(FaceDetector.TileStarts(1600).SequenceEqual(new[] { 0, 480, 960 }), "Steps of 480 end with a tile flush with the far edge.");
        Require(FaceDetector.TileStarts(1500).SequenceEqual(new[] { 0, 480, 860 }), "The last tile is flush with the far edge.");
    }

    [Fact]
    public void DecodesTheAnchorGridOfOneStride()
    {
        const int stride = 32;
        const int columns = FaceDetector.TileSize / stride;
        var cells = columns * columns;
        var cls = new float[cells];
        var obj = new float[cells];
        var bbox = new float[cells * 4];
        var kps = new float[cells * 10];
        var index = (3 * columns) + 5;
        cls[index] = 0.81f;
        obj[index] = 1f;
        bbox[(index * 4) + 0] = 0.25f;
        bbox[(index * 4) + 1] = 0.5f;
        bbox[(index * 4) + 2] = MathF.Log(2f);
        bbox[(index * 4) + 3] = MathF.Log(3f);
        for (var k = 0; k < 10; k++)
        {
            kps[(index * 10) + k] = k * 0.1f;
        }

        // A cell under the threshold (sqrt(0.5 * 0.5) = 0.5) is not decoded.
        cls[index + 1] = 0.5f;
        obj[index + 1] = 0.5f;
        var candidates = new List<FaceDetection>();
        FaceDetector.Decode(stride, cls, obj, bbox, kps, 0.75f, candidates);
        Require(candidates.Count == 1, "Only the cell at or over the score threshold is a candidate.");
        var face = candidates[0];
        Require(Math.Abs(face.Score - 0.9f) < 1e-6, "The score is the geometric mean of class and objectness.");
        Require(Close(face.Width, 64) && Close(face.Height, 96), "The size is exponential in grid cells.");
        Require(Close(face.X, ((5 + 0.25f) * 32) - 32) && Close(face.Y, ((3 + 0.5f) * 32) - 48), "The box centre is the cell plus its offset, in cells.");
        Require(Close(face.Landmarks[0], 5 * 32) && Close(face.Landmarks[1], (3 + 0.1f) * 32) && Close(face.Landmarks[8], (5 + 0.8f) * 32), "Landmarks are offsets from the cell corner, in cells.");
        RequireThrows<FaceModelException>(() => FaceDetector.Decode(stride, cls.AsSpan(1), obj, bbox, kps, 0.75f, new List<FaceDetection>()), "Outputs that do not cover the tile are rejected.");
    }

    [Fact]
    public void SuppressionKeepsTheStrongestOfOverlappingCandidates()
    {
        var strong = Detection(100, 100, 50, 50, 0.9f);
        var overlapping = Detection(110, 100, 50, 50, 0.8f);
        var touching = Detection(135, 100, 50, 50, 0.85f);
        var weak = Detection(300, 300, 50, 50, 0.75f);
        var kept = FaceDetector.SuppressNonMaxima(new[] { overlapping, strong, touching, weak }, 0.75f, 0.3f);
        Require(kept.Count == 2 && kept[0] == strong && kept[1] == touching, "Suppression keeps the strongest box and boxes overlapping it by at most 0.3 union, and drops scores not above the threshold.");
    }

    [Fact]
    public void MergeDropsFacesOverlappingAStrongerOneByMoreThan40PercentOfTheSmaller()
    {
        var group = Detection(100, 100, 100, 100, 0.95f);
        var inside = Detection(110, 110, 30, 30, 0.9f);
        var half = Detection(180, 100, 40, 40, 0.92f);
        var clear = Detection(300, 100, 40, 40, 0.8f);
        var small = Detection(400, 400, 20, 30, 0.99f);
        var kept = FaceDetector.Merge(new[] { inside, clear, group, half, small }, new FaceDetectionOptions(), 24);
        Require(kept.Count == 2 && kept[0] == group && kept[1] == clear, "A face inside a stronger one and a face half inside it are dropped, a face under 24 px is dropped, and the rest come strongest first.");
        Require(FaceDetector.Merge(new[] { half with { Score = 0.99f }, group }, new FaceDetectionOptions(), 24).Single().Score == 0.99f, "The stronger face wins an overlap whatever the order.");
        Require(FaceDetector.Merge(new[] { group, Detection(184, 100, 40, 40, 0.6f) }, new FaceDetectionOptions(), 24).Count == 2, "Overlapping 40% of the smaller box keeps both faces.");
        Require(FaceDetector.Merge(new[] { group, Detection(183, 100, 40, 40, 0.6f) }, new FaceDetectionOptions(), 24).Count == 1, "Overlapping more than 40% of the smaller box drops the weaker face.");
        Require(FaceDetector.Merge(new[] { small }, new FaceDetectionOptions(), 19.2).Count == 1, "A 20 px face stays at the scaled threshold of 19.2 px.");
    }

    [Fact]
    public void PixelThresholdsScaleOnlyForShrunkPictures()
    {
        Require(Close(FacePixelScale.For(1024, 4032, 1024), 0.8), "A picture shrunk to the 1024 px tier from a large original scales thresholds by 0.8.");
        Require(Close(FacePixelScale.For(1024, 1100, 1024), 1024 / 1100.0), "An original between the tier and 1280 px scales by the tier over the original.");
        Require(Close(FacePixelScale.For(800, 800, 1024), 1), "A picture that was not shrunk keeps the measured thresholds.");
        Require(Close(FacePixelScale.For(640, null, 1024), 1), "Without the original's size, a picture under the tier size was not shrunk.");
        Require(Close(FacePixelScale.For(1024, null, 1024), 0.8), "Without the original's size, a picture at the tier size is taken as shrunk from a large original.");
    }

    [Fact]
    public void HalfSizePassMatchesOpenCvLinearResizeToTheByte()
    {
        // Expected bytes from OpenCV 4.13 cv2.resize(INTER_LINEAR) of the same pattern.
        Require(Pattern(7, 5).Resize(3, 2).Rgb.SequenceEqual(new byte[] { 93, 146, 199, 179, 232, 93, 74, 105, 116, 64, 117, 170, 151, 140, 193, 173, 162, 87 }), "A 7x5 to 3x2 resize must equal OpenCV's.");
        Require(Pattern(6, 4).Resize(3, 2).Rgb.SequenceEqual(new byte[] { 64, 117, 170, 138, 191, 116, 148, 137, 126, 118, 107, 96, 64, 117, 170, 138, 191, 116 }), "An exact half must equal OpenCV's.");
        Require(Pattern(11, 9).Resize(5, 4).Rgb.SequenceEqual(new byte[]
        {
            79, 132, 185, 160, 213, 106, 82, 135, 92, 67, 120, 173, 148, 138, 94, 60, 93, 134, 109, 162, 215, 191, 244, 73, 48, 95, 122, 97, 150, 203,
            201, 119, 83, 58, 111, 164, 139, 160, 213, 189, 197, 71, 46, 99, 152, 181, 138, 95, 167, 92, 113, 88, 141, 194, 150, 127, 147, 155, 144, 101,
        }), "An 11x9 to 5x4 resize must equal OpenCV's.");
    }

    [Fact]
    public void AlignmentRecoversAKnownSimilarity()
    {
        // Landmarks are the template under the inverse of a known similarity: estimation must give it back.
        const double scale = 0.4;
        var angle = 0.3;
        var a = scale * Math.Cos(angle);
        var b = scale * Math.Sin(angle);
        var landmarks = new float[10];
        for (var k = 0; k < 10; k += 2)
        {
            var u = FaceAlignment.Template[k] - 20.0;
            var v = FaceAlignment.Template[k + 1] - 30.0;
            var det = (a * a) + (b * b);
            landmarks[k] = (float)(((a * u) + (b * v)) / det);
            landmarks[k + 1] = (float)(((-b * u) + (a * v)) / det);
        }

        var transform = FaceAlignment.EstimateSimilarity(landmarks);
        Require(Close(transform[0], a, 1e-4) && Close(transform[1], -b, 1e-4) && Close(transform[3], b, 1e-4) && Close(transform[4], a, 1e-4), "The rotation and scale must be recovered.");
        Require(Close(transform[2], 20, 1e-3) && Close(transform[5], 30, 1e-3), "The translation must be recovered.");
    }

    [Fact]
    public void AlignmentIgnoresALandmarkFarOffTheTemplate()
    {
        // A frontal face 2.5 times the template size with the left mouth corner far off: the least
        // median of squares leaves that landmark out, so the other four land on the template.
        var landmarks = new float[10];
        for (var k = 0; k < 10; k += 2)
        {
            landmarks[k] = (FaceAlignment.Template[k] * 2.5f) + 300;
            landmarks[k + 1] = (FaceAlignment.Template[k + 1] * 2.5f) + 200;
        }

        landmarks[6] += 60;
        landmarks[7] -= 40;
        var transform = FaceAlignment.EstimateSimilarity(landmarks);
        for (var k = 0; k < 10; k += 2)
        {
            if (k == 6)
            {
                continue;
            }

            var x = (transform[0] * landmarks[k]) + (transform[1] * landmarks[k + 1]) + transform[2];
            var y = (transform[3] * landmarks[k]) + (transform[4] * landmarks[k + 1]) + transform[5];
            Require(Close(x, FaceAlignment.Template[k], 1e-3) && Close(y, FaceAlignment.Template[k + 1], 1e-3), "The four landmarks on the template must map onto it exactly.");
        }
    }

    [Fact]
    public void WarpMatchesOpenCvAffineWarpToTheByte()
    {
        // Expected crop from OpenCV 4.13 cv2.warpAffine(INTER_LINEAR, black border) of the same pattern.
        var transform = new[] { 1.5969336118405442, -0.5829262726742672, 5.25, 0.5829262726742672, 1.5969336118405442, -8.5 };
        var crop = FaceAlignment.Warp(Pattern(40, 30), transform);
        Require(Convert.ToHexStringLower(MD5.HashData(crop)) == "f05bc06850499d166983d6e1060c3b4e", "The crop must equal OpenCV's affine warp.");
        Require(crop[0] == 0 && crop[1] == 0 && crop[2] == 0, "Outside the picture is black.");
    }

    [Fact]
    public void SharpnessMatchesOpenCvLaplacianVariance()
    {
        var crop = new byte[FaceAlignment.CropSize * FaceAlignment.CropSize * 3];
        for (var y = 0; y < FaceAlignment.CropSize; y++)
        {
            for (var x = 0; x < FaceAlignment.CropSize; x++)
            {
                var pixel = ((y * FaceAlignment.CropSize) + x) * 3;
                crop[pixel] = (byte)(((x * x) + (3 * y)) % 256);
                crop[pixel + 1] = (byte)(((x * 7) + (y * y)) % 256);
                crop[pixel + 2] = (byte)((x * y) % 256);
            }
        }

        // cv2.Laplacian(cv2.cvtColor(crop, COLOR_BGR2GRAY), CV_64F).var() of the same crop.
        var sharpness = FaceAlignment.Sharpness(crop);
        Require(Close(sharpness, 20863.475625028215, 1e-6), $"Sharpness {sharpness:R} must equal OpenCV's Laplacian variance.");
        Require(FaceAlignment.Sharpness(new byte[FaceAlignment.CropSize * FaceAlignment.CropSize * 3]) == 0, "A flat crop has no sharpness.");
    }

    [Fact]
    public void YawIsTheNoseOffsetOverTheEyeDistance()
    {
        Require(FaceAlignment.Yaw(new float[] { 10, 10, 30, 10, 20, 20, 12, 30, 28, 30 }) == 0, "A nose between the eyes is frontal.");
        Require(Close(FaceAlignment.Yaw(new float[] { 10, 10, 30, 10, 25, 20, 12, 30, 28, 30 }), 0.25), "A nose a quarter of the eye distance aside has yaw 0.25.");
        Require(Close(FaceAlignment.Yaw(new float[] { 10, 10, 10.5f, 10, 12, 20, 12, 30, 28, 30 }), 1.75), "The eye distance counts as at least one pixel.");
    }

    [Fact]
    public void StoredEmbeddingsKeepTheirCosine()
    {
        var random = new Random(3);
        var a = FaceEmbedder.Normalize(Enumerable.Range(0, FaceEmbedder.Dimensions).Select(_ => (float)(random.NextDouble() - 0.5)).ToArray());
        var b = FaceEmbedder.Normalize(a.Select(value => value + (float)((random.NextDouble() - 0.5) * 0.05)).ToArray());
        var exact = System.Numerics.Tensors.TensorPrimitives.CosineSimilarity(a, b);
        var stored = FaceEmbedder.Cosine(FaceEmbedder.Quantize(a), FaceEmbedder.Quantize(b));
        Require(Math.Abs(exact - stored) < 0.01, "Stored int8 embeddings must keep the cosine of the float embeddings.");
        Require(FaceEmbedder.Quantize(new[] { 1f, -1f, 0.5f / 127, 1.5f / 127, 2.5f / 127 }).SequenceEqual(new sbyte[] { 127, -127, 0, 2, 2 }), "Quantization is value times 127, rounded half to even, within -127..127.");
    }

    [Fact]
    public void GoodFacesNeedSizeScoreFrontalityAndSharpness()
    {
        var face = new DetectedFace(new FaceBox(0.5, 0.5, 0.1, 0.1), new float[10], 48, 0.85, 100, 0.35, new float[FaceEmbedder.Dimensions]);
        Require(FaceQuality.IsGood(face, 1, 100), "A face at every threshold is good.");
        Require(!FaceQuality.IsGood(face with { Px = 47 }, 1, 100), "A face under 48 px at 1280 px is not good.");
        Require(FaceQuality.IsGood(face with { Px = 39 }, 0.8, 100), "At a pixel scale of 0.8, 38.4 px is enough.");
        Require(!FaceQuality.IsGood(face with { Px = 38 }, 0.8, 100), "At a pixel scale of 0.8, 38 px is not enough.");
        Require(!FaceQuality.IsGood(face with { Score = 0.84 }, 1, 100), "A detector score under 0.85 is not good.");
        Require(!FaceQuality.IsGood(face with { Yaw = 0.36 }, 1, 100), "A turned face is not good.");
        Require(!FaceQuality.IsGood(face, 1, 101), "A face under the library's sharpness floor is not good.");
    }

    [Fact]
    public void SharpnessFloorIsTheInterpolated25thPercentile()
    {
        // numpy.percentile(values, 25) of the same values.
        Require(FaceQuality.SharpnessFloor(new[] { 5, 1, 9, 3, 7, 2, 8 }) == 2.5, "Seven values interpolate between the second and third.");
        Require(FaceQuality.SharpnessFloor(new[] { 10, 20 }) == 12.5, "Two values interpolate a quarter of the way.");
        Require(FaceQuality.SharpnessFloor(new[] { 4 }) == 4, "One value is its own floor.");
        Require(FaceQuality.SharpnessFloor(Array.Empty<int>()) is null, "Without faces there is no floor.");
    }

    [Fact]
    public void BoxesTurnWithThePicture()
    {
        var box = new FaceBox(0.2, 0.3, 0.1, 0.2);
        var turned = box.TurnClockwise(1);
        Require(Close(turned.CenterX, 0.7) && Close(turned.CenterY, 0.2) && Close(turned.Width, 0.2) && Close(turned.Height, 0.1), "A clockwise quarter turn moves the box from the left edge to the top edge.");
        Require(box.TurnClockwise(4) == box && box.TurnClockwise(-1) == box.TurnClockwise(3), "Four quarter turns are none; a counter-clockwise turn is three clockwise.");
        Require(Close(box.TurnClockwise(1).TurnClockwise(3).IntersectionOverUnion(box), 1, 1e-6), "Turning back gives the same box.");
    }

    [Fact]
    public void AttributeCropPadsAllFourEdgesAndCornersWithoutAspectSquashing()
    {
        var inside = FaceAttributeReader.CropOf(new FaceBox(0.5, 0.5, 0.1, 0.2), 1000, 500);
        Require(inside == new PixelRectangle(425, 175, 575, 325), "The crop is a square 1.5 times the larger side, around the centre.");
        var edge = FaceAttributeReader.CropOf(new FaceBox(0.02, 0.95, 0.1, 0.1), 1000, 500);
        Require(edge == new PixelRectangle(-55, 400, 95, 550) && edge.Width == 150 && edge.Height == 150, "Border crops stay square rather than clipping into a squashed rectangle.");

        var picture = Pattern(40, 30);
        var interiorCrop = FaceAttributeReader.Crop(picture, new PixelRectangle(5, 3, 9, 6));
        Require(interiorCrop.Width == 4 && interiorCrop.Height == 3 && interiorCrop.Rgb[0] == picture.Rgb[((3 * 40) + 5) * 3] && interiorCrop.Rgb[^1] == picture.Rgb[(((5 * 40) + 8) * 3) + 2], "An interior crop copies the rectangle's pixels.");

        // Check all four edges and all four corners: every crop is square and edge-clamped without aspect distortion.
        var borderBoxes = new[]
        {
            new FaceBox(0.02, 0.5, 0.2, 0.2),  // left edge
            new FaceBox(0.98, 0.5, 0.2, 0.2),  // right edge
            new FaceBox(0.5, 0.02, 0.2, 0.2),  // top edge
            new FaceBox(0.5, 0.98, 0.2, 0.2),  // bottom edge
            new FaceBox(0.0, 0.0, 0.2, 0.2),   // top-left corner
            new FaceBox(1.0, 0.0, 0.2, 0.2),   // top-right corner
            new FaceBox(0.0, 1.0, 0.2, 0.2),   // bottom-left corner
            new FaceBox(1.0, 1.0, 0.2, 0.2),   // bottom-right corner
        };
        foreach (var box in borderBoxes)
        {
            var rect = FaceAttributeReader.CropOf(box, picture.Width, picture.Height);
            Require(rect.Width == rect.Height && rect.Width == 12, $"Crop rectangle must be 12x12 square; got {rect.Width}x{rect.Height}.");
            var padded = FaceAttributeReader.Crop(picture, rect);
            Require(padded.Width == rect.Width && padded.Height == rect.Height, "Padded crop must match the square rectangle.");
            for (var y = 0; y < padded.Height; y++)
            {
                var sy = Math.Clamp(rect.Top + y, 0, picture.Height - 1);
                for (var x = 0; x < padded.Width; x++)
                {
                    var sx = Math.Clamp(rect.Left + x, 0, picture.Width - 1);
                    var dst = ((y * padded.Width) + x) * 3;
                    var src = ((sy * picture.Width) + sx) * 3;
                    Require(padded.Rgb[dst] == picture.Rgb[src] && padded.Rgb[dst + 1] == picture.Rgb[src + 1] && padded.Rgb[dst + 2] == picture.Rgb[src + 2], "Out-of-bounds pixels clamp to the nearest picture border pixel.");
                }
            }
        }

        // Completely out-of-bounds rectangles clamp cleanly without throwing.
        var farLeft = FaceAttributeReader.Crop(picture, new PixelRectangle(-20, -10, -16, -6));
        Require(farLeft.Width == 4 && farLeft.Height == 4 && farLeft.Rgb[0] == picture.Rgb[0] && farLeft.Rgb[1] == picture.Rgb[1] && farLeft.Rgb[2] == picture.Rgb[2], "A rectangle completely past the top-left corner clamps to pixel (0, 0).");
        var farRight = FaceAttributeReader.Crop(picture, new PixelRectangle(50, 40, 54, 44));
        var lastPixel = (((picture.Height - 1) * picture.Width) + (picture.Width - 1)) * 3;
        Require(farRight.Width == 4 && farRight.Height == 4 && farRight.Rgb[^3] == picture.Rgb[lastPixel] && farRight.Rgb[^2] == picture.Rgb[lastPixel + 1] && farRight.Rgb[^1] == picture.Rgb[lastPixel + 2], "A rectangle completely past the bottom-right corner clamps to the far corner pixel.");

        // Oversized boxes clamp width/height fractions to [0, 1] so malformed boxes cannot exhaust memory,
        // while legitimate large faces keep their exact 1.5x square geometry up to MaxCropSidePixels.
        var huge = FaceAttributeReader.CropOf(new FaceBox(0.5, 0.5, 14, 14), 1280, 1280);
        Require(huge.Width == 1920 && huge.Height == 1920, $"An oversized face box must clamp to 1.5x the picture's long edge (1920 px); got {huge.Width}x{huge.Height}.");
        var largeFace = FaceAttributeReader.CropOf(new FaceBox(0.5, 0.5, 0.8, 0.8), 4000, 4000);
        Require(largeFace.Width == 4800 && largeFace.Height == 4800, $"A 0.8 face on a 4000x4000 picture must keep its exact 4800x4800 crop; got {largeFace.Width}x{largeFace.Height}.");
        var fullFrame6k = FaceAttributeReader.CropOf(new FaceBox(0.5, 0.5, 1.0, 1.0), 6000, 6000);
        Require(fullFrame6k.Width == 9000 && fullFrame6k.Height == 9000, $"A full-frame face on a 6000x6000 picture must keep its 9000x9000 crop; got {fullFrame6k.Width}x{fullFrame6k.Height}.");
        var hugeLargePic = FaceAttributeReader.CropOf(new FaceBox(0.5, 0.5, 1.0, 1.0), 20000, 20000);
        Require(hugeLargePic.Width == FaceAttributeReader.MaxCropSidePixels && hugeLargePic.Height == FaceAttributeReader.MaxCropSidePixels, "CropOf must enforce MaxCropSidePixels on ultra-large pictures.");

        // Parameterized crop scales: 1.25x (tight), 1.5x (default), 1.8x (vision), and 2.20x (context), including close-up faces filling 100% of the frame.
        var closeupBox = new FaceBox(0.5, 0.5, 1.0, 1.0);
        var tightRect = FaceAttributeReader.CropOf(closeupBox, 40, 30, 1.25);
        var visionRect = FaceAttributeReader.CropOf(closeupBox, 40, 30, 1.8);
        var contextRect = FaceAttributeReader.CropOf(closeupBox, 40, 30, 2.20);
        Require(tightRect.Width == 50 && tightRect.Height == 50, $"A 1.25x full-frame crop on 40x30 must be 50x50; got {tightRect.Width}x{tightRect.Height}.");
        Require(visionRect.Width == 72 && visionRect.Height == 72, $"A 1.8x full-frame crop on 40x30 must be 72x72; got {visionRect.Width}x{visionRect.Height}.");
        Require(contextRect.Width == 88 && contextRect.Height == 88, $"A 2.20x full-frame crop on 40x30 must be 88x88; got {contextRect.Width}x{contextRect.Height}.");
        var contextCrop = FaceAttributeReader.Crop(picture, closeupBox, landmarks: null, cropScale: 2.20);
        Require(contextCrop.Width == 88 && contextCrop.Height == 88, "A 2.20x close-up face crop must succeed without throwing under the 2.5x side guard.");

        var maxAllowed = (int)Math.Ceiling(picture.LongEdge * FaceAttributeReader.MaxCropSideOverLongEdge);
        RequireThrows<ArgumentOutOfRangeException>(() => FaceAttributeReader.Crop(picture, new PixelRectangle(0, 0, maxAllowed + 1, 10)), "Direct Crop must reject rectangles exceeding 2.5x the picture long edge.");
        RequireThrows<ArgumentOutOfRangeException>(() => FaceAttributeReader.CropOf(closeupBox, 100, 100, 0.0), "CropOf must reject zero crop scale.");
        RequireThrows<ArgumentOutOfRangeException>(() => FaceAttributeReader.CropOf(closeupBox, 100, 100, -1.5), "CropOf must reject negative crop scale.");
        RequireThrows<ArgumentOutOfRangeException>(() => FaceAttributeReader.CropOf(closeupBox, 100, 100, double.NaN), "CropOf must reject NaN crop scale.");
        RequireThrows<ArgumentOutOfRangeException>(() => FaceAttributeReader.CropOf(closeupBox, 100, 100, double.PositiveInfinity), "CropOf must reject infinite crop scale.");

        // Throw contracts: CropOf rejects non-positive picture dimensions, non-finite box fields, and extreme centres.
        RequireThrows<ArgumentOutOfRangeException>(() => FaceAttributeReader.CropOf(new FaceBox(0.5, 0.5, 0.1, 0.1), 0, 100), "CropOf must reject non-positive picture width.");
        RequireThrows<ArgumentOutOfRangeException>(() => FaceAttributeReader.CropOf(new FaceBox(0.5, 0.5, 0.1, 0.1), 100, -1), "CropOf must reject non-positive picture height.");
        RequireThrows<ArgumentException>(() => FaceAttributeReader.CropOf(new FaceBox(double.NaN, 0.5, 0.1, 0.1), 100, 100), "CropOf must reject NaN centre.");
        RequireThrows<ArgumentException>(() => FaceAttributeReader.CropOf(new FaceBox(0.5, 0.5, double.PositiveInfinity, 0.1), 100, 100), "CropOf must reject infinite dimensions.");
        RequireThrows<ArgumentOutOfRangeException>(() => FaceAttributeReader.CropOf(new FaceBox(1e6, 0.5, 0.1, 0.1), 100, 100), "CropOf must reject out-of-range crop centres.");
        RequireThrows<ArgumentOutOfRangeException>(() => FaceAttributeReader.Crop(picture, new PixelRectangle(0, 0, 0, 10)), "Crop must reject non-positive rectangle width.");

        var face = new DetectedFace(new FaceBox(0.5, 0.5, 0.1, 0.1), new float[10], 32, 0.9, 100, 0.1, new float[FaceEmbedder.Dimensions]);
        Require(FaceAttributeReader.IsReadable(face, 0.8) && !FaceAttributeReader.IsReadable(face with { Px = 31 }, 0.8), "Faces of 40 px at 1280 px, 32 px at 0.8, are read.");
    }

    [Fact]
    public void AttributeCropDeskewsHeadRollAndFallsBackWhenLandmarksAreMissingOrDegenerate()
    {
        // Build a 120x120 synthetic picture for head roll angles within [-45, +45] degrees: red marker at left eye,
        // green marker at right eye, blue marker at chin; deskewing must place red on left, green on right, blue below.
        const int size = 120;
        var box = new FaceBox(0.5, 0.5, 40.0 / size, 40.0 / size); // 60x60 square crop
        foreach (var degrees in new[] { 30.0, -45.0, 45.0, -20.0 })
        {
            var rad = degrees * Math.PI / 180.0;
            var (c, s) = (Math.Cos(rad), Math.Sin(rad));
            var rgb = new byte[size * size * 3];
            var cx = (size / 2.0) - 0.5;
            var cy = (size / 2.0) - 0.5;

            (double X, double Y) Place(double u, double v) => (cx + (c * u) - (s * v), cy + (s * u) + (c * v));
            void PaintDisc((double X, double Y) pt, byte r, byte g, byte b)
            {
                for (var y = 0; y < size; y++)
                {
                    for (var x = 0; x < size; x++)
                    {
                        if (double.Hypot(x - pt.X, y - pt.Y) <= 4.0)
                        {
                            var idx = ((y * size) + x) * 3;
                            rgb[idx] = r;
                            rgb[idx + 1] = g;
                            rgb[idx + 2] = b;
                        }
                    }
                }
            }

            var leftEye = Place(-12, -4);
            var rightEye = Place(12, -4);
            var nose = Place(0, 4);
            var leftMouth = Place(-8, 14);
            var rightMouth = Place(8, 14);
            var chin = Place(0, 14);
            PaintDisc(leftEye, 240, 20, 20);
            PaintDisc(rightEye, 20, 240, 20);
            PaintDisc(chin, 20, 20, 240);

            var landmarks = new[]
            {
                (float)((leftEye.X + 0.5) / size), (float)((leftEye.Y + 0.5) / size),
                (float)((rightEye.X + 0.5) / size), (float)((rightEye.Y + 0.5) / size),
                (float)((nose.X + 0.5) / size), (float)((nose.Y + 0.5) / size),
                (float)((leftMouth.X + 0.5) / size), (float)((leftMouth.Y + 0.5) / size),
                (float)((rightMouth.X + 0.5) / size), (float)((rightMouth.Y + 0.5) / size),
            };

            var computedRoll = FaceAttributeReader.RollRadians(box, landmarks, size, size);
            var expectedRoll = Math.Atan2(Math.Sin(rad), Math.Cos(rad));
            var angularError = Math.Abs(computedRoll - expectedRoll);
            Require(angularError < 1e-4, $"Roll angle for {degrees} degrees must match within 1e-4 rad; error was {angularError}.");

            var crop = FaceAttributeReader.Crop(new FacePicture(size, size, rgb), box, landmarks);
            Require(crop.Width == 60 && crop.Height == 60, "Deskewed crop must remain square.");

            // Check the expected upright positions in the 60x60 crop (centre at 29.5, 29.5):
            // left eye -> (17.5, 25.5), right eye -> (41.5, 25.5), chin -> (29.5, 43.5).
            var leIdx = ((25 * crop.Width) + 17) * 3;
            var reIdx = ((25 * crop.Width) + 41) * 3;
            var chIdx = ((43 * crop.Width) + 29) * 3;
            Require(crop.Rgb[leIdx] > 200 && crop.Rgb[leIdx + 1] < 60, $"Deskewing {degrees} deg must place the left-eye marker on the left.");
            Require(crop.Rgb[reIdx + 1] > 200 && crop.Rgb[reIdx] < 60, $"Deskewing {degrees} deg must place the right-eye marker on the right.");
            Require(crop.Rgb[chIdx + 2] > 200 && crop.Rgb[chIdx] < 60, $"Deskewing {degrees} deg must place the chin marker below the eyes.");
        }

        // Extreme roll angles beyond +/-45 degrees clamp cleanly to +/-MaxDeskewAngleRadians (+/-pi/4).
        foreach (var (degrees, expectedSign) in new[] { (60.0, 1.0), (90.0, 1.0), (-90.0, -1.0), (180.0, 1.0) })
        {
            var rad = degrees * Math.PI / 180.0;
            var (c, s) = (Math.Cos(rad), Math.Sin(rad));
            var cx = (size / 2.0) - 0.5;
            var cy = (size / 2.0) - 0.5;
            (double X, double Y) Place(double u, double v) => (cx + (c * u) - (s * v), cy + (s * u) + (c * v));
            var leftEye = Place(-12, -4);
            var rightEye = Place(12, -4);
            var nose = Place(0, 4);
            var leftMouth = Place(-8, 14);
            var rightMouth = Place(8, 14);
            var landmarks = new[]
            {
                (float)((leftEye.X + 0.5) / size), (float)((leftEye.Y + 0.5) / size),
                (float)((rightEye.X + 0.5) / size), (float)((rightEye.Y + 0.5) / size),
                (float)((nose.X + 0.5) / size), (float)((nose.Y + 0.5) / size),
                (float)((leftMouth.X + 0.5) / size), (float)((leftMouth.Y + 0.5) / size),
                (float)((rightMouth.X + 0.5) / size), (float)((rightMouth.Y + 0.5) / size),
            };
            var clamped = FaceAttributeReader.RollRadians(box, landmarks, size, size);
            Require(Close(clamped, expectedSign * FaceAttributeReader.MaxDeskewAngleRadians, 1e-6), $"Roll angle for {degrees} deg must clamp to {expectedSign * FaceAttributeReader.MaxDeskewAngleRadians:F4}; got {clamped:F4}.");
        }

        // Non-square picture (160x80): normalized landmarks must convert to picture pixels for both roll and warp.
        const int wideW = 160;
        const int wideH = 80;
        var wideBox = new FaceBox(0.5, 0.5, 40.0 / wideW, 40.0 / wideH);
        var wideRad = Math.PI / 4.0;
        var (wc, ws) = (Math.Cos(wideRad), Math.Sin(wideRad));
        var wideCx = (wideW / 2.0) - 0.5;
        var wideCy = (wideH / 2.0) - 0.5;
        (double X, double Y) WidePlace(double u, double v) => (wideCx + (wc * u) - (ws * v), wideCy + (ws * u) + (wc * v));
        var wideLeftEye = WidePlace(-12, -4);
        var wideRightEye = WidePlace(12, -4);
        var wideNose = WidePlace(0, 2);
        var wideLeftMouth = WidePlace(-7, 10);
        var wideRightMouth = WidePlace(7, 10);
        var wideChin = WidePlace(0, 14);
        var wideRgb = new byte[wideW * wideH * 3];
        void PaintWideDisc((double X, double Y) pt, byte r, byte g, byte b)
        {
            for (var y = 0; y < wideH; y++)
            {
                for (var x = 0; x < wideW; x++)
                {
                    if (double.Hypot(x - pt.X, y - pt.Y) <= 4.0)
                    {
                        var idx = ((y * wideW) + x) * 3;
                        wideRgb[idx] = r;
                        wideRgb[idx + 1] = g;
                        wideRgb[idx + 2] = b;
                    }
                }
            }
        }

        PaintWideDisc(wideLeftEye, 255, 0, 0);
        PaintWideDisc(wideRightEye, 0, 255, 0);
        PaintWideDisc(wideChin, 0, 0, 255);
        var wideLandmarks = new[]
        {
            (float)((wideLeftEye.X + 0.5) / wideW), (float)((wideLeftEye.Y + 0.5) / wideH),
            (float)((wideRightEye.X + 0.5) / wideW), (float)((wideRightEye.Y + 0.5) / wideH),
            (float)((wideNose.X + 0.5) / wideW), (float)((wideNose.Y + 0.5) / wideH),
            (float)((wideLeftMouth.X + 0.5) / wideW), (float)((wideLeftMouth.Y + 0.5) / wideH),
            (float)((wideRightMouth.X + 0.5) / wideW), (float)((wideRightMouth.Y + 0.5) / wideH),
        };
        Require(Close(FaceAttributeReader.RollRadians(wideBox, wideLandmarks, wideW, wideH), wideRad, 1e-4), "Roll angle on non-square pictures must use pixel coordinates, not raw normalized fractions.");
        var wideCrop = FaceAttributeReader.Crop(new FacePicture(wideW, wideH, wideRgb), wideBox, wideLandmarks);
        Require(wideCrop.Width == 60 && wideCrop.Height == 60, "Deskewed crop on a non-square picture must remain square.");
        var wLeIdx = ((25 * wideCrop.Width) + 17) * 3;
        var wReIdx = ((25 * wideCrop.Width) + 41) * 3;
        var wChIdx = ((43 * wideCrop.Width) + 29) * 3;
        Require(wideCrop.Rgb[wLeIdx] > 200 && wideCrop.Rgb[wLeIdx + 1] < 60, "Non-square deskew must place the left-eye marker on the left.");
        Require(wideCrop.Rgb[wReIdx + 1] > 200 && wideCrop.Rgb[wReIdx] < 60, "Non-square deskew must place the right-eye marker on the right.");
        Require(wideCrop.Rgb[wChIdx + 2] > 200 && wideCrop.Rgb[wChIdx] < 60, "Non-square deskew must place the chin marker below the eyes.");

        // Fallbacks: null, short, all-zero, coincident, NaN (eye or mouth), out-of-box, and eye-swapped landmarks must all fall back cleanly.
        var picture = Pattern(80, 60);
        var unrotated = FaceAttributeReader.Crop(picture, FaceAttributeReader.CropOf(box, picture.Width, picture.Height));

        // Sub-threshold roll (< MinDeskewAngleRadians = 0.5 deg) skips bilinear warp and returns the crisp unrotated crop byte-for-byte.
        var tinyRad = 0.25 * Math.PI / 180.0;
        var tinyDx = 12.0 * Math.Cos(tinyRad);
        var tinyDy = 12.0 * Math.Sin(tinyRad);
        var tinyTiltLandmarks = new[]
        {
            (float)((40.0 - tinyDx) / picture.Width), (float)((26.0 - tinyDy) / picture.Height),
            (float)((40.0 + tinyDx) / picture.Width), (float)((26.0 + tinyDy) / picture.Height),
            40f / picture.Width, 30f / picture.Height,
            34f / picture.Width, 38f / picture.Height,
            46f / picture.Width, 38f / picture.Height,
        };
        var tinyRoll = FaceAttributeReader.RollRadians(box, tinyTiltLandmarks, picture.Width, picture.Height);
        Require(tinyRoll > 0.0 && Math.Abs(tinyRoll) < FaceAttributeReader.MinDeskewAngleRadians, $"Tiny 0.25 deg tilt must stay below MinDeskewAngleRadians; got {tinyRoll}.");
        var tinyCrop = FaceAttributeReader.Crop(picture, box, tinyTiltLandmarks);
        Require(tinyCrop.Width == unrotated.Width && tinyCrop.Height == unrotated.Height && tinyCrop.Rgb.SequenceEqual(unrotated.Rgb), "Sub-threshold head roll must skip bilinear resampling and return the exact unrotated crop.");

        var invalidLandmarks = new float[]?[]
        {
            null,
            new[] { 0.4f, 0.5f },
            new[] { 0.4f, 0.4f, 0.6f, 0.6f }, // incomplete 4-value eye pair with 45 deg tilt must fall back
            new float[12],                     // wrong landmark array length must fall back
            new float[10],
            new[] { 0.5f, 0.5f, 0.5f, 0.5f, 0.5f, 0.55f, 0.45f, 0.6f, 0.55f, 0.6f },
            new[] { float.NaN, 0.4f, 0.6f, 0.4f, 0.5f, 0.5f, 0.45f, 0.6f, 0.55f, 0.6f },
            new[] { 0.4f, 0.35f, 0.6f, 0.55f, 0.5f, 0.5f, float.NaN, 0.6f, 0.55f, 0.6f },    // non-finite mouth coordinate with tilted eyes
            new[] { 0.01f, 0.01f, 0.05f, 0.01f, 0.03f, 0.03f, 0.02f, 0.05f, 0.04f, 0.05f }, // far from box at (0.5, 0.5)
            new[] { 0.6f, 0.45f, 0.4f, 0.45f, 0.5f, 0.52f, 0.45f, 0.6f, 0.55f, 0.6f },      // eyes swapped relative to mouth below
        };
        foreach (var bad in invalidLandmarks)
        {
            var roll = bad is null ? 0.0 : FaceAttributeReader.RollRadians(box, bad, picture.Width, picture.Height);
            Require(roll == 0.0, "Missing or degenerate landmarks must report zero roll.");
            var fallback = FaceAttributeReader.Crop(picture, box, bad);
            Require(fallback.Width == unrotated.Width && fallback.Height == unrotated.Height && fallback.Rgb.SequenceEqual(unrotated.Rgb), "Degenerate landmarks must fall back to the exact unrotated padded square crop.");
        }
    }

    [Fact]
    public void OrdinalAgeLabelsAreBalancedAndCoverAllCanonicalCoarseClasses()
    {
        var bands = FaceAttributeLabels.AgeBands;
        var expectedLabels = new[] { "0-1", "1-2", "3-5", "6-9", "10-13", "14-17", "18-24", "25-34", "35-44", "45-54", "55-64", "65-74", "75+" };
        Require(bands.Count == expectedLabels.Length && bands.Select(band => band.Value).SequenceEqual(expectedLabels), $"Expected the 13 balanced ordinal age bands ({string.Join(", ", expectedLabels)}); got {string.Join(", ", bands.Select(band => band.Value))}.");
        var promptCount = bands[0].Prompts.Count;
        Require(promptCount >= 2, "Every ordinal age band must have multiple balanced neutral prompts.");
        for (var i = 0; i < bands.Count; i++)
        {
            var band = bands[i];
            Require(band.Prompts.Count == promptCount, $"Band {band.Value} must have equal prompt count ({promptCount}).");
            Require(band.MinYears < band.MidpointYears && band.MidpointYears < band.MaxYears, $"Band {band.Value} midpoint must lie strictly inside its span.");
            Require(FaceAttributeLabels.CoarseAgeLabels.Contains(band.CoarseLabel), $"Band {band.Value} coarse label '{band.CoarseLabel}' must be canonical.");
            if (i > 0)
            {
                Require(band.MidpointYears > bands[i - 1].MidpointYears && band.MinYears >= bands[i - 1].MinYears, "Ordinal age bands must be strictly increasing.");
            }
        }

        foreach (var coarse in FaceAttributeLabels.CoarseAgeLabels)
        {
            Require(bands.Any(band => band.CoarseLabel == coarse), $"Canonical coarse class '{coarse}' must have at least one ordinal band.");
        }
    }

    [Fact]
    public void OrdinalAgeScoringIsMonotonicCalibratedAndHandlesEdgeCasesWithoutNaN()
    {
        var bands = FaceAttributeLabels.AgeBands;
        var n = bands.Count;

        // 1. Monotonicity across synthetic peak logits from band 0 to band N-1, probability sum = 1, and coarse rollup consistency.
        var previousEst = -1f;
        for (var peak = 0; peak < n; peak++)
        {
            var logits = new double[n];
            logits[peak] = 18.0;
            var reading = FaceAttributeReader.ScoreAgeLogits(logits);
            Require(reading.AgeProbs.Length == n, "AgeProbs must match the ordinal age band count.");
            Require(Close(reading.AgeProbs.Sum(), 1.0, 1e-5), "AgeProbs must sum to 1.");
            Require(reading.AgeProbs.All(p => float.IsFinite(p) && p >= 0f && p <= 1f), "Every band probability must be finite in [0, 1].");
            Require(reading.AgeEst > previousEst, $"Expected age must increase monotonically from band {peak - 1} to {peak}; got {reading.AgeEst} after {previousEst}.");
            Require(reading.Age == bands[peak].CoarseLabel, $"A strong peak at band {bands[peak].Value} must roll up to '{bands[peak].CoarseLabel}'.");
            var expectedCoarseSum = Enumerable.Range(0, n).Where(i => bands[i].CoarseLabel == reading.Age).Sum(i => (double)reading.AgeProbs[i]);
            Require(Close(reading.AgeP, expectedCoarseSum, 1e-5), "AgeP must equal the exact sum of its coarse class's fine band probabilities.");
            previousEst = reading.AgeEst;
        }

        // 2. Boundary split rollup: two adjacent "child" bands (6-9 and 10-13) sharing mass beat a slightly higher single "teen" peak!
        var boundaryLogits = new double[n];
        for (var i = 0; i < n; i++)
        {
            boundaryLogits[i] = -30.0;
        }

        boundaryLogits[3] = 9.0;  // 6-9 (child)
        boundaryLogits[4] = 9.0;  // 10-13 (child)
        boundaryLogits[5] = 10.2; // 14-17 (teen): single highest fine band, but child sum wins!
        var boundaryReading = FaceAttributeReader.ScoreAgeLogits(boundaryLogits, temperature: 3.0);
        Require(boundaryReading.Age == "child", $"Two adjacent child bands summing past teen must roll up to 'child'; got '{boundaryReading.Age}'.");
        var childSum = boundaryReading.AgeProbs[2] + boundaryReading.AgeProbs[3] + boundaryReading.AgeProbs[4];
        Require(Close(boundaryReading.AgeP, childSum, 1e-5), "Rolled-up AgeP must equal the summed probability of the winning coarse label.");

        // 3. Temperature calibration prevents raw SigLIP logit scale (112.67) collapse on realistic cosine gaps.
        var realisticCosines = new[] { 0.04, 0.05, 0.06, 0.08, 0.10, 0.12, 0.145, 0.16, 0.15, 0.13, 0.10, 0.07, 0.05 };
        var rawSiglipLogits = realisticCosines.Select(c => c * 112.6689).ToArray();
        var uncalibrated = FaceAttributeReader.ScoreAgeLogits(rawSiglipLogits, temperature: 1.0);
        var calibrated = FaceAttributeReader.ScoreAgeLogits(rawSiglipLogits, FaceAttributeReader.DefaultAgeSoftmaxTemperature);
        Require(calibrated.AgeProbs.Max() < uncalibrated.AgeProbs.Max(), "Temperature calibration must soften overconfident spiky raw logits.");
        Require(calibrated.AgeSd > uncalibrated.AgeSd, "Calibrated spread must preserve neighbor uncertainty instead of collapsing.");

        // 4. Uncertainty spread: narrow on sharp peak, wider on bimodal, widest on flat distribution.
        var sharpLogits = new double[n];
        sharpLogits[7] = 60.0; // sharp peak on 25-34 (span 10 -> within-band SD ~ 2.89)
        var sharp = FaceAttributeReader.ScoreAgeLogits(sharpLogits);
        var bimodalLogits = new double[n];
        for (var i = 0; i < n; i++)
        {
            bimodalLogits[i] = -60.0;
        }

        bimodalLogits[0] = 60.0;  // 0-1
        bimodalLogits[12] = 60.0; // 75+
        var bimodal = FaceAttributeReader.ScoreAgeLogits(bimodalLogits);
        var flat = FaceAttributeReader.ScoreAgeLogits(new double[n]);
        Require(Close(sharp.AgeEst, 30.0, 0.1) && sharp.AgeSd > 2.0f && sharp.AgeSd < 4.0f, $"Sharp 25-34 peak must have narrow realistic uncertainty (~2.89y); got est={sharp.AgeEst}, sd={sharp.AgeSd}.");
        Require(flat.AgeSd > sharp.AgeSd * 4f, $"Flat distribution must be much wider than a sharp peak; got flat={flat.AgeSd}, sharp={sharp.AgeSd}.");
        Require(bimodal.AgeSd > flat.AgeSd, $"Extreme bimodal (0-1 vs 75+) must have even wider spread than uniform; got bimodal={bimodal.AgeSd}, flat={flat.AgeSd}.");

        // 5. Quantization round-trip preserves distribution and handles edge cases cleanly.
        var quantized = calibrated.QuantizedProbs();
        Require(quantized.Length == n, "Quantized array must have one byte per age band.");
        var restored = FaceAttributeReader.DequantizeAgeProbs(quantized);
        Require(Close(restored.Sum(), 1.0, 1e-5), "Dequantized probabilities must sum to 1.");
        for (var i = 0; i < n; i++)
        {
            Require(Math.Abs(restored[i] - calibrated.AgeProbs[i]) < 0.01, "Quantize/dequantize round-trip must stay within 1% per band.");
        }

        Require(Close(FaceAttributeReader.DequantizeAgeProbs(new byte[n]).Sum(), 1.0, 1e-5), "All-zero quantized weights dequantize to a valid uniform distribution.");

        // 6. Zero NaN / Infinity across all pathological logit inputs.
        var pathological = new[]
        {
            Enumerable.Repeat(double.NaN, n).ToArray(),
            Enumerable.Repeat(double.NegativeInfinity, n).ToArray(),
            Enumerable.Repeat(double.PositiveInfinity, n).ToArray(),
            Enumerable.Range(0, n).Select(i => i == 6 ? double.PositiveInfinity : (i == 0 ? double.NaN : 1.0)).ToArray(),
            Enumerable.Range(0, n).Select(i => i % 2 == 0 ? double.NaN : (double)i).ToArray(),
            Enumerable.Range(0, n).Select(i => i == 10 ? 1e6 : -1e6).ToArray(),
        };
        foreach (var bad in pathological)
        {
            var safe = FaceAttributeReader.ScoreAgeLogits(bad);
            Require(float.IsFinite(safe.AgeEst) && float.IsFinite(safe.AgeSd) && float.IsFinite(safe.AgeP), "Pathological logits must never yield NaN or Infinity.");
            Require(safe.AgeSd >= 0f && safe.AgeP >= 0f && safe.AgeP <= 1f, "Uncertainty and coarse probability must stay in valid bounds.");
            Require(safe.AgeProbs.All(p => float.IsFinite(p) && p >= 0f && p <= 1f) && Close(safe.AgeProbs.Sum(), 1.0, 1e-5), "Pathological logits must still produce a finite normalized probability vector.");
        }

        // 7. Throw contracts on ScoreAgeLogits and FaceAttributeReader temperature validation.
        RequireThrows<ArgumentException>(() => FaceAttributeReader.ScoreAgeLogits(new double[n - 1]), "ScoreAgeLogits must reject fewer than 13 logits.");
        RequireThrows<ArgumentException>(() => FaceAttributeReader.ScoreAgeLogits(new double[n + 1]), "ScoreAgeLogits must reject more than 13 logits.");
        RequireThrows<ArgumentOutOfRangeException>(() => FaceAttributeReader.ScoreAgeLogits(new double[n], 0.0), "ScoreAgeLogits must reject zero temperature.");
        RequireThrows<ArgumentOutOfRangeException>(() => FaceAttributeReader.ScoreAgeLogits(new double[n], -1.0), "ScoreAgeLogits must reject negative temperature.");
        RequireThrows<ArgumentOutOfRangeException>(() => FaceAttributeReader.ScoreAgeLogits(new double[n], double.NaN), "ScoreAgeLogits must reject NaN temperature.");
        RequireThrows<ArgumentOutOfRangeException>(() => FaceAttributeReader.ScoreAgeLogits(new double[n], double.PositiveInfinity), "ScoreAgeLogits must reject infinite temperature.");
        var encoder = new AxisEncoder();
        RequireThrows<ArgumentOutOfRangeException>(() => new FaceAttributeReader(encoder, 0.0), "FaceAttributeReader must reject zero ageSoftmaxTemperature.");
        RequireThrows<ArgumentOutOfRangeException>(() => new FaceAttributeReader(encoder, -2.0), "FaceAttributeReader must reject negative ageSoftmaxTemperature.");
        RequireThrows<ArgumentOutOfRangeException>(() => new FaceAttributeReader(encoder, double.NaN), "FaceAttributeReader must reject NaN ageSoftmaxTemperature.");
        RequireThrows<ArgumentOutOfRangeException>(() => new FaceAttributeReader(encoder, double.PositiveInfinity), "FaceAttributeReader must reject infinite ageSoftmaxTemperature.");
    }

    [Fact]
    public void AttributeReadingUsesOrdinalAgeRollupZeroExtraInferenceEmbeddingsAndVersionTag()
    {
        var encoder = new AxisEncoder();
        var reader = new FaceAttributeReader(encoder);
        Require(FaceAttributeReader.ReaderVersion == "v3", $"ReaderVersion must reflect the clamped deskew revision 'v3'; got '{FaceAttributeReader.ReaderVersion}'.");
        Require(reader.ModelVersion == $"axes/{FaceAttributeReader.ReaderVersion}", $"ModelVersion must include the reader revision tag; got '{reader.ModelVersion}'.");
        Require(encoder.Texts.Contains("this is a photo of a smiling face.") && encoder.Texts.Contains("a photo showing an elderly person in their eighties."), "Every prompt is asked in both templates, lower-cased.");
        Require(encoder.Texts.Count == FaceAttributeLabels.Groups.Sum(group => group.Values.Sum(value => value.Prompts.Count)) * 2, "Each prompt is embedded once per template.");

        // The image vector points at "smiling", two ordinal age bands ("65-74" and "75+"), and "sunglasses".
        var image = new float[AxisEncoder.Dimensions];
        image[encoder.AxisOf("smiling")] = 0.3f;
        image[encoder.AxisOf("neutral")] = 0.1f;
        image[encoder.AxisOf("65-74")] = 0.4f;
        image[encoder.AxisOf("75+")] = 0.9f;
        image[encoder.AxisOf("sunglasses")] = 0.05f;
        var readings = reader.Classify(image);
        Require(readings.Select(reading => reading.Attribute).SequenceEqual(new[] { "expression", "age", "eyewear" }), "One reading per attribute, in order.");
        var expectedExpression = 1 / (1 + Math.Exp(-AxisEncoder.Scale * 0.2));
        Require(readings[0].Value == "smiling" && Close(readings[0].Probability, expectedExpression, 1e-6), "The expression is the softmax winner of the scaled cosines.");
        Require(readings[0].AgeEst is null && readings[0].AgeSd is null && readings[0].AgeProbs is null, "Non-age readings keep age-specific fields null.");

        // Verify Classify applies DefaultAgeSoftmaxTemperature exactly (not raw T=1.0).
        var expectedLogits = new double[FaceAttributeLabels.AgeBands.Count];
        expectedLogits[11] = AxisEncoder.Scale * 0.4;
        expectedLogits[12] = AxisEncoder.Scale * 0.9;
        var expectedAge = FaceAttributeReader.ScoreAgeLogits(expectedLogits, FaceAttributeReader.DefaultAgeSoftmaxTemperature);
        var uncalibratedAge = FaceAttributeReader.ScoreAgeLogits(expectedLogits, 1.0);
        Require(readings[1].Value == expectedAge.Age && Close(readings[1].Probability, expectedAge.AgeP, 1e-5), "Classify must match calibrated coarse rollup probability.");
        Require(Close(readings[1].AgeEst!.Value, expectedAge.AgeEst, 1e-4) && Close(readings[1].AgeSd!.Value, expectedAge.AgeSd, 1e-4), "Classify must apply DefaultAgeSoftmaxTemperature to AgeEst and AgeSd.");
        Require(Math.Abs(readings[1].AgeProbs![12] - uncalibratedAge.AgeProbs[12]) > 0.05, "Calibrated probabilities from Classify must differ meaningfully from uncalibrated T=1.0.");
        for (var b = 0; b < expectedAge.AgeProbs.Length; b++)
        {
            Require(Close(readings[1].AgeProbs![b], expectedAge.AgeProbs[b], 1e-5), $"Band {b} probability in Classify must match ScoreAgeLogits at DefaultAgeSoftmaxTemperature.");
        }

        // Custom reader temperature flows through Classify as configured.
        var warmerReader = new FaceAttributeReader(encoder, ageSoftmaxTemperature: 4.0);
        var warmerExpected = FaceAttributeReader.ScoreAgeLogits(expectedLogits, 4.0);
        var warmerReadings = warmerReader.Classify(image);
        Require(Close(warmerReadings[1].AgeEst!.Value, warmerExpected.AgeEst, 1e-4) && Close(warmerReadings[1].AgeSd!.Value, warmerExpected.AgeSd, 1e-4) && warmerReadings[1].AgeSd > readings[1].AgeSd, "Custom AgeSoftmaxTemperature must flow through Classify.");

        var ageOnly = reader.ClassifyAge(image);
        Require(ageOnly.Age == readings[1].Value && Close(ageOnly.AgeP, readings[1].Probability, 1e-6) && Close(ageOnly.AgeEst, readings[1].AgeEst!.Value, 1e-6) && Close(ageOnly.AgeSd, readings[1].AgeSd!.Value, 1e-6), "ClassifyAge must match the age entry of Classify.");
        Require(readings[2].Value == "sunglasses", "Eyewear is read the same way.");

        // Read and ReadWithEmbeddings forward FaceAttributeTarget.Landmarks into deskewing on the production path.
        const int rotSize = 120;
        var rotRgb = new byte[rotSize * rotSize * 3];
        // Paint a bright red marker at top of centre (49, 29 -> +90 deg CW left eye position); after +90 deg deskew it lands at left of crop!
        for (var y = 38; y <= 50; y++)
        {
            for (var x = 54; x <= 66; x++)
            {
                var idx = ((y * rotSize) + x) * 3;
                rotRgb[idx] = 240;
            }
        }

        var rotPicture = new FacePicture(rotSize, rotSize, rotRgb);
        var rotBox = new FaceBox(0.5, 0.5, 40.0 / rotSize, 40.0 / rotSize); // 60x60 crop
        var rotLandmarks90 = new[]
        {
            60f / rotSize, 44f / rotSize, // left eye above centre (+90 deg CW)
            60f / rotSize, 76f / rotSize, // right eye below centre
            54f / rotSize, 60f / rotSize, // nose to left
            46f / rotSize, 52f / rotSize, // left mouth
            46f / rotSize, 68f / rotSize, // right mouth
        };
        var first = ModelWorkPriority.Background("read_faces", 55);
        var targets = new[]
        {
            new FaceAttributeTarget(rotBox, rotLandmarks90),
            new FaceAttributeTarget(new FaceBox(0.01, 0.5, 0.1, 0.1)),
        };
        var detailed = reader.ReadWithEmbeddings(rotPicture, targets, first);
        Require(encoder.EmbedImageCalls == 1, $"ReadWithEmbeddings must call EmbedImages once (zero extra inference); got {encoder.EmbedImageCalls}.");
        Require(detailed.Count == 2 && encoder.LastCrops.Count == 2, "One FaceAttributesResult and one crop per face.");
        var deskewedFromEmbeddings = encoder.LastCrops[0];
        var unrotatedExpected = FaceAttributeReader.Crop(rotPicture, rotBox);
        var deskewedExpected = FaceAttributeReader.Crop(rotPicture, rotBox, rotLandmarks90);
        Require(deskewedFromEmbeddings.Rgb.SequenceEqual(deskewedExpected.Rgb) && !deskewedFromEmbeddings.Rgb.SequenceEqual(unrotatedExpected.Rgb), "ReadWithEmbeddings must pass deskewed crops when target landmarks are supplied.");
        foreach (var result in detailed)
        {
            Require(result.CropEmbedding.Length == AxisEncoder.Dimensions, "CropEmbedding must preserve the encoder dimension.");
            var norm = System.Numerics.Tensors.TensorPrimitives.Norm(result.CropEmbedding);
            Require(Close(norm, 1.0, 1e-5), $"CropEmbedding must be L2-normalized; got norm {norm}.");
            Require(result.Readings[1].Value == result.AgeReading.Age && Close(result.Readings[1].Probability, result.AgeReading.AgeP, 1e-6), "Readings and AgeReading must agree.");
        }

        // Verify Read(picture, targets, priority) also forwards target landmarks into deskewing.
        var picture = Pattern(400, 300);
        var later = ModelWorkPriority.Background("read_faces", 3);
        var targetRead = reader.Read(rotPicture, targets, later);
        Require(targetRead.Count == 2 && encoder.LastCrops[0].Rgb.SequenceEqual(deskewedExpected.Rgb), "Read(picture, targets, priority) must pass deskewed crops when target landmarks are supplied.");

        // Backward-compatible Read(picture, boxes, priority) and ReadWithEmbeddings(picture, boxes, priority) pass square crops and preserve priority.
        var legacyRead = reader.Read(picture, new[] { new FaceBox(0.01, 0.5, 0.1, 0.1) }, later);
        Require(legacyRead.Count == 1 && encoder.LastCrops.All(crop => crop.Width == crop.Height), "Every crop sent to the encoder is square.");
        var boxEmbeddings = reader.ReadWithEmbeddings(picture, new[] { new FaceBox(0.5, 0.5, 0.1, 0.1) }, later);
        Require(boxEmbeddings.Count == 1 && Close(System.Numerics.Tensors.TensorPrimitives.Norm(boxEmbeddings[0].CropEmbedding), 1.0, 1e-5), "Box ReadWithEmbeddings returns a unit-normalized crop embedding.");
        Require(encoder.Priorities.SequenceEqual(new[] { first, later, later, later }), $"Each read embeds its crops with the priority it is given; got {string.Join(", ", encoder.Priorities.Select(priority => priority.Priority))}.");

        // Zero and NaN image vectors classify safely without NaN in outputs or CropEmbedding.
        var zeroResult = reader.ClassifyWithEmbedding(new float[AxisEncoder.Dimensions]);
        Require(zeroResult.CropEmbedding.All(v => v == 0f) && zeroResult.Readings.All(r => double.IsFinite(r.Probability)), "A zero vector produces finite readings and a zero crop embedding.");
        var nanVector = new float[AxisEncoder.Dimensions];
        nanVector[0] = float.NaN;
        var nanResult = reader.ClassifyWithEmbedding(nanVector);
        Require(nanResult.CropEmbedding.All(float.IsFinite) && nanResult.Readings.All(r => double.IsFinite(r.Probability)) && float.IsFinite(nanResult.AgeReading.AgeEst) && float.IsFinite(nanResult.AgeReading.AgeSd), "Non-finite vector entries must never produce NaN outputs.");
    }

    /// <summary>Stored readings are whole percents and degrees, rounded half to even as the readings were measured.</summary>
    [Fact]
    public void ReadingsRoundHalfToEven()
    {
        var reading = new FaceExpression(new[] { 2.5, 3.5, -2.5, 49.4999, 50.5, -0.5, 0.51 }).Reading;
        Require(reading == new ExpressionReading(2, 4, -2, 49, 50, 0, 1), $"Readings round half to even: {reading}.");
        Require(FaceExpression.NotFitted.Reading is null && !FaceExpression.NotFitted.Fitted, "A face that was not fitted has no reading.");
    }

    /// <summary>
    /// The crop is cut at whole pixels toward zero, black where it runs past the picture, and resized only
    /// when it is not 320 px: a crop of 320 px is the picture's own pixels.
    /// </summary>
    [Fact]
    public void CropsCutAtWholePixelsAndBlackPastThePicture()
    {
        Require(ExpressionCrop.RectangleOf(new FaceBox(0.103, 0.5, 0.2, 0.1), 100, 50) == new PixelRectangle(-9, 5, 30, 45), "A crop edge is cut toward zero: -9.7 is -9, 30.3 is 30.");
        var rgb = new byte[320 * 320 * 3];
        for (var index = 0; index < rgb.Length; index++)
        {
            rgb[index] = (byte)((index * 7) % 251);
        }

        var picture = new FacePicture(320, 320, rgb);
        Require(ExpressionCrop.Cut(picture, new PixelRectangle(0, 0, 320, 320)).AsSpan().SequenceEqual(rgb), "A 320 px crop inside the picture is its pixels.");
        var shifted = ExpressionCrop.Cut(picture, new PixelRectangle(-160, 0, 160, 320));
        var blackLeft = true;
        var pictureRight = true;
        for (var y = 0; y < 320; y++)
        {
            blackLeft &= shifted.AsSpan(y * 960, 480).IndexOfAnyExcept((byte)0) < 0;
            pictureRight &= shifted.AsSpan((y * 960) + 480, 480).SequenceEqual(rgb.AsSpan(y * 960, 480));
        }

        Require(blackLeft && pictureRight, "Past the picture's left edge the crop is black; the rest is the picture.");
        var gray = new FacePicture(640, 480, Enumerable.Repeat((byte)100, 640 * 480 * 3).ToArray());
        Require(ExpressionCrop.Cut(gray, new PixelRectangle(0, -80, 640, 560)).Skip(320 * 3 * 81).Take(320 * 3 * 150).All(value => value == 100), "Shrinking an even picture keeps its value.");
        Require(ExpressionCrop.Cut(gray, new PixelRectangle(700, 0, 900, 200)).All(value => value == 0), "A crop past the picture is black.");
    }

    /// <summary>The pose's rotation: the SVD gives back the matrix, scale drops out, and a reflection becomes the nearest rotation.</summary>
    [Fact]
    public void NearestRotationDropsScaleAndReflection()
    {
        var rotation = Rotation(20, -35, 50);
        var scaled = rotation.Select(value => value * 2.5).ToArray();
        Require(Max(FaceGeometry.NearestRotation(scaled), rotation) < 1e-12, "The rotation of a scaled rotation is the rotation.");
        var reflected = Multiply(rotation, new double[] { 3, 0, 0, 0, 2, 0, 0, 0, -1 });
        Require(Max(FaceGeometry.NearestRotation(reflected), rotation) < 1e-12, "A reflection loses its least direction's sign.");
        var random = new Random(29);
        for (var trial = 0; trial < 50; trial++)
        {
            var matrix = Enumerable.Range(0, 9).Select(_ => (random.NextDouble() * 2) - 1).ToArray();
            var (u, singular, v) = FaceGeometry.Svd3(matrix);
            var product = Multiply(Multiply(u, new[] { singular[0], 0, 0, 0, singular[1], 0, 0, 0, singular[2] }), Transpose(v));
            Require(Max(product, matrix) < 1e-12 && singular[0] >= singular[1] && singular[1] >= singular[2] && singular[2] >= 0, "U S V^T gives the matrix back, largest singular value first.");
            Require(Max(Multiply(Transpose(u), u), Identity) < 1e-12 && Max(Multiply(Transpose(v), v), Identity) < 1e-12, "U and V are orthonormal.");
        }
    }

    /// <summary>An RGB pattern: band c of pixel (x, y) is (37x + 91y + 53c) mod 256.</summary>
    private static FacePicture Pattern(int width, int height)
    {
        var rgb = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                for (var band = 0; band < 3; band++)
                {
                    rgb[(((y * width) + x) * 3) + band] = (byte)(((37 * x) + (91 * y) + (53 * band)) % 256);
                }
            }
        }

        return new FacePicture(width, height, rgb);
    }

    private static FaceDetection Detection(float x, float y, float width, float height, float score) =>
                    new(x, y, width, height, new float[10], score);

    private static readonly double[] Identity = { 1, 0, 0, 0, 1, 0, 0, 0, 1 };

    /// <summary>A rotation from angles in degrees about x, then y, then z.</summary>
    private static double[] Rotation(double x, double y, double z)
    {
        static double Radians(double degrees) => degrees * Math.PI / 180;
        var (cx, sx, cy, sy, cz, sz) = (Math.Cos(Radians(x)), Math.Sin(Radians(x)), Math.Cos(Radians(y)), Math.Sin(Radians(y)), Math.Cos(Radians(z)), Math.Sin(Radians(z)));
        var rx = new double[] { 1, 0, 0, 0, cx, -sx, 0, sx, cx };
        var ry = new double[] { cy, 0, sy, 0, 1, 0, -sy, 0, cy };
        var rz = new double[] { cz, -sz, 0, sz, cz, 0, 0, 0, 1 };
        return Multiply(rz, Multiply(ry, rx));
    }

    private static double[] Multiply(double[] a, double[] b)
    {
        var product = new double[9];
        for (var row = 0; row < 3; row++)
        {
            for (var column = 0; column < 3; column++)
            {
                product[(row * 3) + column] = (a[row * 3] * b[column]) + (a[(row * 3) + 1] * b[3 + column]) + (a[(row * 3) + 2] * b[6 + column]);
            }
        }

        return product;
    }

    private static double[] Transpose(double[] m) => new[] { m[0], m[3], m[6], m[1], m[4], m[7], m[2], m[5], m[8] };

    private static double Max(double[] a, double[] b) => a.Zip(b, (x, y) => Math.Abs(x - y)).Max();

    /// <summary>
    /// An encoder that gives each attribute value its own axis: every prompt of a value embeds to that
    /// axis, so a value's mean direction is the axis itself.
    /// </summary>
    private sealed class AxisEncoder : IFaceAttributeEncoder
    {
        public const int Dimensions = 32;
        public const float Scale = 10f;
        private readonly List<string> values = FaceAttributeLabels.Groups.SelectMany(group => group.Values.Select(value => value.Value)).ToList();

        public List<string> Texts { get; } = new();

        /// <summary>The priority each call of <see cref="EmbedImages"/> was given, in order.</summary>
        public List<ModelWorkPriority> Priorities { get; } = new();

        public int EmbedImageCalls { get; private set; }

        public List<FacePicture> LastCrops { get; } = new();

        public string ModelVersion => "axes";

        public float LogitScale => Scale;

        public int AxisOf(string value) => values.IndexOf(value);

        public IReadOnlyList<float[]> EmbedImages(IReadOnlyList<FacePicture> crops, ModelWorkPriority priority)
        {
            EmbedImageCalls++;
            Priorities.Add(priority);
            LastCrops.Clear();
            return crops.Select(crop =>
            {
                LastCrops.Add(crop);
                var vector = new float[Dimensions];
                vector[AxisOf("smiling")] = (crop.Rgb[0] + 1f) / 100f;
                vector[AxisOf("neutral")] = (crop.Rgb[1] + 1f) / 100f;
                vector[AxisOf("25-34")] = 0.5f;
                return vector;
            }).ToList();
        }

        public IReadOnlyList<float[]> EmbedTexts(IReadOnlyList<string> texts)
        {
            Texts.AddRange(texts);
            return texts.Select(text =>
            {
                var value = FaceAttributeLabels.Groups.SelectMany(group => group.Values).First(entry => FaceAttributeLabels.Texts(entry).Contains(text));
                var vector = new float[Dimensions];
                vector[AxisOf(value.Value)] = 1;
                return vector;
            }).ToList();
        }
    }

    private static bool Close(double actual, double expected, double tolerance = 1e-6) => Math.Abs(actual - expected) <= tolerance;
}
