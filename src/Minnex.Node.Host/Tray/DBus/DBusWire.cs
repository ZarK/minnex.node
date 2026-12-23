using System.Collections;
using System.Text;

namespace Minnex.Node.Host.Tray.DBus;

/// <summary>A malformed message, an unsupported type, or a failed D-Bus call.</summary>
public sealed class DBusException(string message, string? errorName = null) : Exception(message)
{
    public string? ErrorName { get; } = errorName;
}

/// <summary>A D-Bus variant: a value together with its type signature.</summary>
public sealed record DBusVariant(string Signature, object Value)
{
    public static DBusVariant String(string value) => new("s", value);
    public static DBusVariant Bool(bool value) => new("b", value);
    public static DBusVariant Int32(int value) => new("i", value);
    public static DBusVariant UInt32(uint value) => new("u", value);
    public static DBusVariant ObjectPath(string value) => new("o", value);
}

/// <summary>An ordered D-Bus dictionary (<c>a{..}</c>). Keys and values follow the signature of the dictionary.</summary>
public sealed class DBusDict : List<KeyValuePair<object, object>>
{
    public void Add(object key, object value) => Add(new KeyValuePair<object, object>(key, value));

    /// <summary>Builds an <c>a{sv}</c> dictionary.</summary>
    public static DBusDict OfVariants(IEnumerable<KeyValuePair<string, DBusVariant>> items)
    {
        var dict = new DBusDict();
        foreach (var item in items) dict.Add(item.Key, item.Value);
        return dict;
    }

    public DBusVariant? GetVariant(string key)
    {
        foreach (var pair in this)
            if (pair.Key is string k && k == key && pair.Value is DBusVariant v) return v;
        return null;
    }
}

/// <summary>Helpers that walk D-Bus type signatures.</summary>
public static class DBusSignature
{
    public const int MaxLength = 255;
    public const int MaxDepth = 32;

    /// <summary>Returns the index just after the complete type that starts at <paramref name="start"/>.</summary>
    public static int EndOfType(string sig, int start, int depth = 0)
    {
        if (start >= sig.Length || depth > MaxDepth) throw new DBusException("Bad signature: " + sig);
        switch (sig[start])
        {
            case 'y' or 'b' or 'n' or 'q' or 'i' or 'u' or 'x' or 't' or 'd' or 's' or 'o' or 'g' or 'v' or 'h':
                return start + 1;
            case 'a':
                return EndOfType(sig, start + 1, depth + 1);
            case '(':
            {
                var p = start + 1;
                if (p < sig.Length && sig[p] == ')') throw new DBusException("Bad signature: " + sig);
                while (p < sig.Length && sig[p] != ')') p = EndOfType(sig, p, depth + 1);
                if (p >= sig.Length) throw new DBusException("Bad signature: " + sig);
                return p + 1;
            }
            case '{':
            {
                var p = EndOfType(sig, start + 1, depth + 1);
                p = EndOfType(sig, p, depth + 1);
                if (p >= sig.Length || sig[p] != '}') throw new DBusException("Bad signature: " + sig);
                return p + 1;
            }
            default:
                throw new DBusException("Bad signature: " + sig);
        }
    }

    public static int AlignmentOf(char c) => c switch
    {
        'y' or 'g' or 'v' => 1,
        'n' or 'q' => 2,
        'b' or 'i' or 'u' or 's' or 'o' or 'a' or 'h' => 4,
        _ => 8, // x t d ( {
    };
}

/// <summary>Writes little-endian D-Bus wire data. Alignment is relative to the start of the buffer.</summary>
public sealed class DBusWriter
{
    byte[] _buf = new byte[256];
    int _len;

    public int Length => _len;

    public byte[] ToArray() => _buf.AsSpan(0, _len).ToArray();

    void Ensure(int extra)
    {
        if (_len + extra <= _buf.Length) return;
        var size = _buf.Length;
        while (size < _len + extra) size *= 2;
        Array.Resize(ref _buf, size);
    }

    public void Align(int n)
    {
        var pad = (n - (_len % n)) % n;
        if (pad == 0) return;
        Ensure(pad);
        _buf.AsSpan(_len, pad).Clear();
        _len += pad;
    }

    public void WriteByte(byte value)
    {
        Ensure(1);
        _buf[_len++] = value;
    }

    public void WriteBytes(ReadOnlySpan<byte> value)
    {
        Ensure(value.Length);
        value.CopyTo(_buf.AsSpan(_len));
        _len += value.Length;
    }

    public void WriteBool(bool value) => WriteUInt32(value ? 1u : 0u);

    public void WriteInt16(short value)
    {
        Align(2);
        Ensure(2);
        BitConverter.TryWriteBytes(_buf.AsSpan(_len), value);
        _len += 2;
    }

    public void WriteUInt16(ushort value)
    {
        Align(2);
        Ensure(2);
        BitConverter.TryWriteBytes(_buf.AsSpan(_len), value);
        _len += 2;
    }

    public void WriteInt32(int value) => WriteUInt32(unchecked((uint)value));

