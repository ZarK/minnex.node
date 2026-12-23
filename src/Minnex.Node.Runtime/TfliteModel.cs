using System.Buffers.Binary;
using System.Text;

namespace Minnex.Node.Runtime;

/// <summary>A tensor of a TFLite model: its name, shape, element type and constant bytes, if it has any.</summary>
/// <param name="Type">The TFLite element type: 0 float32, 1 float16, 2 int32, 3 uint8, 4 int64, 9 int8.</param>
internal sealed record TfliteTensor(string Name, int[] Shape, byte Type, byte[]? Data);

/// <summary>An operator of a TFLite model: its builtin code, input and output tensors, and its options table.</summary>
/// <param name="Inputs">Tensor indices; -1 marks an optional input that is absent.</param>
/// <param name="OptionsType">The builtin options union type; 0 when the operator has no options.</param>
internal sealed record TfliteOperator(int Code, int[] Inputs, int[] Outputs, byte OptionsType, FlatTable? Options);

/// <summary>
/// The first subgraph of a TFLite model, read from its flatbuffer: tensors with their constant data,
/// the graph's inputs and outputs, and the operators in order. Only what a translation to ONNX needs is
/// read; every offset is checked against the file, and a model whose buffers live outside the
/// flatbuffer is refused.
/// </summary>
internal sealed class TfliteModel
{
    private TfliteModel(IReadOnlyList<TfliteTensor> tensors, int[] inputs, int[] outputs, IReadOnlyList<TfliteOperator> operators)
    {
        Tensors = tensors;
        Inputs = inputs;
        Outputs = outputs;
        Operators = operators;
    }

    public IReadOnlyList<TfliteTensor> Tensors { get; }

    public int[] Inputs { get; }

    public int[] Outputs { get; }

    public IReadOnlyList<TfliteOperator> Operators { get; }

    /// <summary>Reads a model file. Throws <see cref="InvalidDataException"/> for a file that is not a readable TFLite model.</summary>
    public static TfliteModel Read(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var model = FlatTable.Root(bytes);
        var codes = new int[model.VectorLength(1)];
        for (var index = 0; index < codes.Length; index++)
        {
            var code = model.VectorTable(1, index);

            // Newer files keep the code in builtin_code; older ones in the deprecated byte field.
            codes[index] = Math.Max(code.Int32(3, 0), code.SByte(0, 0));
        }

        var buffers = new byte[]?[model.VectorLength(4)];
        for (var index = 0; index < buffers.Length; index++)
        {
            var buffer = model.VectorTable(4, index);
            if (buffer.UInt64(1, 0) > 1)
            {
                throw new InvalidDataException("The TFLite model keeps a buffer outside its flatbuffer.");
            }

            buffers[index] = buffer.ByteVector(0);
        }

        if (model.VectorLength(2) < 1)
        {
            throw new InvalidDataException("The TFLite model has no subgraph.");
        }

        var graph = model.VectorTable(2, 0);
        var tensors = new TfliteTensor[graph.VectorLength(0)];
        for (var index = 0; index < tensors.Length; index++)
        {
            var tensor = graph.VectorTable(0, index);
            var buffer = tensor.UInt32(2, 0);
            if (buffer >= buffers.Length)
            {
                throw new InvalidDataException($"Tensor {index} names buffer {buffer} of {buffers.Length}.");
            }

            var data = buffers[buffer];
            tensors[index] = new TfliteTensor(
                    tensor.String(3) ?? string.Empty,
                    tensor.Int32Vector(0) ?? Array.Empty<int>(),
                    tensor.Byte(1, 0),
                    data is { Length: > 0 } ? data : null);
        }

        var operators = new TfliteOperator[graph.VectorLength(3)];
        for (var index = 0; index < operators.Length; index++)
        {
            var op = graph.VectorTable(3, index);
            var opcode = op.UInt32(0, 0);
            if (opcode >= codes.Length)
            {
                throw new InvalidDataException($"Operator {index} names operator code {opcode} of {codes.Length}.");
            }

            var optionsType = op.Byte(3, 0);
            operators[index] = new TfliteOperator(
                    codes[opcode],
                    op.Int32Vector(1) ?? Array.Empty<int>(),
                    op.Int32Vector(2) ?? Array.Empty<int>(),
                    optionsType,
                    optionsType == 0 ? null : op.Table(4));
        }

        var inputs = graph.Int32Vector(1) ?? Array.Empty<int>();
        var outputs = graph.Int32Vector(2) ?? Array.Empty<int>();
        foreach (var tensor in inputs.Concat(outputs).Concat(operators.SelectMany(op => op.Inputs.Where(input => input >= 0).Concat(op.Outputs))))
        {
            if (tensor < 0 || tensor >= tensors.Length)
            {
                throw new InvalidDataException($"The TFLite model names tensor {tensor} of {tensors.Length}.");
            }
        }

        return new TfliteModel(tensors, inputs, outputs, operators);
    }
}

