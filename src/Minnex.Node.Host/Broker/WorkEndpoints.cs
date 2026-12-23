using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Minnex.Node.Host.Pool;
using Minnex.Node.Runtime;

namespace Minnex.Node.Host.Broker;

/// <summary>
/// The endpoints of node-api.md for apps and work: registration, capabilities, functions, routes, runs, jobs and the
/// queue.
/// </summary>
public static class WorkEndpoints
{
    public static void Map(WebApplication app, NodeBroker broker, TimeProvider time, ComputePoolManager? pool = null)
    {
        app.MapPost("/v1/apps/register", async (HttpContext context, CancellationToken aborted) =>
        {
            return await Answer(async () =>
            {
                var registration = await Read<Registration>(context, "a registration");
                var functions = broker.Apps.Register(registration, broker.Identity.Version);
                return Results.Json(new RegistrationResult(broker.Identity, functions.Select(broker.Resolver.State).ToArray()), NodeJson.Options);
            });
        });
        app.MapGet("/v1/capabilities", () => Results.Json(new ItemList<CapabilityState>(broker.Capabilities()), NodeJson.Options));
        app.MapGet("/v1/functions", () => Results.Json(new ItemList<FunctionState>(broker.Apps.Functions().Select(broker.Resolver.State).ToArray()), NodeJson.Options));
        app.MapGet("/v1/routes", () => Results.Json(broker.Settings.Routes.ToJson(), NodeJson.Options));
        app.MapPut("/v1/routes", async (HttpContext context, CancellationToken aborted) => await Answer(async () =>
        {
            var body = await Read<JsonNode>(context, "routes");
            var routes = RouteTable.Parse(body);
            foreach (var target in routes.Functions.Values.Append(routes.Default).SelectMany(r => r.Targets))
            {
                if (!broker.Backends.TryGet(target.Backend, out _))
                    throw NodeFailure.Invalid($"backend {target.Backend} is not added.", "routes");
            }
            broker.Settings.SaveRoutes(routes);
            broker.Scheduler.Wake();
            return Results.Json(routes.ToJson(), NodeJson.Options);
        }));

        app.MapPost("/v1/run", async (HttpContext context, CancellationToken aborted) => await Answer(async () =>
        {
            var request = await Read<RunRequest>(context, "a run request");
            var item = broker.Submit("run", request, time.GetUtcNow().UtcDateTime);
            try
            {
                await item.Completion.WaitAsync(context.RequestAborted);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                broker.Scheduler.CancelOrRemove(item.Id);
                return Results.Empty;
            }
            broker.Scheduler.CancelOrRemove(item.Id);
            return item.State == "succeeded"
                ? Results.Json(new RunResult(item.Result, item.Record!), NodeJson.Options)
                : (item.Error ?? new NodeFailure(500, "internal", "The run ended without a result.")).ToResult();
        }));

        app.MapPost("/v1/jobs", async (HttpContext context, CancellationToken aborted) => await Answer(async () =>
        {
            var request = await Read<RunRequest>(context, "a job request");
            if (request?.DeadlineMs is not null) throw NodeFailure.Invalid("a job has no deadlineMs.", "deadlineMs");
            var item = broker.Submit("job", request, time.GetUtcNow().UtcDateTime);
            return Results.Json(new JobEnvelope(View(item)), NodeJson.Options, statusCode: 202);
        }));
        app.MapGet("/v1/jobs", (string? app, string? state) =>
            Results.Json(new ItemList<JobView>(broker.Scheduler.Items(i => i.Spec.Type == "job" && (app is null || i.Spec.App == app) && (state is null || i.State == state))
                .Select(View).ToArray()), NodeJson.Options));
        app.MapGet("/v1/jobs/{id}", (string id) => broker.Scheduler.Get(id) is { Spec.Type: "job" } item
            ? Results.Json(new JobEnvelope(View(item)), NodeJson.Options)
            : NodeErrors.Result(404, "not_found", $"No job {id}."));
        app.MapDelete("/v1/jobs/{id}", (string id) => broker.Scheduler.Get(id) is { Spec.Type: "job" }
            && broker.Scheduler.CancelOrRemove(id) is { } item
            ? Results.Json(new JobEnvelope(View(item)), NodeJson.Options)
            : NodeErrors.Result(404, "not_found", $"No job {id}."));
        app.MapGet("/v1/jobs/{id}/outputs/{name}", (string id, string name) =>
            NodeErrors.Result(404, "not_found", $"Job {id} has no output {name}."));
        app.MapGet("/v1/jobs/{id}/events", (HttpContext context, string id) => JobEvents(context, broker, id));

        app.MapGet("/v1/queue", (string? app) =>
        {
            var items = broker.Scheduler.Queue(app).ToList();
            foreach (var lease in broker.Leases.Open().Where(l => app is null || l.App == app))
            {
                items.Add(new QueueItem(lease.Id, "lease", lease.App, lease.Function, lease.Lane,
                    lease.Model is null ? null : new ModelPin(lease.Model.Id, lease.Model.Sha256), lease.BatchKey,
                    lease.State == "waiting" ? "waiting" : "running",
                    lease.Wait is null ? null : new Wait(lease.Wait.Reason, lease.Wait.Detail, lease.Wait.Since, lease.Wait.Ahead),
                    lease.Wait?.Since ?? lease.ExpiresAt - LeaseBroker.RenewWithin, lease.Device));
            }
            items.AddRange(broker.Sessions.Queue(app));
            if (pool is null)
                return Results.Json(new ItemList<QueueItem>(items), NodeJson.Options);

            var poolStatus = pool.GetPoolStatus();
            var remaining = items.Count + poolStatus.RemainingQueueItems;
            return Results.Json(new QueueSnapshot(items, poolStatus, poolStatus.CombinedItemsPerSecond, remaining), NodeJson.Options);
        });
    }

