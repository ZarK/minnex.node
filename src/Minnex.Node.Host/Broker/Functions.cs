using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Packs;

namespace Minnex.Node.Host.Broker;

/// <summary>A registered function: the declaration of its app, under its full id.</summary>
public sealed record RegisteredFunction(string Id, string App, IReadOnlyList<string> Capabilities, string Lane, string RunsIn, bool Required, IReadOnlyList<string> Packs)
{
    /// <summary>The capability that a call of the function uses: the first that Node serves for calls.</summary>
    public string Capability => Capabilities[0];
}

/// <summary>Where the calls of a function go now.</summary>
public abstract record Target(string Resource);

/// <summary>Node's own engine runs the model on a device.</summary>
public sealed record NativeTarget(string Device, string ModelId, string ModelVersion, string ModelSha256, long ModelBytes, IReadOnlyList<ModelUsed>? Others = null) : Target($"device:{Device}");

/// <summary>A backend runs the model.</summary>
/// <param name="RouteLimit">The limit of calls of the function at this backend, when the route sets one.</param>
public sealed record BackendTarget(string BackendId, string ModelId, string Route, int? RouteLimit = null) : Target($"backend:{BackendId}");

/// <summary>Node's own live pipeline: its models for speech, and the function of the app that answers.</summary>
public sealed record LiveTarget(NativeTarget Hearing, NativeTarget Speaking, string Chat) : Target("live");

/// <summary>
/// The registrations of the apps (node-api.md, Registration). Node keeps the last one of each app in its state folder,
/// so the settings show every function also when the app does not run.
/// </summary>
public sealed class AppRegistry
{
    readonly object _gate = new();
    readonly string _folder;
    readonly Dictionary<string, Registration> _apps = new(StringComparer.Ordinal);

    public AppRegistry(string stateDir)
    {
        _folder = Path.Combine(stateDir, "registrations");
        if (!Directory.Exists(_folder)) return;
        foreach (var file in Directory.EnumerateFiles(_folder, "*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<Registration>(File.ReadAllText(file), NodeJson.Options) is { App: { } app } registration && Ids.AppId().IsMatch(app))
                    _apps[app] = registration;
            }
            catch (Exception e) when (e is JsonException or IOException)
            {
                // A damaged registration is replaced when the app registers again.
            }
        }
    }

    public IReadOnlyList<RegisteredFunction> Functions()
    {
        lock (_gate) return _apps.Values.OrderBy(r => r.App, StringComparer.Ordinal).SelectMany(Expand).ToArray();
    }

    public RegisteredFunction? Find(string functionId)
    {
        lock (_gate)
        {
            var app = functionId.Split('.')[0];
            return _apps.TryGetValue(app, out var registration) ? Expand(registration).FirstOrDefault(f => f.Id == functionId) : null;
        }
    }

    public bool Registered(string app)
    {
        lock (_gate) return _apps.ContainsKey(app);
    }

