using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Minnex.Node.Runtime;

/// <summary>
/// The one place the engine opens and closes ONNX Runtime sessions: on the CPU, on the graphics
/// adapter through WebGPU, or through Core ML. Every model stage and every query that runs a model
/// gets its sessions here. A WebGPU session is opened and closed under <see cref="WebGpuProvider.Gate"/>,
/// because the process's one WebGPU device is not safe for concurrent use.
/// </summary>
public static class ModelSessions
{
    /// <summary>The sessions open on the process's WebGPU device. Guarded by <see cref="WebGpuProvider.Gate"/>.</summary>
    private static readonly HashSet<InferenceSession> WebGpuSessions = new(ReferenceEqualityComparer.Instance);

    /// <summary>Whether <paramref name="session"/> is open on the process's WebGPU device.</summary>
    public static bool IsOnWebGpu(InferenceSession? session)
    {
        if (session is null)
        {
            return false;
        }

        lock (WebGpuProvider.Gate)
        {
            return WebGpuSessions.Contains(session);
        }
    }

    /// <summary>The WebGPU sessions of the process that are open now.</summary>
    public static int OpenWebGpuSessions
    {
        get
        {
            lock (WebGpuProvider.Gate)
            {
                return WebGpuSessions.Count;
            }
        }
    }

    /// <param name="cpuThreads">
    /// Threads of the CPU provider: of the whole inference on the CPU, and of the parts of a graphics
    /// session that the graphics provider leaves to the CPU. 0 lets ONNX Runtime use the physical cores.
    /// </param>
    /// <param name="cpuNodes">Nodes that stay on the CPU in a WebGPU session (<see cref="ModelFileDefinition.CpuNodes"/>).</param>
    /// <param name="graph">
    /// A model graph the engine derived in memory (<see cref="ModelRuntime.AddGraph"/>); the session is
    /// built from these bytes, and <paramref name="modelPath"/> only names it.
    /// </param>
    public static InferenceSession Open(ModelDevice device, string modelPath, int cpuThreads, IReadOnlyList<string>? cpuNodes = null, byte[]? graph = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelPath);

        // The library's first probe switches ONNX Runtime's telemetry events off; no session opens before it.
        _ = ModelRuntimeLibrary.Status;
        using var options = new Microsoft.ML.OnnxRuntime.SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            ExecutionMode = ExecutionMode.ORT_SEQUENTIAL,
            LogSeverityLevel = OrtLoggingLevel.ORT_LOGGING_LEVEL_ERROR,
            IntraOpNumThreads = cpuThreads,
            InterOpNumThreads = 1,
        };

        // Idle inference threads sleep instead of spinning, so they leave the cores to import work.
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        switch (device.Kind)
        {
            case ModelDeviceKind.WebGpu:
                var adapter = device.Adapter ?? throw new ArgumentException("A WebGPU device names its graphics adapter.", nameof(device));
                lock (WebGpuProvider.Gate)
                {
                    // After a lost device the plugin starts again, with a new device, before this session is made.
                    WebGpuProvider.StartAgainIfLost(() => WebGpuSessions.Count);
                    WebGpuProvider.Append(options, adapter, cpuNodes ?? Array.Empty<string>());
                    var session = Create(modelPath, graph, options);
                    WebGpuSessions.Add(session);
                    return session;
                }

            case ModelDeviceKind.CoreML:
                // An ML program, the Core ML format of current macOS, on every compute unit: Core ML places
                // each part on the Neural Engine, the GPU or the CPU. Parts Core ML cannot run stay on
                // ONNX Runtime's CPU provider.
                options.AppendExecutionProvider("CoreML", new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["ModelFormat"] = "MLProgram",
                    ["MLComputeUnits"] = "ALL",
                });
                return Create(modelPath, graph, options);

            default:
                return Create(modelPath, graph, options);
        }
    }

    private static InferenceSession Create(string modelPath, byte[]? graph, Microsoft.ML.OnnxRuntime.SessionOptions options) =>
            graph is null ? new InferenceSession(modelPath, options) : new InferenceSession(graph, options);

    /// <summary>Closes a session opened on <paramref name="device"/>.</summary>
    public static void Close(ModelDevice device, InferenceSession session)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(session);
        if (device.Kind == ModelDeviceKind.WebGpu)
        {
            lock (WebGpuProvider.Gate)
            {
                try
                {
                    session.Dispose();
                }
                finally
                {
                    WebGpuSessions.Remove(session);
                    WebGpuProvider.SessionClosed();
                }
            }
        }
        else
        {
            session.Dispose();
        }
    }

    /// <summary>
    /// The lock every run of a session on <paramref name="device"/> holds: the process's WebGPU gate,
    /// or null where runs need no process-wide lock.
    /// </summary>
    public static object? RunGate(ModelDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.Kind == ModelDeviceKind.WebGpu ? WebGpuProvider.Gate : null;
    }
}

