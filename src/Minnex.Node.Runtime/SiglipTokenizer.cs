using System.Text;
using System.Text.Json;

namespace Minnex.Node.Runtime;

/// <summary>
/// The text tokenizer of a SigLIP 2 model, read from its tokenizer.json. It implements the parts
/// that file uses: added tokens matched in the raw text, a replace normalizer, a split
/// pre-tokenizer, byte-pair encoding with byte fallback, a template that appends the end token,
/// and fixed right padding. Any other component is rejected when the file is read, so a file this
/// class cannot reproduce is never used.
/// </summary>
public sealed class SiglipTokenizer
{
    private readonly Dictionary<string, int> vocabulary;
    private readonly Dictionary<long, (int Rank, int Id)> merges;
    private readonly Dictionary<char, AddedToken[]> addedTokensByFirstChar;
    private readonly string normalizerPattern;
    private readonly string normalizerContent;
    private readonly string? splitPattern;
    private readonly int?[] byteTokens = new int?[256];
    private readonly int unknownId;
    private readonly bool fuseUnknown;
    private readonly int[] appendedIds;

    private SiglipTokenizer(
            Dictionary<string, int> vocabulary,
            Dictionary<long, (int Rank, int Id)> merges,
            AddedToken[] addedTokens,
            string normalizerPattern,
            string normalizerContent,
            string? splitPattern,
            int unknownId,
            bool fuseUnknown,
            int[] appendedIds,
            int padId,
            int? paddedLength)
    {
        this.vocabulary = vocabulary;
        this.merges = merges;
        addedTokensByFirstChar = addedTokens
                .Where(token => token.Content.Length > 0)
                .GroupBy(token => token.Content[0])
                .ToDictionary(group => group.Key, group => group.OrderByDescending(token => token.Content.Length).ToArray());
        this.normalizerPattern = normalizerPattern;
        this.normalizerContent = normalizerContent;
        this.splitPattern = splitPattern;
        this.unknownId = unknownId;
        this.fuseUnknown = fuseUnknown;
        this.appendedIds = appendedIds;
        PadId = padId;
        PaddedLength = paddedLength;
        for (var value = 0; value < 256; value++)
        {
            byteTokens[value] = vocabulary.TryGetValue($"<0x{value:X2}>", out var id) ? id : null;
        }
    }

    public int PadId { get; }

    /// <summary>The fixed length the file pads to, or null when it does not pad.</summary>
    public int? PaddedLength { get; }

    public int VocabularySize => vocabulary.Count;

