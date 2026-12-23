using System.Security.Cryptography;
using System.Text.Json;
using Minnex.Node.Runtime;
using NetVips;
using Xunit.Abstractions;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// The installed face models (YuNet and AuraFace) against the independent reference implementation of Minnex Photos
/// (OpenCV and ONNX Runtime on the CPU) on 18 public corpus pictures: the same faces, boxes, landmarks, scores, sizes,
/// sharpness and yaw, and embeddings with a cosine of at least 0.999, through <see cref="FaceAnalyzer"/> on the CPU and
/// <see cref="FaceLaneAnalyzer"/> on the graphics adapter; a batch embeds like single faces; and on labelled public
/// faces (LFW) the embeddings tell people apart. Needs <c>MINNEX_PACKS_DIR</c> with the face packs and
/// <c>MINNEX_PHOTOS_TESTDATA</c>; without them, the test is skipped.
/// </summary>
[Collection(ModelTestSupport.ModelCollection)]
public sealed class FaceReferenceTests(ITestOutputHelper output)
{
    [ReferenceFact]
    public void InstalledFaceModelsMatchTheReferenceImplementation()
    {
        var testData = Environment.GetEnvironmentVariable(ModelReferenceTests.TestDataEnvironmentName)!;

        var registry = new ModelRegistry(PackStoreRoot.Resolve());
        var detectorModel = registry.Verify(ModelCatalog.YunetFaceDetectorId);
        var recognizerModel = registry.Verify(ModelCatalog.AuraFaceId);
        var reference = LoadReference(testData);

        using var detector = new FaceDetector(detectorModel);
        using var embedder = new FaceEmbedder(recognizerModel);
        var analyzer = new FaceAnalyzer(detector, embedder);
        // The CPU gives the reference's landmarks to the last digit, so sharpness differs only by rounding.
        Matches(reference, picture => analyzer.Analyze(picture.Picture, picture.PixelScale), "the CPU", _ => 0.5 + 1e-6);
        ConcurrentAnalysisGivesTheSameFaces(analyzer, reference);
        BatchesEmbedLikeSingleFaces(embedder, reference);
        EmbeddingsTellPeopleApart(testData, analyzer);

        if (!ModelTestSupport.ReferenceDevices().Contains("auto"))
        {
            output.WriteLine("The graphics adapter was left out of this run.");
            return;
        }

        using var runtime = new ModelRuntime(ModelRuntimeOptions.FromEnvironment(name => name == ModelDevices.EnvironmentName ? "auto" : Environment.GetEnvironmentVariable(name)), registry);
        if (!runtime.DeviceChoice.Device.IsGpu)
        {
            ModelTestSupport.NoAdapter(output, runtime.DeviceChoice.Note);
            return;
        }

        var lane = new FaceLaneAnalyzer(runtime, detectorModel, recognizerModel, ModelWorkPriority.Background("detect_faces", 14));
        // The graphics adapter's landmarks differ in the fifth digit, which moves the crop's sampling a little.
        Matches(reference, picture => lane.Analyze(picture.Picture, picture.PixelScale, CancellationToken.None), $"{runtime.DeviceChoice.Device.Kind} on {runtime.DeviceChoice.Device.Name}", expected => 1 + (0.02 * expected));
        var fallbacks = runtime.Status().CpuFallbacks;
        ModelTestSupport.Require(fallbacks.Count == 0, $"The face models must pass their check on {runtime.DeviceChoice.Device.Name}; on the CPU: {string.Join("; ", fallbacks.Select(entry => $"{Path.GetFileName(entry.Key)}: {entry.Value}"))}.");
    }

    /// <summary>Decodes a picture as Minnex Photos does for faces: turned upright, sRGB, alpha on black, 8-bit RGB.</summary>
    internal static FacePicture Decode(Image source)
    {
        using var oriented = source.Autorot();
        using var srgb = oriented.Interpretation == Enums.Interpretation.Srgb ? oriented.Copy() : oriented.Colourspace(Enums.Interpretation.Srgb);
        using var opaque = srgb.HasAlpha() ? srgb.Flatten(background: new[] { 0d, 0d, 0d }) : srgb.Copy();
        using var bands = opaque.Bands switch
        {
            3 => opaque.Copy(),
            > 3 => opaque.ExtractBand(0, n: 3),
            _ => opaque.Bandjoin(opaque, opaque),
        };
        using var bytes = bands.Cast(Enums.BandFormat.Uchar);
        return new FacePicture(bytes.Width, bytes.Height, bytes.WriteToMemory<byte>());
    }

    internal static FacePicture Load(string path)
    {
        using var source = Image.NewFromFile(path);
        return Decode(source);
    }