    /// <summary>Checks and keeps a registration. Throws 400 for a wrong one and 409 <c>node_too_old</c>.</summary>
    public IReadOnlyList<RegisteredFunction> Register(Registration? registration, string nodeVersion)
    {
        if (registration is null) throw NodeFailure.Invalid("The body must be a registration.");
        if (registration.App is not { } app || !Ids.AppId().IsMatch(app)) throw NodeFailure.Invalid("app must be an app id such as photos.", "app");
        if (string.IsNullOrWhiteSpace(registration.Version)) throw NodeFailure.Invalid("version is required.", "version");
        if (registration.MinNodeVersion is { } min && Version.TryParse(min.Split('-')[0], out var needed)
            && Version.TryParse(nodeVersion.Split('-')[0], out var have) && needed > have)
            throw new NodeFailure(409, "node_too_old", $"{app} needs Minnex Node {min}; this Node is {nodeVersion}.", "Start the newer Minnex Node copy.");
        if (registration.Functions is null) throw NodeFailure.Invalid("functions is required.", "functions");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var function in registration.Functions)
        {
            if (function?.Name is not { } name || !Ids.FunctionName().IsMatch(name)) throw NodeFailure.Invalid("each function needs a name such as food-reading.", "functions");
            if (!names.Add(name)) throw NodeFailure.Invalid($"{name} is declared twice.", "functions");
            if (function.Capabilities is not { Count: > 0 } || function.Capabilities.Any(string.IsNullOrWhiteSpace)) throw NodeFailure.Invalid($"{name} needs capabilities.", "functions");
            if (function.Lane is not { } lane || !Ids.Lanes.Contains(lane)) throw NodeFailure.Invalid($"{name}: lane must be live, interactive, background, or idle.", "functions");
            if (function.RunsIn is not ("node" or "app")) throw NodeFailure.Invalid($"{name}: runsIn must be node or app.", "functions");
            if (function.Required is null) throw NodeFailure.Invalid($"{name}: required is required.", "functions");
            if (function.Packs is null) throw NodeFailure.Invalid($"{name}: packs is required (it may be empty).", "functions");
        }
        lock (_gate)
        {
            Directory.CreateDirectory(_folder);
            var path = Path.Combine(_folder, $"{app}.json");
            var temp = $"{path}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(registration, NodeJson.Indented));
            File.Move(temp, path, overwrite: true);
            _apps[app] = registration;
            return Expand(registration).ToArray();
        }
    }

    static IEnumerable<RegisteredFunction> Expand(Registration registration) =>
        registration.Functions!.Select(f => new RegisteredFunction(
            $"{registration.App}.{f.Name}", registration.App!, f.Capabilities!, f.Lane!, f.RunsIn!, f.Required ?? false, f.Packs ?? []));
}

/// <summary>
/// Decides where a function runs (decision 36, node-api.md Functions and routes): <c>auto</c> runs it on Node's own
/// engine, except for capabilities that have no engine in Node v1 (chat, vision), which go to a backend on this
/// computer or its private network that has the capability: an available one first, then the shortest expected wait.
/// A backend outside the private network gets calls only through a <c>url</c> route, which sends a function to one
/// backend and model. Node never changes a route by itself and never runs a function on another model as a fallback.
/// </summary>
public sealed class FunctionResolver(AppRegistry apps, SettingsStore settings, BackendRegistry backends, INativeEngine native, PackStore packs, Func<string, (int Waiting, int Running)> load, Func<string, double?> measuredMs, Func<string, bool> held)
{
    /// <summary>Capabilities that Node v1 runs only on a backend under the auto route.</summary>
    public static readonly string[] BackendOnly = ["chat", "vision"];

    public RouteTable Routes => settings.Routes;

    public FunctionState State(RegisteredFunction function)
    {
        var route = settings.Routes.For(function.Id);
        var (state, reason, models) = Describe(function, route);
        return new FunctionState(function.Id, function.App, function.Capabilities, function.Lane, function.RunsIn, route.ToJson(), state, reason, models);
    }

    /// <summary>
    /// Where a call of the function goes, or a failure: 404 <c>unknown_function</c>, 409 <c>not_registered</c>,
    /// <c>pack_missing</c>, <c>acceptance_required</c>, <c>model_mismatch</c>, 503 <c>function_unavailable</c>.
    /// </summary>
    public (RegisteredFunction Function, Target Target) Resolve(string app, string functionId, ModelPin? pin, string? capability = null)
    {
        if (!Ids.FunctionId().IsMatch(functionId)) throw NodeFailure.Invalid("function must be a function id such as photos.food-reading.", "function");
        if (!apps.Registered(app)) throw new NodeFailure(409, "not_registered", $"{app} has not registered with this Node.", "The app registers with POST /v1/apps/register when it starts.");
        var function = apps.Find(functionId) ?? throw new NodeFailure(404, "unknown_function", $"No function {functionId} is registered.");
        if (function.RunsIn == "app")
            throw NodeFailure.Invalid($"{functionId} runs in the app's own process; the app takes a lease (POST /v1/leases).", "function");
        var use = capability ?? function.Capability;
        if (capability is not null && !function.Capabilities.Contains(capability) && !(capability == "chat" && function.Capabilities.Contains("vision")))
            throw NodeFailure.Invalid($"{functionId} does not declare the capability {capability}.", "function");
        var route = settings.Routes.For(functionId);
        Target target = route.Kind == "url"
            ? ResolveUrl(functionId, route, use, pin)
            : ResolveAuto(function, use, pin);
        CheckPin(target, pin);
        return (function, target);
    }

