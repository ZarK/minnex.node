using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;

namespace Minnex.Node.Runtime;

/// <summary>A model graph of the face landmarker as the model runtime runs it: where its session comes from, its input and its outputs.</summary>
/// <param name="Path">The name the model runtime knows the graph by (<see cref="ModelRuntime.AddGraph"/>).</param>
internal sealed record LandmarkerGraph(string Path, string Input, IReadOnlyList<string> Outputs);

/// <summary>
/// The canonical face of the geometry pipeline: 468 vertices in centimetres (x, y, z per vertex) and the
/// weight of each vertex in the Procrustes fit, which is zero for vertices outside the landmark basis.
/// </summary>
internal sealed record CanonicalFace(double[] X, double[] Y, double[] Z, double[] Weights)
{
    public int Count => X.Length;
}

/// <summary>
/// The MediaPipe face landmarker as the engine runs it, from the one pinned file of its model entry,
/// <c>face_landmarker.task</c>. The bundle is a zip of three TFLite models (face detector, face
/// landmarks, blendshapes) and the geometry pipeline's canonical face. Each model is translated to an
/// ONNX graph in memory (<see cref="TfliteOnnxTranslator"/>) and used only when the graph's SHA-256
/// equals its pin; the model runtime then creates sessions from the bytes. Nothing is written to disk
/// and nothing but the official bundle is installed.
/// </summary>
internal sealed class FaceLandmarkerModel
{
    public const string DetectorEntry = "face_detector.tflite";
    public const string LandmarksEntry = "face_landmarks_detector.tflite";
    public const string BlendshapesEntry = "face_blendshapes.tflite";
    public const string GeometryEntry = "geometry_pipeline_metadata_landmarks.binarypb";

    /// <summary>SHA-256 of the translated graphs of the pinned bundle.</summary>
    public const string DetectorSha256 = "72ef0300cf3d3b89a92327d10545d3f28b91204c76a04cb7e2dd414c0f6cdc08";
    public const string LandmarksSha256 = "be9174785235d1b4f40ca3e2d1897f708de435384dd2be38c45ca487c1fd6a33";
    public const string BlendshapesSha256 = "c66206697368bc146e8c7df89a835a5038cb112db8786623675752ae1ec537c2";

    /// <summary>The number of vertices of the canonical face; the landmark model gives 10 iris points more.</summary>
    public const int MeshPoints = 468;

    private FaceLandmarkerModel(string id, LandmarkerGraph detector, LandmarkerGraph landmarks, LandmarkerGraph blendshapes, CanonicalFace canonical)
    {
        Id = id;
        Detector = detector;
        Landmarks = landmarks;
        Blendshapes = blendshapes;
        Canonical = canonical;
    }

    /// <summary>The model id readings record.</summary>
    public string Id { get; }

    /// <summary>BlazeFace short range: 128 x 128 RGB in -1..1 to 896 boxes with six keypoints, and their scores.</summary>
    public LandmarkerGraph Detector { get; }

    /// <summary>Face Mesh: 256 x 256 RGB in 0..1 to 478 points and the face presence logit.</summary>
    public LandmarkerGraph Landmarks { get; }

    /// <summary>146 landmark positions in pixels to 52 blendshape scores.</summary>
    public LandmarkerGraph Blendshapes { get; }

    public CanonicalFace Canonical { get; }

    /// <summary>
    /// Reads the verified bundle, translates its models and gives their graphs to the runtime. Throws
    /// <see cref="ModelUnavailableException"/> in the state <see cref="ModelInstallState.Failed"/> when the
    /// bundle cannot be read or a translated graph differs from its pin.
    /// </summary>
    public static FaceLandmarkerModel Load(ModelRuntime runtime, VerifiedModel model)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(model);
        if (model.Definition.Kind != ModelKind.FaceLandmarker)
        {
            throw new ArgumentException($"Model '{model.Id}' is not a face landmarker.", nameof(model));
        }