/// <summary>
/// What the check of a graphics session feeds a model file, and how closely its outputs must
/// agree with the CPU's. Inputs are a smooth synthetic picture in <see cref="Low"/> to
/// <see cref="High"/>, or token ids; each output row must have at least <see cref="MinimumCosine"/>
/// with the CPU's row, and no value may differ by more than <see cref="MaximumDifference"/> times
/// the larger of 1 and the largest CPU value of that output.
/// </summary>
public sealed record GpuCheckProfile(float Low, float High, int ImageSize, int SequenceLength, double MinimumCosine, double MaximumDifference)
{
    /// <summary>
    /// The profile of a model file: the face and animal detectors read pixel values from 0 to 255, the
    /// standalone face-age vision model reads pixel values from 0 to 1, the other image models read
    /// values from -1 to 1, and the SigLIP 2 text models read 64 token ids. Every row of every output
    /// needs a cosine of 0.999 with the CPU's, as the model reference checks do. The detectors' scores
    /// and boxes may differ by 0.1% of their scale, the embeddings by 1%. On an RTX 4090 the largest
    /// measured difference was 1.3E-04 of the scale (a larger SigLIP 2 image model's hidden states), the
    /// lowest cosine 0.99998.
    /// </summary>
    public static GpuCheckProfile For(ModelDefinition? model)
    {
        var imageSize = model?.InputSize ?? 224;
        return model?.Kind switch
        {
            ModelKind.FaceDetector or ModelKind.AnimalDetector => new GpuCheckProfile(0f, 255f, imageSize, 64, 0.999, 1e-3),
            ModelKind.SensitivityDetector => new GpuCheckProfile(-1f, 1f, imageSize, 64, 0.999, 1e-3),
            ModelKind.FaceAgeVision => new GpuCheckProfile(0f, 1f, imageSize, 64, 0.999, 1e-2),
            _ => new GpuCheckProfile(-1f, 1f, imageSize, 64, 0.999, 1e-2),
        };
    }
}

/// <summary>
/// Checks a graphics session against the CPU before it takes work: one fixed input, made from the
/// model's input shapes and its <see cref="GpuCheckProfile"/>, runs through the model file on both
/// devices, and every output must agree. A model whose graphics results disagree runs on the CPU.
/// </summary>
public static class GpuSessionCheck
{
    /// <summary>The output tensors of one run, by output name.</summary>
    public sealed record Outputs(IReadOnlyDictionary<string, (long[] Shape, float[] Values)> Tensors);

