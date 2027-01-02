using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Network;
using Tjalve.Minnex.Storage.Security;

namespace Minnex.Node.Host.Pool;

/// <summary>Snapshot of the local AI job pause state ("1 hour", "Until resumed", or active).</summary>
public sealed record PauseStatusView(
    bool Paused,
    string Mode,
    DateTime? PausedUntil,
    double? RemainingSeconds);

/// <summary>Persisted Scope 2 local worker state stored in <c>compute-pool.json</c> (mode <c>0600</c>).</summary>
public sealed record PersistedLocalWorkerState(
    bool Enabled = true,
    bool Paused = false,
    DateTime? PausedUntil = null);

/// <summary>
/// Captured inbound authorization snapshot verified BOTH at admission and again AFTER waiting on
/// <c>_localExecutionGate</c> so disabled/revoked/rotated work never starts inference (Spec §7.2).
/// </summary>
public sealed record InboundComputeAuthContext(
    string DeviceId,
    long CapturedDeviceGeneration,
    long CapturedHubDeviceGeneration,
    string GrantId,
    long CapturedGrantGeneration,
    long CapturedHubGrantGeneration,
    long CapturedAcceptGeneration,
    string SourceApp,
    string DataCategory);

/// <summary>
/// Thread-safe Scope 2 pause state for local AI jobs, shared by both the HTTP API and the platform tray adapter,
/// with durable persistence across restarts.
/// </summary>
public sealed class PauseControl(TimeProvider? time = null)
{
    readonly TimeProvider _time = time ?? TimeProvider.System;
    readonly object _gate = new();

    bool _paused;
    DateTime? _pausedUntil;
    long _pauseGeneration = 1;
    Action<bool, DateTime?>? _persist;

    public event Action? Changed;

    /// <summary>Monotonic counter incremented whenever pause is activated, preventing queued work resurrection across rapid pause/resume.</summary>
    public long PauseGeneration
    {
        get { lock (_gate) return _pauseGeneration; }
    }

    internal void AttachPersistence(Action<bool, DateTime?> persist, bool initialPaused, DateTime? initialPausedUntil)
    {
        lock (_gate)
        {
            _persist = persist;
            _paused = initialPaused;
            _pausedUntil = initialPausedUntil;
            RefreshLocked();
        }
    }

    public bool IsPaused
    {
        get
        {
            lock (_gate)
            {
                RefreshLocked();
                return _paused;
            }
        }
    }

    internal (bool Paused, DateTime? PausedUntil) SnapshotRaw()
    {
        lock (_gate)
        {
            RefreshLocked();
            return (_paused, _pausedUntil);
        }
    }

    public PauseStatusView PauseFor(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero || duration > TimeSpan.FromDays(30))
            throw NodeFailure.Invalid("Pause duration must be between 1 second and 30 days.", "durationMinutes");
        PauseStatusView view;
        lock (_gate)
        {
            var prevPaused = _paused;
            var prevUntil = _pausedUntil;
            var now = _time.GetUtcNow().UtcDateTime;
            _paused = true;
            _pausedUntil = now + duration;
            _pauseGeneration++;
            try { _persist?.Invoke(_paused, _pausedUntil); }
            catch
            {
                _paused = prevPaused;
                _pausedUntil = prevUntil;
                throw;
            }
            view = BuildViewLocked(now);
        }
        Changed?.Invoke();
        return view;
    }

    public PauseStatusView PauseIndefinitely()
    {
        PauseStatusView view;
        lock (_gate)
        {
            var prevPaused = _paused;
            var prevUntil = _pausedUntil;
            var now = _time.GetUtcNow().UtcDateTime;
            _paused = true;
            _pausedUntil = null;
            _pauseGeneration++;
            try { _persist?.Invoke(_paused, _pausedUntil); }
            catch
            {
                _paused = prevPaused;
                _pausedUntil = prevUntil;
                throw;
            }
            view = BuildViewLocked(now);
        }
        Changed?.Invoke();
        return view;
    }

    public PauseStatusView Resume()
    {
        PauseStatusView view;
        lock (_gate)
        {
            var prevPaused = _paused;
            var prevUntil = _pausedUntil;
            var now = _time.GetUtcNow().UtcDateTime;
            _paused = false;
            _pausedUntil = null;
            try { _persist?.Invoke(_paused, _pausedUntil); }
            catch
            {
                _paused = prevPaused;
                _pausedUntil = prevUntil;
                throw;
            }
            view = BuildViewLocked(now);
        }
        Changed?.Invoke();
        return view;
    }

    public PauseStatusView GetStatus()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            RefreshLocked(now);
            return BuildViewLocked(now);
        }
    }

    void RefreshLocked(DateTime? now = null)
    {
        if (!_paused || _pausedUntil is null) return;
        var current = now ?? _time.GetUtcNow().UtcDateTime;
        if (current >= _pausedUntil.Value)
        {
            _paused = false;
            _pausedUntil = null;
        }
    }

    PauseStatusView BuildViewLocked(DateTime now)
    {
        if (!_paused) return new PauseStatusView(false, "active", null, null);
        if (_pausedUntil is null) return new PauseStatusView(true, "indefinite", null, null);
        var remaining = Math.Max(0, (_pausedUntil.Value - now).TotalSeconds);
        return new PauseStatusView(true, "timed", _pausedUntil, Math.Round(remaining, 1));
    }
}

/// <summary>Persisted configuration for a paired peer Node in the compute pool.</summary>
public sealed record PoolPeerConfig(
    string Id,
    string Name,
    string BaseUrl,
    string BearerToken,
    string? TlsCertSha256 = null,
    bool Enabled = true,
    IReadOnlyList<string>? IpAddresses = null,
    string? OperatingSystem = null,
    string? CpuModel = null,
    int? CpuCores = null,
    string? GpuModel = null,
    long? GpuVramBytes = null,
    double? InitialMsPerItem = null,
    long? SystemMemoryBytes = null);

/// <summary>Public status view of one Node (local or paired peer) in the compute pool; never exposes credentials.</summary>
public sealed record PoolNodeView(
    string Id,
    bool IsLocal,
    string ComputerName,
    IReadOnlyList<string> IpAddresses,
    string OperatingSystem,
    string CpuModel,
    int CpuCores,
    string? GpuModel,
    long? GpuVramBytes,
    bool Enabled,
    bool Online,
    string State,
    string? ActiveStage,
    string? WarmModel,
    double ItemsPerSecond,
    int InFlightItems,
    long CompletedItems,
    string? LastError = null,
    long? SystemMemoryBytes = null);

/// <summary>Combined status of the multi-Node compute pool reported in /v1/pool, /v1/status, and /v1/queue.</summary>
public sealed record ComputePoolStatusView(
    string LocalNodeId,
    bool AllowRemoteCompute,
    PauseStatusView Pause,
    double CombinedItemsPerSecond,
    int RemainingQueueItems,
    double? EstimatedRemainingSeconds,
    IReadOnlyList<string> ActiveStages,
    IReadOnlyList<PoolNodeView> Nodes,
    bool LocalWorkerEnabled = true);

/// <summary>Result of a pool-scheduled batch analysis, including per-node distribution stats.</summary>
public sealed record PoolAnalyzeResponse(
    IReadOnlyList<LibraryAnalyzeItemResult> Results,
    IReadOnlyList<ModelUsed> Models,
    IReadOnlyDictionary<string, int> ItemsByNode,
    int FailoverRequeues);

