using System.Numerics.Tensors;
using Microsoft.ML.OnnxRuntime;

namespace Minnex.Node.Runtime;

/// <summary>
/// AuraFace glintr100 recognition embeddings of aligned 112 px crops: 512 values of unit length,
/// up to <see cref="BatchSize"/> crops per run.
/// </summary>
public sealed class FaceEmbedder : IDisposable
{
    public const int Dimensions = 512;
    public const int BatchSize = 16;
    private const string InputName = "data";
    /// <summary>The input values of one crop.</summary>
    public const int CropValues = 3 * FaceAlignment.CropSize * FaceAlignment.CropSize;

    private readonly InferenceSession session;
    private readonly string outputName;
    private readonly RunOptions runOptions = new();

    /// <summary>An embedder with its own CPU session. The engine's stages run the recognizer on the model lane instead.</summary>
    public FaceEmbedder(VerifiedModel model, int intraOpThreads = 0)
    {
        ArgumentNullException.ThrowIfNull(model);
        ModelVersion = model.Id;
        session = FaceModelException.OpenCpuSession(model.PathOf(ModelFileRole.Model), intraOpThreads);
        if (!session.InputMetadata.ContainsKey(InputName) || session.OutputNames.Count != 1)
        {
            session.Dispose();
            throw new FaceModelException("model_invalid", "The face recognizer must read 'data' and give one output.");
        }

        outputName = session.OutputNames[0];
    }

    public string ModelVersion { get; }

    /// <summary>The unit-length embeddings of aligned RGB crops, in order.</summary>
    public IReadOnlyList<float[]> Embed(IReadOnlyList<byte[]> rgbCrops)
    {
        ArgumentNullException.ThrowIfNull(rgbCrops);
        var embeddings = new List<float[]>(rgbCrops.Count);
        for (var start = 0; start < rgbCrops.Count; start += BatchSize)
        {
            var input = BatchInput(rgbCrops, start, Math.Min(BatchSize, rgbCrops.Count - start));
            embeddings.AddRange(RunBatch(session, runOptions, outputName, input));
        }

        return embeddings;
    }

    /// <summary>The input of one crop, for a run that other crops join (<see cref="RunRows"/>).</summary>
    public static float[] CropInput(byte[] rgbCrop)
    {
        ArgumentNullException.ThrowIfNull(rgbCrop);
        var input = new float[CropValues];
        FillInput(rgbCrop, input);
        return input;
    }

    /// <summary>
    /// The unit-length embeddings of <paramref name="count"/> crops laid out one after another in
    /// <paramref name="input"/>, on a session of the recognizer model that another owner runs.
    /// </summary>
    public static float[][] RunRows(InferenceSession session, RunOptions runOptions, float[] input, int count)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(input);
        if (!session.InputMetadata.ContainsKey(InputName) || session.OutputNames.Count != 1 || input.Length != count * CropValues)
        {
            throw new FaceModelException("model_invalid", "The face recognizer must read 'data' and give one output.");
        }

        return RunBatch(session, runOptions, session.OutputNames[0], input).ToArray();
    }

    /// <summary>The input of one run over <paramref name="count"/> crops from <paramref name="start"/>.</summary>
    public static float[] BatchInput(IReadOnlyList<byte[]> rgbCrops, int start, int count)
    {
        ArgumentNullException.ThrowIfNull(rgbCrops);
        var input = new float[count * CropValues];
        for (var k = 0; k < count; k++)
        {
            FillInput(rgbCrops[start + k], input.AsSpan(k * CropValues, CropValues));
        }

        return input;
    }

    /// <summary>
    /// Runs prepared inputs (<see cref="BatchInput"/>) on a session of the recognizer model that
    /// another owner runs (the model lane), and returns the unit-length embeddings of every crop in
    /// order.
    /// </summary>
    public static IReadOnlyList<float[]> RunBatches(InferenceSession session, RunOptions runOptions, IReadOnlyList<float[]> inputs)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(inputs);
        if (!session.InputMetadata.ContainsKey(InputName) || session.OutputNames.Count != 1)
        {
            throw new FaceModelException("model_invalid", "The face recognizer must read 'data' and give one output.");
        }

        var embeddings = new List<float[]>();
        foreach (var input in inputs)
        {
            embeddings.AddRange(RunBatch(session, runOptions, session.OutputNames[0], input));
        }

        return embeddings;
    }

    private static IReadOnlyList<float[]> RunBatch(InferenceSession session, RunOptions runOptions, string outputName, float[] input)
    {
        var count = input.Length / CropValues;
        using var tensor = OrtValue.CreateTensorValueFromMemory(input, new long[] { count, 3, FaceAlignment.CropSize, FaceAlignment.CropSize });
        using var outputs = session.Run(runOptions, new[] { InputName }, new[] { tensor }, new[] { outputName });
        var raw = outputs[0].GetTensorDataAsSpan<float>();
        if (raw.Length != count * Dimensions)
        {
            throw new FaceModelException("model_invalid", $"The face recognizer gave {raw.Length} values for {count} faces; expected {Dimensions} each.");
        }

        var embeddings = new float[count][];
        for (var k = 0; k < count; k++)
        {
            embeddings[k] = Normalize(raw.Slice(k * Dimensions, Dimensions).ToArray());
        }

        return embeddings;
    }

    /// <summary>Planar RGB scaled to -1..1: (value - 127.5) / 127.5.</summary>
    public static void FillInput(ReadOnlySpan<byte> rgbCrop, Span<float> input)
    {
        const int plane = FaceAlignment.CropSize * FaceAlignment.CropSize;
        if (rgbCrop.Length != plane * 3 || input.Length != plane * 3)
        {
            throw new ArgumentException($"A face crop has {plane * 3} RGB bytes.");
        }

        for (var index = 0; index < plane; index++)
        {
            input[index] = (rgbCrop[index * 3] - 127.5f) / 127.5f;
            input[plane + index] = (rgbCrop[(index * 3) + 1] - 127.5f) / 127.5f;
            input[(2 * plane) + index] = (rgbCrop[(index * 3) + 2] - 127.5f) / 127.5f;
        }
    }

    /// <summary>Scales a vector to unit length in place and returns it.</summary>
    public static float[] Normalize(float[] vector)
    {
        var norm = TensorPrimitives.Norm(vector);
        TensorPrimitives.Divide(vector, norm + 1e-9f, vector);
        return vector;
    }

    /// <summary>The stored form: each value times 127, rounded half to even, within -127..127.</summary>
    public static sbyte[] Quantize(ReadOnlySpan<float> embedding)
    {
        var stored = new sbyte[embedding.Length];
        for (var index = 0; index < embedding.Length; index++)
        {
            stored[index] = (sbyte)Math.Clamp(MathF.Round(embedding[index] * 127f, MidpointRounding.ToEven), -127f, 127f);
        }

        return stored;
    }

    /// <summary>The cosine of two stored embeddings.</summary>
    public static float Cosine(ReadOnlySpan<sbyte> a, ReadOnlySpan<sbyte> b)
    {
        if (a.Length != b.Length)
        {
            throw new ArgumentException("Embeddings must have the same length.");
        }

        long dot = 0, aa = 0, bb = 0;
        for (var index = 0; index < a.Length; index++)
        {
            dot += a[index] * b[index];
            aa += a[index] * a[index];
            bb += b[index] * b[index];
        }

        return aa == 0 || bb == 0 ? 0f : (float)(dot / Math.Sqrt((double)aa * bb));
    }

    public void Dispose()
    {
        session.Dispose();
        runOptions.Dispose();
    }
}
