using System.Buffers;
using System.Numerics;
using Microsoft.ML.OnnxRuntime;

namespace Minnex.Node.Runtime;

/// <summary>
/// Runs rows of model input through one model file in batches: one tensor per batch with the rows
/// in order, one output row per input row. On a graphics adapter a short batch is padded to the
/// next power of two, so the device meets only a few tensor shapes. Preparation work queues all its
/// batches at once, so no batch of a stage runs between two of them.
/// </summary>
internal static class ModelBatchRunner
{
    public static async Task<float[][]> RunAsync<TInput>(
            ModelRuntime runtime,
            string modelPath,
            string inputName,
            string outputName,
            IReadOnlyList<TInput[]> rows,
            int rowLength,
            long[] rowShape,
            int batchSize,
            int outputWidth,
            ModelWorkPriority priority,
            CancellationToken cancellationToken,
            bool normalize,
            bool onCpu = false,
            bool padRows = true)
            where TInput : unmanaged
    {
        ArgumentNullException.ThrowIfNull(rows);

        // On a graphics adapter the rows of every caller of the model join fuller runs, and each run pays the device's
        // fixed cost once; preparation work keeps its own batches, queued at once.
        if (rows is IReadOnlyList<float[]> floatRows && priority.Kind != ModelWorkKind.Preparation && !onCpu && runtime.DeviceFor(modelPath).IsGpu)
        {
            var key = $"{Path.GetFullPath(modelPath)}|{inputName}|{outputName}|{string.Join('x', rowShape)}";
            var joined = await runtime.Rows<float[]>(key, rowLength, batchSize, (input, count, runPriority, token) =>
                            runtime.RunAsync(modelPath, runPriority, (session, options) => RunRows(session, options, inputName, outputName, input, count, rowShape, outputWidth, modelPath), token))
                    .RunAsync(floatRows, priority, cancellationToken)
                    .ConfigureAwait(false);
            if (normalize)
            {
                foreach (var vector in joined)
                {
                    EmbeddingVectors.Normalize(vector);
                }
            }

            return joined;
        }

        var results = new float[rows.Count][];
        var queued = new List<Task>();
        for (var start = 0; start < rows.Count; start += batchSize)
        {
            var batch = RunBatchAsync(start);
            if (priority.Kind == ModelWorkKind.Preparation)
            {
                queued.Add(batch);
            }
            else
            {
                await batch.ConfigureAwait(false);
            }
        }

        await Task.WhenAll(queued).ConfigureAwait(false);
        return results;

        async Task RunBatchAsync(int start)
        {
            var count = Math.Min(batchSize, rows.Count - start);
            var device = onCpu ? ModelDevice.Cpu : runtime.DeviceFor(modelPath);
            var tensorRows = padRows && device.IsGpu ? Math.Min(batchSize, (int)BitOperations.RoundUpToPowerOf2((uint)count)) : count;
            var length = tensorRows * rowLength;
            var tensor = ArrayPool<TInput>.Shared.Rent(length);
            try
            {
                for (var row = 0; row < count; row++)
                {
                    var input = rows[start + row];
                    if (input.Length != rowLength)
                    {
                        throw new ArgumentException($"Input {start + row} has {input.Length} values; the model takes {rowLength}.", nameof(rows));
                    }

                    input.CopyTo(tensor.AsSpan(row * rowLength, rowLength));
                }

                tensor.AsSpan(count * rowLength, length - (count * rowLength)).Clear();
                var shape = new long[rowShape.Length + 1];
                shape[0] = tensorRows;
                rowShape.CopyTo(shape, 1);
                var batchStart = start;
                await runtime.RunAsync(
                        modelPath,
                        priority,
                        (session, options) =>
                        {
                            using var value = OrtValue.CreateTensorValueFromMemory(OrtMemoryInfo.DefaultInstance, tensor.AsMemory(0, length), shape);
                            using var outputs = session.Run(options, new[] { inputName }, new[] { value }, new[] { outputName });
                            var output = outputs[0].GetTensorDataAsSpan<float>();
                            var width = (int)(outputs[0].GetTensorTypeAndShape().Shape[^1]);
                            if (width != outputWidth)
                            {
                                throw new InvalidDataException($"{Path.GetFileName(modelPath)} returned rows of {width} values; {outputWidth} were expected.");
                            }

                            for (var row = 0; row < count; row++)
                            {
                                var vector = output.Slice(row * width, width).ToArray();
                                if (normalize)
                                {
                                    EmbeddingVectors.Normalize(vector);
                                }

                                results[batchStart + row] = vector;
                            }

                            return true;
                        },
                        cancellationToken,
                        onCpu).ConfigureAwait(false);
            }
            finally
            {
                ArrayPool<TInput>.Shared.Return(tensor);
            }
        }
    }

    /// <summary>The output rows of one run over <paramref name="count"/> rows laid out one after another.</summary>
    private static float[][] RunRows(InferenceSession session, RunOptions options, string inputName, string outputName, float[] input, int count, long[] rowShape, int outputWidth, string modelPath)
    {
        var shape = new long[rowShape.Length + 1];
        shape[0] = count;
        rowShape.CopyTo(shape, 1);
        using var value = OrtValue.CreateTensorValueFromMemory(input, shape);
        using var outputs = session.Run(options, new[] { inputName }, new[] { value }, new[] { outputName });
        var output = outputs[0].GetTensorDataAsSpan<float>();
        var width = (int)outputs[0].GetTensorTypeAndShape().Shape[^1];
        if (width != outputWidth)
        {
            throw new InvalidDataException($"{Path.GetFileName(modelPath)} returned rows of {width} values; {outputWidth} were expected.");
        }

        var rows = new float[count][];
        for (var row = 0; row < count; row++)
        {
            rows[row] = output.Slice(row * outputWidth, outputWidth).ToArray();
        }

        return rows;
    }
}
