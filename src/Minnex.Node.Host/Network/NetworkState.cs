using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Tjalve.Minnex.Storage.Security;

namespace Minnex.Node.Host.Network;

/// <summary>
/// Compatibility projection of <see cref="SecurityPolicy"/> for gateway transport/capability consumers.
/// <see cref="Enabled"/> and <see cref="KeepsResident"/> are strictly derived from
/// <see cref="ZeroTrustPolicy.ShouldRunHttpsListener"/>; plaintext HTTP is retired (<see cref="RequireHttps"/> is always true).
/// </summary>
public sealed record NetworkSettings(
    bool Enabled = false,
    int? Port = null,
    string? BindAddress = null,
    bool RemoteCompute = false,
    string? TlsCertPath = null,
    string? TlsKeyPath = null,
    bool TailscaleEnabled = false,
    bool TailscaleOnly = false,
    bool RequireHttps = true)
{
    public const int MinUnprivilegedPort = 1024;
    public const int MaxPreferredPort = 49151;
    public const int MaxPort = 65535;

    /// <summary>Derived residency invariant (Decision Z2).</summary>
    public bool KeepsResident => Enabled;

    public static NetworkSettings FromPolicy(SecurityPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        return new NetworkSettings(
            Enabled: ZeroTrustPolicy.ShouldRunHttpsListener(policy),
            Port: policy.Transport.Port,
            BindAddress: policy.Transport.BindAddress,
            RemoteCompute: policy.Capabilities.AcceptCompute.Enabled,
            TlsCertPath: policy.Transport.TlsCertPath,
            TlsKeyPath: policy.Transport.TlsKeyPath,
            TailscaleEnabled: policy.Transport.TailscaleEnabled,
            TailscaleOnly: policy.Transport.TailscaleOnly,
            RequireHttps: true);
    }

    public SecurityPolicy ApplyToPolicy(SecurityPolicy existing)
    {
        ArgumentNullException.ThrowIfNull(existing);
        if (!RequireHttps)
            throw new NodeSettingsException("Plaintext HTTP is retired; requireHttps must be true.");
        if (Port is { } p) ValidatePort(p, "network.port");
        if (BindAddress is not null && !IPAddress.TryParse(BindAddress, out _))
            throw new NodeSettingsException($"network.bindAddress must be a valid IP address: {BindAddress}");
        if ((TlsCertPath is null) != (TlsKeyPath is null))
            throw new NodeSettingsException("network.tlsCertPath and network.tlsKeyPath must be set together.");

        var nextAccept = existing.Capabilities.AcceptCompute;
        if (RemoteCompute && Enabled)
        {
            var apps = nextAccept.AllowedApps.IsWildcard || nextAccept.AllowedApps.Values.Count > 0
                ? nextAccept.AllowedApps
                : ScopeAllowList.Of(["photos"]);
            var cats = nextAccept.AllowedDataCategories.IsWildcard || nextAccept.AllowedDataCategories.Values.Count > 0
                ? nextAccept.AllowedDataCategories
                : ScopeAllowList.Of([DataCategories.MediaVision]);
            nextAccept = new AcceptComputeCapability(true, apps, cats);
        }
        else if (!RemoteCompute || !Enabled)
        {
            nextAccept = nextAccept with { Enabled = false };
        }

        IReadOnlyDictionary<string, ShareAppEntry> nextShares = existing.Capabilities.ShareApps;
        var nextAdmin = existing.Capabilities.AllowRemoteAdmin;
        if (!Enabled)
        {
            var disabledShares = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal);
            foreach (var (k, v) in existing.Capabilities.ShareApps)
                disabledShares[k] = v.Enabled ? v with { Enabled = false, ShareGeneration = v.ShareGeneration + 1 } : v;
            nextShares = disabledShares;
            nextAdmin = new AllowRemoteAdminCapability(false);
        }

        return existing with
        {
            Capabilities = existing.Capabilities with
            {
                AcceptCompute = nextAccept,
                ShareApps = nextShares,
                AllowRemoteAdmin = nextAdmin,
            },
            Transport = new SecurityTransportPolicy(
                RequireHttps: true,
                TailscaleEnabled: TailscaleEnabled,
                TailscaleOnly: TailscaleOnly,
                BindAddress: BindAddress,
                Port: Port,
                TlsCertPath: TlsCertPath,
                TlsKeyPath: TlsKeyPath),
        };
    }

    /// <summary>Parses a legacy <c>settings.json</c> <c>network</c> object for deterministic v1 -> policy/1 migration.</summary>
    public static LegacyNetworkSettingsV1 ParseLegacyV1(JsonObject obj, string sourcePath)
    {
        var enabled = ReadBool(obj, "enabled", sourcePath);
        var remoteCompute = ReadBool(obj, "remoteCompute", sourcePath);
        var tailscaleEnabled = ReadBool(obj, "tailscaleEnabled", sourcePath);
        var tailscaleOnly = ReadBool(obj, "tailscaleOnly", sourcePath);
        var requireHttps = ReadBool(obj, "requireHttps", sourcePath);
        int? port = null;
        if (obj["port"] is { } portNode && portNode.GetValueKind() != JsonValueKind.Null)
        {
            if (portNode.GetValueKind() != JsonValueKind.Number || !portNode.AsValue().TryGetValue<int>(out var p))
                throw new NodeSettingsException($"{sourcePath}: \"network.port\" must be an integer.");
            ValidatePort(p, $"{sourcePath}: \"network.port\"");
            port = p;
        }
        int? httpGatewayPort = null;
        if (obj["httpGatewayPort"] is { } httpNode && httpNode.GetValueKind() == JsonValueKind.Number && httpNode.AsValue().TryGetValue<int>(out var hp))
            httpGatewayPort = hp;
        var bindAddress = ReadOptionalString(obj, "bindAddress", sourcePath);
        if (bindAddress is not null && !IPAddress.TryParse(bindAddress, out _))
            throw new NodeSettingsException($"{sourcePath}: \"network.bindAddress\" must be a valid IP address: {bindAddress}");
        var tlsCertPath = ReadOptionalAbsolutePath(obj, "tlsCertPath", sourcePath);
        var tlsKeyPath = ReadOptionalAbsolutePath(obj, "tlsKeyPath", sourcePath);
        if ((tlsCertPath is null) != (tlsKeyPath is null))
            throw new NodeSettingsException($"{sourcePath}: \"network.tlsCertPath\" and \"network.tlsKeyPath\" must be set together.");

        return new LegacyNetworkSettingsV1(
            Enabled: enabled,
            RemoteCompute: remoteCompute,
            RequireHttps: requireHttps,
            HttpGatewayPort: httpGatewayPort,
            TailscaleEnabled: tailscaleEnabled,
            TailscaleOnly: tailscaleOnly,
            BindAddress: bindAddress,
            Port: port,
            TlsCertPath: tlsCertPath,
            TlsKeyPath: tlsKeyPath);
    }

    public static void ValidatePort(int port, string label = "port")
    {
        if (port is 80 or 443)
            throw new NodeSettingsException($"{label} must never use privileged HTTP/HTTPS port {port}.");
        if (port < MinUnprivilegedPort || port > MaxPort)
            throw new NodeSettingsException($"{label} must be an unprivileged port between {MinUnprivilegedPort} and {MaxPort} (got {port}).");
    }

    static bool ReadBool(JsonObject obj, string key, string sourcePath)
    {
        if (obj[key] is not { } node || node.GetValueKind() == JsonValueKind.Null) return false;
        if (node.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
            throw new NodeSettingsException($"{sourcePath}: \"network.{key}\" must be a boolean.");
        return node.GetValue<bool>();
    }

    static string? ReadOptionalString(JsonObject obj, string key, string sourcePath)
    {
        if (obj[key] is not { } node || node.GetValueKind() == JsonValueKind.Null) return null;
        if (node.GetValueKind() != JsonValueKind.String)
            throw new NodeSettingsException($"{sourcePath}: \"network.{key}\" must be a string.");
        var value = node.GetValue<string>().Trim();
        return value.Length == 0 ? null : value;
    }

    static string? ReadOptionalAbsolutePath(JsonObject obj, string key, string sourcePath)
    {
        var value = ReadOptionalString(obj, key, sourcePath);
        if (value is null) return null;
        if (!Path.IsPathFullyQualified(value))
            throw new NodeSettingsException($"{sourcePath}: \"network.{key}\" must be an absolute path: {value}");
        return value;
    }
}