    /// <summary>The large tier as the Photos thumbnail stage stores it: Lanczos3 to 1024 px, JPEG quality 88, decoded.</summary>
    private static FacePicture LargeTier(string path)
    {
        using var original = Image.NewFromFile(path);
        using var upright = original.Autorot();
        var scale = 1024 / (double)Math.Max(upright.Width, upright.Height);
        var width = (int)Math.Round(upright.Width * scale);
        var height = (int)Math.Round(upright.Height * scale);
        using var resized = upright.Resize(width / (double)upright.Width, kernel: Enums.Kernel.Lanczos3, vscale: height / (double)upright.Height);
        using var decoded = Image.NewFromBuffer(resized.JpegsaveBuffer(q: 88, interlace: false, keep: Enums.ForeignKeep.None));
        return Decode(decoded);
    }

    private void Matches(IReadOnlyList<ReferencePicture> reference, Func<ReferencePicture, FacePictureFaces> analyze, string execution, Func<double, double> sharpnessTolerance)
    {
        var faces = 0;
        var lowest = 1.0;
        foreach (var picture in reference)
        {
            var result = analyze(picture);
            ModelTestSupport.Require(result.Faces.Count == picture.Faces.Count, $"{execution}: {picture.Source} must have {picture.Faces.Count} faces like the reference; got {result.Faces.Count}.");
            for (var index = 0; index < picture.Faces.Count; index++)
            {
                var expected = picture.Faces[index];
                var actual = result.Faces[index];
                var width = picture.Picture.Width;
                var height = picture.Picture.Height;
                var context = $"{execution}: face {index} of {picture.Source}";
                ModelTestSupport.Require(Close((actual.Box.CenterX - (actual.Box.Width / 2)) * width, expected.Rect[0], 0.05)
                        && Close((actual.Box.CenterY - (actual.Box.Height / 2)) * height, expected.Rect[1], 0.05)
                        && Close(actual.Box.Width * width, expected.Rect[2], 0.05)
                        && Close(actual.Box.Height * height, expected.Rect[3], 0.05), $"{context}: the box must equal the reference.");
                for (var k = 0; k < 10; k++)
                {
                    ModelTestSupport.Require(Close(actual.Landmarks[k] * (k % 2 == 0 ? width : height), expected.Landmarks[k], 0.05), $"{context}: landmark {k} must equal the reference.");
                }

                ModelTestSupport.Require(Close(actual.Score, expected.Score, 1e-4), $"{context}: the score must equal the reference.");
                ModelTestSupport.Require(actual.Px == expected.Px, $"{context}: px must equal the reference.");
                ModelTestSupport.Require(Math.Abs(actual.Sharpness - expected.Sharpness) <= sharpnessTolerance(expected.Sharpness), $"{context}: sharpness {actual.Sharpness} must equal the reference {expected.Sharpness}.");
                ModelTestSupport.Require(Close(actual.Yaw, expected.Yaw, 1e-4), $"{context}: yaw must equal the reference.");
                var cosine = FaceEmbedder.Cosine(actual.StoredEmbedding(), expected.Embedding);
                lowest = Math.Min(lowest, cosine);
                ModelTestSupport.Require(cosine >= 0.999, $"{context}: the embedding's cosine to the reference is {cosine:F5}.");
                faces++;
            }
        }

        output.WriteLine($"Faces on {execution}: {reference.Count} pictures, {faces} faces as the reference, lowest embedding cosine {lowest:F5}.");
    }

    private static void ConcurrentAnalysisGivesTheSameFaces(FaceAnalyzer analyzer, IReadOnlyList<ReferencePicture> reference)
    {
        var sequential = reference.Select(picture => analyzer.Analyze(picture.Picture, picture.PixelScale)).ToArray();
        var concurrent = new FacePictureFaces[reference.Count];
        Parallel.For(0, reference.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, index =>
                concurrent[index] = analyzer.Analyze(reference[index].Picture, reference[index].PixelScale));
        for (var index = 0; index < reference.Count; index++)
        {
            ModelTestSupport.Require(sequential[index].Faces.Count == concurrent[index].Faces.Count, "Concurrent analysis must find the same faces.");
            for (var face = 0; face < sequential[index].Faces.Count; face++)
            {
                ModelTestSupport.Require(sequential[index].Faces[face].Box == concurrent[index].Faces[face].Box
                        && sequential[index].Faces[face].StoredEmbedding().SequenceEqual(concurrent[index].Faces[face].StoredEmbedding()), "Concurrent analysis must give the same boxes and embeddings.");
            }
        }
    }

    private void BatchesEmbedLikeSingleFaces(FaceEmbedder embedder, IReadOnlyList<ReferencePicture> reference)
    {
        var picture = reference.OrderByDescending(entry => entry.Faces.Count).First();
        var crops = picture.Faces.Select(face => FaceAlignment.Warp(picture.Picture, FaceAlignment.EstimateSimilarity(face.Landmarks))).ToList();
        ModelTestSupport.Require(crops.Count > FaceEmbedder.BatchSize, "The batch check needs more faces than one batch.");
        var batched = embedder.Embed(crops);
        for (var index = 0; index < crops.Count; index++)
        {
            var single = embedder.Embed(new[] { crops[index] })[0];
            ModelTestSupport.Require(System.Numerics.Tensors.TensorPrimitives.CosineSimilarity(single, batched[index]) > 0.99999f, "A face embedded in a batch must equal the same face embedded alone.");
        }

        output.WriteLine($"Batch of {crops.Count} faces embeds like single faces.");
    }

