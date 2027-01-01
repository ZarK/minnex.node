using System.Net;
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
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Tjalve.Minnex.Storage;

namespace Minnex.Node.Host.Network;

/// <summary>
/// Manages the single shared HTTPS (TLS 1.3) network gateway for Minnex.Node.
/// When network sharing is off (default), zero TCP sockets are opened and zero mDNS packets are sent.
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
    readonly Func<IPAddress?> _tailscaleAddress;
    readonly Func<string?> _localMdnsHost;
    readonly GatewayRateLimitOptions _rateLimits;
    readonly Func<bool, SslProtocols?, (string? TlsProtocol, string? TlsKeyExchangeGroup, bool PostQuantumTlsActive)> _tlsInfoResolver;
    readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    NodeSettings _settings;
    WebApplication? _gatewayApp;
    GatewayTlsMaterial? _tls;
    PartitionedRateLimiter<string>? _deviceRateLimiter;
    PartitionedRateLimiter<string>? _computeRateLimiter;
    PartitionedRateLimiter<string>? _ipRateLimiter;
    int? _listeningPort;
    int? _listeningHttpPort;
    string? _listeningBindAddress;
    string? _localMdnsHostName;
    string? _gatewayUrl;
    SslProtocols? _lastObservedTlsProtocol;
    ComputePoolManager? _pool;
    PackStore? _packs;
    NodeUpdateService? _updates;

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
        Func<bool, SslProtocols?, (string? TlsProtocol, string? TlsKeyExchangeGroup, bool PostQuantumTlsActive)>? tlsInfoResolver = null)
    {
        _paths = paths;
        _settings = settings;
        _time = time ?? TimeProvider.System;
        _devices = devices ?? (() => NodeDevices.Current);
        _excludedRanges = excludedRanges;
        _tailscaleAddress = tailscaleAddress ?? HostAddresses.GetTailscaleAddress;
        _localMdnsHost = localMdnsHost ?? HostAddresses.ResolveLocalMdnsHost;
        _rateLimits = rateLimits ?? GatewayRateLimitOptions.Default;
        _tlsInfoResolver = tlsInfoResolver ?? ((listening, observed) => TlsDefaults.DescribeGatewayTls(listening, observed));
        StateStore = new NetworkStateStore(paths.State, _time, defaultComputerName);
        _tlsManager = new GatewayTlsManager(paths.State, _time, tailscale);
        _proxy = new GatewayProxy(paths.Apps, startAppOnDemand);
        _mdns = new OnDemandMdnsAdvertiser(mdnsPacketSink);
        Pairing = new PairingManager(
            StateStore,
            _time,
            onWindowOpened: _ => StartMdnsIfListening(),
            onWindowClosed: () => _mdns.Stop());
    }

    public NetworkStateStore StateStore { get; }
    public PairingManager Pairing { get; }
    public OnDemandMdnsAdvertiser Mdns => _mdns;

    public bool KeepsResident => _settings.Network.KeepsResident;
    public bool IsListening => _gatewayApp is not null;
    public int? ListeningPort => _listeningPort;
    public int? ListeningHttpPort => _listeningHttpPort;
    public string? GatewayUrl => _gatewayUrl;
    public string TlsMode => _tls?.Mode ?? "inactive";
    public bool TrustedByDefault => _tls?.TrustedByDefault ?? false;
    public string? ServerCertSha256 => _tls?.ServerCertSha256;
    public NodeSettings CurrentSettings => _settings;

    /// <summary>Attaches the host's compute pool so authenticated peer calls to /node/v1/* serve live hardware and library.analyze.</summary>
    public void AttachComputePool(ComputePoolManager pool) => _pool = pool;

    /// <summary>Attaches the host's pack store so authenticated peer calls to /node/v1/packs/* inspect and ensure catalog packs.</summary>
    public void AttachPackStore(PackStore packs) => _packs = packs;

    /// <summary>Attaches the host's update service for /node/v1/status forwarding, /node/v1/admin/update, and pausePeerListenerUntilUpdated.</summary>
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
                    _settings.Save(_paths.Data);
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

    /// <summary>Starts the HTTPS gateway only if <c>settings.Network.Enabled</c> is true.</summary>
    public async Task StartIfEnabledAsync(CancellationToken ct = default)
    {
        if (!_settings.Network.Enabled) return;
        await EnsureListeningAsync(ct);
    }

    public async Task<NetworkStatusView> UpdateSettingsAsync(NetworkSettingsUpdate update, CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct);
        try
        {
            var current = _settings.Network;
            var nextEnabled = update.Enabled ?? current.Enabled;
            var nextRemoteCompute = update.RemoteCompute ?? current.RemoteCompute;
            var nextTailscaleEnabled = update.TailscaleEnabled ?? current.TailscaleEnabled;
            var nextTailscaleOnly = update.TailscaleOnly ?? current.TailscaleOnly;
            var nextRequireHttps = update.RequireHttps ?? current.RequireHttps;
            var nextPort = update.ClearPort ? null : (update.Port ?? current.Port);
            var nextBind = update.ClearBindAddress ? null : (update.BindAddress ?? current.BindAddress);
            var nextCert = update.ClearTls ? null : (update.TlsCertPath ?? current.TlsCertPath);
            var nextKey = update.ClearTls ? null : (update.TlsKeyPath ?? current.TlsKeyPath);

            if (nextPort is { } p) NetworkSettings.ValidatePort(p, "port");
            if (nextBind is not null && !IPAddress.TryParse(nextBind, out _))
                throw new NodeSettingsException($"bindAddress must be a valid IP address: {nextBind}");
            if ((nextCert is null) != (nextKey is null))
                throw new NodeSettingsException("tlsCertPath and tlsKeyPath must be configured together.");
            if (nextCert is not null && (!Path.IsPathFullyQualified(nextCert) || !Path.IsPathFullyQualified(nextKey!)))
                throw new NodeSettingsException("tlsCertPath and tlsKeyPath must be absolute paths.");

            if (update.ComputerName is not null)
            {
                var trimmed = update.ComputerName.Trim();
                if (trimmed.Length == 0 || trimmed.Length > 120 || trimmed.Any(char.IsControl))
                    throw new ArgumentException("Computer name must be 1-120 printable characters.");
            }

            var nextNetwork = new NetworkSettings(nextEnabled, nextPort, nextBind, nextRemoteCompute, nextCert, nextKey, nextTailscaleEnabled, nextTailscaleOnly, nextRequireHttps);
            var needsRestart = _gatewayApp is not null
                && (!nextEnabled
                    || nextPort != _listeningPort
                    || !string.Equals(nextBind ?? "0.0.0.0", _listeningBindAddress, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(nextCert, current.TlsCertPath, StringComparison.Ordinal)
                    || !string.Equals(nextKey, current.TlsKeyPath, StringComparison.Ordinal)
                    || nextTailscaleEnabled != current.TailscaleEnabled
                    || nextTailscaleOnly != current.TailscaleOnly
                    || nextRequireHttps != current.RequireHttps);

            NetworkSettings previousNetwork;
            lock (_settings.Gate)
            {
                previousNetwork = _settings.Network;
                _settings.Network = nextNetwork;
            }

            try
            {
                // Turning sharing off must also end any open pairing window so no code stays redeemable.
                if (!nextEnabled)
                    Pairing.CloseWindow();

                if (needsRestart)
                    await StopGatewayLockedAsync();

                if (nextEnabled && _gatewayApp is null)
                    await StartGatewayLockedAsync(ct);

                if (update.ComputerName is not null)
                    StateStore.SetComputerName(update.ComputerName);

                _settings.Save(_paths.Data);
            }
            catch
            {
                lock (_settings.Gate) _settings.Network = previousNetwork;
                throw;
            }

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
        CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct);
        try
        {
            NetworkSettings previousNetwork;
            var changedSettings = false;
            lock (_settings.Gate)
            {
                previousNetwork = _settings.Network;
                var nextRemoteCompute = enableRemoteCompute ? true : _settings.Network.RemoteCompute;
                if (!_settings.Network.Enabled || nextRemoteCompute != _settings.Network.RemoteCompute)
                {
                    _settings.Network = _settings.Network with
                    {
                        Enabled = true,
                        RemoteCompute = nextRemoteCompute,
                    };
                    changedSettings = true;
                }
            }

            try
            {
                if (_gatewayApp is null)
                    await StartGatewayLockedAsync(ct);
                if (changedSettings)
                    _settings.Save(_paths.Data);
            }
            catch
            {
                if (changedSettings)
                {
                    lock (_settings.Gate) _settings.Network = previousNetwork;
                }
                throw;
            }

            var window = Pairing.OpenWindow(duration);
            return BuildPairSessionResponse(window);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public PairSessionResponse? GetActivePairingSession()
    {
        if (_gatewayUrl is null) return null;
        var window = Pairing.GetActiveWindow();
        return window is null ? null : BuildPairSessionResponse(window);
    }

    PairSessionResponse BuildPairSessionResponse(PairingManager.ActivePairingWindow window)
    {
        var escapedCode = Uri.EscapeDataString(window.Code);
        var pairUrl = $"{_gatewayUrl}/pair?code={escapedCode}";
        var addresses = BuildPairingAddressOptions(escapedCode);
        var primaryQrSvg = addresses.FirstOrDefault(a => string.Equals(a.PairUrl, pairUrl, StringComparison.Ordinal))?.QrSvg
            ?? QrCode.RenderSvg(pairUrl);

        return new PairSessionResponse(
            window.WindowId,
            window.Code,
            window.ExpiresAt,
            window.RemainingAttempts,
            _gatewayUrl!,
            pairUrl,
            QrCode.RenderAscii(pairUrl),
            StateStore.ComputerName,
            TlsMode,
            TrustedByDefault,
            _settings.Network.RemoteCompute,
            primaryQrSvg,
            addresses,
            _listeningHttpPort,
            _settings.Network.RequireHttps);
    }

    public IReadOnlyList<PairingAddressOption> BuildPairingAddressOptions(string? escapedCode = null)
    {
        if (_listeningPort is not { } port)
            return [];

        var isWildcardBind = string.IsNullOrWhiteSpace(_listeningBindAddress)
            || string.Equals(_listeningBindAddress, "0.0.0.0", StringComparison.Ordinal)
            || string.Equals(_listeningBindAddress, "::", StringComparison.Ordinal);
        var isTailscaleBind = IPAddress.TryParse(_listeningBindAddress, out var boundIp)
            && HostAddresses.IsTailscaleAddress(boundIp);
        var includeTailscale = isWildcardBind || isTailscaleBind || _settings.Network.TailscaleEnabled || _settings.Network.TailscaleOnly;
        var tailscaleDns = includeTailscale ? _tls?.TailscaleDnsName : null;
        var tailscaleHttpsTrusted = _tls?.TailscaleHttpsTrusted == true && !string.IsNullOrWhiteSpace(tailscaleDns);
        var localMdnsHost = isWildcardBind && !_settings.Network.TailscaleOnly ? _localMdnsHostName : null;

        var candidates = (_settings.Network.TailscaleOnly || isTailscaleBind)
            ? HostAddresses.GetReachableAddresses().Where(c => string.Equals(c.Kind, "tailscale", StringComparison.Ordinal)).ToArray()
            : HostAddresses.GetReachableAddresses();

        return BuildPairingAddressOptionsForCandidates(
            port,
            _gatewayUrl,
            candidates,
            includeTailscale,
            tailscaleDns,
            escapedCode,
            _listeningHttpPort,
            _settings.Network.RequireHttps,
            tailscaleHttpsTrusted,
            localMdnsHost);
    }

    internal static IReadOnlyList<PairingAddressOption> BuildPairingAddressOptionsForCandidates(
        int port,
        string? gatewayUrl,
        IReadOnlyList<HostAddressCandidate> candidates,
        bool includeTailscale,
        string? tailscaleDnsName = null,
        string? escapedCode = null,
        int? httpPort = null,
        bool requireHttps = false,
        bool tailscaleHttpsTrusted = false,
        string? localMdnsHost = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = new List<(string Address, string Kind, string GatewayUrl, string PairUrl, string Medium, bool IsTrustedTailscaleDns)>();

        void AddEntry(string address, string kind, string rawGatewayUrl, string medium, bool isTrustedTailscaleDns = false, int? insertAt = null)
        {
            var normalized = rawGatewayUrl.TrimEnd('/');
            if (!seen.Add(normalized)) return;
            var pairUrl = escapedCode is null ? $"{normalized}/pair" : $"{normalized}/pair?code={escapedCode}";
            var entry = (address, kind, normalized, pairUrl, medium, isTrustedTailscaleDns);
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

        // Prefer the stable .local mDNS hostname as the primary LAN option when LAN candidates exist,
        // keeping raw LAN IPv4 addresses immediately after as explicit secondary fallbacks.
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

        var hasTrustedTsDns = includeTailscale && tailscaleHttpsTrusted && !string.IsNullOrWhiteSpace(tailscaleDnsName);
        if (includeTailscale && !string.IsNullOrWhiteSpace(tailscaleDnsName))
        {
            var tsInsertAt = !addedMdns && string.Equals(primaryKind, "tailscale", StringComparison.Ordinal) ? 0 : (int?)null;
            AddEntry(tailscaleDnsName, "tailscale", $"https://{tailscaleDnsName}:{port}", "Tailscale", isTrustedTailscaleDns: tailscaleHttpsTrusted, insertAt: tsInsertAt);
        }

        foreach (var candidate in candidates)
        {
            if (!string.Equals(candidate.Kind, "tailscale", StringComparison.Ordinal))
                continue;
            if (!includeTailscale || hasTrustedTsDns)
                continue;
            AddEntry(candidate.FormattedHost, "tailscale", $"https://{candidate.FormattedHost}:{port}", "Tailscale");
        }

        if (gatewayUri is not null && primaryKind is not null)
        {
            var primaryMedium = primaryKind == "tailscale" ? "Tailscale" : "Home network";
            var primaryIsTrustedTs = hasTrustedTsDns && string.Equals(gatewayUri.Host, tailscaleDnsName, StringComparison.OrdinalIgnoreCase);
            var insertIndex = addedMdns && string.Equals(primaryKind, "lan", StringComparison.Ordinal) ? 1 : 0;
            AddEntry(gatewayUri.Host, primaryKind, gatewayUrl!, primaryMedium, isTrustedTailscaleDns: primaryIsTrustedTs, insertAt: insertIndex);
        }

        var nonTailscaleCount = entries.Count(e => !string.Equals(e.Kind, "tailscale", StringComparison.Ordinal));
        var tailscaleCount = entries.Count(e => string.Equals(e.Kind, "tailscale", StringComparison.Ordinal));
        var options = new List<PairingAddressOption>(entries.Count);
        foreach (var e in entries)
        {
            string label;
            if (string.Equals(e.Kind, "tailscale", StringComparison.Ordinal))
            {
                label = tailscaleCount > 1 ? $"Tailscale ({e.Address})" : "Tailscale";
            }
            else if (nonTailscaleCount <= 1)
            {
                label = "Home network";
            }
            else
            {
                label = $"{e.Medium} ({e.Address})";
            }

            string viewerUrl;
            if (e.IsTrustedTailscaleDns)
            {
                viewerUrl = e.GatewayUrl;
            }
            else if (!requireHttps && httpPort is { } hp)
            {
                viewerUrl = $"http://{e.Address}:{hp}";
            }
            else
            {
                viewerUrl = e.GatewayUrl;
            }
            var viewerPairUrl = escapedCode is null ? $"{viewerUrl}/pair" : $"{viewerUrl}/pair?code={escapedCode}";
            var viewerQrSvg = string.Equals(viewerPairUrl, e.PairUrl, StringComparison.Ordinal)
                ? null
                : QrCode.RenderSvg(viewerPairUrl);
            var httpsQrSvg = QrCode.RenderSvg(e.PairUrl);

            options.Add(new PairingAddressOption(
                e.Address,
                e.Kind,
                e.GatewayUrl,
                e.PairUrl,
                httpsQrSvg,
                label,
                viewerUrl,
                viewerPairUrl,
                viewerQrSvg ?? httpsQrSvg));
        }

        return options;
    }

    public NetworkStatusView GetStatus()
    {
        var (tlsProtocol, tlsGroup, pqTlsActive) = _tlsInfoResolver(IsListening, _lastObservedTlsProtocol);
        return new(
            _settings.Network.Enabled,
            IsListening,
            _listeningPort ?? _settings.Network.Port ?? StateStore.GatewayPort,
            _listeningBindAddress ?? _settings.Network.BindAddress,
            _gatewayUrl,
            StateStore.ComputerName,
            TlsMode,
            TrustedByDefault,
            _settings.Network.RemoteCompute,
            Pairing.GetStatus(),
            StateStore.ListDevices(),
            _mdns.IsActive,
            _settings.Network.TailscaleEnabled,
            _settings.Network.TailscaleOnly,
            _settings.Network.RequireHttps ? null : (_listeningHttpPort ?? StateStore.HttpGatewayPort),
            _settings.Network.RequireHttps,
            tlsProtocol,
            tlsGroup,
            pqTlsActive,
            Spake2.PairingProtocolV2);
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync();
        try
        {
            Pairing.CloseWindow();
            await StopGatewayLockedAsync();
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _mdns.Dispose();
        _proxy.Dispose();
        _lifecycleGate.Dispose();
    }

    async Task EnsureListeningAsync(CancellationToken ct)
    {
        await _lifecycleGate.WaitAsync(ct);
        try
        {
            if (_gatewayApp is null)
                await StartGatewayLockedAsync(ct);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    async Task StartGatewayLockedAsync(CancellationToken ct)
    {
        var net = _settings.Network;
        IPAddress bindIp;
        if (net.BindAddress is not null)
        {
            bindIp = IPAddress.Parse(net.BindAddress);
        }
        else if (net.TailscaleOnly)
        {
            bindIp = _tailscaleAddress()
                ?? throw new NodeSettingsException("Tailscale-only bind mode requires an active Tailscale interface, but none was detected.");
        }
        else
        {
            bindIp = IPAddress.Any;
        }
        var excluded = _excludedRanges?.Invoke();
        int port;
        if (net.Port is { } explicitPort)
        {
            NetworkSettings.ValidatePort(explicitPort, "network.port");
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

        StateStore.SetGatewayPort(port);
        lock (_settings.Gate)
        {
            if (_settings.Network.Port != port)
            {
                _settings.Network = _settings.Network with { Port = port };
                _settings.Save(_paths.Data);
            }
        }

        int? httpPort = null;
        if (!net.RequireHttps)
        {
            var baseExcluded = excluded ?? GatewayPortSelector.ReadOsExcludedRanges();
            var httpExcluded = new List<GatewayPortSelector.PortRange>(baseExcluded.Count + 1) { new(port, port) };
            httpExcluded.AddRange(baseExcluded);
            var preferredHttp = StateStore.HttpGatewayPort is { } persistedHttp && persistedHttp != port
                ? persistedHttp
                : (int?)null;
            httpPort = GatewayPortSelector.SelectFreePort(bindIp, preferredPort: preferredHttp, excludedRanges: httpExcluded);
            StateStore.SetHttpGatewayPort(httpPort.Value);
        }

        var sanAddresses = HostAddresses.GetLocalAddresses().ToList();
        if (!bindIp.Equals(IPAddress.Any) && !bindIp.Equals(IPAddress.IPv6Any) && !sanAddresses.Contains(bindIp))
            sanAddresses.Add(bindIp);

        var resolvedLocalMdns = HostAddresses.NormalizeLocalMdnsHost(_localMdnsHost());
        var tls = _tlsManager.Resolve(_settings.Network, StateStore.ComputerName, sanAddresses, resolvedLocalMdns);
        WebApplication? app = null;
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
                        // On macOS, server-side .NET SslStream uses Apple SecureTransport (max TLS 1.2);
                        // allow TLS 1.2+ on macOS and keep strict TLS 1.3 on Windows/Linux.
                        https.SslProtocols = OperatingSystem.IsMacOS()
                            ? (SslProtocols.Tls12 | SslProtocols.Tls13)
                            : SslProtocols.Tls13;
                    });
                });
                if (httpPort is { } plainHttpPort)
                {
                    kestrel.Listen(bindIp, plainHttpPort, listen =>
                    {
                        listen.Protocols = HttpProtocols.Http1;
                    });
                }
            });

            _deviceRateLimiter = CreateTokenBucketLimiter(_rateLimits.DevicePermitLimit, _rateLimits.DeviceWindow);
            _computeRateLimiter = CreateTokenBucketLimiter(_rateLimits.ComputePermitLimit, _rateLimits.EffectiveComputeWindow);
            _ipRateLimiter = CreateTokenBucketLimiter(_rateLimits.PairIpPermitLimit, _rateLimits.PairIpWindow);

            app = builder.Build();
            UseGatewayErrors(app);
            UseHostAndOriginChecks(app);
            MapGatewayRoutes(app, tls);
            await app.StartAsync(ct);

            _gatewayApp = app;
            _tls = tls;
            _listeningPort = port;
            _listeningHttpPort = httpPort;
            _listeningBindAddress = bindIp.ToString();
            _localMdnsHostName = resolvedLocalMdns;
            var isWildcardBind = bindIp.Equals(IPAddress.Any) || bindIp.Equals(IPAddress.IPv6Any);
            var reachable = isWildcardBind ? HostAddresses.GetReachableAddresses() : null;
            var hostForUrl = ResolveGatewayHost(bindIp, net.TailscaleOnly, tls.TailscaleDnsName, resolvedLocalMdns, reachable);
            _gatewayUrl = $"https://{hostForUrl}:{port}";
        }
        catch
        {
            if (app is not null) await app.DisposeAsync();
            _deviceRateLimiter?.Dispose();
            _deviceRateLimiter = null;
            _computeRateLimiter?.Dispose();
            _computeRateLimiter = null;
            _ipRateLimiter?.Dispose();
            _ipRateLimiter = null;
            tls.Dispose();
            throw;
        }
    }

    async Task StopGatewayLockedAsync()
    {
        _mdns.Stop();
        if (_gatewayApp is { } app)
        {
            _gatewayApp = null;
            await app.StopAsync();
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
        _listeningHttpPort = null;
        _listeningBindAddress = null;
        _localMdnsHostName = null;
        _gatewayUrl = null;
        _lastObservedTlsProtocol = null;
    }

    void StartMdnsIfListening()
    {
        if (_listeningPort is not { } port || _gatewayUrl is null) return;
        var osSummary = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
        var hw = string.Join(", ", _devices().Select(d => d.Name).Distinct());
        if (string.IsNullOrWhiteSpace(hw)) hw = "CPU";
        var apps = _proxy.DiscoverAvailableApps();
        _mdns.Start(new MdnsAdvertisement(StateStore.ComputerName, _gatewayUrl, port, osSummary, hw, apps));
    }

    void MapGatewayRoutes(WebApplication app, GatewayTlsMaterial tls)
    {
        // Record negotiated TLS protocol version on incoming HTTPS connections for /v1/network/status visibility.
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.IsHttps)
            {
                var tlsFeature = ctx.Features.Get<ITlsHandshakeFeature>();
                if (tlsFeature is not null && tlsFeature.Protocol != SslProtocols.None)
                    _lastObservedTlsProtocol = tlsFeature.Protocol;
            }
            await next();
        });

        // Apply per-IP rate limiting on unauthenticated /pair/* routes (excluding /pair/session which is authenticated)
        // and pause unauthenticated pairing routes when pausePeerListenerUntilUpdated circuit breaker is active.
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "";
            if (path.StartsWith("/pair", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(path, "/pair/session", StringComparison.OrdinalIgnoreCase))
            {
                if (_updates?.PeerListenerPause is { } pause)
                {
                    await WriteNodeUpdateRequiredAsync(ctx, pause);
                    return;
                }
                var ipKey = $"ip:{ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";
                if (!await TryAcquireRateLimitAsync(ctx, _ipRateLimiter, ipKey))
                    return;
            }
            await next();
        });
        // 1. Browser / mobile pairing bootstrap page: redeems a pairing code into an HttpOnly session cookie
        //    and optionally offers local CA downloads on plain LAN (skipped when a trusted cert is active).
        app.MapGet("/pair", (HttpContext ctx) =>
        {
            if (ctx.Request.IsHttps)
                ctx.Response.Headers["Accept-CH"] = "Sec-CH-UA-Model, Sec-CH-UA-Platform";
            var apps = _proxy.DiscoverAvailableApps();
            var requestedApp = ctx.Request.Query["app"].ToString().Trim();
            var targetApp = ResolveBrowserPairTargetApp(requestedApp, apps);
            var rawCode = ctx.Request.Query["code"].ToString();
            if (string.IsNullOrWhiteSpace(rawCode)
                && !string.Equals(targetApp, "node", StringComparison.Ordinal)
                && ctx.Request.Cookies.TryGetValue(GatewayCookieName(ctx.Request.IsHttps), out var sharedCookie)
                && StateStore.AuthenticateToken(sharedCookie) is not null)
            {
                return Results.Redirect(targetApp == "home" ? "/" : $"/{targetApp}/", permanent: false);
            }
            var name = SecurityElement.Escape(StateStore.ComputerName) ?? "Minnex";
            var appTitle = FormatAppTitle(targetApp);
            var escapedAppTitle = SecurityElement.Escape(appTitle) ?? "Minnex";
            var prefillCode = FormatPrefillCode(rawCode);
            var escapedCode = SecurityElement.Escape(prefillCode) ?? "";
            var suggestedDeviceName = DetectDeviceLabelFromHeaders(
                ctx.Request.Headers.UserAgent.ToString(),
                ctx.Request.Headers["Sec-CH-UA-Model"].ToString());
            var escapedSuggestedName = SecurityElement.Escape(suggestedDeviceName) ?? "";
            var jsAppLiteral = JsonSerializer.Serialize(targetApp);
            var jsSuggestedNameLiteral = JsonSerializer.Serialize(suggestedDeviceName);
            var isTrustedHttps = tls.TrustedByDefault
                || (tls.TailscaleHttpsTrusted && ctx.Request.Host.Host.EndsWith(".ts.net", StringComparison.OrdinalIgnoreCase));
            var caSection = !ctx.Request.IsHttps
                ? ""
                : isTrustedHttps || tls.LocalRootCaDer is null
                    ? "<p class=\"ca-note\">Trusted HTTPS certificate is active. No certificate profile is needed.</p>"
                    : """
                      <details class="ca-box" id="ca-install">
                        <summary>Optional: Remove browser certificate warnings on this network</summary>
                        <p class="ca-copy">You do not need to install a certificate to connect right now. Install this computer's local certificate if you want browsers on this network to connect without warnings.</p>
                        <div class="ca-links">
                          <a class="ca-link" href="/pair/ca.mobileconfig" download="minnex-local-ca.mobileconfig">Download iPhone / iPad profile (.mobileconfig)</a>
                          <a class="ca-link" href="/pair/ca.cer" download="minnex-local-ca.cer">Download desktop CA certificate (.cer)</a>
                        </div>
                        <ol class="ca-steps">
                          <li>iPhone or iPad: download the profile, open Settings, tap Profile Downloaded, install it, then turn it on under General, About, Certificate Trust Settings.</li>
                          <li>Mac or Windows: open the .cer file and trust it in Keychain Access (macOS) or Trusted Root Certification Authorities (Windows).</li>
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
                        <input id="pair-code" name="code" type="text" value="{{escapedCode}}" placeholder="XXXX-XXXX" autocomplete="one-time-code" autocapitalize="characters" spellcheck="false" required />
                      </label>
                      <label for="device-name">
                        Device name
                        <input id="device-name" name="label" type="text" maxlength="64" value="{{escapedSuggestedName}}" placeholder="e.g. Emma's iPhone" autocomplete="off" />
                      </label>
                      <button id="pair-submit" type="submit">Connect and open {{escapedAppTitle}}</button>
                      <p id="pair-error" class="error" role="alert" hidden></p>
                    </form>
                    {{caSection}}
                  </main>
                  <script>
                    (function () {
                      var targetApp = {{jsAppLiteral}};
                      var autoDetectedName = {{jsSuggestedNameLiteral}};
                      var form = document.getElementById("pair-form");
                      var codeInput = document.getElementById("pair-code");
                      var nameInput = document.getElementById("device-name");
                      var submitBtn = document.getElementById("pair-submit");
                      var errorEl = document.getElementById("pair-error");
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

        // 2b. Browser / mobile direct pairing code redemption -> sets HttpOnly Secure app-scoped cookies.
        app.MapPost("/pair/redeem", async (HttpContext ctx) =>
        {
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
                redeemed = Pairing.RedeemCode(req.Code, effectiveLabel, req.DeviceKind);
            }
            catch (PairingManager.PairingException e)
            {
                return NodeErrors.Result(e.Status, e.Code, e.Message);
            }

            var availableApps = _proxy.DiscoverAvailableApps();
            var appId = ResolveBrowserPairTargetApp(requestedApp, availableApps);
            var cookieApps = new HashSet<string>(availableApps, StringComparer.Ordinal) { appId };
            cookieApps.Remove("node");

            var isHttps = ctx.Request.IsHttps;
            foreach (var a in cookieApps)
            {
                var cookiePath = a == "home" ? "/" : $"/{a}/";
                ctx.Response.Cookies.Append(AppCookieName(a, isHttps), redeemed.Token, CreateSessionCookieOptions(isHttps, cookiePath));
            }
            ctx.Response.Cookies.Append(GatewayCookieName(isHttps), redeemed.Token, CreateSessionCookieOptions(isHttps, "/"));

            var redirectUrl = appId == "home" ? "/" : $"/{appId}/";
            return Results.Json(new
            {
                ok = true,
                device = redeemed.Device,
                app = appId,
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
                apps = _proxy.DiscoverAvailableApps(),
            }, NodeJson.Options);
        });

        // 3. Hybrid PQC (minnex-pair-v2) & legacy SPAKE2 (minnex-pair-v1) pairing endpoints (strictly HTTPS only).
        app.MapPost("/pair/start", async (HttpContext ctx) =>
        {
            if (!ctx.Request.IsHttps)
                return NodeErrors.Result(403, "https_required", "Compute node pairing requires HTTPS.");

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
                        req.DeviceKind ?? "desktop");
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
                    var v1 = Pairing.StartHandshake(req.PA, req.DeviceLabel ?? "Paired device", req.DeviceKind ?? "browser");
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
                return NodeErrors.Result(403, "https_required", "Compute node pairing requires HTTPS.");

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
                // The bearer token never travels in clear: sealed under the SPAKE2 (v1) or hybrid SPAKE2+ML-KEM-768 (v2)
                // sealKey with the TLS certificate digest and session id bound as associated data.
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

        // 4. Exchange a valid paired-device Bearer token for an app-scoped Path=/<app>/ HttpOnly Secure cookie (HTTPS only).
        app.MapPost("/pair/session", async (HttpContext ctx) =>
        {
            if (!ctx.Request.IsHttps)
                return NodeErrors.Result(403, "https_required", "Session token exchange requires HTTPS.");
            var token = ExtractBearerToken(ctx.Request);
            var device = StateStore.AuthenticateToken(token);
            if (device is null)
                return NodeErrors.Result(401, "unauthorized", "A valid paired device token is required.");
            if (!await TryAcquireRateLimitAsync(ctx, _deviceRateLimiter, $"device:{device.Id}"))
                return Results.Empty;

            PairSessionCookieRequest? req;
            try { req = await ctx.Request.ReadFromJsonAsync<PairSessionCookieRequest>(NodeJson.Options, ctx.RequestAborted); }
            catch (JsonException) { return NodeErrors.Result(400, "invalid_json", "Request body must be valid JSON."); }
            var appId = req?.App ?? "home";
            if (!MinnexApps.IsAppId(appId))
                return NodeErrors.Result(400, "invalid_input", $"Unknown app id '{appId}'.");

            var cookiePath = appId == "home" ? "/" : $"/{appId}/";
            ctx.Response.Cookies.Append(AppCookieName(appId, isHttps: true), token!, CreateSessionCookieOptions(isHttps: true, cookiePath));
            if (!string.Equals(appId, "node", StringComparison.Ordinal))
            {
                ctx.Response.Cookies.Append(GatewayCookieName(isHttps: true), token!, CreateSessionCookieOptions(isHttps: true, "/"));
            }
            return Results.Json(new { app = appId, cookiePath }, NodeJson.Options);
        });

        // 5. All remaining routes: authenticate paired device token or app-scoped cookie, then proxy /<app>/!
        //    Use explicit "{**path}" instead of default "{*path:nonfile}" so static assets with dots (.css, .mjs, .woff2, .jpg) route through.
        app.MapFallback("{**path}", async (HttpContext ctx) =>
        {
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

            if (string.Equals(appId, "node", StringComparison.Ordinal) && !ctx.Request.IsHttps)
            {
                await NodeErrors.Write(ctx, 403, "https_required", "Minnex Node compute routes require HTTPS.");
                return;
            }

            // Redirect legacy /<app>/pair links to the gateway's unauthenticated /pair bootstrap page.
            if ((HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method))
                && string.Equals(subPath, "/pair", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(appId, "node", StringComparison.Ordinal))
            {
                var extra = ctx.Request.QueryString.HasValue ? ctx.Request.QueryString.Value!.TrimStart('?') : "";
                var target = ctx.Request.Query.ContainsKey("app")
                    ? (string.IsNullOrEmpty(extra) ? "/pair" : $"/pair?{extra}")
                    : (string.IsNullOrEmpty(extra)
                        ? $"/pair?app={Uri.EscapeDataString(appId)}"
                        : $"/pair?app={Uri.EscapeDataString(appId)}&{extra}");
                ctx.Response.Redirect(target, permanent: false);
                return;
            }

            // Redirect /<app> (no trailing slash) to /<app>/ before cookie auth: RFC 6265 §5.1.4 cookies with Path=/<app>/ are not sent on /<app>.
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
            var appCookie = ctx.Request.Cookies.TryGetValue(AppCookieName(appId, ctx.Request.IsHttps), out var c) ? c : null;
            var sharedCookie = !isNodeApp && ctx.Request.Cookies.TryGetValue(GatewayCookieName(ctx.Request.IsHttps), out var g) ? g : null;
            PairedDeviceView? device;
            var authenticatedViaAppCookie = false;
            if (bearer is not null)
            {
                device = StateStore.AuthenticateToken(bearer);
            }
            else
            {
                device = StateStore.AuthenticateToken(appCookie);
                if (device is not null)
                {
                    authenticatedViaAppCookie = true;
                }
                else if (sharedCookie is not null)
                {
                    device = StateStore.AuthenticateToken(sharedCookie);
                }
            }
            if (device is null)
            {
                if (IsBrowserHtmlNavigation(ctx.Request, appId, subPath))
                {
                    ctx.Response.Redirect($"/pair?app={Uri.EscapeDataString(appId)}", permanent: false);
                    return;
                }
                await NodeErrors.Write(ctx, 401, "unauthorized", "A valid paired device token or session cookie is required.");
                return;
            }
            var isComputeBatch = IsComputeBatchRoute(appId, subPath, ctx.Request.Method);
            var limiter = isComputeBatch ? _computeRateLimiter : _deviceRateLimiter;
            var keyPrefix = isComputeBatch ? "compute:" : "device:";
            if (!await TryAcquireRateLimitAsync(ctx, limiter, $"{keyPrefix}{device.Id}"))
                return;

            // pausePeerListenerUntilUpdated circuit breaker (Spec §4.2):
            // Blocks non-loopback compute and reverse-proxy routes with 503 node_update_required
            // while keeping authenticated /node/health, /node/v1/status, and /node/v1/admin/update reachable.
            if (_updates?.PeerListenerPause is { } pause
                && !IsAllowedWhilePeerListenerPaused(appId, subPath, ctx.Request.Method))
            {
                await WriteNodeUpdateRequiredAsync(ctx, pause);
                return;
            }

            if (isNodeApp)
            {
                await HandleNodeGatewayRoute(ctx, subPath, device, usedBearer: bearer is not null);
                return;
            }

            if (authenticatedViaAppCookie && appCookie is not null && !string.Equals(sharedCookie, appCookie, StringComparison.Ordinal))
            {
                ctx.Response.Cookies.Append(GatewayCookieName(ctx.Request.IsHttps), appCookie, CreateSessionCookieOptions(ctx.Request.IsHttps, "/"));
            }

            await _proxy.ForwardAsync(ctx, appId, subPath, ctx.RequestAborted, device.Id);
        });
    }

    static bool IsAllowedWhilePeerListenerPaused(string appId, string subPath, string method) =>
        string.Equals(appId, "node", StringComparison.Ordinal)
        && ((HttpMethods.IsGet(method) && (string.Equals(subPath, "/health", StringComparison.Ordinal)
                || string.Equals(subPath, "/v1/status", StringComparison.Ordinal)))
            || (HttpMethods.IsPost(method) && string.Equals(subPath, "/v1/admin/update", StringComparison.Ordinal)));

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

    async Task HandleNodeGatewayRoute(HttpContext ctx, string subPath, PairedDeviceView device, bool usedBearer)
    {
        if (string.Equals(subPath, "/health", StringComparison.Ordinal) && HttpMethods.IsGet(ctx.Request.Method))
        {
            await ctx.Response.WriteAsJsonAsync(new NodeHost.Health("ok", NodePaths.AppId, NodeHost.Version), NodeJson.Options);
            return;
        }
        if (string.Equals(subPath, "/v1/status", StringComparison.Ordinal) && HttpMethods.IsGet(ctx.Request.Method) && _pool is not null)
        {
            await ctx.Response.WriteAsJsonAsync(new
            {
                node = _pool.GetLocalHardwareStatus(),
                pool = _pool.GetPoolStatus(),
                remoteCompute = _settings.Network.RemoteCompute,
                paused = _pool.Pause.IsPaused,
                updateStatus = _updates?.CurrentStatus,
            }, NodeJson.Options);
            return;
        }
        if (string.Equals(subPath, "/v1/admin/update", StringComparison.Ordinal) && HttpMethods.IsPost(ctx.Request.Method))
        {
            // Strictly require a paired desktop/node device Bearer token; reject browser read-only sessions.
            if (!usedBearer || device.Kind is not ("desktop" or "node"))
            {
                await NodeErrors.Write(ctx, 403, "device_scope_forbidden",
                    "Remote node updates require a paired desktop device Bearer token.");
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

            var result = await _updates.ApplyRemoteUpdateAsync(req?.TargetVersion, ctx.RequestAborted);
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
            try
            {
                var body = await WorkEndpoints.Read<JsonObject>(ctx, "a library.analyze request");
                var request = LibraryAnalyzeContract.ParseJson(body);
                var response = await _pool.AnalyzeLocalAsync(request, isRemoteRequest: true, ctx.RequestAborted);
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
            if (!_settings.Network.RemoteCompute)
            {
                await NodeErrors.Write(ctx, 403, "remote_compute_disabled", "Remote AI jobs are disabled here.");
                return;
            }
            await WritePeerPackListAsync(ctx, _packs.List);
            return;
        }
        if (string.Equals(subPath, "/v1/packs/ensure", StringComparison.Ordinal) && HttpMethods.IsPost(ctx.Request.Method) && _packs is not null)
        {
            if (!_settings.Network.RemoteCompute)
            {
                await NodeErrors.Write(ctx, 403, "remote_compute_disabled", "Remote AI jobs are disabled here.");
                return;
            }
            await HandlePeerPacksEnsureAsync(ctx, _packs);
            return;
        }
        await NodeErrors.Write(ctx, 404, "not_found", $"No gateway route {ctx.Request.Method} /node{subPath}.");
    }

    /// <summary>Enforces fail-closed Host and Origin validation on every gateway route.</summary>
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

    /// <summary>Answers every unhandled gateway exception with a fixed JSON error and no exception detail.</summary>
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

    /// <summary>Writes the peer pack list, or the pack store error as a JSON error response.</summary>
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

    internal static string AppCookieName(string appId, bool isHttps) =>
        isHttps ? $"minnex_{appId}_gw" : $"minnex_{appId}_gw_http";

    internal static string GatewayCookieName(bool isHttps) =>
        isHttps ? "minnex_gw" : "minnex_gw_http";

    static CookieOptions CreateSessionCookieOptions(bool isHttps, string path) => new()
    {
        HttpOnly = true,
        Secure = isHttps,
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
        {
            os = "Mac";
        }
        else if (ua.Contains("Windows", StringComparison.OrdinalIgnoreCase))
        {
            os = "Windows";
        }
        else if (ua.Contains("CrOS", StringComparison.OrdinalIgnoreCase))
        {
            os = "Chromebook";
        }
        else if (ua.Contains("Linux", StringComparison.OrdinalIgnoreCase))
        {
            os = "Linux";
        }

        var browser = DetectBrowserName(ua);
        if (os is not null && browser is not null)
            return $"{os} {browser}";
        if (os is not null)
            return os;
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
        if (buildIdx >= 0)
            candidate = candidate[..buildIdx].Trim();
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
        {
            return "Edge";
        }
        if (ua.Contains("OPR/", StringComparison.OrdinalIgnoreCase)
            || ua.Contains("Opera", StringComparison.OrdinalIgnoreCase))
        {
            return "Opera";
        }
        if (ua.Contains("Firefox/", StringComparison.OrdinalIgnoreCase)
            || ua.Contains("FxiOS/", StringComparison.OrdinalIgnoreCase))
        {
            return "Firefox";
        }
        if (ua.Contains("Chrome/", StringComparison.OrdinalIgnoreCase)
            || ua.Contains("CriOS/", StringComparison.OrdinalIgnoreCase))
        {
            return "Chrome";
        }
        if (ua.Contains("Safari/", StringComparison.OrdinalIgnoreCase))
        {
            return "Safari";
        }
        return null;
    }

    static string ResolveBrowserPairTargetApp(string? requestedApp, IReadOnlyList<string> availableApps)
    {
        if (!string.IsNullOrWhiteSpace(requestedApp)
            && MinnexApps.IsAppId(requestedApp)
            && !string.Equals(requestedApp, "node", StringComparison.Ordinal))
        {
            return requestedApp;
        }
        if (availableApps.Contains("home", StringComparer.Ordinal))
            return "home";
        if (availableApps.Count > 0)
            return availableApps[0];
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

    static string FormatPrefillCode(string? rawCode)
    {
        if (string.IsNullOrWhiteSpace(rawCode)) return "";
        var clean = new string(rawCode.Trim().ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        if (clean.Length > 16) clean = clean[..16];
        return clean.Length == 8 ? $"{clean[..4]}-{clean[4..]}" : clean;
    }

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

    sealed record PairStartRequest(string PA, string? DeviceLabel, string? DeviceKind, string? Protocol = null, string? Mlkem768Ek = null);
    sealed record PairFinishRequest(string SessionId, string Confirmation, string? Protocol = null);
    sealed record AdminUpdateRequest(string? TargetVersion = null);
    sealed record PairRedeemRequest(string? Code, string? DeviceName, string? DeviceKind, string? App, string? Label = null);
    sealed record PairSessionCookieRequest(string? App);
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
        if (!gateway.CurrentSettings.Network.Enabled) return;
        await gateway.StartIfEnabledAsync(cancellationToken);
        logger.LogInformation("Minnex Node HTTPS gateway listens at {Url} (TLS: {Mode}).",
            gateway.GatewayUrl, gateway.TlsMode);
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
    bool? RequireHttps = null);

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
    int? HttpPort = null,
    bool RequireHttps = false,
    string? TlsProtocol = null,
    string? TlsKeyExchangeGroup = null,
    bool PostQuantumTlsActive = false,
    string PairingProtocol = Spake2.PairingProtocolV2);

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
    int? HttpPort = null,
    bool RequireHttps = false);