    public void WriteUInt32(uint value)
    {
        Align(4);
        Ensure(4);
        _buf[_len] = (byte)value;
        _buf[_len + 1] = (byte)(value >> 8);
        _buf[_len + 2] = (byte)(value >> 16);
        _buf[_len + 3] = (byte)(value >> 24);
        _len += 4;
    }

    public void WriteInt64(long value) => WriteUInt64(unchecked((ulong)value));

    public void WriteUInt64(ulong value)
    {
        Align(8);
        Ensure(8);
        for (var i = 0; i < 8; i++) _buf[_len + i] = (byte)(value >> (8 * i));
        _len += 8;
    }

    public void WriteDouble(double value) => WriteUInt64(unchecked((ulong)BitConverter.DoubleToInt64Bits(value)));

    public void WriteString(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteUInt32((uint)bytes.Length);
        WriteBytes(bytes);
        WriteByte(0);
    }

    public void WriteSignature(string value)
    {
        if (value.Length > DBusSignature.MaxLength) throw new DBusException("Signature too long.");
        WriteByte((byte)value.Length);
        WriteBytes(Encoding.ASCII.GetBytes(value));
        WriteByte(0);
    }

    public void WriteVariant(DBusVariant value)
    {
        WriteSignature(value.Signature);
        WriteValue(value.Signature, value.Value);
    }

    /// <summary>Writes one value of the given single complete type. See <see cref="DBusReader.ReadValue"/> for the object shapes.</summary>
    public void WriteValue(string signature, object value)
    {
        if (DBusSignature.EndOfType(signature, 0) != signature.Length) throw new DBusException("Not a single complete type: " + signature);
        WriteComplete(signature, value);
    }

    void WriteComplete(string sig, object value)
    {
        switch (sig[0])
        {
            case 'y': WriteByte((byte)value); break;
            case 'b': WriteBool((bool)value); break;
            case 'n': WriteInt16((short)value); break;
            case 'q': WriteUInt16((ushort)value); break;
            case 'i': WriteInt32((int)value); break;
            case 'u': WriteUInt32((uint)value); break;
            case 'x': WriteInt64((long)value); break;
            case 't': WriteUInt64((ulong)value); break;
            case 'd': WriteDouble((double)value); break;
            case 's' or 'o': WriteString((string)value); break;
            case 'g': WriteSignature((string)value); break;
            case 'v': WriteVariant((DBusVariant)value); break;
            case 'a': WriteArray(sig, value); break;
            case '(':
            {
                Align(8);
                var items = (object[])value;
                var p = 1;
                var i = 0;
                while (sig[p] != ')')
                {
                    var end = DBusSignature.EndOfType(sig, p);
                    if (i >= items.Length) throw new DBusException("Struct has too few members for " + sig);
                    WriteComplete(sig[p..end], items[i++]);
                    p = end;
                }

                if (i != items.Length) throw new DBusException("Struct has too many members for " + sig);
                break;
            }
            default:
                throw new DBusException("Cannot write type: " + sig);
        }
    }

    void WriteArray(string sig, object value)
    {
        var elem = sig[1..];
        Align(4);
        var lengthAt = _len;
        WriteUInt32(0);
        Align(DBusSignature.AlignmentOf(elem[0]));
        var start = _len;
        if (elem[0] == 'y' && value is byte[] bytes)
        {
            WriteBytes(bytes);
        }
        else if (elem[0] == '{')
        {
            var kEnd = DBusSignature.EndOfType(elem, 1);
            var vEnd = DBusSignature.EndOfType(elem, kEnd);
            foreach (var pair in (DBusDict)value)
            {
                Align(8);
                WriteComplete(elem[1..kEnd], pair.Key);
                WriteComplete(elem[kEnd..vEnd], pair.Value);
            }
        }
        else
        {
            foreach (var item in (IEnumerable)value) WriteComplete(elem, item);
        }

        var size = _len - start;
        if (size > 64 * 1024 * 1024) throw new DBusException("Array too large.");
        var s = (uint)size;
        _buf[lengthAt] = (byte)s;
        _buf[lengthAt + 1] = (byte)(s >> 8);
        _buf[lengthAt + 2] = (byte)(s >> 16);
        _buf[lengthAt + 3] = (byte)(s >> 24);
    }
}

/// <summary>Reads little-endian D-Bus wire data. Every read is bounds-checked and throws <see cref="DBusException"/>.</summary>
public sealed class DBusReader(byte[] buffer, int start = 0, int end = -1)
{
    readonly int _end = end < 0 ? buffer.Length : end;
    int _pos = start;

    public int Position => _pos;
    public bool AtEnd => _pos >= _end;

    void Need(int count)
    {
        if (count < 0 || _end - _pos < count) throw new DBusException("Message data is truncated.");
    }

    public void Align(int n)
    {
        var pad = (n - (_pos % n)) % n;
        Need(pad);
        _pos += pad;
    }

    public byte ReadByte()
    {
        Need(1);
        return buffer[_pos++];
    }

    public bool ReadBool()
    {
        var v = ReadUInt32();
        if (v > 1) throw new DBusException("Bad boolean value.");
        return v == 1;
    }

