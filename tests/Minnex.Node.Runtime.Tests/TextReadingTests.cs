using System.Text;
using Minnex.Node.Runtime;
using NetVips;
using Xunit.Abstractions;
using static Minnex.Node.Runtime.Tests.ModelTestSupport;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// The text reader: the character dictionary, CTC decoding, the detector's input size and the choice of the way up; with
/// the installed models, on the CPU and on the graphics adapter, rendered Norwegian lines (level, turned, in perspective,
/// blurred and upside down), blank and tiny pictures and a public postcard. The reference pipeline is in
/// <see cref="TextReadingReferenceTests"/>, the text lines and their pixels in <see cref="TextLineGeometryTests"/>.
/// </summary>
[Collection(ModelTestSupport.ModelCollection)]
public sealed class TextReadingTests(ITestOutputHelper output)
{
    private const string ParisPanorama = "wikimedia_geodata_062_file_nd_1053_panorama_de_paris_vue_sur_la_seine_et_passy_prise_en_aval_de_la_tour_eiffel_jpg.jpg";
    private static readonly ModelWorkPriority Stage = ModelWorkPriority.Background("read_text", 45);
    private static readonly string[] NorwegianLines =
    {
        "Blåbærsyltetøy på hjørnet",
        "Grønnsaker og smørbrød",
        "Kjøp bakeriets brød her",
    };

    [ReferenceFact]
    public void InstalledTextReaderReadsRenderedLinesAndAPublicPostcard()
    {
        var testData = Environment.GetEnvironmentVariable(ModelReferenceTests.TestDataEnvironmentName)!;
        var registry = new ModelRegistry(PackStoreRoot.Resolve());
        ReadsLocalModelsThatMatchTheirPins(registry);
        foreach (var device in ModelTestSupport.ReferenceDevices())
        {
            var options = ModelRuntimeOptions.FromEnvironment(name => name == ModelDevices.EnvironmentName ? device : Environment.GetEnvironmentVariable(name));
            using var runtime = new ModelRuntime(options, registry);
            var models = TextReadingModels.Load(registry);
            var used = runtime.DeviceFor(models.Detector.PathOf(ModelFileRole.Model));
            if (device == "auto" && !used.IsGpu)
            {
                NoAdapter(output, runtime.DeviceChoice.Note);
                continue;
            }

            using var reader = new PpOcrTextReader(runtime, models, Stage);
            KeepsOnlyLinesThatReadAsText(reader);
            ReadsRenderedNorwegianLinesExactly(reader);
            ReadsNoTextInBlankAndTinyPictures(reader);
            ReadsThePublicPostcard(reader, testData);
            output.WriteLine($"Rendered lines, blank pictures and the postcard read as they should on {used.Key}.");
        }
    }

    [Fact]
    public void ReadsTheCharacterDictionaryAsWritten()
    {
        var directory = CreateTempDirectory("text-reading-dictionary");
        try
        {
            var path = Path.Combine(directory, "inference.yml");
            var ideographicSpace = char.ConvertFromUtf32(0x3000);
            File.WriteAllText(
                    path,
                    string.Join('\n', new[]
                    {
                        "PostProcess:",
                        "  name: CTCLabelDecode",
                        "  character_dict:",
                        "  - a",
                        "  - ''''",
                        "  - '#'",
                        "  - \\",
                        "  - \"\\u00e6\\x41\\\"\"",
                        "  - " + ideographicSpace,
                        "  - " + char.ConvertFromUtf32(0x1F600),
                        "PreProcess:",
                        "  - not an entry",
                    }) + "\n",
                    new UTF8Encoding(false));
            var characters = TextRecognitionCharacters.Read(path);
            var expected = new[] { "a", "'", "#", "\\", "\u00e6A\"", ideographicSpace, char.ConvertFromUtf32(0x1F600) };
            Require(characters.Entries.SequenceEqual(expected), $"The dictionary reads plain, single-quoted and double-quoted entries and keeps a space-like character; got [{string.Join(", ", characters.Entries)}].");
            Require(characters.ClassCount == expected.Length + 2 && characters.Of(1) == "a" && characters.Of(expected.Length) == expected[^1] && characters.Of(expected.Length + 1) == " ", "Class 0 is the blank, class i the entry i - 1 and the last class a space.");
            Require(ModelConfigLists.Read(path, "label_list").Count == 0, "A key that is not there has no entries.");
            File.WriteAllText(path, "  character_dict:\n  - \"\\q\"\n", new UTF8Encoding(false));
            RequireThrows<InvalidDataException>(() => TextRecognitionCharacters.Read(path), "An escape the reader does not know fails the dictionary.");
        }
        finally
        {
            DeleteDirectoryWithRetry(directory);
        }
    }