/// <summary>Public view of a paired device (exposes full effective grants, generation, and migrationState; never token material or hash).</summary>
public sealed record PairedDeviceView(
    string Id,
    string Label,
    string Kind,
    long Generation,
    string MigrationState,
    DateTime CreatedAt,
    DateTime LastActiveAt,
    IReadOnlyList<DeviceGrant> Grants)
{
    public static PairedDeviceView FromRecord(DeviceRecord record) => new(
        record.Id,
        record.Label,
        record.Kind,
        record.Generation,
        record.MigrationState,
        record.CreatedAt.UtcDateTime,
        record.LastActiveAt.UtcDateTime,
        record.Grants);
}

/// <summary>
/// Machine-local network state in <c>state/network-state.json</c> (<c>minnex.node.network-state/2</c>,
/// embedding <c>minnex.device-grants/1</c>, atomically persisted at mode <c>0600</c> inside a <c>0700</c> directory
/// or Windows current-user ACL). Deterministically migrates legacy <c>network-state/1</c> with fail-closed grants.
/// </summary>
public sealed class NetworkStateStore
{
    public const string FileName = "network-state.json";
    public const string FormatId = "minnex.node.network-state/2";
    public const string LegacyFormatId = "minnex.node.network-state/1";
    public const int MaxDeviceLabelLength = 64;
    public static readonly TimeSpan LastActiveFlushInterval = TimeSpan.FromSeconds(5);

    readonly string _filePath;
    readonly Func<string> _defaultComputerName;
    readonly TimeProvider _time;
    readonly WorkAdmissionTracker? _workTracker;
    readonly Lock _gate = new();
    readonly Dictionary<string, DateTimeOffset> _lastSavedActiveAt = new(StringComparer.Ordinal);
    StateData _data;

