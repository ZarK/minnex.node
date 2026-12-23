using System.Text.Json;

namespace Minnex.Node.Host.Network;

/// <summary>
/// Local-only management endpoints on the OS-permissioned pipe/Unix-socket for configuring network sharing,
/// renaming the computer, opening/closing SPAKE2 pairing windows, and listing/renaming/revoking paired devices.
/// </summary>
public static class NetworkEndpoints
{
    public static void Map(WebApplication app, NetworkGatewayService gateway)
    {
        app.MapGet("/v1/network/status", () => Results.Json(gateway.GetStatus(), NodeJson.Options));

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
            var addresses = session?.Addresses ?? gateway.BuildPairingAddressOptions();
            return Results.Json(new { active = session is not null, session, addresses }, NodeJson.Options);
        });

        app.MapPost("/v1/network/pair", async (HttpContext ctx) =>
        {
            OpenPairRequest? req = null;
            if (ctx.Request.ContentLength > 0 || ctx.Request.Headers.TransferEncoding.Count > 0)
            {
                try { req = await ctx.Request.ReadFromJsonAsync<OpenPairRequest>(NodeJson.Options, ctx.RequestAborted); }
                catch (JsonException) { return NodeErrors.Result(400, "invalid_json", "Request body must be valid JSON."); }
            }

            TimeSpan? ttl = null;
            if (req?.TtlSeconds is { } sec)
            {
                if (sec <= 0 || sec > 1800)
                    return NodeErrors.Result(400, "invalid_input", "ttlSeconds must be between 1 and 1800.");
                ttl = TimeSpan.FromSeconds(sec);
            }

            var session = await gateway.OpenPairingWindowAsync(
                ttl,
                enableRemoteCompute: req?.EnableRemoteCompute == true,
                ct: ctx.RequestAborted);
            return Results.Json(session, NodeJson.Options);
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

        app.MapDelete("/v1/network/devices/{id}", (string id) =>
        {
            if (!gateway.StateStore.RevokeDevice(id))
                return NodeErrors.Result(404, "not_found", $"No paired device with id '{id}'.");
            return Results.Json(new { revoked = true, id }, NodeJson.Options);
        });
    }

    sealed record ComputerNameRequest(string ComputerName);
    sealed record OpenPairRequest(int? TtlSeconds = null, bool? EnableRemoteCompute = null);
    sealed record RenameDeviceRequest(string? Label);
}
