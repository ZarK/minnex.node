using Minnex.Node.Runtime;
using static Minnex.Node.Runtime.Tests.ModelTestSupport;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// The animal code without models: the detector's letterbox and the mapping of its boxes back to the picture, the
/// decoding of the YOLOX output and its non-maximum suppression on hand-built tensors, the crop of an animal with its
/// margin, the embedder's input, the class token and its unit length, and the catalog entries of the two models.
/// </summary>
public sealed class AnimalTests
{
    private const int Candidates = 8400;
    private const int Values = 85;
    private const int Strides8 = 6400;
    private const int Strides16 = 1600;

    [Fact]
    public void ThePictureIsScaledToFitAtTheTopLeftAndPaddedWith114()
    {
        var wide = AnimalDetector.Letterbox(1280, 720);
        Require(wide.Width == 640 && wide.Height == 360 && Close(wide.Scale, 0.5f), "A 1280 x 720 picture is halved to 640 x 360.");
        var tall = AnimalDetector.Letterbox(300, 900);
        Require(tall.Width == 213 && tall.Height == 640 && Close(tall.Scale, 640f / 900f), "A tall picture fits its height; the width is cut to whole pixels.");
        var small = AnimalDetector.Letterbox(160, 80);
        Require(small.Width == 640 && small.Height == 320 && Close(small.Scale, 4f), "A small picture is enlarged.");
        var thin = AnimalDetector.Letterbox(10000, 3);
        Require(thin.Width == 640 && thin.Height == 1, "A side never goes under 1 px.");

        // A picture of one colour: red 200, green 100, blue 50 gives planar BGR, the padding stays 114.
        var rgb = new byte[100 * 50 * 3];
        for (var index = 0; index < 100 * 50; index++)
        {
            rgb[index * 3] = 200;
            rgb[(index * 3) + 1] = 100;
            rgb[(index * 3) + 2] = 50;
        }

        var letterbox = AnimalDetector.Letterbox(100, 50);
        var input = new float[AnimalDetector.InputValues];
        AnimalDetector.FillInput(new RgbPixels(100, 50, rgb), letterbox, input);
        const int plane = AnimalDetector.InputSize * AnimalDetector.InputSize;
        Require(letterbox.Width == 640 && letterbox.Height == 320, "The 100 x 50 picture is 640 x 320 in the letterbox.");
        Require(input[0] == 50 && input[plane] == 100 && input[2 * plane] == 200, "The bands are blue, green and red, from 0 to 255.");
        var last = (319 * 640) + 639;
        Require(input[last] == 50 && input[plane + last] == 100 && input[(2 * plane) + last] == 200, "The picture reaches the corner of its scaled size.");
        var below = 320 * 640;
        Require(input[below] == 114 && input[plane + below] == 114 && input[(2 * plane) + below] == 114, "The rows under the picture are 114 in every band.");
        Require(input[plane - 1] == 114 && input[(3 * plane) - 1] == 114, "The last pixel of the square is padding.");
        RequireThrows<ArgumentException>(() => AnimalDetector.FillInput(new RgbPixels(100, 50, rgb), letterbox, new float[10]), "A short input is rejected.");
    }

