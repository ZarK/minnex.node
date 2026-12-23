using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Minnex.Node.Host.Tray.DBus;

/// <summary>One Unix socket address of a D-Bus bus: a file path or an abstract name.</summary>
public sealed record DBusEndpoint(string? Path, string? AbstractName)
{
    public EndPoint ToEndPoint() => new UnixDomainSocketEndPoint(Path ?? ("\0" + AbstractName));
}

/// <summary>Parses D-Bus address strings such as <c>unix:path=/run/user/1000/bus</c> or <c>unix:abstract=name,guid=ab</c>.</summary>
public static class DBusAddress
{
    public static DBusEndpoint? TryParse(string? address)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        foreach (var entry in address.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var colon = entry.IndexOf(':');
            if (colon <= 0 || !entry.AsSpan(0, colon).Equals("unix", StringComparison.Ordinal)) continue;
            string? path = null, abs = null;
            foreach (var pair in entry[(colon + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                var value = Unescape(pair[(eq + 1)..]);
                if (value is null) continue;
                switch (pair[..eq])
                {
                    case "path": path = value; break;
                    case "abstract": abs = value; break;
                }
            }

            if (!string.IsNullOrEmpty(path) && path.IndexOf('\0') < 0) return new DBusEndpoint(path, null);
            if (!string.IsNullOrEmpty(abs) && abs.IndexOf('\0') < 0) return new DBusEndpoint(null, abs);
        }

        return null;
    }

    static string? Unescape(string value)
    {
        if (value.IndexOf('%') < 0) return value;
        var bytes = new List<byte>(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '%') { bytes.AddRange(Encoding.UTF8.GetBytes(value[i].ToString())); continue; }
            if (i + 2 >= value.Length) return null;
            if (!byte.TryParse(value.AsSpan(i + 1, 2), System.Globalization.NumberStyles.AllowHexSpecifier, null, out var b)) return null;
            bytes.Add(b);
            i += 2;
        }

        return Encoding.UTF8.GetString(bytes.ToArray());
    }
}