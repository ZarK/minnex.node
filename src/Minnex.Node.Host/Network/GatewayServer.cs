using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Packs;
using Minnex.Node.Host.Pool;
using Minnex.Node.Host.Updates;
using Minnex.Node.Runtime;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Security;

namespace Minnex.Node.Host.Network;

/// <summary>Structured exception thrown on zero-trust gateway policy, bind, or interface errors.</summary>
public sealed class GatewayPolicyException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>Factual bound TCP socket endpoint reported from Kestrel <see cref="IServerAddressesFeature"/>.</summary>
public sealed record BoundEndpointView(
    string Address,
    int Port,
    string Family,
    string InterfaceKind);

/// <summary>
/// Manages the single shared HTTPS (TLS 1.3) network gateway for Minnex.Node under NIST SP 800-207 zero-trust rules.
/// Listener lifetime and Node residency are strictly derived from <see cref="ZeroTrustPolicy.ShouldRunHttpsListener"/>.
/// Plaintext HTTP is retired; pairing secrets never appear in query strings; <c>tailscaleOnly</c> verifies active
/// Tailscale interfaces before bind and monitors interface loss; policy mutations and listener rebinds are transactional.
/// </summary>
public sealed class NetworkGatewayService : IAsyncDisposable
{
    readonly NodePaths _paths;
    readonly TimeProvider _time;
    readonly GatewayTlsManager _tlsManager;
    readonly GatewayProxy _proxy;
    readonly OnDemandMdnsAdvertiser _mdns;
    readonly Func<IReadOnlyList<NodeDevice>> _devices;
    readonly Func<IReadOnlyList<GatewayPortSelector.PortRange>>? _excludedRanges;
    readonly Func<IReadOnlyList<NetworkInterfaceAddress>> _activeInterfaces;
    readonly Func<string?> _localMdnsHost;
    readonly GatewayRateLimitOptions _rateLimits;
    readonly Func<bool, SslProtocols?, (string? TlsProtocol, string? TlsKeyExchangeGroup, bool PostQuantumTlsActive)> _tlsInfoResolver;
    readonly Action<NodeSettings, string> _saveSettings;
    readonly WorkAdmissionTracker _workTracker;
    readonly NodeDrain? _drain;
    readonly SecurityCancellationHub _cancellationHub;
    readonly bool _ownsCancellationHub;
    readonly TimeSpan _tailscaleWatchdogInterval;
    readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    readonly Dictionary<string, long> _shareGenerationFloors = new(StringComparer.Ordinal);
    readonly Dictionary<string, long> _peerGenerationFloors = new(StringComparer.Ordinal);

    NodeSettings _settings;
    WebApplication? _gatewayApp;
    GatewayTlsMaterial? _tls;
    PartitionedRateLimiter<string>? _deviceRateLimiter;
    PartitionedRateLimiter<string>? _computeRateLimiter;
    PartitionedRateLimiter<string>? _ipRateLimiter;
    int? _listeningPort;
    string? _listeningBindAddress;
    string? _localMdnsHostName;
    string? _gatewayUrl;
    string? _lastError;
    BoundEndpointView[] _boundEndpoints = [];
    SslProtocols? _lastObservedTlsProtocol;
    ComputePoolManager? _pool;
    PackStore? _packs;
    NodeUpdateService? _updates;
    Timer? _tailscaleWatchdog;
    bool _networkChangeSubscribed;
    bool _disposed;

    public NetworkGatewayService(
        NodePaths paths,
        NodeSettings settings,
        TimeProvider? time = null,
        Func<IReadOnlyList<NodeDevice>>? devices = null,
        ITailscaleCertProvider? tailscale = null,
        Action<byte[]>? mdnsPacketSink = null,
        Func<string>? defaultComputerName = null,
        Func<IReadOnlyList<GatewayPortSelector.PortRange>>? excludedRanges = null,
        Func<string, CancellationToken, Task<bool>>? startAppOnDemand = null,
        Func<IPAddress?>? tailscaleAddress = null,
        GatewayRateLimitOptions? rateLimits = null,
        Func<string?>? localMdnsHost = null,
        Func<bool, SslProtocols?, (string? TlsProtocol, string? TlsKeyExchangeGroup, bool PostQuantumTlsActive)>? tlsInfoResolver = null,
        WorkAdmissionTracker? workTracker = null,
        NodeDrain? drain = null,
        SecurityCancellationHub? cancellationHub = null,
        Func<IReadOnlyList<NetworkInterfaceAddress>>? activeInterfaces = null,
        Action<NodeSettings, string>? saveSettings = null,
        TimeSpan? tailscaleWatchdogInterval = null)
    {
        _paths = paths;
        _settings = settings;
        _time = time ?? TimeProvider.System;
        _devices = devices ?? (() => NodeDevices.Current);
        _excludedRanges = excludedRanges;
        if (activeInterfaces is not null)
        {
            _activeInterfaces = activeInterfaces;
        }
        else if (tailscaleAddress is not null)
        {
            _activeInterfaces = () =>
            {
                var ts = tailscaleAddress();
                return ts is null ? [] : [new NetworkInterfaceAddress(ts.ToString(), "tailscale")];
            };
        }
        else
        {
            _activeInterfaces = HostAddresses.CollectActiveInterfaces;
        }
        _localMdnsHost = localMdnsHost ?? HostAddresses.ResolveLocalMdnsHost;
        _rateLimits = rateLimits ?? GatewayRateLimitOptions.Default;
        _tlsInfoResolver = tlsInfoResolver ?? ((listening, observed) => TlsDefaults.DescribeGatewayTls(listening, observed));
        _workTracker = workTracker ?? new WorkAdmissionTracker(_time);
        _drain = drain;
        _ownsCancellationHub = cancellationHub is null;
        _cancellationHub = cancellationHub ?? new SecurityCancellationHub();
        _saveSettings = saveSettings ?? ((s, dir) => s.Save(dir, _workTracker));
        _tailscaleWatchdogInterval = tailscaleWatchdogInterval ?? TimeSpan.FromSeconds(10);

        StateStore = new NetworkStateStore(paths.State, _time, defaultComputerName, _workTracker);
        _tlsManager = new GatewayTlsManager(paths.State, _time, tailscale);
        _proxy = new GatewayProxy(paths.Apps, startAppOnDemand);
        _mdns = new OnDemandMdnsAdvertiser(mdnsPacketSink);
        Pairing = new PairingManager(
            StateStore,
            _time,
            onWindowOpened: _ => StartMdnsIfListening(),
            onWindowClosed: () => _mdns.Stop());
        RecordGenerationFloorsLocked(CurrentPolicy);
    }

    public NetworkStateStore StateStore { get; }
    public PairingManager Pairing { get; }
    public OnDemandMdnsAdvertiser Mdns => _mdns;
    public SecurityCancellationHub CancellationHub => _cancellationHub;
    public WorkAdmissionTracker WorkTracker => _workTracker;

    public SecurityPolicy CurrentPolicy
    {
        get { lock (_settings.Gate) return _settings.SecurityPolicy; }
    }

    public bool KeepsResident => ZeroTrustPolicy.KeepsNodeResidentForNetwork(CurrentPolicy);
    public bool IsListening => _gatewayApp is not null;
    public int? ListeningPort => _listeningPort;
    public string? GatewayUrl => _gatewayUrl;
    public string? LastError => _lastError;
    public IReadOnlyList<BoundEndpointView> BoundEndpoints => _boundEndpoints;
    public string TlsMode => _tls?.Mode ?? "inactive";
    public bool TrustedByDefault => _tls?.TrustedByDefault ?? false;
    public string? ServerCertSha256 => _tls?.ServerCertSha256;
    public NodeSettings CurrentSettings => _settings;

    public void AttachComputePool(ComputePoolManager pool) => _pool = pool;
    public void AttachPackStore(PackStore packs) => _packs = packs;
    public void AttachUpdateService(NodeUpdateService updates) => _updates = updates;