/// <summary>Exception raised when calling a remote peer Node.</summary>
public sealed class PeerNodeException(bool retryable, int? statusCode, string code, string message, Exception? inner = null, TimeSpan? retryAfter = null)
    : Exception(message, inner)
{
    public bool Retryable { get; } = retryable;
    public int? StatusCode { get; } = statusCode;
    public string Code { get; } = code;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

/// <summary>Transport client used by <see cref="ComputePoolManager"/> to run <c>library.analyze</c> on paired peer Nodes.</summary>
public interface IPeerAnalysisClient : IDisposable
{
    Task<LibraryAnalyzeResponse> AnalyzeAsync(PoolPeerConfig peer, LibraryAnalyzeRequest request, CancellationToken ct);
}

/// <summary>Optional extended peer client interface supporting live pre-send authorization checks before every candidate retry.</summary>
public interface IGuardedPeerAnalysisClient : IPeerAnalysisClient
{
    Task<LibraryAnalyzeResponse> AnalyzeAsync(
        PoolPeerConfig peer,
        LibraryAnalyzeRequest request,
        Func<bool>? preSendGuard,
        CancellationToken ct);
}

/// <summary>
/// Production HTTPS (TLS 1.3) peer client with paired Bearer authentication, leaf certificate SHA-256 pinning,
/// live pre-send re-verification on every failover candidate, and strict response validation.
/// </summary>
public sealed class HttpPeerAnalysisClient(TimeSpan? requestTimeout = null, int maxResponseBytes = 32 * 1024 * 1024)
    : IGuardedPeerAnalysisClient
{
    readonly TimeSpan _timeout = requestTimeout ?? TimeSpan.FromSeconds(60);
    readonly int _maxResponseBytes = maxResponseBytes;
    readonly object _clientsGate = new();
    readonly Dictionary<string, HttpClient> _clients = new(StringComparer.Ordinal);
    readonly Dictionary<string, string> _lastWorkingBaseUrl = new(StringComparer.Ordinal);
    bool _disposed;

    const int MaxFallbackCandidates = 8;

    public Task<LibraryAnalyzeResponse> AnalyzeAsync(PoolPeerConfig peer, LibraryAnalyzeRequest request, CancellationToken ct) =>
        AnalyzeAsync(peer, request, preSendGuard: null, ct);

    public async Task<LibraryAnalyzeResponse> AnalyzeAsync(
        PoolPeerConfig peer,
        LibraryAnalyzeRequest request,
        Func<bool>? preSendGuard,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();
        if (preSendGuard is not null && !preSendGuard())
            throw new OperationCanceledException("Outbound peer authorization or membership changed before serialization.", ct);

        var peerKey = GetPeerKey(peer);
        string? cachedBaseUrl;
        lock (_clientsGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _lastWorkingBaseUrl.TryGetValue(peerKey, out cachedBaseUrl);
        }

        var candidates = BuildCandidateBaseUrls(peer, cachedBaseUrl);
        var payloadJson = LibraryAnalyzeContract.ToJson(request).ToJsonString(NodeJson.Options);
        PeerNodeException? lastFailure = null;
        var failures = new List<string>(candidates.Count);

        foreach (var baseUrl in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (preSendGuard is not null && !preSendGuard())
                throw new OperationCanceledException("Outbound peer authorization or membership changed before send.", ct);

            var client = GetClient(baseUrl, peer.TlsCertSha256);
            var url = $"{baseUrl}/node/v1/library/analyze";
            using var message = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payloadJson, Encoding.UTF8, "application/json"),
                Version = client.DefaultRequestVersion,
                VersionPolicy = client.DefaultVersionPolicy,
            };
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", peer.BearerToken);

            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            requestCts.CancelAfter(_timeout);
            var requestToken = requestCts.Token;

            HttpResponseMessage response;
            string body;
            try
            {
                response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, requestToken);
                using (response)
                {
                    RecordWorkingBaseUrl(peerKey, baseUrl);
                    body = await ReadBoundedStringAsync(response.Content, _maxResponseBytes, peer.Id, requestToken);
                    if (!response.IsSuccessStatusCode)
                    {
                        var status = (int)response.StatusCode;
                        var code = TryReadErrorCode(body) ?? $"http_{status}";
                        var errMsg = TryReadErrorMessage(body) ?? $"Peer '{peer.Id}' returned HTTP {status}.";
                        var retryable = status != 409 && !string.Equals(code, "model_mismatch", StringComparison.Ordinal);
                        TimeSpan? retryAfter = null;
                        if (response.Headers.RetryAfter is { } ra)
                        {
                            if (ra.Delta is { } delta && delta > TimeSpan.Zero)
                                retryAfter = delta;
                            else if (ra.Date is { } date)
                            {
                                var remaining = date - DateTimeOffset.UtcNow;
                                if (remaining > TimeSpan.Zero) retryAfter = remaining;
                            }
                        }
                        throw new PeerNodeException(retryable, status, code, errMsg, retryAfter: retryAfter);
                    }
                }
            }
            catch (PeerNodeException)
            {
                throw;
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
            {
                var msg = $"{baseUrl}: timed out";
                failures.Add(msg);
                lastFailure = new PeerNodeException(retryable: true, statusCode: null, "peer_timeout", $"Peer '{peer.Id}' timed out ({string.Join("; ", failures)}).", e);
                continue;
            }
            catch (HttpRequestException e)
            {
                var msg = $"{baseUrl}: {e.Message}";
                failures.Add(msg);
                lastFailure = new PeerNodeException(retryable: true, statusCode: null, "peer_unreachable", $"Peer '{peer.Id}' is unreachable ({string.Join("; ", failures)}).", e);
                continue;
            }
            catch (IOException e)
            {
                var msg = $"{baseUrl}: {e.Message}";
                failures.Add(msg);
                lastFailure = new PeerNodeException(retryable: true, statusCode: null, "peer_disconnected", $"Peer '{peer.Id}' disconnected mid-response ({string.Join("; ", failures)}).", e);
                continue;
            }

            try
            {
                var json = JsonNode.Parse(body) as JsonObject;
                var parsed = LibraryAnalyzeContract.ParseResponse(json);
                LibraryAnalyzeContract.ValidateResponse(request, parsed);
                return parsed;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or LibraryAnalyzeValidationException)
            {
                throw new PeerNodeException(retryable: true, statusCode: 502, "invalid_peer_response", $"Peer '{peer.Id}' returned an invalid response: {e.Message}", e);
            }
        }

        throw lastFailure ?? new PeerNodeException(retryable: true, statusCode: null, "peer_unreachable", $"Peer '{peer.Id}' has no reachable addresses.");
    }

    internal static IReadOnlyList<string> BuildCandidateBaseUrls(PoolPeerConfig peer, string? preferredBaseUrl = null)
    {
        var primary = peer.BaseUrl.Trim().TrimEnd('/');
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<string>();

        void Add(string candidate)
        {
            var normalized = candidate.Trim().TrimEnd('/');
            if (normalized.Length > 0 && seen.Add(normalized))
                ordered.Add(normalized);
        }

        Add(primary);

        if (Uri.TryCreate(primary, UriKind.Absolute, out var primaryUri))
        {
            var primaryIsLoopback = IPAddress.TryParse(primaryUri.Host.Trim('[', ']'), out var primaryIp) && IPAddress.IsLoopback(primaryIp);
            var port = primaryUri.IsDefaultPort ? 443 : primaryUri.Port;
            foreach (var rawIp in peer.IpAddresses ?? [])
            {
                if (ordered.Count >= MaxFallbackCandidates + 1) break;
                if (string.IsNullOrWhiteSpace(rawIp)) continue;
                var trimmed = rawIp.Trim().Trim('[', ']');
                if (!IPAddress.TryParse(trimmed, out var ip)) continue;
                if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) continue;
                if (IPAddress.IsLoopback(ip) && !primaryIsLoopback) continue;
                if (ip.AddressFamily == AddressFamily.InterNetwork)
                {
                    var b = ip.GetAddressBytes();
                    if (b.Length == 4 && b[0] == 169 && b[1] == 254) continue;
                }
                else if (ip.AddressFamily == AddressFamily.InterNetworkV6 && ip.IsIPv6LinkLocal)
                {
                    continue;
                }
                else if (ip.AddressFamily is not (AddressFamily.InterNetwork or AddressFamily.InterNetworkV6))
                {
                    continue;
                }

                var host = ip.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip.ToString();
                Add($"https://{host}:{port}");
            }
        }

        if (!string.IsNullOrWhiteSpace(preferredBaseUrl))
        {
            var normalizedPreferred = preferredBaseUrl.Trim().TrimEnd('/');
            var idx = ordered.FindIndex(u => string.Equals(u, normalizedPreferred, StringComparison.OrdinalIgnoreCase));
            if (idx > 0)
            {
                ordered.RemoveAt(idx);
                ordered.Insert(0, normalizedPreferred);
            }
        }

        return ordered;
    }

    static string GetPeerKey(PoolPeerConfig peer) => $"{peer.Id}|{peer.TlsCertSha256 ?? ""}";

    void RecordWorkingBaseUrl(string peerKey, string baseUrl)
    {
        lock (_clientsGate)
        {
            if (!_disposed)
                _lastWorkingBaseUrl[peerKey] = baseUrl;
        }
    }

    static async Task<string> ReadBoundedStringAsync(HttpContent content, int maxBytes, string peerId, CancellationToken ct)
    {
        if (content.Headers.ContentLength is { } len && len > maxBytes)
            throw new PeerNodeException(retryable: true, statusCode: 502, "peer_response_too_large", $"Peer '{peerId}' response exceeded {maxBytes} bytes.");

        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        long total = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0) break;
            total += read;
            if (total > maxBytes)
                throw new PeerNodeException(retryable: true, statusCode: 502, "peer_response_too_large", $"Peer '{peerId}' response exceeded {maxBytes} bytes.");
            ms.Write(buffer, 0, read);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    HttpClient GetClient(string baseUrl, string? tlsCertSha256)
    {
        var key = $"{baseUrl.TrimEnd('/')}|{tlsCertSha256 ?? ""}";
        lock (_clientsGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_clients.TryGetValue(key, out var existing)) return existing;
            if (_clients.Count >= 64)
                throw new PeerNodeException(retryable: true, statusCode: 429, "peer_client_limit", "Maximum cached peer connections reached.");

            var handler = new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(2),
                ConnectTimeout = TimeSpan.FromSeconds(5),
                EnableMultipleHttp2Connections = true,
                SslOptions =
                {
                    EnabledSslProtocols = SslProtocols.None,
                },
            };
            if (!string.IsNullOrWhiteSpace(tlsCertSha256))
            {
                var expectedBytes = Convert.FromHexString(tlsCertSha256);
                handler.SslOptions.RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert is null) return false;
                    var actual = SHA256.HashData(cert.GetRawCertData());
                    return CryptographicOperations.FixedTimeEquals(actual, expectedBytes);
                };
            }
            var created = new HttpClient(handler, disposeHandler: true)
            {
                Timeout = _timeout,
                DefaultRequestVersion = HttpVersion.Version20,
                DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
            };
            _clients[key] = created;
            return created;
        }
    }

    static string? TryReadErrorCode(string body)
    {
        try { return (string?)JsonNode.Parse(body)?["error"]?["code"]; }
        catch (JsonException) { return null; }
    }

    static string? TryReadErrorMessage(string body)
    {
        try { return (string?)JsonNode.Parse(body)?["error"]?["message"]; }
        catch (JsonException) { return null; }
    }

    public void Dispose()
    {
        HttpClient[] toDispose;
        lock (_clientsGate)
        {
            if (_disposed) return;
            _disposed = true;
            toDispose = [.. _clients.Values];
            _clients.Clear();
            _lastWorkingBaseUrl.Clear();
        }
        foreach (var client in toDispose) client.Dispose();
    }
}

