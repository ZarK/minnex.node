using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Minnex.Node.Runtime;

/// <summary>
/// Translates a TFLite model into an ONNX graph of opset 18, in memory. It keeps TFLite's NHWC layout
/// for every tensor and wraps convolutions and pooling in transposes to NCHW and back, which ONNX
/// Runtime folds away. Float16 weights behind DEQUANTIZE become float32 initializers. It supports
/// exactly the operations of the face landmarker's three models and refuses any other operation,
/// fused activation, option or element type.
/// </summary>
/// <remarks>
/// The translation is deterministic: the same model always gives the same bytes, down to the order
/// of initializers and the generated names, so a translated graph can be pinned by its SHA-256. The
/// ONNX protobuf is written by hand: fields in number order within each message, repeated scalars
/// unpacked, and every name a counter makes unique.
/// </remarks>
internal static class TfliteOnnxTranslator
{
    /// <summary>The producer name the translated graphs carry; the pinned hashes include it.</summary>
    public const string ProducerName = "tflite2onnx_min";

    public const long IrVersion = 8;

    public const long OpsetVersion = 18;

    /// <summary>Translates a model; throws <see cref="InvalidDataException"/> for anything outside the supported operations.</summary>
    public static byte[] Translate(TfliteModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (!BitConverter.IsLittleEndian)
        {
            throw new PlatformNotSupportedException("Model translation writes little-endian tensor bytes.");
        }

        return new Translation(model).Run();
    }

    /// <summary>The ONNX name of a TFLite tensor: its index.</summary>
    public static string TensorName(int index) => string.Create(CultureInfo.InvariantCulture, $"t{index}");

    private static class Code
    {
        public const int Add = 0;
        public const int Concatenation = 2;
        public const int Conv2D = 3;
        public const int DepthwiseConv2D = 4;
        public const int Dequantize = 6;
        public const int Logistic = 14;
        public const int MaxPool2D = 17;
        public const int Mul = 18;
        public const int Relu = 19;
        public const int Reshape = 22;
        public const int Pad = 34;
        public const int Transpose = 39;
        public const int Mean = 40;
        public const int Sub = 41;
        public const int Div = 42;
        public const int StridedSlice = 45;
        public const int Prelu = 54;
        public const int Neg = 59;
        public const int Sum = 74;
        public const int Sqrt = 75;
        public const int Rsqrt = 76;
        public const int SquaredDifference = 99;
    }

    /// <summary>
    /// The builtin options union types of the supported operations: the options they read, and the
    /// options without fields that some operations carry.
    /// </summary>
    private static class Options
    {
        public const byte None = 0;
        public const byte Conv2D = 1;
        public const byte DepthwiseConv2D = 2;
        public const byte Pool2D = 5;
        public const byte Concatenation = 10;
        public const byte Add = 11;
        public const byte Reshape = 17;
        public const byte Mul = 21;
        public const byte Pad = 22;
        public const byte Transpose = 26;
        public const byte Reducer = 27;
        public const byte Sub = 28;
        public const byte Div = 29;
        public const byte StridedSlice = 32;
        public const byte Dequantize = 38;
        public const byte Neg = 42;
        public const byte SquaredDifference = 76;
    }

    private const byte Float32 = 0;
    private const byte Float16 = 1;
    private const byte Int32 = 2;
    private const byte Int64 = 4;
    private const int FusedNone = 0;
    private const int FusedRelu = 1;
    private const int PaddingSame = 0;

    /// <summary>A constant array: its shape and its values of one element type.</summary>
    private sealed class Constant
    {
        public Constant(int[] shape, float[] values)
        {
            Shape = shape;
            Floats = values;
        }

        public Constant(int[] shape, Half[] values)
        {
            Shape = shape;
            Halves = values;
        }

        public Constant(int[] shape, int[] values)
        {
            Shape = shape;
            Ints = values;
        }

        public Constant(int[] shape, long[] values)
        {
            Shape = shape;
            Longs = values;
        }

        /// <summary>A constant of an element type no supported operation reads; any use of it fails.</summary>
        private Constant(int[] shape)
        {
            Shape = shape;
        }

        public static Constant Unsupported(int[] shape) => new(shape);

        public int[] Shape { get; }

        public float[]? Floats { get; }

        public Half[]? Halves { get; }

        public int[]? Ints { get; }

        public long[]? Longs { get; }

