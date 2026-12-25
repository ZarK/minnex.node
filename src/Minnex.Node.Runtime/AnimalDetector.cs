using System.Buffers;
using Microsoft.ML.OnnxRuntime;

namespace Minnex.Node.Runtime;

/// <summary>The animals the detector keeps, of the 80 COCO classes it knows.</summary>
public enum AnimalSpecies
{
    Cat,
    Dog,
}

/// <summary>A box in pixels of the picture: the top left corner and the size.</summary>
public sealed record AnimalBox(float X, float Y, float Width, float Height);

/// <summary>A detector output: one cat or dog, with its box in pixels of the detection picture.</summary>
public sealed record AnimalDetection(AnimalSpecies Species, float Score, AnimalBox Box);

/// <summary>A person the detector found (COCO class 0), with its box in pixels of the detection picture.</summary>
public sealed record PersonDetection(float Score, AnimalBox Box);

/// <summary>
/// What one run of the detector found: the cats and dogs, and the people, who tell the face of a person who holds an
/// animal from the animal's head.
/// </summary>
public sealed record AnimalDetectorOutput(List<AnimalDetection> Animals, List<PersonDetection> Persons);

/// <summary>
/// Thresholds of animal detection. <see cref="NmsThreshold"/> is the overlap at which a weaker box of the same species
/// is the same animal; a cat box and a dog box over the same animal are one animal above
/// <see cref="AnimalDetector.CrossSpeciesOverlap"/>.
/// </summary>
public sealed record AnimalDetectionOptions(
                float ScoreThreshold = 0.4f,
                float NmsThreshold = 0.5f,
                int MaximumAnimals = 6);

/// <summary>Where a picture lies in the detector's square input: scaled to fit, at the top left corner, the rest padded.</summary>
/// <param name="Scale">The input's long side over the picture's.</param>
public readonly record struct AnimalLetterbox(int Width, int Height, float Scale);

/// <summary>
/// YOLOX-S (OpenCV Zoo 2022nov) detection of cats and dogs, and of the people beside them. The model takes exactly 640 x 640: the picture is scaled to
/// fit and padded with 114 at the right and bottom, and read as planar BGR values from 0 to 255. Its 8,400 candidates
/// are the anchor grids of strides 8, 16 and 32; each is a box (centre offset in cells, size exponential in cells), an
/// objectness and the 80 class scores, which the model has already squashed. A candidate's score is objectness times
/// class score of the COCO classes cat (15) and dog (16), the animals kept; non-maximum suppression runs per species.
/// People (class 0) are kept apart, with the same score threshold and their own suppression. The boxes are mapped back
/// to pixels of the picture.
/// </summary>
public sealed class AnimalDetector : IDisposable
{
    public const int InputSize = 640;
    public const int InputValues = 3 * InputSize * InputSize;
    public const float PaddingValue = 114f;

    /// <summary>A cat box and a dog box that overlap more than this are one animal; the weaker is dropped.</summary>
    public const float CrossSpeciesOverlap = 0.7f;

    /// <summary>
    /// Minimum share of a smaller box's area inside a larger box of the same species for the two to be nested
    /// detections of one animal (such as a cat's head inside its full body). Strictly above the 2/3 containment
    /// ceiling of equal-size boxes at the default 0.5 IoU threshold, so side-by-side animals are not merged.
    /// </summary>
    public const float NestedContainment = 0.7f;

    /// <summary>Minimum share of a smaller box's area inside a larger box of the other species for the two to be one animal.</summary>
    public const float CrossSpeciesNestedContainment = 0.8f;

    /// <summary>
    /// Maximum score drop allowed when a larger same-species enclosing body box replaces a smaller nested box (such as
    /// a cat's head that scored slightly higher than its body). Prevents a weak giant false box from swallowing a crisp
    /// animal while preferring full-body crops for animal embeddings and animal-head face filtering.
    /// </summary>
    public const float EnclosingScoreMargin = 0.15f;

    /// <summary>The most people kept of one picture, the strongest.</summary>
    public const int MaximumPersons = 20;

    private const int PersonClass = 0;
    private const int CatClass = 15;
    private const int DogClass = 16;
    private const int Classes = 80;
    private const int Values = 5 + Classes;
    private static readonly int[] Strides = { 8, 16, 32 };
    private static readonly int Candidates = Strides.Sum(stride => (InputSize / stride) * (InputSize / stride));
    private static readonly long[] InputShape = { 1, 3, InputSize, InputSize };

    private readonly InferenceSession session;
    private readonly RunOptions runOptions = new();

