using System.Net;
using System.Net.Http.Headers;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Tray;

namespace Minnex.Node.Host.Pool;

/// <summary>Snapshot of the host's user-facing control toggles (pause, autostart, remote compute, tray status).</summary>
public sealed record NodeControlsView(
    PauseStatusView Pause,
    AutostartStatusView Autostart,
    bool AllowRemoteCompute,
    TrayStatusView Tray,
    bool LocalWorkerEnabled = true);

/// <summary>Current platform tray adapter state and persisted preference.</summary>
public sealed record TrayStatusView(string Backend, bool Active, bool Enabled = true);

/// <summary>
/// HTTP endpoints for batch <c>library.analyze</c>, multi-Node compute pool management, pause/autostart/remote-compute
/// controls, and system tray menu dispatch.
/// </summary>
public static class PoolEndpoints
{
    public static void Map(
        WebApplication app,
        ComputePoolManager pool,
        AutostartManager autostart,
        TrayController trayController,
        ISystemTrayAdapter trayAdapter,
        SystemTrayHostedService trayHost,
        NetworkGatewayService? gateway = null)
    {
        app.MapPost("/v1/library/analyze", async (HttpContext context, CancellationToken aborted) => await WorkEndpoints.Answer(async () =>
        {
            var body = await WorkEndpoints.Read<JsonObject>(context, "a library.analyze request");
            var request = LibraryAnalyzeContract.ParseJson(body);
            var response = await pool.AnalyzeLocalAsync(request, isRemoteRequest: false, aborted);
            return Results.Json(LibraryAnalyzeContract.ToJson(response), NodeJson.Options);
        }));

        app.MapGet("/v1/pool", () => Results.Json(pool.GetPoolStatus(), NodeJson.Options));

        app.MapPost("/v1/pool/analyze", async (HttpContext context, CancellationToken aborted) => await WorkEndpoints.Answer(async () =>
        {
            var body = await WorkEndpoints.Read<JsonObject>(context, "a pool library.analyze request");
            var request = LibraryAnalyzeContract.ParseJson(body);
            var response = await pool.AnalyzePoolAsync(request, aborted);
            return Results.Json(SerializePoolResponse(response), NodeJson.Options);
        }));

        app.MapGet("/v1/pool/nodes", () =>
            Results.Json(new ItemList<PoolNodeView>(pool.GetPoolStatus().Nodes), NodeJson.Options));

        app.MapPost("/v1/pool/nodes", async (HttpContext context, CancellationToken _) => await WorkEndpoints.Answer(async () =>
        {
            var peer = await WorkEndpoints.Read<PoolPeerConfig>(context, "a peer node configuration");
            if (peer is null) throw NodeFailure.Invalid("Peer node configuration is required.");
            var view = pool.UpsertPeer(peer);
            return Results.Json(view, NodeJson.Options, statusCode: 201);
        }));

        app.MapPost("/v1/pool/pair", async (HttpContext context, CancellationToken aborted) => await WorkEndpoints.Answer(async () =>
        {
            var req = await WorkEndpoints.Read<PairPeerNodeRequest>(context, "a peer pairing request");
            if (req is null) throw NodeFailure.Invalid("Peer pairing payload is required.");
            var localLabel = gateway?.StateStore.ComputerName ?? "Minnex Node";
            var view = await PairPeerNodeAsync(pool, req, localLabel, aborted, gateway);
            return Results.Json(view, NodeJson.Options, statusCode: 201);
        }));

        app.MapPatch("/v1/pool/nodes/{id}", async (HttpContext context, string id) => await WorkEndpoints.Answer(async () =>
        {
            var body = await WorkEndpoints.Read<TogglePeerRequest>(context, "a peer node toggle");
            if (body?.Enabled is not { } peerEnabled) throw NodeFailure.Invalid("enabled is required.", "enabled");
            var updated = pool.SetPeerEnabled(id, peerEnabled);
            return updated is not null
                ? Results.Json(updated, NodeJson.Options)
                : NodeErrors.Result(404, "not_found", $"No peer node '{id}'.");
        }));

        app.MapDelete("/v1/pool/nodes/{id}", (string id) =>
        {
            try
            {
                return pool.RemovePeer(id)
                    ? Results.Json(new { removed = id }, NodeJson.Options)
                    : NodeErrors.Result(404, "not_found", $"No peer node '{id}'.");
            }
            catch (NodeFailure failure)
            {
                return failure.ToResult();
            }
        });

        app.MapGet("/v1/controls", () =>
            Results.Json(ReadControls(pool, autostart, trayAdapter, gateway?.CurrentSettings.TrayEnabled ?? true), NodeJson.Options));

        app.MapPost("/v1/controls/pause", async (HttpContext context, CancellationToken _) => await WorkEndpoints.Answer(async () =>
        {
            var body = await WorkEndpoints.Read<PauseRequest>(context, "a pause request");
            PauseStatusView status;
            if (body?.UntilResumed == true)
            {
                status = pool.Pause.PauseIndefinitely();
            }
            else
            {
                var minutes = body?.DurationMinutes ?? 60;
                if (!double.IsFinite(minutes) || minutes <= 0 || minutes > 43200)
                    throw NodeFailure.Invalid("durationMinutes must be between 1 and 43200.", "durationMinutes");
                status = pool.Pause.PauseFor(TimeSpan.FromMinutes(minutes));
            }
            trayAdapter.RefreshMenu(trayController.BuildMenu());
            return Results.Json(status, NodeJson.Options);
        }));

        app.MapPost("/v1/controls/resume", () =>
        {
            var status = pool.Pause.Resume();
            trayAdapter.RefreshMenu(trayController.BuildMenu());
            return Results.Json(status, NodeJson.Options);
        });

        app.MapPut("/v1/controls/autostart", async (HttpContext context, CancellationToken _) => await WorkEndpoints.Answer(async () =>
        {
            var body = await WorkEndpoints.Read<ToggleEnabledRequest>(context, "an autostart toggle");
            if (body?.Enabled is not { } autostartEnabled) throw NodeFailure.Invalid("enabled is required.", "enabled");
            var status = autostart.SetEnabled(autostartEnabled);
            trayAdapter.RefreshMenu(trayController.BuildMenu());
            return Results.Json(status, NodeJson.Options);
        }));

        app.MapPut("/v1/controls/remote-compute", async (HttpContext context, CancellationToken aborted) => await WorkEndpoints.Answer(async () =>
        {
            var body = await WorkEndpoints.Read<ToggleEnabledRequest>(context, "a remote-compute toggle");
            if (body?.Enabled is not { } remoteEnabled) throw NodeFailure.Invalid("enabled is required.", "enabled");
            var enabled = await pool.SetRemoteComputeAsync(remoteEnabled, aborted);
            trayAdapter.RefreshMenu(trayController.BuildMenu());
            return Results.Json(new { allowRemoteCompute = enabled }, NodeJson.Options);
        }));

        app.MapGet("/v1/tray", () =>
            Results.Json(ReadTrayStatus(trayAdapter, gateway?.CurrentSettings.TrayEnabled ?? true), NodeJson.Options));

        app.MapPut("/v1/tray", async (HttpContext context, CancellationToken aborted) => await WorkEndpoints.Answer(async () =>
        {
            var body = await WorkEndpoints.Read<ToggleEnabledRequest>(context, "a tray toggle");
            if (body?.Enabled is not { } trayEnabled) throw NodeFailure.Invalid("enabled is required.", "enabled");
            var enabled = trayEnabled;
            if (gateway is not null)
                enabled = await gateway.SetTrayEnabledAsync(trayEnabled, aborted);
            trayHost.Apply(enabled);
            return Results.Json(ReadTrayStatus(trayAdapter, enabled), NodeJson.Options);
        }));

        app.MapGet("/v1/tray/menu", () =>
            Results.Json(trayController.BuildMenu(), NodeJson.Options));

        app.MapPost("/v1/tray/action", async (HttpContext context, CancellationToken aborted) => await WorkEndpoints.Answer(async () =>
        {
            var body = await WorkEndpoints.Read<TrayActionRequest>(context, "a tray action request");
            if (body is null || string.IsNullOrWhiteSpace(body.Action))
                throw NodeFailure.Invalid("action is required.", "action");
            var result = await trayController.InvokeAsync(body.Action, aborted);
            trayAdapter.RefreshMenu(trayController.BuildMenu());
            return Results.Json(result, NodeJson.Options);
        }));
    }