    public async Task<bool> SetTrayEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct);
        try
        {
            lock (_settings.Gate)
            {
                var previous = _settings.TrayEnabled;
                _settings.TrayEnabled = enabled;
                try
                {
                    _saveSettings(_settings, _paths.Data);
                }
                catch
                {
                    _settings.TrayEnabled = previous;
                    throw;
                }
                return _settings.TrayEnabled;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>Starts the HTTPS gateway strictly iff <see cref="ZeroTrustPolicy.ShouldRunHttpsListener"/> is true.</summary>
    public async Task StartIfEnabledAsync(CancellationToken ct = default)
    {
        var policy = CurrentPolicy;
        if (!ZeroTrustPolicy.ShouldRunHttpsListener(policy)) return;

        await _lifecycleGate.WaitAsync(ct);
        try
        {
            policy = CurrentPolicy;
            if (!ZeroTrustPolicy.ShouldRunHttpsListener(policy) || _gatewayApp is not null)
                return;

            var bindRes = ZeroTrustPolicy.ResolveBindAddress(policy.Transport, _activeInterfaces());
            if (!bindRes.Ok || bindRes.BoundAddress is null)
            {
                _lastError = bindRes.Code ?? "bind_failed";
                return;
            }

            var started = await StartListenerOnlyLockedAsync(policy, IPAddress.Parse(bindRes.BoundAddress), ct);
            try
            {
                var updatedPolicy = policy.Transport.Port == started.Port
                    ? policy
                    : policy with { Transport = policy.Transport with { Port = started.Port } };
                StateStore.CommitGatewayState(gatewayPort: started.Port);
                if (!ReferenceEquals(updatedPolicy, policy))
                {
                    lock (_settings.Gate) _settings.SecurityPolicy = updatedPolicy;
                    _saveSettings(_settings, _paths.Data);
                }
                InstallStartedListenerLocked(started, updatedPolicy);
            }
            catch
            {
                await DisposeStartedListenerAsync(started);
                throw;
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// Replaces the host's <c>minnex.security-policy/1</c> transactionally (Spec §9.4), enforcing
    /// optimistic concurrency control against <see cref="CurrentPolicy"/> (<c>409 policy_version_conflict</c>),
    /// pre-flight validation, invite closure, active-stream cancellation, derived listener lifecycle,
    /// single atomic commit, and restriction fail-closed safety.
    /// </summary>
    public async Task<SecurityPolicy> UpdatePolicyAsync(
        SecurityPolicy requestedPolicy,
        string? computerName = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(requestedPolicy);
        requestedPolicy.Validate();
        await _lifecycleGate.WaitAsync(ct);
        try
        {
            var currentVersion = CurrentPolicy.PolicyVersion;
            if (requestedPolicy.PolicyVersion != currentVersion)
            {
                throw new GatewayPolicyException(
                    409,
                    "policy_version_conflict",
                    $"Stale security policy version {requestedPolicy.PolicyVersion}; current policyVersion is {currentVersion}.");
            }
            return await ApplyPolicyTransactionLockedAsync(requestedPolicy, computerName, ct);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// Atomically merges a scoped partial policy patch onto <see cref="CurrentPolicy"/> under <c>_lifecycleGate</c>
    /// via <see cref="ZeroTrustPolicy.ApplyPatch"/> and executes the full zero-trust policy transaction
    /// (invite closures, active-stream cancellation, derived HTTPS listener start/stop, fail-closed restriction safety,
    /// and monotonic <c>PolicyVersion</c>).
    /// </summary>
    public async Task<SecurityPolicy> PatchPolicyAsync(
        JsonObject patchBody,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(patchBody);
        await _lifecycleGate.WaitAsync(ct);
        try
        {
            var current = CurrentPolicy;
            RecordGenerationFloorsLocked(current);
            var merged = ZeroTrustPolicy.ApplyPatch(current, patchBody, _shareGenerationFloors, _peerGenerationFloors);
            string? computerName = null;
            if (patchBody.TryGetPropertyValue("computerName", out var cnNode)
                && cnNode is not null
                && cnNode.GetValueKind() != JsonValueKind.Null)
            {
                computerName = NetworkStateStore.ValidateComputerName(cnNode.GetValue<string>());
            }
            return await ApplyPolicyTransactionLockedAsync(merged, computerName, ct);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// Atomically enables <c>sendCompute</c> and records or rotates the conservative default outbound peer privacy
    /// policy (<c>photos</c> + <c>media_vision</c>) under <c>_lifecycleGate</c>, advancing <c>PeerGeneration</c>
    /// monotonically on every pairing or re-pairing without touching sibling app shares or capabilities.
    /// </summary>
    public async Task<SecurityPolicy> RecordPairedOutboundPeerAsync(
        string peerId,
        string label,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(peerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        await _lifecycleGate.WaitAsync(ct);
        try
        {
            var current = CurrentPolicy;
            RecordGenerationFloorsLocked(current);
            var prevGen = current.OutboundPeers.TryGetValue(peerId, out var prevPeer)
                ? prevPeer.PeerGeneration
                : (_peerGenerationFloors.TryGetValue(peerId, out var floor) ? floor : 0);
            if (prevGen >= ZeroTrustPolicy.MaxPolicyGeneration)
                throw new GatewayPolicyException(400, "invalid_policy", $"peerGeneration overflow on outboundPeer '{peerId}'.");

            var peerPatch = new JsonObject
            {
                ["capabilities"] = new JsonObject
                {
                    ["sendCompute"] = new JsonObject { ["enabled"] = true },
                },
                ["outboundPeers"] = new JsonObject
                {
                    [peerId] = new JsonObject
                    {
                        ["peerId"] = peerId,
                        ["label"] = label,
                        ["enabled"] = true,
                        ["allowedApps"] = new JsonArray("photos"),
                        ["allowedDataCategories"] = new JsonArray(DataCategories.MediaVision),
                        ["peerGeneration"] = prevGen + 1,
                    },
                },
            };
            var merged = ZeroTrustPolicy.ApplyPatch(current, peerPatch, _shareGenerationFloors, _peerGenerationFloors);
            return await ApplyPolicyTransactionLockedAsync(merged, computerName: null, ct);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>Legacy/convenience settings update mapped onto the transactional zero-trust policy engine.</summary>
    public async Task<NetworkStatusView> UpdateSettingsAsync(NetworkSettingsUpdate update, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (update.RequireHttps == false)
            throw new GatewayPolicyException(400, "https_required", "Plaintext HTTP is retired; requireHttps must be true.");

        await _lifecycleGate.WaitAsync(ct);
        try
        {
            var current = CurrentPolicy;
            var nextTransport = new SecurityTransportPolicy(
                RequireHttps: true,
                TailscaleEnabled: update.TailscaleEnabled ?? current.Transport.TailscaleEnabled,
                TailscaleOnly: update.TailscaleOnly ?? current.Transport.TailscaleOnly,
                BindAddress: update.ClearBindAddress ? null : (update.BindAddress ?? current.Transport.BindAddress),
                Port: update.ClearPort ? null : (update.Port ?? current.Transport.Port),
                TlsCertPath: update.ClearTls ? null : (update.TlsCertPath ?? current.Transport.TlsCertPath),
                TlsKeyPath: update.ClearTls ? null : (update.TlsKeyPath ?? current.Transport.TlsKeyPath));

            var nextCaps = current.Capabilities;

            if (update.SendComputeEnabled is { } scEnabled)
            {
                nextCaps = nextCaps with { SendCompute = nextCaps.SendCompute with { Enabled = scEnabled } };
            }

            if (update.RemoteCompute is { } rc)
            {
                var apps = nextCaps.AcceptCompute.AllowedApps;
                var cats = nextCaps.AcceptCompute.AllowedDataCategories;
                if (rc && !apps.IsWildcard && apps.Values.Count == 0)
                    apps = ScopeAllowList.Of(["photos"]);
                if (rc && !cats.IsWildcard && cats.Values.Count == 0)
                    cats = ScopeAllowList.Of([DataCategories.MediaVision]);
                nextCaps = nextCaps with { AcceptCompute = new AcceptComputeCapability(rc, apps, cats) };
            }

            if (update.AllowRemoteAdmin is { } adminEnabled)
            {
                nextCaps = nextCaps with { AllowRemoteAdmin = new AllowRemoteAdminCapability(adminEnabled) };
            }

            if (update.ShareApps is { Count: > 0 } shareUpdates)
            {
                var shares = new Dictionary<string, ShareAppEntry>(nextCaps.ShareApps, StringComparer.Ordinal);
                foreach (var (key, entry) in shareUpdates)
                    shares[key] = entry;
                nextCaps = nextCaps with { ShareApps = shares };
            }

            // Explicitly disabling network sharing turns off ALL inbound capabilities (Finding 1).
            // Conversely, passing enabled: true alone NEVER implicitly enables unshared apps or compute!
            if (update.Enabled == false)
            {
                var disabledShares = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal);
                foreach (var (key, entry) in nextCaps.ShareApps)
                    disabledShares[key] = entry.Enabled ? entry with { Enabled = false, ShareGeneration = entry.ShareGeneration + 1 } : entry;
                nextCaps = nextCaps with
                {
                    AcceptCompute = nextCaps.AcceptCompute with { Enabled = false },
                    ShareApps = disabledShares,
                    AllowRemoteAdmin = new AllowRemoteAdminCapability(false),
                };
            }

            var nextPolicy = current with
            {
                Capabilities = nextCaps,
                Transport = nextTransport,
            };

            await ApplyPolicyTransactionLockedAsync(nextPolicy, update.ComputerName, ct);
            return GetStatus();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task<PairSessionResponse> OpenPairingWindowAsync(
        TimeSpan? duration = null,
        bool enableRemoteCompute = false,
        string usageMode = InviteUsageModes.SingleUse,
        IReadOnlyList<ApprovedGrantTemplate>? approvedGrants = null,
        string? landingApp = null,
        string? libraryId = null,
        CancellationToken ct = default)
    {
        if (!InviteUsageModes.IsValid(usageMode))
            throw new GatewayPolicyException(400, "invalid_input", $"usageMode must be '{InviteUsageModes.SingleUse}' or '{InviteUsageModes.MultiDeviceWindow}'.");

        await _lifecycleGate.WaitAsync(ct);
        try
        {
            var policy = CurrentPolicy;

            // If caller explicitly asked enableRemoteCompute, transition acceptCompute transactionally first.
            if (enableRemoteCompute && !policy.Capabilities.AcceptCompute.Enabled)
            {
                var apps = policy.Capabilities.AcceptCompute.AllowedApps;
                var cats = policy.Capabilities.AcceptCompute.AllowedDataCategories;
                if (!apps.IsWildcard && apps.Values.Count == 0) apps = ScopeAllowList.Of(["photos"]);
                if (!cats.IsWildcard && cats.Values.Count == 0) cats = ScopeAllowList.Of([DataCategories.MediaVision]);
                var nextPolicy = policy with
                {
                    Capabilities = policy.Capabilities with
                    {
                        AcceptCompute = new AcceptComputeCapability(true, apps, cats),
                    },
                };
                policy = await ApplyPolicyTransactionLockedAsync(nextPolicy, computerName: null, ct);
            }

            // Resolve and strictly validate approvedGrants against the live host policy.
            var resolvedGrants = ResolveAndValidateInviteGrants(policy, approvedGrants, enableRemoteCompute, landingApp, libraryId);

            // Ensure listener is active (strictly derived from policy).
            if (!ZeroTrustPolicy.ShouldRunHttpsListener(policy))
            {
                throw new GatewayPolicyException(
                    403,
                    "capability_disabled",
                    "Enable an app share, inbound compute, or remote administration before creating an invite.");
            }

            if (_gatewayApp is null)
            {
                policy = await ApplyPolicyTransactionLockedAsync(policy, computerName: null, ct);
            }

            var effectiveLandingApp = DetermineInviteLandingApp(landingApp, resolvedGrants);
            var window = Pairing.OpenWindow(duration, usageMode, resolvedGrants, effectiveLandingApp);
            return BuildPairSessionResponse(window);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public PairSessionResponse? GetActivePairingSession(string? inviteId = null)
    {
        if (_gatewayUrl is null) return null;
        var window = Pairing.GetActiveWindow(inviteId);
        return window is null ? null : BuildPairSessionResponse(window);
    }

    public IReadOnlyList<PairSessionResponse> GetActivePairingSessions()
    {
        if (_gatewayUrl is null) return [];
        return Pairing.ListActiveWindows().Select(BuildPairSessionResponse).ToArray();
    }

    /// <summary>Revokes a paired device and immediately cancels all linked gateway streams and compute slots.</summary>
    public bool RevokeDevice(string deviceId)
    {
        var removed = StateStore.RevokeDevice(deviceId);
        if (removed)
            _cancellationHub.CancelAndRotateDevice(deviceId);
        return removed;
    }

    /// <summary>Revokes one specific grant from a paired device and cancels all linked streams/jobs.</summary>
    public (bool DeviceFound, bool GrantRemoved, PairedDeviceView? Updated) RevokeDeviceGrant(string deviceId, string grantId)
    {
        var result = StateStore.RevokeGrant(deviceId, grantId);
        if (result.GrantRemoved)
        {
            _cancellationHub.CancelAndRotateGrant(grantId);
            _cancellationHub.CancelAndRotateDevice(deviceId);
        }
        return result;
    }

    /// <summary>Explicitly confirms a legacy device's grants and rotates its generation.</summary>
    public PairedDeviceView? ConfirmLegacyDevice(string deviceId, IReadOnlyList<ApprovedGrantTemplate> approvedGrants)
    {
        var updated = StateStore.ConfirmDeviceGrants(deviceId, approvedGrants);
        if (updated is not null)
            _cancellationHub.CancelAndRotateDevice(deviceId);
        return updated;
    }

    /// <summary>
    /// Checks whether the bound Tailscale IP is still present on active OS interfaces when <c>tailscaleOnly</c> is enabled.
    /// If lost, immediately stops the listener (and closes invites/streams), rebinding only if another active Tailscale IP
    /// exists; otherwise stays stopped (<c>listening: false</c>, <c>lastError: "tailscale_interface_unavailable"</c>) and
    /// NEVER widens to <c>0.0.0.0</c>.
    /// </summary>
    internal async Task CheckTailscaleBindingNowAsync(CancellationToken ct = default)
    {
        if (_disposed) return;
        await _lifecycleGate.WaitAsync(ct);
        try
        {
            if (_disposed) return;
            var policy = CurrentPolicy;
            if (!policy.Transport.TailscaleOnly || !ZeroTrustPolicy.ShouldRunHttpsListener(policy))
                return;

            var interfaces = _activeInterfaces();
            if (_gatewayApp is not null && !string.IsNullOrEmpty(_listeningBindAddress)
                && IPAddress.TryParse(_listeningBindAddress, out var boundIp))
            {
                var stillPresent = interfaces.Any(i => IPAddress.TryParse(i.Address, out var ip) && ip.Equals(boundIp));
                if (stillPresent)
                    return;

                // Bound Tailscale IP disappeared: fail closed immediately!
                Pairing.CloseWindow();
                _cancellationHub.CancelAllInboundGateway();
                await StopGatewayLockedAsync();
            }

            // Attempt rebind strictly to a new active Tailscale IP if available; otherwise remain stopped.
            var bindRes = ZeroTrustPolicy.ResolveBindAddress(policy.Transport, interfaces);
            if (!bindRes.Ok || bindRes.BoundAddress is null)
            {
                _lastError = bindRes.Code ?? "tailscale_interface_unavailable";
                return;
            }

            try
            {
                var started = await StartListenerOnlyLockedAsync(policy, IPAddress.Parse(bindRes.BoundAddress), ct);
                InstallStartedListenerLocked(started, policy);
                _lastError = null;
            }
            catch
            {
                _lastError = "tailscale_interface_unavailable";
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    async Task<SecurityPolicy> ApplyPolicyTransactionLockedAsync(
        SecurityPolicy requestedPolicy,
        string? computerName,
        CancellationToken ct)
    {
        // Step 1: Full pre-flight validation BEFORE touching running listeners or disk (Finding 11).
        requestedPolicy.Validate();
        if (computerName is not null)
            NetworkStateStore.ValidateComputerName(computerName);
        if (requestedPolicy.Transport.TlsCertPath is not null
            && (!Path.IsPathFullyQualified(requestedPolicy.Transport.TlsCertPath)
                || !Path.IsPathFullyQualified(requestedPolicy.Transport.TlsKeyPath!)))
        {
            throw new NodeSettingsException("tlsCertPath and tlsKeyPath must be absolute paths.");
        }

        var previousPolicy = CurrentPolicy;
        RecordGenerationFloorsLocked(previousPolicy);
        var nextPolicy = ZeroTrustPolicy.NormalizeGenerations(
            previousPolicy,
            requestedPolicy,
            _shareGenerationFloors,
            _peerGenerationFloors);
        var isRestriction = ZeroTrustPolicy.IsRestrictionTransition(previousPolicy, nextPolicy);
        var shouldRun = ZeroTrustPolicy.ShouldRunHttpsListener(nextPolicy);

        BindResolutionResult? bindRes = null;
        if (shouldRun)
        {
            bindRes = ZeroTrustPolicy.ResolveBindAddress(nextPolicy.Transport, _activeInterfaces());
            if (!bindRes.Ok || bindRes.BoundAddress is null)
            {
                // Finding 11 restriction safety (TB-006): when owner requests a restriction (e.g. 0.0.0.0 -> tailscaleOnly)
                // and the stricter interface is unavailable, STOP the broader previous listener and NEVER restart it!
                if (isRestriction && bindRes.Status == 503)
                {
                    Pairing.CloseWindow();
                    _cancellationHub.CancelAllInboundGateway();
                    await StopGatewayLockedAsync();
                    _lastError = bindRes.Code ?? "tailscale_interface_unavailable";
                    lock (_settings.Gate) _settings.SecurityPolicy = nextPolicy;
                    RecordGenerationFloorsLocked(nextPolicy);
                    try { _saveSettings(_settings, _paths.Data); } catch { /* live state stays fail-closed */ }
                }
                throw new GatewayPolicyException(
                    bindRes.Status,
                    bindRes.Code ?? "bind_failed",
                    bindRes.Message ?? "Could not resolve a valid bind address.");
            }
        }

        // Step 2: If derived listener should be OFF, publish restricted policy BEFORE canceling tokens/streams
        // so zero concurrent requests can read previousPolicy and bind to post-rotation tokens (Finding #3 / #4)!
        if (!shouldRun)
        {
            lock (_settings.Gate) _settings.SecurityPolicy = nextPolicy;
            RecordGenerationFloorsLocked(nextPolicy);
            ApplyCapabilityRevocationSideEffects(previousPolicy, nextPolicy, nextShouldRun: false);
            Pairing.CloseWindow();
            _cancellationHub.CancelAllInboundGateway();
            await StopGatewayLockedAsync();
            try
            {
                if (computerName is not null)
                    StateStore.CommitGatewayState(computerName: computerName);
                _saveSettings(_settings, _paths.Data);
                _lastError = null;
                return nextPolicy;
            }
            catch
            {
                // Even if save fails on a restriction to OFF, keep nextPolicy active and listener stopped!
                _lastError = "settings_save_failed";
                throw;
            }
        }

        // Step 3: Listener should be ON. Check if a bind/rebind is required.
        var targetBindIp = IPAddress.Parse(bindRes!.BoundAddress!);
        var targetPort = nextPolicy.Transport.Port ?? StateStore.GatewayPort;
        var needsRestart = _gatewayApp is null
            || !string.Equals(targetBindIp.ToString(), _listeningBindAddress, StringComparison.OrdinalIgnoreCase)
            || (targetPort is { } tp && tp != _listeningPort)
            || !string.Equals(nextPolicy.Transport.TlsCertPath, previousPolicy.Transport.TlsCertPath, StringComparison.Ordinal)
            || !string.Equals(nextPolicy.Transport.TlsKeyPath, previousPolicy.Transport.TlsKeyPath, StringComparison.Ordinal)
            || nextPolicy.Transport.TailscaleEnabled != previousPolicy.Transport.TailscaleEnabled
            || nextPolicy.Transport.TailscaleOnly != previousPolicy.Transport.TailscaleOnly;

        if (!needsRestart)
        {
            // Publish nextPolicy BEFORE rotating/canceling tokens so no concurrent stream can see previousPolicy
            // and bind to the new uncanceled generation token (QUBE Finding #3)!
            lock (_settings.Gate) _settings.SecurityPolicy = nextPolicy;
            ApplyCapabilityRevocationSideEffects(previousPolicy, nextPolicy, nextShouldRun: true);
            try
            {
                if (computerName is not null)
                    StateStore.CommitGatewayState(computerName: computerName);
                _saveSettings(_settings, _paths.Data);
                RecordGenerationFloorsLocked(nextPolicy);
                _lastError = null;
                UpdateTailscaleMonitorLocked(nextPolicy);
                return nextPolicy;
            }
            catch
            {
                // Finding 11 / QUBE Finding #4 fail-closed restriction safety: NEVER revert to broader previousPolicy
                // when saveSettings fails during a restriction (e.g. disabling a share or tightening privacy)!
                if (isRestriction)
                {
                    RecordGenerationFloorsLocked(nextPolicy);
                    _lastError = "settings_save_failed";
                }
                else
                {
                    lock (_settings.Gate) _settings.SecurityPolicy = previousPolicy;
                }
                throw;
            }
        }

        // Restart / rebind path: publish restricted policy first so no request slips in during teardown.
        if (isRestriction)
            lock (_settings.Gate) _settings.SecurityPolicy = nextPolicy;
        ApplyCapabilityRevocationSideEffects(previousPolicy, nextPolicy, nextShouldRun: true);

        var hadPreviousListener = _gatewayApp is not null;
        var previousBindIp = _listeningBindAddress is not null && IPAddress.TryParse(_listeningBindAddress, out var prevIp)
            ? prevIp
            : null;
        var previousPort = _listeningPort;

        // Stop previous listener when rebinding (prevents port conflicts and guarantees restriction immediately stops broader sockets).
        if (hadPreviousListener)
            await StopGatewayLockedAsync();

        StartedListener? started = null;
        try
        {
            // Zero early disk writes inside StartListenerOnlyLockedAsync!
            started = await StartListenerOnlyLockedAsync(nextPolicy, targetBindIp, ct);

            var committedPolicy = nextPolicy.Transport.Port == started.Port
                ? nextPolicy
                : nextPolicy with { Transport = nextPolicy.Transport with { Port = started.Port } };

            // Single atomic commit of network-state.json + settings.json!
            StateStore.CommitGatewayState(computerName: computerName, gatewayPort: started.Port);
            lock (_settings.Gate) _settings.SecurityPolicy = committedPolicy;
            _saveSettings(_settings, _paths.Data);
            RecordGenerationFloorsLocked(committedPolicy);

            InstallStartedListenerLocked(started, committedPolicy);
            _lastError = null;
            return committedPolicy;
        }
        catch (Exception ex)
        {
            // Dispose newly bound listener immediately so zero orphan sockets survive!
            if (started is not null)
                await DisposeStartedListenerAsync(started);

            _lastError = ex is GatewayPolicyException gpe
                ? gpe.Code
                : ex is IOException
                    ? "settings_save_failed"
                    : "rebind_failed";

            if (isRestriction)
            {
                // Finding 11 restriction safety: NEVER restart the broader previous listener or revert to previousPolicy!
                // Keep restricted policy active and networking stopped (listening: false) with factual error.
                lock (_settings.Gate) _settings.SecurityPolicy = nextPolicy;
                RecordGenerationFloorsLocked(nextPolicy);
                throw;
            }

            // Non-restriction failure: restore previous in-memory policy and attempt to restore prior listener only if it was active.
            lock (_settings.Gate) _settings.SecurityPolicy = previousPolicy;
            if (hadPreviousListener && previousBindIp is not null && ZeroTrustPolicy.ShouldRunHttpsListener(previousPolicy))
            {
                try
                {
                    var restorePolicy = previousPort is { } pp
                        ? previousPolicy with { Transport = previousPolicy.Transport with { Port = pp } }
                        : previousPolicy;
                    var restored = await StartListenerOnlyLockedAsync(restorePolicy, previousBindIp, CancellationToken.None);
                    InstallStartedListenerLocked(restored, previousPolicy);
                }
                catch
                {
                    // Stay listening: false cleanly so live sockets and status never diverge.
                }
            }
            throw;
        }
    }

    void ApplyCapabilityRevocationSideEffects(SecurityPolicy previous, SecurityPolicy next, bool nextShouldRun)
    {
        // Close invites and cancel active streams for disabled or narrowed shareApps entries.
        foreach (var (key, prevEntry) in previous.Capabilities.ShareApps)
        {
            var hasNext = next.Capabilities.ShareApps.TryGetValue(key, out var nextEntry);
            var turnedOff = prevEntry.Enabled && (!hasNext || !nextEntry!.Enabled);
            var editsNarrowed = prevEntry.Enabled && hasNext && nextEntry!.Enabled && prevEntry.AllowEdits && !nextEntry.AllowEdits;
            if (turnedOff)
            {
                Pairing.CloseInvitesMatching(inv =>
                    inv.ApprovedGrants is not null && inv.ApprovedGrants.Any(g => ZeroTrustPolicy.GrantMatchesShareKey(g, key)));
                _cancellationHub.CancelAndRotateShare(key);
            }
            else if (editsNarrowed)
            {
                _cancellationHub.CancelAndRotateShare(key);
            }
        }

        // Close compute invites and cancel queued/active inbound compute when acceptCompute turns off or narrows.
        var prevAccept = previous.Capabilities.AcceptCompute;
        var nextAccept = next.Capabilities.AcceptCompute;
        if (prevAccept.Enabled && (!nextAccept.Enabled
            || !prevAccept.AllowedApps.Equals(nextAccept.AllowedApps)
            || !prevAccept.AllowedDataCategories.Equals(nextAccept.AllowedDataCategories)))
        {
            if (!nextAccept.Enabled)
            {
                Pairing.CloseInvitesMatching(inv =>
                    inv.ApprovedGrants is not null && inv.ApprovedGrants.Any(g => g.Type == GrantTypes.ComputeSubmit));
            }
            _cancellationHub.CancelAndRotateAcceptCompute();
        }

        // Close admin invites when allowRemoteAdmin turns off.
        if (previous.Capabilities.AllowRemoteAdmin.Enabled && !next.Capabilities.AllowRemoteAdmin.Enabled)
        {
            Pairing.CloseInvitesMatching(inv =>
                inv.ApprovedGrants is not null && inv.ApprovedGrants.Any(g => g.Type == GrantTypes.AdminUpdate));
        }

        // Cancel outbound peer transfers when sendCompute turns off, localOnlyCategories tightens,
        // or any peer policy is removed, newly added as restricted/disabled, or tightened (QUBE Finding #7).
        var localOnlyAdded = next.Capabilities.SendCompute.LocalOnlyCategories.Any(cat =>
            !previous.Capabilities.SendCompute.LocalOnlyCategories.Contains(cat, StringComparer.Ordinal));
        if ((previous.Capabilities.SendCompute.Enabled && !next.Capabilities.SendCompute.Enabled) || localOnlyAdded)
        {
            _cancellationHub.CancelAllOutboundPeers();
        }
        else
        {
            var allPeerIds = new HashSet<string>(previous.OutboundPeers.Keys, StringComparer.Ordinal);
            foreach (var peerId in next.OutboundPeers.Keys)
                allPeerIds.Add(peerId);

            foreach (var peerId in allPeerIds)
            {
                var hadPrev = previous.OutboundPeers.TryGetValue(peerId, out var prevPeer);
                var hasNext = next.OutboundPeers.TryGetValue(peerId, out var nextPeer);

                if (!hasNext)
                {
                    // Peer policy removed -> cancel in-flight work.
                    _cancellationHub.CancelAndRotateOutboundPeer(peerId);
                }
                else if (!hadPrev)
                {
                    // Peer policy newly introduced (could tighten over conservative default) -> cancel if disabled or carries restrictions.
                    if (!nextPeer!.Enabled
                        || (nextPeer.DeniedDataCategories is { Count: > 0 })
                        || !nextPeer.AllowedApps.Allows("photos")
                        || !nextPeer.AllowedDataCategories.Allows(DataCategories.MediaVision))
                    {
                        _cancellationHub.CancelAndRotateOutboundPeer(peerId);
                    }
                }
                else if (!nextPeer!.Enabled
                    || !prevPeer!.AllowedApps.Equals(nextPeer.AllowedApps)
                    || !prevPeer.AllowedDataCategories.Equals(nextPeer.AllowedDataCategories)
                    || !ZeroTrustPolicy.SameStringSet(prevPeer.DeniedDataCategories, nextPeer.DeniedDataCategories)
                    || nextPeer.PeerGeneration != prevPeer.PeerGeneration)
                {
                    _cancellationHub.CancelAndRotateOutboundPeer(peerId);
                }
            }
        }

        if (!nextShouldRun)
            Pairing.CloseWindow();
    }

    void RecordGenerationFloorsLocked(SecurityPolicy policy)
    {
        foreach (var (key, entry) in policy.Capabilities.ShareApps)
        {
            if (!_shareGenerationFloors.TryGetValue(key, out var prev) || entry.ShareGeneration > prev)
                _shareGenerationFloors[key] = entry.ShareGeneration;
        }
        foreach (var (peerId, peer) in policy.OutboundPeers)
        {
            if (!_peerGenerationFloors.TryGetValue(peerId, out var prev) || peer.PeerGeneration > prev)
                _peerGenerationFloors[peerId] = peer.PeerGeneration;
        }
    }

    static IReadOnlyList<ApprovedGrantTemplate> ResolveAndValidateInviteGrants(
        SecurityPolicy policy,
        IReadOnlyList<ApprovedGrantTemplate>? explicitGrants,
        bool enableRemoteCompute,
        string? landingApp,
        string? libraryId)
    {
        if (explicitGrants is { Count: > 0 })
        {
            foreach (var grant in explicitGrants)
            {
                switch (grant.Type)
                {
                    case GrantTypes.ComputeSubmit:
                        if (!policy.Capabilities.AcceptCompute.Enabled)
                            throw new GatewayPolicyException(403, "capability_disabled", "Inbound compute is disabled on this computer.");
                        break;
                    case GrantTypes.AdminUpdate:
                        if (!policy.Capabilities.AllowRemoteAdmin.Enabled)
                            throw new GatewayPolicyException(403, "admin_remote_disabled", "Remote administration is disabled on this computer.");
                        break;
                    case GrantTypes.AppView:
                    case GrantTypes.AppEdit:
                        if (grant.Target is null)
                            throw new GatewayPolicyException(400, "invalid_input", "App grant requires a target.");
                        if (string.Equals(grant.Target.Kind, "app", StringComparison.Ordinal))
                        {
                            var key = string.IsNullOrEmpty(grant.Target.LibraryId)
                                ? grant.Target.App!
                                : $"{grant.Target.App}:{grant.Target.LibraryId}";
                            if (!policy.Capabilities.ShareApps.TryGetValue(key, out var entry) || !entry.Enabled)
                            {
                                throw new GatewayPolicyException(
                                    403,
                                    string.IsNullOrEmpty(grant.Target.LibraryId) ? "app_sharing_disabled" : "library_sharing_disabled",
                                    $"Sharing is disabled for '{key}'.");
                            }
                            if (grant.Type == GrantTypes.AppEdit && !entry.AllowEdits)
                                throw new GatewayPolicyException(403, "app_edit_disabled", $"Remote edits are disabled for '{key}'.");
                        }
                        else if (string.Equals(grant.Target.Kind, "suite", StringComparison.Ordinal))
                        {
                            var anyShared = policy.Capabilities.ShareApps.Values.Any(e => e.Enabled);
                            if (!anyShared)
                                throw new GatewayPolicyException(403, "app_sharing_disabled", "Enable at least one shared app before creating a suite invite.");
                        }
                        break;
                }
            }
            return explicitGrants;
        }

        if (enableRemoteCompute)
        {
            return
            [
                ApprovedGrantTemplate.ComputeSubmit(
                    policy.Capabilities.AcceptCompute.AllowedApps,
                    policy.Capabilities.AcceptCompute.AllowedDataCategories),
            ];
        }

        if (!string.IsNullOrWhiteSpace(landingApp))
        {
            if (!ZeroTrustPolicy.IsValidAppId(landingApp) || string.Equals(landingApp, "node", StringComparison.Ordinal))
                throw new GatewayPolicyException(400, "invalid_input", $"Unknown app id '{landingApp}'.");
            var key = string.IsNullOrEmpty(libraryId) ? landingApp : $"{landingApp}:{libraryId}";
            if (!policy.Capabilities.ShareApps.TryGetValue(key, out var entry) || !entry.Enabled)
            {
                throw new GatewayPolicyException(
                    403,
                    string.IsNullOrEmpty(libraryId) ? "app_sharing_disabled" : "library_sharing_disabled",
                    $"Sharing is disabled for '{key}'.");
            }
            return [ApprovedGrantTemplate.AppView(landingApp, libraryId)];
        }

        // Narrow default based solely on what is ALREADY enabled in live host policy.
        var enabledShares = policy.Capabilities.ShareApps.Values.Where(e => e.Enabled).ToArray();
        if (enabledShares.Length == 1 && !policy.Capabilities.AcceptCompute.Enabled)
        {
            var only = enabledShares[0];
            return [ApprovedGrantTemplate.AppView(only.App, only.LibraryId)];
        }
        if (policy.Capabilities.AcceptCompute.Enabled && enabledShares.Length == 0)
        {
            return
            [
                ApprovedGrantTemplate.ComputeSubmit(
                    policy.Capabilities.AcceptCompute.AllowedApps,
                    policy.Capabilities.AcceptCompute.AllowedDataCategories),
            ];
        }
        if (enabledShares.Length > 0)
        {
            var list = enabledShares.Select(s => ApprovedGrantTemplate.AppView(s.App, s.LibraryId)).ToList();
            if (policy.Capabilities.AcceptCompute.Enabled)
            {
                list.Add(ApprovedGrantTemplate.ComputeSubmit(
                    policy.Capabilities.AcceptCompute.AllowedApps,
                    policy.Capabilities.AcceptCompute.AllowedDataCategories));
            }
            return list;
        }
        if (policy.Capabilities.AllowRemoteAdmin.Enabled)
        {
            return [ApprovedGrantTemplate.AdminUpdate()];
        }

        throw new GatewayPolicyException(
            403,
            "capability_disabled",
            "Enable an app share, inbound compute, or remote administration before creating an invite.");
    }

    static string? DetermineInviteLandingApp(string? requestedApp, IReadOnlyList<ApprovedGrantTemplate> grants)
    {
        if (!string.IsNullOrWhiteSpace(requestedApp)
            && ZeroTrustPolicy.IsValidAppId(requestedApp)
            && !string.Equals(requestedApp, "node", StringComparison.Ordinal))
        {
            return requestedApp;
        }
        foreach (var g in grants)
        {
            if (g.Type is GrantTypes.AppView or GrantTypes.AppEdit && g.Target is not null)
            {
                if (string.Equals(g.Target.Kind, "app", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(g.Target.App))
                    return g.Target.App;
                if (string.Equals(g.Target.Kind, "suite", StringComparison.Ordinal))
                    return g.Target.GrantedAppsSnapshot?.FirstOrDefault() ?? "photos";
            }
        }
        return null;
    }

    PairSessionResponse BuildPairSessionResponse(PairingManager.ActivePairingWindow window)
    {
        var pairUrl = ZeroTrustPolicy.BuildBrowserPairUrl(_gatewayUrl!, window.LandingApp, window.InviteId, window.Code);
        var addresses = BuildPairingAddressOptions(window.LandingApp, window.InviteId, window.Code);
        var primaryQrSvg = addresses.FirstOrDefault(a => string.Equals(a.PairUrl, pairUrl, StringComparison.Ordinal))?.QrSvg
            ?? QrCode.RenderSvg(pairUrl);

        return new PairSessionResponse(
            WindowId: window.WindowId,
            InviteId: window.InviteId,
            Code: window.Code,
            ExpiresAt: window.ExpiresAt,
            RemainingAttempts: window.RemainingAttempts,
            GatewayUrl: _gatewayUrl!,
            PairUrl: pairUrl,
            QrAscii: QrCode.RenderAscii(pairUrl),
            ComputerName: StateStore.ComputerName,
            TlsMode: TlsMode,
            TrustedByDefault: TrustedByDefault,
            RemoteCompute: CurrentPolicy.Capabilities.AcceptCompute.Enabled,
            QrSvg: primaryQrSvg,
            Addresses: addresses,
            RequireHttps: true,
            UsageMode: window.UsageMode,
            RedemptionCount: window.RedemptionCount,
            ApprovedGrants: window.ApprovedGrants);
    }

    public IReadOnlyList<PairingAddressOption> BuildPairingAddressOptions(
        string? landingApp = null,
        string? inviteId = null,
        string? code = null)
    {
        if (!IsListening || _listeningPort is not { } port || _boundEndpoints.Length == 0)
            return [];

        var policy = CurrentPolicy;
        var isWildcardBind = _boundEndpoints.Any(e => string.Equals(e.InterfaceKind, "wildcard", StringComparison.Ordinal));
        var boundTailscale = _boundEndpoints.Any(e => string.Equals(e.InterfaceKind, "tailscale", StringComparison.Ordinal));
        var includeTailscale = boundTailscale || (isWildcardBind && (policy.Transport.TailscaleEnabled || policy.Transport.TailscaleOnly));
        var tailscaleDns = includeTailscale ? _tls?.TailscaleDnsName : null;
        var tailscaleHttpsTrusted = _tls?.TailscaleHttpsTrusted == true && !string.IsNullOrWhiteSpace(tailscaleDns);
        var localMdnsHost = isWildcardBind && !policy.Transport.TailscaleOnly ? _localMdnsHostName : null;

        // Strictly intersect advertised candidates with actual Kestrel boundEndpoints (Spec §5.2)!
        IReadOnlyList<HostAddressCandidate> candidates;
        if (isWildcardBind)
        {
            candidates = policy.Transport.TailscaleOnly
                ? HostAddresses.GetReachableAddresses().Where(c => string.Equals(c.Kind, "tailscale", StringComparison.Ordinal)).ToArray()
                : HostAddresses.GetReachableAddresses();
        }
        else
        {
            var boundList = new List<HostAddressCandidate>(_boundEndpoints.Length);
            foreach (var ep in _boundEndpoints)
            {
                if (IPAddress.TryParse(ep.Address, out var ip))
                    boundList.Add(HostAddresses.Classify(ip));
            }
            candidates = boundList;
        }

        return BuildPairingAddressOptionsForCandidates(
            port,
            _gatewayUrl,
            candidates,
            includeTailscale,
            tailscaleDns,
            landingApp,
            inviteId,
            code,
            tailscaleHttpsTrusted,
            localMdnsHost);
    }

    internal static IReadOnlyList<PairingAddressOption> BuildPairingAddressOptionsForCandidates(
        int port,
        string? gatewayUrl,
        IReadOnlyList<HostAddressCandidate> candidates,
        bool includeTailscale,
        string? tailscaleDnsName = null,
        string? landingApp = null,
        string? inviteId = null,
        string? code = null,
        bool tailscaleHttpsTrusted = false,
        string? localMdnsHost = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<(string Address, string Kind, string GatewayUrl, string PairUrl, string Medium)>();

        void AddEntry(string address, string kind, string rawGatewayUrl, string medium, int? insertAt = null)
        {
            var normalized = rawGatewayUrl.TrimEnd('/');
            if (!seen.Add(normalized)) return;
            var pairUrl = ZeroTrustPolicy.BuildBrowserPairUrl(normalized, landingApp, inviteId, code);
            var entry = (address, kind, normalized, pairUrl, medium);
            if (insertAt is { } idx && idx >= 0 && idx <= entries.Count) entries.Insert(idx, entry);
            else entries.Add(entry);
        }

        Uri? gatewayUri = gatewayUrl is not null && Uri.TryCreate(gatewayUrl, UriKind.Absolute, out var parsedGw) ? parsedGw : null;
        string? primaryKind = null;
        if (gatewayUri is not null)
        {
            var parsedIp = IPAddress.TryParse(gatewayUri.Host.Trim('[', ']'), out var parsed) ? parsed : null;
            primaryKind = (parsedIp is not null && HostAddresses.IsTailscaleAddress(parsedIp))
                || gatewayUri.Host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase)
                ? "tailscale"
                : parsedIp is not null
                    ? HostAddresses.Classify(parsedIp).Kind
                    : gatewayUri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
                        ? "lan"
                        : "other";
        }

        var normalizedMdns = HostAddresses.NormalizeLocalMdnsHost(localMdnsHost);
        var hasLanCandidate = candidates.Any(c => string.Equals(c.Kind, "lan", StringComparison.Ordinal))
            || string.Equals(primaryKind, "lan", StringComparison.Ordinal);
        var addedMdns = false;
        if (normalizedMdns is not null && hasLanCandidate)
        {
            AddEntry(normalizedMdns, "lan", $"https://{normalizedMdns}:{port}", "Home network");
            addedMdns = entries.Count > 0;
        }

        foreach (var candidate in candidates)
        {
            if (string.Equals(candidate.Kind, "tailscale", StringComparison.Ordinal))
                continue;
            var medium = HostAddresses.DescribeMedium(candidate);
            AddEntry(candidate.FormattedHost, candidate.Kind, $"https://{candidate.FormattedHost}:{port}", medium);
        }

        var hasTsDns = includeTailscale && !string.IsNullOrWhiteSpace(tailscaleDnsName);
        if (hasTsDns)
        {
            var tsInsertAt = !addedMdns && string.Equals(primaryKind, "tailscale", StringComparison.Ordinal) ? 0 : (int?)null;
            AddEntry(tailscaleDnsName!, "tailscale", $"https://{tailscaleDnsName}:{port}", "Tailscale", insertAt: tsInsertAt);
        }

        foreach (var candidate in candidates)
        {
            if (!string.Equals(candidate.Kind, "tailscale", StringComparison.Ordinal))
                continue;
            if (!includeTailscale || hasTsDns)
                continue;
            AddEntry(candidate.FormattedHost, "tailscale", $"https://{candidate.FormattedHost}:{port}", "Tailscale");
        }

        if (gatewayUri is not null && primaryKind is not null)
        {
            var primaryMedium = primaryKind == "tailscale" ? "Tailscale" : "Home network";
            var insertIndex = addedMdns && string.Equals(primaryKind, "lan", StringComparison.Ordinal) ? 1 : 0;
            AddEntry(gatewayUri.Host, primaryKind, gatewayUrl!, primaryMedium, insertAt: insertIndex);
        }

        var nonTailscaleCount = entries.Count(e => !string.Equals(e.Kind, "tailscale", StringComparison.Ordinal));
        var tailscaleCount = entries.Count(e => string.Equals(e.Kind, "tailscale", StringComparison.Ordinal));
        var options = new List<PairingAddressOption>(entries.Count);
        foreach (var e in entries)
        {
            string label;
            if (string.Equals(e.Kind, "tailscale", StringComparison.Ordinal))
                label = tailscaleCount > 1 ? $"Tailscale ({e.Address})" : "Tailscale";
            else if (nonTailscaleCount <= 1)
                label = "Home network";
            else
                label = $"{e.Medium} ({e.Address})";

            var httpsQrSvg = QrCode.RenderSvg(e.PairUrl);
            options.Add(new PairingAddressOption(
                e.Address,
                e.Kind,
                e.GatewayUrl,
                e.PairUrl,
                httpsQrSvg,
                label,
                ViewerUrl: e.GatewayUrl,
                ViewerPairUrl: e.PairUrl,
                ViewerQrSvg: httpsQrSvg));
        }

        return options;
    }

    public NetworkStatusView GetStatus()
    {
        var policy = CurrentPolicy;
        var (tlsProtocol, tlsGroup, pqTlsActive) = _tlsInfoResolver(IsListening, _lastObservedTlsProtocol);
        return new(
            Enabled: ZeroTrustPolicy.ShouldRunHttpsListener(policy),
            Listening: IsListening,
            Port: _listeningPort ?? policy.Transport.Port ?? StateStore.GatewayPort,
            BindAddress: _listeningBindAddress ?? policy.Transport.BindAddress,
            GatewayUrl: _gatewayUrl,
            ComputerName: StateStore.ComputerName,
            TlsMode: TlsMode,
            TrustedByDefault: TrustedByDefault,
            RemoteCompute: policy.Capabilities.AcceptCompute.Enabled,
            Pairing: Pairing.GetStatus(),
            Devices: StateStore.ListDevices(),
            MdnsActive: _mdns.IsActive,
            TailscaleEnabled: policy.Transport.TailscaleEnabled,
            TailscaleOnly: policy.Transport.TailscaleOnly,
            RequireHttps: true,
            TlsProtocol: tlsProtocol,
            TlsKeyExchangeGroup: tlsGroup,
            PostQuantumTlsActive: pqTlsActive,
            PairingProtocol: Spake2.PairingProtocolV2,
            BoundEndpoints: _boundEndpoints,
            LastError: _lastError,
            KeepsResident: ZeroTrustPolicy.KeepsNodeResidentForNetwork(policy));
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            Pairing.CloseWindow();
            _cancellationHub.CancelAllInboundGateway();
            await StopGatewayLockedAsync();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await StopAsync();
        StopTailscaleMonitorLocked();
        _mdns.Dispose();
        _proxy.Dispose();
        if (_ownsCancellationHub) _cancellationHub.Dispose();
        _lifecycleGate.Dispose();
    }

    sealed record StartedListener(
        WebApplication App,
        GatewayTlsMaterial Tls,
        PartitionedRateLimiter<string> DeviceLimiter,
        PartitionedRateLimiter<string> ComputeLimiter,
        PartitionedRateLimiter<string> IpLimiter,
        int Port,
        string BindAddress,
        string? LocalMdnsHost,
        string GatewayUrl,
        BoundEndpointView[] BoundEndpoints);

    async Task<StartedListener> StartListenerOnlyLockedAsync(
        SecurityPolicy policy,
        IPAddress bindIp,
        CancellationToken ct)
    {
        var excluded = _excludedRanges?.Invoke();
        int port;
        if (policy.Transport.Port is { } explicitPort)
        {
            NetworkSettings.ValidatePort(explicitPort, "transport.port");
            port = explicitPort;
        }
        else if (StateStore.GatewayPort is { } persistedPort)
        {
            NetworkSettings.ValidatePort(persistedPort, "gatewayPort");
            port = persistedPort;
        }
        else
        {
            port = GatewayPortSelector.SelectFreePort(bindIp, excludedRanges: excluded);
        }

        // ZERO disk writes here! Persistence happens atomically in the transaction coordinator after bind succeeds.

        var sanAddresses = HostAddresses.GetLocalAddresses().ToList();
        if (!bindIp.Equals(IPAddress.Any) && !bindIp.Equals(IPAddress.IPv6Any) && !sanAddresses.Contains(bindIp))
            sanAddresses.Add(bindIp);

        var resolvedLocalMdns = HostAddresses.NormalizeLocalMdnsHost(_localMdnsHost());
        var tls = _tlsManager.Resolve(NetworkSettings.FromPolicy(policy), StateStore.ComputerName, sanAddresses, resolvedLocalMdns);
        WebApplication? app = null;
        PartitionedRateLimiter<string>? deviceLimiter = null;
        PartitionedRateLimiter<string>? computeLimiter = null;
        PartitionedRateLimiter<string>? ipLimiter = null;
        try
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                Args = [],
                ContentRootPath = AppContext.BaseDirectory,
            });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.Limits.MaxRequestBodySize = NodeHost.MaxBodyBytes;
                kestrel.Listen(bindIp, port, listen =>
                {
                    listen.Protocols = HttpProtocols.Http1AndHttp2;
                    listen.UseHttps(https =>
                    {
                        if (tls.TailscaleCertificate is { } tsCert && !ReferenceEquals(tsCert, tls.ServerCertificate))
                        {
                            https.ServerCertificateSelector = (_, sniHost) =>
                                !string.IsNullOrWhiteSpace(sniHost) && sniHost.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase)
                                    ? tsCert
                                    : tls.ServerCertificate;
                        }
                        else
                        {
                            https.ServerCertificate = tls.ServerCertificate;
                        }
                        https.SslProtocols = OperatingSystem.IsMacOS()
                            ? (SslProtocols.Tls12 | SslProtocols.Tls13)
                            : SslProtocols.Tls13;
                    });
                });
            });

            deviceLimiter = CreateTokenBucketLimiter(_rateLimits.DevicePermitLimit, _rateLimits.DeviceWindow);
            computeLimiter = CreateTokenBucketLimiter(_rateLimits.ComputePermitLimit, _rateLimits.EffectiveComputeWindow);
            ipLimiter = CreateTokenBucketLimiter(_rateLimits.PairIpPermitLimit, _rateLimits.PairIpWindow);

            app = builder.Build();
            UseGatewayErrors(app);
            UseHostAndOriginChecks(app);
            MapGatewayRoutes(app, tls, deviceLimiter, computeLimiter, ipLimiter);
            await app.StartAsync(ct);

            var boundEndpoints = ExtractBoundEndpoints(app, bindIp, port);
            var actualPort = boundEndpoints.Length > 0 ? boundEndpoints[0].Port : port;

            var isWildcardBind = bindIp.Equals(IPAddress.Any) || bindIp.Equals(IPAddress.IPv6Any);
            var reachable = isWildcardBind ? HostAddresses.GetReachableAddresses() : null;
            var hostForUrl = ResolveGatewayHost(bindIp, policy.Transport.TailscaleOnly, tls.TailscaleDnsName, resolvedLocalMdns, reachable);
            var gatewayUrl = $"https://{hostForUrl}:{actualPort}";

            return new StartedListener(
                app,
                tls,
                deviceLimiter,
                computeLimiter,
                ipLimiter,
                actualPort,
                bindIp.ToString(),
                resolvedLocalMdns,
                gatewayUrl,
                boundEndpoints);
        }
        catch
        {
            if (app is not null)
            {
                try { await app.StopAsync(); } catch { }
                await app.DisposeAsync();
            }
            deviceLimiter?.Dispose();
            computeLimiter?.Dispose();
            ipLimiter?.Dispose();
            tls.Dispose();
            throw;
        }
    }

    static BoundEndpointView[] ExtractBoundEndpoints(WebApplication app, IPAddress fallbackIp, int fallbackPort)
    {
        var list = new List<BoundEndpointView>();
        var addresses = app.Services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>()?.Addresses;
        if (addresses is not null)
        {
            foreach (var raw in addresses)
            {
                if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) continue;
                var host = uri.Host.Trim('[', ']');
                var parsed = IPAddress.TryParse(host, out var ip) ? ip : fallbackIp;
                list.Add(BuildBoundEndpointView(parsed, uri.Port > 0 ? uri.Port : fallbackPort));
            }
        }
        if (list.Count == 0)
            list.Add(BuildBoundEndpointView(fallbackIp, fallbackPort));
        return list.ToArray();
    }

    static BoundEndpointView BuildBoundEndpointView(IPAddress ip, int port)
    {
        var family = ip.AddressFamily == AddressFamily.InterNetworkV6 ? "ipv6" : "ipv4";
        string kind;
        if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
            kind = "wildcard";
        else if (IPAddress.IsLoopback(ip))
            kind = "loopback";
        else if (ZeroTrustPolicy.IsTailscaleIp(ip))
            kind = "tailscale";
        else
            kind = HostAddresses.Classify(ip).Kind;
        return new BoundEndpointView(ip.ToString(), port, family, kind);
    }

    void InstallStartedListenerLocked(StartedListener started, SecurityPolicy policy)
    {
        _gatewayApp = started.App;
        _tls = started.Tls;
        _deviceRateLimiter = started.DeviceLimiter;
        _computeRateLimiter = started.ComputeLimiter;
        _ipRateLimiter = started.IpLimiter;
        _listeningPort = started.Port;
        _listeningBindAddress = started.BindAddress;
        _localMdnsHostName = started.LocalMdnsHost;
        _gatewayUrl = started.GatewayUrl;
        _boundEndpoints = started.BoundEndpoints;
        UpdateTailscaleMonitorLocked(policy);
    }

    static async Task DisposeStartedListenerAsync(StartedListener started)
    {
        try { await started.App.StopAsync(); } catch { }
        try { await started.App.DisposeAsync(); } catch { }
        started.DeviceLimiter.Dispose();
        started.ComputeLimiter.Dispose();
        started.IpLimiter.Dispose();
        started.Tls.Dispose();
    }

    async Task StopGatewayLockedAsync()
    {
        StopTailscaleMonitorLocked();
        _mdns.Stop();
        if (_gatewayApp is { } app)
        {
            _gatewayApp = null;
            try { await app.StopAsync(); } catch { }
            await app.DisposeAsync();
        }
        _deviceRateLimiter?.Dispose();
        _deviceRateLimiter = null;
        _computeRateLimiter?.Dispose();
        _computeRateLimiter = null;
        _ipRateLimiter?.Dispose();
        _ipRateLimiter = null;
        _tls?.Dispose();
        _tls = null;
        _listeningPort = null;
        _listeningBindAddress = null;
        _localMdnsHostName = null;
        _gatewayUrl = null;
        _boundEndpoints = [];
        _lastObservedTlsProtocol = null;
    }

    void UpdateTailscaleMonitorLocked(SecurityPolicy policy)
    {
        if (policy.Transport.TailscaleOnly && _gatewayApp is not null)
        {
            if (!_networkChangeSubscribed)
            {
                NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
                _networkChangeSubscribed = true;
            }
            _tailscaleWatchdog ??= new Timer(
                _ => _ = Task.Run(() => CheckTailscaleBindingSafeAsync()),
                null,
                _tailscaleWatchdogInterval,
                _tailscaleWatchdogInterval);
        }
        else
        {
            StopTailscaleMonitorLocked();
        }
    }

    void StopTailscaleMonitorLocked()
    {
        if (_networkChangeSubscribed)
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            _networkChangeSubscribed = false;
        }
        _tailscaleWatchdog?.Dispose();
        _tailscaleWatchdog = null;
    }

    void OnNetworkAddressChanged(object? sender, EventArgs e) =>
        _ = Task.Run(() => CheckTailscaleBindingSafeAsync());

    async Task CheckTailscaleBindingSafeAsync()
    {
        try { await CheckTailscaleBindingNowAsync(); }
        catch { /* best-effort background monitor */ }
    }

    IReadOnlyList<string> GetSharedAppIds()
    {
        var policy = CurrentPolicy;
        var installed = new HashSet<string>(_proxy.DiscoverAvailableApps(), StringComparer.Ordinal);
        var shared = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in policy.Capabilities.ShareApps.Values)
        {
            if (!entry.Enabled) continue;
            if (installed.Count == 0 || installed.Contains(entry.App))
                shared.Add(entry.App);
        }
        return shared.Order(StringComparer.Ordinal).ToArray();
    }

    void StartMdnsIfListening()
    {
        if (_listeningPort is not { } port || _gatewayUrl is null) return;
        var osSummary = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
        var hw = string.Join(", ", _devices().Select(d => d.Name).Distinct());
        if (string.IsNullOrWhiteSpace(hw)) hw = "CPU";
        // Only advertise apps that are actually shared (FR-ZT-004)!
        var apps = GetSharedAppIds();
        _mdns.Start(new MdnsAdvertisement(StateStore.ComputerName, _gatewayUrl, port, osSummary, hw, apps));
    }

    string? ResolveEffectiveLibraryId(string appId, SecurityPolicy policy, DeviceRecord? device)
    {
        var matchingShares = policy.Capabilities.ShareApps.Values
            .Where(e => string.Equals(e.App, appId, StringComparison.Ordinal) && !string.IsNullOrEmpty(e.LibraryId))
            .ToArray();

        if (matchingShares.Length == 0)
            return null;

        // If an enabled app-level share exists and the device does not carry a library-scoped grant, use app-level scope.
        var hasEnabledAppShare = policy.Capabilities.ShareApps.TryGetValue(appId, out var appShare) && appShare.Enabled;

        // Prefer a library-specific grant held by this device.
        if (device is not null)
        {
            var now = _time.GetUtcNow();
            var deviceLibs = device.Grants
                .Where(g => g.IsActiveAt(now)
                    && g.Type is GrantTypes.AppView or GrantTypes.AppEdit
                    && g.Target is { Kind: "app" } t
                    && string.Equals(t.App, appId, StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(t.LibraryId))
                .Select(g => g.Target!.LibraryId!)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (deviceLibs.Length > 0)
            {
                var enabledDeviceLib = deviceLibs.FirstOrDefault(lib =>
                    policy.Capabilities.ShareApps.TryGetValue($"{appId}:{lib}", out var s) && s.Enabled);
                return enabledDeviceLib ?? deviceLibs[0];
            }
        }

        if (hasEnabledAppShare)
            return null;

        // Otherwise prefer an enabled library share so suite grants succeed and unauthorized devices get grant_missing;
        // if all are disabled, return the first disabled libraryId so callers get library_sharing_disabled.
        return matchingShares.FirstOrDefault(e => e.Enabled)?.LibraryId ?? matchingShares[0].LibraryId;
    }

    void MapGatewayRoutes(
        WebApplication app,
        GatewayTlsMaterial tls,
        PartitionedRateLimiter<string> deviceLimiter,
        PartitionedRateLimiter<string> computeLimiter,
        PartitionedRateLimiter<string> ipLimiter)
    {
        // Unified WorkAdmissionTracker + NodeDrain middleware (Finding 8, Spec §9.1).
        app.Use(async (ctx, next) =>
        {
            using var reqWork = _workTracker.Track(WorkKind.HttpRequest, out var opId);
            ctx.Items[WorkAdmissionTracker.OperationIdItemKey] = opId;

            if (ctx.Request.IsHttps)
            {
                var tlsFeature = ctx.Features.Get<ITlsHandshakeFeature>();
                if (tlsFeature is not null && tlsFeature.Protocol != SslProtocols.None)
                    _lastObservedTlsProtocol = tlsFeature.Protocol;
            }

            var path = ctx.Request.Path.Value ?? "";
            if (_drain?.RefusingNewWork == true && !NodeDrain.AllowedWhileDraining(ctx.Request.Method, path))
            {
                await NodeErrors.Write(ctx, 503, "draining", "This Minnex Node is draining for shutdown or update.");
                return;
            }

            await next();
        });

        // Apply strict no-store / no-referrer headers, circuit breaker, and IP rate limits on /pair* routes.
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "";
            if (path.StartsWith("/pair", StringComparison.OrdinalIgnoreCase))
            {
                ctx.Response.Headers["Cache-Control"] = "no-store";
                ctx.Response.Headers["Pragma"] = "no-cache";
                ctx.Response.Headers["Referrer-Policy"] = "no-referrer";

                if (!string.Equals(path, "/pair/session", StringComparison.OrdinalIgnoreCase))
                {
                    if (_updates?.PeerListenerPause is { } pause)
                    {
                        await WriteNodeUpdateRequiredAsync(ctx, pause);
                        return;
                    }
                    var ipKey = $"ip:{ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
                    if (!await TryAcquireRateLimitAsync(ctx, ipLimiter, ipKey))
                        return;
                }
            }
            await next();
        });

        // 1. Browser / mobile pairing bootstrap page (HTTPS only; fragment #code= scrubbed in browser JS; legacy ?code= stripped via 303).
        app.MapGet("/pair", (HttpContext ctx) =>
        {
            if (!ctx.Request.IsHttps)
                return NodeErrors.Result(403, "https_required", "Authenticated HTTPS is required for pairing.");

            // Legacy GET /pair?code=...: NEVER log, prefill, or redeem the query secret; strip immediately via 303 See Other (Spec §5.1).
            if (ctx.Request.Query.ContainsKey("code"))
            {
                var safeApp = ctx.Request.Query["app"].ToString().Trim();
                var safeInvite = ctx.Request.Query["invite"].ToString().Trim();
                var parts = new List<string>(2);
                if (!string.IsNullOrEmpty(safeApp) && ZeroTrustPolicy.IsValidAppId(safeApp) && !string.Equals(safeApp, "node", StringComparison.Ordinal))
                    parts.Add($"app={Uri.EscapeDataString(safeApp)}");
                if (!string.IsNullOrEmpty(safeInvite) && safeInvite.Length <= 64 && !safeInvite.Any(char.IsControl))
                    parts.Add($"invite={Uri.EscapeDataString(safeInvite)}");
                var stripped = parts.Count > 0 ? "/pair?" + string.Join('&', parts) : "/pair";
                ctx.Response.StatusCode = StatusCodes.Status303SeeOther;
                ctx.Response.Headers.Location = stripped;
                return Results.Empty;
            }

            ctx.Response.Headers["Accept-CH"] = "Sec-CH-UA-Model, Sec-CH-UA-Platform";
            var sharedApps = GetSharedAppIds();
            var requestedApp = ctx.Request.Query["app"].ToString().Trim();
            var inviteParam = ctx.Request.Query["invite"].ToString().Trim();
            var targetApp = ResolveBrowserPairTargetApp(requestedApp, sharedApps);

            // Redirect already-authenticated browser ONLY when no invite is supplied AND live policy+grants authorize targetApp.
            if (string.IsNullOrWhiteSpace(inviteParam)
                && !string.Equals(targetApp, "node", StringComparison.Ordinal))
            {
                var existingCookie = ctx.Request.Cookies.TryGetValue(AppCookieName(targetApp), out var ac) ? ac
                    : (ctx.Request.Cookies.TryGetValue(GatewayCookieName, out var sc) ? sc : null);
                var existingDevice = StateStore.AuthenticateDevice(existingCookie);
                if (existingDevice is not null)
                {
                    var policy = CurrentPolicy;
                    var libId = ResolveEffectiveLibraryId(targetApp, policy, existingDevice);
                    var authMethod = ac is not null ? "app-cookie" : "suite-cookie";
                    var check = ZeroTrustPolicy.AuthorizeInboundRequest(
                        new InboundAuthRequest(
                            Boundary: AuthBoundary.Gateway,
                            IsLoopback: false,
                            IsHttps: true,
                            ForwardedProto: "https",
                            HasGatewayDeviceHeader: false,
                            HasValidLocalLaunchCredential: false,
                            AuthMethod: authMethod,
                            Method: "GET",
                            App: targetApp,
                            LibraryId: libId,
                            SubPath: "/"),
                        policy,
                        existingDevice,
                        _time.GetUtcNow());
                    if (check.Allowed)
                        return Results.Redirect(targetApp == "home" ? "/" : $"/{targetApp}/", permanent: false);
                }
            }

            var name = SecurityElement.Escape(StateStore.ComputerName) ?? "Minnex";
            var appTitle = FormatAppTitle(targetApp);
            var escapedAppTitle = SecurityElement.Escape(appTitle) ?? "Minnex";
            var suggestedDeviceName = DetectDeviceLabelFromHeaders(
                ctx.Request.Headers.UserAgent.ToString(),
                ctx.Request.Headers["Sec-CH-UA-Model"].ToString());
            var escapedSuggestedName = SecurityElement.Escape(suggestedDeviceName) ?? "";
            var jsAppLiteral = JsonSerializer.Serialize(targetApp);
            var jsInviteLiteral = JsonSerializer.Serialize(string.IsNullOrWhiteSpace(inviteParam) ? null : inviteParam);
            var jsSuggestedNameLiteral = JsonSerializer.Serialize(suggestedDeviceName);
            var isTrustedHttps = tls.TrustedByDefault
                || (tls.TailscaleHttpsTrusted && ctx.Request.Host.Host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase));
            var caSection = isTrustedHttps || tls.LocalRootCaDer is null
                ? "<p class=\"ca-note\">Trusted HTTPS certificate is active. No certificate profile is needed.</p>"
                : """
                  <details class="ca-box" id="ca-install">
                    <summary>Remove browser certificate warnings on this network</summary>
                    <p class="ca-copy">Install this computer's local certificate so browsers on this network trust HTTPS automatically, or enable Tailscale HTTPS.</p>
                    <div class="ca-links">
                      <a class="ca-link" href="/pair/ca.mobileconfig" download="minnex-local-ca.mobileconfig">Download iPhone / iPad profile (.mobileconfig)</a>
                      <a class="ca-link" href="/pair/ca.cer" download="minnex-local-ca.cer">Download desktop CA certificate (.cer)</a>
                    </div>
                    <ol class="ca-steps">
                      <li>iPhone or iPad: download the profile, open Settings, tap Profile Downloaded, install it, then turn it on under General, About, Certificate Trust Settings.</li>
                      <li>Mac, Windows, or Android: open the .cer file and trust it in your device certificate store.</li>
                    </ol>
                  </details>
                  """;

            var html = $$"""
                <!DOCTYPE html>
                <html lang="en">
                <head>
                  <meta charset="utf-8" />
                  <meta name="viewport" content="width=device-width, initial-scale=1" />
                  <title>Connect to {{name}}</title>
                  <style>
                    :root { color-scheme: light; }
                    * { box-sizing: border-box; }
                    body {
                      margin: 0;
                      min-height: 100vh;
                      display: grid;
                      place-items: center;
                      padding: 1.5rem;
                      background: #f2ebdb;
                      color: #2a2118;
                      font: 16px/1.5 -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif;
                    }
                    main {
                      width: 100%;
                      max-width: 28rem;
                      background: #f7f2e4;
                      border: 1px solid #d9ceb7;
                      border-radius: 14px;
                      padding: 1.75rem;
                      box-shadow: 0 12px 30px rgba(42, 33, 24, 0.08);
                    }
                    h1 { margin: 0 0 0.35rem; font-size: 1.45rem; line-height: 1.25; font-weight: 600; }
                    .lead { margin: 0 0 1.25rem; color: #5c4e3e; font-size: 0.95rem; }
                    label { display: block; margin: 0 0 0.95rem; font-size: 0.9rem; font-weight: 600; }
                    input {
                      display: block;
                      width: 100%;
                      margin-top: 0.35rem;
                      padding: 0.65rem 0.75rem;
                      border: 1px solid #cbbda2;
                      border-radius: 8px;
                      background: #fffdf7;
                      color: #2a2118;
                      font: inherit;
                    }
                    #pair-code {
                      font: 600 1.15rem/1.3 ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
                      letter-spacing: 0.08em;
                      text-transform: uppercase;
                    }
                    button {
                      width: 100%;
                      padding: 0.75rem 1rem;
                      border: 0;
                      border-radius: 8px;
                      background: #2a2118;
                      color: #f7f2e4;
                      font: 600 1rem/1.2 inherit;
                      cursor: pointer;
                    }
                    button:disabled { opacity: 0.6; cursor: progress; }
                    .error {
                      margin: 0.9rem 0 0;
                      padding: 0.65rem 0.75rem;
                      border: 1px solid #c97d6b;
                      border-radius: 8px;
                      background: #faece8;
                      color: #7d2515;
                      font-size: 0.9rem;
                    }
                    .ca-note { margin: 1.25rem 0 0; color: #5c4e3e; font-size: 0.85rem; }
                    .ca-box {
                      margin-top: 1.25rem;
                      padding-top: 1rem;
                      border-top: 1px solid #d9ceb7;
                      font-size: 0.88rem;
                      color: #5c4e3e;
                    }
                    .ca-box summary { cursor: pointer; font-weight: 600; color: #2a2118; }
                    .ca-copy { margin: 0.65rem 0; }
                    .ca-links { display: grid; gap: 0.5rem; margin: 0.75rem 0; }
                    .ca-link {
                      display: block;
                      padding: 0.55rem 0.75rem;
                      border: 1px solid #cbbda2;
                      border-radius: 8px;
                      background: #fffdf7;
                      color: #2a2118;
                      text-decoration: none;
                      font-weight: 600;
                    }
                    .ca-steps { margin: 0.6rem 0 0; padding-left: 1.2rem; }
                    .ca-steps li { margin-bottom: 0.35rem; }
                  </style>
                </head>
                <body>
                  <main>
                    <h1>{{name}}</h1>
                    <p class="lead">Open {{escapedAppTitle}} on this device with the pairing code shown in Settings.</p>
                    <form id="pair-form" novalidate>
                      <label for="pair-code">
                        Pairing code
                        <input id="pair-code" name="code" type="text" value="" placeholder="XXXX-XXXX" autocomplete="one-time-code" autocapitalize="characters" spellcheck="false" required />
                      </label>
                      <label for="device-name">
                        Device name
                        <input id="device-name" name="label" type="text" maxlength="64" value="{{escapedSuggestedName}}" placeholder="e.g. Phone" autocomplete="off" />
                      </label>
                      <button id="pair-submit" type="submit">Connect and open {{escapedAppTitle}}</button>
                      <p id="pair-error" class="error" role="alert" hidden></p>
                    </form>
                    {{caSection}}
                  </main>
                  <script>
                    (function () {
                      var targetApp = {{jsAppLiteral}};
                      var inviteId = {{jsInviteLiteral}};
                      var autoDetectedName = {{jsSuggestedNameLiteral}};
                      var form = document.getElementById("pair-form");
                      var codeInput = document.getElementById("pair-code");
                      var nameInput = document.getElementById("device-name");
                      var submitBtn = document.getElementById("pair-submit");
                      var errorEl = document.getElementById("pair-error");
                      if (window.location.hash) {
                        try {
                          var hashParams = new URLSearchParams(window.location.hash.slice(1));
                          var hashCode = hashParams.get("code");
                          if (hashCode) {
                            var clean = hashCode.replace(/[^A-Za-z0-9]/g, "").toUpperCase().slice(0, 16);
                            codeInput.value = clean.length === 8 ? clean.slice(0, 4) + "-" + clean.slice(4) : clean;
                          }
                        } catch (e) {}
                        if (window.history && typeof window.history.replaceState === "function") {
                          window.history.replaceState(null, "", window.location.pathname + window.location.search);
                        }
                      }
                      var ua = navigator.userAgent || "";
                      var platform = navigator.platform || "";
                      var isIpad = /iPad/i.test(ua) || (platform === "MacIntel" && navigator.maxTouchPoints > 1);
                      var isIphone = /iPhone/i.test(ua);
                      var isAndroid = /Android/i.test(ua);
                      var deviceKind = (isIphone || isIpad || isAndroid || /Mobile/i.test(ua)) ? "mobile-browser" : "browser";
                      var userEditedName = false;
                      nameInput.addEventListener("input", function () {
                        userEditedName = true;
                      });
                      if (isIpad && autoDetectedName.indexOf("Mac") === 0) {
                        autoDetectedName = "iPad";
                        if (!userEditedName) nameInput.value = autoDetectedName;
                      }
                      if (!nameInput.value) {
                        nameInput.value = autoDetectedName;
                      }
                      if (navigator.userAgentData && typeof navigator.userAgentData.getHighEntropyValues === "function") {
                        navigator.userAgentData.getHighEntropyValues(["model"]).then(function (hints) {
                          var model = hints && typeof hints.model === "string" ? hints.model.trim() : "";
                          if (model && model !== "K") {
                            autoDetectedName = model.slice(0, 64);
                            if (!userEditedName) nameInput.value = autoDetectedName;
                          }
                        }).catch(function () {});
                      }
                      function showError(msg) {
                        errorEl.textContent = msg;
                        errorEl.hidden = false;
                      }
                      form.addEventListener("submit", function (ev) {
                        ev.preventDefault();
                        errorEl.hidden = true;
                        var code = (codeInput.value || "").trim();
                        if (!code) {
                          showError("Enter the pairing code shown on the host computer.");
                          codeInput.focus();
                          return;
                        }
                        var label = (nameInput.value || "").trim().slice(0, 64) || autoDetectedName;
                        submitBtn.disabled = true;
                        fetch("/pair/redeem", {
                          method: "POST",
                          credentials: "same-origin",
                          headers: { "Content-Type": "application/json" },
                          body: JSON.stringify({
                            code: code,
                            inviteId: inviteId,
                            label: label,
                            deviceKind: deviceKind,
                            app: targetApp
                          })
                        }).then(function (resp) {
                          return resp.json().catch(function () { return null; }).then(function (body) {
                            if (resp.ok && body && body.redirectUrl) {
                              window.location.assign(body.redirectUrl);
                              return;
                            }
                            var msg = (body && body.error && body.error.message)
                              ? body.error.message
                              : "Could not pair this device (HTTP " + resp.status + ").";
                            showError(msg);
                            submitBtn.disabled = false;
                          });
                        }).catch(function () {
                          showError("Could not reach this computer. Check your connection and try again.");
                          submitBtn.disabled = false;
                        });
                      });
                    })();
                  </script>
                </body>
                </html>
                """;
            return Results.Content(html, "text/html; charset=utf-8");
        });

        // 2. Local root CA downloads (only served on plain LAN with local CA).
        app.MapGet("/pair/ca.mobileconfig", () =>
        {
            if (tls.TrustedByDefault || tls.LocalRootCaDer is null)
                return NodeErrors.Result(404, "not_found", "No local CA profile is needed when a trusted TLS certificate is active.");
            var xml = MobileConfigGenerator.Generate(tls.LocalRootCaDer, StateStore.ComputerName);
            return Results.Text(xml, MobileConfigGenerator.ContentType, Encoding.UTF8);
        });

        app.MapGet("/pair/ca.cer", () =>
        {
            if (tls.TrustedByDefault || tls.LocalRootCaDer is null)
                return NodeErrors.Result(404, "not_found", "No local CA certificate is needed when a trusted TLS certificate is active.");
            return Results.File(tls.LocalRootCaDer, "application/x-x509-ca-cert", "minnex-local-ca.cer");
        });

        // 2b. Browser / mobile direct pairing code redemption -> strict grant-scoped Secure HttpOnly cookies (Spec §3.6).
        app.MapPost("/pair/redeem", async (HttpContext ctx) =>
        {
            if (!ctx.Request.IsHttps)
                return NodeErrors.Result(403, "https_required", "Pairing code redemption requires HTTPS.");

            PairRedeemRequest? req;
            try { req = await ctx.Request.ReadFromJsonAsync<PairRedeemRequest>(NodeJson.Options, ctx.RequestAborted); }
            catch (JsonException) { return NodeErrors.Result(400, "invalid_json", "Request body must be valid JSON."); }
            if (req is null || string.IsNullOrWhiteSpace(req.Code))
                return NodeErrors.Result(400, "invalid_input", "code is required.");

            var requestedApp = req.App?.Trim();
            if (!string.IsNullOrEmpty(requestedApp)
                && (!MinnexApps.IsAppId(requestedApp) || string.Equals(requestedApp, "node", StringComparison.Ordinal)))
            {
                return NodeErrors.Result(400, "invalid_input", $"Unknown app id '{requestedApp}'.");
            }

            var autoLabel = DetectDeviceLabelFromHeaders(
                ctx.Request.Headers.UserAgent.ToString(),
                ctx.Request.Headers["Sec-CH-UA-Model"].ToString());
            var requestedLabel = !string.IsNullOrWhiteSpace(req.Label) ? req.Label : req.DeviceName;
            var effectiveLabel = NetworkStateStore.SanitizeDeviceLabel(requestedLabel, autoLabel);

            PairingManager.RedeemCodeResult redeemed;
            try
            {
                redeemed = Pairing.RedeemCode(req.Code, effectiveLabel, req.DeviceKind, req.InviteId, requestedApp);
            }
            catch (PairingManager.PairingException e)
            {
                return NodeErrors.Result(e.Status, e.Code, e.Message);
            }

            var sharedApps = GetSharedAppIds();
            var landingApp = ResolveBrowserPairTargetApp(requestedApp ?? redeemed.LandingApp, sharedApps);
            var cookies = ZeroTrustPolicy.ComputeCookiesForDevice(redeemed.DeviceRecord, landingApp, _time.GetUtcNow());
            if (cookies.Count == 0)
                return NodeErrors.Result(403, "grant_missing", $"This invite does not grant access to '{landingApp}'.");

            foreach (var spec in cookies)
                ctx.Response.Cookies.Append(spec.Name, redeemed.Token, CreateSessionCookieOptions(spec.Path));

            var redirectUrl = landingApp == "home" ? "/" : $"/{landingApp}/";
            return Results.Json(new
            {
                ok = true,
                device = redeemed.Device,
                app = landingApp,
                redirectUrl,
            }, NodeJson.Options);
        });

        app.MapGet("/pair/info", (HttpContext ctx) =>
        {
            var presentedCertSha = tls.TailscaleCertSha256 is { Length: > 0 } tsSha
                && ctx.Request.Host.Host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase)
                    ? tsSha
                    : tls.ServerCertSha256;
            return Results.Json(new
            {
                computerName = StateStore.ComputerName,
                tlsMode = tls.Mode,
                trustedByDefault = tls.TrustedByDefault,
                tlsCertSha256 = presentedCertSha,
                supportedPairingProtocols = Spake2.SupportedPairingProtocols,
                pairing = Pairing.GetStatus(),
                // Only advertise apps whose host shareApps capability is enabled (FR-ZT-004).
                apps = GetSharedAppIds(),
            }, NodeJson.Options);
        });

        // 3. Hybrid PQC (minnex-pair-v2) & SPAKE2 (minnex-pair-v1) pairing endpoints (strictly HTTPS only).
        app.MapPost("/pair/start", async (HttpContext ctx) =>
        {
            if (!ctx.Request.IsHttps)
                return NodeErrors.Result(403, "https_required", "Pairing requires HTTPS.");

            PairStartRequest? req;
            try { req = await ctx.Request.ReadFromJsonAsync<PairStartRequest>(NodeJson.Options, ctx.RequestAborted); }
            catch (JsonException) { return NodeErrors.Result(400, "invalid_json", "Request body must be valid JSON."); }
            if (req is null || string.IsNullOrWhiteSpace(req.PA))
                return NodeErrors.Result(400, "invalid_input", "pA is required.");

            var presentedCertSha = tls.TailscaleCertSha256 is { Length: > 0 } tsSha
                && ctx.Request.Host.Host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase)
                    ? tsSha
                    : tls.ServerCertSha256;

            try
            {
                var requestedProtocol = req.Protocol?.Trim();
                if (string.Equals(requestedProtocol, Spake2.PairingProtocolV2, StringComparison.Ordinal)
                    || (requestedProtocol is null && req.Mlkem768Ek is not null))
                {
                    var v2 = Pairing.StartHandshakeV2(
                        req.PA,
                        req.Mlkem768Ek ?? "",
                        presentedCertSha,
                        req.DeviceLabel ?? "Paired device",
                        req.DeviceKind ?? DeviceKinds.Desktop,
                        req.InviteId);
                    return Results.Json(new
                    {
                        sessionId = v2.SessionId,
                        protocol = v2.Protocol,
                        pB = v2.PublicShareBBase64,
                        mlkem768Ct = v2.MlKem768CtBase64,
                        tlsCertSha256 = v2.ServerCertSha256,
                    }, NodeJson.Options);
                }

                if (requestedProtocol is null || string.Equals(requestedProtocol, Spake2.PairingProtocolV1, StringComparison.Ordinal))
                {
                    if (req.Mlkem768Ek is not null)
                        return NodeErrors.Result(400, "invalid_input", "mlkem768Ek is only valid with protocol minnex-pair-v2.");
                    var v1 = Pairing.StartHandshake(req.PA, req.DeviceLabel ?? "Paired device", req.DeviceKind ?? DeviceKinds.Browser, req.InviteId);
                    return Results.Json(new
                    {
                        sessionId = v1.SessionId,
                        protocol = Spake2.PairingProtocolV1,
                        pB = v1.PublicShareBBase64,
                        tlsCertSha256 = presentedCertSha,
                    }, NodeJson.Options);
                }

                return NodeErrors.Result(400, "invalid_input", $"Unsupported pairing protocol '{requestedProtocol}'.");
            }
            catch (PairingManager.PairingException e)
            {
                return NodeErrors.Result(e.Status, e.Code, e.Message);
            }
        });

        app.MapPost("/pair/finish", async (HttpContext ctx) =>
        {
            if (!ctx.Request.IsHttps)
                return NodeErrors.Result(403, "https_required", "Pairing requires HTTPS.");

            PairFinishRequest? req;
            try { req = await ctx.Request.ReadFromJsonAsync<PairFinishRequest>(NodeJson.Options, ctx.RequestAborted); }
            catch (JsonException) { return NodeErrors.Result(400, "invalid_json", "Request body must be valid JSON."); }
            if (req is null || string.IsNullOrWhiteSpace(req.SessionId) || string.IsNullOrWhiteSpace(req.Confirmation))
                return NodeErrors.Result(400, "invalid_input", "sessionId and confirmation are required.");

            try
            {
                var presentedCertSha = tls.TailscaleCertSha256 is { Length: > 0 } tsSha
                    && ctx.Request.Host.Host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase)
                        ? tsSha
                        : tls.ServerCertSha256;
                var result = Pairing.FinishHandshake(req.SessionId, req.Confirmation, presentedCertSha, req.Protocol?.Trim());
                return Results.Json(new
                {
                    protocol = result.Protocol,
                    confirmation = result.ServerConfirmationBase64,
                    device = result.Device,
                    sealedToken = result.SealedTokenBase64,
                    tlsCertSha256 = result.ServerCertSha256,
                }, NodeJson.Options);
            }
            catch (PairingManager.PairingException e)
            {
                return NodeErrors.Result(e.Status, e.Code, e.Message);
            }
        });

        // 4. Exchange a valid paired-device Bearer token for strictly grant-scoped Secure HttpOnly cookies (HTTPS only).
        app.MapPost("/pair/session", async (HttpContext ctx) =>
        {
            if (!ctx.Request.IsHttps)
                return NodeErrors.Result(403, "https_required", "Session token exchange requires HTTPS.");
            var token = ExtractBearerToken(ctx.Request);
            var device = StateStore.AuthenticateDevice(token);
            if (device is null)
                return NodeErrors.Result(401, "unauthorized", "A valid paired device token is required.");
            if (!await TryAcquireRateLimitAsync(ctx, deviceLimiter, $"device:{device.Id}"))
                return Results.Empty;

            PairSessionCookieRequest? req;
            try { req = await ctx.Request.ReadFromJsonAsync<PairSessionCookieRequest>(NodeJson.Options, ctx.RequestAborted); }
            catch (JsonException) { return NodeErrors.Result(400, "invalid_json", "Request body must be valid JSON."); }
            var appId = req?.App ?? "home";
            if (!MinnexApps.IsAppId(appId))
                return NodeErrors.Result(400, "invalid_input", $"Unknown app id '{appId}'.");
            if (string.Equals(appId, "node", StringComparison.Ordinal))
                return NodeErrors.Result(403, "device_scope_forbidden", "Cookies are never issued for /node/* routes; use Authorization: Bearer.");

            var policy = CurrentPolicy;
            var libraryId = !string.IsNullOrWhiteSpace(req?.LibraryId)
                ? req!.LibraryId
                : ResolveEffectiveLibraryId(appId, policy, device);
            var now = _time.GetUtcNow();
            var auth = ZeroTrustPolicy.AuthorizeInboundRequest(
                new InboundAuthRequest(
                    Boundary: AuthBoundary.Gateway,
                    IsLoopback: false,
                    IsHttps: true,
                    ForwardedProto: "https",
                    HasGatewayDeviceHeader: false,
                    HasValidLocalLaunchCredential: false,
                    AuthMethod: "bearer",
                    Method: "GET",
                    App: appId,
                    LibraryId: libraryId,
                    SubPath: "/"),
                policy,
                device,
                now);
            if (!auth.Allowed)
                return NodeErrors.Result(auth.Status, auth.Code ?? "forbidden", auth.Message ?? "Access denied.");

            var cookies = ZeroTrustPolicy.ComputeCookiesForDevice(device, appId, now);
            if (cookies.Count == 0)
                return NodeErrors.Result(403, "grant_missing", $"This device is not authorized to open '{appId}'.");

            foreach (var spec in cookies)
                ctx.Response.Cookies.Append(spec.Name, token!, CreateSessionCookieOptions(spec.Path));

            var cookiePath = appId == "home" ? "/" : $"/{appId}/";
            return Results.Json(new { app = appId, cookiePath, cookies = cookies.Select(c => c.Name).ToArray() }, NodeJson.Options);
        });

        // 5. All remaining routes: authenticate identity, enforce live zero-trust policy + grants, link SecurityCancellationHub, and proxy.
        app.MapFallback("{**path}", async (HttpContext ctx) =>
        {
            if (!ctx.Request.IsHttps)
            {
                await NodeErrors.Write(ctx, 403, "https_required", "Authenticated HTTPS is required.");
                return;
            }

            var rawTarget = ctx.Features.Get<IHttpRequestFeature>()?.RawTarget;
            var rawPath = rawTarget is not null
                ? (rawTarget.IndexOf('?') is >= 0 and var q ? rawTarget[..q] : rawTarget)
                : (ctx.Request.Path.Value ?? "/");
            var (appId, subPath, parseError) = GatewayProxy.ParseRoute(rawPath);
            if (parseError is not null || appId is null || subPath is null)
            {
                await NodeErrors.Write(ctx, 400, "invalid_input", parseError ?? "Invalid route.");
                return;
            }

            // Redirect legacy /<app>/pair links to /pair?app=<app> (stripping any ?code= secret via 303 See Other!).
            if ((HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method))
                && string.Equals(subPath, "/pair", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(appId, "node", StringComparison.Ordinal))
            {
                var safeInvite = ctx.Request.Query["invite"].ToString().Trim();
                var target = !string.IsNullOrEmpty(safeInvite) && safeInvite.Length <= 64 && !safeInvite.Any(char.IsControl)
                    ? $"/pair?app={Uri.EscapeDataString(appId)}&invite={Uri.EscapeDataString(safeInvite)}"
                    : $"/pair?app={Uri.EscapeDataString(appId)}";
                ctx.Response.StatusCode = StatusCodes.Status303SeeOther;
                ctx.Response.Headers.Location = target;
                return;
            }

            // Redirect /<app> (no trailing slash) to /<app>/ before cookie auth so Path=/<app>/ cookies attach.
            if ((HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method))
                && !string.Equals(appId, "home", StringComparison.Ordinal)
                && !string.Equals(appId, "node", StringComparison.Ordinal)
                && string.Equals(rawPath, $"/{appId}", StringComparison.Ordinal))
            {
                var qs = ctx.Request.QueryString.HasValue ? ctx.Request.QueryString.Value : "";
                ctx.Response.Redirect($"/{appId}/{qs}", permanent: false);
                return;
            }

            var isNodeApp = string.Equals(appId, "node", StringComparison.Ordinal);
            var bearer = ExtractBearerToken(ctx.Request);
            var appCookie = !isNodeApp && ctx.Request.Cookies.TryGetValue(AppCookieName(appId), out var c) ? c : null;
            var sharedCookie = !isNodeApp && ctx.Request.Cookies.TryGetValue(GatewayCookieName, out var g) ? g : null;

            DeviceRecord? device;
            string? authMethod;
            if (bearer is not null)
            {
                device = StateStore.AuthenticateDevice(bearer);
                authMethod = "bearer";
            }
            else if (!isNodeApp)
            {
                device = StateStore.AuthenticateDevice(appCookie);
                if (device is not null)
                {
                    authMethod = "app-cookie";
                }
                else
                {
                    device = StateStore.AuthenticateDevice(sharedCookie);
                    authMethod = device is not null ? "suite-cookie" : null;
                }
            }
            else
            {
                // Never accept cookies on /node/* routes!
                device = null;
                authMethod = null;
            }

            if (device is null)
            {
                if (IsBrowserHtmlNavigation(ctx.Request, appId, subPath))
                {
                    // Never auto-redirect to /pair for an unshared app when viewer has no session; check if app is shared first.
                    var policyForNav = CurrentPolicy;
                    var navLib = ResolveEffectiveLibraryId(appId, policyForNav, null);
                    var shareKey = navLib is not null ? $"{appId}:{navLib}" : appId;
                    if (!policyForNav.Capabilities.ShareApps.TryGetValue(shareKey, out var shareEntry) || !shareEntry.Enabled)
                    {
                        await NodeErrors.Write(
                            ctx,
                            403,
                            navLib is not null ? "library_sharing_disabled" : "app_sharing_disabled",
                            $"Sharing is disabled for '{shareKey}'.");
                        return;
                    }
                    ctx.Response.Redirect($"/pair?app={Uri.EscapeDataString(appId)}", permanent: false);
                    return;
                }
                await NodeErrors.Write(ctx, 401, "unauthorized", "A valid paired device token or session cookie is required.");
                return;
            }

            var isComputeBatch = IsComputeBatchRoute(appId, subPath, ctx.Request.Method);
            var limiter = isComputeBatch ? computeLimiter : deviceLimiter;
            var keyPrefix = isComputeBatch ? "compute:" : "device:";
            if (!await TryAcquireRateLimitAsync(ctx, limiter, $"{keyPrefix}{device.Id}"))
                return;

            // pausePeerListenerUntilUpdated circuit breaker (Spec §4.2):
            if (_updates?.PeerListenerPause is { } pause
                && !ZeroTrustPolicy.IsAllowedWhilePeerListenerPaused(ctx.Request.Method, appId, subPath))
            {
                await WriteNodeUpdateRequiredAsync(ctx, pause);
                return;
            }

            if (isNodeApp)
            {
                await HandleNodeGatewayRoute(ctx, subPath, device, authMethod!);
                return;
            }

            // Dual-boundary authorization at Boundary 1 (Gateway) BEFORE discovery, on-demand start, or proxying!
            var livePolicy = CurrentPolicy;
            var resolvedLibraryId = ResolveEffectiveLibraryId(appId, livePolicy, device);
            var decision = ZeroTrustPolicy.AuthorizeInboundRequest(
                new InboundAuthRequest(
                    Boundary: AuthBoundary.Gateway,
                    IsLoopback: false,
                    IsHttps: true,
                    ForwardedProto: "https",
                    HasGatewayDeviceHeader: false,
                    HasValidLocalLaunchCredential: false,
                    AuthMethod: authMethod,
                    Method: ctx.Request.Method,
                    App: appId,
                    LibraryId: resolvedLibraryId,
                    SubPath: subPath,
                    IsDraining: _drain?.RefusingNewWork == true,
                    PeerListenerPaused: _updates?.PeerListenerPause is not null),
                livePolicy,
                device,
                _time.GetUtcNow());

            if (!decision.Allowed)
            {
                await NodeErrors.Write(ctx, decision.Status, decision.Code ?? "forbidden", decision.Message ?? "Access denied.");
                return;
            }

            // Link request cancellation with per-device, per-grant, and per-share tokens so revocation or
            // shareApps disable aborts active SSE/media streams within < 250 ms (Spec §7.1)!
            var devToken = _cancellationHub.DeviceToken(device.Id);
            var grantToken = _cancellationHub.GrantToken(decision.GrantId!);
            var shareToken = _cancellationHub.ShareToken(decision.ShareKey!);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                ctx.RequestAborted,
                devToken.Token,
                grantToken.Token,
                shareToken.Token);

            var metadata = new GatewayForwardMetadata(
                DeviceId: device.Id,
                GrantMode: decision.GrantMode ?? "view",
                LibraryId: resolvedLibraryId,
                ShareGeneration: decision.ShareGeneration ?? 1,
                DeviceGeneration: device.Generation);

            await _proxy.ForwardAsync(ctx, appId, subPath, linkedCts.Token, metadata, _workTracker);
        });
    }

    static Task WriteNodeUpdateRequiredAsync(HttpContext ctx, PeerListenerPauseState pause)
    {
        ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        return ctx.Response.WriteAsJsonAsync(new
        {
            error = new
            {
                code = "node_update_required",
                message = pause.Reason,
                hint = "Update this Minnex Node via POST /node/v1/admin/update or locally.",
            },
            requiredVersion = pause.RequiredVersion,
            advisoryId = pause.AdvisoryId,
        }, NodeJson.Options, ctx.RequestAborted);
    }

    async Task HandleNodeGatewayRoute(HttpContext ctx, string subPath, DeviceRecord device, string authMethod)
    {
        var policy = CurrentPolicy;
        var now = _time.GetUtcNow();

        InboundAuthDecision CheckNodeAuth(string? sourceApp = null, string? dataCategory = null) =>
            ZeroTrustPolicy.AuthorizeInboundRequest(
                new InboundAuthRequest(
                    Boundary: AuthBoundary.Gateway,
                    IsLoopback: false,
                    IsHttps: true,
                    ForwardedProto: "https",
                    HasGatewayDeviceHeader: false,
                    HasValidLocalLaunchCredential: false,
                    AuthMethod: authMethod,
                    Method: ctx.Request.Method,
                    App: "node",
                    LibraryId: null,
                    SubPath: subPath,
                    SourceApp: sourceApp,
                    DataCategory: dataCategory,
                    IsDraining: _drain?.RefusingNewWork == true,
                    PeerListenerPaused: _updates?.PeerListenerPause is not null),
                policy,
                device,
                now);

        if (string.Equals(subPath, "/health", StringComparison.Ordinal) && HttpMethods.IsGet(ctx.Request.Method))
        {
            var auth = CheckNodeAuth();
            if (!auth.Allowed)
            {
                await NodeErrors.Write(ctx, auth.Status, auth.Code ?? "forbidden", auth.Message ?? "Access denied.");
                return;
            }
            var status = _drain?.RefusingNewWork == true ? "draining" : "ok";
            await ctx.Response.WriteAsJsonAsync(new NodeHost.Health(status, NodePaths.AppId, NodeHost.Version), NodeJson.Options);
            return;
        }

        if (string.Equals(subPath, "/v1/status", StringComparison.Ordinal) && HttpMethods.IsGet(ctx.Request.Method) && _pool is not null)
        {
            var auth = CheckNodeAuth();
            if (!auth.Allowed)
            {
                await NodeErrors.Write(ctx, auth.Status, auth.Code ?? "forbidden", auth.Message ?? "Access denied.");
                return;
            }
            await ctx.Response.WriteAsJsonAsync(new
            {
                node = _pool.GetLocalHardwareStatus(),
                pool = _pool.GetPoolStatus(),
                remoteCompute = policy.Capabilities.AcceptCompute.Enabled,
                paused = _pool.Pause.IsPaused,
                updateStatus = _updates?.CurrentStatus,
            }, NodeJson.Options);
            return;
        }

        if (string.Equals(subPath, "/v1/admin/update", StringComparison.Ordinal) && HttpMethods.IsPost(ctx.Request.Method))
        {
            // Enforce allowRemoteAdmin.enabled && active admin:update grant (Bearer + desktop/node kind).
            var auth = CheckNodeAuth();
            if (!auth.Allowed)
            {
                await NodeErrors.Write(ctx, auth.Status, auth.Code ?? "forbidden", auth.Message ?? "Access denied.");
                return;
            }
            if (_updates is null)
            {
                await NodeErrors.Write(ctx, 503, "updates_unavailable", "Update service is not attached on this Minnex Node.");
                return;
            }

            AdminUpdateRequest? req = null;
            if (ctx.Request.ContentLength > 0 || ctx.Request.Headers.TransferEncoding.Count > 0)
            {
                try
                {
                    var strictJson = new JsonSerializerOptions(NodeJson.Options)
                    {
                        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                    };
                    req = await ctx.Request.ReadFromJsonAsync<AdminUpdateRequest>(strictJson, ctx.RequestAborted);
                }
                catch (JsonException e)
                {
                    await NodeErrors.Write(ctx, 400, "invalid_input",
                        $"Admin update request only accepts optional targetVersion (client URLs are never trusted): {e.Message}");
                    return;
                }
                catch (InvalidOperationException)
                {
                    await NodeErrors.Write(ctx, 400, "invalid_input", "Request body must be JSON.");
                    return;
                }
            }

            var callerOpId = ctx.Items.TryGetValue(WorkAdmissionTracker.OperationIdItemKey, out var rawId) && rawId is Guid g
                ? g
                : (Guid?)null;
            var result = await _updates.ApplyRemoteUpdateAsync(req?.TargetVersion, ctx.RequestAborted, callerOperationId: callerOpId);
            ctx.Response.StatusCode = result.HttpStatus;
            if (result.HttpStatus is >= 200 and <= 299)
            {
                await ctx.Response.WriteAsJsonAsync(new
                {
                    status = result.Status,
                    message = result.Message,
                    installedVersion = result.InstalledVersion,
                    targetVersion = result.TargetVersion,
                    canSelfUpdate = result.CanSelfUpdate,
                    installKind = result.InstallKind,
                    manualCommand = result.ManualCommand,
                    drained = result.Drained,
                    swapped = result.Swapped,
                    migrationSnapshotDir = result.MigrationSnapshotDir,
                    transactionId = result.TransactionId,
                }, NodeJson.Options, ctx.RequestAborted);
            }
            else
            {
                await ctx.Response.WriteAsJsonAsync(new
                {
                    error = new
                    {
                        code = result.Code ?? "update_failed",
                        message = result.Message ?? "Remote update failed.",
                        hint = result.ManualCommand,
                    },
                    status = result.Status,
                    installedVersion = result.InstalledVersion,
                    targetVersion = result.TargetVersion,
                    canSelfUpdate = result.CanSelfUpdate,
                    installKind = result.InstallKind,
                    manualCommand = result.ManualCommand,
                    rolledBack = result.RolledBack,
                }, NodeJson.Options, ctx.RequestAborted);
            }
            return;
        }

        if (string.Equals(subPath, "/v1/library/analyze", StringComparison.Ordinal) && HttpMethods.IsPost(ctx.Request.Method) && _pool is not null)
        {
            // Fast pre-body gate so revoked, unconfirmed, or non-compute devices get exact 403 before body parsing.
            if (string.Equals(device.MigrationState, MigrationStates.LegacyPendingConfirmation, StringComparison.Ordinal))
            {
                await NodeErrors.Write(ctx, 403, "legacy_confirmation_required",
                    "This legacy paired device must be confirmed in host Settings before it can access Minnex.");
                return;
            }
            if (!policy.Capabilities.AcceptCompute.Enabled)
            {
                await NodeErrors.Write(ctx, 403, "capability_disabled", "Inbound compute is disabled on this computer.");
                return;
            }
            if (!device.Grants.Any(g => g.IsActiveAt(now) && string.Equals(g.Type, GrantTypes.ComputeSubmit, StringComparison.Ordinal)))
            {
                await NodeErrors.Write(ctx, 403, "grant_missing", "This device does not hold an active compute:submit grant.");
                return;
            }

            try
            {
                var body = await WorkEndpoints.Read<JsonObject>(ctx, "a library.analyze request");
                var request = LibraryAnalyzeContract.ParseJson(body, requireExplicitMetadata: true);

                var auth = CheckNodeAuth(request.SourceApp, request.DataCategory);
                if (!auth.Allowed)
                {
                    await NodeErrors.Write(ctx, auth.Status, auth.Code ?? "forbidden", auth.Message ?? "Access denied.");
                    return;
                }

                var devTok = _cancellationHub.DeviceToken(device.Id);
                var grantTok = _cancellationHub.GrantToken(auth.GrantId!);
                var acceptTok = _cancellationHub.AcceptComputeToken();
                var inboundAuth = new InboundComputeAuthContext(
                    DeviceId: device.Id,
                    CapturedDeviceGeneration: device.Generation,
                    CapturedHubDeviceGeneration: devTok.Generation,
                    GrantId: auth.GrantId!,
                    CapturedGrantGeneration: auth.GrantGeneration ?? 1,
                    CapturedHubGrantGeneration: grantTok.Generation,
                    CapturedAcceptGeneration: acceptTok.Generation,
                    SourceApp: request.SourceApp,
                    DataCategory: request.DataCategory);

                var response = await _pool.AnalyzeLocalAsync(request, isRemoteRequest: true, ctx.RequestAborted, inboundAuth);
                await ctx.Response.WriteAsJsonAsync(LibraryAnalyzeContract.ToJson(response), NodeJson.Options);
            }
            catch (NodeFailure failure)
            {
                await NodeErrors.Write(ctx, failure.Status, failure.Code, failure.Message, failure.Hint);
            }
            catch (ModelUnavailableException unavailable)
            {
                var (status, code, message, hint) = WorkEndpoints.DescribeModelUnavailable(unavailable);
                await NodeErrors.Write(ctx, status, code, message, hint);
            }
            return;
        }

        if (string.Equals(subPath, "/v1/packs", StringComparison.Ordinal) && HttpMethods.IsGet(ctx.Request.Method) && _packs is not null)
        {
            var auth = CheckNodeAuth();
            if (!auth.Allowed)
            {
                await NodeErrors.Write(ctx, auth.Status, auth.Code ?? "forbidden", auth.Message ?? "Access denied.");
                return;
            }
            await WritePeerPackListAsync(ctx, _packs.List);
            return;
        }

        if (string.Equals(subPath, "/v1/packs/ensure", StringComparison.Ordinal) && HttpMethods.IsPost(ctx.Request.Method) && _packs is not null)
        {
            var auth = CheckNodeAuth();
            if (!auth.Allowed)
            {
                await NodeErrors.Write(ctx, auth.Status, auth.Code ?? "forbidden", auth.Message ?? "Access denied.");
                return;
            }
            await HandlePeerPacksEnsureAsync(ctx, _packs);
            return;
        }

        await NodeErrors.Write(ctx, 404, "not_found", $"No gateway route {ctx.Request.Method} /node{subPath}.");
    }

    internal static void UseHostAndOriginChecks(IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var host = context.Request.Host.Value;
            if (string.IsNullOrWhiteSpace(host) || host.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
            {
                await NodeErrors.Write(context, 421, "invalid_host", "A valid Host header is required.");
                return;
            }

            var expectedScheme = context.Request.IsHttps ? "https" : "http";
            if (!Uri.TryCreate($"{expectedScheme}://{host}", UriKind.Absolute, out var hostUri)
                || string.IsNullOrWhiteSpace(hostUri.Host))
            {
                await NodeErrors.Write(context, 421, "invalid_host", "The Host header is not a valid host authority.");
                return;
            }

            var origin = context.Request.Headers.Origin.ToString();
            if (origin.Length > 0)
            {
                if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri)
                    || !string.Equals(originUri.Scheme, expectedScheme, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(originUri.Host, hostUri.Host, StringComparison.OrdinalIgnoreCase)
                    || originUri.Port != hostUri.Port)
                {
                    await NodeErrors.Write(context, 403, "invalid_origin", "The Origin header must match the gateway origin.");
                    return;
                }
            }

            await next();
        });

    static bool IsComputeBatchRoute(string appId, string subPath, string method) =>
        string.Equals(appId, "node", StringComparison.Ordinal)
        && HttpMethods.IsPost(method)
        && (string.Equals(subPath, "/v1/library/analyze", StringComparison.Ordinal)
            || string.Equals(subPath, "/v1/pool/analyze", StringComparison.Ordinal));

    static PartitionedRateLimiter<string> CreateTokenBucketLimiter(int permitLimit, TimeSpan window) =>
        PartitionedRateLimiter.Create<string, string>(key =>
            RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permitLimit,
                Window = window,
                QueueLimit = 0,
                AutoReplenishment = true,
            }));

    static async ValueTask<bool> TryAcquireRateLimitAsync(
        HttpContext ctx,
        PartitionedRateLimiter<string>? limiter,
        string partitionKey)
    {
        if (limiter is null) return true;
        using var lease = limiter.AttemptAcquire(partitionKey);
        if (lease.IsAcquired) return true;
        var retryAfterSeconds = lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
            ? Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds))
            : 1;
        ctx.Response.Headers.RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await NodeErrors.Write(ctx, StatusCodes.Status429TooManyRequests, "rate_limited",
            "Too many requests. Please retry after the Retry-After interval.");
        return false;
    }

    internal static void UseGatewayErrors(IApplicationBuilder app) =>
        app.UseExceptionHandler(error => error.Run(context =>
        {
            var ex = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>()?.Error;
            if (ex is Microsoft.AspNetCore.Http.BadHttpRequestException { StatusCode: 413 })
                return NodeErrors.Write(context, 413, "too_large", "The body is larger than 1 GiB.");
            if (ex is not null)
                Console.Error.WriteLine($"[gateway] unhandled {context.Request.Method} {context.Request.Path}: {ex}");
            return NodeErrors.Write(context, 500, "internal", "Minnex Node gateway failed on this request.");
        }));

    internal static async Task WritePeerPackListAsync(HttpContext ctx, Func<IReadOnlyList<PackView>> list)
    {
        PeerPackSummary[] items;
        try
        {
            items = list()
                .Select(p => new PeerPackSummary(p.Id, p.Title, p.Kind, p.State, p.Active, p.Manifest.TotalBytes, p.License, p.Acceptance, p.Install))
                .ToArray();
        }
        catch (PackException e)
        {
            await NodeErrors.Write(ctx, e.Status, e.Code, e.Message, e.Hint);
            return;
        }
        catch (ArgumentException)
        {
            await NodeErrors.Write(ctx, 500, "pack_store_failed", "The pack store could not list packs.");
            return;
        }
        await ctx.Response.WriteAsJsonAsync(new ItemList<PeerPackSummary>(items), NodeJson.Options);
    }

    static async Task HandlePeerPacksEnsureAsync(HttpContext ctx, PackStore packs)
    {
        const int MaxEnsurePackIds = 64;
        EnsurePacksRequest? req;
        try
        {
            var strictJson = new JsonSerializerOptions(NodeJson.Options)
            {
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            };
            req = await ctx.Request.ReadFromJsonAsync<EnsurePacksRequest>(strictJson, ctx.RequestAborted);
        }
        catch (JsonException e)
        {
            await NodeErrors.Write(ctx, 400, "invalid_input", $"Request body is not valid: {e.Message}");
            return;
        }
        catch (InvalidOperationException)
        {
            await NodeErrors.Write(ctx, 400, "invalid_input", "Request body must be JSON.");
            return;
        }

        if (req?.PackIds is null || req.PackIds.Count == 0)
        {
            await NodeErrors.Write(ctx, 400, "invalid_input", "packIds must contain at least one catalog pack id.");
            return;
        }
        if (req.PackIds.Count > MaxEnsurePackIds)
        {
            await NodeErrors.Write(ctx, 400, "invalid_input", $"packIds exceeds the maximum of {MaxEnsurePackIds} entries.");
            return;
        }

        var orderedIds = new List<string>(req.PackIds.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rawId in req.PackIds)
        {
            if (string.IsNullOrWhiteSpace(rawId))
            {
                await NodeErrors.Write(ctx, 400, "invalid_input", "packIds must not contain empty entries.");
                return;
            }
            var trimmed = rawId.Trim();
            if (!packs.IsCatalogPack(trimmed))
            {
                await NodeErrors.Write(ctx, 400, "invalid_input", $"Unknown catalog pack '{trimmed}'.");
                return;
            }
            if (seen.Add(trimmed))
                orderedIds.Add(trimmed);
        }

        var outcomes = new List<PeerPackEnsureItem>(orderedIds.Count);
        var anyInProgress = false;
        try
        {
            foreach (var id in orderedIds)
            {
                var view = packs.Get(id);
                switch (view.State)
                {
                    case "installed":
                        outcomes.Add(new PeerPackEnsureItem(id, "installed", "none", view.Active));
                        break;
                    case "installing":
                        anyInProgress = true;
                        outcomes.Add(new PeerPackEnsureItem(id, "installing", "already_installing", view.Install?.Version ?? view.Manifest.Version));
                        break;
                    case "needs-acceptance":
                        outcomes.Add(new PeerPackEnsureItem(id, "needs_acceptance", "needs_acceptance", view.Manifest.Version));
                        break;
                    case "refused":
                        outcomes.Add(new PeerPackEnsureItem(id, "refused", "refused", view.Manifest.Version));
                        break;
                    default:
                        var started = packs.StartInstall(id, null);
                        anyInProgress = true;
                        outcomes.Add(new PeerPackEnsureItem(id, started.State, "started", started.Install?.Version ?? started.Manifest.Version));
                        break;
                }
            }
        }
        catch (PackException e)
        {
            await NodeErrors.Write(ctx, e.Status, e.Code, e.Message, e.Hint);
            return;
        }
        catch (ArgumentException)
        {
            await NodeErrors.Write(ctx, 400, "invalid_input", "The pack store refused one of the requested packs.");
            return;
        }

        ctx.Response.StatusCode = anyInProgress ? StatusCodes.Status202Accepted : StatusCodes.Status200OK;
        await ctx.Response.WriteAsJsonAsync(new ItemList<PeerPackEnsureItem>(outcomes), NodeJson.Options, ctx.RequestAborted);
    }

    internal static readonly TimeSpan PersistentSessionCookieMaxAge = TimeSpan.FromDays(400);

    internal static string ResolveGatewayHost(
        IPAddress bindIp,
        bool tailscaleOnly,
        string? tailscaleDnsName,
        string? localMdnsHost,
        IReadOnlyList<HostAddressCandidate>? reachableAddresses)
    {
        if (tailscaleOnly)
            return !string.IsNullOrWhiteSpace(tailscaleDnsName) ? tailscaleDnsName : HostAddresses.PreferredLanHost(bindIp, reachableAddresses);

        var isWildcard = bindIp.Equals(IPAddress.Any) || bindIp.Equals(IPAddress.IPv6Any);
        if (!isWildcard)
        {
            return HostAddresses.IsTailscaleAddress(bindIp) && !string.IsNullOrWhiteSpace(tailscaleDnsName)
                ? tailscaleDnsName
                : HostAddresses.PreferredLanHost(bindIp, reachableAddresses);
        }

        var reachable = reachableAddresses ?? [];
        var hasLanCandidate = reachable.Any(c => string.Equals(c.Kind, "lan", StringComparison.Ordinal));
        var normalizedMdns = HostAddresses.NormalizeLocalMdnsHost(localMdnsHost);
        if (hasLanCandidate && normalizedMdns is not null)
            return normalizedMdns;
        if (!hasLanCandidate && !string.IsNullOrWhiteSpace(tailscaleDnsName))
            return tailscaleDnsName;

        return HostAddresses.PreferredLanHost(bindIp, reachable);
    }

    internal static string AppCookieName(string appId) => $"minnex_{appId}_gw";
    internal const string GatewayCookieName = "minnex_gw";

    static CookieOptions CreateSessionCookieOptions(string path) => new()
    {
        HttpOnly = true,
        Secure = true,
        SameSite = SameSiteMode.Lax,
        Path = path,
        IsEssential = true,
        MaxAge = PersistentSessionCookieMaxAge,
    };

    internal static string DetectDeviceLabelFromHeaders(string? userAgent, string? secChUaModel)
    {
        if (!string.IsNullOrWhiteSpace(secChUaModel))
        {
            var unquoted = secChUaModel.Trim().Trim('"').Trim();
            if (unquoted.Length > 0 && !string.Equals(unquoted, "K", StringComparison.Ordinal))
                return NetworkStateStore.SanitizeDeviceLabel(unquoted, "Web browser");
        }

        var ua = userAgent ?? "";
        if (ua.Contains("iPad", StringComparison.OrdinalIgnoreCase))
            return "iPad";
        if (ua.Contains("iPhone", StringComparison.OrdinalIgnoreCase))
            return "iPhone";

        if (ua.Contains("Android", StringComparison.OrdinalIgnoreCase))
        {
            var androidModel = ExtractAndroidModelFromUserAgent(ua);
            if (!string.IsNullOrEmpty(androidModel))
                return NetworkStateStore.SanitizeDeviceLabel(androidModel, "Android");
            var androidBrowser = DetectBrowserName(ua);
            return androidBrowser is not null ? $"Android {androidBrowser}" : "Android";
        }

        string? os = null;
        if (ua.Contains("Macintosh", StringComparison.OrdinalIgnoreCase)
            || ua.Contains("Mac OS X", StringComparison.OrdinalIgnoreCase))
            os = "Mac";
        else if (ua.Contains("Windows", StringComparison.OrdinalIgnoreCase))
            os = "Windows";
        else if (ua.Contains("CrOS", StringComparison.OrdinalIgnoreCase))
            os = "Chromebook";
        else if (ua.Contains("Linux", StringComparison.OrdinalIgnoreCase))
            os = "Linux";

        var browser = DetectBrowserName(ua);
        if (os is not null && browser is not null) return $"{os} {browser}";
        if (os is not null) return os;
        return browser ?? "Web browser";
    }

    static string? ExtractAndroidModelFromUserAgent(string ua)
    {
        var idx = ua.IndexOf("Android", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var closeParen = ua.IndexOf(')', idx);
        if (closeParen < 0) return null;
        var segment = ua[idx..closeParen];
        var parts = segment.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return null;
        var candidate = parts[^1];
        var buildIdx = candidate.IndexOf(" Build/", StringComparison.OrdinalIgnoreCase);
        if (buildIdx >= 0) candidate = candidate[..buildIdx].Trim();
        if (candidate.Length == 0
            || string.Equals(candidate, "K", StringComparison.Ordinal)
            || string.Equals(candidate, "Mobile", StringComparison.OrdinalIgnoreCase)
            || candidate.StartsWith("wv", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return candidate;
    }

    static string? DetectBrowserName(string ua)
    {
        if (ua.Contains("Edg/", StringComparison.OrdinalIgnoreCase)
            || ua.Contains("EdgA/", StringComparison.OrdinalIgnoreCase)
            || ua.Contains("EdgiOS/", StringComparison.OrdinalIgnoreCase))
            return "Edge";
        if (ua.Contains("OPR/", StringComparison.OrdinalIgnoreCase)
            || ua.Contains("Opera", StringComparison.OrdinalIgnoreCase))
            return "Opera";
        if (ua.Contains("Firefox/", StringComparison.OrdinalIgnoreCase)
            || ua.Contains("FxiOS/", StringComparison.OrdinalIgnoreCase))
            return "Firefox";
        if (ua.Contains("Chrome/", StringComparison.OrdinalIgnoreCase)
            || ua.Contains("CriOS/", StringComparison.OrdinalIgnoreCase))
            return "Chrome";
        if (ua.Contains("Safari/", StringComparison.OrdinalIgnoreCase))
            return "Safari";
        return null;
    }

    static string ResolveBrowserPairTargetApp(string? requestedApp, IReadOnlyList<string> sharedApps)
    {
        if (!string.IsNullOrWhiteSpace(requestedApp)
            && MinnexApps.IsAppId(requestedApp)
            && !string.Equals(requestedApp, "node", StringComparison.Ordinal))
        {
            return requestedApp;
        }
        if (sharedApps.Contains("home", StringComparer.Ordinal))
            return "home";
        if (sharedApps.Count > 0)
            return sharedApps[0];
        return "photos";
    }

    static string FormatAppTitle(string appId) => appId switch
    {
        "photos" => "Minnex Photos",
        "home" => "Minnex Home",
        "study" => "Minnex Study",
        "conversations" => "Minnex Conversations",
        _ => "Minnex " + char.ToUpperInvariant(appId[0]) + appId[1..],
    };

    static string? ExtractBearerToken(HttpRequest request)
    {
        var auth = request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        return auth.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && auth.Length > prefix.Length
            ? auth[prefix.Length..].Trim()
            : null;
    }

    static bool IsBrowserHtmlNavigation(HttpRequest request, string appId, string subPath)
    {
        if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
            return false;
        if (string.Equals(appId, "node", StringComparison.Ordinal))
            return false;
        if (string.Equals(subPath, "/api", StringComparison.OrdinalIgnoreCase)
            || subPath.StartsWith("/api/", StringComparison.OrdinalIgnoreCase))
            return false;
        if (request.Headers.Authorization.Count > 0)
            return false;
        var accept = request.Headers.Accept.ToString();
        return accept.Contains("text/html", StringComparison.OrdinalIgnoreCase);
    }

    sealed record PairStartRequest(string PA, string? DeviceLabel, string? DeviceKind, string? Protocol = null, string? Mlkem768Ek = null, string? InviteId = null);
    sealed record PairFinishRequest(string SessionId, string Confirmation, string? Protocol = null);
    sealed record AdminUpdateRequest(string? TargetVersion = null);
    sealed record PairRedeemRequest(string? Code, string? DeviceName, string? DeviceKind, string? App, string? Label = null, string? InviteId = null);
    sealed record PairSessionCookieRequest(string? App, string? LibraryId = null);
    sealed record EnsurePacksRequest(IReadOnlyList<string>? PackIds);
}

public sealed record PeerPackSummary(
    string Id,
    string Title,
    string Kind,
    string State,
    string? Active,
    long TotalBytes,
    Minnex.Node.Runtime.PackLicense License,
    PackAcceptance Acceptance,
    InstallProgress? Install);

public sealed record PeerPackEnsureItem(
    string Id,
    string State,
    string Action,
    string? Version);

public sealed class NetworkGatewayHostedService(
    NetworkGatewayService gateway,
    ILogger<NetworkGatewayHostedService> logger) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!ZeroTrustPolicy.ShouldRunHttpsListener(gateway.CurrentPolicy)) return;
        await gateway.StartIfEnabledAsync(cancellationToken);
        if (gateway.IsListening)
        {
            logger.LogInformation("Minnex Node HTTPS gateway listens at {Url} (TLS: {Mode}).",
                gateway.GatewayUrl, gateway.TlsMode);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => gateway.StopAsync();
}

public sealed record GatewayRateLimitOptions(
    int DevicePermitLimit,
    TimeSpan DeviceWindow,
    int PairIpPermitLimit,
    TimeSpan PairIpWindow,
    int ComputePermitLimit = 3600,
    TimeSpan? ComputeWindow = null)
{
    public TimeSpan EffectiveComputeWindow => ComputeWindow ?? TimeSpan.FromMinutes(1);

    public static readonly GatewayRateLimitOptions Default = new(
        DevicePermitLimit: 6000,
        DeviceWindow: TimeSpan.FromMinutes(1),
        PairIpPermitLimit: 30,
        PairIpWindow: TimeSpan.FromMinutes(1),
        ComputePermitLimit: 3600,
        ComputeWindow: TimeSpan.FromMinutes(1));
}

public sealed record NetworkSettingsUpdate(
    bool? Enabled = null,
    int? Port = null,
    bool ClearPort = false,
    string? BindAddress = null,
    bool ClearBindAddress = false,
    bool? RemoteCompute = null,
    string? TlsCertPath = null,
    string? TlsKeyPath = null,
    bool ClearTls = false,
    string? ComputerName = null,
    bool? TailscaleEnabled = null,
    bool? TailscaleOnly = null,
    bool? RequireHttps = null,
    bool? SendComputeEnabled = null,
    bool? AllowRemoteAdmin = null,
    IReadOnlyDictionary<string, ShareAppEntry>? ShareApps = null);

public sealed record NetworkStatusView(
    bool Enabled,
    bool Listening,
    int? Port,
    string? BindAddress,
    string? GatewayUrl,
    string ComputerName,
    string TlsMode,
    bool TrustedByDefault,
    bool RemoteCompute,
    PairingManager.PairingStatusView Pairing,
    IReadOnlyList<PairedDeviceView> Devices,
    bool MdnsActive,
    bool TailscaleEnabled = false,
    bool TailscaleOnly = false,
    bool RequireHttps = true,
    string? TlsProtocol = null,
    string? TlsKeyExchangeGroup = null,
    bool PostQuantumTlsActive = false,
    string PairingProtocol = Spake2.PairingProtocolV2,
    IReadOnlyList<BoundEndpointView>? BoundEndpoints = null,
    string? LastError = null,
    bool KeepsResident = false);

public sealed record PairingAddressOption(
    string Address,
    string Kind,
    string GatewayUrl,
    string PairUrl,
    string QrSvg,
    string? Label = null,
    string? ViewerUrl = null,
    string? ViewerPairUrl = null,
    string? ViewerQrSvg = null);

public sealed record PairSessionResponse(
    string WindowId,
    string InviteId,
    string Code,
    DateTime ExpiresAt,
    int RemainingAttempts,
    string GatewayUrl,
    string PairUrl,
    string QrAscii,
    string ComputerName,
    string TlsMode,
    bool TrustedByDefault,
    bool RemoteCompute = false,
    string? QrSvg = null,
    IReadOnlyList<PairingAddressOption>? Addresses = null,
    bool RequireHttps = true,
    string UsageMode = InviteUsageModes.SingleUse,
    int RedemptionCount = 0,
    IReadOnlyList<ApprovedGrantTemplate>? ApprovedGrants = null);
