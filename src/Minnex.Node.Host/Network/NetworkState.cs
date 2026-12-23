using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Minnex.Node.Host.Network;

/// <summary>
/// Persisted network gateway settings in <c>settings.json</c> (<c>network</c> section).
/// Network sharing is off by default so single-device users open zero TCP listeners and trigger zero firewall prompts.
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
    bool RequireHttps = false)
{
    public const int MinUnprivilegedPort = 1024;
    public const int MaxPreferredPort = 49151;
    public const int MaxPort = 65535;

    public bool KeepsResident => Enabled || RemoteCompute;

    public static NetworkSettings FromJson(JsonObject? obj, string sourcePath)
    {
        if (obj is null) return new NetworkSettings();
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
        var bindAddress = ReadOptionalString(obj, "bindAddress", sourcePath);
        if (bindAddress is not null && !IPAddress.TryParse(bindAddress, out _))
            throw new NodeSettingsException($"{sourcePath}: \"network.bindAddress\" must be a valid IP address: {bindAddress}");
        var tlsCertPath = ReadOptionalAbsolutePath(obj, "tlsCertPath", sourcePath);
        var tlsKeyPath = ReadOptionalAbsolutePath(obj, "tlsKeyPath", sourcePath);
        if ((tlsCertPath is null) != (tlsKeyPath is null))
            throw new NodeSettingsException($"{sourcePath}: \"network.tlsCertPath\" and \"network.tlsKeyPath\" must be set together.");

        return new NetworkSettings(enabled, port, bindAddress, remoteCompute, tlsCertPath, tlsKeyPath, tailscaleEnabled, tailscaleOnly, requireHttps);
    }

    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["enabled"] = Enabled,
            ["remoteCompute"] = RemoteCompute,
        };
        if (TailscaleEnabled) obj["tailscaleEnabled"] = true;
        if (TailscaleOnly) obj["tailscaleOnly"] = true;
        if (RequireHttps) obj["requireHttps"] = true;
        if (Port is { } port) obj["port"] = port;
        if (BindAddress is not null) obj["bindAddress"] = BindAddress;
        if (TlsCertPath is not null) obj["tlsCertPath"] = TlsCertPath;
        if (TlsKeyPath is not null) obj["tlsKeyPath"] = TlsKeyPath;
        return obj;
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

/// <summary>One paired device recorded in <c>state/network-state.json</c>. Only the SHA-256 hash of its token is persisted.</summary>
public sealed record PairedDeviceRecord(
    string Id,
    string Label,
    string Kind,
    string TokenSha256,
    DateTime CreatedAt,
    DateTime LastActiveAt);

/// <summary>Public view of a paired device (never includes token material or hash).</summary>
public sealed record PairedDeviceView(
    string Id,
    string Label,
    string Kind,
    DateTime CreatedAt,
    DateTime LastActiveAt);

/// <summary>Machine-local network state in <c>state/network-state.json</c> (private 0600/user-ACL file).</summary>
public sealed class NetworkStateStore
{
    public const string FileName = "network-state.json";
    public const string FormatId = "minnex.node.network-state/1";
    public const int MaxDeviceLabelLength = 64;
    public static readonly TimeSpan LastActiveFlushInterval = TimeSpan.FromSeconds(5);

    readonly string _filePath;
    readonly Func<string> _defaultComputerName;
    readonly TimeProvider _time;
    readonly Lock _gate = new();
    readonly Dictionary<string, DateTime> _lastSavedActiveAt = new(StringComparer.Ordinal);
    StateData _data;

    sealed record StateData(
        string ComputerName,
        int? GatewayPort,
        List<PairedDeviceRecord> Devices,
        int? HttpGatewayPort = null);