    /// <summary>Runs the check input on <paramref name="session"/> and returns its outputs as floats.</summary>
    public static Outputs Run(InferenceSession session, GpuCheckProfile profile)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(profile);
        var names = new List<string>();
        var values = new List<OrtValue>();
        try
        {
            foreach (var (name, metadata) in session.InputMetadata)
            {
                names.Add(name);
                values.Add(Input(name, metadata, profile));
            }

            using var runOptions = new RunOptions();
            using var results = session.Run(runOptions, names, values, session.OutputNames);
            var tensors = new Dictionary<string, (long[] Shape, float[] Values)>(StringComparer.Ordinal);
            for (var index = 0; index < results.Count; index++)
            {
                tensors[session.OutputNames[index]] = Read(results[index]);
            }

            return new Outputs(tensors);
        }
        finally
        {
            foreach (var value in values)
            {
                value.Dispose();
            }
        }
    }

    /// <summary>Why the graphics outputs disagree with the CPU's, or null when they agree.</summary>
    public static string? Disagreement(Outputs cpu, Outputs gpu, GpuCheckProfile profile)
    {
        ArgumentNullException.ThrowIfNull(cpu);
        ArgumentNullException.ThrowIfNull(gpu);
        ArgumentNullException.ThrowIfNull(profile);
        foreach (var (name, expected) in cpu.Tensors)
        {
            if (!gpu.Tensors.TryGetValue(name, out var actual) || !actual.Shape.SequenceEqual(expected.Shape))
            {
                return $"{name} has another shape than on the CPU.";
            }

            var measured = Measure(expected, actual);
            if (!measured.Finite)
            {
                return $"{name} holds values that are not numbers.";
            }

            if (measured.LowestCosine < profile.MinimumCosine)
            {
                return $"{name} has cosine {measured.LowestCosine:F6} with the CPU's result, under {profile.MinimumCosine}.";
            }

            if (measured.RelativeDifference > profile.MaximumDifference)
            {
                return $"{name} differs from the CPU's result by {measured.RelativeDifference:E2} of its scale, over {profile.MaximumDifference:E0}.";
            }
        }

        return null;
    }

    /// <summary>
    /// The lowest cosine of a row of the graphics output with the CPU's row (rows along the first
    /// dimension), the largest difference over the larger of 1 and the largest CPU value, and
    /// whether every graphics value is a finite number.
    /// </summary>
    public static (double LowestCosine, double RelativeDifference, bool Finite) Measure((long[] Shape, float[] Values) cpu, (long[] Shape, float[] Values) gpu)
    {
        var rows = cpu.Shape.Length > 1 && cpu.Shape[0] > 0 ? (int)cpu.Shape[0] : 1;
        var width = cpu.Values.Length / rows;
        var lowest = 1.0;
        var largest = 0.0;
        var scale = 1.0;
        for (var row = 0; row < rows; row++)
        {
            double dot = 0, cpuNorm = 0, gpuNorm = 0;
            for (var index = row * width; index < (row + 1) * width; index++)
            {
                double expected = cpu.Values[index], actual = gpu.Values[index];
                if (!double.IsFinite(actual))
                {
                    return (0, double.PositiveInfinity, false);
                }

                dot += expected * actual;
                cpuNorm += expected * expected;
                gpuNorm += actual * actual;
                largest = Math.Max(largest, Math.Abs(actual - expected));
                scale = Math.Max(scale, Math.Abs(expected));
            }

            if (cpuNorm > 0 && gpuNorm > 0)
            {
                lowest = Math.Min(lowest, dot / Math.Sqrt(cpuNorm * gpuNorm));
            }
            else if (cpuNorm != gpuNorm)
            {
                lowest = 0;
            }
        }

        return (lowest, largest / scale, true);
    }

    /// <summary>
    /// A check input for one model input: its fixed dimensions, and for a free one 2 rows of batch,
    /// 3 colour channels and the profile's image size for a picture (four dimensions), or the
    /// profile's sequence length for token ids. Floats are a smooth pattern of stripes and rings,
    /// different in each row and channel; integers are token ids.
    /// </summary>
    private static OrtValue Input(string name, NodeMetadata metadata, GpuCheckProfile profile)
    {
        var dimensions = metadata.Dimensions;
        var picture = new long[] { 2, 3, profile.ImageSize, profile.ImageSize };
        var shape = new long[dimensions.Length];
        for (var axis = 0; axis < dimensions.Length; axis++)
        {
            shape[axis] = dimensions[axis] > 0 ? dimensions[axis]
                    : axis == 0 ? 2
                    : dimensions.Length == 4 ? picture[axis]
                    : metadata.ElementDataType == TensorElementType.Int64 ? profile.SequenceLength
                    : 1;
        }

        var count = checked((int)shape.Aggregate(1L, (product, dimension) => product * dimension));
        var rows = shape.Length > 0 ? (int)shape[0] : 1;
        var perRow = count / Math.Max(1, rows);
        var width = shape.Length > 0 ? (int)shape[^1] : 1;
        var height = shape.Length > 2 ? (int)shape[^2] : 1;
        var plane = width * height;
        switch (metadata.ElementDataType)
        {
            case TensorElementType.Float:
                var floats = new float[count];
                for (var index = 0; index < count; index++)
                {
                    var row = index / perRow;
                    var within = index % perRow;
                    var channel = within / plane;
                    var y = (within % plane) / width;
                    var x = within % width;
                    var dx = x - (width / 2.0);
                    var dy = y - (height / 2.0);
                    var wave = (0.5 * Math.Sin((0.071 * x) + (0.9 * channel) + (1.7 * row)))
                            + (0.35 * Math.Cos((0.043 * y) - (0.6 * channel) + (0.8 * row)))
                            + (0.15 * Math.Sin(0.0013 * ((dx * dx) + (dy * dy))));
                    floats[index] = profile.Low + ((profile.High - profile.Low) * (float)((wave + 1.0) / 2.0));
                }

                return OrtValue.CreateTensorValueFromMemory(floats, shape);

            case TensorElementType.Int64:
                var ids = new long[count];
                for (var index = 0; index < count; index++)
                {
                    // A BERT-style text model also takes a mask (all tokens present) and token types (all 0).
                    ids[index] = name switch
                    {
                        "attention_mask" => 1,
                        "token_type_ids" => 0,
                        _ => 2 + ((index * 7919L) + ((index / perRow) * 104_729L)) % 20_000,
                    };
                }

                return OrtValue.CreateTensorValueFromMemory(ids, shape);

            default:
                throw new NotSupportedException($"The check of a graphics session has no input for {metadata.ElementDataType} values.");
        }
    }

    private static (long[] Shape, float[] Values) Read(OrtValue value)
    {
        var info = value.GetTensorTypeAndShape();
        var shape = info.Shape;
        return info.ElementDataType switch
        {
            TensorElementType.Float => (shape, value.GetTensorDataAsSpan<float>().ToArray()),
            TensorElementType.Int64 => (shape, value.GetTensorDataAsSpan<long>().ToArray().Select(item => (float)item).ToArray()),
            TensorElementType.Int32 => (shape, value.GetTensorDataAsSpan<int>().ToArray().Select(item => (float)item).ToArray()),
            _ => throw new NotSupportedException($"The check of a graphics session reads no {info.ElementDataType} outputs."),
        };
    }
}
