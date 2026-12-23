using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Minnex.Node.Runtime;

/// <summary>
/// The three models text reading runs, each verified against its pins: the text detector, the
/// text-line orientation classifier and the text recognizer, with the recognizer's characters.
/// </summary>
public sealed class TextReadingModels
{
    private TextReadingModels(VerifiedModel detector, VerifiedModel orientation, VerifiedModel recognizer, TextRecognitionCharacters characters, int turnedClass)
    {
        Detector = detector;
        Orientation = orientation;
        Recognizer = recognizer;
        Characters = characters;
        TurnedClass = turnedClass;
    }

    public VerifiedModel Detector { get; }

    public VerifiedModel Orientation { get; }

    public VerifiedModel Recognizer { get; }

    /// <summary>What each output class of the recognizer writes.</summary>
    public TextRecognitionCharacters Characters { get; }

    /// <summary>The orientation classifier's output class of a line upside down.</summary>
    public int TurnedClass { get; }

    /// <summary>
    /// The identity recorded with each reading: every model id with the start of its pinned revision.
    /// </summary>
    public string Identity => string.Join(' ', new[] { Detector, Orientation, Recognizer }.Select(model => model.Definition.Revision is { } revision ? $"{model.Id}@{revision[..Math.Min(12, revision.Length)]}" : model.Id));

    /// <summary>
    /// Verifies the catalog's text reading models in <paramref name="registry"/> and reads the
    /// recognizer's characters. Throws <see cref="ModelUnavailableException"/> when a model is not
    /// installed or does not match its pins.
    /// </summary>
    public static TextReadingModels Load(ModelRegistry registry, CancellationToken cancellationToken = default) => Load(
            registry.Verify(ModelCatalog.TextDetectorId, cancellationToken),
            registry.Verify(ModelCatalog.TextLineOrientationId, cancellationToken),
            registry.Verify(ModelCatalog.TextRecognizerId, cancellationToken));

    /// <summary>The text reading of three verified models, for example another detector of the same kind.</summary>
    public static TextReadingModels Load(VerifiedModel detector, VerifiedModel orientation, VerifiedModel recognizer, VerifiedModel? charactersFrom = null)
    {
        ArgumentNullException.ThrowIfNull(detector);
        ArgumentNullException.ThrowIfNull(orientation);
        ArgumentNullException.ThrowIfNull(recognizer);
        Require(detector, ModelKind.TextDetector);
        Require(orientation, ModelKind.TextLineOrientation);
        Require(recognizer, ModelKind.TextRecognizer);
        var characters = TextRecognitionCharacters.Read((charactersFrom ?? recognizer).PathOf(ModelFileRole.Config));
        var labels = ModelConfigLists.Read(orientation.PathOf(ModelFileRole.Config), "label_list");
        var turnedClass = labels.IndexOf("180_degree");
        if (labels.Count != 2 || turnedClass < 0)
        {
            throw new InvalidDataException($"{orientation.Definition.DisplayName}: the labels must be 0_degree and 180_degree; got {string.Join(", ", labels)}.");
        }

        return new TextReadingModels(detector, orientation, recognizer, characters, turnedClass);
    }

    private static void Require(VerifiedModel model, ModelKind kind)
    {
        if (model.Definition.Kind != kind)
        {
            throw new ArgumentException($"Model '{model.Id}' is not a {kind}.", nameof(model));
        }
    }
}

/// <summary>
/// What each output class of a CTC text recognizer writes: class 0 is the blank, class i the entry
/// i - 1 of the character dictionary, and the class after the last entry a space.
/// </summary>
public sealed class TextRecognitionCharacters
{
    private TextRecognitionCharacters(IReadOnlyList<string> entries)
    {
        Entries = entries;
    }

    /// <summary>The dictionary: each entry is one character, which may take two UTF-16 units.</summary>
    public IReadOnlyList<string> Entries { get; }

    /// <summary>The recognizer's output classes: the blank, the entries and the space.</summary>
    public int ClassCount => Entries.Count + 2;