    public NetworkStateStore(string stateDir, TimeProvider? time = null, Func<string>? defaultComputerName = null)
    {
        _filePath = Path.Combine(stateDir, FileName);
        _time = time ?? TimeProvider.System;
        _defaultComputerName = defaultComputerName ?? ComputerNameResolver.ResolveDefault;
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

    public int? HttpGatewayPort
    {
        get { lock (_gate) return _data.HttpGatewayPort; }
    }

    public string SetComputerName(string name)
    {
        var trimmed = (name ?? "").Trim();
        if (trimmed.Length == 0 || trimmed.Length > 120)
            throw new ArgumentException("Computer name must be between 1 and 120 characters.", nameof(name));
        if (trimmed.Any(char.IsControl))
            throw new ArgumentException("Computer name must not contain control characters.", nameof(name));
        lock (_gate)
        {
            _data = _data with { ComputerName = trimmed };
            SaveLocked();
            return _data.ComputerName;
        }
    }

    public void SetGatewayPort(int port)
    {
        NetworkSettings.ValidatePort(port, "gatewayPort");
        lock (_gate)
        {
            if (_data.GatewayPort == port) return;
            _data = _data with { GatewayPort = port };
            SaveLocked();
        }
    }

    public void SetHttpGatewayPort(int port)
    {
        NetworkSettings.ValidatePort(port, "httpGatewayPort");
        lock (_gate)
        {
            if (_data.HttpGatewayPort == port) return;
            _data = _data with { HttpGatewayPort = port };
            SaveLocked();
        }
    }

    public IReadOnlyList<PairedDeviceView> ListDevices()
    {
        lock (_gate)
        {
            return _data.Devices
                .Select(d => new PairedDeviceView(d.Id, d.Label, d.Kind, d.CreatedAt, d.LastActiveAt))
                .ToArray();
        }
    }

    public (PairedDeviceView Device, string Token) AddDevice(string label, string kind)
    {
        var cleanLabel = SanitizeDeviceLabel(label, fallback: "Paired device");
        var cleanKind = kind is "browser" or "mobile-browser" or "desktop" or "node" ? kind : "browser";
        var id = "dev_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        var hash = HashToken(token);
        var now = _time.GetUtcNow().UtcDateTime;
        var record = new PairedDeviceRecord(id, cleanLabel, cleanKind, hash, now, now);
        lock (_gate)
        {
            _data.Devices.Add(record);
            SaveLocked();
        }
        return (new PairedDeviceView(record.Id, record.Label, record.Kind, record.CreatedAt, record.LastActiveAt), token);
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
                    try
                    {
                        SaveLocked();
                    }
                    catch
                    {
                        _data.Devices[i] = device;
                        throw;
                    }
                    return new PairedDeviceView(updated.Id, updated.Label, updated.Kind, updated.CreatedAt, updated.LastActiveAt);
                }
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

    public PairedDeviceView? AuthenticateToken(string? token)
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
                    var now = _time.GetUtcNow().UtcDateTime;
                    var updated = device with { LastActiveAt = now };
                    _data.Devices[i] = updated;
                    var lastSaved = _lastSavedActiveAt.TryGetValue(device.Id, out var savedAt) ? savedAt : device.CreatedAt;
                    if (now - lastSaved >= LastActiveFlushInterval)
                        SaveLocked();
                    return new PairedDeviceView(updated.Id, updated.Label, updated.Kind, updated.CreatedAt, updated.LastActiveAt);
                }
            }
        }
        return null;
    }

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

        if (node is not JsonObject obj || (string?)obj["format"] != FormatId)
            throw new NodeSettingsException($"{_filePath} must have \"format\": \"{FormatId}\".");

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

        int? httpPort = null;
        if (obj["httpGatewayPort"] is { } httpPortNode && httpPortNode.GetValueKind() != JsonValueKind.Null)
        {
            if (httpPortNode.GetValueKind() == JsonValueKind.Number && httpPortNode.AsValue().TryGetValue<int>(out var hp))
            {
                NetworkSettings.ValidatePort(hp, $"{_filePath}: httpGatewayPort");
                httpPort = hp;
            }
            else
            {
                throw new NodeSettingsException($"{_filePath}: httpGatewayPort must be an integer.");
            }
        }

        var devices = new List<PairedDeviceRecord>();
        if (obj["devices"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject d) continue;
                var id = (string?)d["id"];
                var label = (string?)d["label"];
                var kind = (string?)d["kind"] ?? "browser";
                var tokenSha = (string?)d["tokenSha256"];
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(label) || string.IsNullOrWhiteSpace(tokenSha)) continue;
                var created = DateTime.TryParse((string?)d["createdAt"], null, System.Globalization.DateTimeStyles.RoundtripKind, out var c)
                    ? c : DateTime.UtcNow;
                var active = DateTime.TryParse((string?)d["lastActiveAt"], null, System.Globalization.DateTimeStyles.RoundtripKind, out var a)
                    ? a : created;
                devices.Add(new PairedDeviceRecord(id, label, kind, tokenSha, created, active));
            }
        }

        return new StateData(computerName.Trim(), port, devices, httpPort);
    }

    void SaveLocked()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
        var devicesArr = new JsonArray();
        foreach (var d in _data.Devices)
        {
            devicesArr.Add(new JsonObject
            {
                ["id"] = d.Id,
                ["label"] = d.Label,
                ["kind"] = d.Kind,
                ["tokenSha256"] = d.TokenSha256,
                ["createdAt"] = d.CreatedAt.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
                ["lastActiveAt"] = d.LastActiveAt.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"),
            });
        }
        var root = new JsonObject
        {
            ["format"] = FormatId,
            ["computerName"] = _data.ComputerName,
            ["gatewayPort"] = _data.GatewayPort,
            ["devices"] = devicesArr,
        };
        if (_data.HttpGatewayPort is { } httpPort)
            root["httpGatewayPort"] = httpPort;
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

            // Process has exited; finish draining pipes with a short bounded wait.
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

        // Try randomized candidates in the unprivileged non-ephemeral range first.
        var span = PreferredRangeEnd - PreferredRangeStart + 1;
        for (var i = 0; i < 64; i++)
        {
            var candidate = PreferredRangeStart + RandomNumberGenerator.GetInt32(span);
            if (candidate is 80 or 443 || IsExcluded(candidate, excluded)) continue;
            if (probe(bindAddress, candidate)) return candidate;
        }

        // Deterministic sweep fallback within the same unprivileged non-ephemeral band.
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

    /// <summary>
    /// Returns ordered reachable host addresses suitable for pairing QR codes and links.
    /// Physical LAN IPv4 (Ethernet ahead of Wi-Fi) is preferred first, then Tailscale, then other routable addresses.
    /// Virtual/VM/container/VPN/NAT-only adapter addresses are excluded when any non-virtual address exists,
    /// and IPv6 addresses are omitted whenever at least one IPv4 address exists (retained in GetLocalAddresses for TLS SANs).
    /// </summary>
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

    /// <summary>Describes the physical LAN medium for UI address labels ("Ethernet", "Wi-Fi", or "Home network").</summary>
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
        var reachable = GetReachableAddresses();
        return reachable.FirstOrDefault(c => c.Kind == "tailscale" && c.Address.AddressFamily == AddressFamily.InterNetwork)?.Address
            ?? reachable.FirstOrDefault(c => c.Kind == "tailscale")?.Address;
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

    /// <summary>
    /// Resolves the host's stable RFC 6762 mDNS <c>&lt;host&gt;.local</c> hostname for LAN pairing URLs
    /// and TLS SANs, preferring macOS Bonjour <c>LocalHostName</c> when available.
    /// </summary>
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

    /// <summary>
    /// Validates and canonicalizes a raw machine host name to a lowercase <c>&lt;label&gt;.local</c> mDNS hostname,
    /// returning null for loopback, IP literals, or invalid DNS labels.
    /// </summary>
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

    public static bool IsTailscaleAddress(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork && b.Length == 4)
            return b[0] == 100 && b[1] >= 64 && b[1] <= 127;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6 && b.Length == 16)
            return b[0] == 0xfd && b[1] == 0x7a && b[2] == 0x11 && b[3] == 0x5c && b[4] == 0xa1 && b[5] == 0xe0;
        return false;
    }

    static bool IsVirtualOrNatOnly(IPAddress ip, string name, string description, NetworkInterfaceType interfaceType)
    {
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            // QEMU / SLIRP / VirtualBox default NAT-only /24 range.
            if (b.Length == 4 && b[0] == 10 && b[1] == 0 && b[2] == 2)
                return true;
        }

        if (interfaceType == NetworkInterfaceType.Loopback)
            return true;

        var combined = $"{name} {description}".ToLowerInvariant();
        // Never penalize Tailscale even when its interface is reported as Tunnel/tun/wintun.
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
