using System.Diagnostics;
using Minnex.Node.Runtime;
using Xunit.Abstractions;
using static Minnex.Node.Runtime.Tests.ModelTestSupport;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// Many callers at once on the shared model lanes, over pictures of the public scale corpus, against the results of one
/// caller alone: image embeddings, the sensitivity check, faces with their embeddings, face expressions, text reading and
/// text embeddings. Each caller thread asks for its own shuffled rows, in groups of changing size and at changing
/// priorities, so rows of different callers join the same runs of the batchers. Every row must come back to its caller and
/// equal what one caller got for that picture or text, so a row that is lost or goes to the wrong caller fails the test;
/// the rows of one caller differ from each other, so a crossed row cannot pass as its neighbour. On the CPU and on the
/// graphics adapter. Needs <c>MINNEX_PACKS_DIR</c> with the packs and <c>MINNEX_PHOTOS_TESTDATA</c>; without them, the
/// test is skipped.
/// </summary>
[Collection(ModelTestSupport.ModelCollection)]
public sealed class ScaleConcurrencyReferenceTests(ITestOutputHelper output)
{
    /// <summary>The largest difference of a vector value from one caller's result. Runs of other rows change the float rounding, no more.</summary>
    private const double VectorTolerance = 1e-4;

    /// <summary>The largest difference of an expression value, in percent or degrees.</summary>
    private const double ExpressionTolerance = 0.05;

    /// <summary>The smallest largest difference between the vectors of two pictures, so that a crossed row cannot pass.</summary>
    private const double RowsDifferBy = 1e-2;

    private static readonly ModelWorkPriority Alone = ModelWorkPriority.Background("alone", 10);

    /// <summary>A few callers are enough to join their rows in one run; the lanes are not the thing under load here.</summary>
    private static readonly Scale[] Scales = { new("cpu", 48, 4, 12, 6, 4, 2, 12), new("auto", 64, 6, 48, 16, 12, 4, 32) };

    private sealed record Scale(string Device, int Pictures, int Callers, int Images, int Faces, int Readings, int Pages, int Texts);

    private sealed record Picture(string Name, RgbPixels Rgb, FacePicture Face, BgrPixels Bgr);

    private sealed class Lanes
    {
        public required SiglipImageEncoder Images { get; init; }

        public required SensitivityDetector Sensitivity { get; init; }

        public required FaceLaneAnalyzer Faces { get; init; }

        public required FaceExpressionReader Expressions { get; init; }

        public required PpOcrTextReader Text { get; init; }

        public required TextEmbedder Embedder { get; init; }

        public required float[][] ImageInputs { get; init; }

        public required float[][] SensitivityInputs { get; init; }
    }

    private sealed record OneCaller(
            float[][] Images,
            double[] Sensitivity,
            FacePictureFaces[] Faces,
            IReadOnlyList<FaceExpression>[] Expressions,
            TextRecognition[] Text,
            float[][] Embeddings);

    /// <summary>What the callers did: the rows they asked for and got back, the largest differences, and how many of each kind.</summary>
    private sealed class Tally
    {
        private readonly object gate = new();

        public int Rows { get; private set; }

        public double LargestVector { get; private set; }

        public double LargestExpression { get; private set; }

        public void Add(int rows, double vector, double expression = 0)
        {
            lock (gate)
            {
                Rows += rows;
                LargestVector = Math.Max(LargestVector, vector);
                LargestExpression = Math.Max(LargestExpression, expression);
            }
        }
    }

