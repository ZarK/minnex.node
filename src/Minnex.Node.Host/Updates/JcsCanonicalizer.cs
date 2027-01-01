using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Minnex.Node.Host.Updates;

/// <summary>
/// Deterministic RFC 8785 JSON Canonicalization Scheme (JCS) serializer and domain-separated
/// signing input builder matching <c>@tjalve/minnex-desktop</c> (<c>update-crypto.ts</c>) bit-for-bit.
/// </summary>
public static class JcsCanonicalizer
{
    /// <summary>
    /// Builds the exact domain-separated signing input:
    /// <c>ASCII(domainTag) || 0x00 || UTF8(JCS(document_without_signatures))</c>.
    /// </summary>
    public static byte[] BuildSigningInput(string domainTag, JsonElement document)
    {
        if (string.IsNullOrEmpty(domainTag) || domainTag.Any(ch => ch < 0x20 || ch > 0x7E))
            throw new FormatException($"Invalid domain separator \"{domainTag}\": must be non-empty printable ASCII.");
        if (document.ValueKind != JsonValueKind.Object)
            throw new FormatException("Signed document must be a JSON object.");

        var sb = new StringBuilder(1024);
        WriteObject(document, sb, omitProperty: "signatures");

        var tagBytes = Encoding.ASCII.GetBytes(domainTag);
        var jcsBytes = Encoding.UTF8.GetBytes(sb.ToString());
        var output = new byte[tagBytes.Length + 1 + jcsBytes.Length];
        tagBytes.CopyTo(output, 0);
        output[tagBytes.Length] = 0x00;
        jcsBytes.CopyTo(output, tagBytes.Length + 1);
        return output;
    }

    /// <summary>Serializes a <see cref="JsonElement"/> to its deterministic RFC 8785 JCS string.</summary>
    public static string Canonicalize(JsonElement element)
    {
        var sb = new StringBuilder(256);
        WriteElement(element, sb);
        return sb.ToString();
    }

    /// <summary>Parses a JSON string and returns its deterministic RFC 8785 JCS string.</summary>
    public static string CanonicalizeJson(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Canonicalize(doc.RootElement);
    }

    static void WriteElement(JsonElement element, StringBuilder sb)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Null:
                sb.Append("null");
                break;
            case JsonValueKind.True:
                sb.Append("true");
                break;
            case JsonValueKind.False:
                sb.Append("false");
                break;
            case JsonValueKind.Number:
                WriteNumber(element, sb);
                break;
            case JsonValueKind.String:
                WriteString(element.GetString()!, sb);
                break;
            case JsonValueKind.Array:
                sb.Append('[');
                var firstItem = true;
                foreach (var item in element.EnumerateArray())
                {
                    if (!firstItem) sb.Append(',');
                    firstItem = false;
                    WriteElement(item, sb);
                }
                sb.Append(']');
                break;
            case JsonValueKind.Object:
                WriteObject(element, sb, omitProperty: null);
                break;
            default:
                throw new FormatException($"RFC 8785 JCS cannot serialize value of kind \"{element.ValueKind}\".");
        }
    }

    static void WriteObject(JsonElement obj, StringBuilder sb, string? omitProperty)
    {
        var props = new List<JsonProperty>();
        foreach (var prop in obj.EnumerateObject())
        {
            if (omitProperty is not null && string.Equals(prop.Name, omitProperty, StringComparison.Ordinal))
                continue;
            props.Add(prop);
        }

        // RFC 8785 §3.2.3: sort by UTF-16 code unit values (Ordinal compares char-by-char as unsigned 16-bit ints).
        props.Sort(static (a, b) => string.CompareOrdinal(a.Name, b.Name));

        sb.Append('{');
        for (var i = 0; i < props.Count; i++)
        {
            if (i > 0) sb.Append(',');
            WriteString(props[i].Name, sb);
            sb.Append(':');
            WriteElement(props[i].Value, sb);
        }
        sb.Append('}');
    }

    static void WriteString(string value, StringBuilder sb)
    {
        if (HasLoneSurrogate(value))
            throw new FormatException("RFC 8785 JCS refuses strings containing lone UTF-16 surrogates.");

        sb.Append('"');
        foreach (var ch in value)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (ch < 0x20)
                        sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                    else
                        sb.Append(ch);
                    break;
            }
        }
        sb.Append('"');
    }

    static bool HasLoneSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                    return true;
                i++;
            }
            else if (char.IsLowSurrogate(c))
            {
                return true;
            }
        }
        return false;
    }

    static void WriteNumber(JsonElement element, StringBuilder sb)
    {
        if (!element.TryGetDouble(out var d) || !double.IsFinite(d))
            throw new FormatException($"RFC 8785 JCS cannot serialize non-finite number: {element.GetRawText()}.");
        sb.Append(FormatEs6Number(d));
    }

    /// <summary>
    /// Formats a finite IEEE-754 double identically to ECMAScript <c>Number::toString</c> (RFC 8785 §3.2.2.3).
    /// </summary>
    internal static string FormatEs6Number(double value)
    {
        if (!double.IsFinite(value))
            throw new FormatException($"RFC 8785 JCS cannot serialize non-finite number: {value}.");
        if (value == 0.0)
            return "0";

        var negative = value < 0.0;
        var abs = Math.Abs(value);

        // .NET Core 3+ / .NET 10 double.ToString("G", InvariantCulture) uses shortest round-trip IEEE 754 representation.
        var shortest = abs.ToString("G", CultureInfo.InvariantCulture);

        // Extract shortest significand digits (trimmed of trailing zeros) and decimal exponent n where abs = 0.<digits> * 10^n.
        var eIdx = shortest.IndexOfAny(['e', 'E']);
        var mantissaPart = eIdx >= 0 ? shortest[..eIdx] : shortest;
        var expPart = eIdx >= 0 ? int.Parse(shortest[(eIdx + 1)..], CultureInfo.InvariantCulture) : 0;

        var dotIdx = mantissaPart.IndexOf('.');
        string rawDigits;
        int n;
        if (dotIdx < 0)
        {
            rawDigits = mantissaPart;
            n = rawDigits.Length + expPart;
        }
        else
        {
            rawDigits = mantissaPart[..dotIdx] + mantissaPart[(dotIdx + 1)..];
            n = dotIdx + expPart;
        }

        // Trim leading zeros (adjusting n) and trailing zeros.
        var lead = 0;
        while (lead < rawDigits.Length && rawDigits[lead] == '0')
        {
            lead++;
            n--;
        }
        var end = rawDigits.Length;
        while (end > lead && rawDigits[end - 1] == '0')
            end--;
        var digits = rawDigits[lead..end];
        var k = digits.Length;

        var result = new StringBuilder(32);
        if (negative) result.Append('-');

        // ES6 §7.1.12.1 Number::toString cases:
        if (k <= n && n <= 21)
        {
            result.Append(digits);
            result.Append('0', n - k);
        }
        else if (0 < n && n <= 21)
        {
            result.Append(digits, 0, n);
            result.Append('.');
            result.Append(digits, n, k - n);
        }
        else if (-6 < n && n <= 0)
        {
            result.Append("0.");
            result.Append('0', -n);
            result.Append(digits);
        }
        else
        {
            result.Append(digits[0]);
            if (k > 1)
            {
                result.Append('.');
                result.Append(digits, 1, k - 1);
            }
            result.Append('e');
            var exp = n - 1;
            result.Append(exp >= 0 ? '+' : '-');
            result.Append(Math.Abs(exp).ToString(CultureInfo.InvariantCulture));
        }

        return result.ToString();
    }
}
