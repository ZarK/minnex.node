using System.Net;
using System.Security.Cryptography;
using System.Text;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Packs;
using Minnex.Node.Host.Pool;
using Minnex.Node.Host.Transports;
using Minnex.Node.Host.Tray;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;

namespace Minnex.Node.Host.Dashboard;

public sealed record DashboardOpenResponse(
    string Url,
    string BaseUrl,
    int Port,
    DateTime ExpiresAt,
    bool StartedNode = false);

/// <summary>
/// On-demand loopback-only (<c>127.0.0.1:0</c>) HTTP dashboard server for <c>minnex-node open</c>.
/// Protected by strict Host header checks (421), single-use 60-second <c>/auth?code=...</c> handoff,
/// <c>HttpOnly</c> <c>SameSite=Strict</c> <c>minnex_node_token</c> session cookies (401),
/// <c>Origin</c> checks on mutating requests (403), and a self-only Content-Security-Policy.
/// </summary>
public sealed class DashboardService(
    DateTime hostStartedAt,
    IdleTracker tracker,
    NodeBroker broker,
    PackStore packs,
    LeaseBroker leases,
    NetworkGatewayService gateway,
    ComputePoolManager pool,
    AutostartManager autostart,
    TrayController trayController,
    ISystemTrayAdapter trayAdapter,
    SystemTrayHostedService trayHost,
    Func<IReadOnlyList<NodeDevice>> devices,
    TimeProvider? time = null,
    Func<IReadOnlyList<string>>? registeredApps = null) : IAsyncDisposable
{
    public const string CookieName = "minnex_node_token";
    public static readonly TimeSpan AuthCodeLifetime = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(24);
    const int MaxPendingCodes = 32;
    const int MaxSessions = 32;

    static readonly HashSet<string> AllowedSections = new(StringComparer.Ordinal)
    {
        "overview", "compute", "models", "packs", "computers", "network", "pair", "engines",
    };

    readonly TimeProvider _time = time ?? TimeProvider.System;
    readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    readonly Lock _authGate = new();
    readonly List<PendingAuthCode> _pendingCodes = [];
    readonly List<ActiveSession> _sessions = [];

    WebApplication? _uiApp;
    int? _port;
    bool _disposed;

    sealed record PendingAuthCode(byte[] CodeSha256, DateTime ExpiresAt, string? Section);
    sealed class ActiveSession(byte[] TokenSha256, DateTime ExpiresAt)
    {
        public byte[] TokenSha256 { get; } = TokenSha256;
        public DateTime ExpiresAt { get; set; } = ExpiresAt;
    }

    public bool IsListening => _uiApp is not null;
    public int? ListeningPort => _port;

    public async Task<DashboardOpenResponse> OpenSessionAsync(string? section = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var cleanSection = section is not null && AllowedSections.Contains(section) ? section : null;

        await _lifecycleGate.WaitAsync(ct);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_uiApp is null)
                await StartServerLockedAsync(ct);

            var port = _port!.Value;
            var code = Base64Url(RandomNumberGenerator.GetBytes(32));
            var now = _time.GetUtcNow().UtcDateTime;
            var expires = now + AuthCodeLifetime;

            lock (_authGate)
            {
                PurgeExpiredLocked(now);
                while (_pendingCodes.Count >= MaxPendingCodes)
                    _pendingCodes.RemoveAt(0);
                _pendingCodes.Add(new PendingAuthCode(HashSecret(code), expires, cleanSection));
            }

            var baseUrl = $"http://127.0.0.1:{port}";
            var url = cleanSection is null
                ? $"{baseUrl}/auth?code={Uri.EscapeDataString(code)}"
                : $"{baseUrl}/auth?code={Uri.EscapeDataString(code)}&section={Uri.EscapeDataString(cleanSection)}";
            return new DashboardOpenResponse(url, baseUrl, port, expires);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    async Task StartServerLockedAsync(CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Limits.MaxRequestBodySize = 16 * 1024 * 1024;
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http1);
        });
        builder.Services.ConfigureHttpJsonOptions(json =>
            json.SerializerOptions.DefaultIgnoreCondition = NodeJson.Options.DefaultIgnoreCondition);

        var app = builder.Build();
        try
        {
            ConfigureMiddlewareAndRoutes(app);
            await app.StartAsync(ct);
            var listenAddress = NodeTransports.ListenAddress(app);
            var parsed = new Uri(listenAddress);
            _port = parsed.Port;
            _uiApp = app;
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    void ConfigureMiddlewareAndRoutes(WebApplication app)
    {
        app.UseExceptionHandler(error => error.Run(context =>
            NodeErrors.Write(context, 500, "internal", "Minnex Node failed on this request.")));
        app.Use(async (ctx, next) =>
        {
            using var hold = tracker.Hold();

            // Apply strict security headers to every UI listener response.
            ctx.Response.Headers["Content-Security-Policy"] = DashboardAssets.ContentSecurityPolicy;
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            ctx.Response.Headers["X-Frame-Options"] = "DENY";
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            ctx.Response.Headers["Cache-Control"] = "no-store";

            var localPort = _port ?? ctx.Connection.LocalPort;
            var host = ctx.Request.Host.Value;
            if (!string.Equals(host, $"127.0.0.1:{localPort}", StringComparison.Ordinal)
                && !string.Equals(host, $"localhost:{localPort}", StringComparison.Ordinal))
            {
                await NodeErrors.Write(ctx, 421, "invalid_host",
                    "The Host header must be 127.0.0.1 or localhost with the active dashboard port.");
                return;
            }

            var path = ctx.Request.Path.Value ?? "/";
            var method = ctx.Request.Method;
            if (HttpMethods.IsGet(method) && string.Equals(path, "/auth", StringComparison.Ordinal))
            {
                await HandleAuthHandoffAsync(ctx);
                return;
            }

            if (!AuthenticateCookie(ctx.Request))
            {
                await NodeErrors.Write(ctx, 401, "unauthorized",
                    "Open the dashboard with 'minnex-node open' to start an authenticated session.");
                return;
            }

            if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method))
            {
                var origin = ctx.Request.Headers.Origin.ToString();
                if (string.IsNullOrEmpty(origin)
                    || (!string.Equals(origin, $"http://127.0.0.1:{localPort}", StringComparison.Ordinal)
                        && !string.Equals(origin, $"http://localhost:{localPort}", StringComparison.Ordinal)))
                {
                    await NodeErrors.Write(ctx, 403, "invalid_origin",
                        "Mutating dashboard requests must originate from the local dashboard origin.");
                    return;
                }
            }

            await next();
        });

        app.UseStatusCodePages(async status =>
        {
            var context = status.HttpContext;
            if (context.Response.HasStarted || context.Response.ContentLength > 0) return;
            if (context.Response.StatusCode == StatusCodes.Status404NotFound)
                await NodeErrors.Write(context, 404, "not_found", $"No dashboard route {context.Request.Method} {context.Request.Path}.");
            else if (context.Response.StatusCode == StatusCodes.Status405MethodNotAllowed)
                await NodeErrors.Write(context, 405, "method_not_allowed", $"{context.Request.Path} does not take {context.Request.Method}.");
        });

        app.MapGet("/", () => Results.Content(DashboardAssets.IndexHtml, "text/html; charset=utf-8"));
        app.MapGet("/dashboard.css", () => Results.Content(DashboardAssets.StylesCss, "text/css; charset=utf-8"));
        app.MapGet("/dashboard.js", () => Results.Content(DashboardAssets.ScriptJs, "application/javascript; charset=utf-8"));
        app.MapGet("/minnex-mark.svg", () => Results.Content(DashboardAssets.MarkSvg, "image/svg+xml"));
        app.MapGet("/favicon.svg", () => Results.Content(DashboardAssets.MarkSvg, "image/svg+xml"));

        app.MapGet("/v1/dashboard", () => Results.Json(BuildDashboardSnapshot(), NodeJson.Options));
        app.MapGet("/v1/status", () => Results.Json(ReadHostStatus(), NodeJson.Options));

        PoolEndpoints.Map(app, pool, autostart, trayController, trayAdapter, trayHost, gateway);
        NetworkEndpoints.Map(app, gateway);
        BackendEndpoints.Map(app, broker);
        WorkEndpoints.Map(app, broker, _time, pool);
        PackEndpoints.Map(app, packs);
    }

    async Task HandleAuthHandoffAsync(HttpContext ctx)
    {
        var code = ctx.Request.Query["code"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(code))
        {
            await NodeErrors.Write(ctx, 401, "unauthorized", "A valid one-time dashboard launch code is required.");
            return;
        }

        var codeHash = HashSecret(code.Trim());
        string? section = null;
        string? sessionToken = null;
        lock (_authGate)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            PurgeExpiredLocked(now);
            var matchIndex = -1;
            for (var i = 0; i < _pendingCodes.Count; i++)
            {
                if (CryptographicOperations.FixedTimeEquals(_pendingCodes[i].CodeSha256, codeHash))
                {
                    matchIndex = i;
                    break;
                }
            }

            if (matchIndex >= 0)
            {
                var matched = _pendingCodes[matchIndex];
                _pendingCodes.RemoveAt(matchIndex);
                if (now < matched.ExpiresAt)
                {
                    section = matched.Section;
                    sessionToken = Base64Url(RandomNumberGenerator.GetBytes(32));
                    while (_sessions.Count >= MaxSessions)
                        _sessions.RemoveAt(0);
                    _sessions.Add(new ActiveSession(HashSecret(sessionToken), now + SessionLifetime));
                }
            }
        }

        if (sessionToken is null)
        {
            await NodeErrors.Write(ctx, 401, "unauthorized",
                "Dashboard launch code is invalid, expired, or already used. Run 'minnex-node open' again.");
            return;
        }

        var querySection = ctx.Request.Query["section"].FirstOrDefault();
        var targetSection = querySection is not null && AllowedSections.Contains(querySection)
            ? querySection
            : section;

        ctx.Response.Cookies.Append(CookieName, sessionToken, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Path = "/",
            IsEssential = true,
        });
        ctx.Response.StatusCode = StatusCodes.Status303SeeOther;
        ctx.Response.Headers.Location = targetSection is null ? "/" : $"/#{targetSection}";
    }

    bool AuthenticateCookie(HttpRequest request)
    {
        if (!request.Cookies.TryGetValue(CookieName, out var rawToken) || string.IsNullOrWhiteSpace(rawToken))
            return false;
        var presentedHash = HashSecret(rawToken.Trim());
        lock (_authGate)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            PurgeExpiredLocked(now);
            foreach (var session in _sessions)
            {
                if (CryptographicOperations.FixedTimeEquals(session.TokenSha256, presentedHash))
                {
                    session.ExpiresAt = now + SessionLifetime;
                    return true;
                }
            }
        }
        return false;
    }

    void PurgeExpiredLocked(DateTime now)
    {
        _pendingCodes.RemoveAll(c => now >= c.ExpiresAt);
        _sessions.RemoveAll(s => now >= s.ExpiresAt);
    }

    NodeHost.Status ReadHostStatus() =>
        NodeHost.BuildStatus(hostStartedAt, broker, devices(), leases, pool, autostart, trayAdapter, gateway.CurrentSettings.TrayEnabled);

    object BuildDashboardSnapshot()
    {
        var hostStatus = ReadHostStatus();
        var controls = PoolEndpoints.ReadControls(pool, autostart, trayAdapter, gateway.CurrentSettings.TrayEnabled);
        var netStatus = gateway.GetStatus();
        var activePairing = gateway.GetActivePairingSession();
        var lanIps = HostAddresses.GetReachableAddresses()
            .Select(c => c.FormattedHost)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var functions = broker.Apps.Functions();
        var localApps = registeredApps?.Invoke() ?? [];
        var (packItems, packLocation, prunePlan, packsError) = ReadPacksIsolated(functions, localApps);
        var apps = DashboardViewModels.SummarizeApps(packItems, functions, localApps);
        var installedApps = apps.Where(a => a.Installed).Select(a => a.Id).ToArray();

        return new
        {
            version = NodeHost.Version,
            memoryBytes = DashboardViewModels.ReadTotalMemoryBytes(),
            status = hostStatus,
            controls,
            network = netStatus,
            activePairing,
            lanAddresses = lanIps,
            installedApps,
            apps,
            backends = broker.Backends.List(),
            functions = functions.Select(broker.Resolver.State).ToArray(),
            routes = broker.Settings.Routes.ToJson(),
            packs = packItems,
            packLocation,
            prunePlan,
            packsError,
        };
    }

    /// <summary>Reads the pack store without letting a broken store (bad manifest, I/O fault) fail the whole dashboard snapshot.</summary>
    (IReadOnlyList<DashboardPackView> Items, object? Location, PrunePlan? PrunePlan, string? Error) ReadPacksIsolated(
        IReadOnlyList<RegisteredFunction> functions,
        IReadOnlyCollection<string> localApps)
    {
        IReadOnlyList<DashboardPackView> items = [];
        object? location = null;
        PrunePlan? prunePlan = null;
        string? error = null;
        try { items = DashboardViewModels.EnrichPacks(packs.List(), functions, localApps); }
        catch (Exception e) when (IsPackStoreFault(e)) { error = e.Message; }
        try { location = packs.Location(); }
        catch (Exception e) when (IsPackStoreFault(e)) { error ??= e.Message; }
        try { prunePlan = packs.PlanPrune(PackUsageContext.FromFunctions(functions, localApps)); }
        catch (Exception e) when (IsPackStoreFault(e)) { error ??= e.Message; }
        return (items, location, prunePlan, error);
    }

    internal static bool IsPackStoreFault(Exception e) =>
        e is PackException or IOException or UnauthorizedAccessException or System.Text.Json.JsonException
            or InvalidOperationException or ArgumentException or NodeFailure;

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        await _lifecycleGate.WaitAsync();
        try
        {
            if (_disposed) return;
            _disposed = true;
            if (_uiApp is { } app)
            {
                _uiApp = null;
                _port = null;
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }
        finally
        {
            _lifecycleGate.Release();
            _lifecycleGate.Dispose();
        }
    }

    static byte[] HashSecret(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