    /// <summary>A detector with its own CPU session. The lane analyzer runs the detector on the model lane instead.</summary>
    public AnimalDetector(VerifiedModel model, int intraOpThreads = 0)
    {
        ArgumentNullException.ThrowIfNull(model);
        ModelVersion = model.Id;
        session = AnimalModelException.OpenCpuSession(model.PathOf(ModelFileRole.Model), intraOpThreads);
        if (session.InputNames.Count != 1 || session.OutputNames.Count != 1)
        {
            session.Dispose();
            throw new AnimalModelException("model_invalid", "The animal detector must have one input and one output.");
        }
    }

    public string ModelVersion { get; }

    /// <summary>The cats and dogs of the picture, strongest first, with boxes in pixels of the picture.</summary>
    public IReadOnlyList<AnimalDetection> Detect(RgbPixels pixels, AnimalDetectionOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        options ??= new AnimalDetectionOptions();
        var letterbox = Letterbox(pixels.Width, pixels.Height);
        var input = ArrayPool<float>.Shared.Rent(InputValues);
        try
        {
            FillInput(pixels, letterbox, input);
            cancellationToken.ThrowIfCancellationRequested();
            var candidates = RunInput(session, runOptions, input, options);
            return InPicture(candidates.Animals, letterbox, pixels.Width, pixels.Height, options.MaximumAnimals);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(input);
        }
    }

    /// <summary>
    /// The picture scaled to fit the square input: the longer side is 640 px, the shorter is cut to whole pixels and is
    /// at least 1 px.
    /// </summary>
    public static AnimalLetterbox Letterbox(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        var scale = Math.Min(InputSize / (float)width, InputSize / (float)height);
        return width >= height
                ? new AnimalLetterbox(InputSize, Math.Clamp((int)(height * scale), 1, InputSize), scale)
                : new AnimalLetterbox(Math.Clamp((int)(width * scale), 1, InputSize), InputSize, scale);
    }

    /// <summary>
    /// Fills <paramref name="input"/> (at least <see cref="InputValues"/> values) with the picture at the top left corner
    /// of the letterbox as planar BGR from 0 to 255, and 114 elsewhere.
    /// </summary>
    public static void FillInput(RgbPixels pixels, AnimalLetterbox letterbox, float[] input)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentNullException.ThrowIfNull(input);
        if (input.Length < InputValues)
        {
            throw new ArgumentException($"The detector input holds {InputValues} values.", nameof(input));
        }