/// <summary>
/// Coordinates multi-Node batch scheduling (SEFT), priority preemption, pre-serialization outbound privacy gating
/// across all 7 <c>DataCategory</c> values, persisted Scope 2 local worker pause/disable, post-semaphore re-authorization,
/// <see cref="SecurityCancellationHub"/> generation enforcement, stale completion rejection, strict output validation,
/// cross-chunk model parity, and <see cref="WorkAdmissionTracker"/> drain tracking.
/// </summary>
public sealed class ComputePoolManager : IDisposable
{
    public const string LocalNodeId = "local";
    const double DefaultGpuMsPerItem = 45.0;
    const double DefaultCpuMsPerItem = 240.0;
    const double EwmaAlpha = 0.35;
    const int MaxChunkSize = 4;
    static readonly TimeSpan PeerOfflineCooldown = TimeSpan.FromSeconds(30);
    static readonly TimeSpan DefaultRateLimitBackoff = TimeSpan.FromSeconds(5);
    static readonly TimeSpan MaxRateLimitBackoff = TimeSpan.FromMinutes(5);

    readonly string _statePath;
    readonly ILibraryAnalysisEngine _localEngine;
    readonly IPeerAnalysisClient _peerClient;
    readonly NetworkGatewayService _gateway;
    readonly PauseControl _pause;
    readonly IHardwareProbe _hardwareProbe;
    readonly Func<IReadOnlyList<NodeDevice>> _devices;
    readonly TimeProvider _time;
    readonly WorkAdmissionTracker _workTracker;
    readonly SecurityCancellationHub _cancellationHub;
    readonly bool _ownsPeerClient;

    readonly object _gate = new();
    readonly SemaphoreSlim _localExecutionGate = new(1, 1);
    readonly CancellationTokenSource _disposeCts = new();
    readonly Dictionary<string, PoolNodeState> _nodes = new(StringComparer.Ordinal);
    readonly List<PendingChunk> _pendingQueue = [];
    readonly Action _onPauseChanged;
    long _nextSequence;
    long _localWorkerGeneration = 1;
    bool _localWorkerEnabled = true;
    bool _disposed;

    public ComputePoolManager(
        string stateDirectory,
        ILibraryAnalysisEngine localEngine,
        NetworkGatewayService gateway,
        PauseControl pause,
        Func<IReadOnlyList<NodeDevice>> devices,
        IHardwareProbe? hardwareProbe = null,
        IPeerAnalysisClient? peerClient = null,
        TimeProvider? time = null,
        double? localInitialMsPerItem = null,
        WorkAdmissionTracker? workTracker = null,
        SecurityCancellationHub? cancellationHub = null)
    {
        _statePath = Path.Combine(stateDirectory, "compute-pool.json");
        _localEngine = localEngine;
        _gateway = gateway;
        _pause = pause;
        _devices = devices;
        _hardwareProbe = hardwareProbe ?? new DefaultHardwareProbe();
        _ownsPeerClient = peerClient is null;
        _peerClient = peerClient ?? new HttpPeerAnalysisClient();
        _time = time ?? TimeProvider.System;
        _workTracker = workTracker ?? gateway.WorkTracker;
        _cancellationHub = cancellationHub ?? gateway.CancellationHub;

        var hw = _hardwareProbe.Probe(_devices());
        var defaultMs = localInitialMsPerItem ?? (hw.GpuModel is not null ? DefaultGpuMsPerItem : DefaultCpuMsPerItem);
        _nodes[LocalNodeId] = new PoolNodeState(
            Id: LocalNodeId,
            IsLocal: true,
            Config: null,
            EwmaMsPerItem: defaultMs,
            HasMeasuredSpeed: localInitialMsPerItem.HasValue);

        var persistedLocal = LoadState();
        _localWorkerEnabled = persistedLocal.Enabled;
        _pause.AttachPersistence(
            (paused, pausedUntil) =>
            {
                lock (_gate) SaveStateLocked(pausedOverride: paused, pausedUntilOverride: pausedUntil);
            },
            persistedLocal.Paused,
            persistedLocal.PausedUntil);

        _onPauseChanged = () =>
        {
            lock (_gate)
            {
                if (!_disposed) SchedulePendingLocked();
            }
        };
        _pause.Changed += _onPauseChanged;
    }

    public PauseControl Pause => _pause;

    public bool AllowRemoteCompute => _gateway.CurrentPolicy.Capabilities.AcceptCompute.Enabled;

    public bool LocalWorkerEnabled
    {
        get { lock (_gate) return _localWorkerEnabled; }
    }

    public async Task<bool> SetRemoteComputeAsync(bool enabled, CancellationToken ct = default)
    {
        await _gateway.UpdateSettingsAsync(
            new NetworkSettingsUpdate(RemoteCompute: enabled),
            ct);
        return AllowRemoteCompute;
    }

    /// <summary>Persists Scope 2 local worker enabled/disabled state across restarts (Finding 4, Spec §6.1).</summary>
    public PoolNodeView SetLocalWorkerEnabled(bool enabled)
    {
        lock (_gate)
        {
            var previous = _localWorkerEnabled;
            _localWorkerEnabled = enabled;
            if (!enabled) _localWorkerGeneration++;
            try
            {
                SaveStateLocked();
            }
            catch
            {
                _localWorkerEnabled = previous;
                throw;
            }
            SchedulePendingLocked();
            return BuildNodeViewLocked(_nodes[LocalNodeId], _hardwareProbe.Probe(_devices()));
        }
    }