    public sealed record QueueSnapshot(
        IReadOnlyList<QueueItem> Items,
        ComputePoolStatusView Pool,
        double CombinedItemsPerSecond,
        int RemainingQueueItems);

    public static JobView View(WorkItem item) => new(
        item.Id, item.Spec.App, item.Spec.Function.Id, item.Spec.Lane, item.Spec.Pin ?? item.Record?.Models.Select(m => new ModelPin(m.Id, m.Sha256, m.Fingerprint)).FirstOrDefault(),
        item.Spec.BatchKey,
        item.State == "running" ? "running" : item.State,
        item.State == "waiting" ? item.Wait : null,
        new Progress(item.Done, item.Spec.Items, "items"),
        item.CreatedAt, item.StartedAt, item.FinishedAt, item.Result, [],
        item.Record,
        item.Error is { } e ? new NodeErrors.ErrorBody(new NodeErrors.ErrorDetail(e.Code, e.Message, Hint: e.Hint)) : null);

    /// <summary><c>event: job</c> with the full job now and when it changes, at most 4 each second; ends after the job ends.</summary>
    static async Task JobEvents(HttpContext context, NodeBroker broker, string id)
    {
        var changes = Channel.CreateUnbounded<bool>();
        void OnChanged(WorkItem changed)
        {
            if (changed.Id == id) changes.Writer.TryWrite(true);
        }

        broker.Scheduler.Changed += OnChanged;
        try
        {
            if (broker.Scheduler.Get(id) is not { Spec.Type: "job" })
            {
                await NodeErrors.Write(context, 404, "not_found", $"No job {id}.");
                return;
            }
            var response = context.Response;
            response.ContentType = "text/event-stream";
            response.Headers.CacheControl = "no-cache";
            string? last = null;
            while (true)
            {
                var item = broker.Scheduler.Get(id);
                if (item is null) return;
                var data = JsonSerializer.Serialize(new JobEnvelope(View(item)), NodeJson.Options);
                if (data != last)
                {
                    await response.WriteAsync($"event: job\ndata: {data}\n\n", context.RequestAborted);
                    await response.Body.FlushAsync(context.RequestAborted);
                    last = data;
                }
                if (item.Ended) return;
                await changes.Reader.ReadAsync(context.RequestAborted);
                await Task.Delay(250, context.RequestAborted);
                while (changes.Reader.TryRead(out _))
                {
                }
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
        }
        finally
        {
            broker.Scheduler.Changed -= OnChanged;
        }
    }

    public static async Task<T?> Read<T>(HttpContext context, string what)
    {
        try
        {
            return await context.Request.ReadFromJsonAsync<T>(NodeJson.Options, context.RequestAborted);
        }
        catch (JsonException e)
        {
            throw NodeFailure.Invalid($"The body is not {what}: {e.Message}");
        }
        catch (InvalidOperationException)
        {
            throw NodeFailure.Invalid("The body must be JSON.");
        }
    }

    public static async Task<IResult> Answer(Func<Task<IResult>> act)
    {
        try
        {
            return await act();
        }
        catch (NodeFailure failure)
        {
            return failure.ToResult();
        }
        catch (ModelUnavailableException unavailable)
        {
            var (status, code, message, hint) = DescribeModelUnavailable(unavailable);
            return NodeErrors.Result(status, code, message, hint);
        }
        catch (CredentialStoreException e)
        {
            return NodeErrors.Result(503, "credential_store_unavailable", e.Message);
        }
    }

    internal static (int Status, string Code, string Message, string Hint) DescribeModelUnavailable(ModelUnavailableException unavailable) =>
        unavailable.State == ModelInstallState.NotInstalled
            ? (StatusCodes.Status409Conflict, "model_unavailable", unavailable.Message, $"Install {unavailable.ModelId}: minnex-node packs install {unavailable.ModelId}")
            : (StatusCodes.Status503ServiceUnavailable, "model_unavailable", unavailable.Message, $"Reinstall {unavailable.ModelId}: minnex-node packs install {unavailable.ModelId}");
}