    public static TrayStatusView ReadTrayStatus(ISystemTrayAdapter trayAdapter, bool enabled = true) =>
        new(trayAdapter.BackendName, trayAdapter.IsActive, enabled);

    public static NodeControlsView ReadControls(
        ComputePoolManager pool,
        AutostartManager autostart,
        ISystemTrayAdapter trayAdapter,
        bool trayEnabled = true) => new(
            pool.Pause.GetStatus(),
            autostart.GetStatus(),
            pool.AllowRemoteCompute,
            ReadTrayStatus(trayAdapter, trayEnabled),
            pool.LocalWorkerEnabled);

    public static async Task<PoolNodeView> PairPeerNodeAsync(
        ComputePoolManager pool,
        PairPeerNodeRequest req,
        string localDeviceLabel,
        CancellationToken ct,
        NetworkGatewayService? gateway = null)
    {
        if (string.IsNullOrWhiteSpace(req.PairUrl))
            throw NodeFailure.Invalid("pairUrl is required.", "pairUrl");
        if (!Uri.TryCreate(req.PairUrl.Trim(), UriKind.Absolute, out var uri) || !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
            throw NodeFailure.Invalid("pairUrl must be an https:// URL.", "pairUrl");
        if (!string.IsNullOrEmpty(uri.UserInfo))
            throw NodeFailure.Invalid("pairUrl must not include credentials.", "pairUrl");
        if (uri.Port is 80 or 443 or <= 0)
            throw NodeFailure.Invalid("pairUrl must include the unprivileged HTTPS port of the remote Node.", "pairUrl");

        var rawCode = req.Code;
        // Prefer fragment (#code=XXXX-XXXX) per Spec §5.1, falling back to query string only for legacy pasted inputs.
        if (string.IsNullOrWhiteSpace(rawCode) && !string.IsNullOrEmpty(uri.Fragment))
        {
            foreach (var part in uri.Fragment.TrimStart('#').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length == 2 && string.Equals(kv[0], "code", StringComparison.OrdinalIgnoreCase))
                {
                    rawCode = Uri.UnescapeDataString(kv[1]);
                    break;
                }
            }
        }
        if (string.IsNullOrWhiteSpace(rawCode) && !string.IsNullOrEmpty(uri.Query))
        {
            foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length == 2 && string.Equals(kv[0], "code", StringComparison.OrdinalIgnoreCase))
                {
                    rawCode = Uri.UnescapeDataString(kv[1]);
                    break;
                }
            }
        }
        string? inviteIdFromUrl = null;
        if (!string.IsNullOrEmpty(uri.Query))
        {
            foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var kv = part.Split('=', 2);
                if (kv.Length == 2 && string.Equals(kv[0], "invite", StringComparison.OrdinalIgnoreCase))
                {
                    inviteIdFromUrl = Uri.UnescapeDataString(kv[1]);
                    break;
                }
            }
        }
        var cleanCode = (rawCode ?? "").Trim().ToUpperInvariant().Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        if (cleanCode.Length != 8 || cleanCode.Any(ch => !"23456789ABCDEFGHJKLMNPQRSTUVWXYZ".Contains(ch, StringComparison.Ordinal)))
            throw NodeFailure.Invalid("Pairing code must be 8 characters from the Minnex pairing alphabet.", "code");
        var formattedCode = $"{cleanCode[..4]}-{cleanCode[4..]}";
        var baseUrl = $"{uri.Scheme.ToLowerInvariant()}://{uri.Host}:{uri.Port}";

        string? observedCertSha256 = null;
        using var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(5),
            UseProxy = false,
            EnableMultipleHttp2Connections = true,
            SslOptions =
            {
                EnabledSslProtocols = SslProtocols.None,
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert is null) return false;
                    observedCertSha256 = Convert.ToHexStringLower(SHA256.HashData(cert.GetRawCertData()));
                    return true;
                },
            },
        };
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(10),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));
        var token = timeoutCts.Token;

        // Probe /pair/info to negotiate minnex-pair-v2 whenever supported (refusing downgrade if advertised).
        var useV2 = false;
        string? infoCertSha256 = null;
        try
        {
            using var infoResp = await client.GetAsync($"{baseUrl}/pair/info", token);
            if (infoResp.IsSuccessStatusCode)
            {
                var infoObj = TryParseObj(await ReadBoundedTextAsync(infoResp.Content, 65536, token));
                if (infoObj?["supportedPairingProtocols"] is JsonArray protos
                    && protos.Any(p => string.Equals((string?)p, Spake2.PairingProtocolV2, StringComparison.Ordinal)))
                {
                    useV2 = true;
                    infoCertSha256 = ((string?)infoObj["tlsCertSha256"])?.Trim().ToLowerInvariant();
                }
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new NodeFailure(502, "peer_unreachable", $"Could not connect to {baseUrl}: {e.Message}");
        }

        string sessionId;
        string pairedToken;
        string reportedCertSha;

        if (useV2)
        {
            using var spakeV2 = Spake2.StartClientV2(formattedCode);
            JsonObject? startObj;
            try
            {
                using var startResp = await client.PostAsJsonAsync($"{baseUrl}/pair/start", new
                {
                    protocol = Spake2.PairingProtocolV2,
                    pA = Convert.ToBase64String(spakeV2.PublicShareA),
                    mlkem768Ek = Convert.ToBase64String(spakeV2.MlKem768Ek),
                    deviceLabel = localDeviceLabel,
                    deviceKind = "node",
                    inviteId = inviteIdFromUrl,
                }, NodeJson.Options, token);
                var startBody = await ReadBoundedTextAsync(startResp.Content, 65536, token);
                if (!startResp.IsSuccessStatusCode)
                {
                    var errObj = TryParseObj(startBody)?["error"];
                    var errCode = (string?)errObj?["code"] ?? "pair_failed";
                    var errMsg = (string?)errObj?["message"];
                    if (string.Equals(errCode, "pairing_closed", StringComparison.Ordinal))
                        errMsg = "No pairing session is currently open on that computer. Generate a compute invite code there first.";
                    else if (string.IsNullOrWhiteSpace(errMsg))
                        errMsg = $"Remote Node rejected pairing start ({(int)startResp.StatusCode}).";
                    throw new NodeFailure((int)startResp.StatusCode, errCode, errMsg);
                }
                startObj = TryParseObj(startBody);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new NodeFailure(502, "peer_unreachable", $"Could not connect to {baseUrl}: {e.Message}");
            }

            if (!string.Equals((string?)startObj?["protocol"], Spake2.PairingProtocolV2, StringComparison.Ordinal))
                throw new NodeFailure(502, "pairing_downgrade_refused", "Remote Node attempted to downgrade minnex-pair-v2.");

            sessionId = (string?)startObj?["sessionId"] ?? "";
            var pBBase64 = (string?)startObj?["pB"];
            var ctBase64 = (string?)startObj?["mlkem768Ct"];
            var startCertSha = ((string?)startObj?["tlsCertSha256"])?.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(pBBase64) || string.IsNullOrWhiteSpace(ctBase64))
                throw new NodeFailure(502, "invalid_peer_response", "Remote Node returned an incomplete minnex-pair-v2 challenge.");
            if (!Spake2.IsSha256Hex(startCertSha))
                throw new NodeFailure(502, "invalid_peer_response", "Remote Node did not report a valid 64-hex tlsCertSha256.");
            if (infoCertSha256 is not null && !string.Equals(infoCertSha256, startCertSha, StringComparison.Ordinal))
                throw new NodeFailure(502, "tls_mismatch", "Remote TLS certificate fingerprint changed between /pair/info and /pair/start.");
            if (observedCertSha256 is null)
                throw new NodeFailure(502, "tls_mismatch", "Remote TLS certificate could not be observed.");
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(startCertSha!), Encoding.ASCII.GetBytes(observedCertSha256.ToLowerInvariant())))
                throw new NodeFailure(502, "tls_mismatch", "Remote TLS certificate did not match the reported certificate digest.");

            byte[] pB;
            byte[] mlkemCt;
            try
            {
                pB = Convert.FromBase64String(pBBase64);
                mlkemCt = Convert.FromBase64String(ctBase64);
            }
            catch (FormatException)
            {
                throw new NodeFailure(502, "invalid_peer_response", "Remote Node returned invalid base64 in minnex-pair-v2 challenge.");
            }

            using var finishClientV2 = TryFinishV2(spakeV2, pB, mlkemCt, startCertSha!);
            System.Net.HttpStatusCode finishStatus;
            string finishBody;
            try
            {
                using var finishResp = await client.PostAsJsonAsync($"{baseUrl}/pair/finish", new
                {
                    sessionId,
                    protocol = Spake2.PairingProtocolV2,
                    confirmation = Convert.ToBase64String(finishClientV2.ClientConfirmation),
                }, NodeJson.Options, token);
                finishStatus = finishResp.StatusCode;
                finishBody = await ReadBoundedTextAsync(finishResp.Content, 65536, token);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new NodeFailure(502, "peer_unreachable", $"Could not connect to {baseUrl}: {e.Message}");
            }

            if ((int)finishStatus is < 200 or > 299)
            {
                var errCode = (string?)TryParseObj(finishBody)?["error"]?["code"] ?? "invalid_pairing_code";
                var errMsg = (string?)TryParseObj(finishBody)?["error"]?["message"] ?? "Pairing confirmation failed.";
                throw new NodeFailure((int)finishStatus, errCode, errMsg);
            }

            var finishObj = TryParseObj(finishBody);
            if (!string.Equals((string?)finishObj?["protocol"], Spake2.PairingProtocolV2, StringComparison.Ordinal))
                throw new NodeFailure(502, "pairing_downgrade_refused", "Remote Node attempted to downgrade minnex-pair-v2 on /pair/finish.");
            var serverConfirmB64 = (string?)finishObj?["confirmation"];
            var sealedToken = (string?)finishObj?["sealedToken"];
            reportedCertSha = ((string?)finishObj?["tlsCertSha256"])?.Trim().ToLowerInvariant() ?? "";
            if (string.IsNullOrWhiteSpace(serverConfirmB64) || string.IsNullOrWhiteSpace(sealedToken))
                throw new NodeFailure(502, "invalid_peer_response", "Remote Node returned an incomplete pairing completion.");
            if (!string.Equals(reportedCertSha, startCertSha, StringComparison.Ordinal))
                throw new NodeFailure(502, "tls_mismatch", "Remote TLS certificate digest changed between /pair/start and /pair/finish.");

            byte[] serverConfirm;
            try { serverConfirm = Convert.FromBase64String(serverConfirmB64); }
            catch (FormatException) { throw new NodeFailure(502, "invalid_peer_response", "Remote Node returned invalid server confirmation."); }

            if (!Spake2.VerifyConfirmation(finishClientV2.ExpectedServerConfirmation, serverConfirm))
                throw new NodeFailure(403, "invalid_pairing_code", "Remote Node failed hybrid pairing mutual confirmation.");

            try { pairedToken = Spake2.OpenPairingV2Secret(finishClientV2.SealKey, sessionId, reportedCertSha, sealedToken); }
            catch (CryptographicException) { throw new NodeFailure(502, "tls_mismatch", "Remote Node pairing token is not bound to the hybrid pairing session and TLS certificate."); }
            if (string.IsNullOrWhiteSpace(pairedToken))
                throw new NodeFailure(502, "invalid_peer_response", "Remote Node returned an empty pairing token.");
        }
        else
        {
            var spake = Spake2.StartClient(formattedCode);
            JsonObject? startObj;
            try
            {
                using var startResp = await client.PostAsJsonAsync($"{baseUrl}/pair/start", new
                {
                    pA = Convert.ToBase64String(spake.PublicShareA),
                    deviceLabel = localDeviceLabel,
                    deviceKind = "node",
                    inviteId = inviteIdFromUrl,
                }, NodeJson.Options, token);
                var startBody = await ReadBoundedTextAsync(startResp.Content, 65536, token);
                if (!startResp.IsSuccessStatusCode)
                {
                    var errObj = TryParseObj(startBody)?["error"];
                    var errCode = (string?)errObj?["code"] ?? "pair_failed";
                    var errMsg = (string?)errObj?["message"];
                    if (string.Equals(errCode, "pairing_closed", StringComparison.Ordinal))
                    {
                        errMsg = "No pairing session is currently open on that computer. Generate a compute invite code there first.";
                    }
                    else if (string.IsNullOrWhiteSpace(errMsg))
                    {
                        errMsg = $"Remote Node rejected pairing start ({(int)startResp.StatusCode}).";
                    }
                    throw new NodeFailure((int)startResp.StatusCode, errCode, errMsg);
                }
                startObj = TryParseObj(startBody);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new NodeFailure(502, "peer_unreachable", $"Could not connect to {baseUrl}: {e.Message}");
            }

            sessionId = (string?)startObj?["sessionId"] ?? "";
            var pBBase64 = (string?)startObj?["pB"];
            if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(pBBase64))
                throw new NodeFailure(502, "invalid_peer_response", "Remote Node returned an incomplete SPAKE2 challenge.");

            byte[] pB;
            try { pB = Convert.FromBase64String(pBBase64); }
            catch (FormatException) { throw new NodeFailure(502, "invalid_peer_response", "Remote Node returned invalid base64 in SPAKE2 challenge."); }

            Spake2.ClientFinished finishClient;
            try { finishClient = Spake2.FinishClient(spake, pB); }
            catch (CryptographicException) { throw new NodeFailure(502, "invalid_peer_response", "Remote Node returned an invalid SPAKE2 public share."); }
            System.Net.HttpStatusCode finishStatus;
            string finishBody;
            try
            {
                using var finishResp = await client.PostAsJsonAsync($"{baseUrl}/pair/finish", new
                {
                    sessionId,
                    confirmation = Convert.ToBase64String(finishClient.ClientConfirmation),
                }, NodeJson.Options, token);
                finishStatus = finishResp.StatusCode;
                finishBody = await ReadBoundedTextAsync(finishResp.Content, 65536, token);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new NodeFailure(502, "peer_unreachable", $"Could not connect to {baseUrl}: {e.Message}");
            }

            if ((int)finishStatus is < 200 or > 299)
            {
                var errCode = (string?)TryParseObj(finishBody)?["error"]?["code"] ?? "invalid_pairing_code";
                var errMsg = (string?)TryParseObj(finishBody)?["error"]?["message"] ?? "Pairing confirmation failed.";
                throw new NodeFailure((int)finishStatus, errCode, errMsg);
            }

            var finishObj = TryParseObj(finishBody);
            var serverConfirmB64 = (string?)finishObj?["confirmation"];
            var sealedToken = (string?)finishObj?["sealedToken"];
            reportedCertSha = ((string?)finishObj?["tlsCertSha256"])?.Trim().ToLowerInvariant() ?? "";
            if (string.IsNullOrWhiteSpace(serverConfirmB64) || string.IsNullOrWhiteSpace(sealedToken))
                throw new NodeFailure(502, "invalid_peer_response", "Remote Node returned an incomplete pairing completion.");

            byte[] serverConfirm;
            try { serverConfirm = Convert.FromBase64String(serverConfirmB64); }
            catch (FormatException) { throw new NodeFailure(502, "invalid_peer_response", "Remote Node returned invalid server confirmation."); }

            if (!Spake2.VerifyConfirmation(finishClient.ExpectedServerConfirmation, serverConfirm))
                throw new NodeFailure(403, "invalid_pairing_code", "Remote Node failed SPAKE2 mutual confirmation.");

            // The certificate pin must come from the peer and match the TLS session we actually spoke over; never fall
            // back to the observed certificate, which a LAN MITM controls.
            if (!Spake2.IsSha256Hex(reportedCertSha))
                throw new NodeFailure(502, "invalid_peer_response", "Remote Node did not report a valid 64-hex tlsCertSha256.");
            if (observedCertSha256 is null)
                throw new NodeFailure(502, "tls_mismatch", "Remote TLS certificate could not be observed.");
            var expectedBytes = Encoding.ASCII.GetBytes(reportedCertSha);
            var actualBytes = Encoding.ASCII.GetBytes(observedCertSha256.ToLowerInvariant());
            if (expectedBytes.Length != actualBytes.Length || !CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
                throw new NodeFailure(502, "tls_mismatch", "Remote TLS certificate did not match the SPAKE2-verified certificate digest.");

            // The token and the certificate digest are authenticated under the SPAKE2 session key Ke: opening fails if a
            // relay swapped the certificate digest or the token, or did not complete the same SPAKE2 transcript.
            try { pairedToken = Spake2.OpenPairingSecret(finishClient.SharedKey, sessionId, reportedCertSha, sealedToken); }
            catch (CryptographicException) { throw new NodeFailure(502, "tls_mismatch", "Remote Node pairing token is not bound to the SPAKE2 session and TLS certificate."); }
            if (string.IsNullOrWhiteSpace(pairedToken))
                throw new NodeFailure(502, "invalid_peer_response", "Remote Node returned an empty pairing token.");
        }

        static Spake2.ClientFinishedV2 TryFinishV2(Spake2.ClientSessionV2 s, byte[] pBBytes, byte[] ctBytes, string certSha)
        {
            try { return Spake2.FinishClientV2(s, pBBytes, ctBytes, certSha); }
            catch (CryptographicException) { throw new NodeFailure(502, "invalid_peer_response", "Remote Node returned an invalid minnex-pair-v2 challenge."); }
        }

        // Probe remote /node/v1/status to populate hardware details when available.
        string? peerName = string.IsNullOrWhiteSpace(req.Name) ? null : req.Name.Trim();
        string? osName = null;
        string? cpuModel = null;
        int? cpuCores = null;
        string? gpuModel = null;
        long? gpuVram = null;
        long? systemMemoryBytes = null;
        string[]? ips = null;
        try
        {
            using var statusReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/node/v1/status")
            {
                Version = client.DefaultRequestVersion,
                VersionPolicy = client.DefaultVersionPolicy,
            };
            statusReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pairedToken);
            using var statusResp = await client.SendAsync(statusReq, token);
            if (statusResp.IsSuccessStatusCode)
            {
                var statusObj = TryParseObj(await ReadBoundedTextAsync(statusResp.Content, 131072, token));
                if (statusObj?["node"] is JsonObject nodeObj)
                {
                    peerName ??= (string?)nodeObj["computerName"];
                    osName = (string?)nodeObj["operatingSystem"];
                    cpuModel = (string?)nodeObj["cpuModel"];
                    cpuCores = (int?)nodeObj["cpuCores"];
                    gpuModel = (string?)nodeObj["gpuModel"];
                    gpuVram = (long?)nodeObj["gpuVramBytes"];
                    systemMemoryBytes = (long?)nodeObj["systemMemoryBytes"];
                    if (nodeObj["ipAddresses"] is JsonArray ipArr)
                        ips = ipArr.Select(x => (string?)x).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x!).ToArray();
                }
            }
        }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            // Peer hardware probe is optional; the paired peer still registers cleanly.
        }

        var peerId = string.IsNullOrWhiteSpace(req.Id)
            ? $"peer_{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(baseUrl)))[..10]}"
            : req.Id.Trim();
        var config = new PoolPeerConfig(
            Id: peerId,
            Name: string.IsNullOrWhiteSpace(peerName) ? uri.Host : peerName,
            BaseUrl: baseUrl,
            BearerToken: pairedToken,
            TlsCertSha256: reportedCertSha,
            Enabled: true,
            IpAddresses: ips,
            OperatingSystem: osName,
            CpuModel: cpuModel,
            CpuCores: cpuCores,
            GpuModel: gpuModel,
            GpuVramBytes: gpuVram,
            SystemMemoryBytes: systemMemoryBytes);

        var view = pool.UpsertPeer(config);
        // Enable outbound sendCompute (0 inbound ports!) and record conservative default peer privacy policy.
        if (gateway is not null)
        {
            var cur = gateway.CurrentPolicy;
            var peers = new Dictionary<string, Tjalve.Minnex.Storage.Security.OutboundPeerPolicy>(cur.OutboundPeers, StringComparer.Ordinal)
            {
                [config.Id] = new Tjalve.Minnex.Storage.Security.OutboundPeerPolicy(
                    PeerId: config.Id,
                    Label: config.Name,
                    Enabled: true,
                    AllowedApps: Tjalve.Minnex.Storage.Security.ScopeAllowList.Of(["photos"]),
                    AllowedDataCategories: Tjalve.Minnex.Storage.Security.ScopeAllowList.Of([Tjalve.Minnex.Storage.Security.DataCategories.MediaVision]),
                    DeniedDataCategories: null,
                    PeerGeneration: cur.OutboundPeers.TryGetValue(config.Id, out var prevP) ? prevP.PeerGeneration + 1 : 1),
            };
            var next = cur with
            {
                Capabilities = cur.Capabilities with
                {
                    SendCompute = cur.Capabilities.SendCompute with { Enabled = true },
                },
                OutboundPeers = peers,
            };
            await gateway.UpdatePolicyAsync(next, ct: ct);
        }
        return view;
    }

    static JsonObject? TryParseObj(string json)
    {
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    static async Task<string> ReadBoundedTextAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buf = new byte[8192];
        var total = 0;
        while (true)
        {
            var n = await stream.ReadAsync(buf, ct);
            if (n == 0) break;
            total += n;
            if (total > maxBytes)
                throw new NodeFailure(502, "peer_response_too_large", $"Remote Node response exceeded {maxBytes} bytes.");
            ms.Write(buf, 0, n);
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    static JsonObject SerializePoolResponse(PoolAnalyzeResponse response)
    {
        var results = new JsonArray();
        foreach (var item in response.Results)
        {
            results.Add(new JsonObject
            {
                ["id"] = item.Id,
                ["outputs"] = item.Outputs.DeepClone(),
            });
        }
        var models = new JsonArray();
        foreach (var m in response.Models)
        {
            var obj = new JsonObject
            {
                ["id"] = m.Id,
                ["version"] = m.Version,
                ["sha256"] = m.Sha256,
            };
            if (m.Fingerprint is not null) obj["fingerprint"] = m.Fingerprint;
            models.Add(obj);
        }
        var byNode = new JsonObject();
        foreach (var (nodeId, count) in response.ItemsByNode)
            byNode[nodeId] = count;

        return new JsonObject
        {
            ["results"] = results,
            ["models"] = models,
            ["itemsByNode"] = byNode,
            ["failoverRequeues"] = response.FailoverRequeues,
        };
    }

    sealed record TogglePeerRequest(bool? Enabled);
    sealed record ToggleEnabledRequest(bool? Enabled);
    sealed record PauseRequest(double? DurationMinutes = null, bool UntilResumed = false);
    sealed record TrayActionRequest(string Action);
    public sealed record PairPeerNodeRequest(string? PairUrl, string? Code = null, string? Name = null, string? Id = null);
}
