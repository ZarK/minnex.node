using System.Diagnostics;
using Minnex.Node.Runtime;
using NetVips;
using Xunit.Abstractions;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// The installed animal models (YOLOX-S and DINOv2 small) on pictures of known pets: a folder named by
/// <c>MINNEX_PETS_TESTDATA</c> laid out as <c>&lt;folder&gt;/&lt;individual&gt;/*.jpg</c>, where the name of an individual
/// starts with its species (<c>cat-</c> or <c>dog-</c>). Each picture goes through <see cref="AnimalLaneAnalyzer"/> on the
/// CPU; the report gives, for each individual, the share of its pictures in which an animal of its species was found,
/// and for each species the cosines of the embeddings of the strongest animal of each picture: the same individual
/// against different individuals (mean, 5th and 95th percentile), the share of animals whose nearest neighbour is
/// the same individual, and the threshold that best separates the two with its precision and recall. The time per
/// picture for the detector and per crop for the embedder is measured on each model's own CPU session. Needs
/// <c>MINNEX_PACKS_DIR</c> with the two packs and the folder; without them the test is skipped.
/// </summary>
[Collection(ModelTestSupport.ModelCollection)]
public sealed class AnimalReferenceTests(ITestOutputHelper output)
{
    public const string TestDataEnvironmentName = "MINNEX_PETS_TESTDATA";

    /// <summary>The detection picture is the original shrunk to at most this long edge, as the Photos tiers are.</summary>
    private const int LongEdge = 1280;
    private const int TimedPictures = 12;
    private static readonly ModelWorkPriority Stage = ModelWorkPriority.Background("detect_animals", 15);

    [PetsFact]
    public void InstalledAnimalModelsFindAndTellAnimalsApart()
    {
        var folder = Environment.GetEnvironmentVariable(TestDataEnvironmentName)!;
        var registry = new ModelRegistry(PackStoreRoot.Resolve());
        var missing = new[] { ModelCatalog.YoloxAnimalDetectorId, ModelCatalog.Dinov2SmallId }
                .Where(id => registry.Status(id).State == ModelInstallState.NotInstalled).ToArray();
        if (missing.Length > 0)
        {
            output.WriteLine($"Not run: {string.Join(", ", missing)} not installed in {PackStoreRoot.Resolve()}.");
            return;
        }

        var individuals = Load(folder);
        output.WriteLine($"Animal corpus: {individuals.Sum(individual => individual.Pictures.Count)} pictures of {individuals.Count} individuals in {folder}.");
        if (individuals.Count == 0)
        {
            output.WriteLine("Not run: the folder has no individuals.");
            return;
        }

        using var runtime = new ModelRuntime(ModelRuntimeOptions.FromEnvironment(name => name == ModelDevices.EnvironmentName ? "cpu" : Environment.GetEnvironmentVariable(name)), registry);
        var analyzer = AnimalLaneAnalyzer.Open(runtime);
        var crops = new List<Crop>();
        foreach (var individual in individuals)
        {
            var found = 0;
            foreach (var picture in individual.Pictures)
            {
                var animals = analyzer.Analyze(picture.Pixels, Stage, CancellationToken.None).Animals;
                ModelTestSupport.Require(animals.All(animal => animal.Embedding.Length == AnimalEmbedder.Dimensions && Math.Abs(animal.Embedding.Sum(value => (double)value * value) - 1) < 1e-4), $"{picture.Name}: every embedding has 384 values of unit length.");
                ModelTestSupport.Require(animals.Zip(animals.Skip(1)).All(pair => pair.First.Score >= pair.Second.Score), $"{picture.Name}: animals come strongest first.");
                var own = animals.FirstOrDefault(animal => animal.Species == individual.Species);
                if (own is not null)
                {
                    found++;
                    crops.Add(new Crop(individual, picture.Name, own.Embedding));
                }
            }

            individual.Found = found;
            output.WriteLine($"{individual.Name}: {found} of {individual.Pictures.Count} pictures with a {individual.Species.ToString().ToLowerInvariant()} found ({100.0 * found / individual.Pictures.Count:F0}%).");
        }

        var rate = individuals.Sum(individual => individual.Found) / (double)individuals.Sum(individual => individual.Pictures.Count);
        output.WriteLine($"Detection rate over all pictures: {100 * rate:F1}%.");
        ModelTestSupport.Require(rate >= DetectionRateFloor, $"The detection rate {rate:P1} must be at least {DetectionRateFloor:P0}.");

        foreach (var species in Enum.GetValues<AnimalSpecies>())
        {
            Report(species, crops.Where(crop => crop.Individual.Species == species).ToList());
        }

        Time(registry, individuals);
    }

