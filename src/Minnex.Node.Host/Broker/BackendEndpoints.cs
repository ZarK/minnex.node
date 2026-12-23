using System.Text.Json.Nodes;

namespace Minnex.Node.Host.Broker;

/// <summary>The backend endpoints of node-api.md: the model servers that the user adds.</summary>
public static class BackendEndpoints
{
    public static void Map(WebApplication app, NodeBroker broker)
    {
        app.MapGet("/v1/backends", () => Results.Json(new ItemList<BackendView>(broker.Backends.List()), NodeJson.Options));
        app.MapPost("/v1/backends", async (HttpContext context, CancellationToken aborted) => await WorkEndpoints.Answer(async () =>
        {
            var create = await WorkEndpoints.Read<BackendCreate>(context, "a backend");
            var view = await broker.Backends.Add(create, context.RequestAborted);
            return Results.Json(view, NodeJson.Options, statusCode: 201);
        }));
        app.MapPost("/v1/backends/discover", async (HttpContext context, CancellationToken aborted) =>
            Results.Json(new ItemList<DiscoveredBackend>(await broker.Backends.Discover(context.RequestAborted)), NodeJson.Options));
        app.MapMethods("/v1/backends/{id}", ["PATCH"], async (HttpContext context, string id) => await WorkEndpoints.Answer(async () =>
        {
            var patch = await WorkEndpoints.Read<JsonObject>(context, "a backend change");
            return Results.Json(broker.Backends.Patch(id, patch), NodeJson.Options);
        }));
        app.MapDelete("/v1/backends/{id}", (string id) => WorkEndpoints.Answer(() =>
        {
            broker.Backends.Remove(id, broker.Routed);
            return Task.FromResult(Results.NoContent());
        }));
    }
}
