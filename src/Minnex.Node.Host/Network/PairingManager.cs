using System.Security.Cryptography;
using System.Text;

namespace Minnex.Node.Host.Network;

/// <summary>
/// Manages active 10-minute SPAKE2 (v1) and hybrid SPAKE2 + ML-KEM-768 (<c>minnex-pair-v2</c>) pairing windows
/// with strict 5-wrong-attempt lockout (including malformed pA or invalid ML-KEM-768 encapsulation keys).
/// When a pairing window opens, optional on-demand mDNS advertising starts; when it closes, expires,
/// or locks out on the 5th failed attempt, mDNS stops immediately.
/// </summary>
public sealed class PairingManager(
    NetworkStateStore stateStore,
    TimeProvider? time = null,
    Action<PairingManager.ActivePairingWindow>? onWindowOpened = null,
    Action? onWindowClosed = null)
{
    public const int MaxWrongAttempts = 5;
    public static readonly TimeSpan DefaultWindowDuration = TimeSpan.FromMinutes(10);

    // Unambiguous Crockford-like 32-character alphabet (no 0/O, 1/I/L).
    const string CodeAlphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";

    readonly TimeProvider _time = time ?? TimeProvider.System;
    readonly Lock _gate = new();
    ActiveWindowState? _active;

    sealed class ActiveWindowState(string id, string code, DateTime expiresAt)
    {
        public string Id { get; } = id;
        public string Code { get; } = code;
        public DateTime ExpiresAt { get; } = expiresAt;
        public int WrongAttempts { get; set; }
        public Dictionary<string, PendingHandshake> Handshakes { get; } = new(StringComparer.Ordinal);

        public void ZeroAllSecrets()
        {
            foreach (var hs in Handshakes.Values)
                hs.ZeroSecrets();
            Handshakes.Clear();
        }
    }

    sealed record PendingHandshake(
        string Protocol,
        string DeviceLabel,
        string DeviceKind,
        byte[] ExpectedClientConfirmation,
        byte[] ServerConfirmation,
        byte[] SealKey,
        string? BoundCertSha256,
        DateTime ExpiresAt)
    {
        public void ZeroSecrets() => CryptographicOperations.ZeroMemory(SealKey);
    }

    public sealed record ActivePairingWindow(
        string WindowId,
        string Code,
        DateTime ExpiresAt,
        int RemainingAttempts);

    public sealed record PairingStatusView(
        bool Active,
        DateTime? ExpiresAt,
        int RemainingAttempts);

    public sealed record StartHandshakeResult(
        string SessionId,
        string PublicShareBBase64,
        string Protocol = Spake2.PairingProtocolV1,
        string? MlKem768CtBase64 = null,
        string? ServerCertSha256 = null);

    public sealed record FinishHandshakeResult(
        string ServerConfirmationBase64,
        PairedDeviceView Device,
        string Token,
        string ServerCertSha256,
        string SealedTokenBase64,
        string Protocol = Spake2.PairingProtocolV1);

    public sealed record RedeemCodeResult(
        PairedDeviceView Device,
        string Token);

    public sealed class PairingException(int status, string code, string message) : Exception(message)
    {
        public int Status { get; } = status;
        public string Code { get; } = code;
    }

    public ActivePairingWindow OpenWindow(TimeSpan? duration = null)
    {
        var ttl = duration ?? DefaultWindowDuration;
        if (ttl <= TimeSpan.Zero || ttl > TimeSpan.FromMinutes(30))
            throw new ArgumentOutOfRangeException(nameof(duration), "Pairing window duration must be between 1 second and 30 minutes.");

        ActivePairingWindow opened;
        lock (_gate)
        {
            _active?.ZeroAllSecrets();
            var id = "pair_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            var code = GenerateCode();
            var expires = _time.GetUtcNow().UtcDateTime + ttl;
            _active = new ActiveWindowState(id, code, expires);
            opened = new ActivePairingWindow(id, code, expires, MaxWrongAttempts);
        }

        onWindowOpened?.Invoke(opened);
        return opened;
    }

    public void CloseWindow()
    {
        var hadActive = false;
        lock (_gate)
        {
            if (_active is not null)
            {
                _active.ZeroAllSecrets();
                _active = null;
                hadActive = true;
            }
        }
        if (hadActive) onWindowClosed?.Invoke();
    }

    public PairingStatusView GetStatus()
    {
        var closed = false;
        PairingStatusView status;
        lock (_gate)
        {
            closed = ExpireLockedIfNeeded();
            status = _active is null
                ? new PairingStatusView(false, null, 0)
                : new PairingStatusView(true, _active.ExpiresAt, Math.Max(0, MaxWrongAttempts - _active.WrongAttempts));
        }
        if (closed) onWindowClosed?.Invoke();
        return status;
    }

    public ActivePairingWindow? GetActiveWindow()
    {
        var closed = false;
        ActivePairingWindow? active;
        lock (_gate)
        {
            closed = ExpireLockedIfNeeded();
            active = _active is null
                ? null
                : new ActivePairingWindow(_active.Id, _active.Code, _active.ExpiresAt, Math.Max(0, MaxWrongAttempts - _active.WrongAttempts));
        }
        if (closed) onWindowClosed?.Invoke();
        return active;
    }

    /// <summary>Starts a classical SPAKE2 (<c>minnex-pair-v1</c>) handshake for backward compatibility.</summary>
    public StartHandshakeResult StartHandshake(string publicShareABase64, string deviceLabel, string deviceKind)
    {
        byte[] pA;
        try { pA = Convert.FromBase64String(publicShareABase64 ?? ""); }
        catch (FormatException) { throw new PairingException(400, "invalid_input", "pA must be valid base64."); }

        var closed = false;
        try
        {
            lock (_gate)
            {
                closed = ExpireLockedIfNeeded();
                if (_active is null)
                    throw new PairingException(403, "pairing_closed", "No pairing session is currently open.");

                PruneExpiredHandshakesLocked();
                if (_active.Handshakes.Count >= 64)
                    throw new PairingException(429, "pairing_busy", "Too many pairing handshakes are in progress. Try again shortly.");

                Spake2.ServerChallenge challenge;
                try
                {
                    challenge = Spake2.RespondServer(_active.Code, pA);
                }
                catch (CryptographicException e)
                {
                    RecordWrongAttemptLocked(out var lockedOut);
                    if (lockedOut) closed = true;
                    throw new PairingException(lockedOut ? 429 : 400, lockedOut ? "pairing_locked" : "invalid_spake2",
                        lockedOut ? "Pairing closed after 5 failed attempts." : e.Message);
                }

                var sessionId = "hs_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
                _active.Handshakes[sessionId] = new PendingHandshake(
                    Spake2.PairingProtocolV1,
                    string.IsNullOrWhiteSpace(deviceLabel) ? "Paired device" : deviceLabel.Trim(),
                    string.IsNullOrWhiteSpace(deviceKind) ? "browser" : deviceKind.Trim(),
                    challenge.ExpectedClientConfirmation,
                    challenge.ServerConfirmation,
                    challenge.SharedKey,
                    BoundCertSha256: null,
                    _time.GetUtcNow().UtcDateTime + TimeSpan.FromMinutes(2));

                return new StartHandshakeResult(sessionId, Convert.ToBase64String(challenge.PublicShareB), Spake2.PairingProtocolV1);
            }
        }
        finally
        {
            if (closed) onWindowClosed?.Invoke();
        }
    }

    /// <summary>
    /// Starts a hybrid post-quantum <c>minnex-pair-v2</c> handshake (SPAKE2 P-256 + FIPS 203 ML-KEM-768).
    /// Counts malformed or invalid <paramref name="mlkem768EkBase64"/> and <paramref name="publicShareABase64"/>
    /// against the 5-wrong-attempt lockout limit.
    /// </summary>
    public StartHandshakeResult StartHandshakeV2(
        string publicShareABase64,
        string mlkem768EkBase64,
        string? serverCertSha256,
        string deviceLabel,
        string deviceKind)
    {
        if (!Spake2.IsSha256Hex(serverCertSha256))
            throw new PairingException(500, "tls_unavailable", "The gateway TLS certificate digest is unavailable; pairing cannot bind the certificate pin.");

        var closed = false;
        try
        {
            lock (_gate)
            {
                closed = ExpireLockedIfNeeded();
                if (_active is null)
                    throw new PairingException(403, "pairing_closed", "No pairing session is currently open.");

                PruneExpiredHandshakesLocked();
                if (_active.Handshakes.Count >= 64)
                    throw new PairingException(429, "pairing_busy", "Too many pairing handshakes are in progress. Try again shortly.");

                byte[] pA;
                byte[] mlkemEk;
                try
                {
                    if (string.IsNullOrWhiteSpace(publicShareABase64))
                        throw new CryptographicException("pA is required.");
                    pA = Convert.FromBase64String(publicShareABase64);
                }
                catch (Exception e) when (e is FormatException or CryptographicException)
                {
                    RecordWrongAttemptLocked(out var lockedOut);
                    if (lockedOut) closed = true;
                    throw new PairingException(lockedOut ? 429 : 400, lockedOut ? "pairing_locked" : "invalid_spake2",
                        lockedOut ? "Pairing closed after 5 failed attempts." : "pA must be valid base64.");
                }

                try
                {
                    if (string.IsNullOrWhiteSpace(mlkem768EkBase64))
                        throw new CryptographicException("mlkem768Ek is required.");
                    mlkemEk = Convert.FromBase64String(mlkem768EkBase64);
                }
                catch (Exception e) when (e is FormatException or CryptographicException)
                {
                    RecordWrongAttemptLocked(out var lockedOut);
                    if (lockedOut) closed = true;
                    throw new PairingException(lockedOut ? 429 : 400, lockedOut ? "pairing_locked" : "invalid_mlkem768",
                        lockedOut ? "Pairing closed after 5 failed attempts." : "mlkem768Ek must be valid base64.");
                }

                Spake2.ServerChallengeV2 challenge;
                try
                {
                    challenge = Spake2.RespondServerV2(_active.Code, pA, mlkemEk, serverCertSha256!);
                }
                catch (CryptographicException e)
                {
                    RecordWrongAttemptLocked(out var lockedOut);
                    if (lockedOut) closed = true;
                    var isKemError = e.Message.Contains("ML-KEM", StringComparison.OrdinalIgnoreCase);
                    throw new PairingException(
                        lockedOut ? 429 : 400,
                        lockedOut ? "pairing_locked" : (isKemError ? "invalid_mlkem768" : "invalid_spake2"),
                        lockedOut ? "Pairing closed after 5 failed attempts." : e.Message);
                }

                var sessionId = "hs_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
                _active.Handshakes[sessionId] = new PendingHandshake(
                    Spake2.PairingProtocolV2,
                    string.IsNullOrWhiteSpace(deviceLabel) ? "Paired device" : deviceLabel.Trim(),
                    string.IsNullOrWhiteSpace(deviceKind) ? "desktop" : deviceKind.Trim(),
                    challenge.ExpectedClientConfirmation,
                    challenge.ServerConfirmation,
                    challenge.SealKey,
                    serverCertSha256!,
                    _time.GetUtcNow().UtcDateTime + TimeSpan.FromMinutes(2));

                return new StartHandshakeResult(
                    sessionId,
                    Convert.ToBase64String(challenge.PublicShareB),
                    Spake2.PairingProtocolV2,
                    Convert.ToBase64String(challenge.MlKem768Ct),
                    serverCertSha256!);
            }
        }
        finally
        {
            if (closed) onWindowClosed?.Invoke();
        }
    }

    public FinishHandshakeResult FinishHandshake(
        string sessionId,
        string clientConfirmationBase64,
        string? serverCertSha256,
        string? requestedProtocol = null)
    {
        byte[] cA;
        try { cA = Convert.FromBase64String(clientConfirmationBase64 ?? ""); }
        catch (FormatException) { throw new PairingException(400, "invalid_input", "confirmation must be valid base64."); }
        if (!Spake2.IsSha256Hex(serverCertSha256))
            throw new PairingException(500, "tls_unavailable", "The gateway TLS certificate digest is unavailable; pairing cannot bind the certificate pin.");

        var closed = false;
        PendingHandshake? handshake = null;
        try
        {
            lock (_gate)
            {
                closed = ExpireLockedIfNeeded();
                if (_active is null)
                    throw new PairingException(403, "pairing_closed", "No pairing session is currently open.");

                if (string.IsNullOrWhiteSpace(sessionId) || !_active.Handshakes.Remove(sessionId, out handshake))
                {
                    RecordWrongAttemptLocked(out var lockedOut);
                    if (lockedOut) closed = true;
                    throw new PairingException(lockedOut ? 429 : 403, lockedOut ? "pairing_locked" : "invalid_session",
                        lockedOut ? "Pairing closed after 5 failed attempts." : "Pairing handshake session is unknown or expired.");
                }

                // Enforce strict protocol consistency between /pair/start and /pair/finish.
                var protocolOk = handshake.Protocol == Spake2.PairingProtocolV2
                    ? string.Equals(requestedProtocol, Spake2.PairingProtocolV2, StringComparison.Ordinal)
                    : (requestedProtocol is null || string.Equals(requestedProtocol, Spake2.PairingProtocolV1, StringComparison.Ordinal));
                if (!protocolOk)
                {
                    RecordWrongAttemptLocked(out var lockedOut);
                    if (lockedOut) closed = true;
                    throw new PairingException(lockedOut ? 429 : 400, lockedOut ? "pairing_locked" : "protocol_mismatch",
                        lockedOut ? "Pairing closed after 5 failed attempts." : $"Handshake protocol mismatch: expected {handshake.Protocol}.");
                }

                if (handshake.BoundCertSha256 is not null
                    && !string.Equals(handshake.BoundCertSha256, serverCertSha256, StringComparison.Ordinal))
                {
                    RecordWrongAttemptLocked(out var lockedOut);
                    if (lockedOut) closed = true;
                    throw new PairingException(lockedOut ? 429 : 403, lockedOut ? "pairing_locked" : "tls_mismatch",
                        lockedOut ? "Pairing closed after 5 failed attempts." : "Gateway TLS certificate changed during pairing handshake.");
                }

                if (_time.GetUtcNow().UtcDateTime > handshake.ExpiresAt
                    || !Spake2.VerifyConfirmation(handshake.ExpectedClientConfirmation, cA))
                {
                    RecordWrongAttemptLocked(out var lockedOut);
                    if (lockedOut) closed = true;
                    throw new PairingException(
                        lockedOut ? 429 : 403,
                        lockedOut ? "pairing_locked" : "invalid_pairing_code",
                        lockedOut
                            ? "Pairing closed immediately after 5 wrong attempts. Start a new pairing session on the host."
                            : "The pairing code did not match.");
                }
            }

            var (device, token) = stateStore.AddDevice(handshake.DeviceLabel, handshake.DeviceKind);
            var sealedToken = handshake.Protocol == Spake2.PairingProtocolV2
                ? Spake2.SealPairingV2Secret(handshake.SealKey, sessionId, serverCertSha256!, token)
                : Spake2.SealPairingSecret(handshake.SealKey, sessionId, serverCertSha256!, token);
            return new FinishHandshakeResult(
                Convert.ToBase64String(handshake.ServerConfirmation),
                device,
                token,
                serverCertSha256!,
                sealedToken,
                handshake.Protocol);
        }
        finally
        {
            handshake?.ZeroSecrets();
            if (closed) onWindowClosed?.Invoke();
        }
    }

    public RedeemCodeResult RedeemCode(string? rawCode, string? deviceLabel, string? deviceKind)
    {
        var normalized = NormalizeCode(rawCode);
        var closed = false;
        try
        {
            lock (_gate)
            {
                closed = ExpireLockedIfNeeded();
                if (_active is null)
                    throw new PairingException(403, "pairing_closed", "No pairing session is currently open. Generate a new code in Settings.");

                var expectedBytes = Encoding.UTF8.GetBytes(NormalizeCode(_active.Code));
                var actualBytes = Encoding.UTF8.GetBytes(normalized);
                if (expectedBytes.Length == 0 || !CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
                {
                    RecordWrongAttemptLocked(out var lockedOut);
                    if (lockedOut) closed = true;
                    throw new PairingException(
                        lockedOut ? 429 : 403,
                        lockedOut ? "pairing_locked" : "invalid_code",
                        lockedOut ? "Pairing closed after 5 failed attempts." : "That pairing code is not valid.");
                }
            }

            var kind = NormalizeBrowserKind(deviceKind);
            var label = NormalizeDeviceLabel(deviceLabel, kind);
            var (device, token) = stateStore.AddDevice(label, kind);
            return new RedeemCodeResult(device, token);
        }
        finally
        {
            if (closed) onWindowClosed?.Invoke();
        }
    }

    void PruneExpiredHandshakesLocked()
    {
        if (_active is null) return;
        var now = _time.GetUtcNow().UtcDateTime;
        foreach (var expired in _active.Handshakes.Where(kv => kv.Value.ExpiresAt <= now).Select(kv => kv.Key).ToArray())
        {
            if (_active.Handshakes.Remove(expired, out var hs))
                hs.ZeroSecrets();
        }
    }

    static string NormalizeCode(string? rawCode)
    {
        if (string.IsNullOrWhiteSpace(rawCode)) return string.Empty;
        var sb = new StringBuilder(rawCode.Length);
        foreach (var ch in rawCode)
        {
            if (ch == '-' || char.IsWhiteSpace(ch)) continue;
            sb.Append(char.ToUpperInvariant(ch));
        }
        return sb.ToString();
    }

    static string NormalizeBrowserKind(string? deviceKind)
    {
        var trimmed = deviceKind?.Trim() ?? "";
        if (string.Equals(trimmed, "mobile-browser", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "mobile", StringComparison.OrdinalIgnoreCase))
        {
            return "mobile-browser";
        }
        return "browser";
    }

    static string NormalizeDeviceLabel(string? deviceLabel, string normalizedKind)
    {
        var fallback = normalizedKind == "mobile-browser" ? "Mobile browser" : "Browser";
        return NetworkStateStore.SanitizeDeviceLabel(deviceLabel, fallback);
    }

    void RecordWrongAttemptLocked(out bool lockedOut)
    {
        lockedOut = false;
        if (_active is null) return;
        _active.WrongAttempts++;
        if (_active.WrongAttempts >= MaxWrongAttempts)
        {
            _active.ZeroAllSecrets();
            _active = null;
            lockedOut = true;
        }
    }

    bool ExpireLockedIfNeeded()
    {
        if (_active is not null && _time.GetUtcNow().UtcDateTime >= _active.ExpiresAt)
        {
            _active.ZeroAllSecrets();
            _active = null;
            return true;
        }
        return false;
    }

    public static string GenerateCode()
    {
        var sb = new StringBuilder(9);
        for (var i = 0; i < 8; i++)
        {
            if (i == 4) sb.Append('-');
            sb.Append(CodeAlphabet[RandomNumberGenerator.GetInt32(CodeAlphabet.Length)]);
        }
        return sb.ToString();
    }
}