    public short ReadInt16() => unchecked((short)ReadUInt16());

    public ushort ReadUInt16()
    {
        Align(2);
        Need(2);
        var v = (ushort)(buffer[_pos] | (buffer[_pos + 1] << 8));
        _pos += 2;
        return v;
    }

    public int ReadInt32() => unchecked((int)ReadUInt32());

    public uint ReadUInt32()
    {
        Align(4);
        Need(4);
        var v = (uint)(buffer[_pos] | (buffer[_pos + 1] << 8) | (buffer[_pos + 2] << 16) | (buffer[_pos + 3] << 24));
        _pos += 4;
        return v;
    }

    public long ReadInt64() => unchecked((long)ReadUInt64());

    public ulong ReadUInt64()
    {
        Align(8);
        Need(8);
        ulong v = 0;
        for (var i = 0; i < 8; i++) v |= (ulong)buffer[_pos + i] << (8 * i);
        _pos += 8;
        return v;
    }

    public string ReadString()
    {
        var len = ReadUInt32();
        if (len > (uint)(_end - _pos)) throw new DBusException("String is truncated.");
        var s = Encoding.UTF8.GetString(buffer, _pos, (int)len);
        _pos += (int)len;
        if (ReadByte() != 0) throw new DBusException("String is not terminated.");
        return s;
    }

    public string ReadSignature()
    {
        var len = ReadByte();
        Need(len + 1);
        var s = Encoding.ASCII.GetString(buffer, _pos, len);
        _pos += len;
        if (ReadByte() != 0) throw new DBusException("Signature is not terminated.");
        return s;
    }

    public DBusVariant ReadVariant(int depth = 0)
    {
        if (depth > DBusSignature.MaxDepth) throw new DBusException("Variants nest too deep.");
        var sig = ReadSignature();
        if (DBusSignature.EndOfType(sig, 0) != sig.Length) throw new DBusException("Variant is not a single type.");
        return new DBusVariant(sig, ReadComplete(sig, depth + 1));
    }

    /// <summary>
    /// Reads one value of a single complete type. Shapes: y byte, b bool, n short, q ushort, i int, u uint, x long, t ulong,
    /// d double, s/o/g string, v <see cref="DBusVariant"/>, ay byte[], a{..} <see cref="DBusDict"/>, other arrays <c>List&lt;object&gt;</c>,
    /// structs <c>object[]</c>.
    /// </summary>
    public object ReadValue(string signature)
    {
        if (DBusSignature.EndOfType(signature, 0) != signature.Length) throw new DBusException("Not a single complete type: " + signature);
        return ReadComplete(signature, 0);
    }

    object ReadComplete(string sig, int depth)
    {
        if (depth > DBusSignature.MaxDepth) throw new DBusException("Values nest too deep.");
        switch (sig[0])
        {
            case 'y': return ReadByte();
            case 'b': return ReadBool();
            case 'n': return ReadInt16();
            case 'q': return ReadUInt16();
            case 'i': return ReadInt32();
            case 'u': return ReadUInt32();
            case 'x': return ReadInt64();
            case 't': return ReadUInt64();
            case 'd': return BitConverter.Int64BitsToDouble(ReadInt64());
            case 's' or 'o': return ReadString();
            case 'g': return ReadSignature();
            case 'v': return ReadVariant(depth);
            case 'a': return ReadArray(sig, depth);
            case '(':
            {
                Align(8);
                var items = new List<object>();
                var p = 1;
                while (sig[p] != ')')
                {
                    var e = DBusSignature.EndOfType(sig, p);
                    items.Add(ReadComplete(sig[p..e], depth + 1));
                    p = e;
                }

                return items.ToArray();
            }
            default:
                throw new DBusException("Cannot read type: " + sig);
        }
    }

    object ReadArray(string sig, int depth)
    {
        var elem = sig[1..];
        var len = ReadUInt32();
        if (len > 64u * 1024 * 1024) throw new DBusException("Array too large.");
        Align(DBusSignature.AlignmentOf(elem[0]));
        if (len > (uint)(_end - _pos)) throw new DBusException("Array is truncated.");
        var stop = _pos + (int)len;
        if (elem[0] == 'y')
        {
            var bytes = buffer.AsSpan(_pos, (int)len).ToArray();
            _pos = stop;
            return bytes;
        }

        if (elem[0] == '{')
        {
            var kEnd = DBusSignature.EndOfType(elem, 1);
            var vEnd = DBusSignature.EndOfType(elem, kEnd);
            var dict = new DBusDict();
            while (_pos < stop)
            {
                Align(8);
                var key = ReadComplete(elem[1..kEnd], depth + 1);
                var value = ReadComplete(elem[kEnd..vEnd], depth + 1);
                dict.Add(key, value);
                if (_pos > stop) throw new DBusException("Array overruns its length.");
            }

            return dict;
        }

        var list = new List<object>();
        while (_pos < stop)
        {
            list.Add(ReadComplete(elem, depth + 1));
            if (_pos > stop) throw new DBusException("Array overruns its length.");
        }

        return list;
    }
}