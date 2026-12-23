using System.Text.Json;
using System.Text.Json.Serialization;

namespace Minnex.Node.Host;

/// <summary>camelCase JSON; null fields are left out, except where a type says otherwise.</summary>
public static class NodeJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static readonly JsonSerializerOptions Indented = new(Options) { WriteIndented = true };
}