    [Fact]
    public void DecodesTheAnchorGridsOfAllThreeStrides()
    {
        var output = new float[Candidates * Values];

        // Stride 32: cell 5 of row 3 in a grid of 20 columns, after the 6,400 + 1,600 cells of the finer strides.
        var coarse = Strides8 + Strides16 + (3 * 20) + 5;
        Set(output, coarse, objectness: 0.9f, cat: 0.8f, dog: 0.1f, x: 0.25f, y: 0.5f, width: MathF.Log(2f), height: MathF.Log(3f));

        // Stride 8: cell 10 of row 2 in a grid of 80 columns; the dog class is the larger.
        var fine = (2 * 80) + 10;
        Set(output, fine, objectness: 0.95f, cat: 0.2f, dog: 0.9f, x: 0f, y: 0f, width: 0f, height: 0f);

        // Stride 16: the objectness is high but the animal classes are not; and a cell whose score is just under the threshold.
        Set(output, Strides8 + 7, objectness: 0.99f, cat: 0.1f, dog: 0.1f, x: 0f, y: 0f, width: 0f, height: 0f);
        Set(output, Strides8 + 9, objectness: 0.8f, cat: 0.49f, dog: 0f, x: 0f, y: 0f, width: 0f, height: 0f);

        // Another COCO class (person, 0) is not an animal here.
        Set(output, 100, objectness: 0.99f, cat: 0f, dog: 0f, x: 0f, y: 0f, width: 0f, height: 0f);
        output[(100 * Values) + 5] = 0.99f;

        var candidates = new List<AnimalDetection>();
        AnimalDetector.Decode(output, 0.4f, candidates);
        Require(candidates.Count == 2, $"Only the cells of a cat or a dog at or over the threshold are candidates; got {candidates.Count}.");
        var dog = candidates.Single(animal => animal.Species == AnimalSpecies.Dog);
        Require(Math.Abs(dog.Score - (0.95f * 0.9f)) < 1e-6, "The score is the objectness times the class score.");
        Require(Close(dog.Box.Width, 8) && Close(dog.Box.Height, 8), "A size of 0 is one cell.");
        Require(Close(dog.Box.X, (10 * 8) - 4) && Close(dog.Box.Y, (2 * 8) - 4), "The centre is the cell plus its offset, times the stride.");
        var cat = candidates.Single(animal => animal.Species == AnimalSpecies.Cat);
        Require(Math.Abs(cat.Score - (0.9f * 0.8f)) < 1e-6, "The cat's score is the objectness times the cat class.");
        Require(Close(cat.Box.Width, 64) && Close(cat.Box.Height, 96), "The size is exponential in cells, times the stride.");
        Require(Close(cat.Box.X, ((5 + 0.25f) * 32) - 32) && Close(cat.Box.Y, ((3 + 0.5f) * 32) - 48), "The stride 32 centre is in cells of 32 px.");
        RequireThrows<AnimalModelException>(() => AnimalDetector.Decode(output.AsSpan(1), 0.4f, new List<AnimalDetection>()), "An output that does not hold 8,400 candidates is rejected.");
    }

    [Fact]
    public void SuppressionKeepsTheStrongestBoxOfEachAnimal()
    {
        static AnimalDetection Box(AnimalSpecies species, float score, float x, float y, float size = 100) => new(species, score, new AnimalBox(x, y, size, size));

        var kept = AnimalDetector.SuppressNonMaxima(
        [
            Box(AnimalSpecies.Cat, 0.6f, 0, 0),
            Box(AnimalSpecies.Cat, 0.9f, 10, 0),
            Box(AnimalSpecies.Cat, 0.5f, 300, 300),
            Box(AnimalSpecies.Cat, 0.7f, 60, 0),
        ], 0.5f);
        Require(kept.Select(animal => animal.Score).SequenceEqual(new[] { 0.9f, 0.7f, 0.5f }), "A box that overlaps a stronger one of its species by more than 0.5 is dropped; the strongest come first.");

        // IoU of boxes 100 px apart by 40 px: 6000 / 14000 = 0.43, under the limit.
        var apart = AnimalDetector.SuppressNonMaxima([Box(AnimalSpecies.Dog, 0.9f, 0, 0), Box(AnimalSpecies.Dog, 0.8f, 40, 0)], 0.5f);
        Require(apart.Count == 2, "Two dogs that overlap by less than the threshold are two animals.");

        // A cat and a dog at an IoU of 0.6 stay two animals; at 0.82 they are one, and the stronger stays.
        var beside = AnimalDetector.SuppressNonMaxima([Box(AnimalSpecies.Cat, 0.9f, 0, 0), Box(AnimalSpecies.Dog, 0.8f, 25, 0)], 0.5f);
        Require(beside.Count == 2, "A cat and a dog that overlap by 0.6 stay two animals.");
        var same = AnimalDetector.SuppressNonMaxima([Box(AnimalSpecies.Dog, 0.8f, 5, 5), Box(AnimalSpecies.Cat, 0.9f, 0, 0)], 0.5f);
        Require(same.Count == 1 && same[0].Species == AnimalSpecies.Cat, "A cat box and a dog box over one animal give the stronger.");

        var ties = AnimalDetector.SuppressNonMaxima([Box(AnimalSpecies.Cat, 0.7f, 0, 0), Box(AnimalSpecies.Cat, 0.7f, 5, 0)], 0.5f);
        Require(ties.Count == 1 && ties[0].Box.X == 0, "Equal scores keep the grid order.");
        Require(AnimalDetector.SuppressNonMaxima(Array.Empty<AnimalDetection>(), 0.5f).Count == 0, "No candidates, no animals.");
    }