/// <summary>
/// A table of a flatbuffer: its fields by index, read little-endian with every offset checked against
/// the buffer. A field the table does not store reads as its default.
/// </summary>
internal readonly struct FlatTable
{
    private readonly byte[] buffer;
    private readonly int position;
    private readonly int vtable;
    private readonly int vtableSize;

    private FlatTable(byte[] buffer, int position)
    {
        this.buffer = buffer;
        this.position = position;
        Check(buffer, position, 4);
        vtable = checked(position - BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(position)));
        Check(buffer, vtable, 4);
        vtableSize = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(vtable));
        Check(buffer, vtable, vtableSize);
    }

    /// <summary>The root table of a flatbuffer.</summary>
    public static FlatTable Root(byte[] buffer)
    {
        Check(buffer, 0, 4);
        return new FlatTable(buffer, checked((int)BinaryPrimitives.ReadUInt32LittleEndian(buffer)));
    }

    public int Int32(int field, int fallback) => FieldAt(field, 4) is { } at ? BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(at)) : fallback;

    public uint UInt32(int field, uint fallback) => FieldAt(field, 4) is { } at ? BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(at)) : fallback;

    public ulong UInt64(int field, ulong fallback) => FieldAt(field, 8) is { } at ? BinaryPrimitives.ReadUInt64LittleEndian(buffer.AsSpan(at)) : fallback;

    public byte Byte(int field, byte fallback) => FieldAt(field, 1) is { } at ? buffer[at] : fallback;

    public sbyte SByte(int field, sbyte fallback) => FieldAt(field, 1) is { } at ? unchecked((sbyte)buffer[at]) : fallback;

    public bool Bool(int field, bool fallback) => FieldAt(field, 1) is { } at ? buffer[at] != 0 : fallback;

    /// <summary>The table a field refers to, or none.</summary>
    public FlatTable? Table(int field) => Target(field) is { } target ? new FlatTable(buffer, target) : null;

    /// <summary>The number of elements of a vector field; 0 when the field is absent.</summary>
    public int VectorLength(int field) => Target(field) is { } target ? Length(target, 4) : 0;

    /// <summary>The table at an index of a vector of tables.</summary>
    public FlatTable VectorTable(int field, int index)
    {
        var target = Target(field) ?? throw new InvalidDataException($"Field {field} holds no vector.");
        var length = Length(target, 4);
        if (index < 0 || index >= length)
        {
            throw new InvalidDataException($"Element {index} of a vector of {length}.");
        }

        var element = target + 4 + (index * 4);
        return new FlatTable(buffer, checked(element + (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(element))));
    }

    public int[]? Int32Vector(int field)
    {
        if (Target(field) is not { } target)
        {
            return null;
        }

        var values = new int[Length(target, 4)];
        for (var index = 0; index < values.Length; index++)
        {
            values[index] = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(target + 4 + (index * 4)));
        }

        return values;
    }

    public byte[]? ByteVector(int field) => Target(field) is { } target ? buffer.AsSpan(target + 4, Length(target, 1)).ToArray() : null;

    public string? String(int field) => Target(field) is { } target ? Encoding.UTF8.GetString(buffer, target + 4, Length(target, 1)) : null;

    /// <summary>Where a scalar field's bytes are, or none when the table does not store the field.</summary>
    private int? FieldAt(int field, int size)
    {
        var slot = 4 + (field * 2);
        if (slot + 2 > vtableSize)
        {
            return null;
        }

        var offset = BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(vtable + slot));
        if (offset == 0)
        {
            return null;
        }

        var at = position + offset;
        Check(buffer, at, size);
        return at;
    }

    /// <summary>Where the object an offset field refers to starts, or none.</summary>
    private int? Target(int field)
    {
        if (FieldAt(field, 4) is not { } at)
        {
            return null;
        }

        var target = checked(at + (int)BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(at)));
        Check(buffer, target, 4);
        return target;
    }

    /// <summary>The length of the vector at a position, checked so its elements lie inside the buffer.</summary>
    private int Length(int target, int elementSize)
    {
        var length = BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(target));
        if (length > int.MaxValue / elementSize)
        {
            throw new InvalidDataException("A flatbuffer vector is too long.");
        }

        Check(buffer, target + 4, (int)length * elementSize);
        return (int)length;
    }

    private static void Check(byte[] buffer, int at, int size)
    {
        if (at < 0 || size < 0 || at > buffer.Length - size)
        {
            throw new InvalidDataException("A flatbuffer offset lies outside the file.");
        }
    }
}
