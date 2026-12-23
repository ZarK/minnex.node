using Microsoft.ML.OnnxRuntime;

namespace Minnex.Node.Runtime;

/// <summary>The chance of speech in each window of a stream of sound.</summary>
public interface IVoiceStream
{
    /// <summary>Takes <see cref="SileroVoiceActivity.Window"/> samples at 16 kHz, the next ones of the stream.</summary>
    float Probability(float[] window);
}

/// <summary>Silero VAD on the CPU: where in 16 kHz sound somebody speaks.</summary>
public sealed class SileroVoiceActivity : IDisposable
{
    public const int Window = 512;
    private const int Context = 64;
    private const int Rate = 16000;
    private const float Threshold = 0.5f;
    private const float Release = 0.35f;

    /// <summary>Speech shorter than this is noise, and silence shorter than this stays inside a segment.</summary>
    private const int ShortestSpeech = Rate / 4;
    private const int ShortestSilence = Rate / 2;

    /// <summary>Kept around each segment, so that the first and last sounds stay whole.</summary>
    private const int Padding = Rate / 5;

    private readonly ModelRuntime runtime;
    private readonly string modelPath;
    private readonly Lazy<InferenceSession> liveSession;

    public SileroVoiceActivity(ModelRuntime runtime, VerifiedModel model)
    {
        this.runtime = runtime;
        modelPath = model.PathOf(ModelFileRole.Model);
        liveSession = new Lazy<InferenceSession>(() => ModelSessions.Open(ModelDevice.Cpu, modelPath, 1));
    }

    public void Dispose()
    {
        if (liveSession.IsValueCreated) liveSession.Value.Dispose();
    }

    /// <summary>The parts of the samples with speech, in samples, end excluded.</summary>
    public async Task<IReadOnlyList<(int Start, int End)>> SegmentsAsync(float[] samples, ModelWorkPriority priority, CancellationToken cancellationToken = default)
    {
        var probabilities = await runtime.RunAsync(modelPath, priority, (session, options) => Probabilities(session, options, samples), cancellationToken, onCpu: true).ConfigureAwait(false);
        var segments = new List<(int Start, int End)>();
        int? start = null;
        var lastSpeech = 0;
        for (var i = 0; i < probabilities.Length; i++)
        {
            var at = i * Window;
            if (probabilities[i] >= Threshold)
            {
                start ??= at;
                lastSpeech = at + Window;
            }
            else if (start is { } open && probabilities[i] < Release && at - lastSpeech >= ShortestSilence)
            {
                if (lastSpeech - open >= ShortestSpeech) segments.Add((Math.Max(0, open - Padding), Math.Min(samples.Length, lastSpeech + Padding)));
                start = null;
            }
        }
        if (start is { } last && lastSpeech - last >= ShortestSpeech) segments.Add((Math.Max(0, last - Padding), Math.Min(samples.Length, lastSpeech + Padding)));
        return segments;
    }

    /// <summary>A stream of sound, which keeps the model's state from window to window.</summary>
    public IVoiceStream Listen() => new Listener(liveSession.Value);

    private static float[] Probabilities(InferenceSession session, RunOptions options, float[] samples)
    {
        var windows = samples.Length / Window;
        var result = new float[windows];
        var memory = new Memory();
        for (var i = 0; i < windows; i++) result[i] = memory.Step(session, options, samples, i * Window);
        return result;
    }

    /// <summary>What the model carries from one window to the next.</summary>
    private sealed class Memory
    {
        private readonly float[] state = new float[2 * 1 * 128];
        private readonly float[] context = new float[Context];
        private readonly float[] input = new float[Context + Window];
        private readonly long[] rate = [Rate];

        public float Step(InferenceSession session, RunOptions options, float[] samples, int offset)
        {
            var names = session.InputMetadata.Keys.ToArray();
            var audioName = names.First(name => name is "input" or "x");
            var stateName = names.First(name => name is "state" or "h");
            var rateName = names.First(name => name == "sr");
            context.CopyTo(input, 0);
            Array.Copy(samples, offset, input, Context, Window);
            using var audio = OrtValue.CreateTensorValueFromMemory(input, [1, Context + Window]);
            using var previous = OrtValue.CreateTensorValueFromMemory(state, [2, 1, 128]);
            using var sr = OrtValue.CreateTensorValueFromMemory(rate, [1]);
            using var run = session.Run(options, [audioName, stateName, rateName], [audio, previous, sr], session.OutputMetadata.Keys.ToArray());
            var probability = run[0].GetTensorDataAsSpan<float>()[0];
            run[1].GetTensorDataAsSpan<float>().CopyTo(state);
            Array.Copy(input, Window, context, 0, Context);
            return probability;
        }
    }

    /// <summary>
    /// Runs on its own session outside the lanes: a window takes well under a millisecond, and speech during an answer
    /// must be heard while Whisper or Kokoro holds the lane.
    /// </summary>
    private sealed class Listener(InferenceSession session) : IVoiceStream
    {
        private readonly Memory memory = new();
        private readonly RunOptions options = new();

        public float Probability(float[] window) => memory.Step(session, options, window, 0);
    }
}
