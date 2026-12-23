using System.Numerics;
using System.Text;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;

namespace Minnex.Node.Runtime;

/// <summary>What Whisper heard, and the language that it heard it in.</summary>
public sealed record Transcript(string Text, string Language, double Seconds);

/// <summary>
/// Whisper on ONNX Runtime on the CPU, with no other speech library: the log-mel features of the Whisper paper's code, the
/// encoder, and greedy decoding with the merged decoder. Long sound is cut at the pauses that Silero VAD finds.
/// </summary>
public sealed class WhisperTranscriber
{
    private const int Rate = 16000;
    private const int FftSize = 400;
    private const int Hop = 160;
    private const int Frames = 3000;
    private const int ChunkSamples = Frames * Hop;
    private const int MostTokens = 440;

    private readonly ModelRuntime runtime;
    private readonly string encoderPath;
    private readonly string decoderPath;
    private readonly SileroVoiceActivity voiceActivity;
    private readonly string[] tokens;
    private readonly Dictionary<string, int> special;
    private readonly HashSet<int> suppressed;
    private readonly int[] suppressedAtBegin;
    private readonly int[] languages;
    private readonly int mels;
    private readonly float[,] filters;

    public WhisperTranscriber(ModelRuntime runtime, VerifiedModel model, VerifiedModel voiceActivityModel)
    {
        ArgumentNullException.ThrowIfNull(model);
        this.runtime = runtime;
        encoderPath = model.PathOf(ModelFileRole.Encoder);
        decoderPath = model.PathOf(ModelFileRole.Decoder);
        voiceActivity = new SileroVoiceActivity(runtime, voiceActivityModel);
        var folder = model.Directory;
        special = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllBytes(Path.Combine(folder, "added_tokens.json")))!;
        var vocabulary = JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllBytes(Path.Combine(folder, "vocab.json")))!;
        tokens = new string[Math.Max(vocabulary.Values.Max(), special.Values.Max()) + 1];
        foreach (var (token, id) in vocabulary)
        {
            tokens[id] = token;
            // The smaller models keep <|endoftext|> in the vocabulary.
            if (token.StartsWith("<|", StringComparison.Ordinal)) special.TryAdd(token, id);
        }
        using var generation = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "generation_config.json")));
        var root = generation.RootElement;
        suppressed = [.. root.GetProperty("suppress_tokens").EnumerateArray().Select(token => token.GetInt32())];
        suppressedAtBegin = [.. root.GetProperty("begin_suppress_tokens").EnumerateArray().Select(token => token.GetInt32())];
        languages = [.. root.GetProperty("lang_to_id").EnumerateObject().Select(language => language.Value.GetInt32())];
        using var preprocessor = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(folder, "preprocessor_config.json")));
        mels = preprocessor.RootElement.GetProperty("feature_size").GetInt32();
        filters = MelFilters(mels);
    }

    /// <summary>Loads the models, so that the first turn of a live session does not wait for them.</summary>
    public async Task LoadAsync(ModelWorkPriority priority, CancellationToken cancellationToken = default)
    {
        await runtime.RunAsync(encoderPath, priority, (_, _) => 0, cancellationToken, onCpu: true).ConfigureAwait(false);
        await runtime.RunAsync(decoderPath, priority, (_, _) => 0, cancellationToken, onCpu: true).ConfigureAwait(false);
    }

    /// <param name="language">An ISO 639-1 code, or null to detect it from the first speech.</param>
    public async Task<Transcript> TranscribeAsync(float[] samples, int rate, string? language, ModelWorkPriority priority, CancellationToken cancellationToken = default)
    {
        if (language is not null && !(special.TryGetValue($"<|{language}|>", out var id) && languages.Contains(id)))
            throw new ArgumentException($"Whisper has no language {language}. Give an ISO 639-1 code in lower case, or leave it out.", nameof(language));
        var sound = AudioSamples.Resample(samples, rate, Rate);
        var speech = await voiceActivity.SegmentsAsync(sound, priority, cancellationToken).ConfigureAwait(false);
        var seconds = sound.Length / (double)Rate;
        if (speech.Count == 0) return new Transcript("", language ?? "", seconds);
        var text = new StringBuilder();
        foreach (var (start, end) in Chunks(speech))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var features = LogMel(sound.AsSpan(start, end - start));
            var (state, shape) = await runtime.RunAsync(encoderPath, priority, (session, options) =>
            {
                using var input = OrtValue.CreateTensorValueFromMemory(features, [1, mels, Frames]);
                using var encoded = session.Run(options, ["input_features"], [input], session.OutputNames);
                return (encoded[0].GetTensorDataAsSpan<float>().ToArray(), encoded[0].GetTensorTypeAndShape().Shape);
            }, cancellationToken, onCpu: true).ConfigureAwait(false);
            var (read, heard) = await Decode(state, shape, language, priority, cancellationToken).ConfigureAwait(false);
            language ??= heard;
            text.Append(read);
        }
        return new Transcript(text.ToString().Trim(), language ?? "", seconds);
    }

    /// <summary>Joins segments into chunks that the model takes whole, and cuts a segment that is longer than one chunk.</summary>
    private static IEnumerable<(int Start, int End)> Chunks(IReadOnlyList<(int Start, int End)> speech)
    {
        var start = speech[0].Start;
        var end = speech[0].End;
        foreach (var (first, last) in speech.Skip(1))
        {
            if (last - start <= ChunkSamples)
            {
                end = last;
                continue;
            }
            foreach (var chunk in Cut(start, end)) yield return chunk;
            (start, end) = (first, last);
        }
        foreach (var chunk in Cut(start, end)) yield return chunk;
    }

    private static IEnumerable<(int Start, int End)> Cut(int start, int end)
    {
        for (; start < end; start += ChunkSamples) yield return (start, Math.Min(start + ChunkSamples, end));
    }

    private Task<(string Text, string Language)> Decode(float[] encoded, long[] shape, string? language, ModelWorkPriority priority, CancellationToken cancellationToken) =>
        runtime.RunAsync(decoderPath, priority, (session, options) => Greedy(session, options, encoded, shape, language), cancellationToken, onCpu: true);

    private (string Text, string Language) Greedy(InferenceSession session, RunOptions options, float[] encoded, long[] shape, string? language)
    {
        var start = special["<|startoftranscript|>"];
        var end = special["<|endoftext|>"];
        var pastNames = session.InputNames.Where(name => name.StartsWith("past_key_values.", StringComparison.Ordinal)).ToArray();
        var outputs = session.OutputNames.ToArray();
        var pasts = pastNames.ToDictionary(name => name, name => Empty(session.InputMetadata[name].Dimensions));
        try
        {
            using var hidden = OrtValue.CreateTensorValueFromMemory(encoded, shape);
            bool[] notCached = [false];
            bool[] cached = [true];
            float[] Step(long[] ids, bool useCache)
            {
                var names = new List<string> { "input_ids", "encoder_hidden_states", "use_cache_branch" };
                using var inputIds = OrtValue.CreateTensorValueFromMemory(ids, [1, ids.Length]);
                using var branch = OrtValue.CreateTensorValueFromMemory(useCache ? cached : notCached, [1]);
                var values = new List<OrtValue> { inputIds, hidden, branch };
                foreach (var name in pastNames)
                {
                    names.Add(name);
                    values.Add(pasts[name]);
                }
                var run = session.Run(options, names, values, outputs);
                var logits = run[0].GetTensorDataAsSpan<float>();
                var width = (int)run[0].GetTensorTypeAndShape().Shape[^1];
                var last = logits[^width..].ToArray();
                for (var i = 1; i < outputs.Length; i++)
                {
                    var past = "past_key_values." + outputs[i]["present.".Length..];
                    // The cross-attention keys come from the first step alone; later steps give empty ones.
                    if (useCache && past.Contains(".encoder.", StringComparison.Ordinal)) continue;
                    pasts[past].Dispose();
                    pasts[past] = Copy(run[i]);
                }
                run.Dispose();
                return last;
            }

            var chosen = language is null ? -1 : special[$"<|{language}|>"];
            if (chosen < 0)
            {
                var first = Step([start], useCache: false);
                chosen = languages.MaxBy(id => first[id]);
                foreach (var name in pastNames)
                {
                    pasts[name].Dispose();
                    pasts[name] = Empty(session.InputMetadata[name].Dimensions);
                }
            }

            var logitsNow = Step([start, chosen, special["<|transcribe|>"], special["<|notimestamps|>"]], useCache: false);
            var heard = new List<int>();
            while (heard.Count < MostTokens)
            {
                foreach (var id in suppressed) logitsNow[id] = float.NegativeInfinity;
                if (heard.Count == 0)
                {
                    foreach (var id in suppressedAtBegin) logitsNow[id] = float.NegativeInfinity;
                }
                var next = Array.IndexOf(logitsNow, logitsNow.Max());
                if (next == end) break;
                heard.Add(next);
                logitsNow = Step([next], useCache: true);
            }
            return (Text(heard), special.First(pair => pair.Value == chosen).Key.Trim('<', '>', '|'));
        }
        finally
        {
            foreach (var past in pasts.Values) past.Dispose();
        }
    }

    private static OrtValue Empty(int[] dimensions)
    {
        var shape = dimensions.Select(size => size < 0 ? 0L : size).ToArray();
        // The batch axis is 1, and the axis of the past length stays 0.
        shape[0] = 1;
        return OrtValue.CreateTensorValueFromMemory(Array.Empty<float>(), shape);
    }

    private static OrtValue Copy(OrtValue value)
    {
        var shape = value.GetTensorTypeAndShape().Shape;
        return OrtValue.CreateTensorValueFromMemory(value.GetTensorDataAsSpan<float>().ToArray(), shape);
    }

    /// <summary>The text of tokens: GPT-2's map of bytes to characters, undone.</summary>
    private string Text(IEnumerable<int> ids)
    {
        var map = ByteOfCharacter.Value;
        var bytes = new List<byte>();
        foreach (var id in ids)
        {
            if (id >= tokens.Length || tokens[id] is null) continue;
            foreach (var character in tokens[id])
            {
                if (map.TryGetValue(character, out var b)) bytes.Add(b);
            }
        }
        return Encoding.UTF8.GetString(bytes.ToArray());
    }

    private static readonly Lazy<Dictionary<char, byte>> ByteOfCharacter = new(() =>
    {
        var map = new Dictionary<char, byte>();
        var extra = 0;
        for (var b = 0; b < 256; b++)
        {
            var printable = b is >= '!' and <= '~' or >= 0xA1 and <= 0xAC or >= 0xAE and <= 0xFF;
            map[(char)(printable ? b : 256 + extra++)] = (byte)b;
        }
        return map;
    });

    /// <summary>Log-mel features of up to 30 s, padded with silence, as Whisper's own code makes them.</summary>
    private float[] LogMel(ReadOnlySpan<float> sound)
    {
        var padded = new float[ChunkSamples + FftSize];
        sound.CopyTo(padded.AsSpan(FftSize / 2));
        var window = new double[FftSize];
        for (var i = 0; i < FftSize; i++) window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / FftSize);
        var bins = FftSize / 2 + 1;
        var power = new float[bins];
        var result = new float[mels * Frames];
        var buffer = new Complex[FftSize];
        for (var frame = 0; frame < Frames; frame++)
        {
            for (var i = 0; i < FftSize; i++) buffer[i] = padded[frame * Hop + i] * window[i];
            Fft400(buffer);
            for (var bin = 0; bin < bins; bin++) power[bin] = (float)(buffer[bin].Real * buffer[bin].Real + buffer[bin].Imaginary * buffer[bin].Imaginary);
            for (var mel = 0; mel < mels; mel++)
            {
                var sum = 0f;
                for (var bin = 0; bin < bins; bin++) sum += filters[mel, bin] * power[bin];
                result[mel * Frames + frame] = MathF.Log10(MathF.Max(sum, 1e-10f));
            }
        }
        var top = result.Max() - 8f;
        for (var i = 0; i < result.Length; i++) result[i] = (MathF.Max(result[i], top) + 4f) / 4f;
        return result;
    }

    private static readonly Complex[] Twiddles = Enumerable.Range(0, FftSize).Select(k => Complex.FromPolarCoordinates(1, -2 * Math.PI * k / FftSize)).ToArray();

    /// <summary>The discrete Fourier transform of 400 values, by the Cooley-Tukey split 400 = 2 x 2 x 100, then directly.</summary>
    private static void Fft400(Complex[] values)
    {
        var result = Transform(values, FftSize, 1, 0);
        result.CopyTo(values, 0);
    }

    private static Complex[] Transform(Complex[] values, int size, int stride, int offset)
    {
        var result = new Complex[size];
        if (size % 2 != 0 || size <= 25)
        {
            for (var k = 0; k < size; k++)
            {
                var sum = Complex.Zero;
                for (var n = 0; n < size; n++) sum += values[offset + n * stride] * Twiddles[(n * k % size) * (FftSize / size)];
                result[k] = sum;
            }
            return result;
        }
        var even = Transform(values, size / 2, stride * 2, offset);
        var odd = Transform(values, size / 2, stride * 2, offset + stride);
        for (var k = 0; k < size / 2; k++)
        {
            var turned = Twiddles[k * (FftSize / size)] * odd[k];
            result[k] = even[k] + turned;
            result[k + size / 2] = even[k] - turned;
        }
        return result;
    }

    /// <summary>The mel filters of librosa with Slaney's scale and area norm, as Whisper was trained with.</summary>
    private static float[,] MelFilters(int mels)
    {
        static double ToMel(double hz)
        {
            if (hz < 1000) return 3 * hz / 200;
            return 15 + 27 / Math.Log(6.4) * Math.Log(hz / 1000);
        }
        static double ToHz(double mel) => mel < 15 ? mel * 200 / 3 : 1000 * Math.Pow(6.4, (mel - 15) * Math.Log(6.4) / 27 / Math.Log(6.4));

        var bins = FftSize / 2 + 1;
        var top = ToMel(Rate / 2.0);
        var points = Enumerable.Range(0, mels + 2).Select(i => ToHz(top * i / (mels + 1))).ToArray();
        var filters = new float[mels, bins];
        for (var mel = 0; mel < mels; mel++)
        {
            for (var bin = 0; bin < bins; bin++)
            {
                var hz = bin * (double)Rate / FftSize;
                var rise = (hz - points[mel]) / (points[mel + 1] - points[mel]);
                var fall = (points[mel + 2] - hz) / (points[mel + 2] - points[mel + 1]);
                filters[mel, bin] = (float)(Math.Max(0, Math.Min(rise, fall)) * 2 / (points[mel + 2] - points[mel]));
            }
        }
        return filters;
    }
}