    /// <summary>
    /// Executes a single-node local analysis call (used by /v1/library/analyze and /node/v1/library/analyze).
    /// Re-verifies authorization, monotonic generations, Scope 2 local worker enabled, and pause state
    /// strictly AFTER acquiring <c>_localExecutionGate</c> so queued waiters never start inference after revocation or pause.
    /// </summary>
    public async Task<LibraryAnalyzeResponse> AnalyzeLocalAsync(
        LibraryAnalyzeRequest request,
        bool isRemoteRequest,
        CancellationToken ct,
        InboundComputeAuthContext? inboundAuth = null)
    {
        LibraryAnalyzeContract.ValidateUniqueRequestIds(request.Items);

        using var workHandle = _workTracker.Track(WorkKind.ComputeJob, out _);

        // Capture Scope 2 local worker & pause generations BEFORE waiting on _localExecutionGate so rapid
        // disable/re-enable or pause/resume cannot resurrect queued waiters (Finding 5, QUBE Finding #5).
        long capturedLocalGen;
        long capturedPauseGen;
        lock (_gate)
        {
            capturedLocalGen = _localWorkerGeneration;
            capturedPauseGen = _pause.PauseGeneration;
        }

        // Pre-wait authorization and Scope 2 checks.
        VerifyLocalExecutionAllowed(isRemoteRequest, inboundAuth, capturedLocalGen, capturedPauseGen);

        CancellationTokenSource? linkedCts = null;
        var effectiveCt = ct;
        if (isRemoteRequest)
        {
            var acceptTok = _cancellationHub.AcceptComputeToken();
            if (inboundAuth is not null)
            {
                if (acceptTok.Generation != inboundAuth.CapturedAcceptGeneration)
                    throw new NodeFailure(403, "capability_disabled", "Inbound compute capability changed before execution.");
                var devTok = _cancellationHub.DeviceToken(inboundAuth.DeviceId);
                if (devTok.Generation != inboundAuth.CapturedHubDeviceGeneration)
                    throw new NodeFailure(401, "unauthorized", "Device authorization changed before execution.");
                var grantTok = _cancellationHub.GrantToken(inboundAuth.GrantId);
                if (grantTok.Generation != inboundAuth.CapturedHubGrantGeneration)
                    throw new NodeFailure(403, "grant_missing", "Grant authorization changed before execution.");
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, acceptTok.Token, devTok.Token, grantTok.Token);
            }
            else
            {
                linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, acceptTok.Token);
            }
            effectiveCt = linkedCts.Token;
        }

        try
        {
            var stageLabel = string.Join("+", request.Stages);
            var models = _localEngine.ModelsForStages(request.Stages);
            var warmModel = models.FirstOrDefault()?.Id;

            try
            {
                await _localExecutionGate.WaitAsync(effectiveCt);
            }
            catch (OperationCanceledException) when (isRemoteRequest && !ct.IsCancellationRequested)
            {
                // Translate security cancellation during semaphore wait into the exact live denial code.
                VerifyLocalExecutionAllowed(isRemoteRequest: true, inboundAuth, capturedLocalGen, capturedPauseGen);
                throw new NodeFailure(403, "capability_disabled", "Inbound compute request was canceled by host security policy.");
            }

            try
            {
                // Mandatory post-wait re-verification BEFORE invoking inference (Spec §7.2, Finding 5)!
                if (effectiveCt.IsCancellationRequested)
                {
                    if (isRemoteRequest && !ct.IsCancellationRequested)
                    {
                        VerifyLocalExecutionAllowed(isRemoteRequest: true, inboundAuth, capturedLocalGen, capturedPauseGen);
                        throw new NodeFailure(403, "capability_disabled", "Inbound compute request was canceled by host security policy.");
                    }
                    ct.ThrowIfCancellationRequested();
                }

                VerifyLocalExecutionAllowed(isRemoteRequest, inboundAuth, capturedLocalGen, capturedPauseGen);

                var started = _time.GetTimestamp();
                PoolNodeState local;
                lock (_gate)
                {
                    local = _nodes[LocalNodeId];
                    local.InFlightItems += request.Items.Count;
                    local.ActiveStage = stageLabel;
                    local.WarmModel = warmModel;
                }

                try
                {
                    var response = await _localEngine.AnalyzeAsync(request, LocalNodeId, effectiveCt);
                    LibraryAnalyzeContract.ValidateResponse(request, response);
                    var ordered = LibraryAnalyzeContract.ReassembleInRequestOrder(request, response.Results);
                    var finalResponse = response with { Results = ordered };

                    var elapsedMs = Math.Max(1.0, _time.GetElapsedTime(started).TotalMilliseconds);
                    lock (_gate)
                    {
                        local.RecordCompletion(request.Items.Count, elapsedMs, warmModel);
                    }
                    return finalResponse;
                }
                finally
                {
                    lock (_gate)
                    {
                        local.InFlightItems = Math.Max(0, local.InFlightItems - request.Items.Count);
                        if (local.InFlightItems == 0) local.ActiveStage = null;
                    }
                }
            }
            finally
            {
                _localExecutionGate.Release();
            }
        }
        finally
        {
            linkedCts?.Dispose();
        }
    }

    void VerifyLocalExecutionAllowed(
        bool isRemoteRequest,
        InboundComputeAuthContext? inboundAuth,
        long? capturedLocalGen = null,
        long? capturedPauseGen = null)
    {
        if (isRemoteRequest)
        {
            var policy = _gateway.CurrentPolicy;
            if (!policy.Capabilities.AcceptCompute.Enabled)
                throw new NodeFailure(403, "capability_disabled", "Inbound compute is disabled on this computer.");

            if (inboundAuth is not null)
            {
                if (_cancellationHub.AcceptComputeGeneration != inboundAuth.CapturedAcceptGeneration)
                    throw new NodeFailure(403, "capability_disabled", "Inbound compute policy changed; queued work cannot resurrect.");
                if (_cancellationHub.GetDeviceGeneration(inboundAuth.DeviceId) != inboundAuth.CapturedHubDeviceGeneration)
                    throw new NodeFailure(401, "unauthorized", "Paired device was revoked or modified.");
                if (_cancellationHub.GetGrantGeneration(inboundAuth.GrantId) != inboundAuth.CapturedHubGrantGeneration)
                    throw new NodeFailure(403, "grant_missing", "Device compute grant was revoked or modified.");

                var liveDevice = _gateway.StateStore.GetDevice(inboundAuth.DeviceId);
                if (liveDevice is null || liveDevice.Generation != inboundAuth.CapturedDeviceGeneration)
                    throw new NodeFailure(401, "unauthorized", "Paired device identity is no longer valid.");

                var recheck = ZeroTrustPolicy.AuthorizeInboundRequest(
                    new InboundAuthRequest(
                        Boundary: AuthBoundary.Gateway,
                        IsLoopback: false,
                        IsHttps: true,
                        ForwardedProto: "https",
                        HasGatewayDeviceHeader: false,
                        HasValidLocalLaunchCredential: false,
                        AuthMethod: "bearer",
                        Method: "POST",
                        App: "node",
                        LibraryId: null,
                        SubPath: "/v1/library/analyze",
                        SourceApp: inboundAuth.SourceApp,
                        DataCategory: inboundAuth.DataCategory,
                        ExpectedDeviceGeneration: inboundAuth.CapturedDeviceGeneration),
                    policy,
                    liveDevice,
                    _time.GetUtcNow());

                if (!recheck.Allowed)
                    throw new NodeFailure(recheck.Status, recheck.Code ?? "forbidden", recheck.Message ?? "Inbound compute access denied.");

                if (!string.Equals(recheck.GrantId, inboundAuth.GrantId, StringComparison.Ordinal)
                    || recheck.GrantGeneration != inboundAuth.CapturedGrantGeneration)
                {
                    throw new NodeFailure(403, "grant_missing", "Compute grant changed while waiting for execution.");
                }
            }
        }

        long liveLocalGen;
        bool liveLocalEnabled;
        lock (_gate)
        {
            liveLocalGen = _localWorkerGeneration;
            liveLocalEnabled = _localWorkerEnabled;
        }
        if (!liveLocalEnabled || (capturedLocalGen is { } expectedLocalGen && expectedLocalGen != liveLocalGen))
            throw new NodeFailure(503, "local_worker_disabled", "Local AI worker is disabled or changed while waiting.");
        if (_pause.IsPaused || (capturedPauseGen is { } expectedPauseGen && expectedPauseGen != _pause.PauseGeneration))
            throw new NodeFailure(503, "node_paused", "AI jobs are paused or were paused while waiting.");
    }

    /// <summary>
    /// Schedules a batch <c>library.analyze</c> across local + eligible paired peer Nodes using SEFT,
    /// enforcing pre-serialization outbound privacy gates, live peer re-checks, strict output validation,
    /// cross-chunk model identity parity, and deterministic input-order reassembly.
    /// </summary>
    public async Task<PoolAnalyzeResponse> AnalyzePoolAsync(LibraryAnalyzeRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (request.Items.Count == 0)
            throw NodeFailure.Invalid("items must contain at least one entry.", "items");
        LibraryAnalyzeContract.ValidateUniqueRequestIds(request.Items);

        using var workHandle = _workTracker.Track(WorkKind.ComputeJob, out _);

        var expectedModels = _localEngine.ModelsForStages(request.Stages);
        LibraryAnalyzeContract.VerifyModelPins(request.ModelPins, expectedModels);

        var priority = LanePriority(request.Lane);
        var eligibleCount = CountEligibleNodesForRequest(request);
        if (eligibleCount == 0)
        {
            if (!LocalWorkerEnabled)
                throw new NodeFailure(503, "local_worker_disabled", "Local AI worker is disabled and no eligible remote peer can run this job.");
            throw _pause.IsPaused
                ? new NodeFailure(503, "node_paused", "All eligible Nodes are paused or offline.")
                : new NodeFailure(503, "pool_unavailable", "No enabled online Node is available in the compute pool.");
        }

        using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        var batchToken = batchCts.Token;
        Exception? terminalFailure = null;
        void FailBatchFast(Exception? failure = null)
        {
            if (failure is not null)
                Interlocked.CompareExchange(ref terminalFailure, failure, null);
            try { batchCts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        static Exception? ExtractFault(Task task) =>
            task.IsFaulted ? task.Exception?.InnerException ?? task.Exception : null;

        var chunkSize = ComputeChunkSize(request.Items.Count, eligibleCount);
        var chunks = new List<PendingChunk>();
        for (var offset = 0; offset < request.Items.Count; offset += chunkSize)
        {
            var slice = request.Items.Skip(offset).Take(chunkSize).ToArray();
            chunks.Add(new PendingChunk(
                Sequence: Interlocked.Increment(ref _nextSequence),
                Priority: priority,
                Request: request with { Items = slice },
                CancellationToken: batchToken,
                OnTerminalFailure: FailBatchFast));
        }

        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(ComputePoolManager));
            foreach (var chunk in chunks)
                _pendingQueue.Add(chunk);
            SchedulePendingLocked();
        }

        using var reg = batchToken.Register(() =>
        {
            lock (_gate)
            {
                foreach (var chunk in chunks)
                {
                    if (_pendingQueue.Remove(chunk))
                        chunk.Completion.TrySetCanceled(batchToken);
                }
            }
        });

        var pending = chunks.Select(c => c.Completion.Task).ToList();
        Exception? firstFailure = null;
        while (pending.Count > 0)
        {
            var finished = await Task.WhenAny(pending);
            pending.Remove(finished);
            if (finished.IsFaulted)
            {
                firstFailure ??= ExtractFault(finished);
                FailBatchFast(firstFailure);
                break;
            }
            if (finished.IsCanceled)
            {
                firstFailure ??= Volatile.Read(ref terminalFailure)
                    ?? chunks.Select(c => ExtractFault(c.Completion.Task)).FirstOrDefault(e => e is not null);
                FailBatchFast(firstFailure);
                if (firstFailure is not null) break;
                ct.ThrowIfCancellationRequested();
                throw new OperationCanceledException(batchToken);
            }
        }

        if (firstFailure is not null)
        {
            lock (_gate)
            {
                foreach (var chunk in chunks)
                {
                    if (_pendingQueue.Remove(chunk))
                        chunk.Completion.TrySetCanceled(batchToken);
                }
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
        }

        var chunkResults = chunks.Select(c => c.Completion.Task.GetAwaiter().GetResult()).ToArray();

        // Cross-chunk model identity parity check (Finding 10, Spec §9.3) + exact input-order reassembly!
        var collected = new List<LibraryAnalyzeItemResult>(request.Items.Count);
        var byNode = new Dictionary<string, int>(StringComparer.Ordinal);
        var failovers = 0;
        IReadOnlyList<ModelUsed>? canonicalModels = null;

        foreach (var outcome in chunkResults)
        {
            if (canonicalModels is null)
            {
                canonicalModels = outcome.Response.Models;
            }
            else if (!LibraryAnalyzeContract.ModelsMatch(canonicalModels, outcome.Response.Models))
            {
                throw new NodeFailure(
                    409,
                    "model_mismatch",
                    "Compute pool chunks returned inconsistent model digests across workers.");
            }

            collected.AddRange(outcome.Response.Results);
            byNode[outcome.NodeId] = byNode.GetValueOrDefault(outcome.NodeId) + outcome.Response.Results.Count;
            failovers += outcome.FailoverCount;
        }

        var ordered = LibraryAnalyzeContract.ReassembleInRequestOrder(request, collected);
        return new PoolAnalyzeResponse(ordered, canonicalModels ?? expectedModels, byNode, failovers);
    }

    public PoolNodeView UpsertPeer(PoolPeerConfig peer)
    {
        ValidatePeer(peer);
        PoolNodeView view;
        var rotatePeer = false;
        lock (_gate)
        {
            var defaultMs = peer.InitialMsPerItem ?? (peer.GpuModel is not null ? DefaultGpuMsPerItem : DefaultCpuMsPerItem);
            if (_nodes.TryGetValue(peer.Id, out var existing))
            {
                var wasEnabled = existing.Config?.Enabled == true;
                existing.Config = peer;
                if (wasEnabled && !peer.Enabled)
                {
                    existing.Generation++;
                    rotatePeer = true;
                }
                existing.Online = true;
                existing.OfflineUntil = null;
                existing.LastError = null;
                if (peer.InitialMsPerItem is { } ms)
                {
                    existing.EwmaMsPerItem = ms;
                    existing.HasMeasuredSpeed = true;
                }
            }
            else
            {
                if (_nodes.Count >= 65)
                    throw NodeFailure.Invalid("Maximum number of peer nodes (64) reached.", "peers");
                _nodes[peer.Id] = new PoolNodeState(
                    Id: peer.Id,
                    IsLocal: false,
                    Config: peer,
                    EwmaMsPerItem: defaultMs,
                    HasMeasuredSpeed: peer.InitialMsPerItem.HasValue);
            }
            SaveStateLocked();
            SchedulePendingLocked();
            view = BuildNodeViewLocked(_nodes[peer.Id], _hardwareProbe.Probe(_devices()));
        }
        if (rotatePeer)
            _cancellationHub.CancelAndRotateOutboundPeer(peer.Id);
        return view;
    }

    public PoolNodeView? SetPeerEnabled(string id, bool enabled)
    {
        if (string.Equals(id, LocalNodeId, StringComparison.Ordinal))
            return SetLocalWorkerEnabled(enabled);

        PoolNodeView? view;
        var shouldRotate = false;
        lock (_gate)
        {
            if (!_nodes.TryGetValue(id, out var node) || node.Config is null)
                return null;
            var changed = node.Config.Enabled != enabled;
            node.Config = node.Config with { Enabled = enabled };
            if (!enabled)
            {
                node.Generation++;
                shouldRotate = true;
            }
            else if (changed)
            {
                node.Generation++;
                node.Online = true;
                node.OfflineUntil = null;
                node.LastError = null;
            }
            SaveStateLocked();
            SchedulePendingLocked();
            view = BuildNodeViewLocked(node, _hardwareProbe.Probe(_devices()));
        }
        if (shouldRotate)
            _cancellationHub.CancelAndRotateOutboundPeer(id);
        return view;
    }

    /// <summary>
    /// Removes an outbound peer from this computer's local compute pool and cancels in-flight sends to it
    /// without claiming to revoke credentials on the remote host (Finding 5, Spec §7.2).
    /// </summary>
    public bool RemovePeer(string id)
    {
        if (string.Equals(id, LocalNodeId, StringComparison.Ordinal))
            throw NodeFailure.Invalid("Cannot remove the local Node.", "id");

        bool removed;
        lock (_gate)
        {
            if (_nodes.TryGetValue(id, out var existing))
            {
                existing.Generation++;
                existing.Config = null;
            }
            removed = _nodes.Remove(id);
            if (removed)
            {
                SaveStateLocked();
                SchedulePendingLocked();
            }
        }
        if (removed)
            _cancellationHub.CancelAndRotateOutboundPeer(id);
        return removed;
    }

    public NodeHardwareStatusView GetLocalHardwareStatus()
    {
        var hw = _hardwareProbe.Probe(_devices());
        var ips = HostAddresses.GetLocalAddresses().Select(a => a.ToString()).Distinct(StringComparer.Ordinal).ToArray();
        var pauseStatus = _pause.GetStatus();
        lock (_gate)
        {
            var local = _nodes[LocalNodeId];
            var state = !_localWorkerEnabled ? "disabled"
                : pauseStatus.Paused ? "paused"
                : local.InFlightItems > 0 ? "running"
                : "idle";
            return new NodeHardwareStatusView(
                LocalNodeId,
                _gateway.StateStore.ComputerName,
                ips,
                hw.OperatingSystem,
                hw.CpuModel,
                hw.CpuCores,
                hw.GpuModel,
                hw.GpuVramBytes,
                state,
                local.ActiveStage,
                local.WarmModel,
                local.ItemsPerSecond,
                local.InFlightItems,
                local.CompletedItems,
                hw.SystemMemoryBytes);
        }
    }

    public ComputePoolStatusView GetPoolStatus()
    {
        var hw = _hardwareProbe.Probe(_devices());
        var pauseStatus = _pause.GetStatus();
        lock (_gate)
        {
            var views = new List<PoolNodeView>(_nodes.Count);
            double combinedSpeed = 0;
            int inFlightTotal = 0;
            var activeStages = new HashSet<string>(StringComparer.Ordinal);

            var ordered = _nodes.Values
                .OrderByDescending(n => n.IsLocal)
                .ThenBy(n => n.Id, StringComparer.Ordinal);

            foreach (var node in ordered)
            {
                var view = BuildNodeViewLocked(node, hw, pauseStatus.Paused);
                views.Add(view);
                if (view.Enabled && view.Online && view.State != "paused")
                    combinedSpeed += view.ItemsPerSecond;
                inFlightTotal += view.InFlightItems;
                if (view.ActiveStage is not null) activeStages.Add(view.ActiveStage);
            }

            var queuedItems = _pendingQueue.Sum(c => c.Request.Items.Count);
            var remainingTotal = queuedItems + inFlightTotal;
            double? etaSeconds = remainingTotal > 0 && combinedSpeed > 0.01
                ? Math.Round(remainingTotal / combinedSpeed, 2)
                : null;

            return new ComputePoolStatusView(
                LocalNodeId,
                AllowRemoteCompute,
                pauseStatus,
                Math.Round(combinedSpeed, 2),
                remainingTotal,
                etaSeconds,
                activeStages.OrderBy(s => s, StringComparer.Ordinal).ToArray(),
                views,
                _localWorkerEnabled);
        }
    }

    OutboundPeerPolicy BuildEffectivePeerPolicy(SecurityPolicy hostPolicy, PoolPeerConfig peer)
    {
        if (hostPolicy.OutboundPeers.TryGetValue(peer.Id, out var explicitPolicy))
            return explicitPolicy with { Enabled = explicitPolicy.Enabled && peer.Enabled };

        // Default conservative policy for a paired peer when not explicitly overridden in OutboundPeers:
        // photos + media_vision only (never personal_notes, correspondence, financial, or health_medical).
        return new OutboundPeerPolicy(
            PeerId: peer.Id,
            Label: peer.Name,
            Enabled: peer.Enabled,
            AllowedApps: ScopeAllowList.Of(["photos"]),
            AllowedDataCategories: ScopeAllowList.Of([DataCategories.MediaVision]),
            DeniedDataCategories: null,
            PeerGeneration: 1);
    }

    OutboundComputeDecision EvaluatePeerPrivacy(SecurityPolicy hostPolicy, PoolPeerConfig peer, LibraryAnalyzeRequest request)
    {
        var peerPolicy = BuildEffectivePeerPolicy(hostPolicy, peer);
        return ZeroTrustPolicy.AuthorizeOutboundCompute(hostPolicy, peerPolicy, request.SourceApp, request.DataCategory);
    }

    void SchedulePendingLocked()
    {
        if (_disposed) return;
        var paused = _pause.IsPaused;
        var nowTicks = _time.GetTimestamp();
        var hostPolicy = _gateway.CurrentPolicy;

        while (_pendingQueue.Count > 0)
        {
            for (var i = _pendingQueue.Count - 1; i >= 0; i--)
            {
                if (_pendingQueue[i].CancellationToken.IsCancellationRequested)
                {
                    var canceled = _pendingQueue[i];
                    _pendingQueue.RemoveAt(i);
                    canceled.Completion.TrySetCanceled(canceled.CancellationToken);
                }
            }
            if (_pendingQueue.Count == 0) break;

            _pendingQueue.Sort(static (a, b) =>
            {
                var cmp = a.Priority.CompareTo(b.Priority);
                return cmp != 0 ? cmp : a.Sequence.CompareTo(b.Sequence);
            });

            var head = _pendingQueue[0];
            var eligible = GetEligibleNodesLocked(paused, head.Request, hostPolicy, head.FailedNodes);
            if (eligible.Count == 0)
            {
                if (GetEligibleNodesLocked(paused, head.Request, hostPolicy, null).Count == 0)
                {
                    _pendingQueue.RemoveAt(0);
                    if (!_localWorkerEnabled)
                        head.Fail(new NodeFailure(503, "local_worker_disabled", "Local AI worker is disabled and no eligible remote peer can run this job."));
                    else if (paused)
                        head.Fail(new NodeFailure(503, "node_paused", "All eligible Nodes are paused or offline."));
                    else
                        head.Fail(new NodeFailure(503, "pool_unavailable", "No healthy eligible Node remains in the compute pool."));
                    continue;
                }
                _pendingQueue.RemoveAt(0);
                head.Fail(new NodeFailure(503, "pool_failed", "Every eligible Node failed while executing the batch."));
                continue;
            }

            var freeNodes = eligible.Where(n => !n.Busy).ToList();
            if (freeNodes.Count == 0) break;

            var chosen = SelectNodeSeftLocked(head, eligible, freeNodes, nowTicks);
            if (chosen is null) break;

            _pendingQueue.RemoveAt(0);
            DispatchChunkLocked(chosen, head, nowTicks);
        }
    }

    PoolNodeState? SelectNodeSeftLocked(
        PendingChunk head,
        List<PoolNodeState> eligible,
        List<PoolNodeState> freeNodes,
        long nowTicks)
    {
        var headCount = head.Request.Items.Count;
        var bestOverall = eligible.MinBy(n => ExpectedFinishMs(n, headCount, nowTicks))!;
        if (!bestOverall.Busy) return bestOverall;

        var fastestFree = freeNodes.MinBy(n => ExpectedFinishMs(n, headCount, nowTicks))!;
        var virtualFinish = eligible.ToDictionary(n => n.Id, n => RemainingBusyMs(n, nowTicks), StringComparer.Ordinal);
        var horizon = Math.Min(_pendingQueue.Count, 32);

        for (var i = 0; i < horizon; i++)
        {
            var chunk = _pendingQueue[i];
            if (chunk.Priority > head.Priority) break;
            var count = chunk.Request.Items.Count;
            PoolNodeState? bestForStep = null;
            double bestFinish = double.PositiveInfinity;
            foreach (var node in eligible)
            {
                if (chunk.FailedNodes.Contains(node.Id)) continue;
                var candidateFinish = virtualFinish[node.Id] + TransferEstimateMs(node, count) + count * node.EwmaMsPerItem;
                if (candidateFinish < bestFinish)
                {
                    bestFinish = candidateFinish;
                    bestForStep = node;
                }
            }
            if (bestForStep is null) continue;
            virtualFinish[bestForStep.Id] = bestFinish;
            if (ReferenceEquals(bestForStep, fastestFree))
                return fastestFree;
        }

        return null;
    }

    void DispatchChunkLocked(PoolNodeState node, PendingChunk chunk, long nowTicks)
    {
        var count = chunk.Request.Items.Count;
        node.Busy = true;
        node.InFlightItems += count;
        node.BusyStartedTicks = nowTicks;
        node.EstimatedBusyMs = TransferEstimateMs(node, count) + count * node.EwmaMsPerItem;
        node.ActiveStage = string.Join("+", chunk.Request.Stages);

        var capturedNodeGen = node.Generation;
        var capturedLocalGen = _localWorkerGeneration;
        var capturedPauseGen = _pause.PauseGeneration;
        var peerSecToken = node.IsLocal ? default : _cancellationHub.OutboundPeerToken(node.Id);

        _ = Task.Run(() => ExecuteChunkAsync(node, chunk, capturedNodeGen, capturedLocalGen, capturedPauseGen, peerSecToken));
    }

    async Task ExecuteChunkAsync(
        PoolNodeState node,
        PendingChunk chunk,
        long capturedNodeGen,
        long capturedLocalGen,
        long capturedPauseGen,
        ScopedSecurityToken peerSecToken)
    {
        using var chunkWork = _workTracker.Track(WorkKind.ComputeJob, out _);
        var started = _time.GetTimestamp();
        CancellationTokenSource? linkedPeerCts = null;
        var effectiveCt = chunk.CancellationToken;
        if (!node.IsLocal)
        {
            linkedPeerCts = CancellationTokenSource.CreateLinkedTokenSource(chunk.CancellationToken, peerSecToken.Token);
            effectiveCt = linkedPeerCts.Token;
        }

        try
        {
            LibraryAnalyzeResponse response;
            if (node.IsLocal)
            {
                await _localExecutionGate.WaitAsync(chunk.CancellationToken);
                try
                {
                    // Mandatory post-wait re-check of Scope 2 local worker enabled, pause state, and generations!
                    bool localStillAllowed;
                    bool localDisabled;
                    lock (_gate)
                    {
                        localDisabled = !_localWorkerEnabled || _localWorkerGeneration != capturedLocalGen;
                        localStillAllowed = !localDisabled && !_pause.IsPaused && _pause.PauseGeneration == capturedPauseGen;
                    }
                    if (!localStillAllowed)
                    {
                        throw new NodeFailure(
                            503,
                            localDisabled ? "local_worker_disabled" : "node_paused",
                            localDisabled ? "Local AI worker was disabled before execution started." : "Local AI jobs were paused before execution started.");
                    }

                    response = await _localEngine.AnalyzeAsync(chunk.Request, LocalNodeId, chunk.CancellationToken);
                    LibraryAnalyzeContract.ValidateResponse(chunk.Request, response);
                    response = response with { Results = LibraryAnalyzeContract.ReassembleInRequestOrder(chunk.Request, response.Results) };
                }
                finally
                {
                    _localExecutionGate.Release();
                }
            }
            else
            {
                // Live membership, generation, and pre-serialization outbound privacy check BEFORE sending a single byte!
                PoolPeerConfig LiveAuthorizeOrThrow()
                {
                    if (effectiveCt.IsCancellationRequested)
                        throw new OperationCanceledException(effectiveCt);

                    PoolPeerConfig? liveCfg;
                    lock (_gate)
                    {
                        if (!_nodes.TryGetValue(node.Id, out var liveNode)
                            || !ReferenceEquals(liveNode, node)
                            || liveNode.Generation != capturedNodeGen
                            || liveNode.Config is not { Enabled: true } cfg)
                        {
                            throw new PeerNodeException(true, null, "peer_removed_or_disabled", "Peer was disabled or removed before send.");
                        }
                        liveCfg = cfg;
                    }

                    if (_cancellationHub.GetOutboundPeerGeneration(node.Id) != peerSecToken.Generation)
                        throw new PeerNodeException(true, null, "peer_rotated", "Peer generation changed before send.");

                    var privacy = EvaluatePeerPrivacy(_gateway.CurrentPolicy, liveCfg, chunk.Request);
                    if (!privacy.Allowed)
                        throw new PeerNodeException(true, 403, privacy.Code ?? "outbound_denied", privacy.Message ?? "Outbound compute privacy policy denied this peer.");

                    return liveCfg;
                }

                bool PreSendGuard()
                {
                    try
                    {
                        _ = LiveAuthorizeOrThrow();
                        return true;
                    }
                    catch
                    {
                        return false;
                    }
                }

                var livePeerConfig = LiveAuthorizeOrThrow();

                if (_peerClient is IGuardedPeerAnalysisClient guarded)
                    response = await guarded.AnalyzeAsync(livePeerConfig, chunk.Request, PreSendGuard, effectiveCt);
                else
                    response = await _peerClient.AnalyzeAsync(livePeerConfig, chunk.Request, effectiveCt);

                // Validate peer response structure, ID bijection, finite floats, and dimensions!
                try
                {
                    LibraryAnalyzeContract.ValidateResponse(chunk.Request, response);
                    response = response with { Results = LibraryAnalyzeContract.ReassembleInRequestOrder(chunk.Request, response.Results) };
                }
                catch (LibraryAnalyzeValidationException valEx)
                {
                    throw new PeerNodeException(true, 502, "invalid_peer_response", $"Peer '{node.Id}' returned invalid outputs ({valEx.Code}): {valEx.Message}", valEx);
                }

                // Defense in depth: re-verify that the peer's reported models match any caller pins.
                LibraryAnalyzeContract.VerifyModelPins(chunk.Request.ModelPins, response.Models);

                // Stale completion rejection (Spec §7.2, Finding 5): discard if peer was removed/disabled/rotated while in flight!
                bool stillValidAfterCompletion;
                lock (_gate)
                {
                    stillValidAfterCompletion = _nodes.TryGetValue(node.Id, out var liveAfter)
                        && ReferenceEquals(liveAfter, node)
                        && liveAfter.Generation == capturedNodeGen
                        && liveAfter.Config is { Enabled: true }
                        && !effectiveCt.IsCancellationRequested
                        && _cancellationHub.GetOutboundPeerGeneration(node.Id) == peerSecToken.Generation
                        && EvaluatePeerPrivacy(_gateway.CurrentPolicy, liveAfter.Config, chunk.Request).Allowed;
                }

                if (!stillValidAfterCompletion)
                    throw new PeerNodeException(true, null, "stale_peer_completion", $"Discarded stale completion from removed or rotated peer '{node.Id}'.");
            }

            var elapsedMs = Math.Max(1.0, _time.GetElapsedTime(started).TotalMilliseconds);
            var warmModel = response.Models.FirstOrDefault()?.Id;
            lock (_gate)
            {
                node.Busy = false;
                node.InFlightItems = Math.Max(0, node.InFlightItems - chunk.Request.Items.Count);
                if (node.InFlightItems == 0) node.ActiveStage = null;
                node.RecordCompletion(chunk.Request.Items.Count, elapsedMs, warmModel);
                SchedulePendingLocked();
            }

            chunk.Completion.TrySetResult(new ChunkOutcome(node.Id, response, chunk.FailoverCount));
        }
        catch (OperationCanceledException) when (chunk.CancellationToken.IsCancellationRequested)
        {
            lock (_gate)
            {
                node.Busy = false;
                node.InFlightItems = Math.Max(0, node.InFlightItems - chunk.Request.Items.Count);
                if (node.InFlightItems == 0) node.ActiveStage = null;
                SchedulePendingLocked();
            }
            chunk.Completion.TrySetCanceled(chunk.CancellationToken);
        }
        catch (NodeFailure failure) when (failure.Status == 409 && failure.Code == "model_mismatch")
        {
            chunk.Fail(failure);
            lock (_gate)
            {
                node.Busy = false;
                node.InFlightItems = Math.Max(0, node.InFlightItems - chunk.Request.Items.Count);
                if (node.InFlightItems == 0) node.ActiveStage = null;
                SchedulePendingLocked();
            }
        }
        catch (PeerNodeException pe) when (!pe.Retryable)
        {
            chunk.Fail(new NodeFailure(pe.StatusCode ?? 409, pe.Code, pe.Message));
            lock (_gate)
            {
                node.Busy = false;
                node.InFlightItems = Math.Max(0, node.InFlightItems - chunk.Request.Items.Count);
                if (node.InFlightItems == 0) node.ActiveStage = null;
                SchedulePendingLocked();
            }
        }
        catch (Exception ex)
        {
            var canceledForDispose = false;
            NodeFailure? terminalFailure = null;
            lock (_gate)
            {
                node.Busy = false;
                node.InFlightItems = Math.Max(0, node.InFlightItems - chunk.Request.Items.Count);
                if (node.InFlightItems == 0) node.ActiveStage = null;
                if (_disposed)
                {
                    canceledForDispose = true;
                }
                else
                {
                    var peerStillPresent = !node.IsLocal
                        && _nodes.TryGetValue(node.Id, out var live)
                        && ReferenceEquals(live, node)
                        && live.Generation == capturedNodeGen;

                    if (peerStillPresent)
                    {
                        node.Probing = false;
                        if (ex is PeerNodeException { StatusCode: 429 } rateLimited)
                        {
                            var backoff = rateLimited.RetryAfter ?? DefaultRateLimitBackoff;
                            if (backoff < TimeSpan.FromSeconds(1)) backoff = TimeSpan.FromSeconds(1);
                            if (backoff > MaxRateLimitBackoff) backoff = MaxRateLimitBackoff;
                            node.Online = true;
                            node.OfflineUntil = _time.GetUtcNow().UtcDateTime + backoff;
                            node.LastError = null;
                            node.RateLimited = true;
                        }
                        else if (ex is PeerNodeException { Code: "peer_removed_or_disabled" or "peer_rotated" or "stale_peer_completion" }
                            || ex is OperationCanceledException)
                        {
                            // Peer was intentionally disabled/removed/canceled; do not mark as network-offline error.
                        }
                        else if (ex is not PeerNodeException peerEx || peerEx.StatusCode is null)
                        {
                            node.Online = false;
                            node.OfflineUntil = _time.GetUtcNow().UtcDateTime + PeerOfflineCooldown;
                            node.LastError = ex.Message;
                            node.RateLimited = false;
                        }
                        else
                        {
                            node.Online = true;
                            node.OfflineUntil = _time.GetUtcNow().UtcDateTime + PeerOfflineCooldown;
                            node.LastError = $"{peerEx.Code}: {peerEx.Message}";
                            node.RateLimited = false;
                        }
                    }

                    chunk.FailedNodes.Add(node.Id);
                    chunk.FailoverCount++;

                    var remainingEligible = GetEligibleNodesLocked(_pause.IsPaused, chunk.Request, _gateway.CurrentPolicy, chunk.FailedNodes);
                    if (remainingEligible.Count > 0)
                    {
                        _pendingQueue.Add(chunk);
                        SchedulePendingLocked();
                    }
                    else
                    {
                        terminalFailure = ex as NodeFailure
                            ?? (!_localWorkerEnabled
                                ? new NodeFailure(503, "local_worker_disabled", "Local AI worker is disabled and no eligible remote peer remains.")
                                : new NodeFailure(503, "pool_failed", $"Batch failed with no remaining healthy Nodes: {ex.Message}"));
                    }
                }
            }
            if (canceledForDispose)
            {
                chunk.Completion.TrySetCanceled();
            }
            else if (terminalFailure is not null)
            {
                chunk.Fail(terminalFailure);
                lock (_gate) SchedulePendingLocked();
            }
        }
        finally
        {
            linkedPeerCts?.Dispose();
        }
    }

    double ExpectedFinishMs(PoolNodeState node, int itemCount, long nowTicks) =>
        RemainingBusyMs(node, nowTicks) + TransferEstimateMs(node, itemCount) + itemCount * node.EwmaMsPerItem;

    double RemainingBusyMs(PoolNodeState node, long nowTicks)
    {
        if (!node.Busy) return 0;
        var elapsed = _time.GetElapsedTime(node.BusyStartedTicks, nowTicks).TotalMilliseconds;
        return Math.Max(2.0, node.EstimatedBusyMs - elapsed);
    }

    static double TransferEstimateMs(PoolNodeState node, int itemCount) =>
        node.IsLocal ? 0.0 : 12.0 + 3.0 * itemCount;

    static int ComputeChunkSize(int totalItems, int eligibleNodeCount)
    {
        if (eligibleNodeCount <= 1 || totalItems <= 2) return Math.Min(totalItems, MaxChunkSize);
        var target = (int)Math.Ceiling(totalItems / (double)(eligibleNodeCount * 4));
        return Math.Clamp(target, 1, MaxChunkSize);
    }

    static int LanePriority(string lane) => lane switch
    {
        "live" => 0,
        "interactive" => 1,
        "background" => 2,
        _ => 3,
    };

    int CountEligibleNodesForRequest(LibraryAnalyzeRequest request)
    {
        lock (_gate) return GetEligibleNodesLocked(_pause.IsPaused, request, _gateway.CurrentPolicy, null).Count;
    }

    List<PoolNodeState> GetEligibleNodesLocked(
        bool localPaused,
        LibraryAnalyzeRequest request,
        SecurityPolicy hostPolicy,
        HashSet<string>? exclude)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var result = new List<PoolNodeState>();
        foreach (var node in _nodes.Values)
        {
            if (exclude is not null && exclude.Contains(node.Id)) continue;
            if (node.IsLocal)
            {
                if (_localWorkerEnabled && !localPaused) result.Add(node);
            }
            else if (node.Config is { Enabled: true } cfg)
            {
                // Pre-serialization outbound privacy gate (Decision Z4, Spec §4.3)!
                if (!EvaluatePeerPrivacy(hostPolicy, cfg, request).Allowed)
                    continue;

                if (node.OfflineUntil is { } until)
                {
                    if (now >= until)
                    {
                        node.OfflineUntil = null;
                        if (node.Online)
                        {
                            node.RateLimited = false;
                            node.LastError = null;
                        }
                        else
                        {
                            node.Probing = true;
                        }
                    }
                    else
                    {
                        continue;
                    }
                }
                if (node.Online || node.Probing) result.Add(node);
            }
        }
        return result;
    }

    PoolNodeView BuildNodeViewLocked(PoolNodeState node, HardwareSnapshot localHw, bool? localPausedOverride = null)
    {
        if (node.IsLocal)
        {
            var paused = localPausedOverride ?? _pause.IsPaused;
            var ips = HostAddresses.GetLocalAddresses().Select(a => a.ToString()).Distinct(StringComparer.Ordinal).ToArray();
            var state = !_localWorkerEnabled ? "disabled"
                : paused ? "paused"
                : node.InFlightItems > 0 ? "running"
                : "idle";
            return new PoolNodeView(
                LocalNodeId,
                IsLocal: true,
                _gateway.StateStore.ComputerName,
                ips,
                localHw.OperatingSystem,
                localHw.CpuModel,
                localHw.CpuCores,
                localHw.GpuModel,
                localHw.GpuVramBytes,
                Enabled: _localWorkerEnabled && !paused,
                Online: true,
                state,
                node.ActiveStage,
                node.WarmModel,
                node.ItemsPerSecond,
                node.InFlightItems,
                node.CompletedItems,
                node.LastError,
                localHw.SystemMemoryBytes);
        }

        var cfg = node.Config!;
        var peerState = !cfg.Enabled ? "disabled"
            : !node.Online ? "offline"
            : node.LastError is not null && node.InFlightItems == 0 ? "error"
            : node.InFlightItems > 0 ? "running"
            : "online";
        return new PoolNodeView(
            cfg.Id,
            IsLocal: false,
            cfg.Name,
            cfg.IpAddresses ?? ExtractHostAddress(cfg.BaseUrl),
            cfg.OperatingSystem ?? "unknown",
            cfg.CpuModel ?? "Unknown CPU",
            cfg.CpuCores ?? 1,
            cfg.GpuModel,
            cfg.GpuVramBytes,
            cfg.Enabled,
            node.Online,
            peerState,
            node.ActiveStage,
            node.WarmModel,
            node.ItemsPerSecond,
            node.InFlightItems,
            node.CompletedItems,
            node.LastError,
            cfg.SystemMemoryBytes);
    }

    static IReadOnlyList<string> ExtractHostAddress(string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host)
            ? [uri.Host]
            : [];

    static void ValidatePeer(PoolPeerConfig peer)
    {
        if (string.IsNullOrWhiteSpace(peer.Id) || peer.Id.Length > 80 || peer.Id.Any(char.IsControl))
            throw NodeFailure.Invalid("Peer id must be 1..80 printable characters.", "id");
        if (string.Equals(peer.Id, LocalNodeId, StringComparison.OrdinalIgnoreCase))
            throw NodeFailure.Invalid("Peer id cannot be 'local'.", "id");
        if (string.IsNullOrWhiteSpace(peer.Name) || peer.Name.Length > 120 || peer.Name.Any(char.IsControl))
            throw NodeFailure.Invalid("Peer name must be 1..120 printable characters.", "name");
        if (!Uri.TryCreate(peer.BaseUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            throw NodeFailure.Invalid("Peer baseUrl must be an absolute https:// URL.", "baseUrl");
        if (string.IsNullOrWhiteSpace(peer.BearerToken))
            throw NodeFailure.Invalid("Peer bearerToken is required.", "bearerToken");
        if (peer.TlsCertSha256 is not null && !Ids.Sha256().IsMatch(peer.TlsCertSha256))
            throw NodeFailure.Invalid("Peer tlsCertSha256 must be a 64-character lowercase hex SHA-256.", "tlsCertSha256");
    }

    PersistedLocalWorkerState LoadState()
    {
        if (!File.Exists(_statePath)) return new PersistedLocalWorkerState();
        try
        {
            var raw = File.ReadAllText(_statePath, Encoding.UTF8);
            var doc = JsonSerializer.Deserialize<PersistedPoolState>(raw, NodeJson.Options);
            if (doc?.Peers is not null)
            {
                foreach (var peer in doc.Peers)
                {
                    if (string.IsNullOrWhiteSpace(peer.Id) || string.Equals(peer.Id, LocalNodeId, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var ms = peer.InitialMsPerItem ?? (peer.GpuModel is not null ? DefaultGpuMsPerItem : DefaultCpuMsPerItem);
                    _nodes[peer.Id] = new PoolNodeState(peer.Id, false, peer, ms, peer.InitialMsPerItem.HasValue);
                }
            }
            return doc?.LocalWorker ?? new PersistedLocalWorkerState();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return new PersistedLocalWorkerState();
        }
    }

    void SaveStateLocked(bool? pausedOverride = null, DateTime? pausedUntilOverride = null)
    {
        using var writeOp = _workTracker.Track(WorkKind.BackgroundWrite, out _);
        var peers = _nodes.Values
            .Where(n => !n.IsLocal && n.Config is not null)
            .Select(n => n.Config!)
            .OrderBy(p => p.Id, StringComparer.Ordinal)
            .ToArray();
        var (paused, pausedUntil) = pausedOverride.HasValue
            ? (pausedOverride.Value, pausedUntilOverride)
            : _pause.SnapshotRaw();
        var localState = new PersistedLocalWorkerState(_localWorkerEnabled, paused, pausedUntil);
        var dir = Path.GetDirectoryName(_statePath)!;
        AppRecordWriter.EnsurePrivateDirectory(dir);
        var json = JsonSerializer.Serialize(new PersistedPoolState(peers, localState), NodeJson.Options);
        var tmp = $"{_statePath}.{Environment.ProcessId}-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}.tmp";
        AppRecordWriter.WritePrivate(tmp, json);
        try { File.Move(tmp, _statePath, overwrite: true); }
        catch { try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { } throw; }
    }

    public void Dispose()
    {
        List<PendingChunk> pending;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            pending = [.. _pendingQueue];
            _pendingQueue.Clear();
        }
        _pause.Changed -= _onPauseChanged;
        _disposeCts.Cancel();
        foreach (var chunk in pending)
            chunk.Completion.TrySetCanceled();
        _disposeCts.Dispose();
        if (_ownsPeerClient) _peerClient.Dispose();
    }

    sealed record PersistedPoolState(PoolPeerConfig[] Peers, PersistedLocalWorkerState? LocalWorker = null);

    sealed record ChunkOutcome(string NodeId, LibraryAnalyzeResponse Response, int FailoverCount);

    sealed class PendingChunk(
        long Sequence,
        int Priority,
        LibraryAnalyzeRequest Request,
        CancellationToken CancellationToken,
        Action<Exception>? OnTerminalFailure = null)
    {
        public long Sequence { get; } = Sequence;
        public int Priority { get; } = Priority;
        public LibraryAnalyzeRequest Request { get; } = Request;
        public CancellationToken CancellationToken { get; } = CancellationToken;
        public HashSet<string> FailedNodes { get; } = new(StringComparer.Ordinal);
        public int FailoverCount { get; set; }
        public TaskCompletionSource<ChunkOutcome> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Fail(Exception ex)
        {
            if (Completion.TrySetException(ex))
                OnTerminalFailure?.Invoke(ex);
        }
    }

    sealed class PoolNodeState(
        string Id,
        bool IsLocal,
        PoolPeerConfig? Config,
        double EwmaMsPerItem,
        bool HasMeasuredSpeed)
    {
        public string Id { get; } = Id;
        public bool IsLocal { get; } = IsLocal;
        public PoolPeerConfig? Config { get; set; } = Config;
        public long Generation { get; set; } = 1;
        public bool Online { get; set; } = true;
        public bool Probing { get; set; }
        public bool RateLimited { get; set; }
        public DateTime? OfflineUntil { get; set; }
        public bool Busy { get; set; }
        public long BusyStartedTicks { get; set; }
        public double EstimatedBusyMs { get; set; }
        public int InFlightItems { get; set; }
        public long CompletedItems { get; set; }
        public double EwmaMsPerItem { get; set; } = EwmaMsPerItem;
        public bool HasMeasuredSpeed { get; set; } = HasMeasuredSpeed;
        public string? ActiveStage { get; set; }
        public string? WarmModel { get; set; }
        public string? LastError { get; set; }

        public double ItemsPerSecond =>
            HasMeasuredSpeed && EwmaMsPerItem > 0 ? Math.Round(1000.0 / EwmaMsPerItem, 2) : 0.0;

        public void RecordCompletion(int itemCount, double elapsedMs, string? warmModel)
        {
            if (itemCount <= 0) return;
            var msPerItem = Math.Max(0.1, elapsedMs / itemCount);
            EwmaMsPerItem = HasMeasuredSpeed
                ? EwmaAlpha * msPerItem + (1.0 - EwmaAlpha) * EwmaMsPerItem
                : msPerItem;
            HasMeasuredSpeed = true;
            CompletedItems += itemCount;
            if (warmModel is not null) WarmModel = warmModel;
            Online = true;
            Probing = false;
            RateLimited = false;
            OfflineUntil = null;
            LastError = null;
        }
    }
}
