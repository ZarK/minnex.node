using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Minnex.Node.Runtime;
using Xunit.Abstractions;
using static Minnex.Node.Runtime.Tests.ModelTestSupport;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// The installed face landmarker in ONNX Runtime against MediaPipe's own readings of 2,316 public faces (LFW, COCO), which
/// Minnex Photos keeps in testdata/expected/faces/expressions-reference.json: the pixels of each crop and model input to
/// the byte, the faces MediaPipe fitted are fitted, eyes closed, smiling and looking at the camera agree on at least 99%
/// of the faces read by both, on the CPU and on the graphics adapter, and the adapter stays within 0.2 points of the CPU.
/// The translation of the TFLite models refuses what it does not know. Needs <c>MINNEX_PACKS_DIR</c> with the face
/// landmarker pack and <c>MINNEX_PHOTOS_TESTDATA</c>; without them, the test is skipped.
/// </summary>
[Collection(ModelTestSupport.ModelCollection)]
public sealed class FaceExpressionReferenceTests(ITestOutputHelper output)
{
    private static readonly ModelWorkPriority Stage = ModelWorkPriority.Background("read_faces", 55);

    [ReferenceFact]
    public void InstalledLandmarkerReadsLikeMediaPipe()
    {
        var testData = Environment.GetEnvironmentVariable(ModelReferenceTests.TestDataEnvironmentName)!;
        var registry = new ModelRegistry(PackStoreRoot.Resolve());
        var reference = LoadReference();
        IReadOnlyList<FaceExpression>? cpuReadings = null;
        foreach (var device in ModelTestSupport.ReferenceDevices())
        {
            var options = ModelRuntimeOptions.FromEnvironment(name => name == ModelDevices.EnvironmentName ? device : Environment.GetEnvironmentVariable(name));
            using var runtime = new ModelRuntime(options, registry);
            if (device == "auto" && !runtime.DeviceChoice.Device.IsGpu)
            {
                NoAdapter(output, runtime.DeviceChoice.Note);
                continue;
            }

            var watch = Stopwatch.StartNew();
            var landmarker = FaceLandmarkerModel.Load(runtime, registry.Verify(ModelCatalog.FaceLandmarkerId));
            output.WriteLine($"Face landmarker graphs translated and matched their pins in {watch.ElapsedMilliseconds} ms.");
            Require(landmarker.Canonical.Count == FaceLandmarkerModel.MeshPoints, "The canonical face has 468 vertices.");
            var reader = new FaceExpressionReader(runtime, landmarker);
            var readings = ReadingsAgreeWithMediaPipe(testData, reference, reader, runtime.DeviceChoice.Device.Key);
            if (cpuReadings is null)
            {
                cpuReadings = readings;
            }
            else
            {
                GraphicsAdapterAgreesWithTheCpu(cpuReadings, readings, runtime.DeviceChoice.Device.Key);
            }

            if (runtime.DeviceChoice.Device.IsGpu)
            {
                var fallbacks = runtime.Status().CpuFallbacks;
                Require(fallbacks.Count == 0, $"The landmarker's graphs must pass their check on {runtime.DeviceChoice.Device.Name}; on the CPU: {string.Join("; ", fallbacks.Select(entry => $"{Path.GetFileName(entry.Key)}: {entry.Value}"))}.");
            }
        }
    }

    [ReferenceFact]
    public void TranslationRefusesWhatItDoesNotKnow()
    {
        var registry = new ModelRegistry(PackStoreRoot.Resolve());
        var detector = FaceLandmarkerModel.ReadBundle(registry.Verify(ModelCatalog.FaceLandmarkerId))[FaceLandmarkerModel.DetectorEntry];
        TranslationRefusesAnOperationItDoesNotKnow(detector);
        TranslationRefusesAGraphOffItsPin(detector);
    }