    /// <summary>The floor of the share of pictures in which the animal of the picture's individual is found.</summary>
    private const double DetectionRateFloor = 0.7;

    private void Report(AnimalSpecies species, List<Crop> crops)
    {
        var name = species.ToString().ToLowerInvariant();
        var individuals = crops.Select(crop => crop.Individual).Distinct().Count();
        if (individuals < 2 || crops.Count < 4)
        {
            output.WriteLine($"{name}: {crops.Count} crops of {individuals} individuals; too few to compare.");
            return;
        }

        var same = new List<double>();
        var different = new List<double>();
        for (var a = 0; a < crops.Count; a++)
        {
            for (var b = a + 1; b < crops.Count; b++)
            {
                (crops[a].Individual == crops[b].Individual ? same : different).Add(Dot(crops[a].Embedding, crops[b].Embedding));
            }
        }

        var nearest = 0;
        var asked = 0;
        for (var a = 0; a < crops.Count; a++)
        {
            if (crops.Count(crop => crop.Individual == crops[a].Individual) < 2)
            {
                continue;
            }

            var best = -2.0;
            Crop? match = null;
            for (var b = 0; b < crops.Count; b++)
            {
                if (a != b && Dot(crops[a].Embedding, crops[b].Embedding) is var cosine && cosine > best)
                {
                    best = cosine;
                    match = crops[b];
                }
            }

            asked++;
            nearest += match!.Individual == crops[a].Individual ? 1 : 0;
        }

        var (threshold, precision, recall) = BestThreshold(same, different);
        var accuracy = asked == 0 ? 0 : nearest / (double)asked;
        output.WriteLine($"{name}: {crops.Count} crops of {individuals} individuals, {same.Count} same pairs, {different.Count} different pairs.");
        output.WriteLine($"{name} cosine, same individual: mean {same.Average():F3}, p5 {Percentile(same, 5):F3}, p95 {Percentile(same, 95):F3}.");
        output.WriteLine($"{name} cosine, different individuals: mean {different.Average():F3}, p5 {Percentile(different, 5):F3}, p95 {Percentile(different, 95):F3}.");
        output.WriteLine($"{name} nearest neighbour (leave one out): {nearest} of {asked} crops have their own individual first ({100 * accuracy:F1}%).");
        output.WriteLine($"{name} best threshold {threshold:F3}: precision {100 * precision:F1}%, recall {100 * recall:F1}%.");
        ModelTestSupport.Require(same.Average() > different.Average(), $"{name}: the same individual must be closer on average than different ones.");
        ModelTestSupport.Require(accuracy >= NearestNeighbourFloor, $"{name}: nearest neighbour accuracy {accuracy:P1} must be at least {NearestNeighbourFloor:P0}.");
    }

    /// <summary>The floor of the share of crops whose nearest other crop is of the same individual; chance is far lower.</summary>
    private const double NearestNeighbourFloor = 0.85;

    /// <summary>The threshold on the cosine at which the F1 score of calling a pair "the same individual" is highest.</summary>
    private static (double Threshold, double Precision, double Recall) BestThreshold(List<double> same, List<double> different)
    {
        var best = (Threshold: 0.0, Precision: 0.0, Recall: 0.0, F1: -1.0);
        foreach (var threshold in same.Concat(different).Distinct().Order())
        {
            var truePositives = same.Count(cosine => cosine >= threshold);
            var falsePositives = different.Count(cosine => cosine >= threshold);
            var precision = truePositives + falsePositives == 0 ? 0 : truePositives / (double)(truePositives + falsePositives);
            var recall = truePositives / (double)same.Count;
            var f1 = precision + recall == 0 ? 0 : 2 * precision * recall / (precision + recall);
            if (f1 > best.F1)
            {
                best = (threshold, precision, recall, f1);
            }
        }

        return (best.Threshold, best.Precision, best.Recall);
    }