        const int plane = InputSize * InputSize;
        Array.Fill(input, PaddingValue, 0, InputValues);
        var scaled = ModelImageInput.Resize(pixels, letterbox.Width, letterbox.Height);
        var data = scaled.Data;
        for (var row = 0; row < letterbox.Height; row++)
        {
            var target = row * InputSize;
            var source = row * scaled.Stride;
            for (var column = 0; column < letterbox.Width; column++)
            {
                input[target + column] = data[source + (column * 3) + 2];
                input[plane + target + column] = data[source + (column * 3) + 1];
                input[(2 * plane) + target + column] = data[source + (column * 3)];
            }
        }
    }

    /// <summary>
    /// Runs a prepared input (<see cref="FillInput"/>) on a session of the detector model and returns the animals and
    /// the people in pixels of the letterbox, each reduced by non-maximum suppression, for <see cref="InPicture"/>. A
    /// caller that another owner runs (the model lane) hands it the session.
    /// </summary>
    public static AnimalDetectorOutput RunInput(InferenceSession session, RunOptions runOptions, float[] input, AnimalDetectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(options);
        if (session.InputNames.Count != 1 || session.OutputNames.Count != 1)
        {
            throw new AnimalModelException("model_invalid", "The animal detector must have one input and one output.");
        }

        using var tensor = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, input.AsMemory(0, InputValues), InputShape);
        using var outputs = session.Run(runOptions, new[] { session.InputNames[0] }, new[] { tensor }, new[] { session.OutputNames[0] });
        var candidates = new List<AnimalDetection>();
        var persons = new List<PersonDetection>();
        Decode(outputs[0].GetTensorDataAsSpan<float>(), options.ScoreThreshold, candidates, persons);
        return new AnimalDetectorOutput(SuppressNonMaxima(candidates, options.NmsThreshold), SuppressNonMaxima(persons, options.NmsThreshold));
    }

    /// <summary>
    /// Decodes the model's output of 8,400 rows of 85 values, the anchor grids of strides 8, 16 and 32 one after another,
    /// each row by row. The box centre is the cell plus its offset times the stride, the size is exponential in cells
    /// times the stride. The score is the objectness times the class score of cat or dog, whichever is larger; a
    /// candidate under the threshold is left out. A person's score is the objectness times the class score of person;
    /// people are given to <paramref name="persons"/> when it is there. Boxes are in pixels of the letterbox.
    /// </summary>
    public static void Decode(ReadOnlySpan<float> output, float scoreThreshold, List<AnimalDetection> candidates, List<PersonDetection>? persons = null)
    {
        if (output.Length != Candidates * Values)
        {
            throw new AnimalModelException("model_invalid", $"The animal detector gave {output.Length} values; expected {Candidates} candidates of {Values}.");
        }

        var index = 0;
        foreach (var stride in Strides)
        {
            var columns = InputSize / stride;
            for (var cell = 0; cell < columns * columns; cell++, index++)
            {
                var row = output.Slice(index * Values, Values);
                var objectness = row[4];
                if (objectness < scoreThreshold)
                {
                    continue;
                }

                var cat = objectness * row[5 + CatClass];
                var dog = objectness * row[5 + DogClass];
                var person = objectness * row[5 + PersonClass];
                var species = dog > cat ? AnimalSpecies.Dog : AnimalSpecies.Cat;
                var score = Math.Max(cat, dog);
                var isPerson = persons is not null && person >= scoreThreshold;
                if (score < scoreThreshold && !isPerson)
                {
                    continue;
                }

                var centreX = (row[0] + (cell % columns)) * stride;
                var centreY = (row[1] + (cell / columns)) * stride;
                var width = MathF.Exp(row[2]) * stride;
                var height = MathF.Exp(row[3]) * stride;
                var box = new AnimalBox(centreX - (width / 2), centreY - (height / 2), width, height);
                if (score >= scoreThreshold)
                {
                    candidates.Add(new AnimalDetection(species, score, box));
                }

                if (isPerson)
                {
                    persons!.Add(new PersonDetection(person, box));
                }
            }
        }
    }

    /// <summary>
    /// Greedy non-maximum suppression, strongest first (stable, so equal scores keep grid order): a candidate is dropped
    /// when a kept box of its species overlaps it by more than <paramref name="nmsThreshold"/> (IoU) or encloses at
    /// least <see cref="NestedContainment"/> of its area, or when a kept box of the other species overlaps it by more
    /// than <see cref="CrossSpeciesOverlap"/> (IoU) or shares at least <see cref="CrossSpeciesNestedContainment"/>
    /// containment. When a larger same-species box encloses a smaller already-kept box (such as a cat's full body
    /// enclosing its head) within <see cref="EnclosingScoreMargin"/> of its score and is not suppressed by any other
    /// kept box, the enclosing body box replaces the nested box.
    /// </summary>
    public static List<AnimalDetection> SuppressNonMaxima(IReadOnlyList<AnimalDetection> candidates, float nmsThreshold)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var ordered = candidates.Select((animal, index) => (animal, index))
                        .OrderByDescending(entry => entry.animal.Score)
                        .ThenBy(entry => entry.index)
                        .Select(entry => entry.animal);
        var kept = new List<AnimalDetection>();
        List<int>? replaceIndices = null;
        foreach (var animal in ordered)
        {
            var keep = true;
            replaceIndices?.Clear();
            var animalArea = BoxArea(animal.Box);
            for (var index = 0; index < kept.Count; index++)
            {
                var other = kept[index];
                var sameSpecies = other.Species == animal.Species;
                var limit = sameSpecies ? nmsThreshold : CrossSpeciesOverlap;
                if (IntersectionOverUnion(animal.Box, other.Box) > limit)
                {
                    keep = false;
                    break;
                }

                var otherArea = BoxArea(other.Box);
                if (sameSpecies)
                {
                    if (animalArea <= otherArea)
                    {
                        if (Containment(animal.Box, other.Box) >= NestedContainment)
                        {
                            keep = false;
                            break;
                        }
                    }
                    else if (Containment(other.Box, animal.Box) >= NestedContainment)
                    {
                        if (animal.Score >= other.Score - EnclosingScoreMargin)
                        {
                            replaceIndices ??= new List<int>();
                            replaceIndices.Add(index);
                        }
                        else
                        {
                            keep = false;
                            break;
                        }
                    }
                }
                else
                {
                    var smaller = animalArea <= otherArea ? animal.Box : other.Box;
                    var larger = animalArea <= otherArea ? other.Box : animal.Box;
                    if (Containment(smaller, larger) >= CrossSpeciesNestedContainment)
                    {
                        keep = false;
                        break;
                    }
                }
            }

            if (!keep)
            {
                continue;
            }

            if (replaceIndices is { Count: > 0 })
            {
                for (var i = replaceIndices.Count - 1; i >= 0; i--)
                {
                    kept.RemoveAt(replaceIndices[i]);
                }
            }

            kept.Add(animal);
        }

        return kept;
    }

    /// <summary>Greedy non-maximum suppression of people, strongest first: a person is kept unless a kept one overlaps it by more than <paramref name="nmsThreshold"/>.</summary>
    public static List<PersonDetection> SuppressNonMaxima(IReadOnlyList<PersonDetection> candidates, float nmsThreshold)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var kept = new List<PersonDetection>();
        foreach (var person in candidates.Select((person, index) => (person, index)).OrderByDescending(entry => entry.person.Score).ThenBy(entry => entry.index).Select(entry => entry.person))
        {
            if (kept.All(other => IntersectionOverUnion(person.Box, other.Box) <= nmsThreshold))
            {
                kept.Add(person);
            }
        }

        return kept;
    }

    /// <summary>The people's boxes in pixels of the picture, cut to it, the <see cref="MaximumPersons"/> strongest.</summary>
    public static IReadOnlyList<AnimalBox> PersonsInPicture(IReadOnlyList<PersonDetection> persons, AnimalLetterbox letterbox, int pictureWidth, int pictureHeight)
    {
        ArgumentNullException.ThrowIfNull(persons);
        return InPicture(persons.Select(person => new AnimalDetection(AnimalSpecies.Cat, person.Score, person.Box)).ToList(), letterbox, pictureWidth, pictureHeight, MaximumPersons)
            .Select(person => person.Box)
            .ToList();
    }

    /// <summary>
    /// Moves boxes from the letterbox to pixels of the picture, cuts them to the picture, drops those that
    /// leave under 1 px, and keeps the <paramref name="maximum"/> strongest, strongest first.
    /// </summary>
    public static IReadOnlyList<AnimalDetection> InPicture(IReadOnlyList<AnimalDetection> candidates, AnimalLetterbox letterbox, int pictureWidth, int pictureHeight, int maximum)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        var animals = new List<AnimalDetection>();
        foreach (var candidate in candidates.OrderByDescending(animal => animal.Score))
        {
            if (animals.Count == maximum)
            {
                break;
            }

            var left = Math.Clamp(candidate.Box.X / letterbox.Scale, 0f, pictureWidth);
            var top = Math.Clamp(candidate.Box.Y / letterbox.Scale, 0f, pictureHeight);
            var right = Math.Clamp((candidate.Box.X + candidate.Box.Width) / letterbox.Scale, 0f, pictureWidth);
            var bottom = Math.Clamp((candidate.Box.Y + candidate.Box.Height) / letterbox.Scale, 0f, pictureHeight);
            if (right - left >= 1 && bottom - top >= 1)
            {
                animals.Add(candidate with { Box = new AnimalBox(left, top, right - left, bottom - top) });
            }
        }

        return animals;
    }

    /// <summary>The share of <paramref name="inner"/>'s area that lies inside <paramref name="outer"/> (0 to 1).</summary>
    public static double Containment(AnimalBox inner, AnimalBox outer)
    {
        var area = BoxArea(inner);
        if (area <= 0)
        {
            return 0;
        }

        var width = Math.Min((double)inner.X + inner.Width, (double)outer.X + outer.Width) - Math.Max(inner.X, outer.X);
        var height = Math.Min((double)inner.Y + inner.Height, (double)outer.Y + outer.Height) - Math.Max(inner.Y, outer.Y);
        return width <= 0 || height <= 0 ? 0 : (width * height) / area;
    }

    private static double BoxArea(AnimalBox box) => Math.Max(0d, box.Width) * Math.Max(0d, box.Height);

    private static double IntersectionOverUnion(AnimalBox a, AnimalBox b)
    {
        var width = Math.Min((double)a.X + a.Width, (double)b.X + b.Width) - Math.Max(a.X, b.X);
        var height = Math.Min((double)a.Y + a.Height, (double)b.Y + b.Height) - Math.Max(a.Y, b.Y);
        if (width <= 0 || height <= 0)
        {
            return 0;
        }

        var intersection = width * height;
        var union = BoxArea(a) + BoxArea(b) - intersection;
        return union <= 0 ? 0 : intersection / union;
    }

    public void Dispose()
    {
        session.Dispose();
        runOptions.Dispose();
    }
}
