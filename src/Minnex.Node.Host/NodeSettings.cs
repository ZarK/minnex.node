using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Updates;
using Tjalve.Minnex.Storage.Security;

namespace Minnex.Node.Host;

/// <summary>
/// The settings of Node in <c>settings.json</c> of the data folder (~/Minnex/Node): routes, backends,
/// idle timeout, zero-trust security policy (<c>minnex.security-policy/1</c>), and standalone update settings.
/// API keys never go in this file; they go to the OS credential store.
/// Written atomically at mode <c>0600</c> inside a <c>0700</c> directory (or Windows current-user ACL).
/// </summary>
public sealed record NodeSettings(JsonObject Routes, JsonArray Backends, int? IdleTimeoutSeconds = null)
{
    SecurityPolicy _securityPolicy = SecurityPolicy.CreateDefault();

    /// <summary>Tuning of the scheduler (<c>scheduler</c> in settings.json); see <see cref="Broker.SchedulerOptions"/>.</summary>
    public JsonObject? Scheduler { get; init; }

    /// <summary>Canonical zero-trust host security policy (<c>securityPolicy</c> in settings.json).</summary>
    public SecurityPolicy SecurityPolicy
    {
        get => _securityPolicy;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            value.Validate();
            _securityPolicy = value;
        }
    }

    /// <summary>Derived compatibility projection of <see cref="SecurityPolicy"/> for network gateway helpers.</summary>
    public NetworkSettings Network
    {
        get => NetworkSettings.FromPolicy(_securityPolicy);
        set => _securityPolicy = (value ?? new NetworkSettings()).ApplyToPolicy(_securityPolicy);
    }

    /// <summary>Standalone update check settings (<c>updates</c> in settings.json).</summary>
    public NodeUpdateSettings Updates { get; set; } = new();

    /// <summary>Whether the native system tray or menu bar icon is enabled (<c>tray.enabled</c> in settings.json). True by default.</summary>
    public bool TrayEnabled { get; set; } = true;

    /// <summary>
    /// The one lock that serializes every mutation of this settings object and every <see cref="Save"/>, shared by
    /// the broker's <see cref="Broker.SettingsStore"/> and the network gateway so concurrent writers never interleave.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Lock Gate { get; } = new();

    public const string FileName = "settings.json";
    public const string FormatId = "minnex.node.settings/1";

    public static NodeSettings Default() =>
        new(new JsonObject { ["default"] = new JsonObject { ["kind"] = "auto" }, ["functions"] = new JsonObject() }, []);

    /// <summary>Reads the settings. Writes the defaults when the file is missing. A wrong file throws <see cref="NodeSettingsException"/>.</summary>
    public static NodeSettings Load(string dataDir)
    {
        var path = Path.Combine(dataDir, FileName);
        if (!File.Exists(path))
        {
            var settings = Default();
            settings.Save(dataDir);
            return settings;
        }

        JsonNode? root;
        try { root = JsonNode.Parse(File.ReadAllText(path)); }
        catch (JsonException e) { throw new NodeSettingsException($"{path} is not valid JSON: {e.Message}"); }

        if (root is not JsonObject obj || obj["format"]?.GetValueKind() != JsonValueKind.String || (string?)obj["format"] != FormatId)
            throw new NodeSettingsException($"{path} must have \"format\": \"{FormatId}\".");

        int? idle = null;
        if (obj["idleTimeoutSeconds"] is { } idleNode)
        {
            if (idleNode.GetValueKind() != JsonValueKind.Number || !idleNode.AsValue().TryGetValue<int>(out var seconds) || seconds < 0)
                throw new NodeSettingsException($"{path}: \"idleTimeoutSeconds\" must be a whole number of seconds, 0 or more (0 turns idle exit off).");
            idle = seconds;
        }

        SecurityPolicy securityPolicy;
        var migratedLegacyNetwork = false;
        if (obj["securityPolicy"] is { } policyNode && policyNode.GetValueKind() != JsonValueKind.Null)
        {
            if (policyNode is not JsonObject policyObj)
                throw new NodeSettingsException($"{path}: \"securityPolicy\" must be an object.");
            try
            {
                securityPolicy = SecurityPolicy.FromJson(policyObj);
            }
            catch (ZeroTrustPolicyException e)
            {
                throw new NodeSettingsException($"{path}: {e.Message}");
            }
        }
        else if (obj["network"] is { } netNode && netNode.GetValueKind() != JsonValueKind.Null)
        {
            if (netNode is not JsonObject netObj)
                throw new NodeSettingsException($"{path}: \"network\" must be an object.");
            var legacy = NetworkSettings.ParseLegacyV1(netObj, path);
            securityPolicy = ZeroTrustPolicy.MigrateLegacyNetworkSettings(legacy);
            migratedLegacyNetwork = true;
        }
        else
        {
            securityPolicy = SecurityPolicy.CreateDefault();
        }

        NodeUpdateSettings updates = new();
        if (obj["updates"] is { } updatesNode && updatesNode.GetValueKind() != JsonValueKind.Null)
        {
            if (updatesNode is not JsonObject updatesObj)
                throw new NodeSettingsException($"{path}: \"updates\" must be an object.");
            updates = NodeUpdateSettings.FromJson(updatesObj, path);
        }

        var trayEnabled = true;
        if (obj["tray"] is { } trayNode && trayNode.GetValueKind() != JsonValueKind.Null)
        {
            if (trayNode is not JsonObject trayObj)
                throw new NodeSettingsException($"{path}: \"tray\" must be an object.");
            if (trayObj["enabled"] is { } enabledNode && enabledNode.GetValueKind() != JsonValueKind.Null)
            {
                if (enabledNode.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                    throw new NodeSettingsException($"{path}: \"tray.enabled\" must be a boolean.");
                trayEnabled = enabledNode.GetValue<bool>();
            }
        }

        var loaded = new NodeSettings(
            (obj["routes"] as JsonObject)?.DeepClone().AsObject() ?? Default().Routes,
            (obj["backends"] as JsonArray)?.DeepClone().AsArray() ?? [],
            idle)
        {
            Scheduler = (obj["scheduler"] as JsonObject)?.DeepClone().AsObject(),
            SecurityPolicy = securityPolicy,
            Updates = updates,
            TrayEnabled = trayEnabled,
        };

        if (migratedLegacyNetwork)
            loaded.Save(dataDir);

        return loaded;
    }

    public void Save(string dataDir, WorkAdmissionTracker? workTracker = null)
    {
        using var writeOp = workTracker?.Track(WorkKind.BackgroundWrite, out _);
        lock (Gate) SaveLocked(dataDir);
    }

    void SaveLocked(string dataDir)
    {
        AppRecordWriter.EnsurePrivateDirectory(dataDir);
        var path = Path.Combine(dataDir, FileName);
        var json = new JsonObject
        {
            ["format"] = FormatId,
            ["routes"] = Routes.DeepClone(),
            ["backends"] = Backends.DeepClone(),
        };
        if (IdleTimeoutSeconds is { } idle) json["idleTimeoutSeconds"] = idle;
        if (Scheduler is not null) json["scheduler"] = Scheduler.DeepClone();
        var policyJson = _securityPolicy.ToJson();
        if (policyJson.ToJsonString() != SecurityPolicy.CreateDefault().ToJson().ToJsonString())
            json["securityPolicy"] = policyJson;
        if (Updates != new NodeUpdateSettings()) json["updates"] = Updates.ToJson();
        if (!TrayEnabled) json["tray"] = new JsonObject { ["enabled"] = false };
        var temp = $"{path}.{Environment.ProcessId}-{Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(4))}.tmp";
        AppRecordWriter.WritePrivate(temp, json.ToJsonString(NodeJson.Indented) + "\n");
        try { File.Move(temp, path, overwrite: true); }
        catch { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } throw; }
    }
}

public sealed class NodeSettingsException(string message) : Exception(message);