    Target ResolveUrl(string functionId, Route route, string capability, ModelPin? pin)
    {
        if (Capabilities.BackendPath(capability) is null)
            throw new NodeFailure(503, "function_unavailable", $"{functionId} uses {capability}, which a backend URL cannot serve in v1.", "Set the route of the function to auto.");
        // A pin that no target matches gets its 409 from CheckPin, as for one target.
        var target = Choose(route, pin) ?? Choose(route, null)
            ?? throw new NodeFailure(503, "function_unavailable", $"The route of {functionId} names backend {route.Backend}, which is not added.", "Add the backend again or change the route.");
        // Choose takes a server that refuses the model last: every server of the route refuses it.
        if (backends.TryGet(target.BackendId, out var chosen) && chosen.Refuses(target.ModelId))
            throw NotServed(functionId, target.ModelId, chosen.Label);
        // The food check and the second estimate of food.recognize stay in Node.
        if (capability == "food.recognize")
        {
            foreach (var id in new[] { Runtime.ModelCatalog.DefaultImageModelId, Runtime.ModelCatalog.CalorieKId })
            {
                if (native.PackState(id) != "installed")
                    throw new NodeFailure(409, "pack_missing", $"The model {id} is not installed.", $"Install it in the Node settings or with: minnex-node packs install {id}");
            }
        }
        return target;
    }

    /// <summary>A url route to a model that its backend refused and does not list: 503 <c>function_unavailable</c>.</summary>
    public static NodeFailure NotServed(string functionId, string modelId, string backendLabel) => new(503, "function_unavailable",
        $"The route of {functionId} names the model {modelId}. {backendLabel} does not list that model and refused a call for it.",
        "Choose a model that the backend lists in the Node settings, or make the model available on the backend.");

    /// <summary>The target for a call now, for a function with a url route; else null. The pin of the call holds.</summary>
    public BackendTarget? UrlTarget(string functionId, ModelPin? pin) =>
        settings.Routes.For(functionId) is { Kind: "url" } route ? Choose(route, pin) : null;

    /// <summary>
    /// A server that refused the model last; then an available server first; then one without a live session; then the
    /// shortest expected wait: the work there per slot times the measured call time.
    /// </summary>
    BackendTarget? Choose(Route route, ModelPin? pin)
    {
        var targets = route.Targets.Where(t => backends.TryGet(t.Backend, out var backend) && (pin is null
            || pin.Id == t.Model && pin.Sha256 is null && (pin.Fingerprint is null || pin.Fingerprint == backend.Fingerprint(t.Model)))).ToArray();
        if (targets.Length == 0) return null;
        // A server without a measure counts as the fastest one, so that every server gets its first calls.
        var fastest = targets.Select(t => measuredMs($"backend:{t.Backend}")).Min() ?? 1000;
        var best = targets.OrderBy(t => backends.TryGet(t.Backend, out var b) && b.Refuses(t.Model) ? 1 : 0)
            .ThenBy(t => backends.TryGet(t.Backend, out var b) && b.Available ? 0 : 1).ThenBy(t => held($"backend:{t.Backend}") ? 1 : 0).ThenBy(t =>
        {
            backends.TryGet(t.Backend, out var backend);
            var (waiting, running) = load($"backend:{t.Backend}");
            return (waiting + running + 1.0) / Math.Max(1, Math.Min(backend!.Concurrency, t.Concurrency ?? int.MaxValue)) * (measuredMs($"backend:{t.Backend}") ?? fastest);
        }).First();
        return new BackendTarget(best.Backend, best.Model, "url", best.Concurrency);
    }

    /// <summary>Node's own pipeline: Whisper and Kokoro here, and the chat function of the app, by its name or else the first.</summary>
    LiveTarget ResolveLive(RegisteredFunction function)
    {
        if (!native.Serves("stt") || !native.Serves("tts"))
            throw new NodeFailure(503, "function_unavailable", "This Node has no engine for live sessions.", NativeHint("realtime"));
        var chat = apps.Functions().Where(f => f.App == function.App && f.RunsIn == "node" && (f.Capabilities.Contains("chat") || f.Capabilities.Contains("vision")))
            .OrderBy(f => f.Id == $"{function.App}.chat" ? 0 : 1).ThenBy(f => f.Id, StringComparer.Ordinal).FirstOrDefault()
            ?? throw new NodeFailure(503, "function_unavailable", $"{function.App} has no chat function for {function.Id} to answer with.", "Register a function with the capability chat, or give the function a URL route to a realtime backend.");
        var hearing = (NativeTarget)ResolveAuto(function, "stt", null);
        var speaking = (NativeTarget)ResolveAuto(function, "tts", null);
        Resolve(function.App, chat.Id, null, "chat");
        return new LiveTarget(hearing, speaking, chat.Id);
    }