    /// <summary>
    /// Every public face of the reference, decoded, cut and resized to the byte as MediaPipe read it and sampled for the
    /// models to the byte as OpenCV samples, read by the pipeline: the faces MediaPipe fitted are fitted, and eyes closed,
    /// smiling and looking at the camera agree on at least 99% of the faces read by both.
    /// </summary>
    private List<FaceExpression> ReadingsAgreeWithMediaPipe(string testData, IReadOnlyList<ReferencePicture> reference, FaceExpressionReader reader, string device)
    {
        var decodeMismatches = 0;
        var cropMismatches = 0;
        var sampleMismatches = 0;
        var readings = new List<FaceExpression>();
        var expected = new List<double[]?>();
        var watch = new Stopwatch();
        foreach (var picture in reference)
        {
            var decoded = FaceReferenceTests.Load(Path.Combine(testData, "corpora", picture.Source));
            Require(decoded.Width == picture.Width && decoded.Height == picture.Height, $"{picture.Source} decodes to {decoded.Width}x{decoded.Height}.");
            if (!string.Equals(Md5(decoded.Rgb), picture.RgbMd5, StringComparison.Ordinal))
            {
                decodeMismatches++;
            }

            var crops = new List<byte[]>();
            for (var number = 1; number <= picture.Faces.Count; number++)
            {
                var face = picture.Faces[number - 1];
                // The reference cut its crops in float32 from YuNet's box, as its harness did.
                var centreX = face.Box[0] + (face.Box[2] / 2);
                var centreY = face.Box[1] + (face.Box[3] / 2);
                var half = MathF.Max(face.Box[2], face.Box[3]);
                var crop = ExpressionCrop.Cut(decoded, new PixelRectangle((int)(centreX - half), (int)(centreY - half), (int)(centreX + half), (int)(centreY + half)));
                if (!string.Equals(Md5(crop), face.CropMd5, StringComparison.Ordinal))
                {
                    cropMismatches++;
                }

                const double side = ExpressionCrop.Size * 0.6;
                var region = new FaceExpressionReader.Region(ExpressionCrop.Size / 2.0, ExpressionCrop.Size / 2.0, side, side, 0.05 * number);
                var regionSample = BilinearWarp.Sample(crop, ExpressionCrop.Size, ExpressionCrop.Size, FaceExpressionReader.RegionMap(region), FaceExpressionReader.LandmarkSize, FaceExpressionReader.LandmarkSize, replicateEdges: true);
                if (!string.Equals(Md5(FaceExpressionReader.DetectorSample(crop)), face.DetectorMd5, StringComparison.Ordinal)
                    || !string.Equals(Md5(regionSample), face.RegionMd5, StringComparison.Ordinal))
                {
                    sampleMismatches++;
                }

                crops.Add(crop);
                expected.Add(face.MediaPipe);
            }

            watch.Start();
            readings.AddRange(reader.ReadCrops(crops, Stage, CancellationToken.None));
            watch.Stop();
        }

        var faces = readings.Count;
        Require(decodeMismatches == 0, $"{decodeMismatches} of {reference.Count} pictures decode to other pixels than the reference's.");
        Require(cropMismatches == 0, $"{cropMismatches} of {faces} crops differ from the reference's crops.");
        Require(sampleMismatches == 0, $"{sampleMismatches} of {faces} model input samples differ from OpenCV's.");
        var both = Enumerable.Range(0, faces).Where(index => readings[index].Fitted && expected[index] is not null).ToArray();
        var onlyMediaPipe = Enumerable.Range(0, faces).Count(index => !readings[index].Fitted && expected[index] is not null);
        var onlyHere = Enumerable.Range(0, faces).Count(index => readings[index].Fitted && expected[index] is null);
        double Agreement(Func<double[], bool> answer) => both.Count(index => answer(readings[index].Values!) == answer(expected[index]!)) / (double)both.Length;
        int Positives(Func<double[], bool> answer) => both.Count(index => answer(expected[index]!));
        static bool Closed(double[] values) => Math.Min(values[0], values[1]) >= 50;
        static bool Smiling(double[] values) => values[2] >= 45;
        static bool AtCamera(double[] values) => Look(values) >= 0.6;
        var closed = Agreement(Closed);
        var smiling = Agreement(Smiling);
        var atCamera = Agreement(AtCamera);
        var medians = Enumerable.Range(0, 7).Select(value => Median(both.Select(index => Math.Abs(readings[index].Values![value] - expected[index]![value])))).ToArray();
        output.WriteLine(
                $"Face expressions on {device}: {faces} public faces, {both.Length} read by both, {onlyMediaPipe} only by MediaPipe, {onlyHere} only here; "
                + $"eyes closed {closed:P2} the same ({Positives(Closed)} closed), smiling {smiling:P2} ({Positives(Smiling)}), at the camera {atCamera:P2} ({Positives(AtCamera)}); "
                + $"median differences {string.Join(" ", medians.Select(value => value.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)))}; "
                + $"{watch.Elapsed.TotalMilliseconds / faces:F2} ms per face.");
        Require(both.Length >= 0.99 * expected.Count(value => value is not null), "The pipeline fits at least 99% of the faces MediaPipe fitted.");
        Require(onlyHere <= 0.01 * faces, "The pipeline fits hardly any face MediaPipe did not.");
        Require(closed >= 0.99 && smiling >= 0.99 && atCamera >= 0.99, "Eyes closed, smiling and looking at the camera agree with MediaPipe on at least 99% of the faces.");
        Require(medians.All(value => value <= 0.1), "The readings differ from MediaPipe's by a median of 0.1 points or less.");
        return readings;
    }

