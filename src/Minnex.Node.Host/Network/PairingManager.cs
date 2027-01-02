using System.Security.Cryptography;
using System.Text;
using Tjalve.Minnex.Storage.Security;

namespace Minnex.Node.Host.Network;

/// <summary>
/// Single authority for pairing invite lifecycle in <c>Minnex.Node</c> (Spec §3.6).
/// Manages scoped invites (<c>inv_&lt;16 hex&gt;</c>) with explicit <c>usageMode</c>
/// (<c>single_use</c> default vs <c>multi_device_window</c>), explicit <c>approvedGrants</c>,
/// live redemption counts, 5-wrong-attempt lockout, and SPAKE2 / <c>minnex-pair-v2</c> handshakes.
/// </summary>
public sealed class PairingManager(
    NetworkStateStore stateStore,
    TimeProvider? time = null,
    Action<PairingManager.ActivePairingWindow>? onWindowOpened = null,
    Action? onWindowClosed = null)
{
    public const int MaxWrongAttempts = 5;
    public const int MaxConcurrentInvites = 32;
    public static readonly TimeSpan DefaultWindowDuration = TimeSpan.FromMinutes(10);

    // Unambiguous Crockford-like 32-character alphabet (no 0/O, 1/I/L).
    const string CodeAlphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";

    readonly TimeProvider _time = time ?? TimeProvider.System;
    readonly Lock _gate = new();
    readonly Dictionary<string, ActiveInviteState> _invites = new(StringComparer.Ordinal);
    long _nextOrder;

    sealed class ActiveInviteState(
        string id,
        string code,
        DateTime createdAt,
        DateTime expiresAt,
        string usageMode,
        IReadOnlyList<ApprovedGrantTemplate> approvedGrants,
        string? landingApp,
        long order)
    {
        public string Id { get; } = id;
        public string Code { get; } = code;
        public DateTime CreatedAt { get; } = createdAt;
        public DateTime ExpiresAt { get; } = expiresAt;
        public string UsageMode { get; } = usageMode;
        public IReadOnlyList<ApprovedGrantTemplate> ApprovedGrants { get; } = approvedGrants;
        public string? LandingApp { get; } = landingApp;
        public long Order { get; } = order;
        public int WrongAttempts { get; set; }
        public int RedemptionCount { get; set; }
        public Dictionary<string, PendingHandshake> Handshakes { get; } = new(StringComparer.Ordinal);

        public ActivePairingWindow ToView() => new(
            WindowId: Id,
            InviteId: Id,
            Code: Code,
            CreatedAt: CreatedAt,
            ExpiresAt: ExpiresAt,
            RemainingAttempts: Math.Max(0, MaxWrongAttempts - WrongAttempts),
            UsageMode: UsageMode,
            RedemptionCount: RedemptionCount,
            ApprovedGrants: ApprovedGrants,
            LandingApp: LandingApp);

        public void ZeroAllSecrets()
        {
            foreach (var hs in Handshakes.Values)
                hs.ZeroSecrets();
            Handshakes.Clear();
        }
    }

    sealed record PendingHandshake(
        string InviteId,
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
        string InviteId,
        string Code,
        DateTime CreatedAt,
        DateTime ExpiresAt,
        int RemainingAttempts,
        string UsageMode = InviteUsageModes.SingleUse,
        int RedemptionCount = 0,
        IReadOnlyList<ApprovedGrantTemplate>? ApprovedGrants = null,
        string? LandingApp = null);

    public sealed record PairingStatusView(
        bool Active,
        DateTime? ExpiresAt,
        int RemainingAttempts,
        int ActiveInviteCount = 0,
        string? ActiveInviteId = null,
        string? UsageMode = null,
        int RedemptionCount = 0);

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
        DeviceRecord DeviceRecord,
        string Token,
        string InviteId,
        string? LandingApp);

    public sealed class PairingException(int status, string code, string message) : Exception(message)
    {
        public int Status { get; } = status;
        public string Code { get; } = code;
    }

    public ActivePairingWindow OpenWindow(
        TimeSpan? duration = null,
        string usageMode = InviteUsageModes.SingleUse,
        IReadOnlyList<ApprovedGrantTemplate>? approvedGrants = null,
        string? landingApp = null)
    {
        var ttl = duration ?? DefaultWindowDuration;
        if (ttl <= TimeSpan.Zero || ttl > TimeSpan.FromMinutes(30))
            throw new ArgumentOutOfRangeException(nameof(duration), "Pairing window duration must be between 1 second and 30 minutes.");
        if (!InviteUsageModes.IsValid(usageMode))
            throw new ArgumentException($"usageMode must be '{InviteUsageModes.SingleUse}' or '{InviteUsageModes.MultiDeviceWindow}'.", nameof(usageMode));

        var grants = approvedGrants ?? [];

        ActivePairingWindow opened;
        lock (_gate)
        {
            ExpireLockedIfNeeded();
            if (_invites.Count >= MaxConcurrentInvites)
            {
                var oldest = _invites.Values.OrderBy(i => i.Order).First();
                oldest.ZeroAllSecrets();
                _invites.Remove(oldest.Id);
            }

            var id = "inv_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            var code = GenerateCode();
            var now = _time.GetUtcNow().UtcDateTime;
            var expires = now + ttl;
            var invite = new ActiveInviteState(id, code, now, expires, usageMode, grants, landingApp, ++_nextOrder);
            _invites[id] = invite;
            opened = invite.ToView();
        }

        onWindowOpened?.Invoke(opened);
        return opened;
    }

    /// <summary>Closes all currently open pairing invites and stops mDNS.</summary>
    public void CloseWindow()
    {
        var hadAny = false;
        lock (_gate)
        {
            if (_invites.Count > 0)
            {
                foreach (var inv in _invites.Values)
                    inv.ZeroAllSecrets();
                _invites.Clear();
                hadAny = true;
            }
        }
        if (hadAny) onWindowClosed?.Invoke();
    }

    /// <summary>Closes one specific invite by <paramref name="inviteId"/>; stops mDNS when no active invites remain.</summary>
    public bool CloseInvite(string inviteId)
    {
        if (string.IsNullOrWhiteSpace(inviteId)) return false;
        var removed = false;
        var allClosed = false;
        lock (_gate)
        {
            var expiredAll = ExpireLockedIfNeeded();
            if (_invites.Remove(inviteId, out var inv))
            {
                inv.ZeroAllSecrets();
                removed = true;
                allClosed = _invites.Count == 0;
            }
            else
            {
                allClosed = expiredAll;
            }
        }
        if (allClosed) onWindowClosed?.Invoke();
        return removed;
    }

    /// <summary>Closes every active invite whose metadata/grants satisfy <paramref name="predicate"/>.</summary>
    public int CloseInvitesMatching(Func<ActivePairingWindow, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        var removedCount = 0;
        var shouldNotifyClosed = false;
        lock (_gate)
        {
            var hadBefore = _invites.Count > 0;
            ExpireLockedIfNeeded();
            var toRemove = new List<string>();
            foreach (var inv in _invites.Values)
            {
                if (predicate(inv.ToView()))
                    toRemove.Add(inv.Id);
            }
            foreach (var id in toRemove)
            {
                if (_invites.Remove(id, out var inv))
                {
                    inv.ZeroAllSecrets();
                    removedCount++;
                }
            }
            if (hadBefore && _invites.Count == 0)
                shouldNotifyClosed = true;
        }
        if (shouldNotifyClosed) onWindowClosed?.Invoke();
        return removedCount;
    }

    public PairingStatusView GetStatus()
    {
        var allClosed = false;
        PairingStatusView status;
        lock (_gate)
        {
            allClosed = ExpireLockedIfNeeded();
            var latest = LatestInviteLocked();
            status = latest is null
                ? new PairingStatusView(false, null, 0, 0)
                : new PairingStatusView(
                    true,
                    latest.ExpiresAt,
                    Math.Max(0, MaxWrongAttempts - latest.WrongAttempts),
                    _invites.Count,
                    latest.Id,
                    latest.UsageMode,
                    latest.RedemptionCount);
        }
        if (allClosed) onWindowClosed?.Invoke();
        return status;
    }

    public ActivePairingWindow? GetActiveWindow(string? inviteId = null)
    {
        var allClosed = false;
        ActivePairingWindow? active;
        lock (_gate)
        {
            allClosed = ExpireLockedIfNeeded();
            var target = !string.IsNullOrWhiteSpace(inviteId)
                ? (_invites.TryGetValue(inviteId, out var inv) ? inv : null)
                : LatestInviteLocked();
            active = target?.ToView();
        }
        if (allClosed) onWindowClosed?.Invoke();
        return active;
    }

    public IReadOnlyList<ActivePairingWindow> ListActiveWindows()
    {
        var allClosed = false;
        ActivePairingWindow[] list;
        lock (_gate)
        {
            allClosed = ExpireLockedIfNeeded();
            list = _invites.Values.OrderByDescending(i => i.Order).Select(i => i.ToView()).ToArray();
        }
        if (allClosed) onWindowClosed?.Invoke();
        return list;
    }

    /// <summary>Starts a classical SPAKE2 (<c>minnex-pair-v1</c>) handshake for backward compatibility.</summary>
    public StartHandshakeResult StartHandshake(
        string publicShareABase64,
        string deviceLabel,
        string deviceKind,
        string? inviteId = null)
    {
        byte[] pA;
        try { pA = Convert.FromBase64String(publicShareABase64 ?? ""); }
        catch (FormatException) { throw new PairingException(400, "invalid_input", "pA must be valid base64."); }

        var allClosed = false;
        try
        {
            lock (_gate)
            {
                allClosed = ExpireLockedIfNeeded();
                var invite = ResolveInviteForHandshakeLocked(inviteId, deviceKind);
                if (invite is null)
                    throw new PairingException(403, "pairing_closed", "No pairing session is currently open.");

                PruneExpiredHandshakesLocked(invite);
                if (invite.Handshakes.Count >= 64)
                    throw new PairingException(429, "pairing_busy", "Too many pairing handshakes are in progress. Try again shortly.");

                Spake2.ServerChallenge challenge;
                try
                {
                    challenge = Spake2.RespondServer(invite.Code, pA);
                }
                catch (CryptographicException e)
                {
                    RecordWrongAttemptLocked(invite, out var lockedOut, out var emptied);
                    if (emptied) allClosed = true;
                    throw new PairingException(lockedOut ? 429 : 400, lockedOut ? "pairing_locked" : "invalid_spake2",
                        lockedOut ? "Pairing closed after 5 failed attempts." : e.Message);
                }

                var sessionId = "hs_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
                invite.Handshakes[sessionId] = new PendingHandshake(
                    invite.Id,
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
            if (allClosed) onWindowClosed?.Invoke();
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
        string deviceKind,
        string? inviteId = null)
    {
        if (!Spake2.IsSha256Hex(serverCertSha256))
            throw new PairingException(500, "tls_unavailable", "The gateway TLS certificate digest is unavailable; pairing cannot bind the certificate pin.");

        var allClosed = false;
        try
        {
            lock (_gate)
            {
                allClosed = ExpireLockedIfNeeded();
                var invite = ResolveInviteForHandshakeLocked(inviteId, deviceKind);
                if (invite is null)
                    throw new PairingException(403, "pairing_closed", "No pairing session is currently open.");

                PruneExpiredHandshakesLocked(invite);
                if (invite.Handshakes.Count >= 64)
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
                    RecordWrongAttemptLocked(invite, out var lockedOut, out var emptied);
                    if (emptied) allClosed = true;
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
                    RecordWrongAttemptLocked(invite, out var lockedOut, out var emptied);
                    if (emptied) allClosed = true;
                    throw new PairingException(lockedOut ? 429 : 400, lockedOut ? "pairing_locked" : "invalid_mlkem768",
                        lockedOut ? "Pairing closed after 5 failed attempts." : "mlkem768Ek must be valid base64.");
                }

                Spake2.ServerChallengeV2 challenge;
                try
                {
                    challenge = Spake2.RespondServerV2(invite.Code, pA, mlkemEk, serverCertSha256!);
                }
                catch (CryptographicException e)
                {
                    RecordWrongAttemptLocked(invite, out var lockedOut, out var emptied);
                    if (emptied) allClosed = true;
                    var isKemError = e.Message.Contains("ML-KEM", StringComparison.OrdinalIgnoreCase);
                    throw new PairingException(
                        lockedOut ? 429 : 400,
                        lockedOut ? "pairing_locked" : (isKemError ? "invalid_mlkem768" : "invalid_spake2"),
                        lockedOut ? "Pairing closed after 5 failed attempts." : e.Message);
                }

                var sessionId = "hs_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
                invite.Handshakes[sessionId] = new PendingHandshake(
                    invite.Id,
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
            if (allClosed) onWindowClosed?.Invoke();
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

        var allClosed = false;
        PendingHandshake? handshake = null;
        IReadOnlyList<ApprovedGrantTemplate> approvedGrants;
        string inviteId;
        try
        {
            lock (_gate)
            {
                allClosed = ExpireLockedIfNeeded();
                if (_invites.Count == 0)
                    throw new PairingException(403, "pairing_closed", "No pairing session is currently open.");

                ActiveInviteState? ownerInvite = null;
                if (!string.IsNullOrWhiteSpace(sessionId))
                {
                    foreach (var inv in _invites.Values)
                    {
                        if (inv.Handshakes.Remove(sessionId, out handshake))
                        {
                            ownerInvite = inv;
                            break;
                        }
                    }
                }

                if (ownerInvite is null || handshake is null)
                {
                    var fallbackInvite = LatestInviteLocked()!;
                    RecordWrongAttemptLocked(fallbackInvite, out var lockedOut, out var emptied);
                    if (emptied) allClosed = true;
                    throw new PairingException(lockedOut ? 429 : 403, lockedOut ? "pairing_locked" : "invalid_session",
                        lockedOut ? "Pairing closed after 5 failed attempts." : "Pairing handshake session is unknown or expired.");
                }

                var protocolOk = handshake.Protocol == Spake2.PairingProtocolV2
                    ? string.Equals(requestedProtocol, Spake2.PairingProtocolV2, StringComparison.Ordinal)
                    : (requestedProtocol is null || string.Equals(requestedProtocol, Spake2.PairingProtocolV1, StringComparison.Ordinal));
                if (!protocolOk)
                {
                    RecordWrongAttemptLocked(ownerInvite, out var lockedOut, out var emptied);
                    if (emptied) allClosed = true;
                    throw new PairingException(lockedOut ? 429 : 400, lockedOut ? "pairing_locked" : "protocol_mismatch",
                        lockedOut ? "Pairing closed after 5 failed attempts." : $"Handshake protocol mismatch: expected {handshake.Protocol}.");
                }

                if (handshake.BoundCertSha256 is not null
                    && !string.Equals(handshake.BoundCertSha256, serverCertSha256, StringComparison.Ordinal))
                {
                    RecordWrongAttemptLocked(ownerInvite, out var lockedOut, out var emptied);
                    if (emptied) allClosed = true;
                    throw new PairingException(lockedOut ? 429 : 403, lockedOut ? "pairing_locked" : "tls_mismatch",
                        lockedOut ? "Pairing closed after 5 failed attempts." : "Gateway TLS certificate changed during pairing handshake.");
                }

                if (_time.GetUtcNow().UtcDateTime > handshake.ExpiresAt
                    || !Spake2.VerifyConfirmation(handshake.ExpectedClientConfirmation, cA))
                {
                    RecordWrongAttemptLocked(ownerInvite, out var lockedOut, out var emptied);
                    if (emptied) allClosed = true;
                    throw new PairingException(
                        lockedOut ? 429 : 403,
                        lockedOut ? "pairing_locked" : "invalid_pairing_code",
                        lockedOut
                            ? "Pairing closed immediately after 5 wrong attempts. Start a new pairing session on the host."
                            : "The pairing code did not match.");
                }

                approvedGrants = ownerInvite.ApprovedGrants;
                inviteId = ownerInvite.Id;
                ownerInvite.RedemptionCount++;
                if (string.Equals(ownerInvite.UsageMode, InviteUsageModes.SingleUse, StringComparison.Ordinal))
                {
                    ownerInvite.ZeroAllSecrets();
                    _invites.Remove(ownerInvite.Id);
                    if (_invites.Count == 0) allClosed = true;
                }
            }

            var (device, token) = stateStore.AddDevice(handshake.DeviceLabel, handshake.DeviceKind, approvedGrants, inviteId);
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
            if (allClosed) onWindowClosed?.Invoke();
        }
    }

    public RedeemCodeResult RedeemCode(
        string? rawCode,
        string? deviceLabel,
        string? deviceKind,
        string? inviteId = null,
        string? requestedApp = null)
    {
        var normalized = NormalizeCode(rawCode);
        var actualBytes = Encoding.UTF8.GetBytes(normalized);
        var allClosed = false;
        IReadOnlyList<ApprovedGrantTemplate> approvedGrants;
        string matchedInviteId;
        string? landingApp;

        try
        {
            lock (_gate)
            {
                allClosed = ExpireLockedIfNeeded();
                if (_invites.Count == 0)
                    throw new PairingException(403, "pairing_closed", "No pairing session is currently open. Generate a new code in Settings.");

                ActiveInviteState? matched = null;
                if (!string.IsNullOrWhiteSpace(inviteId))
                {
                    if (!_invites.TryGetValue(inviteId, out var explicitInvite))
                        throw new PairingException(403, "pairing_closed", "That pairing invite is closed or expired.");

                    var expectedBytes = Encoding.UTF8.GetBytes(NormalizeCode(explicitInvite.Code));
                    if (expectedBytes.Length == 0 || !CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
                    {
                        RecordWrongAttemptLocked(explicitInvite, out var lockedOut, out var emptied);
                        if (emptied) allClosed = true;
                        throw new PairingException(
                            lockedOut ? 429 : 403,
                            lockedOut ? "pairing_locked" : "invalid_code",
                            lockedOut ? "Pairing closed after 5 failed attempts." : "That pairing code is not valid.");
                    }
                    matched = explicitInvite;
                }
                else
                {
                    foreach (var inv in _invites.Values.OrderByDescending(i => i.Order))
                    {
                        var expectedBytes = Encoding.UTF8.GetBytes(NormalizeCode(inv.Code));
                        if (expectedBytes.Length > 0 && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
                        {
                            matched = inv;
                            break;
                        }
                    }

                    if (matched is null)
                    {
                        var targetForPenalty = LatestInviteLocked()!;
                        RecordWrongAttemptLocked(targetForPenalty, out var lockedOut, out var emptied);
                        if (emptied) allClosed = true;
                        throw new PairingException(
                            lockedOut ? 429 : 403,
                            lockedOut ? "pairing_locked" : "invalid_code",
                            lockedOut ? "Pairing closed after 5 failed attempts." : "That pairing code is not valid.");
                    }
                }

                // Browser code redemption requires at least one app:view or app:edit grant.
                // Compute-only or admin-only invites must pair over minnex-pair-v2 Bearer handshakes.
                var hasBrowserAppGrant = matched.ApprovedGrants.Any(g => g.Type is GrantTypes.AppView or GrantTypes.AppEdit);
                if (!hasBrowserAppGrant)
                {
                    throw new PairingException(
                        403,
                        "device_scope_forbidden",
                        "This invite does not grant browser app access. Pair compute or admin devices via minnex-pair-v2.");
                }

                if (!string.IsNullOrWhiteSpace(requestedApp))
                {
                    var coversRequested = matched.ApprovedGrants.Any(g =>
                        g.Type is GrantTypes.AppView or GrantTypes.AppEdit
                        && g.Target is not null
                        && ((string.Equals(g.Target.Kind, "app", StringComparison.Ordinal)
                                && string.Equals(g.Target.App, requestedApp, StringComparison.Ordinal))
                            || (string.Equals(g.Target.Kind, "suite", StringComparison.Ordinal)
                                && (g.Target.IncludeFutureApps
                                    || (g.Target.GrantedAppsSnapshot?.Contains(requestedApp, StringComparer.Ordinal) == true)))));
                    if (!coversRequested)
                    {
                        throw new PairingException(
                            403,
                            "grant_missing",
                            $"This invite does not grant access to '{requestedApp}'.");
                    }
                }

                approvedGrants = matched.ApprovedGrants;
                matchedInviteId = matched.Id;
                landingApp = matched.LandingApp;
                matched.RedemptionCount++;

                if (string.Equals(matched.UsageMode, InviteUsageModes.SingleUse, StringComparison.Ordinal))
                {
                    matched.ZeroAllSecrets();
                    _invites.Remove(matched.Id);
                    if (_invites.Count == 0) allClosed = true;
                }
            }

            var kind = NormalizeBrowserKind(deviceKind);
            var label = NormalizeDeviceLabel(deviceLabel, kind);
            var (device, token) = stateStore.AddDevice(label, kind, approvedGrants, matchedInviteId);
            var record = stateStore.GetDevice(device.Id)
                ?? throw new PairingException(500, "internal", "Paired device record could not be loaded.");
            return new RedeemCodeResult(device, record, token, matchedInviteId, landingApp);
        }
        finally
        {
            if (allClosed) onWindowClosed?.Invoke();
        }
    }

    ActiveInviteState? LatestInviteLocked()
    {
        ActiveInviteState? latest = null;
        foreach (var inv in _invites.Values)
        {
            if (latest is null || inv.Order > latest.Order)
                latest = inv;
        }
        return latest;
    }

    ActiveInviteState? ResolveInviteForHandshakeLocked(string? inviteId, string? deviceKind)
    {
        if (!string.IsNullOrWhiteSpace(inviteId))
            return _invites.TryGetValue(inviteId, out var explicitInv) ? explicitInv : null;

        if (_invites.Count == 1)
            return _invites.Values.First();

        if (string.Equals(deviceKind, DeviceKinds.Node, StringComparison.OrdinalIgnoreCase))
        {
            var computeInvite = _invites.Values
                .Where(i => i.ApprovedGrants.Any(g => g.Type == GrantTypes.ComputeSubmit))
                .OrderByDescending(i => i.Order)
                .FirstOrDefault();
            if (computeInvite is not null) return computeInvite;
        }

        return LatestInviteLocked();
    }

    void PruneExpiredHandshakesLocked(ActiveInviteState invite)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        foreach (var expired in invite.Handshakes.Where(kv => kv.Value.ExpiresAt <= now).Select(kv => kv.Key).ToArray())
        {
            if (invite.Handshakes.Remove(expired, out var hs))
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
            return DeviceKinds.MobileBrowser;
        }
        return DeviceKinds.Browser;
    }

    static string NormalizeDeviceLabel(string? deviceLabel, string normalizedKind)
    {
        var fallback = normalizedKind == DeviceKinds.MobileBrowser ? "Mobile browser" : "Browser";
        return NetworkStateStore.SanitizeDeviceLabel(deviceLabel, fallback);
    }

    void RecordWrongAttemptLocked(ActiveInviteState invite, out bool lockedOut, out bool emptied)
    {
        lockedOut = false;
        emptied = false;
        invite.WrongAttempts++;
        if (invite.WrongAttempts >= MaxWrongAttempts)
        {
            invite.ZeroAllSecrets();
            _invites.Remove(invite.Id);
            lockedOut = true;
            emptied = _invites.Count == 0;
        }
    }

    bool ExpireLockedIfNeeded()
    {
        if (_invites.Count == 0) return false;
        var now = _time.GetUtcNow().UtcDateTime;
        var expired = _invites.Values.Where(i => now >= i.ExpiresAt).Select(i => i.Id).ToArray();
        if (expired.Length == 0) return false;
        foreach (var id in expired)
        {
            if (_invites.Remove(id, out var inv))
                inv.ZeroAllSecrets();
        }
        return _invites.Count == 0;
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