    [Fact]
    public void DecodesTheMostProbableClassOfEachStep()
    {
        var directory = CreateTempDirectory("text-reading-decode");
        try
        {
            var path = Path.Combine(directory, "inference.yml");
            File.WriteAllText(path, "character_dict:\n- a\n- b\n- c\n", new UTF8Encoding(false));
            var characters = TextRecognitionCharacters.Read(path);
            var best = new[] { 0, 1, 1, 0, 1, 2, 2, 4, 3 };
            var probability = new[] { 0.9f, 0.8f, 0.7f, 0.9f, 0.6f, 0.5f, 0.4f, 1.0f, 0.3f };
            var (text, score) = PpOcrTextReader.Decode(best, probability, characters);
            Require(text == "aab c", $"Repeats collapse, a blank separates repeats, blanks drop and the last class is a space; got '{text}'.");
            var expectedScore = (0.8 + 0.6 + 0.5 + 1.0 + 0.3) / 5;
            Require(Math.Abs(score - expectedScore) < 1e-6, $"The score is the mean probability of the steps kept; got {score}.");
            Require(PpOcrTextReader.Decode(new[] { 0, 0 }, new[] { 0.99f, 0.99f }, characters) == (string.Empty, 0), "A reading of blanks only has no text and scores 0.");
        }
        finally
        {
            DeleteDirectoryWithRetry(directory);
        }
    }

    [Fact]
    public void SizesTheDetectorInputLikeTheReference()
    {
        Require(PpOcrTextReader.DetectionSize(1024, 768) == (1024, 768), "A large tier of multiples of 32 is read at its size.");
        Require(PpOcrTextReader.DetectionSize(1024, 683) == (1024, 672), "Sides round to multiples of 32.");
        Require(PpOcrTextReader.DetectionSize(1024, 720) == (1024, 704), "A side of 22.5 x 32 rounds half to even.");
        Require(PpOcrTextReader.DetectionSize(40, 20) == (128, 64), "A picture whose short side is under 64 is scaled up to 64.");
        Require(PpOcrTextReader.DetectionSize(256, 2) == (4000, 32), "The long side is held to 4,000 and each side is at least 32.");
    }

    /// <summary>
    /// A line is read turned too when the classifier takes it for upside down or its reading scores
    /// below 0.9. The turned reading wins when it scores higher, and by 0.1 for a level line the
    /// classifier takes for upright.
    /// </summary>
    [Fact]
    public void ChoosesBetweenTheUprightAndTheTurnedReading()
    {
        Require(PpOcrTextReader.ReadsTurnedToo(0.5, 0.99) && PpOcrTextReader.ReadsTurnedToo(0.6, 0.99), "A line the classifier takes for upside down is read turned too, however sure its reading.");
        Require(PpOcrTextReader.ReadsTurnedToo(0.1, 0.89) && !PpOcrTextReader.ReadsTurnedToo(0.1, 0.9) && !PpOcrTextReader.ReadsTurnedToo(0.49, 0.99), "An upright line is read turned too only when its reading scores below 0.9.");
        Require(PpOcrTextReader.KeepsTurnedReading(0.6, 0.95, 0.96, steep: false) && !PpOcrTextReader.KeepsTurnedReading(0.6, 0.95, 0.94, steep: false), "For a line the classifier takes for upside down the better reading wins.");
        Require(!PpOcrTextReader.KeepsTurnedReading(0.2, 0.80, 0.89, steep: false) && PpOcrTextReader.KeepsTurnedReading(0.2, 0.80, 0.91, steep: false), "A level line the classifier takes for upright turns only for a reading 0.1 better.");
        Require(PpOcrTextReader.KeepsTurnedReading(0.2, 0.80, 0.81, steep: true) && !PpOcrTextReader.KeepsTurnedReading(0.2, 0.80, 0.80, steep: true), "A line running up or down the picture turns for any better reading.");
    }