    [ReferenceFact]
    public void ManyCallersOnTheSharedLanesGetWhatOneCallerGets()
    {
        var testData = Environment.GetEnvironmentVariable(ModelReferenceTests.TestDataEnvironmentName)!;
        var registry = new ModelRegistry(PackStoreRoot.Resolve());
        foreach (var id in new[] { ModelCatalog.SiglipBaseId, ModelCatalog.SensitivityDetectorId, ModelCatalog.YunetFaceDetectorId, ModelCatalog.AuraFaceId, ModelCatalog.FaceLandmarkerId, ModelCatalog.TextDetectorId, ModelCatalog.TextLineOrientationId, ModelCatalog.TextRecognizerId, ModelCatalog.E5SmallId })
        {
            Require(registry.Status(id).State != ModelInstallState.NotInstalled, $"{id} must be installed.");
        }

        // The corpus repeats its photos under other item numbers; the last part of a name is the photo.
        var files = Directory.EnumerateFiles(Path.Combine(testData, "corpora", "scale", "photos"), "*.jpg", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal)
                .DistinctBy(path => Path.GetFileNameWithoutExtension(path).Split('-')[^1], StringComparer.Ordinal)
                .ToArray();
        output.WriteLine($"The scale corpus holds {files.Length} different pictures.");
        foreach (var scale in Scales.Where(scale => ReferenceDevices().Contains(scale.Device)))
        {
            var options = ModelRuntimeOptions.FromEnvironment(name => name == ModelDevices.EnvironmentName ? scale.Device : Environment.GetEnvironmentVariable(name));
            using var runtime = new ModelRuntime(options, registry);
            if (scale.Device == "auto" && !runtime.DeviceChoice.Device.IsGpu)
            {
                NoAdapter(output, runtime.DeviceChoice.Note);
                continue;
            }

            Require(files.Length >= scale.Pictures, $"The scale corpus must hold {scale.Pictures} different pictures.");
            var pictures = new Picture[scale.Pictures];
            Parallel.For(0, pictures.Length, index => pictures[index] = new Picture(
                    Path.GetFileName(files[index]),
                    ModelReferenceTests.Decode(files[index]),
                    FaceReferenceTests.Load(files[index]),
                    TextReadingReferenceTests.ReadBgr(files[index])));
            var model = SiglipModel.Load(registry.Verify(ModelCatalog.SiglipBaseId));
            var images = new SiglipImageEncoder(runtime, model);
            var sensitivity = SensitivityDetector.Load(runtime, registry.Verify(ModelCatalog.SensitivityDetectorId));
            using var text = new PpOcrTextReader(runtime, TextReadingModels.Load(registry), Alone);
            var lanes = new Lanes
            {
                Images = images,
                Sensitivity = sensitivity,
                Faces = FaceLaneAnalyzer.Open(runtime, Alone, CancellationToken.None),
                Expressions = new FaceExpressionReader(runtime, FaceLandmarkerModel.Load(runtime, registry.Verify(ModelCatalog.FaceLandmarkerId))),
                Text = text,
                Embedder = new TextEmbedder(runtime),
                ImageInputs = pictures.Select(picture => images.Prepare(picture.Rgb)).ToArray(),
                SensitivityInputs = pictures.Select(picture => sensitivity.Prepare(picture.Rgb)).ToArray(),
            };
            var texts = Enumerable.Range(0, scale.Pictures).Select(Sentence).ToArray();

            var watch = Stopwatch.StartNew();
            var alone = AloneOnTheLanes(lanes, pictures, texts);
            var aloneTime = watch.Elapsed;
            RowsDiffer(alone, pictures);

            var tallies = Enumerable.Range(0, 6).Select(_ => new Tally()).ToArray();
            watch.Restart();
            var callers = Enumerable.Range(0, scale.Callers)
                    .Select(caller => Task.Factory.StartNew(() => Caller(caller, scale, lanes, pictures, texts, alone, tallies), TaskCreationOptions.LongRunning))
                    .ToArray();
            Task.WaitAll(callers);
            var device = runtime.DeviceChoice.Device.Key;
            output.WriteLine($"{scale.Callers} callers on {device} over {scale.Pictures} pictures in {watch.Elapsed.TotalSeconds:F1} s (one caller alone {aloneTime.TotalSeconds:F1} s): "
                    + $"{tallies[0].Rows} image rows, largest difference {tallies[0].LargestVector:E2}; {tallies[1].Rows} sensitivity rows, {tallies[1].LargestVector:E2}; "
                    + $"{tallies[2].Rows} pictures of faces, {tallies[2].LargestVector:E2}; {tallies[3].Rows} faces read, {tallies[3].LargestExpression:F4} points; "
                    + $"{tallies[4].Rows} pictures of text the same; {tallies[5].Rows} text rows, {tallies[5].LargestVector:E2}.");
            Require(tallies[0].Rows == scale.Callers * scale.Images, "Every image row came back.");
            Require(tallies[1].Rows == scale.Callers * scale.Readings, "Every sensitivity row came back.");
            Require(tallies[2].Rows == scale.Callers * scale.Faces, "Every picture of faces came back.");
            Require(tallies[3].Rows >= scale.Callers * scale.Faces, "Every picture of faces must have its faces read.");
            Require(tallies[4].Rows == scale.Callers * scale.Pages, "Every picture of text came back.");
            Require(tallies[5].Rows == scale.Callers * scale.Texts, "Every text row came back.");
            if (runtime.DeviceChoice.Device.IsGpu)
            {
                var fallbacks = runtime.Status().CpuFallbacks;
                Require(fallbacks.Count == 0, $"Every model must stay on {runtime.DeviceChoice.Device.Name}; on the CPU: {string.Join("; ", fallbacks.Select(entry => $"{Path.GetFileName(entry.Key)}: {entry.Value}"))}.");
            }
        }
    }