    [Fact]
    public void SuppressionCollapsesNestedHeadAndBodyBoxes()
    {
        // Purre-like geometry: tight cat head (200x240) 85% inside full cat body (510x430), IoU ≈ 0.18 < 0.50.
        var head = new AnimalDetection(AnimalSpecies.Cat, 0.78f, new AnimalBox(240, 440, 200, 240));
        var body = new AnimalDetection(AnimalSpecies.Cat, 0.85f, new AnimalBox(270, 440, 510, 430));
        var bodyStronger = AnimalDetector.SuppressNonMaxima([head, body], 0.5f);
        Require(bodyStronger.Count == 1 && bodyStronger[0].Box == body.Box, "A nested head box inside a stronger body box is dropped.");

        // Head slightly higher score than full body (within EnclosingScoreMargin): enclosing body box still wins.
        var strongHead = head with { Score = 0.67f };
        var confidentBody = body with { Score = 0.64f };
        var headStronger = AnimalDetector.SuppressNonMaxima([strongHead, confidentBody], 0.5f);
        Require(headStronger.Count == 1 && headStronger[0].Box == confidentBody.Box, "A confident enclosing body box replaces a slightly higher-scoring nested head box.");

        // Weak giant false box enclosing a crisp real cat must NOT swallow the real cat.
        var crispCat = new AnimalDetection(AnimalSpecies.Cat, 0.92f, new AnimalBox(100, 100, 120, 120));
        var weakGiant = new AnimalDetection(AnimalSpecies.Cat, 0.42f, new AnimalBox(0, 0, 600, 600));
        var crispWins = AnimalDetector.SuppressNonMaxima([crispCat, weakGiant], 0.5f);
        Require(crispWins.Count == 1 && crispWins[0].Box == crispCat.Box, "A weak enclosing box beyond EnclosingScoreMargin cannot swallow a crisp detection.");

        // Cross-species nested box (cat 97% inside dog at IoU ≈ 0.66 < 0.70): stronger species stays.
        var dogOuter = new AnimalDetection(AnimalSpecies.Dog, 0.61f, new AnimalBox(80, 100, 450, 530));
        var catInner = new AnimalDetection(AnimalSpecies.Cat, 0.55f, new AnimalBox(85, 110, 435, 375));
        var crossNested = AnimalDetector.SuppressNonMaxima([dogOuter, catInner], 0.5f);
        Require(crossNested.Count == 1 && crossNested[0].Species == AnimalSpecies.Dog, "A cross-species box nested >= 80% inside a stronger detection is suppressed.");

        // Two distinct cats overlapping modestly (50% of the smaller cat) stay two animals.
        var mom = new AnimalDetection(AnimalSpecies.Cat, 0.88f, new AnimalBox(100, 100, 300, 300));
        var kitten = new AnimalDetection(AnimalSpecies.Cat, 0.80f, new AnimalBox(20, 220, 160, 160));
        var twoCats = AnimalDetector.SuppressNonMaxima([mom, kitten], 0.5f);
        Require(twoCats.Count == 2, "Two distinct cats with 50% overlap on the smaller box stay two animals.");
    }

