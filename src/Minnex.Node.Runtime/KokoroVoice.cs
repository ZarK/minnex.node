using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.ML.OnnxRuntime;

namespace Minnex.Node.Runtime;

/// <summary>
/// Kokoro on ONNX Runtime on the CPU, because it stops the process on the WebGPU plugin (spike W1.7 b). English text becomes
/// phonemes through misaki's dictionaries, with no espeak-ng. A word outside them is read by its parts, or by simple rules
/// of English spelling; an acronym is read letter by letter.
/// </summary>
public sealed partial class KokoroVoice
{
    public const int SampleRate = 24000;
    public const string DefaultVoice = "af_heart";

    private const int MostTokens = 510;
    private const int StyleSize = 256;

    /// <summary>A long sentence is spoken clause by clause, so that its first sound comes soon.</summary>
    private const int LongSentence = 40;

    private readonly ModelRuntime runtime;
    private readonly string modelPath;
    private readonly string folder;
    private readonly Dictionary<string, int> vocabulary;
    private readonly Dictionary<string, string> lexicon = new(StringComparer.Ordinal);

    public KokoroVoice(ModelRuntime runtime, VerifiedModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        this.runtime = runtime;
        modelPath = model.PathOf(ModelFileRole.Model);
        folder = model.Directory;
        using var tokenizer = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "tokenizer.json")));
        vocabulary = tokenizer.RootElement.GetProperty("model").GetProperty("vocab").EnumerateObject().ToDictionary(pair => pair.Name, pair => pair.Value.ValueKind == JsonValueKind.Array ? pair.Value[0].GetInt32() : pair.Value.GetInt32());
        foreach (var file in new[] { "us_gold.json", "us_silver.json" })
        {
            using var words = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, file)));
            foreach (var word in words.RootElement.EnumerateObject())
            {
                var phonemes = word.Value.ValueKind == JsonValueKind.String ? word.Value.GetString()
                    : word.Value.TryGetProperty("DEFAULT", out var common) ? common.GetString() : null;
                if (phonemes is not null) lexicon.TryAdd(word.Name, phonemes);
            }
        }
    }

    /// <summary>The voices in the pack.</summary>
    public IReadOnlyList<string> Voices =>
        Directory.EnumerateFiles(Path.Combine(folder, "voices"), "*.bin").Select(file => Path.GetFileNameWithoutExtension(file)).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Loads the model, so that the first answer of a live session does not wait for it.</summary>
    public Task LoadAsync(ModelWorkPriority priority, CancellationToken cancellationToken = default) =>
        runtime.RunAsync(modelPath, priority, (_, _) => 0, cancellationToken, onCpu: true);

    /// <summary>The sound of each sentence as soon as it is ready, so that a caller can play the first one at once.</summary>
    public async IAsyncEnumerable<float[]> SpeakAsync(string text, string? voice, double speed, ModelWorkPriority priority, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var name = voice ?? DefaultVoice;
        if (name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_') || !File.Exists(Path.Combine(folder, "voices", name + ".bin")))
            throw new ArgumentException($"There is no voice {name}.", nameof(voice));
        var styles = await File.ReadAllBytesAsync(Path.Combine(folder, "voices", name + ".bin"), cancellationToken).ConfigureAwait(false);
        foreach (var sentence in Sentences(text))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var ids in Parts(Ids(sentence)))
            {
                var style = new float[StyleSize];
                Buffer.BlockCopy(styles, Math.Min(ids.Length - 2, styles.Length / (StyleSize * 4) - 1) * StyleSize * 4, style, 0, StyleSize * 4);
                yield return await runtime.RunAsync(modelPath, priority, (session, options) =>
                {
                    float[] rate = [(float)speed];
                    using var input = OrtValue.CreateTensorValueFromMemory(ids, [1, ids.Length]);
                    using var chosen = OrtValue.CreateTensorValueFromMemory(style, [1, StyleSize]);
                    using var pace = OrtValue.CreateTensorValueFromMemory(rate, [1]);
                    using var run = session.Run(options, ["input_ids", "style", "speed"], [input, chosen, pace], session.OutputNames);
                    return run[0].GetTensorDataAsSpan<float>().ToArray();
                }, cancellationToken, onCpu: true).ConfigureAwait(false);
            }
        }
    }

    [GeneratedRegex(@"(?<=[.!?…])\s+|\n+", RegexOptions.CultureInvariant)]
    private static partial Regex SentenceEnd();

    [GeneratedRegex(@"\d+|[\p{L}\p{M}']+|[.,!?;:—…]", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    internal static IEnumerable<string> Sentences(string text) =>
        SentenceEnd().Split(text).Select(sentence => sentence.Trim()).Where(sentence => sentence.Length > 0).SelectMany(Clauses);

    private static IEnumerable<string> Clauses(string sentence)
    {
        var start = 0;
        foreach (Match mark in ClauseEnd().Matches(sentence))
        {
            var end = mark.Index + mark.Length;
            if (end - start < LongSentence || sentence.Length - end < LongSentence / 2) continue;
            yield return sentence[start..end].Trim();
            start = end;
        }
        yield return sentence[start..].Trim();
    }

    [GeneratedRegex(@"[,;:—]\s", RegexOptions.CultureInvariant)]
    private static partial Regex ClauseEnd();

    /// <summary>The token ids of a sentence, with 0 at each end, as the model takes them.</summary>
    internal long[] Ids(string sentence)
    {
        var ids = new List<long> { 0 };
        var first = true;
        foreach (Match match in Words().Matches(sentence.Replace('’', '\'')))
        {
            var word = match.Value;
            if (word.Length == 1 && vocabulary.TryGetValue(word, out var mark) && !char.IsLetterOrDigit(word[0]))
            {
                ids.Add(mark);
                continue;
            }
            if (!first && vocabulary.TryGetValue(" ", out var space)) ids.Add(space);
            first = false;
            foreach (var rune in Phonemes(word).EnumerateRunes())
            {
                if (vocabulary.TryGetValue(rune.ToString(), out var id)) ids.Add(id);
            }
        }
        ids.Add(0);
        return ids.ToArray();
    }

    /// <summary>The phonemes of a word: the dictionary, a number said out, known parts, or the names of its letters.</summary>
    internal string Phonemes(string word)
    {
        if (word.All(char.IsAsciiDigit) && long.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return string.Join(' ', NumberWords(number).Select(Phonemes));
        foreach (var form in new[] { word, word.ToLowerInvariant(), Capitalized(word), word.ToUpperInvariant() })
        {
            if (lexicon.TryGetValue(form, out var known)) return known;
        }
        var lower = word.ToLowerInvariant();
        foreach (var (ending, sound) in new[] { ("'s", "z"), ("s", "z"), ("es", "ᵻz"), ("ed", "d"), ("ing", "ɪŋ"), ("ly", "li"), ("er", "ɚ") })
        {
            if (lower.EndsWith(ending, StringComparison.Ordinal) && lower.Length > ending.Length + 2)
            {
                var stem = lower[..^ending.Length];
                if (lexicon.TryGetValue(stem, out var part)) return part + sound;
            }
        }
        return word.Length <= 5 && word.All(char.IsUpper) ? Letters(word) : Spelled(lower);
    }

    private string Letters(string word)
    {
        var letters = new StringBuilder();
        foreach (var letter in word)
        {
            if (lexicon.TryGetValue(char.ToUpperInvariant(letter).ToString(CultureInfo.InvariantCulture), out var name) || lexicon.TryGetValue(char.ToLowerInvariant(letter).ToString(CultureInfo.InvariantCulture), out name))
                letters.Append(name).Append(' ');
        }
        return letters.ToString().TrimEnd();
    }

    /// <summary>The longest spellings first. The sounds are misaki's symbols: A for the vowel of day, O of go, I of my, W of now.</summary>
    private static readonly (string Spelling, string Sound)[] Spellings =
    [
        ("tion", "ʃən"), ("sion", "ʒən"), ("ough", "O"), ("igh", "I"), ("tch", "ʧ"), ("dge", "ʤ"), ("ee", "i"), ("ea", "i"), ("oo", "u"), ("ai", "A"), ("ay", "A"), ("oa", "O"), ("ow", "O"),
        ("ou", "W"), ("oi", "Y"), ("oy", "Y"), ("au", "ɔ"), ("aw", "ɔ"), ("ar", "ɑɹ"), ("or", "ɔɹ"), ("er", "ɜɹ"), ("ir", "ɜɹ"), ("ur", "ɜɹ"), ("sh", "ʃ"), ("ch", "ʧ"), ("th", "θ"), ("ph", "f"),
        ("wh", "w"), ("ck", "k"), ("ng", "ŋ"), ("qu", "kw"), ("kn", "n"), ("wr", "ɹ"), ("a", "æ"), ("e", "ɛ"), ("i", "ɪ"), ("o", "ɑ"), ("u", "ʌ"), ("y", "i"), ("b", "b"), ("c", "k"), ("d", "d"),
        ("f", "f"), ("g", "ɡ"), ("h", "h"), ("j", "ʤ"), ("k", "k"), ("l", "l"), ("m", "m"), ("n", "n"), ("p", "p"), ("q", "k"), ("r", "ɹ"), ("s", "s"), ("t", "t"), ("v", "v"), ("w", "w"), ("x", "ks"), ("z", "z"),
    ];

    /// <summary>A word that no dictionary knows, by simple rules of spelling, with the stress on its first vowel.</summary>
    internal static string Spelled(string word)
    {
        var sound = new StringBuilder();
        var stressed = false;
        for (var at = 0; at < word.Length;)
        {
            // A last e is silent after a consonant.
            if (word[at] == 'e' && at == word.Length - 1 && at > 0) break;
            var (spelling, phonemes) = Spellings.FirstOrDefault(s => string.CompareOrdinal(word, at, s.Spelling, 0, s.Spelling.Length) == 0);
            if (spelling is null)
            {
                at++;
                continue;
            }
            if (!stressed && phonemes.Any(c => "æɛɪɑʌiAOIWYuɔɜ".Contains(c)))
            {
                sound.Append('ˈ');
                stressed = true;
            }
            sound.Append(phonemes);
            at += spelling.Length;
        }
        return sound.ToString();
    }

    private static string Capitalized(string word) => word.Length == 0 ? word : char.ToUpperInvariant(word[0]) + word[1..].ToLowerInvariant();

    internal static IEnumerable<string> NumberWords(long number)
    {
        string[] ones = ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen"];
        string[] tens = ["", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];
        if (number < 20)
        {
            yield return ones[number];
            yield break;
        }
        foreach (var (size, word) in new[] { (1_000_000_000L, "billion"), (1_000_000L, "million"), (1000L, "thousand"), (100L, "hundred") })
        {
            if (number < size) continue;
            foreach (var part in NumberWords(number / size)) yield return part;
            yield return word;
            if (number % size > 0)
            {
                foreach (var part in NumberWords(number % size)) yield return part;
            }
            yield break;
        }
        yield return tens[number / 10];
        if (number % 10 > 0) yield return ones[number % 10];
    }

    /// <summary>A sentence that is too long for one run, in parts that each start and end with 0.</summary>
    private static IEnumerable<long[]> Parts(long[] ids)
    {
        if (ids.Length <= MostTokens + 2)
        {
            yield return ids;
            yield break;
        }
        for (var start = 1; start < ids.Length - 1; start += MostTokens)
        {
            var part = ids[start..Math.Min(start + MostTokens, ids.Length - 1)];
            yield return [0, .. part, 0];
        }
    }
}