    /// <summary>The readings on the graphics adapter differ from the CPU's by at most 0.2 points.</summary>
    private void GraphicsAdapterAgreesWithTheCpu(IReadOnlyList<FaceExpression> cpu, IReadOnlyList<FaceExpression> gpu, string device)
    {
        Require(cpu.Count == gpu.Count, "Both devices read every face.");
        var largest = 0.0;
        var fittedDiffer = 0;
        for (var index = 0; index < cpu.Count; index++)
        {
            if (cpu[index].Fitted != gpu[index].Fitted)
            {
                fittedDiffer++;
                continue;
            }

            if (cpu[index].Values is { } a && gpu[index].Values is { } b)
            {
                largest = Math.Max(largest, Enumerable.Range(0, 7).Max(value => Math.Abs(a[value] - b[value])));
            }
        }

        output.WriteLine($"Face expressions on {device} against the CPU: {fittedDiffer} faces fitted on one only, largest difference {largest:F3} points.");
        Require(fittedDiffer <= cpu.Count / 500, "The devices fit the same faces.");
        Require(largest <= 0.2, "The graphics adapter's readings are within 0.2 points of the CPU's.");
    }

    /// <summary>A model with an operation the translation does not support is refused, not translated around.</summary>
    private static void TranslationRefusesAnOperationItDoesNotKnow(byte[] detector)
    {
        var changed = (byte[])detector.Clone();
        var root = (int)BinaryPrimitives.ReadUInt32LittleEndian(changed);
        var codes = Field(changed, root, 1);
        var vector = codes + (int)BinaryPrimitives.ReadUInt32LittleEndian(changed.AsSpan(codes));
        var code = Enumerable.Range(0, (int)BinaryPrimitives.ReadUInt32LittleEndian(changed.AsSpan(vector)))
                .Select(index => vector + 4 + (index * 4))
                .Select(element => element + (int)BinaryPrimitives.ReadUInt32LittleEndian(changed.AsSpan(element)))
                .First(table => Field(changed, table, 0) > 0 || Field(changed, table, 3) > 0);

        // The operations that code names become SOFTMAX, which the face models never use; older files keep the
        // code in the deprecated byte, newer ones in builtin_code.
        if (Field(changed, code, 0) is var deprecated and > 0)
        {
            changed[deprecated] = 25;
        }

        if (Field(changed, code, 3) is var builtin and > 0)
        {
            BinaryPrimitives.WriteInt32LittleEndian(changed.AsSpan(builtin), 25);
        }

        var refused = RequireThrows<InvalidDataException>(() => TfliteOnnxTranslator.Translate(TfliteModel.Read(changed)), "A model with SOFTMAX must not translate.");
        Require(refused.Message.Contains("25 is not supported", StringComparison.Ordinal), $"The refusal names the operation: {refused.Message}");
    }