    /// <summary>
    /// Reads tokenizer.json. The file is streamed: the vocabulary and the merges, which make up
    /// nearly all of it, are read without a document tree, and merges are resolved to token ids
    /// without building strings.
    /// </summary>
    public static SiglipTokenizer Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 64 });
        var sections = new Dictionary<string, JsonDocument>(StringComparer.Ordinal);
        var model = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        Dictionary<string, int>? vocabulary = null;
        Dictionary<long, (int Rank, int Id)>? merges = null;
        try
        {
            Require(reader.Read() && reader.TokenType == JsonTokenType.StartObject, "the file must hold one object");
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var section = reader.GetString()!;
                reader.Read();
                if (section == "model")
                {
                    ReadModel(ref reader, model, ref vocabulary, ref merges);
                }
                else
                {
                    sections[section] = JsonDocument.ParseValue(ref reader);
                }
            }

            Require(vocabulary is not null && merges is not null, "the model must have a vocabulary and merges");
            return Build(sections, model, vocabulary!, merges!);
        }
        finally
        {
            foreach (var document in sections.Values)
            {
                document.Dispose();
            }
        }
    }

    private static SiglipTokenizer Build(
            Dictionary<string, JsonDocument> sections,
            Dictionary<string, JsonElement> model,
            Dictionary<string, int> vocabulary,
            Dictionary<long, (int Rank, int Id)> merges)
    {
        Require(model.TryGetValue("type", out var type) && type.GetString() == "BPE", "the model must be BPE");
        Require(IsNullOrMissing(model, "dropout"), "BPE dropout is not supported");
        Require(IsNullOrMissing(model, "continuing_subword_prefix"), "a continuing subword prefix is not supported");
        Require(IsNullOrMissing(model, "end_of_word_suffix"), "an end-of-word suffix is not supported");
        Require(model.TryGetValue("byte_fallback", out var byteFallback) && byteFallback.GetBoolean(), "the model must use byte fallback");
        Require(!model.TryGetValue("ignore_merges", out var ignoreMerges) || !ignoreMerges.GetBoolean(), "ignore_merges is not supported");
        Require(sections.ContainsKey("added_tokens") && sections.ContainsKey("normalizer") && sections.ContainsKey("post_processor"), "added tokens, a normalizer and a post-processor are required");
        var root = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (name, document) in sections)
        {
            root[name] = document.RootElement;
        }

        var added = new List<AddedToken>();
        foreach (var token in root["added_tokens"].EnumerateArray())
        {
            Require(!token.GetProperty("normalized").GetBoolean(), "normalized added tokens are not supported");
            Require(!token.GetProperty("lstrip").GetBoolean() && !token.GetProperty("rstrip").GetBoolean(), "stripping added tokens is not supported");
            Require(!token.GetProperty("single_word").GetBoolean(), "single-word added tokens are not supported");
            added.Add(new AddedToken(token.GetProperty("content").GetString()!, token.GetProperty("id").GetInt32()));
        }

        var normalizer = root["normalizer"];
        Require(normalizer.GetProperty("type").GetString() == "Replace", "the normalizer must be Replace");
        var normalizerPattern = normalizer.GetProperty("pattern").GetProperty("String").GetString()!;
        var normalizerContent = normalizer.GetProperty("content").GetString()!;

        string? splitPattern = null;
        if (root.TryGetValue("pre_tokenizer", out var preTokenizer) && preTokenizer.ValueKind != JsonValueKind.Null)
        {
            Require(preTokenizer.GetProperty("type").GetString() == "Split", "the pre-tokenizer must be Split");
            Require(preTokenizer.GetProperty("behavior").GetString() == "MergedWithPrevious", "the split must merge with the previous piece");
            Require(!preTokenizer.GetProperty("invert").GetBoolean(), "an inverted split is not supported");
            splitPattern = preTokenizer.GetProperty("pattern").GetProperty("String").GetString();
            Require(!string.IsNullOrEmpty(splitPattern), "the split pattern must be a literal string");
        }

        var postProcessor = root["post_processor"];
        Require(postProcessor.GetProperty("type").GetString() == "TemplateProcessing", "the post-processor must be TemplateProcessing");
        var single = postProcessor.GetProperty("single").EnumerateArray().ToArray();
        Require(single.Length >= 1 && single[0].TryGetProperty("Sequence", out _), "the template must start with the sequence");
        var specialTokens = postProcessor.GetProperty("special_tokens");
        var appended = new List<int>();
        foreach (var piece in single.Skip(1))
        {
            Require(piece.TryGetProperty("SpecialToken", out var special), "the template may only append special tokens");
            var name = special.GetProperty("id").GetString()!;
            appended.AddRange(specialTokens.GetProperty(name).GetProperty("ids").EnumerateArray().Select(id => id.GetInt32()));
        }

        var padId = 0;
        int? paddedLength = null;
        if (root.TryGetValue("padding", out var padding) && padding.ValueKind != JsonValueKind.Null)
        {
            Require(padding.GetProperty("direction").GetString() == "Right", "only right padding is supported");
            Require(padding.GetProperty("strategy").TryGetProperty("Fixed", out var fixedLength), "only fixed-length padding is supported");
            paddedLength = fixedLength.GetInt32();
            padId = padding.GetProperty("pad_id").GetInt32();
        }

        Require(model.TryGetValue("unk_token", out var unknownToken) && unknownToken.ValueKind == JsonValueKind.String, "the model must name its unknown token");
        var unknown = unknownToken.GetString()!;
        var fuseUnknown = model.TryGetValue("fuse_unk", out var fuse) && fuse.GetBoolean();
        return new SiglipTokenizer(
                vocabulary,
                merges,
                added.ToArray(),
                normalizerPattern,
                normalizerContent,
                splitPattern,
                VocabularyId(vocabulary, unknown),
                fuseUnknown,
                appended.ToArray(),
                padId,
                paddedLength);
    }

    /// <summary>
    /// The token ids of <paramref name="text"/> with the appended end token, cut to
    /// <paramref name="maxLength"/> with the end token kept, and padded to the file's fixed length.
    /// </summary>
    public int[] Encode(string text, int? maxLength = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var ids = new List<int>();
        var start = 0;
        while (start <= text.Length)
        {
            var (matchStart, token) = NextAddedToken(text, start);
            var end = token is null ? text.Length : matchStart;
            if (end > start)
            {
                EncodeSegment(text[start..end], ids);
            }

            if (token is null)
            {
                break;
            }

            ids.Add(token.Id);
            start = matchStart + token.Content.Length;
        }

        if (maxLength is { } limit)
        {
            var keep = Math.Max(0, limit - appendedIds.Length);
            if (ids.Count > keep)
            {
                ids.RemoveRange(keep, ids.Count - keep);
            }
        }

        ids.AddRange(appendedIds);
        if (PaddedLength is { } length)
        {
            while (ids.Count < length)
            {
                ids.Add(PadId);
            }
        }

        return ids.ToArray();
    }

    /// <summary>The leftmost added token at or after <paramref name="start"/>, the longest one where several start there.</summary>
    private (int Start, AddedToken? Token) NextAddedToken(string text, int start)
    {
        for (var index = start; index < text.Length; index++)
        {
            if (!addedTokensByFirstChar.TryGetValue(text[index], out var candidates))
            {
                continue;
            }

            // Longest first.
            foreach (var token in candidates)
            {
                if (index + token.Content.Length <= text.Length
                        && string.CompareOrdinal(text, index, token.Content, 0, token.Content.Length) == 0)
                {
                    return (index, token);
                }
            }
        }

        return (text.Length, null);
    }

    private void EncodeSegment(string segment, List<int> ids)
    {
        var normalized = segment.Replace(normalizerPattern, normalizerContent, StringComparison.Ordinal);
        foreach (var word in Split(normalized))
        {
            EncodeWord(word, ids);
        }
    }

    /// <summary>Splits after each occurrence of the pattern, which stays with the piece before it.</summary>
    private IEnumerable<string> Split(string normalized)
    {
        if (splitPattern is null)
        {
            yield return normalized;
            yield break;
        }

        var start = 0;
        while (start < normalized.Length)
        {
            var match = normalized.IndexOf(splitPattern, start, StringComparison.Ordinal);
            var end = match < 0 ? normalized.Length : match + splitPattern.Length;
            yield return normalized[start..end];
            start = end;
        }
    }

    /// <summary>
    /// Byte-pair encoding of one word: each character becomes its token, or its UTF-8 byte tokens, or
    /// the unknown token; then the pair with the lowest merge rank merges first, the leftmost one
    /// among equal ranks, until no pair merges.
    /// </summary>
    private void EncodeWord(string word, List<int> ids)
    {
        var symbols = new List<Symbol>(word.Length);
        var unknownPending = false;
        var lookup = vocabulary.GetAlternateLookup<ReadOnlySpan<char>>();
        Span<byte> utf8 = stackalloc byte[4];
        Span<char> utf16 = stackalloc char[2];
        foreach (var rune in word.EnumerateRunes())
        {
            if (lookup.TryGetValue(utf16[..rune.EncodeToUtf16(utf16)], out var id))
            {
                FlushUnknown(symbols, ref unknownPending);
                Add(symbols, id);
                continue;
            }

            var length = rune.EncodeToUtf8(utf8);
            var allBytes = true;
            for (var index = 0; index < length; index++)
            {
                allBytes &= byteTokens[utf8[index]] is not null;
            }

            if (allBytes)
            {
                for (var index = 0; index < length; index++)
                {
                    Add(symbols, byteTokens[utf8[index]]!.Value);
                }

                continue;
            }

            if (!fuseUnknown)
            {
                FlushUnknown(symbols, ref unknownPending);
            }

            unknownPending = true;
        }

        FlushUnknown(symbols, ref unknownPending);
        Merge(symbols);
        foreach (var symbol in symbols)
        {
            if (symbol.Alive)
            {
                ids.Add(symbol.Id);
            }
        }
    }

    private void FlushUnknown(List<Symbol> symbols, ref bool unknownPending)
    {
        if (unknownPending)
        {
            Add(symbols, unknownId);
            unknownPending = false;
        }
    }

    private static void Add(List<Symbol> symbols, int id)
    {
        var index = symbols.Count;
        if (index > 0)
        {
            symbols[index - 1] = symbols[index - 1] with { Next = index };
        }

        symbols.Add(new Symbol(id, index - 1, -1, true));
    }

    private void Merge(List<Symbol> symbols)
    {
        var queue = new PriorityQueue<(int Position, int NewId), (int Rank, int Position)>();
        for (var index = 0; index + 1 < symbols.Count; index++)
        {
            Enqueue(queue, symbols, index, index + 1);
        }

        while (queue.TryDequeue(out var candidate, out _))
        {
            var left = symbols[candidate.Position];
            if (!left.Alive || left.Next < 0)
            {
                continue;
            }

            var right = symbols[left.Next];

            // A pair that changed since it was queued is stale.
            if (!merges.TryGetValue(Pair(left.Id, right.Id), out var merge) || merge.Id != candidate.NewId)
            {
                continue;
            }

            symbols[candidate.Position] = left with { Id = merge.Id, Next = right.Next };
            symbols[left.Next] = right with { Alive = false };
            if (right.Next >= 0)
            {
                symbols[right.Next] = symbols[right.Next] with { Previous = candidate.Position };
            }

            if (left.Previous >= 0)
            {
                Enqueue(queue, symbols, left.Previous, candidate.Position);
            }

            if (right.Next >= 0)
            {
                Enqueue(queue, symbols, candidate.Position, right.Next);
            }
        }
    }

    private void Enqueue(PriorityQueue<(int Position, int NewId), (int Rank, int Position)> queue, List<Symbol> symbols, int leftIndex, int rightIndex)
    {
        if (merges.TryGetValue(Pair(symbols[leftIndex].Id, symbols[rightIndex].Id), out var merge))
        {
            queue.Enqueue((leftIndex, merge.Id), (merge.Rank, leftIndex));
        }
    }

    private static long Pair(int left, int right) => ((long)left << 32) | (uint)right;

    /// <summary>Reads the model object: the vocabulary and merges streamed, every other value kept.</summary>
    private static void ReadModel(
            ref Utf8JsonReader reader,
            Dictionary<string, JsonElement> settings,
            ref Dictionary<string, int>? vocabulary,
            ref Dictionary<long, (int Rank, int Id)>? merges)
    {
        Require(reader.TokenType == JsonTokenType.StartObject, "the model must be an object");
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var name = reader.GetString()!;
            reader.Read();
            switch (name)
            {
                case "vocab":
                    vocabulary = ReadVocabulary(ref reader);
                    break;
                case "merges":
                    Require(vocabulary is not null, "the vocabulary must come before the merges");
                    merges = ReadMerges(ref reader, vocabulary!);
                    break;
                default:
                    settings[name] = JsonElement.ParseValue(ref reader);
                    break;
            }
        }
    }

    private static Dictionary<string, int> ReadVocabulary(ref Utf8JsonReader reader)
    {
        Require(reader.TokenType == JsonTokenType.StartObject, "the vocabulary must be an object");
        var vocabulary = new Dictionary<string, int>(capacity: 262_144, StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            var token = reader.GetString()!;
            reader.Read();
            vocabulary[token] = reader.GetInt32();
        }

        return vocabulary;
    }

    /// <summary>
    /// Merges in rank order, each as the ids of its two tokens and of the token they merge into.
    /// A merge is a pair of strings, or one string with the tokens separated by a space.
    /// </summary>
    private static Dictionary<long, (int Rank, int Id)> ReadMerges(ref Utf8JsonReader reader, Dictionary<string, int> vocabulary)
    {
        Require(reader.TokenType == JsonTokenType.StartArray, "the merges must be an array");
        var lookup = vocabulary.GetAlternateLookup<ReadOnlySpan<char>>();
        var merges = new Dictionary<long, (int Rank, int Id)>(capacity: 600_000, PairComparer.Instance);
        var buffer = new char[256];
        var rank = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            int leftLength;
            int rightLength;
            if (reader.TokenType == JsonTokenType.StartArray)
            {
                reader.Read();
                leftLength = CopyString(ref reader, ref buffer, 0);
                reader.Read();
                rightLength = CopyString(ref reader, ref buffer, leftLength);
                Require(reader.Read() && reader.TokenType == JsonTokenType.EndArray, "a merge must be a pair of tokens");
            }
            else
            {
                var length = CopyString(ref reader, ref buffer, 0);
                var space = buffer.AsSpan(0, length).IndexOf(' ');
                Require(space > 0, "a merge has no separator");
                buffer.AsSpan(space + 1, length - space - 1).CopyTo(buffer.AsSpan(space));
                leftLength = space;
                rightLength = length - space - 1;
            }

            var left = TokenId(lookup, buffer.AsSpan(0, leftLength));
            var right = TokenId(lookup, buffer.AsSpan(leftLength, rightLength));
            merges[Pair(left, right)] = (rank++, TokenId(lookup, buffer.AsSpan(0, leftLength + rightLength)));
        }

        return merges;
    }

    /// <summary>Copies the current string token at <paramref name="offset"/>, growing the buffer when needed.</summary>
    private static int CopyString(ref Utf8JsonReader reader, ref char[] buffer, int offset)
    {
        Require(reader.TokenType == JsonTokenType.String, "merge tokens must be strings");

        // A string's UTF-16 length never exceeds its UTF-8 byte length.
        var bytes = reader.HasValueSequence ? checked((int)reader.ValueSequence.Length) : reader.ValueSpan.Length;
        if (offset + bytes > buffer.Length)
        {
            Array.Resize(ref buffer, Math.Max(offset + bytes, buffer.Length * 2));
        }

        return reader.CopyString(buffer.AsSpan(offset));
    }

    private static int TokenId(Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> lookup, ReadOnlySpan<char> token) =>
            lookup.TryGetValue(token, out var id)
                    ? id
                    : throw new InvalidDataException($"tokenizer.json names the token '{token}', which is not in its vocabulary.");

    private static int VocabularyId(Dictionary<string, int> vocabulary, string token) =>
            vocabulary.TryGetValue(token, out var id)
                    ? id
                    : throw new InvalidDataException($"tokenizer.json names the token '{token}', which is not in its vocabulary.");

    private static bool IsNullOrMissing(Dictionary<string, JsonElement> settings, string property) =>
            !settings.TryGetValue(property, out var value) || value.ValueKind == JsonValueKind.Null;

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new NotSupportedException($"tokenizer.json is not supported: {message}.");
        }
    }

    private sealed record AddedToken(string Content, int Id);

    private readonly record struct Symbol(int Id, int Previous, int Next, bool Alive);

    /// <summary>
    /// Hashes a token pair with a multiplicative mix. The default hash of a long folds its halves
    /// together, which for two token ids of 18 bits leaves most of the 580,000 merges in shared buckets.
    /// </summary>
    private sealed class PairComparer : IEqualityComparer<long>
    {
        public static readonly PairComparer Instance = new();

        public bool Equals(long x, long y) => x == y;

        public int GetHashCode(long pair) => (int)(((ulong)pair * 0x9E3779B97F4A7C15UL) >> 32);
    }
}
