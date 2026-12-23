using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Minnex.Node.Runtime;

/// <summary>
/// The XLM-RoBERTa tokenizer of multilingual-e5-small, read from tokenizer.json (from spike W1.7 d, where it gave the
/// Hugging Face ids for 16,371 of 16,371 texts). It follows the Hugging Face
/// tokenizers library: the Precompiled normalizer (SentencePiece's charsmap, a darts-clone trie, applied
/// per grapheme), the Replace of runs of spaces, the Metaspace pre-tokenizer, the Unigram model with
/// Viterbi search (ties keep the earlier path, unknown characters fused), and the &lt;s&gt; ... &lt;/s&gt; template.
/// Any other component is rejected.
/// </summary>
public sealed class UnigramTokenizer
{
    private const char Metaspace = '▁';
    private const double UnknownPenalty = 10.0;

    private readonly uint[] trie;
    private readonly byte[] normalized;
    private readonly Regex replacePattern;
    private readonly string replaceContent;
    private readonly Dictionary<string, int> ids = new(StringComparer.Ordinal);
    private readonly double[] scores;
    private readonly int unknownId;
    private readonly double unknownScore;
    private readonly PieceTrie pieces = new();
    private readonly int maxPieceLength;

    public int BosId { get; }

    public int EosId { get; }

    public int PadId { get; }

    public UnigramTokenizer(string path)
        : this(File.ReadAllBytes(path))
    {
    }

    public UnigramTokenizer(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var normalizer = root.GetProperty("normalizer");
        Require(normalizer.GetProperty("type").GetString() == "Sequence", "normalizer Sequence");
        var steps = normalizer.GetProperty("normalizers").EnumerateArray().ToArray();
        Require(steps.Length == 2 && steps[0].GetProperty("type").GetString() == "Precompiled" && steps[1].GetProperty("type").GetString() == "Replace", "Precompiled then Replace");
        var charsmap = Convert.FromBase64String(steps[0].GetProperty("precompiled_charsmap").GetString()!);
        var trieSize = BitConverter.ToInt32(charsmap, 0);
        trie = new uint[trieSize / 4];
        Buffer.BlockCopy(charsmap, 4, trie, 0, trieSize);
        normalized = charsmap[(4 + trieSize)..];
        replacePattern = new Regex(steps[1].GetProperty("pattern").GetProperty("Regex").GetString()!, RegexOptions.CultureInvariant);
        replaceContent = steps[1].GetProperty("content").GetString()!;

        var pre = root.GetProperty("pre_tokenizer");
        Require(pre.GetProperty("type").GetString() == "Metaspace" && pre.GetProperty("replacement").GetString() == "▁", "Metaspace pre-tokenizer");

        var model = root.GetProperty("model");
        Require(model.GetProperty("type").GetString() == "Unigram", "Unigram model");
        Require(!model.TryGetProperty("byte_fallback", out var fallback) || fallback.ValueKind != JsonValueKind.True, "no byte fallback");
        unknownId = model.GetProperty("unk_id").GetInt32();
        var vocab = model.GetProperty("vocab").EnumerateArray().ToArray();
        scores = new double[vocab.Length];
        var minScore = double.MaxValue;
        for (var id = 0; id < vocab.Length; id++)
        {
            var piece = vocab[id][0].GetString()!;
            scores[id] = vocab[id][1].GetDouble();
            minScore = Math.Min(minScore, scores[id]);
            ids.TryAdd(piece, id);
            if (id != unknownId)
            {
                pieces.Add(piece, id);
                maxPieceLength = Math.Max(maxPieceLength, piece.Length);
            }
        }

        unknownScore = minScore - UnknownPenalty;
        BosId = ids["<s>"];
        EosId = ids["</s>"];
        PadId = ids["<pad>"];
    }

    /// <summary>Token ids with &lt;s&gt; and &lt;/s&gt;, truncated to <paramref name="maxLength"/> ids.</summary>
    public int[] Encode(string text, int maxLength = 512)
    {
        var result = new List<int> { BosId };
        var text2 = replacePattern.Replace(Normalize(text), replaceContent);
        if (text2.Length > 0)
        {
            // Metaspace: spaces become U+2581, one is put in front, and each word starts at a U+2581.
            var spaced = text2.Replace(' ', Metaspace);
            if (spaced[0] != Metaspace)
            {
                spaced = Metaspace + spaced;
            }

            var start = 0;
            for (var i = 1; i <= spaced.Length; i++)
            {
                if (i == spaced.Length || spaced[i] == Metaspace)
                {
                    Viterbi(spaced.AsSpan(start, i - start), result);
                    start = i;
                }
            }
        }

        if (result.Count > maxLength - 1)
        {
            result.RemoveRange(maxLength - 1, result.Count - (maxLength - 1));
        }

        result.Add(EosId);
        return result.ToArray();
    }

