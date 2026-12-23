using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.Node.Host.Broker;

/// <summary>A route of a function (node-api.md, Route kinds): <c>auto</c>, or <c>url</c> with a backend and a model there.</summary>
/// <summary>One server of a url route, with the limit of calls of the function there, when the user set one.</summary>
public sealed record RouteTarget(string Backend, string Model, int? Concurrency = null)
{
    public JsonObject ToJson()
    {
        var json = new JsonObject { ["backend"] = Backend, ["model"] = Model };
        if (Concurrency is not null) json["concurrency"] = Concurrency;
        return json;
    }

    public static RouteTarget Parse(JsonNode? node, string where)
    {
        if (node is not JsonObject obj) throw NodeFailure.Invalid("a target is an object with backend and model.", where);
        foreach (var (key, _) in obj)
        {
            if (key is not ("backend" or "model" or "concurrency")) throw NodeFailure.Invalid($"a target has no field {key}.", where);
        }
        return Read(obj, where);
    }

    public static RouteTarget Read(JsonObject obj, string where)
    {
        var backend = obj["backend"]?.GetValueKind() == JsonValueKind.String ? (string?)obj["backend"] : null;
        var model = obj["model"]?.GetValueKind() == JsonValueKind.String ? (string?)obj["model"] : null;
        if (string.IsNullOrWhiteSpace(backend) || string.IsNullOrWhiteSpace(model))
            throw NodeFailure.Invalid("a url route needs backend and model.", where);
        int? limit = null;
        if (obj["concurrency"] is { } concurrency)
        {
            if (concurrency.GetValueKind() != JsonValueKind.Number || !concurrency.AsValue().TryGetValue<int>(out var value) || value < 1)
                throw NodeFailure.Invalid("concurrency must be a whole number, 1 or more.", where);
            limit = value;
        }
        return new RouteTarget(backend, model, limit);
    }
}

/// <summary>
/// A route. A <c>url</c> route has one target, or more in <c>also</c>: the function then shares its calls between the
/// servers, however the user set them up.
/// </summary>
public sealed record Route(string Kind, string? Backend = null, string? Model = null, int? Concurrency = null, IReadOnlyList<RouteTarget>? Also = null)
{
    public static readonly Route Auto = new("auto");

    /// <summary>Every server of a url route, the first one first.</summary>
    public IReadOnlyList<RouteTarget> Targets =>
        Backend is null ? [] : [new RouteTarget(Backend, Model!, Concurrency), .. Also ?? []];

    public JsonObject ToJson()
    {
        var json = new JsonObject { ["kind"] = Kind };
        if (Backend is not null) json["backend"] = Backend;
        if (Model is not null) json["model"] = Model;
        if (Concurrency is not null) json["concurrency"] = Concurrency;
        if (Also is { Count: > 0 }) json["also"] = new JsonArray(Also.Select(t => (JsonNode)t.ToJson()).ToArray());
        return json;
    }

    public static Route Parse(JsonNode? node, string where)
    {
        if (node is not JsonObject obj || obj["kind"]?.GetValueKind() != JsonValueKind.String)
            throw NodeFailure.Invalid("a route is an object with kind auto or url.", where);
        var kind = (string)obj["kind"]!;
        foreach (var (key, _) in obj)
        {
            if (key is not ("kind" or "backend" or "model" or "concurrency" or "also")) throw NodeFailure.Invalid($"a route has no field {key}.", where);
        }
        switch (kind)
        {
            case "auto":
                if (obj.Count != 1) throw NodeFailure.Invalid("an auto route has only kind.", where);
                return Auto;
            case "url":
                var first = RouteTarget.Read(obj, where);
                if (obj["also"] is { } also && also is not JsonArray) throw NodeFailure.Invalid("also must be a list of targets.", where);
                var more = (obj["also"] as JsonArray)?.Select(target => RouteTarget.Parse(target, $"{where}.also")).ToArray();
                return new Route("url", first.Backend, first.Model, first.Concurrency, more);
            case "node":
                throw new NodeFailure(409, "route_unavailable",
                    $"{where}: sending work to another Minnex Node requires a paired peer. Node keeps its current routes.");
            default:
                throw NodeFailure.Invalid($"kind must be auto or url, not {kind}.", where);
        }
    }
}

public sealed record RouteTable(Route Default, IReadOnlyDictionary<string, Route> Functions)
{
    public Route For(string function) => Functions.GetValueOrDefault(function) ?? Default;

    public JsonObject ToJson()
    {
        var functions = new JsonObject();
        foreach (var (id, route) in Functions.OrderBy(pair => pair.Key, StringComparer.Ordinal)) functions[id] = route.ToJson();
        return new JsonObject { ["default"] = Default.ToJson(), ["functions"] = functions };
    }

    /// <summary>Reads routes. A <c>node</c> route throws 409 <c>route_unavailable</c>; other mistakes 400.</summary>
    public static RouteTable Parse(JsonNode? node)
    {
        if (node is not JsonObject obj) throw NodeFailure.Invalid("The body must be routes: { default, functions }.");
        foreach (var (key, _) in obj)
        {
            if (key is not ("default" or "functions")) throw NodeFailure.Invalid($"routes have no field {key}.");
        }
        var defaultRoute = Route.Parse(obj["default"], "default");
        var functions = new Dictionary<string, Route>(StringComparer.Ordinal);
        if (obj["functions"] is not JsonObject map) throw NodeFailure.Invalid("functions must be an object of function ids.", "functions");
        foreach (var (id, route) in map)
        {
            if (!Ids.FunctionId().IsMatch(id)) throw NodeFailure.Invalid($"{id} is not a function id such as photos.food-reading.", "functions");
            functions[id] = Route.Parse(route, $"functions.{id}");
        }
        return new RouteTable(defaultRoute, functions);
    }
}

/// <summary>
/// The settings of Node that the broker changes (routes, backends), kept in <see cref="NodeSettings"/> and written to
/// settings.json under one lock.
/// </summary>
public sealed class SettingsStore
{
    readonly Lock _gate;
    readonly NodeSettings _settings;
    RouteTable _routes;

    public SettingsStore(NodeSettings settings, string dataDir)
    {
        _settings = settings;
        _gate = settings.Gate;
        DataDir = dataDir;
        try
        {
            _routes = RouteTable.Parse(settings.Routes);
        }
        catch (NodeFailure)
        {
            // A route that this version does not take (a node route written by hand) leaves every function on auto.
            _routes = new RouteTable(Route.Auto, new Dictionary<string, Route>());
        }
        Scheduler = SchedulerOptions.From(settings.Scheduler);
    }

    public string DataDir { get; }

    public SchedulerOptions Scheduler { get; }

    public RouteTable Routes
    {
        get { lock (_gate) return _routes; }
    }

    public JsonArray Backends()
    {
        lock (_gate) return _settings.Backends.DeepClone().AsArray();
    }

    public void SaveRoutes(RouteTable routes)
    {
        lock (_gate)
        {
            _routes = routes;
            _settings.Routes.Clear();
            foreach (var (key, value) in routes.ToJson()) _settings.Routes[key] = value?.DeepClone();
            _settings.Save(DataDir);
        }
    }

    public void SaveBackends(IEnumerable<JsonObject> backends)
    {
        lock (_gate)
        {
            _settings.Backends.Clear();
            foreach (var backend in backends) _settings.Backends.Add(backend.DeepClone());
            _settings.Save(DataDir);
        }
    }
}
