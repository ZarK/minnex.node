using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Node.Tools.UserOutboxProof;

/// <summary>
/// The JSON layout of the contract fixtures (minnex.core packages/schema/test/fixture-json.ts), so that a test writes a
/// fixture back and compares it byte for byte. An object or a list stays on one line when it fits in 100 columns; a list
/// of plain values that does not fit fills its lines; everything else has one entry per line, with an indent of two
/// spaces. Characters outside ASCII are written as they are. The file ends with a newline.
/// </summary>
static class FixtureJson
{
    const int Width = 100;

    static readonly JsonSerializerOptions Scalars = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Write(JsonNode? value) => Layout(value, 0, 0) + "\n";

    static bool Plain(JsonNode? v) => v is null or JsonValue;

    static string Scalar(JsonNode? v) => v is null ? "null" : v.ToJsonString(Scalars);

    static string Key(string k) => JsonSerializer.Serialize(k, Scalars);

    static string Inline(JsonNode? v) => v switch
    {
        JsonArray a => a.Count == 0 ? "[]" : $"[{string.Join(", ", a.Select(Inline))}]",
        JsonObject o => o.Count == 0 ? "{}" : $"{{ {string.Join(", ", o.Select(e => $"{Key(e.Key)}: {Inline(e.Value)}"))} }}",
        _ => Scalar(v),
    };

    static string Layout(JsonNode? v, int indent, int prefix)
    {
        var one = Inline(v);
        var empty = v is JsonArray { Count: 0 } or JsonObject { Count: 0 };
        if (indent + prefix + one.Length <= Width || Plain(v) || empty) return one;
        var pad = new string(' ', indent + 2);
        var end = new string(' ', indent);
        if (v is JsonObject obj)
        {
            var parts = obj.Select(e =>
            {
                var key = $"{Key(e.Key)}: ";
                return pad + key + Layout(e.Value, indent + 2, key.Length + 1);
            });
            return $"{{\n{string.Join(",\n", parts)}\n{end}}}";
        }
        var array = (JsonArray)v!;
        if (array.All(Plain))
        {
            var lines = new List<string>();
            var line = "";
            foreach (var x in array)
            {
                var t = Scalar(x);
                if (line != "" && pad.Length + line.Length + 2 + t.Length + 1 > Width)
                {
                    lines.Add(line + ",");
                    line = t;
                }
                else line = line == "" ? t : $"{line}, {t}";
            }
            lines.Add(line);
            return $"[\n{string.Join("\n", lines.Select(l => pad + l))}\n{end}]";
        }
        return $"[\n{string.Join(",\n", array.Select(x => pad + Layout(x, indent + 2, 1)))}\n{end}]";
    }
}
