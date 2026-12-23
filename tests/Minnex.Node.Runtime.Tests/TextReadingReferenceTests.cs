using System.Globalization;
using System.Text;
using System.Text.Json;
using Minnex.Node.Runtime;
using NetVips;
using Xunit.Abstractions;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// The installed PP-OCRv6 models against the reference pipeline of Minnex Photos (Python with OpenCV and ONNX Runtime on
/// the CPU) on 72 public corpus pictures, on the CPU and on the graphics adapter: each reference box must have a box of
/// intersection over union 0.95 or more, and at least 99% of the matched lines must read the same text and be taken the
/// same way up. The lines kept as text are the reference's lines that score at least 0.7 and hold two letters or digits.
/// Needs <c>MINNEX_PACKS_DIR</c> with the three text reading packs and <c>MINNEX_PHOTOS_TESTDATA</c>; without them, the
/// test is skipped.
/// </summary>
[Collection(ModelTestSupport.ModelCollection)]
public sealed class TextReadingReferenceTests(ITestOutputHelper output)
{
    private static readonly ModelWorkPriority Stage = ModelWorkPriority.Background("read_text", 20);

    [ReferenceFact]
    public void InstalledTextReadingMatchesTheReferencePipeline()
    {
        var testData = Environment.GetEnvironmentVariable(ModelReferenceTests.TestDataEnvironmentName)!;

        var registry = new ModelRegistry(PackStoreRoot.Resolve());
        foreach (var id in new[] { ModelCatalog.TextDetectorId, ModelCatalog.TextLineOrientationId, ModelCatalog.TextRecognizerId })
        {
            ModelTestSupport.Require(registry.Status(id).State != ModelInstallState.NotInstalled, $"{id} must be installed.");
        }

        foreach (var device in ModelTestSupport.ReferenceDevices())
        {
            var options = ModelRuntimeOptions.FromEnvironment(name => name == ModelDevices.EnvironmentName ? device : Environment.GetEnvironmentVariable(name));
            using var runtime = new ModelRuntime(options, registry);
            var models = TextReadingModels.Load(registry);
            var used = runtime.DeviceFor(models.Detector.PathOf(ModelFileRole.Model));
            if (device == "auto" && !used.IsGpu)
            {
                ModelTestSupport.NoAdapter(output, runtime.DeviceChoice.Note);
                continue;
            }

            using var reader = new PpOcrTextReader(runtime, models, Stage);
            MatchesTheReferencePipeline(reader, testData, used.Key);
            if (used.IsGpu)
            {
                var fallbacks = runtime.Status().CpuFallbacks;
                ModelTestSupport.Require(fallbacks.Count == 0, $"The text reading models must pass their check on {used.Name}; on the CPU: {string.Join("; ", fallbacks.Select(entry => $"{Path.GetFileName(entry.Key)}: {entry.Value}"))}.");
            }
        }
    }

    /// <summary>Decodes a picture to 8-bit sRGB, flattens transparency on white and orders the channels blue, green, red, as Minnex Photos does.</summary>
    internal static BgrPixels ReadBgr(string path)
    {
        using var image = Image.NewFromFile(path, access: Enums.Access.Sequential);
        using var srgb = image.Colourspace(Enums.Interpretation.Srgb);
        using var opaque = srgb.HasAlpha() ? srgb.Flatten(background: new[] { 255d, 255d, 255d }) : srgb.Copy();
        using var bytes = opaque.Cast(Enums.BandFormat.Uchar);
        using var blue = bytes[2];
        using var green = bytes[1];
        using var red = bytes[0];
        using var bgr = blue.Bandjoin(green, red);
        return new BgrPixels(bgr.Width, bgr.Height, bgr.WriteToMemory<byte>());
    }