    /// <summary>One caller at a time, a picture or a group after the other.</summary>
    private static OneCaller AloneOnTheLanes(Lanes lanes, Picture[] pictures, string[] texts)
    {
        var images = lanes.Images.EmbedAsync(lanes.ImageInputs, Alone).GetAwaiter().GetResult();
        var sensitivity = lanes.Sensitivity.ReadAsync(lanes.SensitivityInputs, Alone).GetAwaiter().GetResult();
        var faces = pictures.Select(picture => lanes.Faces.Analyze(picture.Face, 1, CancellationToken.None)).ToArray();
        var expressions = pictures.Select((picture, index) => lanes.Expressions.Read(picture.Face, ReadableBoxes(faces[index]), Alone, CancellationToken.None)).ToArray();
        var text = pictures.Select(picture => lanes.Text.Recognize(picture.Bgr, CancellationToken.None)).ToArray();
        var embeddings = lanes.Embedder.EmbedAsync(texts, TextEmbeddingType.Passage, Alone).GetAwaiter().GetResult();
        return new OneCaller(images, sensitivity, faces, expressions, text, embeddings);
    }

    /// <summary>The check sees a crossed row only when two rows differ, so no two neighbouring rows may be nearly the same.</summary>
    private void RowsDiffer(OneCaller alone, Picture[] pictures)
    {
        static double Largest(float[] a, float[] b) => a.Zip(b, (x, y) => Math.Abs((double)x - y)).Max();
        for (var index = 1; index < pictures.Length; index++)
        {
            Require(Largest(alone.Images[index], alone.Images[index - 1]) >= RowsDifferBy, $"{pictures[index].Name} and {pictures[index - 1].Name} must have different embeddings.");
            Require(Largest(alone.Embeddings[index], alone.Embeddings[index - 1]) >= RowsDifferBy, "Two sentences must have different embeddings.");
        }

        var faces = alone.Faces.Sum(picture => picture.Faces.Count);
        var read = alone.Expressions.Sum(picture => picture.Count(expression => expression.Fitted));
        var lines = alone.Text.Sum(picture => picture.Lines.Count);
        output.WriteLine($"One caller: {pictures.Length} pictures, {faces} faces, {read} fitted faces, {lines} lines of text.");
        Require(faces > 0 && read > 0 && lines > 0, "The pictures must hold faces and text, or the callers check nothing.");
    }

