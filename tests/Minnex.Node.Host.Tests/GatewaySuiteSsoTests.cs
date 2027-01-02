using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Pool;
using Minnex.Node.Host.Transports;
using Tjalve.Minnex.Storage.Security;

namespace Minnex.Node.Host.Tests;

/// <summary>
/// Zero-trust gateway cookie scoping, explicit suite-grant SSO, upstream Set-Cookie preservation,
/// legacy ?code= 303 stripping, /pair redirect authorization, and strict /node/* + Cookie-stripping security invariants.
/// </summary>
public class GatewaySuiteSsoTests
{
    sealed class ScratchHost : IAsyncDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("mxn-sso-").FullName;
        public NodePaths Paths { get; }

        public ScratchHost()
        {
            Paths = new NodePaths(
                Data: Path.Combine(Root, "data"),
                Cache: Path.Combine(Root, "cache"),
                Logs: Path.Combine(Root, "logs"),
                State: Path.Combine(Root, "state"),
                Apps: Path.Combine(Root, "apps"));
            Paths.EnsureCreated();
        }

        public ValueTask DisposeAsync()
        {
            try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return ValueTask.CompletedTask;
        }
    }

    sealed class NoTailscaleProvider : ITailscaleCertProvider
    {
        public static readonly NoTailscaleProvider Instance = new();
        public (string DnsName, string CertPemPath, string KeyPemPath)? TryAcquireCertificate(string tlsDir) => null;
    }

    sealed class StubAnalysisEngine : ILibraryAnalysisEngine
    {
        public IReadOnlyList<ModelUsed> ModelsForStages(IReadOnlyList<string> stages) => [];

        public Task<LibraryAnalyzeResponse> AnalyzeAsync(LibraryAnalyzeRequest request, string nodeId, CancellationToken ct) =>
            Task.FromResult(new LibraryAnalyzeResponse([], [], nodeId, "stub-device"));
    }

    sealed class FakeUpstreamApp : IAsyncDisposable
    {
        readonly WebApplication _app;
        public string AppId { get; }
        public string Url { get; }
        public string Token { get; }
        public string TokenFile { get; }
        public int RequestCount { get; private set; }
        public bool? LastHadCookieHeader { get; private set; }
        public string? LastCookieHeader { get; private set; }
        public string? LastAuthorization { get; private set; }
        public string? LastForwardedPrefix { get; private set; }
        public string? LastGatewayDevice { get; private set; }
        public string? LastGatewayGrantMode { get; private set; }

        FakeUpstreamApp(WebApplication app, string appId, string url, string token, string tokenFile)
        {
            _app = app;
            AppId = appId;
            Url = url;
            Token = token;
            TokenFile = tokenFile;
        }

        public static async Task<FakeUpstreamApp> StartAsync(
            ScratchHost scratch,
            string appId,
            string[]? upstreamSetCookies = null,
            bool registerAppRecord = true)
        {
            var token = $"{appId}-launch-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
            var tokenFile = Path.Combine(scratch.Paths.State, $"{appId}.token");
            await File.WriteAllTextAsync(tokenFile, token);

            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            FakeUpstreamApp? holder = null;

            app.MapGet("/", (HttpContext ctx) =>
            {
                holder!.RequestCount++;
                holder.LastHadCookieHeader = ctx.Request.Headers.ContainsKey("Cookie");
                holder.LastCookieHeader = ctx.Request.Headers.Cookie.ToString();
                holder.LastAuthorization = ctx.Request.Headers.Authorization.ToString();
                holder.LastForwardedPrefix = ctx.Request.Headers["X-Forwarded-Prefix"].ToString();
                holder.LastGatewayDevice = ctx.Request.Headers["X-Minnex-Gateway-Device"].ToString();
                holder.LastGatewayGrantMode = ctx.Request.Headers["X-Minnex-Gateway-Grant-Mode"].ToString();
                if (upstreamSetCookies is not null)
                {
                    foreach (var cookie in upstreamSetCookies)
                        ctx.Response.Headers.Append("Set-Cookie", cookie);
                }
                return Results.Json(new { ok = true, app = appId, prefix = holder.LastForwardedPrefix });
            });

            await app.StartAsync();
            var url = NodeTransports.ListenAddress(app);
            holder = new FakeUpstreamApp(app, appId, url, token, tokenFile);

            if (registerAppRecord)
                holder.Register(scratch.Paths.Apps);

            return holder;
        }

        public void Register(string appsDir)
        {
            var record = new JsonObject
            {
                ["format"] = "minnex.app/1",
                ["app"] = AppId,
                ["name"] = $"Minnex {AppId}",
                ["kind"] = "app",
                ["version"] = "1.0.0",
                ["executable"] = Path.Combine(Path.GetDirectoryName(TokenFile)!, $"minnex-{AppId}"),
                ["running"] = new JsonObject
                {
                    ["pid"] = Environment.ProcessId,
                    ["startedAt"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    ["url"] = Url,
                    ["tokenFile"] = TokenFile,
                },
            };
            File.WriteAllText(Path.Combine(appsDir, $"{AppId}.json"), record.ToJsonString());
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    static HttpClient CreateRawClient(bool allowAutoRedirect = false) =>
        new(new HttpClientHandler
        {
            UseCookies = false,
            AllowAutoRedirect = allowAutoRedirect,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        });

    static HttpClient CreateBrowserClient(CookieContainer cookies, bool allowAutoRedirect = false) =>
        new(new HttpClientHandler
        {
            CookieContainer = cookies,
            UseCookies = true,
            AllowAutoRedirect = allowAutoRedirect,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        });

    static string ExtractCookieValue(string setCookieHeader)
    {
        var firstSegment = setCookieHeader.Split(';', 2)[0];
        var eq = firstSegment.IndexOf('=');
        Assert.True(eq > 0, $"Invalid Set-Cookie header: {setCookieHeader}");
        return firstSegment[(eq + 1)..];
    }

    static async Task<NetworkGatewayService> StartGatewayAsync(
        ScratchHost scratch,
        string[]? sharedApps = null,
        bool remoteCompute = false)
    {
        var settings = NodeSettings.Load(scratch.Paths.Data);
        var shares = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal);
        foreach (var app in sharedApps ?? ["photos", "study"])
            shares[app] = new ShareAppEntry(Enabled: true, App: app, LibraryId: null, AllowEdits: false, ShareGeneration: 1);

        settings.SecurityPolicy = settings.SecurityPolicy with
        {
            Capabilities = settings.SecurityPolicy.Capabilities with
            {
                AcceptCompute = settings.SecurityPolicy.Capabilities.AcceptCompute with { Enabled = remoteCompute },
                ShareApps = shares,
            },
            Transport = settings.SecurityPolicy.Transport with { BindAddress = "127.0.0.1" },
        };
        settings.Save(scratch.Paths.Data);
        var gateway = new NetworkGatewayService(
            scratch.Paths,
            settings,
            mdnsPacketSink: _ => { },
            tailscale: NoTailscaleProvider.Instance,
            defaultComputerName: () => "Home Server");
        await gateway.StartIfEnabledAsync();
        return gateway;
    }

    [Fact]
    public async Task Single_app_invite_issues_only_app_cookie_and_explicit_suite_invite_issues_minnex_gw()
    {
        await using var scratch = new ScratchHost();
        await using var photos = await FakeUpstreamApp.StartAsync(scratch, "photos", registerAppRecord: true);
        await using var study = await FakeUpstreamApp.StartAsync(scratch, "study", registerAppRecord: true);
        await using var gateway = await StartGatewayAsync(scratch, sharedApps: ["photos", "study"]);

        var httpsBase = $"https://127.0.0.1:{gateway.ListeningPort}";
        using var raw = CreateRawClient();

        // 1. Single-app invite (photos only) emits ONLY minnex_photos_gw (Path=/photos/; Secure; HttpOnly; SameSite=Lax) and NEVER minnex_gw.
        var photosInvite = await gateway.OpenPairingWindowAsync(
            TimeSpan.FromMinutes(5),
            approvedGrants: [new ApprovedGrantTemplate(GrantTypes.AppView, Target: AppGrantTarget.ForApp("photos"))],
            landingApp: "photos");

        var singleJar = new CookieContainer();
        using var singleBrowser = CreateBrowserClient(singleJar);
        using (var redeemReq = new HttpRequestMessage(HttpMethod.Post, $"{httpsBase}/pair/redeem")
        {
            Content = JsonContent.Create(new { code = photosInvite.Code, inviteId = photosInvite.InviteId, label = "Phone", deviceKind = "mobile-browser", app = "photos" }),
        })
        {
            redeemReq.Headers.Add("Origin", httpsBase);
            using var redeemResp = await singleBrowser.SendAsync(redeemReq);
            Assert.Equal(HttpStatusCode.OK, redeemResp.StatusCode);

            var setCookies = redeemResp.Headers.GetValues("Set-Cookie").ToArray();
            var photosCookie = Assert.Single(setCookies, s => s.StartsWith("minnex_photos_gw=", StringComparison.Ordinal));
            Assert.Contains("path=/photos/", photosCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", photosCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("; secure", photosCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=lax", photosCookie, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(setCookies, s => s.StartsWith("minnex_gw=", StringComparison.Ordinal));
        }

        // Single-app device succeeds on /photos/ and NEVER receives silent promotion to minnex_gw.
        using (var photosResp = await singleBrowser.GetAsync($"{httpsBase}/photos/"))
        {
            Assert.Equal(HttpStatusCode.OK, photosResp.StatusCode);
            Assert.False(photosResp.Headers.TryGetValues("Set-Cookie", out _));
        }

        // Single-app device cannot access /study/ (no cookie sent, or even if token copied as suite cookie -> 403 grant_missing).
        using (var studyResp = await singleBrowser.GetAsync($"{httpsBase}/study/"))
            Assert.Equal(HttpStatusCode.Unauthorized, studyResp.StatusCode);

        // 2. Explicit suite invite (includeFutureApps: true) emits BOTH minnex_photos_gw and Path=/ minnex_gw.
        var suiteInvite = await gateway.OpenPairingWindowAsync(
            TimeSpan.FromMinutes(5),
            approvedGrants: [ApprovedGrantTemplate.SuiteView(includeFutureApps: true, grantedAppsSnapshot: ["photos"])],
            landingApp: "photos");

        var suiteJar = new CookieContainer();
        using var suiteBrowser = CreateBrowserClient(suiteJar);
        string sharedToken;
        using (var redeemReq = new HttpRequestMessage(HttpMethod.Post, $"{httpsBase}/pair/redeem")
        {
            Content = JsonContent.Create(new { code = suiteInvite.Code, inviteId = suiteInvite.InviteId, label = "Tablet", deviceKind = "mobile-browser", app = "photos" }),
        })
        {
            redeemReq.Headers.Add("Origin", httpsBase);
            using var redeemResp = await suiteBrowser.SendAsync(redeemReq);
            Assert.Equal(HttpStatusCode.OK, redeemResp.StatusCode);

            var setCookies = redeemResp.Headers.GetValues("Set-Cookie").ToArray();
            Assert.Single(setCookies, s => s.StartsWith("minnex_photos_gw=", StringComparison.Ordinal));
            var sharedCookie = Assert.Single(setCookies, s => s.StartsWith("minnex_gw=", StringComparison.Ordinal));
            Assert.Contains("path=/;", sharedCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", sharedCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("; secure", sharedCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=lax", sharedCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("max-age=34560000", sharedCookie, StringComparison.OrdinalIgnoreCase);
            sharedToken = ExtractCookieValue(sharedCookie);
        }

        // Suite-granted browser accesses /study/ cleanly.
        using (var browserStudyResp = await suiteBrowser.GetAsync($"{httpsBase}/study/"))
        {
            Assert.Equal(HttpStatusCode.OK, browserStudyResp.StatusCode);
            var body = await browserStudyResp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("study", (string?)body?["app"]);
            Assert.Equal("/study", (string?)body?["prefix"]);
        }

        // Raw client carrying ONLY minnex_gw succeeds on /study/.
        using (var rawStudyReq = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/study/"))
        {
            rawStudyReq.Headers.Add("Cookie", $"minnex_gw={sharedToken}");
            using var rawStudyResp = await raw.SendAsync(rawStudyReq);
            Assert.Equal(HttpStatusCode.OK, rawStudyResp.StatusCode);
        }
    }

    [Fact]
    public async Task App_cookie_never_silently_promotes_to_minnex_gw_and_preserves_upstream_set_cookie()
    {
        await using var scratch = new ScratchHost();
        await using var photos = await FakeUpstreamApp.StartAsync(
            scratch,
            "photos",
            upstreamSetCookies:
            [
                "photos_theme=warm; Path=/photos/; SameSite=Lax",
                "photos_grid=compact; Path=/photos/",
            ]);
        await using var study = await FakeUpstreamApp.StartAsync(scratch, "study");
        await using var gateway = await StartGatewayAsync(scratch, sharedApps: ["photos", "study"]);

        var (_, photosOnlyToken) = gateway.StateStore.AddDevice(
            "Phone",
            "mobile-browser",
            approvedGrants: [ApprovedGrantTemplate.AppView("photos")]);
        var httpsBase = $"https://127.0.0.1:{gateway.ListeningPort}";

        using var raw = CreateRawClient();

        // 1. Single-app device visiting /photos/ preserves upstream Set-Cookie headers and NEVER emits minnex_gw!
        using (var photosReq = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/photos/"))
        {
            photosReq.Headers.Add("Cookie", $"minnex_photos_gw={photosOnlyToken}");
            using var photosResp = await raw.SendAsync(photosReq);
            Assert.Equal(HttpStatusCode.OK, photosResp.StatusCode);

            var setCookies = photosResp.Headers.GetValues("Set-Cookie").ToArray();
            Assert.DoesNotContain(setCookies, s => s.StartsWith("minnex_gw=", StringComparison.Ordinal));
            Assert.Contains(setCookies, s => s.StartsWith("photos_theme=warm", StringComparison.Ordinal));
            Assert.Contains(setCookies, s => s.StartsWith("photos_grid=compact", StringComparison.Ordinal));
        }

        // 2. Presenting the same token in a forged minnex_gw cookie on /study/ is rejected with 403 grant_missing.
        using (var studyReq = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/study/"))
        {
            studyReq.Headers.Add("Cookie", $"minnex_gw={photosOnlyToken}");
            using var studyResp = await raw.SendAsync(studyReq);
            Assert.Equal(HttpStatusCode.Forbidden, studyResp.StatusCode);
            var errCode = (string?)JsonNode.Parse(await studyResp.Content.ReadAsStringAsync())!["error"]?["code"];
            Assert.Equal("grant_missing", errCode);
        }
    }

    [Fact]
    public async Task Get_pair_strips_legacy_code_query_via_303_and_sets_no_store_headers()
    {
        await using var scratch = new ScratchHost();
        await using var photos = await FakeUpstreamApp.StartAsync(scratch, "photos");
        await using var study = await FakeUpstreamApp.StartAsync(scratch, "study");
        await using var gateway = await StartGatewayAsync(scratch, sharedApps: ["photos", "study"]);

        var (device, token) = gateway.StateStore.AddDevice(
            "Paired Browser",
            "browser",
            approvedGrants: [ApprovedGrantTemplate.SuiteView(includeFutureApps: false, grantedAppsSnapshot: ["photos", "study"])]);
        var httpsBase = $"https://127.0.0.1:{gateway.ListeningPort}";

        using var raw = CreateRawClient(allowAutoRedirect: false);

        // 1. GET /pair?app=study with authorized suite cookie redirects 302 to /study/ with no-store & no-referrer headers.
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/pair?app=study"))
        {
            req.Headers.Add("Cookie", $"minnex_gw={token}");
            using var resp = await raw.SendAsync(req);
            Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
            Assert.Equal("/study/", resp.Headers.Location?.ToString());
            Assert.Equal("no-store", resp.Headers.CacheControl?.ToString());
            Assert.Equal("no-referrer", resp.Headers.GetValues("Referrer-Policy").Single());
        }

        // 2. Legacy GET /pair?code=ABCD-EFGH and /pair?app=study&code=ABCD-EFGH NEVER prefill or redeem; they strip code via 303 See Other!
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/pair?app=study&code=ABCD-EFGH"))
        {
            using var resp = await raw.SendAsync(req);
            Assert.Equal(HttpStatusCode.SeeOther, resp.StatusCode);
            Assert.Equal("/pair?app=study", resp.Headers.Location?.ToString());
            Assert.DoesNotContain("ABCD-EFGH", resp.Headers.Location?.ToString() ?? "", StringComparison.Ordinal);
            Assert.Equal("no-store", resp.Headers.CacheControl?.ToString());
            Assert.Equal("no-referrer", resp.Headers.GetValues("Referrer-Policy").Single());
        }

        // 3. Clean GET /pair?app=study without auth renders pairing HTML with JS fragment extraction + replaceState scrub.
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/pair?app=study"))
        {
            using var resp = await raw.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var html = await resp.Content.ReadAsStringAsync();
            Assert.Contains("id=\"pair-form\"", html, StringComparison.Ordinal);
            Assert.Contains("window.location.hash", html, StringComparison.Ordinal);
            Assert.Contains("history.replaceState", html, StringComparison.Ordinal);
        }

        // 4. Revoked cookie does NOT redirect (prevents redirect loop) and renders the pairing page.
        Assert.True(gateway.RevokeDevice(device.Id));
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/pair?app=study"))
        {
            req.Headers.Add("Cookie", $"minnex_gw={token}");
            using var resp = await raw.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Contains("id=\"pair-form\"", await resp.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Security_cookies_never_authenticate_node_routes_and_proxy_strips_all_cookies_upstream()
    {
        await using var scratch = new ScratchHost();
        await using var photos = await FakeUpstreamApp.StartAsync(scratch, "photos");
        await using var study = await FakeUpstreamApp.StartAsync(scratch, "study");
        await using var gateway = await StartGatewayAsync(scratch, sharedApps: ["photos", "study"], remoteCompute: true);

        var pause = new PauseControl();
        using var pool = new ComputePoolManager(
            scratch.Paths.State,
            new StubAnalysisEngine(),
            gateway,
            pause,
            () => []);
        gateway.AttachComputePool(pool);

        var (device, token) = gateway.StateStore.AddDevice(
            "Gaming Desktop",
            DeviceKinds.Desktop,
            approvedGrants:
            [
                ApprovedGrantTemplate.SuiteView(includeFutureApps: false, grantedAppsSnapshot: ["photos", "study"]),
                ApprovedGrantTemplate.ComputeSubmit(ScopeAllowList.Of(["photos"]), ScopeAllowList.Of([DataCategories.MediaVision])),
            ]);
        var httpsBase = $"https://127.0.0.1:{gateway.ListeningPort}";

        using var raw = CreateRawClient(allowAutoRedirect: false);

        // 1. Bearer token with compute:submit authenticates /node/v1/status with 200 OK.
        using (var bearerStatus = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/node/v1/status"))
        {
            bearerStatus.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var resp = await raw.SendAsync(bearerStatus);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        // 2. HTTPS /node/v1/status and /node/health MUST reject minnex_gw cookie with 401 Unauthorized.
        foreach (var nodePath in new[] { "/node/v1/status", "/node/health" })
        {
            using var cookieNodeReq = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}{nodePath}");
            cookieNodeReq.Headers.Add("Cookie", $"minnex_gw={token}");
            using var resp = await raw.SendAsync(cookieNodeReq);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            var errCode = (string?)JsonNode.Parse(await resp.Content.ReadAsStringAsync())!["error"]?["code"];
            Assert.Equal("unauthorized", errCode);
        }

        // 3. POST /pair/session for app="node" MUST be rejected with 403 device_scope_forbidden (never minting cookies for /node/*).
        using (var nodeSessionReq = new HttpRequestMessage(HttpMethod.Post, $"{httpsBase}/pair/session")
        {
            Content = JsonContent.Create(new { app = "node" }),
        })
        {
            nodeSessionReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            nodeSessionReq.Headers.Add("Origin", httpsBase);
            using var resp = await raw.SendAsync(nodeSessionReq);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            var errCode = (string?)JsonNode.Parse(await resp.Content.ReadAsStringAsync())!["error"]?["code"];
            Assert.Equal("device_scope_forbidden", errCode);
        }

        // 4. POST /pair/session for app="photos" on suite-granted device emits both minnex_photos_gw and minnex_gw.
        using (var photosSessionReq = new HttpRequestMessage(HttpMethod.Post, $"{httpsBase}/pair/session")
        {
            Content = JsonContent.Create(new { app = "photos" }),
        })
        {
            photosSessionReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            photosSessionReq.Headers.Add("Origin", httpsBase);
            using var resp = await raw.SendAsync(photosSessionReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var setCookies = resp.Headers.GetValues("Set-Cookie").ToArray();
            Assert.Single(setCookies, s => s.StartsWith("minnex_photos_gw=", StringComparison.Ordinal));
            var sharedCookie = Assert.Single(setCookies, s => s.StartsWith("minnex_gw=", StringComparison.Ordinal));
            Assert.Contains("path=/;", sharedCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("; secure", sharedCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", sharedCookie, StringComparison.OrdinalIgnoreCase);
        }

        // 5. GatewayProxy strips 100% of Cookie headers and client-supplied X-Minnex-* headers, and injects verified headers.
        using (var studyReq = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/study/"))
        {
            studyReq.Headers.Add("Cookie", $"minnex_gw={token}; minnex_photos_gw={token}; custom_cookie=secret");
            studyReq.Headers.Add("X-Minnex-Gateway-Device", "spoofed-device");
            studyReq.Headers.Add("X-Minnex-Gateway-Grant-Mode", "edit");
            using var resp = await raw.SendAsync(studyReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal(1, study.RequestCount);
            Assert.False(study.LastHadCookieHeader);
            Assert.Equal("", study.LastCookieHeader);
            Assert.Equal($"Bearer {study.Token}", study.LastAuthorization);
            Assert.DoesNotContain(token, study.LastAuthorization!, StringComparison.Ordinal);
            Assert.Equal(device.Id, study.LastGatewayDevice);
            Assert.Equal("view", study.LastGatewayGrantMode);
        }

        // 6. Device revocation immediately invalidates minnex_gw on interactive apps.
        Assert.True(gateway.RevokeDevice(device.Id));
        using (var revokedReq = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/study/"))
        {
            revokedReq.Headers.Add("Cookie", $"minnex_gw={token}");
            using var resp = await raw.SendAsync(revokedReq);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }
    }
}