    private static void ReadsLocalModelsThatMatchTheirPins(ModelRegistry models)
    {
        var loaded = TextReadingModels.Load(models);
        Require(loaded.Characters.Entries.Count == 18_708 && loaded.Characters.Entries.Contains("ø") && loaded.Characters.Entries.Contains("Å"), $"The recognizer's dictionary has its 18,708 characters, the Norwegian letters among them; got {loaded.Characters.Entries.Count}.");
        Require(loaded.TurnedClass == 1, "The orientation classifier's second class is the upside-down line.");
        foreach (var model in new[] { ModelCatalog.TextDetectorId, ModelCatalog.TextLineOrientationId, ModelCatalog.TextRecognizerId })
        {
            Require(models.Status(model).State == ModelInstallState.Ready, $"{model} is ready once its files matched their pins.");
        }
    }

    /// <summary>
    /// A line is text when its reading scores at least 0.7 and holds at least two letters or digits, in
    /// any script; a single character, marks alone and weak readings are not.
    /// </summary>
    private static void KeepsOnlyLinesThatReadAsText(PpOcrTextReader reader)
    {
        Require(reader.MinimumLineScore == 0.7, $"The minimum line score is 0.7; got {reader.MinimumLineScore}.");
        var box = new TextBox(new TextPoint(0, 0), new TextPoint(10, 0), new TextPoint(10, 5), new TextPoint(0, 5), 0.9);
        TextLineReading Line(string text, double score) => new(box, text, score, false, 0, text, score, null, null, 0, 10);
        foreach (var (text, score, isText) in new[]
        {
            ("Oslo", 0.95, true),
            ("Oslo", 0.7, true),
            ("Oslo", 0.69, false),
            ("42", 0.99, true),
            ("æø", 0.99, true),
            ("北京", 0.99, true),
            ("A", 0.99, false),
            ("A.", 0.99, false),
            ("7 -", 0.99, false),
            ("--", 0.99, false),
            (string.Empty, 0.99, false),
        })
        {
            Require(reader.IsText(Line(text, score)) == isText, $"'{text}' read at {score} is {(isText ? string.Empty : "not ")}text.");
        }
    }

    /// <summary>
    /// Norwegian lines rendered level, turned 15 degrees either way, in perspective, blurred and upside
    /// down read exactly, letter case and runs of white space aside.
    /// </summary>
    private static void ReadsRenderedNorwegianLinesExactly(PpOcrTextReader reader)
    {
        foreach (var line in NorwegianLines)
        {
            using var page = RenderText(line);
            using var wide = page.Embed(60, 80, page.Width + 120, page.Height + 160, extend: Enums.Extend.White);
            var variants = new List<(string Name, Image Picture, double Angle)>
            {
                ("level", wide.Copy(), 0),
                ("turned 15 degrees clockwise", wide.Rotate(15, background: new[] { 255d, 255d, 255d }), 15),
                ("turned 15 degrees counter-clockwise", wide.Rotate(-15, background: new[] { 255d, 255d, 255d }), -15),
                ("in perspective", Perspective(wide), double.NaN),
                ("blurred", wide.Gaussblur(1.5), 0),
                ("upside down", wide.Rot180(), 180),
            };
            foreach (var (name, picture, angle) in variants)
            {
                using (picture)
                {
                    var pixels = Pixels(picture);
                    var recognition = reader.Recognize(pixels, CancellationToken.None);
                    var read = SearchForm(string.Join('\n', recognition.Lines));
                    Require(read == SearchForm(line), $"The reader must read '{line}' {name} exactly; it read '{read}'.");
                    if (!double.IsNaN(angle))
                    {
                        var measured = recognition.Angle ?? double.NaN;
                        var difference = Math.Abs(((measured - angle + 540) % 360) - 180);
                        Require(difference < 3, $"The text angle of '{line}' {name} is {angle} degrees; got {measured:F1}.");
                    }
                }
            }
        }
    }