    /// <summary>Asks for rows of every kind in turn, in groups of changing size, each kind at its own priority, until the caller's share of each is done.</summary>
    private static void Caller(int caller, Scale scale, Lanes lanes, Picture[] pictures, string[] texts, OneCaller alone, Tally[] tallies)
    {
        var random = new Random(1000 + caller);
        var priority = ModelWorkPriority.Background($"caller_{caller % 3}", 10 + (caller % 3));
        int[] Shuffled(int count) => Enumerable.Range(0, pictures.Length).OrderBy(_ => random.Next()).Take(count).ToArray();
        var imageRows = new Queue<int>(Shuffled(scale.Images));
        var sensitivityRows = new Queue<int>(Shuffled(scale.Readings));

        // Few pictures of the corpus hold a face large enough to read, so the callers ask for those, more than once.
        var readable = Enumerable.Range(0, pictures.Length).Where(index => alone.Expressions[index].Count > 0).ToArray();
        var faceRows = new Queue<int>(Enumerable.Range(0, scale.Faces).Select(_ => readable[random.Next(readable.Length)]));
        var pageRows = new Queue<int>(Shuffled(scale.Pages));
        var textRows = new Queue<int>(Shuffled(scale.Texts));
        int[] Next(Queue<int> rows, int most)
        {
            var group = new List<int>();
            var size = random.Next(1, most + 1);
            while (group.Count < size && rows.TryDequeue(out var row))
            {
                group.Add(row);
            }

            return group.ToArray();
        }

        while (imageRows.Count + sensitivityRows.Count + faceRows.Count + pageRows.Count + textRows.Count > 0)
        {
            if (Next(imageRows, 24) is { Length: > 0 } images)
            {
                var result = lanes.Images.EmbedAsync(images.Select(index => lanes.ImageInputs[index]).ToArray(), priority).GetAwaiter().GetResult();
                tallies[0].Add(images.Length, Compare(result, images, alone.Images, "image"));
            }

            if (Next(sensitivityRows, 8) is { Length: > 0 } readings)
            {
                var result = lanes.Sensitivity.ReadAsync(readings.Select(index => lanes.SensitivityInputs[index]).ToArray(), priority).GetAwaiter().GetResult();
                Require(result.Length == readings.Length, "Every sensitivity row must come back.");
                var largest = readings.Select((index, row) => Math.Abs(result[row] - alone.Sensitivity[index])).Max();
                Require(largest <= VectorTolerance, $"A sensitivity score differs from one caller's by {largest:E2}.");
                tallies[1].Add(readings.Length, largest);
            }

            if (Next(faceRows, 2) is { Length: > 0 } faces)
            {
                foreach (var index in faces)
                {
                    var found = lanes.Faces.Analyze(pictures[index].Face, 1, CancellationToken.None);
                    var expected = alone.Faces[index];
                    Require(found.Faces.Count == expected.Faces.Count, $"{pictures[index].Name} must have the {expected.Faces.Count} faces one caller found; got {found.Faces.Count}.");
                    var largest = 0.0;
                    for (var face = 0; face < found.Faces.Count; face++)
                    {
                        Require(found.Faces[face].Box == expected.Faces[face].Box, $"A face box of {pictures[index].Name} must equal one caller's.");
                        var difference = found.Faces[face].Embedding.Zip(expected.Faces[face].Embedding, (a, b) => Math.Abs((double)a - b)).Max();
                        Require(difference <= VectorTolerance, $"A face embedding of {pictures[index].Name} differs from one caller's by {difference:E2}.");
                        largest = Math.Max(largest, difference);
                    }

                    tallies[2].Add(1, largest);
                    var read = lanes.Expressions.Read(pictures[index].Face, ReadableBoxes(found), priority, CancellationToken.None);
                    tallies[3].Add(read.Count, 0, CompareExpressions(read, alone.Expressions[index], pictures[index].Name));
                }
            }

            if (Next(pageRows, 2) is { Length: > 0 } pages)
            {
                foreach (var index in pages)
                {
                    var recognition = lanes.Text.Recognize(pictures[index].Bgr, CancellationToken.None);
                    Require(recognition.Lines.SequenceEqual(alone.Text[index].Lines), $"The text of {pictures[index].Name} must equal one caller's.");
                    tallies[4].Add(1, 0);
                }
            }

            if (Next(textRows, 24) is { Length: > 0 } sentences)
            {
                var result = lanes.Embedder.EmbedAsync(sentences.Select(index => texts[index]).ToArray(), TextEmbeddingType.Passage, sentences.Length == 1 ? ModelWorkPriority.Interactive("search") : priority).GetAwaiter().GetResult();
                tallies[5].Add(sentences.Length, Compare(result, sentences, alone.Embeddings, "text"));
            }
        }
    }

    private static double Compare(float[][] result, int[] rows, float[][] alone, string kind)
    {
        Require(result.Length == rows.Length, $"Every {kind} row must come back: {result.Length} of {rows.Length}.");
        var largest = 0.0;
        for (var row = 0; row < rows.Length; row++)
        {
            largest = Math.Max(largest, result[row].Zip(alone[rows[row]], (a, b) => Math.Abs((double)a - b)).Max());
        }

        Require(largest <= VectorTolerance, $"A {kind} row differs from one caller's by {largest:E2}.");
        return largest;
    }

    private static double CompareExpressions(IReadOnlyList<FaceExpression> read, IReadOnlyList<FaceExpression> alone, string picture)
    {
        Require(read.Count == alone.Count, $"Every readable face of {picture} must be read.");
        var largest = 0.0;
        for (var face = 0; face < read.Count; face++)
        {
            Require(read[face].Fitted == alone[face].Fitted, $"A face of {picture} must be fitted as one caller's.");
            if (read[face].Values is { } values && alone[face].Values is { } expected)
            {
                largest = Math.Max(largest, values.Zip(expected, (a, b) => Math.Abs(a - b)).Max());
            }
        }

        Require(largest <= ExpressionTolerance, $"A face expression of {picture} differs from one caller's by {largest:F4} points.");
        return largest;
    }

    private static IReadOnlyList<FaceBox> ReadableBoxes(FacePictureFaces faces) =>
            faces.Faces.Where(face => FaceAttributeReader.IsReadable(face, 1)).Select(face => face.Box).ToList();

    /// <summary>A text of its own for each row, of several lengths, so that groups pad to different lengths.</summary>
    private static string Sentence(int index)
    {
        var words = new[] { "fjord", "harbour", "market", "bridge", "garden", "mountain", "station", "library" };
        var repeated = string.Join(' ', Enumerable.Range(0, 1 + (index % 5)).Select(word => words[(index + word) % words.Length]));
        return $"Note {index}: the walk past the {repeated} took {index + 3} minutes.";
    }
}
