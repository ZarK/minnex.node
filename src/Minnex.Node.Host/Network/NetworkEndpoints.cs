using System.Text.Json;
using System.Text.Json.Nodes;
using Tjalve.Minnex.Storage.Security;

namespace Minnex.Node.Host.Network;

/// <summary>
/// Local-only management endpoints on the OS-permissioned pipe/Unix-socket for configuring zero-trust
/// host capabilities (<c>minnex.security-policy/1</c>), managing scoped invites, and listing/confirming/revoking
/// paired devices and individual grants.
/// </summary>
public static class NetworkEndpoints
{
    public static void Map(WebApplication app, NetworkGatewayService gateway)
    {
        app.MapGet("/v1/network/status", () => Results.Json(gateway.GetStatus(), NodeJson.Options));

        app.MapGet("/v1/network/policy", () => Results.Json(gateway.CurrentPolicy.ToJson(), NodeJson.Options));

        app.MapPut("/v1/network/policy", async (HttpContext ctx) =>
        {
            JsonObject? body;
            try { body = await ctx.Request.ReadFromJsonAsync<JsonObject>(NodeJson.Options, ctx.RequestAborted); }
            catch (JsonException) { return NodeErrors.Result(400, "invalid_json", "Request body must be valid JSON."); }
            catch (InvalidOperationException) { return NodeErrors.Result(400, "invalid_json", "Request body must be JSON (Content-Type: application/json)."); }
            if (body is null) return NodeErrors.Result(400, "invalid_input", "Security policy payload is required.");

            SecurityPolicy parsed;
            try { parsed = SecurityPolicy.FromJson(body); }
            catch (ZeroTrustPolicyException e) { return NodeErrors.Result(e.Status, e.Code, e.Message, e.Field); }

            try
            {
                var updated = await gateway.UpdatePolicyAsync(parsed, ct: ctx.RequestAborted);
                return Results.Json(updated.ToJson(), NodeJson.Options);
            }
            catch (GatewayPolicyException e) { return NodeErrors.Result(e.Status, e.Code, e.Message); }
            catch (ZeroTrustPolicyException e) { return NodeErrors.Result(e.Status, e.Code, e.Message, e.Field); }
            catch (Exception e) when (e is NodeSettingsException or ArgumentException)
            {
                return NodeErrors.Result(400, "invalid_input", e.Message);
            }
        });

        app.MapPatch("/v1/network/policy", async (HttpContext ctx) =>
        {
            JsonObject? body;
            try { body = await ctx.Request.ReadFromJsonAsync<JsonObject>(NodeJson.Options, ctx.RequestAborted); }
            catch (JsonException) { return NodeErrors.Result(400, "invalid_json", "Request body must be valid JSON."); }
            catch (InvalidOperationException) { return NodeErrors.Result(400, "invalid_json", "Request body must be JSON (Content-Type: application/json)."); }
            if (body is null) return NodeErrors.Result(400, "invalid_input", "Security policy patch payload is required.");

            try
            {
                var updated = await gateway.PatchPolicyAsync(body, ct: ctx.RequestAborted);
                return Results.Json(updated.ToJson(), NodeJson.Options);
            }
            catch (GatewayPolicyException e) { return NodeErrors.Result(e.Status, e.Code, e.Message); }
            catch (ZeroTrustPolicyException e) { return NodeErrors.Result(e.Status, e.Code, e.Message, e.Field); }
            catch (Exception e) when (e is NodeSettingsException or ArgumentException)
            {
                return NodeErrors.Result(400, "invalid_input", e.Message);
            }
        });

        app.MapPut("/v1/network/settings", async (HttpContext ctx) =>
        {
            NetworkSettingsUpdate? update;
            try { update = await ctx.Request.ReadFromJsonAsync<NetworkSettingsUpdate>(NodeJson.Options, ctx.RequestAborted); }
            catch (JsonException) { return NodeErrors.Result(400, "invalid_json", "Request body must be valid JSON."); }
            if (update is null) return NodeErrors.Result(400, "invalid_input", "Settings payload is required.");

            try
            {
                var status = await gateway.UpdateSettingsAsync(update, ctx.RequestAborted);
                return Results.Json(status, NodeJson.Options);
            }
            catch (GatewayPolicyException e) { return NodeErrors.Result(e.Status, e.Code, e.Message); }
            catch (ZeroTrustPolicyException e) { return NodeErrors.Result(e.Status, e.Code, e.Message, e.Field); }
            catch (Exception e) when (e is NodeSettingsException or ArgumentException)
            {
                return NodeErrors.Result(400, "invalid_input", e.Message);
            }
        });

        app.MapPut("/v1/network/computer-name", async (HttpContext ctx) =>
        {
            ComputerNameRequest? req;
            try { req = await ctx.Request.ReadFromJsonAsync<ComputerNameRequest>(NodeJson.Options, ctx.RequestAborted); }
            catch (JsonException) { return NodeErrors.Result(400, "invalid_json", "Request body must be valid JSON."); }
            if (req is null || string.IsNullOrWhiteSpace(req.ComputerName))
                return NodeErrors.Result(400, "invalid_input", "computerName is required.");

            try
            {
                var saved = gateway.StateStore.SetComputerName(req.ComputerName);
                return Results.Json(new { computerName = saved }, NodeJson.Options);
            }
            catch (ArgumentException e)
            {
                return NodeErrors.Result(400, "invalid_input", e.Message);
            }
        });

        app.MapGet("/v1/network/pair", () =>
        {
            var session = gateway.GetActivePairingSession();
            var sessions = gateway.GetActivePairingSessions();
            var addresses = session?.Addresses ?? gateway.BuildPairingAddressOptions();
            return Results.Json(new { active = session is not null, session, sessions, addresses }, NodeJson.Options);
        });

        app.MapPost("/v1/network/pair", async (HttpContext ctx) =>
        {
            JsonObject? body = null;
            if (ctx.Request.ContentLength > 0 || ctx.Request.Headers.TransferEncoding.Count > 0)
            {
                try { body = await ctx.Request.ReadFromJsonAsync<JsonObject>(NodeJson.Options, ctx.RequestAborted); }
                catch (JsonException) { return NodeErrors.Result(400, "invalid_json", "Request body must be valid JSON."); }
                catch (InvalidOperationException) { return NodeErrors.Result(400, "invalid_json", "Request body must be JSON (Content-Type: application/json)."); }
            }

            TimeSpan? ttl = null;
            if (body?["ttlSeconds"] is JsonValue ttlVal && ttlVal.GetValueKind() != JsonValueKind.Null)
            {
                if (ttlVal.GetValueKind() != JsonValueKind.Number || !ttlVal.TryGetValue<int>(out var sec) || sec <= 0 || sec > 1800)
                    return NodeErrors.Result(400, "invalid_input", "ttlSeconds must be between 1 and 1800.");
                ttl = TimeSpan.FromSeconds(sec);
            }

            var usageMode = (string?)body?["usageMode"] ?? InviteUsageModes.SingleUse;
            if (!InviteUsageModes.IsValid(usageMode))
                return NodeErrors.Result(400, "invalid_input", $"usageMode must be '{InviteUsageModes.SingleUse}' or '{InviteUsageModes.MultiDeviceWindow}'.");

            var enableRemoteCompute = body?["enableRemoteCompute"] is JsonValue ercVal
                && ercVal.GetValueKind() == JsonValueKind.True;
            var appHint = (string?)body?["app"];
            var libraryIdHint = (string?)body?["libraryId"];

            List<ApprovedGrantTemplate>? approvedGrants = null;
            if (body?["approvedGrants"] is { } grantsNode && grantsNode.GetValueKind() != JsonValueKind.Null)
            {
                if (grantsNode is not JsonArray grantsArr || grantsArr.Count == 0)
                    return NodeErrors.Result(400, "invalid_input", "approvedGrants must be a non-empty array.");
                approvedGrants = new List<ApprovedGrantTemplate>(grantsArr.Count);
                for (var i = 0; i < grantsArr.Count; i++)
                {
                    if (grantsArr[i] is not JsonObject gObj)
                        return NodeErrors.Result(400, "invalid_input", $"approvedGrants[{i}] must be an object.");
                    try { approvedGrants.Add(ZeroTrustPolicy.ParseGrantTemplate(gObj, $"approvedGrants[{i}]")); }
                    catch (ZeroTrustPolicyException e) { return NodeErrors.Result(e.Status, e.Code, e.Message, e.Field); }
                }
            }

            try
            {
                var session = await gateway.OpenPairingWindowAsync(
                    ttl,
                    enableRemoteCompute: enableRemoteCompute,
                    usageMode: usageMode,
                    approvedGrants: approvedGrants,
                    landingApp: appHint,
                    libraryId: libraryIdHint,
                    ct: ctx.RequestAborted);
                return Results.Json(session, NodeJson.Options);
            }
            catch (GatewayPolicyException e) { return NodeErrors.Result(e.Status, e.Code, e.Message); }
            catch (ZeroTrustPolicyException e) { return NodeErrors.Result(e.Status, e.Code, e.Message, e.Field); }
            catch (Exception e) when (e is NodeSettingsException or ArgumentException)
            {
                return NodeErrors.Result(400, "invalid_input", e.Message);
            }
        });

        app.MapPost("/v1/network/pair/{inviteId}/close", (string inviteId) =>
        {
            var closed = gateway.Pairing.CloseInvite(inviteId);
            if (!closed)
                return NodeErrors.Result(404, "not_found", $"No active pairing invite '{inviteId}'.");
            return Results.Json(new { closed = true, inviteId, active = gateway.Pairing.GetStatus().Active }, NodeJson.Options);
        });

        app.MapDelete("/v1/network/pair", () =>
        {
            gateway.Pairing.CloseWindow();
            return Results.Json(new { active = false }, NodeJson.Options);
        });

        app.MapGet("/v1/network/devices", () => Results.Json(new { devices = gateway.StateStore.ListDevices() }, NodeJson.Options));

        app.MapPatch("/v1/network/devices/{id}", async (HttpContext ctx, string id) =>
        {
            RenameDeviceRequest? req;
            try { req = await ctx.Request.ReadFromJsonAsync<RenameDeviceRequest>(NodeJson.Options, ctx.RequestAborted); }
            catch (JsonException) { return NodeErrors.Result(400, "invalid_json", "Request body must be valid JSON."); }
            catch (InvalidOperationException) { return NodeErrors.Result(400, "invalid_json", "Request body must be JSON (Content-Type: application/json)."); }
            if (req is null || string.IsNullOrWhiteSpace(req.Label))
                return NodeErrors.Result(400, "invalid_input", "label is required.");

            try
            {
                var updated = gateway.StateStore.RenameDevice(id, req.Label);
                if (updated is null)
                    return NodeErrors.Result(404, "not_found", $"No paired device with id '{id}'.");
                return Results.Json(updated, NodeJson.Options);
            }
            catch (ArgumentException e)
            {
                return NodeErrors.Result(400, "invalid_input", e.Message);
            }
        });

        app.MapPost("/v1/network/devices/{id}/confirm", async (HttpContext ctx, string id) =>
        {
            JsonObject? body;
            try { body = await ctx.Request.ReadFromJsonAsync<JsonObject>(NodeJson.Options, ctx.RequestAborted); }
            catch (JsonException) { return NodeErrors.Result(400, "invalid_json", "Request body must be valid JSON."); }
            catch (InvalidOperationException) { return NodeErrors.Result(400, "invalid_json", "Request body must be JSON (Content-Type: application/json)."); }

            if (body?["approvedGrants"] is not JsonArray grantsArr || grantsArr.Count == 0)
                return NodeErrors.Result(400, "invalid_input", "approvedGrants must be a non-empty array.");

            var templates = new List<ApprovedGrantTemplate>(grantsArr.Count);
            for (var i = 0; i < grantsArr.Count; i++)
            {
                if (grantsArr[i] is not JsonObject gObj)
                    return NodeErrors.Result(400, "invalid_input", $"approvedGrants[{i}] must be an object.");
                try { templates.Add(ZeroTrustPolicy.ParseGrantTemplate(gObj, $"approvedGrants[{i}]")); }
                catch (ZeroTrustPolicyException e) { return NodeErrors.Result(e.Status, e.Code, e.Message, e.Field); }
            }

            var confirmed = gateway.ConfirmLegacyDevice(id, templates);
            if (confirmed is null)
                return NodeErrors.Result(404, "not_found", $"No paired device with id '{id}'.");
            return Results.Json(confirmed, NodeJson.Options);
        });

        app.MapDelete("/v1/network/devices/{id}/grants/{grantId}", (string id, string grantId) =>
        {
            var (deviceFound, grantRemoved, updated) = gateway.RevokeDeviceGrant(id, grantId);
            if (!deviceFound)
                return NodeErrors.Result(404, "not_found", $"No paired device with id '{id}'.");
            if (!grantRemoved)
                return NodeErrors.Result(404, "not_found", $"Device '{id}' has no grant '{grantId}'.");
            return Results.Json(new { revoked = true, id, grantId, device = updated }, NodeJson.Options);
        });

        app.MapDelete("/v1/network/devices/{id}", (string id) =>
        {
            if (!gateway.RevokeDevice(id))
                return NodeErrors.Result(404, "not_found", $"No paired device with id '{id}'.");
            return Results.Json(new { revoked = true, id }, NodeJson.Options);
        });
    }

    sealed record ComputerNameRequest(string ComputerName);
    sealed record RenameDeviceRequest(string? Label);
}