        /// <summary>The values as float32; float16 widens exactly.</summary>
        public Constant AsFloat32() => Floats is not null
                ? this
                : Halves is not null
                        ? new Constant(Shape, Halves.Select(value => (float)value).ToArray())
                        : throw new InvalidDataException("A float constant is not a float array.");

        /// <summary>A copy of the values as int64.</summary>
        public long[] AsInt64() => Longs?.ToArray() ?? Ints?.Select(value => (long)value).ToArray() ?? throw new InvalidDataException("An integer constant is not an integer array.");
    }

    private sealed class Translation
    {
        private readonly TfliteModel model;
        private readonly Dictionary<int, Constant> constants = new();
        private readonly HashSet<int> emitted = new();
        private readonly List<byte[]> nodes = new();
        private readonly List<byte[]> initializers = new();
        private int counter;

        public Translation(TfliteModel model)
        {
            this.model = model;
            for (var index = 0; index < model.Tensors.Count; index++)
            {
                if (model.Tensors[index].Data is not null)
                {
                    constants[index] = Read(model.Tensors[index]);
                }
            }
        }

        public byte[] Run()
        {
            foreach (var op in model.Operators)
            {
                if (op.Outputs.Length != 1 || op.Inputs.Length < InputsOf(op.Code))
                {
                    throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"TFLite operation {op.Code} has {op.Inputs.Length} inputs and {op.Outputs.Length} outputs."));
                }

                Translate(op);
            }

            var graph = new ProtoWriter();
            foreach (var node in nodes)
            {
                graph.Bytes(1, node);
            }

            graph.Text(2, "main");
            foreach (var initializer in initializers)
            {
                graph.Bytes(5, initializer);
            }

            foreach (var input in model.Inputs)
            {
                graph.Bytes(11, ValueInfo(TensorName(input), model.Tensors[input].Shape));
            }

            foreach (var output in model.Outputs)
            {
                graph.Bytes(12, ValueInfo(TensorName(output), model.Tensors[output].Shape));
            }

