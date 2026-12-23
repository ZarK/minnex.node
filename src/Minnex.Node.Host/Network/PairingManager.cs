using System.Security.Cryptography;
using System.Text;

namespace Minnex.Node.Host.Network;

/// <summary>
/// Manages active 10-minute SPAKE2 pairing windows with strict 5-wrong-attempt lockout.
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
    }

    sealed record PendingHandshake(
        string DeviceLabel,
        string DeviceKind,
        Spake2.ServerChallenge Challenge,
        DateTime ExpiresAt);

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
        string PublicShareBBase64);

    public sealed record FinishHandshakeResult(
        string ServerConfirmationBase64,
        PairedDeviceView Device,
        string Token,
        string ServerCertSha256,
        string SealedTokenBase64);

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

                var now = _time.GetUtcNow().UtcDateTime;
                foreach (var expired in _active.Handshakes.Where(kv => kv.Value.ExpiresAt <= now).Select(kv => kv.Key).ToArray())
                    _active.Handshakes.Remove(expired);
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
                    string.IsNullOrWhiteSpace(deviceLabel) ? "Paired device" : deviceLabel.Trim(),
                    string.IsNullOrWhiteSpace(deviceKind) ? "browser" : deviceKind.Trim(),
                    challenge,
                    _time.GetUtcNow().UtcDateTime + TimeSpan.FromMinutes(2));

                return new StartHandshakeResult(sessionId, Convert.ToBase64String(challenge.PublicShareB));
            }
        }
        finally
        {
            if (closed) onWindowClosed?.Invoke();
        }
    }

    public FinishHandshakeResult FinishHandshake(string sessionId, string clientConfirmationBase64, string? serverCertSha256)
    {
        byte[] cA;
        try { cA = Convert.FromBase64String(clientConfirmationBase64 ?? ""); }
        catch (FormatException) { throw new PairingException(400, "invalid_input", "confirmation must be valid base64."); }
        if (!Spake2.IsSha256Hex(serverCertSha256))
            throw new PairingException(500, "tls_unavailable", "The gateway TLS certificate digest is unavailable; pairing cannot bind the certificate pin.");

        var closed = false;
        try
        {
            PendingHandshake handshake;
            lock (_gate)
            {
                closed = ExpireLockedIfNeeded();
                if (_active is null)
                    throw new PairingException(403, "pairing_closed", "No pairing session is currently open.");

                if (string.IsNullOrWhiteSpace(sessionId) || !_active.Handshakes.Remove(sessionId, out handshake!))
                {
                    RecordWrongAttemptLocked(out var lockedOut);
                    if (lockedOut) closed = true;
                    throw new PairingException(lockedOut ? 429 : 403, lockedOut ? "pairing_locked" : "invalid_session",
                        lockedOut ? "Pairing closed after 5 failed attempts." : "Pairing handshake session is unknown or expired.");
                }

                if (_time.GetUtcNow().UtcDateTime > handshake.ExpiresAt
                    || !Spake2.VerifyConfirmation(handshake.Challenge.ExpectedClientConfirmation, cA))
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
            var sealedToken = Spake2.SealPairingSecret(handshake.Challenge.SharedKey, sessionId, serverCertSha256!, token);
            return new FinishHandshakeResult(
                Convert.ToBase64String(handshake.Challenge.ServerConfirmation),
                device,
                token,
                serverCertSha256!,
                sealedToken);
        }
        finally
        {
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
            _active = null;
            lockedOut = true;
        }
    }

    bool ExpireLockedIfNeeded()
    {
        if (_active is not null && _time.GetUtcNow().UtcDateTime >= _active.ExpiresAt)
        {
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