    Target ResolveAuto(RegisteredFunction function, string capability, ModelPin? pin)
    {
        if (capability == "realtime") return ResolveLive(function);
        if (BackendOnly.Contains(capability))
        {
            var serving = backends.Snapshots().Where(b => b.Serves(capability)).ToArray();
            if (serving.Length == 0)
                throw new NodeFailure(503, "function_unavailable", $"No backend serves {capability}, and Node v1 has no engine for it.",
                    "Add a model server in the Node settings, for example Ollama or LM Studio, or give the function a URL route.");
            // Running locally is the default (decision 36): under auto, the texts, images and audio stay on this computer or its private network.
            var local = serving.Where(b => b.Local).ToArray();
            if (local.Length == 0)
                throw new NodeFailure(503, "function_unavailable",
                    $"Only backends outside this computer's network serve {capability}. Under auto, Minnex Node sends calls only to a backend on this computer or its private network.",
                    $"To send the calls of {function.Id} to {serving[0].Label}, give the function a URL route to it.");
            // Each backend with its model for the call: the pinned model, or else the first model with the capability by id,
            // so the choice does not follow the backend's list order (a newly pulled model comes first in Ollama's).
            var candidates = local
                .Select(b => (Backend: b, Model: b.Models.Where(m => m.Capabilities.Contains(capability)).Select(m => m.Id)
                    .Where(id => pin?.Id is not { } pinned || id == pinned && (pin.Fingerprint is null || b.Fingerprint(id) == pin.Fingerprint))
                    .Order(StringComparer.Ordinal).FirstOrDefault()))
                .Where(c => c.Model is not null)
                .ToArray();
            if (candidates.Length == 0)
                throw new NodeFailure(409, "model_mismatch", pin?.Fingerprint is null
                    ? $"No backend on this computer or its private network serves {pin?.Id} for {capability}."
                    : $"No backend on this computer or its private network serves {pin.Id} with the pinned fingerprint for {capability}.");
            // Availability first; then the shortest expected wait: the work there per slot times the measured call time.
            var best = candidates
                .OrderBy(c => c.Backend.Available ? 0 : 1)
                .ThenBy(c =>
                {
                    var (waiting, running) = load($"backend:{c.Backend.Id}");
                    var ms = measuredMs($"backend:{c.Backend.Id}") ?? 1000;
                    return (waiting + running + 1.0) / c.Backend.Concurrency * ms;
                })
                .First();
            return new BackendTarget(best.Backend.Id, best.Model!, "auto");
        }
        if (!native.Serves(capability))
            throw new NodeFailure(503, "function_unavailable", $"Node has no engine for {capability} yet.", NativeHint(capability));
        // A pin chooses among the function's models, or among all of the capability's when the function names none.
        var named = function.Packs.Where(id => native.Model(id, capability) is not null).ToArray();
        var pinned = pin?.Id is { } asked && (named.Length > 0 ? named.Contains(asked) : native.Model(asked, capability) is not null) ? asked : null;
        var modelId = pinned ?? named.FirstOrDefault()
            ?? native.DefaultModel(capability)
            ?? throw new NodeFailure(503, "function_unavailable", $"No model of {function.Id} runs {capability} in Node.");
        var nativeModel = native.Model(modelId, capability)!;
        foreach (var id in nativeModel.With?.Select(m => m.Id).Prepend(modelId) ?? [modelId])
        {
            switch (native.PackState(id))
            {
                case "installed":
                    break;
                case "needs-acceptance":
                    throw new NodeFailure(409, "acceptance_required", $"The license of {id} needs your acceptance.", "Accept it in the Node settings.");
                default:
                    throw new NodeFailure(409, "pack_missing", $"The model {id} is not installed.", $"Install it in the Node settings or with: minnex-node packs install {id}");
            }
        }
        return new NativeTarget(native.DeviceFor(modelId), modelId, nativeModel.Version, nativeModel.Sha256, nativeModel.Bytes,
            nativeModel.With?.Select(m => new ModelUsed(m.Id, m.Version, m.Sha256)).ToArray());
    }