    /// <summary>Reads the <c>character_dict</c> list of a recognizer's inference.yml.</summary>
    public static TextRecognitionCharacters Read(string path)
    {
        var entries = ModelConfigLists.Read(path, "character_dict");
        if (entries.Count == 0)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} has no character_dict entries.");
        }

        return new TextRecognitionCharacters(entries);
    }

    /// <summary>What class <paramref name="index"/> (1 or more) writes.</summary>
    public string Of(int index) => index == Entries.Count + 1 ? " " : Entries[index - 1];
}

/// <summary>
/// Lists of scalars in the inference.yml files of the text models, as PyYAML writes them: a key on
/// its own line followed by one "- value" line per entry, where a value is plain, single-quoted
/// (two quotes stand for one) or double-quoted with backslash escapes.
/// </summary>
public static class ModelConfigLists
{
    private static readonly Regex Entry = new("^(?<indent> *)- (?<value>.*)$", RegexOptions.CultureInvariant);

    /// <summary>The entries of the first list under <paramref name="key"/>; none when the key is missing.</summary>
    public static List<string> Read(string path, string key)
    {
        var lines = File.ReadAllLines(path, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true));
        var entries = new List<string>();
        var start = Array.FindIndex(lines, line => line.Trim(' ') == key + ":");
        if (start < 0)
        {
            return entries;
        }

        for (var index = start + 1; index < lines.Length; index++)
        {
            var match = Entry.Match(lines[index]);
            if (!match.Success)
            {
                break;
            }

            entries.Add(Scalar(match.Groups["value"].Value, path, index + 1));
        }

        return entries;
    }

    internal static string Scalar(string value, string path, int line)
    {
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'')
        {
            return value[1..^1].Replace("''", "'", StringComparison.Ordinal);
        }

        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            return DoubleQuoted(value[1..^1], path, line);
        }

        if (value.Length == 0 || value[0] is '\'' or '"')
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} line {line}: '{value}' is not a scalar this reader knows.");
        }

        return value;
    }

    private static string DoubleQuoted(string body, string path, int line)
    {
        var builder = new StringBuilder(body.Length);
        for (var index = 0; index < body.Length; index++)
        {
            if (body[index] != '\\')
            {
                builder.Append(body[index]);
                continue;
            }

            if (++index >= body.Length)
            {
                throw new InvalidDataException($"{Path.GetFileName(path)} line {line}: an escape ends the value.");
            }

            switch (body[index])
            {
                case '\\': builder.Append('\\'); break;
                case '"': builder.Append('"'); break;
                case '/': builder.Append('/'); break;
                case ' ': builder.Append(' '); break;
                case '0': builder.Append('\0'); break;
                case 'a': builder.Append('\a'); break;
                case 'b': builder.Append('\b'); break;
                case 't': builder.Append('\t'); break;
                case 'n': builder.Append('\n'); break;
                case 'v': builder.Append('\v'); break;
                case 'f': builder.Append('\f'); break;
                case 'r': builder.Append('\r'); break;
                case 'e': builder.Append('\u001b'); break;
                case 'N': builder.Append('\u0085'); break;
                case '_': builder.Append('\u00a0'); break;
                case 'L': builder.Append('\u2028'); break;
                case 'P': builder.Append('\u2029'); break;
                case 'x': builder.Append(CodePoint(body, ref index, 2, path, line)); break;
                case 'u': builder.Append(CodePoint(body, ref index, 4, path, line)); break;
                case 'U': builder.Append(CodePoint(body, ref index, 8, path, line)); break;
                default: throw new InvalidDataException($"{Path.GetFileName(path)} line {line}: the escape \\{body[index]} is not known.");
            }
        }

        return builder.ToString();
    }

    private static string CodePoint(string body, ref int index, int digits, string path, int line)
    {
        if (index + digits > body.Length - 1)
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} line {line}: a \\{body[index]} escape needs {digits} hexadecimal digits.");
        }

        var hex = body.Substring(index + 1, digits);
        if (!int.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
        {
            throw new InvalidDataException($"{Path.GetFileName(path)} line {line}: '{hex}' is not hexadecimal.");
        }

        index += digits;
        return char.ConvertFromUtf32(value);
    }
}