    /// <summary>A model whose weights differ translates to another graph, which its pin refuses.</summary>
    private static void TranslationRefusesAGraphOffItsPin(byte[] detector)
    {
        var model = TfliteModel.Read(detector);
        var weights = model.Tensors.Where(tensor => tensor.Data is { Length: > 1024 }).MaxBy(tensor => tensor.Data!.Length)!.Data!;
        var at = detector.AsSpan().IndexOf(weights);
        Require(at > 0, "The weights lie in the model file.");
        Require(FaceLandmarkerModel.TranslatePinned(FaceLandmarkerModel.DetectorEntry, model, FaceLandmarkerModel.DetectorSha256).Length > 0, "The pinned model translates to its pinned graph.");
        var changed = (byte[])detector.Clone();
        changed[at + (weights.Length / 2)] ^= 1;
        var refused = RequireThrows<InvalidDataException>(() => FaceLandmarkerModel.TranslatePinned(FaceLandmarkerModel.DetectorEntry, TfliteModel.Read(changed), FaceLandmarkerModel.DetectorSha256), "A graph off its pin must be refused.");
        Require(refused.Message.Contains("the pinned graph has", StringComparison.Ordinal), $"The refusal names the pin: {refused.Message}");
    }

    /// <summary>The position of a field of a flatbuffer table; 0 when the table does not store it.</summary>
    private static int Field(byte[] buffer, int table, int field)
    {
        var vtable = table - BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(table));
        var slot = 4 + (field * 2);
        if (slot + 2 > BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(vtable)))
        {
            return 0;
        }

        var offset = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(vtable + slot));
        return offset == 0 ? 0 : table + offset;
    }

    /// <summary>How much a face looks at the camera, 0 to 1 (the reading rule the stack covers of Minnex Photos use).</summary>
    private static double Look(double[] values)
    {
        static double Clamp(double value) => Math.Min(1, Math.Max(0, value));
        var head = (1 - Clamp((Math.Abs(values[5]) - 8) / 25)) * (1 - Clamp((Math.Abs(values[6] - 4) - 10) / 25));
        var gaze = 1 - Clamp(Math.Max(Math.Max((Math.Abs(values[3] - 8) - 22) / 35, (-40 - values[4]) / 30), (values[4] - 25) / 30));
        return head * gaze;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length == 0 ? 0 : sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[(sorted.Length / 2) - 1] + sorted[sorted.Length / 2]) / 2;
    }

    /// <summary>The first 16 hex digits of the MD5 of the bytes, as the reference records them.</summary>
    private static string Md5(byte[] bytes) => Convert.ToHexStringLower(MD5.HashData(bytes))[..16];

    internal sealed record ReferenceFace(float[] Box, string CropMd5, string DetectorMd5, string RegionMd5, double[]? MediaPipe);

    internal sealed record ReferencePicture(string Source, int Width, int Height, string RgbMd5, IReadOnlyList<ReferenceFace> Faces);

    internal static IReadOnlyList<ReferencePicture> LoadReference()
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "references", "face-expression-references.json")));
        return document.RootElement.GetProperty("pictures").EnumerateArray().Select(picture => new ReferencePicture(
                picture.GetProperty("source").GetString()!,
                picture.GetProperty("width").GetInt32(),
                picture.GetProperty("height").GetInt32(),
                picture.GetProperty("rgb_md5").GetString()!,
                picture.GetProperty("faces").EnumerateArray().Select(face => new ReferenceFace(
                        face.GetProperty("box").EnumerateArray().Select(value => (float)value.GetDouble()).ToArray(),
                        face.GetProperty("crop_md5").GetString()!,
                        face.GetProperty("detector_md5").GetString()!,
                        face.GetProperty("region_md5").GetString()!,
                        face.GetProperty("mediapipe").ValueKind == JsonValueKind.Null ? null : face.GetProperty("mediapipe").EnumerateArray().Select(value => value.GetDouble()).ToArray())).ToArray())).ToArray();
    }
}