        var bundle = model.PathOf(ModelFileRole.Model);
        try
        {
            var entries = ReadEntries(bundle);
            var detector = Translate(runtime, bundle, entries, DetectorEntry, DetectorSha256, "regressors", "classificators");
            var landmarks = Translate(runtime, bundle, entries, LandmarksEntry, LandmarksSha256, "Identity", "Identity_1");
            var blendshapes = Translate(runtime, bundle, entries, BlendshapesEntry, BlendshapesSha256);
            return new FaceLandmarkerModel(model.Id, detector, landmarks, blendshapes, ReadCanonicalFace(entries[GeometryEntry]));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or OverflowException)
        {
            throw new ModelUnavailableException(model.Id, ModelInstallState.Failed, $"{model.Definition.DisplayName}: {ex.Message}");
        }
    }

    /// <summary>The four files the landmarker needs, read from the bundle.</summary>
    private static Dictionary<string, byte[]> ReadEntries(string bundle)
    {
        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var archive = ZipFile.OpenRead(bundle);
        foreach (var name in new[] { DetectorEntry, LandmarksEntry, BlendshapesEntry, GeometryEntry })
        {
            var entry = archive.GetEntry(name) ?? throw new InvalidDataException($"The bundle has no {name}.");
            using var stream = entry.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            entries[name] = copy.ToArray();
        }

        return entries;
    }

    /// <summary>
    /// Translates one model, checks the graph against its pin and gives it to the runtime under a name
    /// next to the bundle. <paramref name="outputs"/> names the TFLite outputs in the order the caller reads
    /// them; without names the graph must have exactly one output.
    /// </summary>
    private static LandmarkerGraph Translate(ModelRuntime runtime, string bundle, IReadOnlyDictionary<string, byte[]> entries, string entry, string sha256, params string[] outputs)
    {
        var tflite = TfliteModel.Read(entries[entry]);
        var onnx = TranslatePinned(entry, tflite, sha256);

        if (tflite.Inputs.Length != 1)
        {
            throw new InvalidDataException($"{entry} has {tflite.Inputs.Length} inputs; one was expected.");
        }

        string OutputNamed(string output)
        {
            var index = Array.FindIndex(tflite.Outputs, tensor => tflite.Tensors[tensor].Name == output);
            return index >= 0 ? TfliteOnnxTranslator.TensorName(tflite.Outputs[index]) : throw new InvalidDataException($"{entry} has no output {output}.");
        }

        var names = outputs.Length > 0
                ? outputs.Select(OutputNamed).ToArray()
                : tflite.Outputs.Length == 1 ? new[] { TfliteOnnxTranslator.TensorName(tflite.Outputs[0]) } : throw new InvalidDataException($"{entry} has {tflite.Outputs.Length} outputs; one was expected.");
        var path = runtime.AddGraph(Path.ChangeExtension(bundle, null) + "." + Path.ChangeExtension(entry, ".onnx"), onnx);
        return new LandmarkerGraph(path, TfliteOnnxTranslator.TensorName(tflite.Inputs[0]), names);
    }

    /// <summary>
    /// The ONNX graph of a TFLite model, only when its SHA-256 equals the pin: any other graph, from other
    /// model bytes or another translation, is refused with <see cref="InvalidDataException"/>.
    /// </summary>
    internal static byte[] TranslatePinned(string entry, TfliteModel tflite, string sha256)
    {
        var onnx = TfliteOnnxTranslator.Translate(tflite);
        var actual = Convert.ToHexStringLower(SHA256.HashData(onnx));
        return string.Equals(actual, sha256, StringComparison.Ordinal)
                ? onnx
                : throw new InvalidDataException($"{entry} translates to a graph with SHA-256 {actual}; the pinned graph has {sha256}.");
    }

    /// <summary>The files of a verified bundle the landmarker reads, by name.</summary>
    internal static IReadOnlyDictionary<string, byte[]> ReadBundle(VerifiedModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        return ReadEntries(model.PathOf(ModelFileRole.Model));
    }

    /// <summary>
    /// The canonical face from the geometry pipeline metadata (a protobuf): the mesh's vertex buffer,
    /// five values per vertex of which the first three are the position, and the weighted landmark basis.
    /// Metadata for landmarks from a face detection pipeline, another vertex layout or another number of
    /// vertices is refused.
    /// </summary>
    public static CanonicalFace ReadCanonicalFace(byte[] metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var vertices = new List<float>();
        var weights = new double[MeshPoints];
        var weighted = 0;
        foreach (var (field, wire, value, number) in Protobuf.Fields(metadata))
        {
            switch (field)
            {
                case 1 when wire == Protobuf.Length:
                    foreach (var (meshField, meshWire, meshValue, meshNumber) in Protobuf.Fields(value))
                    {
                        if (meshField == 1 && meshNumber != 0)
                        {
                            throw new InvalidDataException("The canonical face has another vertex layout than position and texture.");
                        }

                        if (meshField == 3)
                        {
                            if (meshWire == Protobuf.Length)
                            {
                                for (var offset = 0; offset + 4 <= meshValue.Length; offset += 4)
                                {
                                    vertices.Add(BinaryPrimitives.ReadSingleLittleEndian(meshValue.AsSpan(offset)));
                                }
                            }
                            else if (meshWire == Protobuf.Fixed32)
                            {
                                vertices.Add(BinaryPrimitives.ReadSingleLittleEndian(meshValue));
                            }
                        }
                    }

                    break;
                case 2 when wire == Protobuf.Length:
                {
                    var landmark = 0UL;
                    var weight = 0f;
                    foreach (var (refField, refWire, refValue, refNumber) in Protobuf.Fields(value))
                    {
                        if (refField == 1 && refWire == Protobuf.Varint)
                        {
                            landmark = refNumber;
                        }
                        else if (refField == 2 && refWire == Protobuf.Fixed32)
                        {
                            weight = BinaryPrimitives.ReadSingleLittleEndian(refValue);
                        }
                    }

                    if (landmark >= MeshPoints || !(weight >= 0))
                    {
                        throw new InvalidDataException("The landmark basis names a vertex outside the canonical face or has a negative weight.");
                    }

                    weights[landmark] = weight;
                    weighted++;
                    break;
                }

                case 3 when number == 2:
                    throw new InvalidDataException("The geometry metadata is for landmarks of a face detection pipeline.");
            }
        }

        if (vertices.Count != MeshPoints * 5 || weighted == 0 || weights.Sum() <= 1e-9)
        {
            throw new InvalidDataException($"The canonical face has {vertices.Count / 5} vertices and {weighted} weighted landmarks; {MeshPoints} vertices and a landmark basis were expected.");
        }

        var x = new double[MeshPoints];
        var y = new double[MeshPoints];
        var z = new double[MeshPoints];
        for (var index = 0; index < MeshPoints; index++)
        {
            x[index] = vertices[index * 5];
            y[index] = vertices[(index * 5) + 1];
            z[index] = vertices[(index * 5) + 2];
        }

        return new CanonicalFace(x, y, z, weights);
    }

    /// <summary>The fields of a protobuf message, in order, with each value's bytes or number.</summary>
    private static class Protobuf
    {
        public const int Varint = 0;
        public const int Fixed64 = 1;
        public const int Length = 2;
        public const int Fixed32 = 5;

        public static IEnumerable<(int Field, int Wire, byte[] Value, ulong Number)> Fields(byte[] message)
        {
            var position = 0;
            while (position < message.Length)
            {
                var key = ReadVarint(message, ref position);
                var field = (int)(key >> 3);
                var wire = (int)(key & 7);
                switch (wire)
                {
                    case Varint:
                        yield return (field, wire, Array.Empty<byte>(), ReadVarint(message, ref position));
                        break;
                    case Fixed64:
                        yield return (field, wire, Take(message, ref position, 8), 0);
                        break;
                    case Length:
                    {
                        var length = ReadVarint(message, ref position);
                        if (length > (ulong)(message.Length - position))
                        {
                            throw new InvalidDataException("A protobuf field runs past its message.");
                        }

                        yield return (field, wire, Take(message, ref position, (int)length), 0);
                        break;
                    }

                    case Fixed32:
                        yield return (field, wire, Take(message, ref position, 4), 0);
                        break;
                    default:
                        throw new InvalidDataException($"The protobuf wire type {wire} is not read here.");
                }
            }
        }

        private static ulong ReadVarint(byte[] message, ref int position)
        {
            var value = 0UL;
            for (var shift = 0; shift < 64; shift += 7)
            {
                if (position >= message.Length)
                {
                    throw new InvalidDataException("A protobuf varint runs past its message.");
                }

                var part = message[position++];
                value |= (ulong)(part & 0x7F) << shift;
                if ((part & 0x80) == 0)
                {
                    return value;
                }
            }

            throw new InvalidDataException("A protobuf varint is too long.");
        }

        private static byte[] Take(byte[] message, ref int position, int length)
        {
            if (length > message.Length - position)
            {
                throw new InvalidDataException("A protobuf field runs past its message.");
            }

            var value = message.AsSpan(position, length).ToArray();
            position += length;
            return value;
        }
    }
}