    private void Viterbi(ReadOnlySpan<char> word, List<int> output)
    {
        var n = word.Length;
        var bestScore = new double[n + 1];
        var bestStart = new int[n + 1];
        var bestId = new int[n + 1];
        Array.Fill(bestStart, -1);
        bestStart[0] = 0;
        for (var start = 0; start < n; start++)
        {
            if (bestStart[start] < 0)
            {
                continue;
            }

            var charLength = char.IsHighSurrogate(word[start]) && start + 1 < n && char.IsLowSurrogate(word[start + 1]) ? 2 : 1;
            var hasSingle = false;
            var node = pieces.Root;
            for (var end = start; end < n && end - start < maxPieceLength; end++)
            {
                if (!node.Children.TryGetValue(word[end], out node))
                {
                    break;
                }

                if (node.Id >= 0)
                {
                    var length = end + 1 - start;
                    var candidate = bestScore[start] + scores[node.Id];
                    if (bestStart[end + 1] < 0 || candidate > bestScore[end + 1])
                    {
                        bestScore[end + 1] = candidate;
                        bestStart[end + 1] = start;
                        bestId[end + 1] = node.Id;
                    }

                    hasSingle |= length == charLength;
                }
            }

            if (!hasSingle)
            {
                var target = start + charLength;
                var candidate = bestScore[start] + unknownScore;
                if (bestStart[target] < 0 || candidate > bestScore[target])
                {
                    bestScore[target] = candidate;
                    bestStart[target] = start;
                    bestId[target] = unknownId;
                }
            }
        }

        // Back from the end; consecutive unknown pieces are fused into one.
        var reversed = new List<int>();
        var position = n;
        var previousUnknown = false;
        while (position > 0)
        {
            var id = bestId[position];
            if (!(id == unknownId && previousUnknown))
            {
                reversed.Add(id);
            }

            previousUnknown = id == unknownId;
            position = bestStart[position];
        }

        for (var i = reversed.Count - 1; i >= 0; i--)
        {
            output.Add(reversed[i]);
        }
    }

    /// <summary>The Precompiled normalizer: each grapheme shorter than 6 UTF-8 bytes is looked up whole, else each character.</summary>
    public string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        var enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            var grapheme = enumerator.GetTextElement();
            if (Encoding.UTF8.GetByteCount(grapheme) < 6 && Transform(grapheme) is { } whole)
            {
                builder.Append(whole);
                continue;
            }

            for (var i = 0; i < grapheme.Length;)
            {
                var length = char.IsSurrogatePair(grapheme, i) ? 2 : 1;
                var part = grapheme.Substring(i, length);
                builder.Append(Transform(part) ?? part);
                i += length;
            }
        }

        return builder.ToString();
    }

    /// <summary>The first (shortest) key of the darts-clone trie that is a prefix of the bytes, as the Rust crate does.</summary>
    private string? Transform(string chunk)
    {
        var key = Encoding.UTF8.GetBytes(chunk);
        uint nodePos = 0;
        var unit = trie[nodePos];
        nodePos ^= Offset(unit);
        foreach (var c in key)
        {
            if (c == 0)
            {
                break;
            }

            nodePos ^= c;
            unit = trie[nodePos];
            if (Label(unit) != c)
            {
                return null;
            }

            nodePos ^= Offset(unit);
            if (((unit >> 8) & 1) == 1)
            {
                var index = (int)(trie[nodePos] & 0x7FFFFFFF);
                var end = index;
                while (end < normalized.Length && normalized[end] != 0)
                {
                    end++;
                }

                return Encoding.UTF8.GetString(normalized, index, end - index);
            }
        }

        return null;
    }

    private static uint Offset(uint unit) => (unit >> 10) << (int)((unit & (1u << 9)) >> 6);

    private static uint Label(uint unit) => unit & ((1u << 31) | 0xFF);

    private static void Require(bool condition, string what)
    {
        if (!condition)
        {
            throw new InvalidDataException($"tokenizer.json: expected {what}.");
        }
    }

    private sealed class PieceTrie
    {
        public Node Root { get; } = new();

        public void Add(string piece, int id)
        {
            var node = Root;
            foreach (var c in piece)
            {
                if (!node.Children.TryGetValue(c, out var next))
                {
                    next = new Node();
                    node.Children[c] = next;
                }

                node = next;
            }

            if (node.Id < 0)
            {
                node.Id = id;
            }
        }

        public sealed class Node
        {
            public Dictionary<char, Node> Children { get; } = new();

            public int Id { get; set; } = -1;
        }
    }
}
