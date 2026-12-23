using System.Text;

namespace Minnex.Node.Host.Tray.DBus;

/// <summary>The reply of an exported method: a body, or a D-Bus error.</summary>
public sealed class DBusResult
{
    public string Signature { get; private init; } = "";
    public byte[] Body { get; private init; } = [];
    public string? ErrorName { get; private init; }
    public string? ErrorText { get; private init; }

    public static DBusResult Empty { get; } = new();

    public static DBusResult Ok(string signature, Action<DBusWriter> write)
    {
        var w = new DBusWriter();
        write(w);
        return new DBusResult { Signature = signature, Body = w.ToArray() };
    }

    public static DBusResult Error(string name, string text) => new() { ErrorName = name, ErrorText = text };

    public static DBusResult InvalidArgs(string text) => Error("org.freedesktop.DBus.Error.InvalidArgs", text);

    public DBusMessage ToMessage(DBusMessage call)
    {
        if (ErrorName is not null)
        {
            var w = new DBusWriter();
            w.WriteString(ErrorText ?? "");
            return new DBusMessage
            {
                Type = DBusMessageType.Error,
                Flags = DBusMessage.FlagNoReplyExpected,
                ErrorName = ErrorName,
                ReplySerial = call.Serial,
                Destination = call.Sender,
                Signature = "s",
                Body = w.ToArray(),
            };
        }

        return new DBusMessage
        {
            Type = DBusMessageType.MethodReturn,
            Flags = DBusMessage.FlagNoReplyExpected,
            ReplySerial = call.Serial,
            Destination = call.Sender,
            Signature = Signature,
            Body = Body,
        };
    }
}

/// <summary>
/// An object exported on the bus. This base class answers <c>org.freedesktop.DBus.Introspectable</c> and
/// <c>org.freedesktop.DBus.Properties</c>; derived classes provide their own interface and properties.
/// </summary>
public abstract class DBusExportedObject(string path)
{
    public const string PropertiesInterface = "org.freedesktop.DBus.Properties";
    public const string IntrospectableInterface = "org.freedesktop.DBus.Introspectable";

    public string Path { get; } = path;

    /// <summary>The interface that this object implements besides the standard ones.</summary>
    protected abstract string InterfaceName { get; }

    /// <summary>The XML of the <c>&lt;interface&gt;</c> element of <see cref="InterfaceName"/>.</summary>
    protected abstract string InterfaceXml { get; }

    protected abstract IReadOnlyDictionary<string, DBusVariant> GetProperties();

    /// <summary>Handles a method of <see cref="InterfaceName"/>. Returns <c>null</c> when the method is unknown.</summary>
    protected abstract DBusResult? HandleMethod(string member, string signature, DBusReader args);

    public DBusResult Handle(DBusMessage call)
    {
        var iface = call.Interface;
        var member = call.Member ?? "";
        try
        {
            if (iface == IntrospectableInterface && member == "Introspect")
                return DBusResult.Ok("s", w => w.WriteString(Introspect()));
            if (iface == PropertiesInterface) return HandleProperties(call, member);
            if (iface is null || iface == InterfaceName)
            {
                var result = HandleMethod(member, call.Signature, call.BodyReader());
                if (result is not null) return result;
            }
        }
        catch (DBusException e)
        {
            return DBusResult.InvalidArgs(e.Message);
        }
        catch (InvalidCastException)
        {
            return DBusResult.InvalidArgs("Wrong argument types.");
        }

        return DBusResult.Error("org.freedesktop.DBus.Error.UnknownMethod", $"No method {member} on {iface ?? "(none)"}.");
    }

    DBusResult HandleProperties(DBusMessage call, string member)
    {
        var r = call.BodyReader();
        switch (member)
        {
            case "Get" when call.Signature == "ss":
            {
                var iface = r.ReadString();
                var name = r.ReadString();
                if (IsOwnInterface(iface) && GetProperties().TryGetValue(name, out var v))
                    return DBusResult.Ok("v", w => w.WriteVariant(v));
                return DBusResult.Error("org.freedesktop.DBus.Error.UnknownProperty", $"No property {name}.");
            }
            case "GetAll" when call.Signature == "s":
            {
                var iface = r.ReadString();
                var all = IsOwnInterface(iface) ? GetProperties() : new Dictionary<string, DBusVariant>();
                return DBusResult.Ok("a{sv}", w => w.WriteValue("a{sv}", DBusDict.OfVariants(all)));
            }
            case "Set":
                return DBusResult.Error("org.freedesktop.DBus.Error.PropertyReadOnly", "All properties are read-only.");
            default:
                return DBusResult.Error("org.freedesktop.DBus.Error.UnknownMethod", $"No method {member} on {PropertiesInterface}.");
        }
    }

    // The D-Bus specification allows an empty interface name in Properties.Get and GetAll; it means any interface.
    bool IsOwnInterface(string iface) => iface.Length == 0 || iface == InterfaceName;

    string Introspect()
    {
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE node PUBLIC \"-//freedesktop//DTD D-BUS Object Introspection 1.0//EN\" \"http://www.freedesktop.org/standards/dbus/1.0/introspect.dtd\">\n");
        sb.Append("<node>\n");
        sb.Append(" <interface name=\"org.freedesktop.DBus.Introspectable\">\n  <method name=\"Introspect\"><arg name=\"xml_data\" type=\"s\" direction=\"out\"/></method>\n </interface>\n");
        sb.Append(" <interface name=\"org.freedesktop.DBus.Properties\">\n");
        sb.Append("  <method name=\"Get\"><arg name=\"interface_name\" type=\"s\" direction=\"in\"/><arg name=\"property_name\" type=\"s\" direction=\"in\"/><arg name=\"value\" type=\"v\" direction=\"out\"/></method>\n");
        sb.Append("  <method name=\"GetAll\"><arg name=\"interface_name\" type=\"s\" direction=\"in\"/><arg name=\"properties\" type=\"a{sv}\" direction=\"out\"/></method>\n");
        sb.Append("  <method name=\"Set\"><arg name=\"interface_name\" type=\"s\" direction=\"in\"/><arg name=\"property_name\" type=\"s\" direction=\"in\"/><arg name=\"value\" type=\"v\" direction=\"in\"/></method>\n");
        sb.Append("  <signal name=\"PropertiesChanged\"><arg type=\"s\"/><arg type=\"a{sv}\"/><arg type=\"as\"/></signal>\n </interface>\n");
        sb.Append(InterfaceXml);
        sb.Append("</node>\n");
        return sb.ToString();
    }
}