    [Fact]
    public void BoxesGoBackToPixelsOfThePicture()
    {
        // A 1280 x 720 picture is halved: a box of the letterbox is twice as large in the picture.
        var letterbox = AnimalDetector.Letterbox(1280, 720);
        var animals = AnimalDetector.InPicture(
        [
            new AnimalDetection(AnimalSpecies.Cat, 0.8f, new AnimalBox(100, 50, 200, 100)),
            new AnimalDetection(AnimalSpecies.Dog, 0.9f, new AnimalBox(-20, 300, 100, 200)),
            new AnimalDetection(AnimalSpecies.Dog, 0.7f, new AnimalBox(10, 10, 0.4f, 100)),
            new AnimalDetection(AnimalSpecies.Cat, 0.6f, new AnimalBox(300, 400, 100, 100)),
        ], letterbox, 1280, 720, 6);
        Require(animals.Select(animal => animal.Score).SequenceEqual(new[] { 0.9f, 0.8f }), "The strongest come first; a box under 1 px in the picture and a box in the padding are dropped.");
        Require(Close(animals[1].Box.X, 200) && Close(animals[1].Box.Y, 100) && Close(animals[1].Box.Width, 400) && Close(animals[1].Box.Height, 200), "A box is divided by the scale.");
        var cut = animals[0].Box;
        Require(Close(cut.X, 0) && Close(cut.Y, 600) && Close(cut.Width, 160) && Close(cut.Height, 120), "A box that leaves the picture is cut to it.");

        var many = Enumerable.Range(0, 10).Select(k => new AnimalDetection(AnimalSpecies.Cat, 0.5f + (k * 0.01f), new AnimalBox(k * 20, 0, 10, 10))).ToList();
        var six = AnimalDetector.InPicture(many, AnimalDetector.Letterbox(640, 640), 640, 640, 6);
        Require(six.Count == 6 && Close(six[0].Score, 0.59f) && Close(six[5].Score, 0.54f), "At most six animals, the six strongest.");
    }

    [Fact]
    public void TheCropAddsAMarginAndStaysInsideThePicture()
    {
        // A 100 x 50 box in the middle: a square of 100 * 1.2 = 120 px around its centre (250, 200).
        var middle = AnimalEmbedder.CropRegion(new AnimalBox(200, 175, 100, 50), 1000, 800);
        Require(middle == new AnimalCrop(190, 140, 120, 120), $"A square of the longer side plus 10% on both sides; got {middle}.");

        // A box in the top left corner moves the square into the picture.
        var corner = AnimalEmbedder.CropRegion(new AnimalBox(0, 0, 100, 100), 1000, 800);
        Require(corner == new AnimalCrop(0, 0, 120, 120), "A square that would leave the picture is moved inside, not shrunk.");
        var far = AnimalEmbedder.CropRegion(new AnimalBox(900, 700, 100, 100), 1000, 800);
        Require(far == new AnimalCrop(880, 680, 120, 120), "The same at the bottom right corner.");

        // A box as large as the picture: the crop is the picture, and not square.
        var whole = AnimalEmbedder.CropRegion(new AnimalBox(0, 0, 400, 200), 400, 200);
        Require(whole == new AnimalCrop(0, 0, 400, 200), "The crop never leaves the picture, so it is cut to it on a short side.");
        var tall = AnimalEmbedder.CropRegion(new AnimalBox(10, 10, 80, 380), 100, 400);
        Require(tall == new AnimalCrop(0, 0, 100, 400), "A long box in a narrow picture gives the picture's width.");

        // Fractions widen to whole pixels, and the crop is at least 1 px.
        var fraction = AnimalEmbedder.CropRegion(new AnimalBox(10.5f, 10.5f, 10, 10), 100, 100);
        Require(fraction.Left == 9 && fraction.Top == 9 && fraction.Width == 13 && fraction.Height == 13, $"Fractions round outwards; got {fraction}.");
        var tiny = AnimalEmbedder.CropRegion(new AnimalBox(5, 5, 1, 1), 100, 100);
        Require(tiny.Width >= 1 && tiny.Height >= 1, "A crop has at least one pixel.");
        RequireThrows<ArgumentException>(() => AnimalEmbedder.Cut(new RgbPixels(10, 10, new byte[300]), new AnimalCrop(5, 5, 10, 10)), "A crop outside the picture is rejected.");
    }

