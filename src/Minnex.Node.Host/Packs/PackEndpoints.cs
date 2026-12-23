using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Minnex.Node.Runtime;

namespace Minnex.Node.Host.Packs;

/// <summary>The pack endpoints of node-api.md (Packs) and openapi/node.v1.yaml.</summary>
public static class PackEndpoints
{
    /// <summary>A pack with its manifest, as <c>GET /v1/packs/{id}</c> answers.</summary>
    public sealed record PackWithManifest(
        string Id, string Title, string Kind, string State,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Active,
        IReadOnlyList<PackVersion> Versions, PackLicense License, PackAcceptance Acceptance,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] InstallProgress? Install,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Path,
        IReadOnlyList<string> UsedBy, JsonElement Manifest)
    {
        public static PackWithManifest From(PackView v) =>
            new(v.Id, v.Title, v.Kind, v.State, v.Active, v.Versions, v.License, v.Acceptance, v.Install, v.Path, v.UsedBy,
                JsonDocument.Parse(v.Manifest.Write()).RootElement.Clone());
    }

    public sealed record InstallRequest(string? Version);

    public sealed record AcceptRequest(string? App, string? Version, string? TextSha256);

    public sealed record MoveRequest(string? Path);

    public sealed record PruneRequest(bool DryRun = false, bool IncludeUnusedPacks = false);

    public sealed record PackList(IReadOnlyList<PackView> Items);

    public static void Map(WebApplication app, PackStore store)
    {
        app.MapGet("/v1/packs", () => Answer(() => new PackList(store.List())));
        app.MapGet("/v1/packs/location", () => Answer(store.Location));
        app.MapPut("/v1/packs/location", async (HttpContext context) =>
        {
            var body = await ReadBody<MoveRequest>(context);
            if (body.Error is not null) return body.Error;
            return Answer(() => store.StartMove(body.Value?.Path ?? ""), 202);
        });
        app.MapGet("/v1/packs/prune", () => Answer(() => store.PlanPrune()));
        app.MapPost("/v1/packs/prune", async (HttpContext context) =>
        {
            PruneRequest? request = null;
            if (context.Request.ContentLength is > 0 || context.Request.Headers.TransferEncoding.Count > 0)
            {
                var body = await ReadBody<PruneRequest>(context);
                if (body.Error is not null) return body.Error;
                request = body.Value;
            }
            return Answer(() => store.Prune(
                includeUnusedPacks: request?.IncludeUnusedPacks ?? false,
                dryRun: request?.DryRun ?? false));
        });
        app.MapGet("/v1/packs/{id}", (string id) => Answer(() => PackWithManifest.From(store.Get(id))));
        app.MapDelete("/v1/packs/{id}", (string id) => Answer(() =>
        {
            var (_, pack) = store.Remove(id);
            return pack;
        }));
        app.MapPost("/v1/packs/{id}/install", async (HttpContext context, string id) =>
        {
            InstallRequest? request = null;
            if (context.Request.ContentLength is > 0 || context.Request.Headers.TransferEncoding.Count > 0)
            {
                var body = await ReadBody<InstallRequest>(context);
                if (body.Error is not null) return body.Error;
                request = body.Value;
            }
            return Answer(() => store.StartInstall(id, request?.Version), 202);
        });
        app.MapPost("/v1/packs/{id}/cancel", (string id) => Answer(() => store.CancelInstall(id)));
        app.MapDelete("/v1/packs/{id}/install", (string id) => Answer(() => store.CancelInstall(id)));
        app.MapGet("/v1/packs/{id}/events", (HttpContext context, string id) => StreamEvents(context, store, id));
        app.MapGet("/v1/packs/{id}/license", async (HttpContext context, string id) =>
        {
            try
            {
                var (text, sha, _) = await store.LicenseText(id, context.Request.Query["version"].FirstOrDefault(), context.RequestAborted);
                context.Response.Headers["Minnex-Text-Sha256"] = sha;
                return Results.Bytes(text, "text/plain; charset=utf-8");
            }
            catch (PackException e)
            {
                return NodeErrors.Result(e.Status, e.Code, e.Message, e.Hint);
            }
        });
        app.MapPost("/v1/packs/{id}/accept", async (HttpContext context, string id) =>
        {
            var body = await ReadBody<AcceptRequest>(context);
            if (body.Error is not null) return body.Error;
            var request = body.Value;
            return Answer(() =>
            {
                if (request?.App is null || request.Version is null || request.TextSha256 is null)
                    throw new PackException(400, "invalid_input", "The body needs app, version and textSha256.");
                store.Accept(id, request.App, request.Version, request.TextSha256);
                return store.Get(id);
            });
        });
    }

    static IResult Answer<T>(Func<T> act, int status = 200)
    {
        try
        {
            return Results.Json(act(), NodeJson.Options, statusCode: status);
        }
        catch (PackException e)
        {
            return NodeErrors.Result(e.Status, e.Code, e.Message, e.Hint);
        }
        catch (ArgumentException e)
        {
            // MINNEX_PACKS_DIR that is not an absolute path.
            return NodeErrors.Result(500, "invalid_store", e.Message);
        }
    }

    static async Task<(T? Value, IResult? Error)> ReadBody<T>(HttpContext context)
    {
        try
        {
            var options = new JsonSerializerOptions(NodeJson.Options) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
            return (await context.Request.ReadFromJsonAsync<T>(options, context.RequestAborted), null);
        }
        catch (JsonException e)
        {
            return (default, NodeErrors.Result(400, "invalid_input", $"The body is not valid: {e.Message}"));
        }
        catch (InvalidOperationException)
        {
            return (default, NodeErrors.Result(400, "invalid_input", "The body must be JSON."));
        }
    }

    /// <summary>
    /// <c>event: pack</c> with the full pack now and whenever its install changes. The stream ends when no install
    /// runs (after <c>done</c> or <c>failed</c>), or when the client goes.
    /// </summary>
    static async Task StreamEvents(HttpContext context, PackStore store, string id)
    {
        var changes = Channel.CreateUnbounded<PackView>();
        void OnChanged(PackView pack)
        {
            if (pack.Id == id) changes.Writer.TryWrite(pack);
        }

        store.Changed += OnChanged;
        try
        {
            PackView pack;
            try
            {
                pack = store.Get(id);
            }
            catch (PackException e)
            {
                await NodeErrors.Write(context, e.Status, e.Code, e.Message, e.Hint);
                return;
            }

            var response = context.Response;
            response.ContentType = "text/event-stream";
            response.Headers.CacheControl = "no-cache";
            while (true)
            {
                var data = JsonSerializer.Serialize(pack, NodeJson.Options);
                await response.WriteAsync($"event: pack\ndata: {data}\n\n", Encoding.UTF8, context.RequestAborted);
                await response.Body.FlushAsync(context.RequestAborted);
                if (pack.State != "installing") return;
                pack = await changes.Reader.ReadAsync(context.RequestAborted);
                // Only the newest change matters when the client is slower than the install.
                while (changes.Reader.TryRead(out var newer)) pack = newer;
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        finally
        {
            store.Changed -= OnChanged;
        }
    }
}