    private static void ReadsNoTextInBlankAndTinyPictures(PpOcrTextReader reader)
    {
        using var blank = Image.Black(800, 600, bands: 3) + 255;
        Require(reader.Recognize(Pixels(blank), CancellationToken.None) is { Lines.Count: 0, Angle: null }, "A blank page has no text and no angle.");

        // The small tier of a thin panorama can be a few pixels high: it has no text, and is no failure.
        foreach (var (width, height) in new[] { (1, 1), (256, 2), (2, 256), (39, 39) })
        {
            using var tiny = Image.Black(width, height, bands: 3) + 128;
            Require(reader.Recognize(Pixels(tiny), CancellationToken.None).Lines.Count == 0, $"A {width} x {height} picture reads as no text.");
        }

        RequireThrows<ArgumentException>(() => reader.Recognize(new BgrPixels(PpOcrTextReader.MaxDimension + 1, 1, new byte[(PpOcrTextReader.MaxDimension + 1) * 3]), CancellationToken.None), "A picture wider than the reader reads is refused.");
    }

    /// <summary>A public postcard whose caption reads "1053" and "Panorama de PARIS. — Vue sur la Seine et Passy prise en aval de la Tour Eiffel".</summary>
    private static void ReadsThePublicPostcard(PpOcrTextReader reader, string testData)
    {
        var path = Path.Combine(testData, "corpora", "import-10k", "photos", "wikimedia_commons", "geodata", ParisPanorama);
        var recognition = reader.Recognize(TextReadingReferenceTests.ReadBgr(path), CancellationToken.None);
        var read = SearchForm(string.Join('\n', recognition.Lines));
        Require(read == SearchForm("1053\nPanorama de PARIS. — Vue sur la Seine et Passy prise en aval de la Tour Eiffel"), $"The postcard's caption reads in full; the reader read '{read}'.");
        Require(recognition.Angle is { } angle && Math.Abs(angle) < 1, "The caption is level.");
    }

    /// <summary>The page seen from the side: its left edge 20% shorter than its right.</summary>
    private static Image Perspective(Image page)
    {
        var width = page.Width;
        var height = page.Height;
        // Where each output pixel comes from: the left edge squeezed about the middle, the right edge as it is.
        using var xyz = Image.Xyz(width, height);
        using var x = xyz[0].Cast(Enums.BandFormat.Float);
        using var y = xyz[1].Cast(Enums.BandFormat.Float);
        using var squeeze = (x * (-0.2 / width)) + 1.2;
        using var sourceY = ((y - (height / 2.0)) * squeeze) + (height / 2.0);
        using var index = x.Bandjoin(sourceY);
        return page.Mapim(index, interpolate: Interpolate.NewFromName("bicubic"), background: new[] { 255d, 255d, 255d }, extend: Enums.Extend.Background);
    }

    private static BgrPixels Pixels(Image image)
    {
        using var srgb = image.Colourspace(Enums.Interpretation.Srgb);
        using var bytes = srgb.Cast(Enums.BandFormat.Uchar);
        using var blue = bytes[2];
        using var green = bytes[1];
        using var red = bytes[0];
        using var bgr = blue.Bandjoin(green, red);
        return new BgrPixels(bgr.Width, bgr.Height, bgr.WriteToMemory<byte>());
    }

    /// <summary>White space runs to one space, the ends trimmed, lower case: how a reading is compared.</summary>
    private static string SearchForm(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    /// <summary>A black on white page of the text, as Minnex Photos renders its test lines.</summary>
    private static Image RenderText(string text)
    {
        using var mask = Image.Text(text, font: "sans 40", dpi: 150);
        using var ink = (mask * -1 + 255).Cast(Enums.BandFormat.Uchar);
        using var page = ink.Embed(40, 40, mask.Width + 80, mask.Height + 80, extend: Enums.Extend.White);
        return page.Colourspace(Enums.Interpretation.Srgb);
    }
}