    [Fact]
    public void TheEmbedderInputIsTheCropSqueezedAndNormalized()
    {
        // A picture with a red left half and a blue right half; a box over its left half crops red only
        // (the margin stays inside the half when the box is small enough).
        const int width = 400, height = 200;
        var rgb = new byte[width * height * 3];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var offset = ((y * width) + x) * 3;
                rgb[offset] = (byte)(x < 200 ? 255 : 0);
                rgb[offset + 2] = (byte)(x < 200 ? 0 : 255);
            }
        }

        var picture = new RgbPixels(width, height, rgb);
        var input = AnimalEmbedder.CropInput(picture, new AnimalBox(20, 20, 100, 100));
        const int plane = AnimalEmbedder.CropSize * AnimalEmbedder.CropSize;
        Require(input.Length == AnimalEmbedder.CropValues && AnimalEmbedder.CropValues == 3 * plane, "A crop has 3 x 224 x 224 values.");
        Require(Close(input[0], (1f - 0.485f) / 0.229f) && Close(input[plane], (0f - 0.456f) / 0.224f) && Close(input[2 * plane], (0f - 0.406f) / 0.225f), "The bands are RGB, scaled to 0..1 and normalized with the ImageNet mean and deviation.");
        Require(Close(input[plane - 1], input[0]) && Close(input[(3 * plane) - 1], input[2 * plane]), "The whole crop is the red half.");
        RequireThrows<ArgumentException>(() => AnimalEmbedder.FillInput(picture, new AnimalBox(0, 0, 10, 10), new float[10]), "An input of another size is rejected.");
    }

    [Fact]
    public void TheEmbeddingIsTheClassTokenAtUnitLength()
    {
        const int tokens = 257, dimensions = AnimalEmbedder.Dimensions;
        var hidden = new float[2 * tokens * dimensions];

        // First crop: class token (3, 4, 0, ...) and loud patch tokens that must not matter.
        hidden[0] = 3;
        hidden[1] = 4;
        for (var index = dimensions; index < tokens * dimensions; index++)
        {
            hidden[index] = 100;
        }

        // Second crop: class token of ones.
        for (var k = 0; k < dimensions; k++)
        {
            hidden[(tokens * dimensions) + k] = 1;
        }

        var embeddings = AnimalEmbedder.ClassTokens(hidden, 2);
        Require(embeddings.Length == 2 && embeddings.All(embedding => embedding.Length == dimensions), "One embedding of 384 values for each crop.");
        Require(Close(embeddings[0][0], 0.6f) && Close(embeddings[0][1], 0.8f) && embeddings[0].Skip(2).All(value => value == 0), "The embedding is the first token, divided by its length.");
        foreach (var embedding in embeddings)
        {
            Require(Math.Abs(embedding.Sum(value => (double)value * value) - 1) < 1e-5, "An embedding has unit length.");
        }

        Require(Close(embeddings[1][17], 1f / MathF.Sqrt(dimensions)), "The second crop reads its own tokens.");
        RequireThrows<AnimalModelException>(() => AnimalEmbedder.ClassTokens(hidden, 3), "A hidden state of another size is rejected.");
    }

    [Fact]
    public void TheCatalogHasTheTwoAnimalModels()
    {
        var detector = ModelCatalog.Find(ModelCatalog.YoloxAnimalDetectorId);
        Require(detector.Kind == ModelKind.AnimalDetector && detector.InputSize == 640 && detector.Pack!.Capabilities.SequenceEqual(["animals"]), "The detector is a 640 px model of the capability animals.");
        var embedder = ModelCatalog.Find(ModelCatalog.Dinov2SmallId);
        Require(embedder.Kind == ModelKind.AnimalEmbedder && embedder.InputSize == 224 && embedder.EmbeddingDimension == 384 && embedder.Pack!.Capabilities.SequenceEqual(["animal-embedding"]), "The embedder is a 224 px model of 384 values, of the capability animal-embedding.");
        Require(detector.Pack!.License.File == "LICENSE" && detector.Files.Any(file => file.Role == ModelFileRole.Licence), "The detector pack carries its licence file.");
        Require(AnimalEmbedder.Dimensions == embedder.EmbeddingDimension && AnimalDetector.InputSize == detector.InputSize && AnimalEmbedder.CropSize == embedder.InputSize, "The code agrees with the catalog.");
        var profile = GpuCheckProfile.For(detector);
        Require(profile.Low == 0f && profile.High == 255f && profile.ImageSize == 640, "The graphics check feeds the detector pixel values from 0 to 255.");
    }

    private static bool Close(float actual, float expected) => Math.Abs(actual - expected) <= 1e-3f * Math.Max(1f, Math.Abs(expected));

    /// <summary>Writes one candidate row: box offsets and sizes (log), objectness, and the cat and dog classes (COCO 15 and 16).</summary>
    private static void Set(float[] output, int row, float objectness, float cat, float dog, float x, float y, float width, float height)
    {
        var start = row * Values;
        output[start] = x;
        output[start + 1] = y;
        output[start + 2] = width;
        output[start + 3] = height;
        output[start + 4] = objectness;
        output[start + 5 + 15] = cat;
        output[start + 5 + 16] = dog;
    }
}