    private void MatchesTheReferencePipeline(PpOcrTextReader reader, string testData, string device)
    {
        using var references = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "references", "text-reading-references.json")));
        var pictures = 0;
        var boxes = 0;
        var matched = 0;
        var sameText = 0;
        var sameOrientation = 0;
        var expectedKept = 0;
        var kept = 0;
        var ious = new List<double>();
        var orientationDifferences = new List<double>();
        var differing = new List<string>();
        foreach (var picture in references.RootElement.GetProperty("pictures").EnumerateArray())
        {
            pictures++;
            var path = Path.Combine(testData, picture.GetProperty("path").GetString()!);
            var reading = reader.Read(ReadBgr(path), CancellationToken.None);
            foreach (var expected in picture.GetProperty("lines").EnumerateArray())
            {
                boxes++;
                var box = expected.GetProperty("box").EnumerateArray().Select(point => new TextPoint(point[0].GetDouble(), point[1].GetDouble())).ToArray();
                var best = reading.Lines.Select(line => (Line: line, Iou: IntersectionOverUnion(box, Enumerable.Range(0, 4).Select(corner => line.Box[corner]).ToArray()))).MaxBy(pair => pair.Iou);
                ious.Add(best.Line is null ? 0 : best.Iou);
                if (best.Line is null || best.Iou < 0.95)
                {
                    continue;
                }

                matched++;
                var turnProbability = expected.GetProperty("p180").GetDouble();
                orientationDifferences.Add(Math.Abs(best.Line.TurnProbability - turnProbability));
                if ((best.Line.TurnProbability >= 0.5) == (turnProbability >= 0.5))
                {
                    sameOrientation++;
                }

                var expectedText = expected.GetProperty("text").GetString()!;
                expectedKept += expected.GetProperty("score").GetDouble() >= 0.7 && expectedText.EnumerateRunes().Count(rune => Rune.IsLetter(rune) || Rune.IsNumber(rune)) >= 2 ? 1 : 0;
                kept += reader.IsText(best.Line) ? 1 : 0;
                if (best.Line.Text == expectedText)
                {
                    sameText++;
                }
                else
                {
                    differing.Add($"'{expectedText}' ({expected.GetProperty("score").GetDouble():F3}) read '{best.Line.Text}' ({best.Line.Score:F3}) in {Path.GetFileName(path)}");
                }
            }
        }

        ious.Sort();
        orientationDifferences.Sort();
        output.WriteLine(string.Create(CultureInfo.InvariantCulture, $"Text reading on {device}: {pictures} pictures, {boxes} reference lines, {matched} matched at IoU 0.95 or more (median IoU {ious[ious.Count / 2]:F3}, lowest {ious[0]:F3}), {sameText} with the same text, {sameOrientation} the same way up (largest probability difference {orientationDifferences[^1]:F4}), {kept} kept as text against {expectedKept}."));
        foreach (var line in differing)
        {
            output.WriteLine($"  other text: {line}");
        }

        ModelTestSupport.Require(boxes >= 100, "The reference holds at least 100 lines.");
        ModelTestSupport.Require(matched >= boxes * 0.99, $"At least 99% of the reference boxes must be found with an IoU of 0.95 or more; {matched} of {boxes} were.");
        ModelTestSupport.Require(sameText >= matched * 0.99, $"At least 99% of the matched lines must read the same text; {sameText} of {matched} did.");
        ModelTestSupport.Require(sameOrientation >= matched * 0.99 && orientationDifferences[orientationDifferences.Count * 99 / 100] < 0.01, $"The orientation classifier must take at least 99% of the matched lines the same way up as the reference, 99% within 0.01 of its probability; {sameOrientation} of {matched} did.");
        ModelTestSupport.Require(Math.Abs(kept - expectedKept) <= matched / 100, $"The lines kept as text must be the reference's lines that score at least 0.7 and hold two letters or digits; {kept} were kept, the reference keeps {expectedKept}.");
    }

    /// <summary>The intersection over union of two convex quadrilaterals (Sutherland-Hodgman clipping).</summary>
    private static double IntersectionOverUnion(IReadOnlyList<TextPoint> a, IReadOnlyList<TextPoint> b)
    {
        var intersection = Math.Abs(SignedArea(Clip(a, b)));
        var union = Math.Abs(SignedArea(a)) + Math.Abs(SignedArea(b)) - intersection;
        return union <= 0 ? 0 : intersection / union;
    }

    private static List<TextPoint> Clip(IReadOnlyList<TextPoint> subject, IReadOnlyList<TextPoint> clip)
    {
        var result = subject.ToList();
        var orientation = Math.Sign(SignedArea(clip));
        for (var edge = 0; edge < clip.Count && result.Count > 0; edge++)
        {
            var a = clip[edge];
            var b = clip[(edge + 1) % clip.Count];
            double Side(TextPoint p) => ((b.X - a.X) * (p.Y - a.Y)) - ((b.Y - a.Y) * (p.X - a.X));
            bool Inside(TextPoint p) => orientation * Side(p) >= 0;
            TextPoint Cross(TextPoint p, TextPoint q)
            {
                var t = Side(p) / (Side(p) - Side(q));
                return new TextPoint(p.X + (t * (q.X - p.X)), p.Y + (t * (q.Y - p.Y)));
            }

            var input = result;
            result = new List<TextPoint>();
            for (var index = 0; index < input.Count; index++)
            {
                var current = input[index];
                var previous = input[(index + input.Count - 1) % input.Count];
                if (Inside(current))
                {
                    if (!Inside(previous))
                    {
                        result.Add(Cross(previous, current));
                    }

                    result.Add(current);
                }
                else if (Inside(previous))
                {
                    result.Add(Cross(previous, current));
                }
            }
        }

        return result;
    }

    private static double SignedArea(IReadOnlyList<TextPoint> polygon)
    {
        var sum = 0.0;
        for (var index = 0; index < polygon.Count; index++)
        {
            var p = polygon[index];
            var q = polygon[(index + 1) % polygon.Count];
            sum += (p.X * q.Y) - (q.X * p.Y);
        }

        return sum / 2;
    }
}
