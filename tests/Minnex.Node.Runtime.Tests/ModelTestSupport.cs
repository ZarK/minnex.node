using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Minnex.Node.Runtime;

namespace Minnex.Node.Runtime.Tests;

internal static class ModelTestSupport
{
    /// <summary>The tests that work the models run one after another, so that one test run never loads the graphics adapter from several classes at once.</summary>
    public const string ModelCollection = "Model work";

    /// <summary>The device settings a reference test measures: both, or only the CPU with <c>MINNEX_MODEL_DEVICE=cpu</c>, so a run can stay off the graphics adapter.</summary>
    public static string[] ReferenceDevices() =>
            DeviceSetting() == "cpu" ? ["cpu"] : ["cpu", "auto"];

    /// <summary>
    /// A run without a graphics adapter only says so; with <c>MINNEX_MODEL_DEVICE=webgpu</c> it fails, so a driver or plugin
    /// fault cannot turn the graphics half of a test into a pass.
    /// </summary>
    public static void NoAdapter(Xunit.Abstractions.ITestOutputHelper output, string? note)
    {
        Require(DeviceSetting() != "webgpu", $"A graphics adapter is required: {note}");
        output.WriteLine($"No graphics adapter: {note}");
    }

    private static string? DeviceSetting() => Environment.GetEnvironmentVariable(ModelDevices.EnvironmentName)?.Trim().ToLowerInvariant();

    public static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    public static TException RequireThrows<TException>(Action action, string message) where TException : Exception
    {
        try
        {
            action();
        }
        catch (TException exception)
        {
            return exception;
        }

        throw new InvalidOperationException(message);
    }

    public static async Task<TException> RequireThrowsAsync<TException>(Func<Task> action, string message) where TException : Exception
    {
        try
        {
            await action();
        }
        catch (TException exception)
        {
            return exception;
        }

        throw new InvalidOperationException(message);
    }

    public static string CreateTempDirectory(string area)
    {
        var root = Path.Combine(Path.GetTempPath(), "minnex-node-runtime-tests", area, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    /// <summary>Removes a test's own temporary folder, again for a while when a file in it is still open.</summary>
    public static void DeleteDirectoryWithRetry(string path)
    {
        for (var attempt = 0; Directory.Exists(path); attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException && attempt < 8)
            {
                Thread.Sleep(50 * (attempt + 1));
            }
        }
    }

    public static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>
    /// A real ONNX model with one Identity node from float input "x" of shape [n, 4] to output "y",
    /// written as its protobuf bytes. ONNX Runtime loads and runs it like any model file. With
    /// <paramref name="doubled"/>, the node is an Add of "x" to itself, which a graphics adapter computes
    /// and reads back, where an Identity may be no work at all.
    /// </summary>
    public static string WriteIdentityModel(string directory, string name = "identity.onnx", bool doubled = false)
    {
        static byte[] Key(int field, int wireType) => Varint((ulong)((field << 3) | wireType));
        static byte[] Varint(ulong value)
        {
            var bytes = new List<byte>();
            do
            {
                var next = (byte)(value & 0x7F);
                value >>= 7;
                bytes.Add(value == 0 ? next : (byte)(next | 0x80));
            }
            while (value != 0);
            return bytes.ToArray();
        }

        static byte[] Number(int field, long value) => Key(field, 0).Concat(Varint((ulong)value)).ToArray();
        static byte[] Message(int field, params byte[][] parts)
        {
            var payload = parts.SelectMany(part => part).ToArray();
            return Key(field, 2).Concat(Varint((ulong)payload.Length)).Concat(payload).ToArray();
        }

        static byte[] Text(int field, string value) => Message(field, Encoding.UTF8.GetBytes(value));

        // ValueInfoProto { name, type: TypeProto { tensor_type { elem_type FLOAT, shape [n, 4] } } }
        static byte[] Tensor(int field, string valueName) => Message(
                field,
                Text(1, valueName),
                Message(2, Message(1, Number(1, 1), Message(2, Message(1, Text(2, "n")), Message(1, Number(1, 4))))));

        var node = doubled
                ? Message(1, Text(1, "x"), Text(1, "x"), Text(2, "y"), Text(4, "Add"))
                : Message(1, Text(1, "x"), Text(2, "y"), Text(4, "Identity"));
        var graph = Message(7, node, Text(2, "identity"), Tensor(11, "x"), Tensor(12, "y"));
        var model = Number(1, 8).Concat(Message(8, Number(2, 13))).Concat(graph).ToArray();
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, model);
        return path;
    }

    /// <summary>The configured pack store when it holds the default image model, or null.</summary>
    public static ModelRegistry? LocalModels()
    {
        var registry = new ModelRegistry(PackStoreRoot.Resolve());
        return registry.Status(ModelCatalog.SiglipBaseId).State == ModelInstallState.NotInstalled ? null : registry;
    }

    public static float[] Float16Vector(string base64)
    {
        var bytes = Convert.FromBase64String(base64);
        var vector = new float[bytes.Length / 2];
        for (var index = 0; index < vector.Length; index++)
        {
            vector[index] = (float)BitConverter.ToHalf(bytes, index * 2);
        }

        return vector;
    }

    public static JsonDocument ReadReferences(string repoRoot) =>
            JsonDocument.Parse(File.ReadAllBytes(Path.Combine(repoRoot, "testdata", "expected", "ai", "model-references.json")));
}

/// <summary>
/// A test against installed models and the Photos test corpora: skipped, not passed, when <c>MINNEX_PACKS_DIR</c> or
/// <c>MINNEX_PHOTOS_TESTDATA</c> is not set, so a run without them does not count it as a check.
/// </summary>
public sealed class ReferenceFactAttribute : Xunit.FactAttribute
{
    public ReferenceFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(PackStoreRoot.EnvironmentName))
            || string.IsNullOrEmpty(Environment.GetEnvironmentVariable(ModelReferenceTests.TestDataEnvironmentName)))
        {
            Skip = $"Needs {PackStoreRoot.EnvironmentName} (a pack store filled with minnex-node packs install) and {ModelReferenceTests.TestDataEnvironmentName} (the Photos testdata folder).";
        }
    }
}

/// <summary>
/// A measurement of this machine (<see cref="ModelBenchmarks"/>): it needs what a <see cref="ReferenceFactAttribute"/> needs
/// and <c>MINNEX_RUNTIME_BENCHMARKS=1</c>, so an ordinary run of the tests never spends the time on it.
/// </summary>
public sealed class BenchmarkFactAttribute : Xunit.FactAttribute
{
    public const string EnvironmentName = "MINNEX_RUNTIME_BENCHMARKS";

    public BenchmarkFactAttribute()
    {
        Skip = new ReferenceFactAttribute().Skip;
        if (Skip is null && Environment.GetEnvironmentVariable(EnvironmentName) != "1")
        {
            Skip = $"A measurement: set {EnvironmentName}=1 to run it.";
        }
    }
}
