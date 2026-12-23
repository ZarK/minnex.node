using System.Text.Json;
using System.Threading.Channels;

namespace Minnex.Node.Host;

/// <summary>The lease endpoints of node-api.md: a device lease for model work that an app runs in its own process.</summary>
public static class LeaseEndpoints
{
    public static void Map(WebApplication app, LeaseBroker broker)
    {
        app.MapPost("/v1/leases", async (HttpContext context) =>
        {
            LeaseRequest? request;
            try
            {
                request = await context.Request.ReadFromJsonAsync<LeaseRequest>(NodeJson.Options, context.RequestAborted);
            }
            catch (JsonException e)
            {
                return NodeErrors.Result(400, "invalid_input", $"The body is not a lease request: {e.Message}");
            }
            catch (InvalidOperationException)
            {
                return NodeErrors.Result(400, "invalid_input", "The body must be JSON.");
            }
            return Answer(() => broker.Request(request), 201);
        });
        app.MapGet("/v1/leases/{id}", (string id) => Answer(() => broker.Get(id)));
        app.MapDelete("/v1/leases/{id}", (string id) => Answer(() => broker.Release(id)));
        app.MapPost("/v1/leases/{id}/renew", (string id) => Answer(() => broker.Renew(id)));
        app.MapGet("/v1/leases/{id}/events", (HttpContext context, string id) => StreamEvents(context, broker, id));
    }

    static IResult Answer(Func<Lease> act, int status = 200)
    {
        try
        {
            return Results.Json(new LeaseBody(act()), NodeJson.Options, statusCode: status);
        }
        catch (LeaseException e)
        {
            return NodeErrors.Result(e.Status, e.Code, e.Message, e.Hint);
        }
    }

    /// <summary>
    /// <c>event: lease</c> with the full lease now and whenever it changes. The stream ends after the lease ends, or
    /// when the client goes.
    /// </summary>
    static async Task StreamEvents(HttpContext context, LeaseBroker broker, string id)
    {
        var changes = Channel.CreateUnbounded<Lease>();
        void OnChanged(Lease lease)
        {
            if (lease.Id == id) changes.Writer.TryWrite(lease);
        }

        broker.Changed += OnChanged;
        try
        {
            Lease current;
            try
            {
                current = broker.Get(id);
            }
            catch (LeaseException e)
            {
                await NodeErrors.Write(context, e.Status, e.Code, e.Message, e.Hint);
                return;
            }

            var response = context.Response;
            response.ContentType = "text/event-stream";
            response.Headers.CacheControl = "no-cache";
            var lease = current;
            while (true)
            {
                var data = JsonSerializer.Serialize(new LeaseBody(lease), NodeJson.Options);
                await response.WriteAsync($"event: lease\ndata: {data}\n\n", context.RequestAborted);
                await response.Body.FlushAsync(context.RequestAborted);
                if (lease.State == "ended") return;
                lease = await changes.Reader.ReadAsync(context.RequestAborted);
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        finally
        {
            broker.Changed -= OnChanged;
        }
    }
}