            var opset = new ProtoWriter();
            opset.Text(1, string.Empty);
            opset.Varint(2, OpsetVersion);
            var file = new ProtoWriter();
            file.Varint(1, IrVersion);
            file.Text(2, ProducerName);
            file.Bytes(7, graph.ToArray());
            file.Bytes(8, opset.ToArray());
            return file.ToArray();
        }

        /// <summary>The inputs a supported operation reads at least; optional inputs such as a bias come after them.</summary>
        private static int InputsOf(int code) => code switch
        {
            Code.StridedSlice => 4,
            Code.Conv2D or Code.DepthwiseConv2D or Code.Pad or Code.Add or Code.Mul or Code.Sub or Code.Div or Code.Prelu
                    or Code.SquaredDifference or Code.Mean or Code.Sum or Code.Transpose => 2,
            _ => 1,
        };

        private void Translate(TfliteOperator op)
        {
            var ins = op.Inputs;
            var output = op.Outputs[0];
            var name = TensorName(output);
            switch (op.Code)
            {
                case Code.Dequantize:
                    Accept(op, Options.None, Options.Dequantize);
                    if (!constants.TryGetValue(ins[0], out var source))
                    {
                        throw new InvalidDataException("DEQUANTIZE of a value computed at run time is not supported.");
                    }

                    constants[output] = source.AsFloat32();
                    return;

                case Code.Conv2D:
                case Code.DepthwiseConv2D:
                    Convolution(op, name);
                    return;

                case Code.MaxPool2D:
                {
                    var options = Expect(op, Options.Pool2D);
                    var kernel = new long[] { options.Int32(4, 0), options.Int32(3, 0) };
                    var strides = new long[] { options.Int32(2, 0), options.Int32(1, 0) };
                    var inputShape = model.Tensors[ins[0]].Shape;
                    var pads = options.Byte(0, 0) == PaddingSame ? SamePads(inputShape, kernel, strides, new long[] { 1, 1 }) : new long[] { 0, 0, 0, 0 };
                    var nchw = Node("Transpose", new[] { Input(ins[0]) }, null, Ints("perm", 0, 3, 1, 2));
                    var pooled = Node("MaxPool", new[] { nchw }, null, Ints("kernel_shape", kernel), Ints("strides", strides), Ints("pads", pads));
                    WithActivation(options.Byte(5, 0), name, target => Node("Transpose", new[] { pooled }, target, Ints("perm", 0, 2, 3, 1)));
                    return;
                }

                case Code.Pad:
                {
                    Accept(op, Options.None, Options.Pad);
                    var pads = ConstantOf(ins[1]).AsInt64();
                    var rank = pads.Length / 2;
                    var ordered = Enumerable.Range(0, rank).Select(axis => pads[axis * 2]).Concat(Enumerable.Range(0, rank).Select(axis => pads[(axis * 2) + 1])).ToArray();
                    var data = Input(ins[0]);
                    Node("Pad", new[] { data, Const(new Constant(new[] { ordered.Length }, ordered), "pads") }, name);
                    return;
                }

                case Code.Add:
                case Code.Mul:
                case Code.Sub:
                case Code.Div:
                {
                    var (optionsType, operation) = op.Code switch
                    {
                        Code.Add => (Options.Add, "Add"),
                        Code.Mul => (Options.Mul, "Mul"),
                        Code.Sub => (Options.Sub, "Sub"),
                        _ => (Options.Div, "Div"),
                    };
                    var fused = op.OptionsType == Options.None ? (byte)0 : Expect(op, optionsType).Byte(0, 0);
                    var left = Input(ins[0]);
                    var right = Input(ins[1]);
                    WithActivation(fused, name, target => Node(operation, new[] { left, right }, target));
                    return;
                }

                case Code.Prelu:
                    Accept(op, Options.None);
                    Node("PRelu", new[] { Input(ins[0]), Input(ins[1]) }, name);
                    return;

                case Code.Relu:
                    Accept(op, Options.None);
                    Node("Relu", new[] { Input(ins[0]) }, name);
                    return;

                case Code.Logistic:
                    Accept(op, Options.None);
                    Node("Sigmoid", new[] { Input(ins[0]) }, name);
                    return;

                case Code.Neg:
                    Accept(op, Options.None, Options.Neg);
                    Node("Neg", new[] { Input(ins[0]) }, name);
                    return;

                case Code.Sqrt:
                    Accept(op, Options.None);
                    Node("Sqrt", new[] { Input(ins[0]) }, name);
                    return;

                case Code.Rsqrt:
                {
                    Accept(op, Options.None);
                    var root = Node("Sqrt", new[] { Input(ins[0]) }, null);
                    Node("Reciprocal", new[] { root }, name);
                    return;
                }

                case Code.SquaredDifference:
                {
                    Accept(op, Options.None, Options.SquaredDifference);
                    var difference = Node("Sub", new[] { Input(ins[0]), Input(ins[1]) }, null);
                    Node("Mul", new[] { difference, difference }, name);
                    return;
                }

                case Code.Reshape:
                {
                    Accept(op, Options.None, Options.Reshape);
                    var shape = model.Tensors[output].Shape.Select(value => (long)value).ToArray();
                    var data = Input(ins[0]);
                    Node("Reshape", new[] { data, Const(new Constant(new[] { shape.Length }, shape), "shape") }, name);
                    return;
                }

                case Code.Concatenation:
                {
                    var options = Expect(op, Options.Concatenation);
                    var axis = options.Int32(0, 0);
                    WithActivation(options.Byte(1, 0), name, target => Node("Concat", ins.Select(Input).ToArray(), target, Int("axis", axis)));
                    return;
                }

                case Code.Mean:
                case Code.Sum:
                {
                    var options = Expect(op, Options.Reducer);
                    var axes = ConstantOf(ins[1]).AsInt64();
                    var data = Input(ins[0]);
                    Node(op.Code == Code.Mean ? "ReduceMean" : "ReduceSum", new[] { data, Const(new Constant(new[] { axes.Length }, axes), "axes") }, name, Int("keepdims", options.Bool(0, false) ? 1 : 0));
                    return;
                }

                case Code.Transpose:
                {
                    Accept(op, Options.None, Options.Transpose);
                    var perm = ConstantOf(ins[1]).AsInt64();
                    Node("Transpose", new[] { Input(ins[0]) }, name, Ints("perm", perm));
                    return;
                }

                case Code.StridedSlice:
                    StridedSlice(op, name);
                    return;

                default:
                    throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"The TFLite operation {op.Code} is not supported."));
            }
        }

        private void Convolution(TfliteOperator op, string name)
        {
            var depthwise = op.Code == Code.DepthwiseConv2D;
            var options = Expect(op, depthwise ? Options.DepthwiseConv2D : Options.Conv2D);
            var ins = op.Inputs;
            var weights = ConstantOf(ins[1]).AsFloat32();
            var inputShape = model.Tensors[ins[0]].Shape;
            if (weights.Shape.Length != 4 || inputShape.Length != 4)
            {
                throw new InvalidDataException("A convolution needs four-dimensional weights and input.");
            }

            // TFLite keeps [out, kh, kw, in] (depthwise: [1, kh, kw, channels]); ONNX wants [out, in / group, kh, kw].
            var kernel = depthwise ? Transpose(weights, 3, 0, 1, 2) : Transpose(weights, 0, 3, 1, 2);
            var group = depthwise ? inputShape[3] : 1;
            var kh = kernel.Shape[2];
            var kw = kernel.Shape[3];
            var strides = new long[] { options.Int32(2, 0), options.Int32(1, 0) };
            var dilations = depthwise
                    ? new long[] { options.Int32(6, 1), options.Int32(5, 1) }
                    : new long[] { options.Int32(5, 1), options.Int32(4, 1) };
            var pads = options.Byte(0, 0) == PaddingSame ? SamePads(inputShape, new long[] { kh, kw }, strides, dilations) : new long[] { 0, 0, 0, 0 };
            var nchw = Node("Transpose", new[] { Input(ins[0]) }, null, Ints("perm", 0, 3, 1, 2));
            var inputs = new List<string> { nchw, Const(kernel, "w") };
            if (ins.Length > 2 && ins[2] >= 0)
            {
                inputs.Add(Const(ConstantOf(ins[2]).AsFloat32(), "b"));
            }

            var convolved = Node("Conv", inputs.ToArray(), null, Ints("kernel_shape", kh, kw), Ints("strides", strides), Ints("dilations", dilations), Ints("pads", pads), Int("group", group));
            WithActivation(options.Byte(depthwise ? 4 : 3, 0), name, target => Node("Transpose", new[] { convolved }, target, Ints("perm", 0, 2, 3, 1)));
        }

        private void StridedSlice(TfliteOperator op, string name)
        {
            var options = Expect(op, Options.StridedSlice);
            if (options.Int32(2, 0) != 0 || options.Int32(3, 0) != 0)
            {
                throw new InvalidDataException("STRIDED_SLICE with an ellipsis or new-axis mask is not supported.");
            }

            if (options.Bool(5, false))
            {
                throw new InvalidDataException("STRIDED_SLICE with offsets is not supported.");
            }

            var ins = op.Inputs;
            var begin = ConstantOf(ins[1]).AsInt64();
            var end = ConstantOf(ins[2]).AsInt64();
            var steps = ConstantOf(ins[3]).AsInt64();
            var rank = begin.Length;
            if (end.Length != rank || steps.Length != rank)
            {
                throw new InvalidDataException("STRIDED_SLICE needs as many ends and strides as begins.");
            }

            var beginMask = options.Int32(0, 0);
            var endMask = options.Int32(1, 0);
            var shrinkMask = options.Int32(4, 0);
            var shrink = new List<long>();
            for (var axis = 0; axis < rank; axis++)
            {
                var far = steps[axis] > 0 ? long.MaxValue : long.MinValue;
                if (((beginMask >> axis) & 1) != 0)
                {
                    begin[axis] = steps[axis] > 0 ? 0 : -1;
                }

                if (((endMask >> axis) & 1) != 0)
                {
                    end[axis] = far;
                }

                if (((shrinkMask >> axis) & 1) != 0)
                {
                    end[axis] = begin[axis] != -1 ? begin[axis] + 1 : far;
                    shrink.Add(axis);
                }
            }

            var data = Input(ins[0]);
            var starts = Const(new Constant(new[] { rank }, begin), "starts");
            var ends = Const(new Constant(new[] { rank }, end), "ends");
            var axes = Const(new Constant(new[] { rank }, Enumerable.Range(0, rank).Select(axis => (long)axis).ToArray()), "axes");
            var strides = Const(new Constant(new[] { rank }, steps), "steps");
            var sliced = Node("Slice", new[] { data, starts, ends, axes, strides }, shrink.Count > 0 ? null : name);
            if (shrink.Count > 0)
            {
                Node("Squeeze", new[] { sliced, Const(new Constant(new[] { shrink.Count }, shrink.ToArray()), "sq") }, name);
            }
        }

        /// <summary>Emits a node whose output is <paramref name="name"/>, through a fused activation when the operation has one.</summary>
        private void WithActivation(byte fused, string name, Func<string, string> emit)
        {
            switch (fused)
            {
                case FusedNone:
                    emit(name);
                    return;
                case FusedRelu:
                {
                    var before = Fresh("pre");
                    emit(before);
                    Node("Relu", new[] { before }, name);
                    return;
                }

                default:
                    throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"The fused activation {fused} is not supported."));
            }
        }

        /// <summary>The options the operator must have, of the given type.</summary>
        private static FlatTable Expect(TfliteOperator op, byte optionsType)
        {
            Accept(op, optionsType);
            return op.Options ?? throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"TFLite operation {op.Code} has no options."));
        }

        /// <summary>Refuses an operator whose options are of another type than the ones given: options it would ignore could change what it does.</summary>
        private static void Accept(TfliteOperator op, params byte[] optionsTypes)
        {
            if (!optionsTypes.Contains(op.OptionsType))
            {
                throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture, $"TFLite operation {op.Code} has options of type {op.OptionsType}."));
            }
        }

        /// <summary>The ONNX name of an input tensor; a constant becomes an initializer on its first use.</summary>
        private string Input(int index)
        {
            if (index < 0)
            {
                throw new InvalidDataException("An operator uses an optional input that is absent.");
            }

            if (constants.TryGetValue(index, out var constant) && emitted.Add(index))
            {
                initializers.Add(TensorProto(TensorName(index), constant.Halves is null ? constant : constant.AsFloat32()));
            }

            return TensorName(index);
        }

        private Constant ConstantOf(int index) =>
                index >= 0 && constants.TryGetValue(index, out var constant) ? constant : throw new InvalidDataException($"Tensor {index} must be a constant.");

        /// <summary>A new initializer with a generated name.</summary>
        private string Const(Constant value, string prefix)
        {
            var name = Fresh(prefix);
            initializers.Add(TensorProto(name, value));
            return name;
        }

        /// <summary>A node with a generated name; its output is generated too unless <paramref name="output"/> names it.</summary>
        private string Node(string operation, string[] inputs, string? output, params byte[][] attributes)
        {
            output ??= Fresh(operation);
            var node = new ProtoWriter();
            foreach (var input in inputs)
            {
                node.Text(1, input);
            }

            node.Text(2, output);
            node.Text(3, Fresh("n" + operation));
            node.Text(4, operation);
            foreach (var attribute in attributes)
            {
                node.Bytes(5, attribute);
            }

            nodes.Add(node.ToArray());
            return output;
        }

        private string Fresh(string prefix)
        {
            counter++;
            return string.Create(CultureInfo.InvariantCulture, $"{prefix}__{counter}");
        }

        private static Constant Read(TfliteTensor tensor)
        {
            var count = tensor.Shape.Aggregate(1L, (product, dimension) => product * dimension);
            var data = tensor.Data!;
            var size = tensor.Type switch
            {
                Float32 => 4,
                Float16 => 2,
                Int32 => 4,
                Int64 => 8,
                _ => 0,
            };
            if (size == 0)
            {
                // Other element types fail only where an operation uses them.
                return Constant.Unsupported(tensor.Shape);
            }

            if (data.Length != count * size)
            {
                throw new InvalidDataException($"Tensor {tensor.Name} has {data.Length} bytes for {count} values of {size} bytes.");
            }

            return tensor.Type switch
            {
                Float32 => new Constant(tensor.Shape, MemoryMarshal.Cast<byte, float>(data).ToArray()),
                Float16 => new Constant(tensor.Shape, MemoryMarshal.Cast<byte, Half>(data).ToArray()),
                Int32 => new Constant(tensor.Shape, MemoryMarshal.Cast<byte, int>(data).ToArray()),
                _ => new Constant(tensor.Shape, MemoryMarshal.Cast<byte, long>(data).ToArray()),
            };
        }
    }

    /// <summary>SAME padding of a 2-D window over the H and W axes of an NHWC input: [top, left, bottom, right].</summary>
    private static long[] SamePads(int[] inputShape, long[] kernel, long[] strides, long[] dilations)
    {
        if (inputShape.Length != 4)
        {
            throw new InvalidDataException("SAME padding needs an NHWC input.");
        }

        var before = new long[2];
        var after = new long[2];
        for (var axis = 0; axis < 2; axis++)
        {
            long size = inputShape[axis + 1];
            if (strides[axis] <= 0)
            {
                throw new InvalidDataException("A window stride must be positive.");
            }

            var outputSize = (size + strides[axis] - 1) / strides[axis];
            var total = Math.Max(((outputSize - 1) * strides[axis]) + ((kernel[axis] - 1) * dilations[axis]) + 1 - size, 0);
            before[axis] = total / 2;
            after[axis] = total - (total / 2);
        }

        return new[] { before[0], before[1], after[0], after[1] };
    }

    /// <summary>A float array with its axes permuted, in row-major order.</summary>
    private static Constant Transpose(Constant value, params int[] permutation)
    {
        var shape = value.Shape;
        var source = value.Floats!;
        var rank = shape.Length;
        var sourceStrides = new int[rank];
        var stride = 1;
        for (var axis = rank - 1; axis >= 0; axis--)
        {
            sourceStrides[axis] = stride;
            stride *= shape[axis];
        }

        var target = permutation.Select(axis => shape[axis]).ToArray();
        var values = new float[source.Length];
        var index = new int[rank];
        for (var position = 0; position < values.Length; position++)
        {
            var offset = 0;
            for (var axis = 0; axis < rank; axis++)
            {
                offset += index[axis] * sourceStrides[permutation[axis]];
            }

            values[position] = source[offset];
            for (var axis = rank - 1; axis >= 0; axis--)
            {
                if (++index[axis] < target[axis])
                {
                    break;
                }

                index[axis] = 0;
            }
        }

        return new Constant(target, values);
    }

    /// <summary>An ONNX TensorProto: dims, data type, name and raw little-endian data. A scalar is written as one value of shape [1].</summary>
    private static byte[] TensorProto(string name, Constant value)
    {
        var tensor = new ProtoWriter();
        foreach (var dimension in value.Shape.Length == 0 ? new[] { 1 } : value.Shape)
        {
            tensor.Varint(1, dimension);
        }

        ReadOnlySpan<byte> raw;
        long type;
        if (value.Floats is not null)
        {
            type = 1;
            raw = MemoryMarshal.AsBytes(value.Floats.AsSpan());
        }
        else if (value.Ints is not null)
        {
            type = 6;
            raw = MemoryMarshal.AsBytes(value.Ints.AsSpan());
        }
        else if (value.Longs is not null)
        {
            type = 7;
            raw = MemoryMarshal.AsBytes(value.Longs.AsSpan());
        }
        else
        {
            throw new InvalidDataException($"The constant {name} has an element type ONNX initializers here do not take.");
        }

        tensor.Varint(2, type);
        tensor.Text(8, name);
        tensor.Bytes(9, raw);
        return tensor.ToArray();
    }

    /// <summary>An ONNX ValueInfoProto of a float tensor with a fixed shape.</summary>
    private static byte[] ValueInfo(string name, int[] shape)
    {
        var dimensions = new ProtoWriter();
        foreach (var dimension in shape)
        {
            var entry = new ProtoWriter();
            entry.Varint(1, dimension);
            dimensions.Bytes(1, entry.ToArray());
        }

        var tensorType = new ProtoWriter();
        tensorType.Varint(1, 1);
        tensorType.Bytes(2, dimensions.ToArray());
        var type = new ProtoWriter();
        type.Bytes(1, tensorType.ToArray());
        var info = new ProtoWriter();
        info.Text(1, name);
        info.Bytes(2, type.ToArray());
        return info.ToArray();
    }

    private static byte[] Int(string name, long value)
    {
        var attribute = new ProtoWriter();
        attribute.Text(1, name);
        attribute.Varint(3, value);
        attribute.Varint(20, 2);
        return attribute.ToArray();
    }

    private static byte[] Ints(string name, params long[] values)
    {
        var attribute = new ProtoWriter();
        attribute.Text(1, name);
        foreach (var value in values)
        {
            attribute.Varint(8, value);
        }

        attribute.Varint(20, 7);
        return attribute.ToArray();
    }

    /// <summary>Protobuf fields in the order they are written.</summary>
    private sealed class ProtoWriter
    {
        private readonly MemoryStream stream = new();

        public void Varint(int field, long value)
        {
            Raw((ulong)field << 3);
            Raw(unchecked((ulong)value));
        }

        public void Bytes(int field, ReadOnlySpan<byte> value)
        {
            Raw(((ulong)field << 3) | 2);
            Raw((ulong)value.Length);
            stream.Write(value);
        }

        public void Text(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));

        public byte[] ToArray() => stream.ToArray();

        private void Raw(ulong value)
        {
            while (value >= 0x80)
            {
                stream.WriteByte((byte)(value | 0x80));
                value >>= 7;
            }

            stream.WriteByte((byte)value);
        }
    }
}
