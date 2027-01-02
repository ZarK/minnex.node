using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Dashboard;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Packs;
using Minnex.Node.Host.Pool;
using Minnex.Node.Host.Transports;
using Minnex.Node.Host.Tray;
using Minnex.Node.Host.Updates;

namespace Minnex.Node.Host;

/// <summary>Builds the Kestrel host of Minnex Node on one transport.</summary>
public static class NodeHost
{
    public static string Version { get; } = ReadVersion();

    public const long MaxBodyBytes = 1L << 30;

    public static WebApplication Build(
        NodeOptions options,
        NodePaths paths,
        INodeTransport transport,
        NodeSettings settings,
        TimeProvider? time = null,
        Func<IReadOnlyList<NodeDevice>>? devices = null,
        Func<IdleTracker, PackStore>? packs = null,
        Action? releaseInstance = null,
        INativeEngine? native = null,
        ICredentialStore? credentials = null,
        Func<TimeSpan?>? inputIdle = null,
        ITailscaleCertProvider? tailscale = null,
        Action<byte[]>? mdnsPacketSink = null,
        Func<string>? defaultComputerName = null,
        Func<IReadOnlyList<GatewayPortSelector.PortRange>>? excludedPortRanges = null,
        Func<string, CancellationToken, Task<bool>>? startAppOnDemand = null,
        ILibraryAnalysisEngine? libraryEngine = null,
        IPeerAnalysisClient? peerClient = null,
        IHardwareProbe? hardwareProbe = null,
        AutostartEnvironment? autostartEnvironment = null,
        ISystemTrayAdapter? trayAdapter = null,
        NodeUpdateEnvironment? updateEnvironment = null,
        HttpClient? updateHttpClient = null,
        IUpdateRestartVerifier? updateRestartVerifier = null,
        Func<double>? updateRandom01 = null,
        INodeUpgradeSupervisorLauncher? upgradeSupervisorLauncher = null)
    {
        time ??= TimeProvider.System;
        devices ??= () => NodeDevices.Current;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
        });
        // The listener of the transport is the only one. Without this, appsettings*.json in the install
        // folder or a variable such as Kestrel__Endpoints__X__Url opens a TCP listener beside the pipe,
        // with no token and no request checks (node-api.md, Transport).
        builder.Configuration.Sources.Clear();
        builder.Logging.AddSimpleConsole(console => console.SingleLine = true);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        // "Now listening on" would print the pipe name, which goes only to the app record.
        builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);
        // The largest body of the contract is an upload: 1 GiB (node-api.md, Bytes).
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = MaxBodyBytes);
        builder.Services.ConfigureHttpJsonOptions(json =>
            json.SerializerOptions.DefaultIgnoreCondition = NodeJson.Options.DefaultIgnoreCondition);
        builder.Services.AddSingleton(time);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton(paths);
        builder.Services.AddSingleton(settings);
        var workTracker = new WorkAdmissionTracker(time);
        var tracker = new IdleTracker(time, workTracker);
        builder.Services.AddSingleton(workTracker);
        builder.Services.AddSingleton(tracker);
        builder.Services.AddSingleton(_ => new LeaseBroker(time, tracker, devices));
        builder.Services.AddSingleton(_ => packs?.Invoke(tracker)
            ?? new PackStore(paths.Data, PackCatalog.Embedded(), PackDownloader.CreateClient(Version), time: time, idle: tracker));
        builder.Services.AddSingleton(services => new NodeBroker(
            paths, settings, services.GetRequiredService<PackStore>(), services.GetRequiredService<LeaseBroker>(), tracker, time, Version,
            native, credentials, inputIdle: inputIdle,
            deviceMemory: id => devices().FirstOrDefault(d => d.Id == id)?.MemoryBytes));
        builder.Services.AddSingleton(new NodeRun());
        var drainService = new NodeDrain(time, workTracker, releaseInstance ?? (() => { }));
        builder.Services.AddSingleton(drainService);
        var cancellationHub = new SecurityCancellationHub();
        builder.Services.AddSingleton(cancellationHub);
        builder.Services.AddSingleton(services => new NodeUpdateService(
            paths,
            settings,
            drainService,
            tracker,
            updateEnvironment,
            time,
            updateHttpClient,
            updateRandom01,
            updateRestartVerifier,
            supervisorLauncher: upgradeSupervisorLauncher
                ?? (updateRestartVerifier is null
                    ? new ProcessNodeUpgradeSupervisorLauncher(services.GetRequiredService<IHostApplicationLifetime>())
                    : null)));
        var gateway = new NetworkGatewayService(
            paths,
            settings,
            time,
            devices,
            tailscale,
            mdnsPacketSink,
            defaultComputerName,
            excludedPortRanges,
            startAppOnDemand,
            workTracker: workTracker,
            drain: drainService,
            cancellationHub: cancellationHub);
        builder.Services.AddSingleton(gateway);
        builder.Services.AddSingleton(_ => new PauseControl(time));
        builder.Services.AddSingleton<ILibraryAnalysisEngine>(services =>
            libraryEngine ?? new RuntimeLibraryAnalysisEngine(services.GetRequiredService<PackStore>(), services.GetRequiredService<NodeBroker>().Native as OnnxEngine));
        builder.Services.AddSingleton(services => new ComputePoolManager(
            paths.State,
            services.GetRequiredService<ILibraryAnalysisEngine>(),
            gateway,
            services.GetRequiredService<PauseControl>(),
            devices,
            hardwareProbe,
            peerClient,
            time,
            workTracker: workTracker,
            cancellationHub: cancellationHub));
        builder.Services.AddSingleton(_ => new AutostartManager(autostartEnvironment));
        builder.Services.AddSingleton(services => new TrayController(
            services.GetRequiredService<ComputePoolManager>(),
            gateway,
            services.GetRequiredService<AutostartManager>(),
            async ct => (await services.GetRequiredService<DashboardService>().OpenSessionAsync(null, ct)).Url,
            requestQuit: () => services.GetRequiredService<IHostApplicationLifetime>().StopApplication()));
        var startedAt = time.GetUtcNow().UtcDateTime;
        builder.Services.AddSingleton<ISystemTrayAdapter>(_ => trayAdapter ?? SystemTrayFactory.CreateDefault());
        builder.Services.AddSingleton(services => new DashboardService(
            startedAt,
            tracker,
            services.GetRequiredService<NodeBroker>(),
            services.GetRequiredService<PackStore>(),
            services.GetRequiredService<LeaseBroker>(),
            gateway,
            services.GetRequiredService<ComputePoolManager>(),
            services.GetRequiredService<AutostartManager>(),
            services.GetRequiredService<TrayController>(),
            services.GetRequiredService<ISystemTrayAdapter>(),
            services.GetRequiredService<SystemTrayHostedService>(),
            devices,
            time,
            registeredApps: () => AppRecordReader.InstalledApps(paths.Apps)));
        builder.Services.AddHostedService<NetworkGatewayHostedService>();
        builder.Services.AddSingleton<SystemTrayHostedService>();
        builder.Services.AddHostedService(services => services.GetRequiredService<SystemTrayHostedService>());
        builder.Services.AddHostedService<IdleWatcher>();
        builder.Services.AddHostedService<DrainWatcher>();
        builder.Services.AddHostedService<NodeUpdateHostedService>();
        transport.Configure(builder);

        var app = builder.Build();
        var leases = app.Services.GetRequiredService<LeaseBroker>();
        var record = new AppRecordWriter(paths.Apps, Version, Environment.ProcessPath ?? "minnex-node");

        var run = app.Services.GetRequiredService<NodeRun>();
        var drain = app.Services.GetRequiredService<NodeDrain>();

        app.Lifetime.ApplicationStarted.Register(() =>
        {
            var endpoint = transport.Started(app);
            try
            {
                record.WriteRunning(endpoint, startedAt);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Without the record, clients think that Node is stopped and cannot find it,
                // while this process holds the lock. Stop, and exit 1 (Program).
                run.Failed = true;
                app.Logger.LogError("Minnex Node cannot write the app record {Path}: {Message}", record.RecordPath, e.Message);
                app.Lifetime.StopApplication();
                return;
            }
            // The pipe name goes only to the app record (node-api.md, Transport), so the log names the record.
            app.Logger.LogInformation("Minnex Node {Version} listens ({Kind}); the app record {Path} names the endpoint.",
                Version, transport.Kind, record.RecordPath);
        });
        app.Lifetime.ApplicationStopped.Register(() =>
        {
            try
            {
                // After a drain the record belongs to the newer copy. Otherwise it is written only while it names this
                // process, so a Node never marks another one stopped.
                if (!drain.Draining && AppRecordReader.RunningPid(record.RecordPath) is { } pid && pid == Environment.ProcessId)
                    record.WriteStopped();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                app.Logger.LogError("Minnex Node cannot write the app record {Path}: {Message}", record.RecordPath, e.Message);
            }
            finally
            {
                transport.Stopped();
            }
        });

        app.UseExceptionHandler(error => error.Run(context =>
            context.Features.Get<IExceptionHandlerFeature>()?.Error is BadHttpRequestException { StatusCode: 413 }
                ? NodeErrors.Write(context, 413, "too_large", "The body is larger than 1 GiB.")
                : NodeErrors.Write(context, 500, "internal", "Minnex Node failed on this request.")));
        app.Use(async (context, next) =>
        {
            using var hold = workTracker.Track(WorkKind.HttpRequest, out var opId);
            context.Items[WorkAdmissionTracker.OperationIdItemKey] = opId;
            await next();
        });
        transport.UseChecks(app);
        app.Use(async (context, next) =>
        {
            if (drain.RefusingNewWork && !NodeDrain.AllowedWhileDraining(context.Request.Method, context.Request.Path.Value ?? ""))
            {
                await NodeErrors.Write(context, 503, "draining", "This Minnex Node drains: a newer copy takes over.",
                    "Read the app record node.json again and send the request to the Node that it names.");
                return;
            }
            await next();
        });
        app.UseStatusCodePages(async status =>
        {
            var context = status.HttpContext;
            if (context.Response.HasStarted || context.Response.ContentLength > 0) return;
            if (context.Response.StatusCode == StatusCodes.Status404NotFound)
                await NodeErrors.Write(context, 404, "not_found", $"No route {context.Request.Method} {context.Request.Path}.");
            else if (context.Response.StatusCode == StatusCodes.Status405MethodNotAllowed)
                await NodeErrors.Write(context, 405, "method_not_allowed", $"{context.Request.Path} does not take {context.Request.Method}.");
        });
        app.UseWebSockets();

        app.MapGet("/health", () => new Health(drain.RefusingNewWork ? "draining" : "ok", NodePaths.AppId, Version));
        app.MapPost("/v1/drain", (HttpContext ctx) =>
        {
            var callerOpId = ctx.Items.TryGetValue(WorkAdmissionTracker.OperationIdItemKey, out var rawId) && rawId is Guid g
                ? g
                : (Guid?)null;
            var held = drain.Start(callerOpId);
            app.Logger.LogInformation("Minnex Node drains: a newer copy takes over. {Held} held.", held);
            return Results.Json(new DrainResult(true, Environment.ProcessId, Version, held), NodeJson.Options, statusCode: 202);
        });
        var broker = app.Services.GetRequiredService<NodeBroker>();
        var packStore = app.Services.GetRequiredService<PackStore>();
        packStore.UsageProvider ??= () => PackUsageContext.FromFunctions(
            broker.Apps.Functions(),
            AppRecordReader.InstalledApps(paths.Apps));
        var pool = app.Services.GetRequiredService<ComputePoolManager>();
        var autostart = app.Services.GetRequiredService<AutostartManager>();
        var trayController = app.Services.GetRequiredService<TrayController>();
        var resolvedTray = app.Services.GetRequiredService<ISystemTrayAdapter>();
        var dashboard = app.Services.GetRequiredService<DashboardService>();
        var updateService = app.Services.GetRequiredService<NodeUpdateService>();
        gateway.AttachComputePool(pool);
        gateway.AttachPackStore(packStore);
        gateway.AttachUpdateService(updateService);
        app.MapGet("/v1/status", () => BuildStatus(startedAt, broker, devices(), leases, pool, autostart, resolvedTray, gateway.CurrentSettings.TrayEnabled, updateService.CurrentStatus));
        app.MapPost("/v1/ui/open", async (HttpContext ctx) =>
        {
            UiOpenRequest? req = null;
            if (ctx.Request.ContentLength > 0 || ctx.Request.Headers.TransferEncoding.Count > 0)
            {
                try { req = await ctx.Request.ReadFromJsonAsync<UiOpenRequest>(NodeJson.Options, ctx.RequestAborted); }
                catch (JsonException) { return NodeErrors.Result(400, "invalid_json", "Request body must be valid JSON."); }
                catch (InvalidOperationException) { return NodeErrors.Result(400, "invalid_json", "Request body must be JSON (Content-Type: application/json)."); }
            }
            if (req?.Section is { } sec && sec is not ("compute" or "pair" or "engines" or "packs"))
                return NodeErrors.Result(400, "invalid_input", "section must be compute, pair, engines, or packs.");
            var opened = await dashboard.OpenSessionAsync(req?.Section, ctx.RequestAborted);
            return Results.Json(opened, NodeJson.Options);
        });
        LeaseEndpoints.Map(app, leases);
        WorkEndpoints.Map(app, broker, time, pool);
        BackendEndpoints.Map(app, broker);
        OpenAiEndpoints.Map(app, broker, time);
        SessionEndpoints.Map(app, broker);
        PackEndpoints.Map(app, packStore);
        NetworkEndpoints.Map(app, gateway);
        PoolEndpoints.Map(app, pool, autostart, trayController, resolvedTray, app.Services.GetRequiredService<SystemTrayHostedService>(), gateway);
        if (options.Spike) SpikeEndpoints.Map(app);

        return app;
    }

    /// <summary>The outcome of a run: <see cref="Failed"/> when Node stopped because it could not start fully.</summary>
    public sealed class NodeRun
    {
        public bool Failed { get; set; }
    }

    public sealed record Health(string Status, string App, string Version);

    public sealed record DrainResult(bool Draining, int Pid, string Version, int Held);

    sealed record UiOpenRequest(string? Section);

    public sealed record Status(
        string Version,
        DateTime StartedAt,
        IReadOnlyList<NodeDevice> Devices,
        IReadOnlyDictionary<string, LaneCounts> Lanes,
        int Leases,
        int Sessions,
        int Backends,
        SchedulerStatus? Scheduler = null,
        NodeHardwareStatusView? Node = null,
        ComputePoolStatusView? Pool = null,
        NodeControlsView? Controls = null,
        NodeUpdateStatusView? UpdateStatus = null);

    public sealed record LaneCounts(int Running, int Waiting);

    public static readonly string[] Lanes = ["live", "interactive", "background", "idle"];

    /// <summary>
    /// The status of this host: the devices of the runtime, the runs, jobs and leases in each lane, the open sessions,
    /// and the measurements of the scheduler (scheduler note, 3.6).
    /// </summary>
    internal static Status BuildStatus(
        DateTime startedAt,
        NodeBroker broker,
        IReadOnlyList<NodeDevice> devices,
        LeaseBroker leases,
        ComputePoolManager pool,
        AutostartManager autostart,
        ISystemTrayAdapter trayAdapter,
        bool trayEnabled = true,
        NodeUpdateStatusView? updateStatus = null)
    {
        var counts = leases.CountsByLane();
        var work = broker.Scheduler.CountsByLane();
        return new(
            Version,
            startedAt,
            devices,
            Lanes.ToDictionary(lane => lane, lane => new LaneCounts(counts[lane].Running + work[lane].Running + (lane == "live" ? broker.Sessions.Active : 0), counts[lane].Waiting + work[lane].Waiting)),
            Leases: leases.Active,
            Sessions: broker.Sessions.Active,
            Backends: broker.Backends.Count,
            Scheduler: broker.Scheduler.Status(),
            Node: pool.GetLocalHardwareStatus(),
            Pool: pool.GetPoolStatus(),
            Controls: PoolEndpoints.ReadControls(pool, autostart, trayAdapter, trayEnabled),
            UpdateStatus: updateStatus);
    }

    static string ReadVersion()
    {
        var version = typeof(NodeHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
        var plus = version.IndexOf('+');
        return plus < 0 ? version : version[..plus];
    }
}