    sealed record StateData(
        string ComputerName,
        int? GatewayPort,
        List<DeviceRecord> Devices);

    public NetworkStateStore(
        string stateDir,
        TimeProvider? time = null,
        Func<string>? defaultComputerName = null,
        WorkAdmissionTracker? workTracker = null)
    {
        _filePath = Path.Combine(stateDir, FileName);
        _time = time ?? TimeProvider.System;
        _defaultComputerName = defaultComputerName ?? ComputerNameResolver.ResolveDefault;
        _workTracker = workTracker;
        _data = LoadOrInitialize();
        RecordSavedTimestampsLocked();
    }

    public string FilePath => _filePath;

    public string ComputerName
    {
        get { lock (_gate) return _data.ComputerName; }
    }

    public int? GatewayPort
    {
        get { lock (_gate) return _data.GatewayPort; }
    }

    public string SetComputerName(string name)
    {
        var trimmed = ValidateComputerName(name);
        lock (_gate)
        {
            var previous = _data;
            _data = _data with { ComputerName = trimmed };
            try { SaveLocked(); }
            catch { _data = previous; throw; }
            return _data.ComputerName;
        }
    }

    public static string ValidateComputerName(string? name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0 || trimmed.Length > 120)
            throw new ArgumentException("Computer name must be between 1 and 120 characters.", nameof(name));
        if (trimmed.Any(char.IsControl))
            throw new ArgumentException("Computer name must not contain control characters.", nameof(name));
        return trimmed;
    }

    public void SetGatewayPort(int port)
    {
        NetworkSettings.ValidatePort(port, "gatewayPort");
        lock (_gate)
        {
            if (_data.GatewayPort == port) return;
            var previous = _data;
            _data = _data with { GatewayPort = port };
            try { SaveLocked(); }
            catch { _data = previous; throw; }
        }
    }

    /// <summary>Commits optional computerName and/or gatewayPort in a single atomic persistence write.</summary>
    public void CommitGatewayState(string? computerName = null, int? gatewayPort = null)
    {
        string? validatedName = computerName is not null ? ValidateComputerName(computerName) : null;
        if (gatewayPort is { } p) NetworkSettings.ValidatePort(p, "gatewayPort");

        lock (_gate)
        {
            var nextName = validatedName ?? _data.ComputerName;
            var nextPort = gatewayPort ?? _data.GatewayPort;
            if (string.Equals(nextName, _data.ComputerName, StringComparison.Ordinal) && nextPort == _data.GatewayPort)
                return;
            var previous = _data;
            _data = _data with { ComputerName = nextName, GatewayPort = nextPort };
            try { SaveLocked(); }
            catch { _data = previous; throw; }
        }
    }

    public IReadOnlyList<PairedDeviceView> ListDevices()
    {
        lock (_gate)
        {
            return _data.Devices.Select(PairedDeviceView.FromRecord).ToArray();
        }
    }

    public DeviceRecord? GetDevice(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_gate)
        {
            for (var i = 0; i < _data.Devices.Count; i++)
            {
                if (string.Equals(_data.Devices[i].Id, id, StringComparison.Ordinal))
                    return _data.Devices[i];
            }
        }
        return null;
    }

    public (PairedDeviceView Device, string Token) AddDevice(
        string label,
        string kind,
        IReadOnlyList<ApprovedGrantTemplate>? approvedGrants = null,
        string? inviteId = null)
    {
        var cleanLabel = SanitizeDeviceLabel(label, fallback: "Paired device");
        var cleanKind = DeviceKinds.IsValid(kind) ? kind : DeviceKinds.Browser;
        var id = "dev_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var hash = HashToken(token);
        var now = _time.GetUtcNow();
        var minted = approvedGrants is { Count: > 0 }
            ? approvedGrants.Select(t => t.Mint(now, inviteId)).ToArray()
            : Array.Empty<DeviceGrant>();

        var record = new DeviceRecord(
            Id: id,
            Label: cleanLabel,
            Kind: cleanKind,
            TokenSha256: hash,
            Generation: 1,
            MigrationState: MigrationStates.Explicit,
            CreatedAt: now,
            LastActiveAt: now,
            Grants: minted);
        ZeroTrustPolicy.ValidateDeviceRecord(record, requirePersistenceFields: true);

        lock (_gate)
        {
            _data.Devices.Add(record);
            try
            {
                SaveLocked();
            }
            catch
            {
                _data.Devices.RemoveAt(_data.Devices.Count - 1);
                throw;
            }
        }
        return (PairedDeviceView.FromRecord(record), token);
    }

    public PairedDeviceView? RenameDevice(string id, string label)
    {
        var trimmed = (label ?? "").Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxDeviceLabelLength)
            throw new ArgumentException($"Device name must be between 1 and {MaxDeviceLabelLength} characters.", nameof(label));
        if (trimmed.Any(char.IsControl))
            throw new ArgumentException("Device name must not contain control characters.", nameof(label));
        if (string.IsNullOrWhiteSpace(id)) return null;

        lock (_gate)
        {
            for (var i = 0; i < _data.Devices.Count; i++)
            {
                var device = _data.Devices[i];
                if (string.Equals(device.Id, id, StringComparison.Ordinal))
                {
                    var updated = device with { Label = trimmed };
                    _data.Devices[i] = updated;
                    try { SaveLocked(); }
                    catch { _data.Devices[i] = device; throw; }
                    return PairedDeviceView.FromRecord(updated);
                }
            }
        }
        return null;
    }

    /// <summary>Revokes one specific grant from a paired device and increments <c>device.generation</c>.</summary>
    public (bool DeviceFound, bool GrantRemoved, PairedDeviceView? Updated) RevokeGrant(string deviceId, string grantId)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrWhiteSpace(grantId))
            return (false, false, null);

        lock (_gate)
        {
            for (var i = 0; i < _data.Devices.Count; i++)
            {
                var device = _data.Devices[i];
                if (!string.Equals(device.Id, deviceId, StringComparison.Ordinal)) continue;
                var remaining = device.Grants.Where(g => !string.Equals(g.GrantId, grantId, StringComparison.Ordinal)).ToArray();
                if (remaining.Length == device.Grants.Count)
                    return (true, false, PairedDeviceView.FromRecord(device));

                var updated = device with
                {
                    Generation = device.Generation + 1,
                    Grants = remaining,
                };
                _data.Devices[i] = updated;
                try { SaveLocked(); }
                catch { _data.Devices[i] = device; throw; }
                return (true, true, PairedDeviceView.FromRecord(updated));
            }
        }
        return (false, false, null);
    }

    /// <summary>
    /// Explicitly confirms a legacy (or existing) device's grants, transitioning <c>migrationState</c> to
    /// <c>explicit</c>, replacing its grants with the owner-approved set, and incrementing <c>device.generation</c>.
    /// </summary>
    public PairedDeviceView? ConfirmDeviceGrants(string deviceId, IReadOnlyList<ApprovedGrantTemplate> approvedGrants)
    {
        ArgumentNullException.ThrowIfNull(approvedGrants);
        if (string.IsNullOrWhiteSpace(deviceId)) return null;

        var now = _time.GetUtcNow();
        var minted = approvedGrants.Select(t => t.Mint(now)).ToArray();

        lock (_gate)
        {
            for (var i = 0; i < _data.Devices.Count; i++)
            {
                var device = _data.Devices[i];
                if (!string.Equals(device.Id, deviceId, StringComparison.Ordinal)) continue;
                var updated = device with
                {
                    Generation = device.Generation + 1,
                    MigrationState = MigrationStates.Explicit,
                    Grants = minted,
                };
                ZeroTrustPolicy.ValidateDeviceRecord(updated, requirePersistenceFields: true);
                _data.Devices[i] = updated;
                try { SaveLocked(); }
                catch { _data.Devices[i] = device; throw; }
                return PairedDeviceView.FromRecord(updated);
            }
        }
        return null;
    }

    internal static string SanitizeDeviceLabel(string? rawLabel, string fallback)
    {
        if (string.IsNullOrWhiteSpace(rawLabel)) return fallback;
        var cleaned = new string(rawLabel.Trim().Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        if (cleaned.Length == 0) return fallback;
        return cleaned.Length > MaxDeviceLabelLength ? cleaned[..MaxDeviceLabelLength] : cleaned;
    }

    /// <summary>Authenticates a bearer or session cookie token in constant time and returns the live <see cref="DeviceRecord"/>.</summary>
    public DeviceRecord? AuthenticateDevice(string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var hashBytes = Encoding.ASCII.GetBytes(HashToken(token.Trim()));
        lock (_gate)
        {
            for (var i = 0; i < _data.Devices.Count; i++)
            {
                var device = _data.Devices[i];
                var candidate = Encoding.ASCII.GetBytes(device.TokenSha256);
                if (candidate.Length == hashBytes.Length && CryptographicOperations.FixedTimeEquals(candidate, hashBytes))
                {
                    var now = _time.GetUtcNow();
                    var updated = device with { LastActiveAt = now };
                    _data.Devices[i] = updated;
                    var lastSaved = _lastSavedActiveAt.TryGetValue(device.Id, out var savedAt) ? savedAt : device.CreatedAt;
                    if (now - lastSaved >= LastActiveFlushInterval)
                        SaveLocked();
                    return updated;
                }
            }
        }
        return null;
    }

    public PairedDeviceView? AuthenticateToken(string? token) =>
        AuthenticateDevice(token) is { } rec ? PairedDeviceView.FromRecord(rec) : null;

    public bool RevokeDevice(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (_gate)
        {
            var removed = _data.Devices.RemoveAll(d => string.Equals(d.Id, id, StringComparison.Ordinal));
            if (removed == 0) return false;
            SaveLocked();
            return true;
        }
    }

    public static string HashToken(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    StateData LoadOrInitialize()
    {
        if (!File.Exists(_filePath))
        {
            var initial = new StateData(_defaultComputerName(), null, []);
            _data = initial;
            SaveLocked();
            return initial;
        }

        JsonNode? node;
        try { node = JsonNode.Parse(File.ReadAllText(_filePath)); }
        catch (JsonException e) { throw new NodeSettingsException($"{_filePath} is not valid JSON: {e.Message}"); }

        if (node is not JsonObject obj)
            throw new NodeSettingsException($"{_filePath} must be a JSON object.");

        var format = (string?)obj["format"];
        if (format is not (FormatId or LegacyFormatId))
            throw new NodeSettingsException($"{_filePath} must have \"format\": \"{FormatId}\" (or legacy \"{LegacyFormatId}\").");

        var computerName = (string?)obj["computerName"];
        if (string.IsNullOrWhiteSpace(computerName)) computerName = _defaultComputerName();

        int? port = null;
        if (obj["gatewayPort"] is { } portNode && portNode.GetValueKind() != JsonValueKind.Null)
        {
            if (portNode.GetValueKind() == JsonValueKind.Number && portNode.AsValue().TryGetValue<int>(out var p))
            {
                NetworkSettings.ValidatePort(p, $"{_filePath}: gatewayPort");
                port = p;
            }
            else
            {
                throw new NodeSettingsException($"{_filePath}: gatewayPort must be an integer.");
            }
        }

        var devices = new List<DeviceRecord>();
        if (string.Equals(format, LegacyFormatId, StringComparison.Ordinal))
        {
            if (obj["devices"] is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (item is not JsonObject d) continue;
                    var id = (string?)d["id"];
                    var label = (string?)d["label"];
                    var kind = (string?)d["kind"] ?? DeviceKinds.Browser;
                    var tokenSha = (string?)d["tokenSha256"];
                    if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(tokenSha)) continue;
                    var created = DateTimeOffset.TryParse((string?)d["createdAt"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var c)
                        ? c : DateTimeOffset.UtcNow;
                    var active = DateTimeOffset.TryParse((string?)d["lastActiveAt"], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var a)
                        ? a : created;
                    var migrated = ZeroTrustPolicy.MigrateLegacyDeviceV1(
                        new LegacyDeviceV1(id, label, kind, tokenSha, created, active));
                    devices.Add(migrated);
                }
            }

            var upgraded = new StateData(computerName.Trim(), port, devices);
            _data = upgraded;
            SaveLocked();
            return upgraded;
        }

        // Format v2: read embedded minnex.device-grants/1 document.
        if (obj["deviceGrants"] is JsonObject grantsObj)
        {
            try
            {
                var doc = DeviceGrantsDocument.FromJson(grantsObj);
                devices.AddRange(doc.Devices);
            }
            catch (ZeroTrustPolicyException e)
            {
                throw new NodeSettingsException($"{_filePath}: {e.Message}");
            }
        }
        else if (obj["devices"] is JsonArray devicesArr)
        {
            foreach (var item in devicesArr)
            {
                if (item is not JsonObject d) continue;
                try { devices.Add(ZeroTrustPolicy.ParseDeviceRecord(d, requirePersistenceFields: true)); }
                catch (ZeroTrustPolicyException e) { throw new NodeSettingsException($"{_filePath}: {e.Message}"); }
            }
        }

        return new StateData(computerName.Trim(), port, devices);
    }

    void SaveLocked()
    {
        using var writeOp = _workTracker?.Track(WorkKind.BackgroundWrite, out _);
        AppRecordWriter.EnsurePrivateDirectory(Path.GetDirectoryName(_filePath)!);
        var grantsDoc = new DeviceGrantsDocument(ZeroTrustFormats.DeviceGrants, _data.Devices);
        var root = new JsonObject
        {
            ["format"] = FormatId,
            ["computerName"] = _data.ComputerName,
            ["gatewayPort"] = _data.GatewayPort,
            ["deviceGrants"] = grantsDoc.ToJson(),
        };
        var temp = $"{_filePath}.{Environment.ProcessId}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.tmp";
        AppRecordWriter.WritePrivate(temp, root.ToJsonString(NodeJson.Indented) + "\n");
        try
        {
            File.Move(temp, _filePath, overwrite: true);
            RecordSavedTimestampsLocked();
        }
        catch
        {
            try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    void RecordSavedTimestampsLocked()
    {
        _lastSavedActiveAt.Clear();
        foreach (var d in _data.Devices)
            _lastSavedActiveAt[d.Id] = d.LastActiveAt;
    }

    static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

/// <summary>Runs short-lived OS helper processes with an enforced timeout and concurrent stdout/stderr draining.</summary>
internal static class BoundedProcess
{
    public static bool TryRun(string fileName, IReadOnlyList<string> args, TimeSpan timeout, out string stdout)
    {
        stdout = "";
        try
        {
            var psi = new ProcessStartInfo(fileName)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args) psi.ArgumentList.Add(arg);

            using var process = Process.Start(psi);
            if (process is null) return false;

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit((int)timeout.TotalMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
                return false;
            }

            if (!Task.WhenAll(stdoutTask, stderrTask).Wait(TimeSpan.FromSeconds(1))) return false;
            stdout = stdoutTask.Result;
            return process.ExitCode == 0;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or AggregateException)
        {
            return false;
        }
    }
}

/// <summary>Resolves the OS human-friendly computer name.</summary>
public static partial class ComputerNameResolver
{
    public static string ResolveDefault()
    {
        if (OperatingSystem.IsMacOS())
        {
            if (BoundedProcess.TryRun("scutil", ["--get", "ComputerName"], TimeSpan.FromMilliseconds(1500), out var mac)
                && !string.IsNullOrWhiteSpace(mac))
            {
                return mac.Trim();
            }
        }
        else if (OperatingSystem.IsLinux())
        {
            var pretty = ParseLinuxMachineInfo("/etc/machine-info");
            if (!string.IsNullOrWhiteSpace(pretty)) return pretty;
        }

        var machine = Environment.MachineName;
        return string.IsNullOrWhiteSpace(machine) ? "Minnex Computer" : machine.Trim();
    }

    internal static string? ParseLinuxMachineInfo(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.Trim();
                if (!line.StartsWith("PRETTY_HOSTNAME=", StringComparison.Ordinal)) continue;
                var value = line["PRETTY_HOSTNAME=".Length..].Trim();
                if (value.Length >= 2 && ((value[0] == '"' && value[^1] == '"') || (value[0] == '\'' && value[^1] == '\'')))
                    value = value[1..^1];
                if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }
}

/// <summary>
/// Selects an unprivileged free TCP port for the HTTPS gateway, never choosing 80 or 443 and avoiding
/// OS-ephemeral ranges (49152-65535) and Windows Hyper-V/WSL excluded port ranges.
/// </summary>
public static partial class GatewayPortSelector
{
    public const int PreferredRangeStart = 18000;
    public const int PreferredRangeEnd = 48999;

    public sealed record PortRange(int Start, int End)
    {
        public bool Contains(int port) => port >= Start && port <= End;
    }

    public static int SelectFreePort(
        IPAddress bindAddress,
        int? preferredPort = null,
        IReadOnlyList<PortRange>? excludedRanges = null,
        Func<IPAddress, int, bool>? canBind = null)
    {
        var excluded = excludedRanges ?? ReadOsExcludedRanges();
        var probe = canBind ?? CanBindTcp;

        if (preferredPort is { } existing)
        {
            NetworkSettings.ValidatePort(existing, "gatewayPort");
            if (!IsExcluded(existing, excluded) && probe(bindAddress, existing))
                return existing;
        }

        var span = PreferredRangeEnd - PreferredRangeStart + 1;
        for (var i = 0; i < 64; i++)
        {
            var candidate = PreferredRangeStart + RandomNumberGenerator.GetInt32(span);
            if (candidate is 80 or 443 || IsExcluded(candidate, excluded)) continue;
            if (probe(bindAddress, candidate)) return candidate;
        }

        for (var port = PreferredRangeStart; port <= PreferredRangeEnd; port++)
        {
            if (IsExcluded(port, excluded)) continue;
            if (probe(bindAddress, port)) return port;
        }

        throw new IOException($"No free unprivileged TCP port found on {bindAddress} in range {PreferredRangeStart}-{PreferredRangeEnd}.");
    }

    public static bool IsExcluded(int port, IReadOnlyList<PortRange> excluded)
    {
        if (port is 80 or 443 || port < NetworkSettings.MinUnprivilegedPort || port > NetworkSettings.MaxPreferredPort)
            return true;
        foreach (var range in excluded)
        {
            if (range.Contains(port)) return true;
        }
        return false;
    }

    public static IReadOnlyList<PortRange> ParseNetshExcludedRanges(string output)
    {
        var ranges = new List<PortRange>();
        foreach (Match match in NetshRangePattern().Matches(output))
        {
            if (int.TryParse(match.Groups[1].Value, out var start)
                && int.TryParse(match.Groups[2].Value, out var end)
                && start > 0 && end >= start)
            {
                ranges.Add(new PortRange(start, end));
            }
        }
        return ranges;
    }

    internal static IReadOnlyList<PortRange> ReadOsExcludedRanges()
    {
        if (!OperatingSystem.IsWindows()) return [];
        if (!BoundedProcess.TryRun("netsh", ["interface", "ipv4", "show", "excludedportrange", "protocol=tcp"], TimeSpan.FromSeconds(2), out var text))
            return [];
        return ParseNetshExcludedRanges(text);
    }

    static bool CanBindTcp(IPAddress bindAddress, int port)
    {
        try
        {
            using var listener = new TcpListener(bindAddress, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"^\s*(\d+)\s+(\d+)\s*$", RegexOptions.Multiline)]
    private static partial Regex NetshRangePattern();
}

/// <summary>Represents a ranked local host address candidate for pairing URLs, QR codes, and dashboard display.</summary>
public sealed record HostAddressCandidate(
    IPAddress Address,
    string InterfaceName,
    string InterfaceDescription,
    NetworkInterfaceType InterfaceType,
    int Rank,
    string Kind)
{
    public string FormattedHost =>
        Address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{Address}]" : Address.ToString();
}

/// <summary>Enumerates private LAN/VPN IP addresses of this host for TLS SANs and gateway URLs.</summary>
public static class HostAddresses
{
    public const int RankLanIpv4 = 0;
    public const int RankTailscaleIpv4 = 1;
    public const int RankOtherIpv4 = 2;
    public const int RankTailscaleIpv6 = 3;
    public const int RankOtherIpv6 = 4;
    public const int RankVirtual = 5;
    public const int RankLoopback = 6;

    static readonly string[] VirtualAdapterTokens =
    [
        "vethernet",
        "hyper-v",
        "wsl",
        "docker",
        "virtualbox",
        "vbox",
        "vmware",
        "vmnet",
        "qemu",
        "libvirt",
        "virbr",
        "br-",
        "veth",
        "tap",
        "tun",
        "npcap",
        "teredo",
        "isatap",
        "bluetooth",
        "wireguard",
        "proton",
        "mullvad",
        "nordlynx",
        "openvpn",
        "wintun",
        "utun",
    ];

    public static IReadOnlyList<IPAddress> GetLocalAddresses()
    {
        var ranked = CollectRankedCandidates(includeLoopback: true);
        var ips = ranked.Select(c => c.Address).ToList();
        ips.Add(IPAddress.Loopback);
        ips.Add(IPAddress.IPv6Loopback);
        return ips.Distinct().ToArray();
    }

    /// <summary>Collects all active non-loopback OS interfaces (IPv4 and IPv6) for strict <c>tailscaleOnly</c> bind resolution.</summary>
    public static IReadOnlyList<NetworkInterfaceAddress> CollectActiveInterfaces() =>
        CollectRankedCandidates(includeLoopback: false)
            .Select(c => new NetworkInterfaceAddress(c.Address.ToString(), c.Kind))
            .ToArray();

    public static IReadOnlyList<HostAddressCandidate> GetReachableAddresses() =>
        SelectReachableAddresses(CollectRankedCandidates(includeLoopback: false));

    public static IReadOnlyList<HostAddressCandidate> SelectReachableAddresses(IEnumerable<HostAddressCandidate> candidates)
    {
        var all = RankCandidates(candidates).Where(c => c.Kind != "loopback").ToArray();
        var nonVirtual = all.Where(c => c.Kind != "virtual").ToArray();
        var pool = nonVirtual.Length > 0 ? nonVirtual : all;
        var ipv4 = pool.Where(c => c.Address.AddressFamily == AddressFamily.InterNetwork).ToArray();
        return ipv4.Length > 0 ? ipv4 : pool;
    }

    public static string DescribeMedium(HostAddressCandidate candidate)
    {
        var combined = $"{candidate.InterfaceName} {candidate.InterfaceDescription}".ToLowerInvariant();
        if (candidate.InterfaceType == NetworkInterfaceType.Wireless80211
            || combined.Contains("wi-fi", StringComparison.Ordinal)
            || combined.Contains("wifi", StringComparison.Ordinal)
            || combined.Contains("wlan", StringComparison.Ordinal)
            || combined.Contains("airport", StringComparison.Ordinal))
        {
            return "Wi-Fi";
        }
        if (candidate.InterfaceType is NetworkInterfaceType.Ethernet
            or NetworkInterfaceType.GigabitEthernet
            or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.FastEthernetFx
            or NetworkInterfaceType.Ethernet3Megabit
            || combined.Contains("ethernet", StringComparison.Ordinal)
            || (candidate.InterfaceName.StartsWith("en", StringComparison.OrdinalIgnoreCase)
                && candidate.InterfaceName.Length >= 3
                && char.IsDigit(candidate.InterfaceName[2])))
        {
            return "Ethernet";
        }
        return "Home network";
    }

    static int LanMediumOrder(HostAddressCandidate candidate) => DescribeMedium(candidate) switch
    {
        "Ethernet" => 0,
        "Wi-Fi" => 1,
        _ => 2,
    };

    /// <summary>Returns the preferred active Tailscale address (IPv4 first, then IPv6), or null when Tailscale is unavailable.</summary>
    public static IPAddress? GetTailscaleAddress()
    {
        var all = CollectRankedCandidates(includeLoopback: false);
        return all.FirstOrDefault(c => c.Kind == "tailscale" && c.Address.AddressFamily == AddressFamily.InterNetwork)?.Address
            ?? all.FirstOrDefault(c => c.Kind == "tailscale")?.Address;
    }

    public static string PreferredLanHost(IPAddress bindAddress, IReadOnlyList<HostAddressCandidate>? reachableAddresses = null)
    {
        if (!bindAddress.Equals(IPAddress.Any) && !bindAddress.Equals(IPAddress.IPv6Any))
            return bindAddress.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{bindAddress}]" : bindAddress.ToString();
        var reachable = reachableAddresses ?? GetReachableAddresses();
        var preferred = reachable.FirstOrDefault(c => c.Address.AddressFamily == AddressFamily.InterNetwork)
            ?? reachable.FirstOrDefault();
        return preferred?.FormattedHost ?? "127.0.0.1";
    }

    public static string? ResolveLocalMdnsHost()
    {
        if (OperatingSystem.IsMacOS())
        {
            if (BoundedProcess.TryRun("scutil", ["--get", "LocalHostName"], TimeSpan.FromMilliseconds(1500), out var macLocal)
                && NormalizeLocalMdnsHost(macLocal) is { } macMdns)
            {
                return macMdns;
            }
        }
        return NormalizeLocalMdnsHost(Environment.MachineName);
    }

    public static string? NormalizeLocalMdnsHost(string? rawHost)
    {
        if (string.IsNullOrWhiteSpace(rawHost)) return null;
        var trimmed = rawHost.Trim().TrimEnd('.');
        if (trimmed.Length == 0) return null;
        if (IPAddress.TryParse(trimmed.Trim('[', ']'), out _)) return null;

        var label = trimmed.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^".local".Length]
            : (trimmed.IndexOf('.') is >= 0 and var dot ? trimmed[..dot] : trimmed);
        if (label.Length == 0 || label.Length > 63) return null;
        if (string.Equals(label, "localhost", StringComparison.OrdinalIgnoreCase)) return null;
        if (!char.IsAsciiLetterOrDigit(label[0]) || !char.IsAsciiLetterOrDigit(label[^1])) return null;
        foreach (var ch in label)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch != '-') return null;
        }
        return $"{label.ToLowerInvariant()}.local";
    }

    public static IReadOnlyList<HostAddressCandidate> RankCandidates(IEnumerable<HostAddressCandidate> candidates)
    {
        return candidates
            .Where(c => !IsExcludedAddress(c.Address))
            .Select(c => Classify(c.Address, c.InterfaceName, c.InterfaceDescription, c.InterfaceType))
            .GroupBy(c => c.Address)
            .Select(g => g.OrderBy(c => c.Rank).ThenBy(LanMediumOrder).First())
            .OrderBy(c => c.Rank)
            .ThenBy(c => c.Rank == RankLanIpv4 ? LanMediumOrder(c) : 0)
            .ThenBy(c => c.Address.ToString(), StringComparer.Ordinal)
            .ToArray();
    }

    public static HostAddressCandidate Classify(
        IPAddress ip,
        string? interfaceName = null,
        string? interfaceDescription = null,
        NetworkInterfaceType interfaceType = NetworkInterfaceType.Unknown)
    {
        var name = interfaceName ?? string.Empty;
        var desc = interfaceDescription ?? string.Empty;

        if (IPAddress.IsLoopback(ip))
            return new HostAddressCandidate(ip, name, desc, interfaceType, RankLoopback, "loopback");

        if (IsTailscaleAddress(ip))
        {
            var rank = ip.AddressFamily == AddressFamily.InterNetwork ? RankTailscaleIpv4 : RankTailscaleIpv6;
            return new HostAddressCandidate(ip, name, desc, interfaceType, rank, "tailscale");
        }

        if (IsVirtualOrNatOnly(ip, name, desc, interfaceType))
            return new HostAddressCandidate(ip, name, desc, interfaceType, RankVirtual, "virtual");

        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var rank = IsRfc1918(ip) ? RankLanIpv4 : RankOtherIpv4;
            var kind = rank == RankLanIpv4 ? "lan" : "other";
            return new HostAddressCandidate(ip, name, desc, interfaceType, rank, kind);
        }

        return new HostAddressCandidate(ip, name, desc, interfaceType, RankOtherIpv6, "other");
    }

    static IReadOnlyList<HostAddressCandidate> CollectRankedCandidates(bool includeLoopback)
    {
        var candidates = new List<HostAddressCandidate>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                foreach (var uni in nic.GetIPProperties().UnicastAddresses)
                {
                    var ip = uni.Address;
                    if (ip.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
                        continue;
                    if (!includeLoopback && IPAddress.IsLoopback(ip))
                        continue;
                    if (IsExcludedAddress(ip))
                        continue;
                    candidates.Add(Classify(ip, nic.Name, nic.Description, nic.NetworkInterfaceType));
                }
            }
        }
        catch (NetworkInformationException) { }

        return RankCandidates(candidates);
    }

    static bool IsExcludedAddress(IPAddress ip)
    {
        if (ip.AddressFamily == AddressFamily.InterNetwork)
            return IsLinkLocalV4(ip) || ip.Equals(IPAddress.Any);
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return ip.IsIPv6LinkLocal || ip.Equals(IPAddress.IPv6Any);
        return true;
    }

    public static bool IsTailscaleAddress(IPAddress ip) => ZeroTrustPolicy.IsTailscaleIp(ip);

    static bool IsVirtualOrNatOnly(IPAddress ip, string name, string description, NetworkInterfaceType interfaceType)
    {
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            if (b.Length == 4 && b[0] == 10 && b[1] == 0 && b[2] == 2)
                return true;
        }

        if (interfaceType == NetworkInterfaceType.Loopback)
            return true;

        var combined = $"{name} {description}".ToLowerInvariant();
        if (combined.Contains("tailscale", StringComparison.Ordinal))
            return false;

        if (interfaceType == NetworkInterfaceType.Tunnel || (int)interfaceType == 53)
            return true;

        foreach (var token in VirtualAdapterTokens)
        {
            if (combined.Contains(token, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    static bool IsRfc1918(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        if (b.Length != 4) return false;
        return b[0] == 10
            || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
            || (b[0] == 192 && b[1] == 168);
    }

    static bool IsLinkLocalV4(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b.Length == 4 && b[0] == 169 && b[1] == 254;
    }
}
