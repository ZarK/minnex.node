namespace Minnex.Node.Host.Tray.DBus;

public enum DBusMessageType : byte { MethodCall = 1, MethodReturn = 2, Error = 3, Signal = 4 }

/// <summary>One D-Bus message: header fields plus a body that is marshalled against <see cref="Signature"/>.</summary>
public sealed class DBusMessage
{
    /// <summary>Largest accepted message (header and body) in bytes.</summary>
    public const int MaxMessageSize = 16 * 1024 * 1024;
    public const byte FlagNoReplyExpected = 0x1;

    public DBusMessageType Type { get; set; }
    public byte Flags { get; set; }
    public uint Serial { get; set; }
    public string? Path { get; set; }
    public string? Interface { get; set; }
    public string? Member { get; set; }
    public string? ErrorName { get; set; }
    public uint? ReplySerial { get; set; }
    public string? Destination { get; set; }
    public string? Sender { get; set; }
    public string Signature { get; set; } = "";
    public byte[] Body { get; set; } = [];

    public DBusReader BodyReader() => new(Body);

    public static DBusMessage Call(string destination, string path, string iface, string member, string signature = "", Action<DBusWriter>? body = null)
        => new()
        {
            Type = DBusMessageType.MethodCall,
            Destination = destination,
            Path = path,
            Interface = iface,
            Member = member,
            Signature = signature,
            Body = Marshal(body),
        };

    public static DBusMessage SignalOf(string path, string iface, string member, string signature = "", Action<DBusWriter>? body = null)
        => new()
        {
            Type = DBusMessageType.Signal,
            Flags = FlagNoReplyExpected,
            Path = path,
            Interface = iface,
            Member = member,
            Signature = signature,
            Body = Marshal(body),
        };

    static byte[] Marshal(Action<DBusWriter>? body)
    {
        if (body is null) return [];
        var w = new DBusWriter();
        body(w);
        return w.ToArray();
    }

    /// <summary>Serialises the message with little-endian byte order.</summary>
    public byte[] Serialize()
    {
        var fields = new DBusWriter();
        void Field(byte code, string sig, object value)
        {
            fields.Align(8);
            fields.WriteByte(code);
            fields.WriteSignature(sig);
            fields.WriteValue(sig, value);
        }

        if (Path is not null) Field(1, "o", Path);
        if (Interface is not null) Field(2, "s", Interface);
        if (Member is not null) Field(3, "s", Member);
        if (ErrorName is not null) Field(4, "s", ErrorName);
        if (ReplySerial is { } rs) Field(5, "u", rs);
        if (Destination is not null) Field(6, "s", Destination);
        if (Sender is not null) Field(7, "s", Sender);
        if (Signature.Length > 0) Field(8, "g", Signature);
        var fieldBytes = fields.ToArray();

        var w = new DBusWriter();
        w.WriteByte((byte)'l');
        w.WriteByte((byte)Type);
        w.WriteByte(Flags);
        w.WriteByte(1);
        w.WriteUInt32((uint)Body.Length);
        w.WriteUInt32(Serial);
        w.WriteUInt32((uint)fieldBytes.Length);
        w.WriteBytes(fieldBytes);
        w.Align(8);
        w.WriteBytes(Body);
        if (w.Length > MaxMessageSize) throw new DBusException("Message is too large.");
        return w.ToArray();
    }

    /// <summary>Reads one message from the stream. Throws <see cref="DBusException"/> or <see cref="EndOfStreamException"/> on bad input.</summary>
    public static DBusMessage ReadFrom(Stream stream)
    {
        var head = new byte[16];
        stream.ReadExactly(head);
        if (head[0] != (byte)'l') throw new DBusException("Unsupported byte order.");
        if (head[3] != 1) throw new DBusException("Unsupported protocol version.");
        var bodyLen = BitConverter.ToUInt32(head, 4);
        var fieldsLen = BitConverter.ToUInt32(head, 12);
        var fieldsEnd = 16L + fieldsLen;
        var bodyStart = (fieldsEnd + 7) & ~7L;
        var total = bodyStart + bodyLen;
        if (fieldsLen > MaxMessageSize || total > MaxMessageSize)
            throw new DBusException("Message is larger than the limit of " + MaxMessageSize + " bytes.");

        var buf = new byte[total];
        Buffer.BlockCopy(head, 0, buf, 0, 16);
        stream.ReadExactly(buf.AsSpan(16));
        return Parse(buf, (int)fieldsEnd, (int)bodyStart);
    }

    /// <summary>Parses a complete message buffer (header and body).</summary>
    public static DBusMessage Parse(byte[] buf)
    {
        if (buf.Length < 16) throw new DBusException("Message is truncated.");
        var fieldsEnd = 16L + BitConverter.ToUInt32(buf, 12);
        var bodyStart = (fieldsEnd + 7) & ~7L;
        if (bodyStart > buf.Length) throw new DBusException("Message is truncated.");
        return Parse(buf, (int)fieldsEnd, (int)bodyStart);
    }

    static DBusMessage Parse(byte[] buf, int fieldsEnd, int bodyStart)
    {
        var type = buf[1];
        if (type is < 1 or > 4) throw new DBusException("Unknown message type.");
        var m = new DBusMessage { Type = (DBusMessageType)type, Flags = buf[2], Serial = BitConverter.ToUInt32(buf, 8) };
        if (m.Serial == 0) throw new DBusException("Message serial is zero.");
        var r = new DBusReader(buf, 16, fieldsEnd);
        while (r.Position < fieldsEnd)
        {
            r.Align(8);
            if (r.Position >= fieldsEnd) break;
            var code = r.ReadByte();
            var v = r.ReadVariant();
            switch (code)
            {
                case 1 when v.Signature == "o": m.Path = (string)v.Value; break;
                case 2 when v.Signature == "s": m.Interface = (string)v.Value; break;
                case 3 when v.Signature == "s": m.Member = (string)v.Value; break;
                case 4 when v.Signature == "s": m.ErrorName = (string)v.Value; break;
                case 5 when v.Signature == "u": m.ReplySerial = (uint)v.Value; break;
                case 6 when v.Signature == "s": m.Destination = (string)v.Value; break;
                case 7 when v.Signature == "s": m.Sender = (string)v.Value; break;
                case 8 when v.Signature == "g": m.Signature = (string)v.Value; break;
            }
        }

        m.Body = buf.AsSpan(bodyStart).ToArray();
        if (m.Type == DBusMessageType.MethodCall && (m.Path is null || m.Member is null)) throw new DBusException("Method call without path or member.");
        if (m.Type == DBusMessageType.Signal && (m.Path is null || m.Interface is null || m.Member is null)) throw new DBusException("Signal without path, interface or member.");
        if (m.Type == DBusMessageType.Error && m.ErrorName is null) throw new DBusException("Error without a name.");
        if (m.Type is DBusMessageType.Error or DBusMessageType.MethodReturn && m.ReplySerial is null) throw new DBusException("Reply without a reply serial.");
        return m;
    }
}