    /// <summary>The time of the detector per picture and of the embedder per crop, each on its own CPU session.</summary>
    private void Time(ModelRegistry registry, List<Individual> individuals)
    {
        using var detector = new AnimalDetector(registry.Verify(ModelCatalog.YoloxAnimalDetectorId));
        using var embedder = new AnimalEmbedder(registry.Verify(ModelCatalog.Dinov2SmallId));
        var pictures = individuals.SelectMany(individual => individual.Pictures).Take(TimedPictures).ToList();
        var boxes = new List<(RgbPixels Pixels, AnimalBox Box)>();
        var detect = new List<double>();
        var embed = new List<double>();
        detector.Detect(pictures[0].Pixels);
        foreach (var picture in pictures)
        {
            var clock = Stopwatch.StartNew();
            var animals = detector.Detect(picture.Pixels);
            detect.Add(clock.Elapsed.TotalMilliseconds);
            boxes.AddRange(animals.Select(animal => (picture.Pixels, animal.Box)));
        }

        if (boxes.Count > 0)
        {
            embedder.Embed(boxes[0].Pixels, [boxes[0].Box]);
        }

        foreach (var (pixels, box) in boxes)
        {
            var clock = Stopwatch.StartNew();
            embedder.Embed(pixels, [box]);
            embed.Add(clock.Elapsed.TotalMilliseconds);
        }

        output.WriteLine($"CPU time: detector {Median(detect):F0} ms a picture ({detect.Count} pictures), embedder {(embed.Count == 0 ? 0 : Median(embed)):F0} ms a crop ({embed.Count} crops), {Environment.ProcessorCount} logical processors.");
    }

    private static double Dot(float[] a, float[] b)
    {
        double sum = 0;
        for (var index = 0; index < a.Length; index++)
        {
            sum += (double)a[index] * b[index];
        }

        return sum;
    }

    private static double Median(List<double> values) => Percentile(values, 50);

    /// <summary>The value at a percentile, by linear interpolation between the ranked values.</summary>
    private static double Percentile(List<double> values, double percent)
    {
        var ordered = values.Order().ToArray();
        var position = (ordered.Length - 1) * percent / 100;
        var lower = (int)Math.Floor(position);
        var upper = (int)Math.Ceiling(position);
        return ordered[lower] + ((ordered[upper] - ordered[lower]) * (position - lower));
    }

    private static List<Individual> Load(string folder)
    {
        var individuals = new List<Individual>();
        foreach (var directory in Directory.GetDirectories(folder).Order(StringComparer.Ordinal))
        {
            var name = Path.GetFileName(directory);
            AnimalSpecies? species = name.StartsWith("cat-", StringComparison.Ordinal) ? AnimalSpecies.Cat
                    : name.StartsWith("dog-", StringComparison.Ordinal) ? AnimalSpecies.Dog
                    : null;
            var files = Directory.GetFiles(directory).Where(file => Path.GetExtension(file).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png").Order(StringComparer.Ordinal).ToList();
            if (species is null || files.Count == 0)
            {
                continue;
            }

            individuals.Add(new Individual(name, species.Value, files.Select(file => new Picture($"{name}/{Path.GetFileName(file)}", Decode(file))).ToList()));
        }

        return individuals;
    }

    /// <summary>Decodes a picture upright, in sRGB, shrunk to at most <see cref="LongEdge"/> px on its long edge.</summary>
    private static RgbPixels Decode(string path)
    {
        using var source = Image.Thumbnail(path, LongEdge, size: Enums.Size.Down);
        var picture = FaceReferenceTests.Decode(source);
        return new RgbPixels(picture.Width, picture.Height, picture.Rgb);
    }

    private sealed record Picture(string Name, RgbPixels Pixels);

    private sealed class Individual(string name, AnimalSpecies species, List<Picture> pictures)
    {
        public string Name { get; } = name;

        public AnimalSpecies Species { get; } = species;

        public List<Picture> Pictures { get; } = pictures;

        public int Found { get; set; }
    }

    private sealed record Crop(Individual Individual, string Picture, float[] Embedding);
}

/// <summary>
/// A test against the installed animal models and a folder of pictures of known pets: skipped, not passed, when
/// <c>MINNEX_PACKS_DIR</c> or <c>MINNEX_PETS_TESTDATA</c> is not set or the folder does not exist.
/// </summary>
public sealed class PetsFactAttribute : Xunit.FactAttribute
{
    public PetsFactAttribute()
    {
        var folder = Environment.GetEnvironmentVariable(AnimalReferenceTests.TestDataEnvironmentName);
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(PackStoreRoot.EnvironmentName)) || string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
        {
            Skip = $"Needs {PackStoreRoot.EnvironmentName} (a pack store with yolox-s-2022nov and dinov2-small) and {AnimalReferenceTests.TestDataEnvironmentName} (a folder of <individual>/*.jpg pictures of pets).";
        }
    }
}