    void CheckPin(Target target, ModelPin? pin)
    {
        if (pin is null) return;
        switch (target)
        {
            // A capability can run several models: the pin names the one whose results the app compares.
            case NativeTarget n when n.Others?.FirstOrDefault(m => m.Id == pin.Id) is { } other:
                if (pin.Fingerprint is not null || pin.Sha256 is { } otherSha && otherSha != other.Sha256)
                    throw new NodeFailure(409, "model_mismatch", $"The route runs {other.Id} ({other.Sha256?[..12]}...), not the pinned model.");
                break;
            case NativeTarget n when pin.Id != n.ModelId || pin.Sha256 is { } sha && sha != n.ModelSha256 || pin.Fingerprint is not null:
                throw new NodeFailure(409, "model_mismatch", $"The route runs {n.ModelId} ({n.ModelSha256[..12]}...), not the pinned model {pin.Id}.");
            case BackendTarget b:
                backends.TryGet(b.BackendId, out var snapshot);
                var fingerprint = snapshot?.Fingerprint(b.ModelId);
                if (pin.Id != b.ModelId || pin.Sha256 is not null || pin.Fingerprint is { } fp && fp != fingerprint)
                    throw new NodeFailure(409, "model_mismatch", $"The route runs {b.ModelId} on backend {b.BackendId}, not the pinned model {pin.Id}.");
                break;
        }
    }

    (string State, string? Reason, IReadOnlyList<ModelPin>? Models) Describe(RegisteredFunction function, Route route)
    {
        if (function.RunsIn == "app")
        {
            var missing = function.Packs.Where(id => !Installed(id)).ToArray();
            return missing.Length == 0
                ? ("ready", null, null)
                : ("needs-pack", $"Not installed: {string.Join(", ", missing)}.", null);
        }
        try
        {
            var (_, target) = Resolve(function.App, function.Id, null);
            return target switch
            {
                LiveTarget live => ("ready", null, [new ModelPin(live.Hearing.ModelId, live.Hearing.ModelSha256), new ModelPin(live.Speaking.ModelId, live.Speaking.ModelSha256)]),
                NativeTarget n => ("ready", function.Capability == "food.recognize" ? "The food check runs. Food reading is off until the function has a URL route." : null, [new ModelPin(n.ModelId, Sha256: n.ModelSha256)]),
                BackendTarget b when backends.TryGet(b.BackendId, out var snapshot) => snapshot.Available
                    ? ("ready", null, [new ModelPin(b.ModelId, Fingerprint: snapshot.Fingerprint(b.ModelId))])
                    : ("ready", snapshot.KnownDown ? $"{snapshot.Label} does not answer now; calls wait until it does." : snapshot.DownText(t => t.ToLocalTime().ToString("HH:mm:ss")),
                        [new ModelPin(b.ModelId, Fingerprint: snapshot.Fingerprint(b.ModelId))]),
                _ => ("unavailable", "The route names a backend that is not added.", null),
            };
        }
        catch (NodeFailure failure)
        {
            var state = failure.Code switch
            {
                "pack_missing" => "needs-pack",
                "acceptance_required" => "needs-acceptance",
                "function_unavailable" when route.Kind == "auto" && (BackendOnly.Contains(function.Capability) || Capabilities.BackendPath(function.Capability) is not null && !native.Serves(function.Capability)) => "needs-backend",
                _ => "unavailable",
            };
            return (state, failure.Hint is null ? failure.Message : $"{failure.Message} {failure.Hint}", null);
        }
    }

    bool Installed(string packId)
    {
        try
        {
            return packs.Get(packId).State == "installed";
        }
        catch (PackException)
        {
            return false;
        }
    }

    static string NativeHint(string capability) => capability switch
    {
        "sensitivity.check" => "The sensitivity check comes with step W2.46.",
        "image.upscale" or "image.denoise" or "image.colorize" => "The image tools come with step W2.6.",
        "realtime" => "Give the function a URL route to a realtime backend.",
        _ => "Check that the app and Node versions match.",
    };
}