    /// <summary>Labelled public faces (LFW): up to three pictures each of the first 40 people with two or more.</summary>
    private void EmbeddingsTellPeopleApart(string testData, FaceAnalyzer analyzer)
    {
        var root = Path.Combine(testData, "corpora", "faces", "photos", "lfw");
        var people = Directory.GetDirectories(root)
                .OrderBy(path => path, StringComparer.Ordinal)
                .Select(path => Directory.GetFiles(path, "*.jpg").OrderBy(file => file, StringComparer.Ordinal).Take(3).ToArray())
                .Where(files => files.Length >= 2)
                .Take(40)
                .ToList();
        ModelTestSupport.Require(people.Count == 40, "The faces corpus must hold 40 people with two or more pictures.");
        var embeddings = new List<(int Person, sbyte[] Embedding)>();
        for (var person = 0; person < people.Count; person++)
        {
            foreach (var file in people[person])
            {
                var faces = analyzer.Analyze(Load(file), 1).Faces;
                // The labelled person is the face nearest the picture's centre.
                var face = faces.OrderBy(face => Math.Pow(face.Box.CenterX - 0.5, 2) + Math.Pow(face.Box.CenterY - 0.5, 2)).FirstOrDefault();
                ModelTestSupport.Require(face is not null, $"A face must be found in {Path.GetFileName(file)}.");
                embeddings.Add((person, face!.StoredEmbedding()));
            }
        }

        int same = 0, sameRight = 0, different = 0, differentRight = 0;
        for (var a = 0; a < embeddings.Count; a++)
        {
            for (var b = a + 1; b < embeddings.Count; b++)
            {
                var cosine = FaceEmbedder.Cosine(embeddings[a].Embedding, embeddings[b].Embedding);
                if (embeddings[a].Person == embeddings[b].Person)
                {
                    same++;
                    sameRight += cosine >= 0.4 ? 1 : 0;
                }
                else
                {
                    different++;
                    differentRight += cosine < 0.4 ? 1 : 0;
                }
            }
        }

        output.WriteLine($"LFW, {embeddings.Count} pictures of 40 people, at similarity 0.40: {sameRight} of {same} same-person pairs and {differentRight} of {different} different-person pairs right.");
        ModelTestSupport.Require(sameRight >= same * 0.95, "At least 95% of same-person pairs must reach similarity 0.40.");
        ModelTestSupport.Require(differentRight >= different * 0.999, "At least 99.9% of different-person pairs must stay under similarity 0.40.");
    }

    private static bool Close(double actual, double expected, double tolerance) => Math.Abs(actual - expected) <= tolerance;

    private sealed record ReferenceFace(float[] Rect, float[] Landmarks, double Score, int Px, double Sharpness, double Yaw, sbyte[] Embedding);

    private sealed record ReferencePicture(string Source, FacePicture Picture, double PixelScale, IReadOnlyList<ReferenceFace> Faces);

    private static List<ReferencePicture> LoadReference(string testData)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "references", "face-references.json")));
        var pictures = new List<ReferencePicture>();
        foreach (var entry in document.RootElement.GetProperty("pictures").EnumerateArray())
        {
            var source = entry.GetProperty("source").GetString()!;
            var path = Path.Combine(testData, "corpora", source);
            var picture = entry.GetProperty("tier").ValueKind == JsonValueKind.String ? LargeTier(path) : Load(path);
            ModelTestSupport.Require(Convert.ToHexStringLower(MD5.HashData(picture.Rgb)) == entry.GetProperty("rgb_md5").GetString(), $"{source} must decode to the reference's pixels.");
            var minimumSide = entry.GetProperty("minimum_side").GetDouble();
            var faces = entry.GetProperty("faces").EnumerateArray().Select(face => new ReferenceFace(
                    face.GetProperty("rect").EnumerateArray().Select(value => value.GetSingle()).ToArray(),
                    face.GetProperty("landmarks").EnumerateArray().Select(value => value.GetSingle()).ToArray(),
                    face.GetProperty("score").GetDouble(),
                    face.GetProperty("px").GetInt32(),
                    face.GetProperty("sharpness").GetDouble(),
                    face.GetProperty("yaw").GetDouble(),
                    Convert.FromBase64String(face.GetProperty("embedding").GetString()!).Select(value => unchecked((sbyte)value)).ToArray())).ToList();
            pictures.Add(new ReferencePicture(source, picture, minimumSide / new FaceDetectionOptions().MinimumSidePixels, faces));
        }

        return pictures;
    }
}
