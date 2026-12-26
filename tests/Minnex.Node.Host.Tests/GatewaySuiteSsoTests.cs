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

namespace Minnex.Node.Host.Tests;

/// <summary>
/// Regression tests for suite-wide gateway SSO cookies (minnex_gw / minnex_gw_http),
/// zero-re-pairing auto-upgrade for legacy paired devices, upstream Set-Cookie preservation,
/// /pair redirect when already authenticated, and strict /node/* + Cookie-stripping security invariants.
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

    static async Task<NetworkGatewayService> StartGatewayAsync(ScratchHost scratch, bool remoteCompute = false)
    {
        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.Network = new NetworkSettings(Enabled: true, BindAddress: "127.0.0.1", RemoteCompute: remoteCompute);
        settings.Save(scratch.Paths.Data);
        var gateway = new NetworkGatewayService(
            scratch.Paths,
            settings,
            mdnsPacketSink: _ => { },
            tailscale: NoTailscaleProvider.Instance,
            defaultComputerName: () => "SSO Test Host");
        await gateway.StartIfEnabledAsync();
        return gateway;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pair_redeem_issues_suite_sso_cookie_that_authenticates_app_registered_later(bool useHttps)
    {
        await using var scratch = new ScratchHost();
        await using var photos = await FakeUpstreamApp.StartAsync(scratch, "photos", registerAppRecord: true);
        // Start study's upstream server now, but DO NOT register study.json until after pairing completes.
        await using var study = await FakeUpstreamApp.StartAsync(scratch, "study", registerAppRecord: false);
        await using var gateway = await StartGatewayAsync(scratch);

        var session = await gateway.OpenPairingWindowAsync(TimeSpan.FromMinutes(5));
        var baseUrl = useHttps
            ? $"https://127.0.0.1:{gateway.ListeningPort}"
            : $"http://127.0.0.1:{gateway.ListeningHttpPort}";
        var oppositeBaseUrl = useHttps
            ? $"http://127.0.0.1:{gateway.ListeningHttpPort}"
            : $"https://127.0.0.1:{gateway.ListeningPort}";

        var expectedSharedCookieName = NetworkGatewayService.GatewayCookieName(useHttps);
        var expectedPhotosCookieName = NetworkGatewayService.AppCookieName("photos", useHttps);

        var jar = new CookieContainer();
        using var browser = CreateBrowserClient(jar);
        using var raw = CreateRawClient();

        // 1. Pair when only photos.json exists -> emits BOTH minnex_photos_gw[_http] and Path=/ minnex_gw[_http].
        string sharedToken;
        using (var redeemReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/pair/redeem")
        {
            Content = JsonContent.Create(new { code = session.Code, label = "iPhone Safari", deviceKind = "mobile-browser", app = "photos" }),
        })
        {
            redeemReq.Headers.Add("Origin", baseUrl);
            using var redeemResp = await browser.SendAsync(redeemReq);
            Assert.Equal(HttpStatusCode.OK, redeemResp.StatusCode);

            var setCookies = redeemResp.Headers.GetValues("Set-Cookie").ToArray();
            var photosCookie = Assert.Single(setCookies, s => s.StartsWith($"{expectedPhotosCookieName}=", StringComparison.Ordinal));
            Assert.Contains("path=/photos/", photosCookie, StringComparison.OrdinalIgnoreCase);

            var sharedCookie = Assert.Single(setCookies, s => s.StartsWith($"{expectedSharedCookieName}=", StringComparison.Ordinal));
            Assert.Contains("path=/;", sharedCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", sharedCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=lax", sharedCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("max-age=34560000", sharedCookie, StringComparison.OrdinalIgnoreCase);
            if (useHttps)
                Assert.Contains("; secure", sharedCookie, StringComparison.OrdinalIgnoreCase);
            else
                Assert.DoesNotContain("; secure", sharedCookie, StringComparison.OrdinalIgnoreCase);

            Assert.DoesNotContain(setCookies, s => s.StartsWith("minnex_study_gw", StringComparison.Ordinal));
            sharedToken = ExtractCookieValue(sharedCookie);
        }

        // 2. Register study.json AFTER pairing!
        study.Register(scratch.Paths.Apps);

        // 3. Browser jar navigates to /study/ seamlessly without re-pairing.
        using (var browserStudyResp = await browser.GetAsync($"{baseUrl}/study/"))
        {
            Assert.Equal(HttpStatusCode.OK, browserStudyResp.StatusCode);
            var body = await browserStudyResp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("study", (string?)body?["app"]);
            Assert.Equal("/study", (string?)body?["prefix"]);
        }

        // 4. Raw client carrying ONLY the Path=/ shared cookie succeeds with 200 on /study/.
        using (var rawStudyReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/study/"))
        {
            rawStudyReq.Headers.Add("Cookie", $"{expectedSharedCookieName}={sharedToken}");
            using var rawStudyResp = await raw.SendAsync(rawStudyReq);
            Assert.Equal(HttpStatusCode.OK, rawStudyResp.StatusCode);
        }

        // 5. Cross-scheme isolation: the shared cookie from HTTPS is rejected on HTTP (and vice versa).
        using (var crossSchemeReq = new HttpRequestMessage(HttpMethod.Get, $"{oppositeBaseUrl}/study/"))
        {
            crossSchemeReq.Headers.Add("Cookie", $"{expectedSharedCookieName}={sharedToken}");
            using var crossSchemeResp = await raw.SendAsync(crossSchemeReq);
            Assert.Equal(HttpStatusCode.Unauthorized, crossSchemeResp.StatusCode);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Legacy_app_cookie_auto_upgrades_to_suite_sso_while_preserving_upstream_set_cookie(bool useHttps)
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
        await using var gateway = await StartGatewayAsync(scratch);

        var (_, legacyToken) = gateway.StateStore.AddDevice("Legacy iPhone", "mobile-browser");
        var baseUrl = useHttps
            ? $"https://127.0.0.1:{gateway.ListeningPort}"
            : $"http://127.0.0.1:{gateway.ListeningHttpPort}";
        var photosCookieName = NetworkGatewayService.AppCookieName("photos", useHttps);
        var sharedCookieName = NetworkGatewayService.GatewayCookieName(useHttps);

        using var raw = CreateRawClient();

        // 1. Legacy device carrying ONLY minnex_photos_gw[_http] visits /photos/ (where upstream also emits two Set-Cookie headers).
        string upgradedToken;
        using (var photosReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/photos/"))
        {
            photosReq.Headers.Add("Cookie", $"{photosCookieName}={legacyToken}");
            using var photosResp = await raw.SendAsync(photosReq);
            Assert.Equal(HttpStatusCode.OK, photosResp.StatusCode);

            var setCookies = photosResp.Headers.GetValues("Set-Cookie").ToArray();
            var sharedCookie = Assert.Single(setCookies, s => s.StartsWith($"{sharedCookieName}=", StringComparison.Ordinal));
            Assert.Contains("path=/;", sharedCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("httponly", sharedCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("samesite=lax", sharedCookie, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("max-age=34560000", sharedCookie, StringComparison.OrdinalIgnoreCase);
            if (useHttps)
                Assert.Contains("; secure", sharedCookie, StringComparison.OrdinalIgnoreCase);
            else
                Assert.DoesNotContain("; secure", sharedCookie, StringComparison.OrdinalIgnoreCase);

            // Both upstream Set-Cookie headers MUST be preserved alongside the gateway's auto-upgraded cookie!
            Assert.Contains(setCookies, s => s.StartsWith("photos_theme=warm", StringComparison.Ordinal));
            Assert.Contains(setCookies, s => s.StartsWith("photos_grid=compact", StringComparison.Ordinal));

            upgradedToken = ExtractCookieValue(sharedCookie);
            Assert.Equal(legacyToken, upgradedToken);
        }

        // 2. Subsequent /study/ request using ONLY the auto-upgraded shared cookie succeeds with 200!
        using (var studyReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/study/"))
        {
            studyReq.Headers.Add("Cookie", $"{sharedCookieName}={upgradedToken}");
            using var studyResp = await raw.SendAsync(studyReq);
            Assert.Equal(HttpStatusCode.OK, studyResp.StatusCode);
            var body = await studyResp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("study", (string?)body?["app"]);
        }

        // 3. Once already upgraded (request carries matching appCookie + sharedCookie), /photos/ does NOT re-emit minnex_gw[_http].
        using (var repeatReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/photos/"))
        {
            repeatReq.Headers.Add("Cookie", $"{photosCookieName}={legacyToken}; {sharedCookieName}={upgradedToken}");
            using var repeatResp = await raw.SendAsync(repeatReq);
            Assert.Equal(HttpStatusCode.OK, repeatResp.StatusCode);
            var setCookies = repeatResp.Headers.GetValues("Set-Cookie").ToArray();
            Assert.DoesNotContain(setCookies, s => s.StartsWith($"{sharedCookieName}=", StringComparison.Ordinal));
            Assert.Contains(setCookies, s => s.StartsWith("photos_theme=warm", StringComparison.Ordinal));
        }

        // 4. Bearer-authenticated request carrying a legacy appCookie does NOT emit an auto-upgrade cookie.
        using (var bearerReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/photos/"))
        {
            bearerReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", legacyToken);
            bearerReq.Headers.Add("Cookie", $"{photosCookieName}={legacyToken}");
            using var bearerResp = await raw.SendAsync(bearerReq);
            Assert.Equal(HttpStatusCode.OK, bearerResp.StatusCode);
            var setCookies = bearerResp.Headers.GetValues("Set-Cookie").ToArray();
            Assert.DoesNotContain(setCookies, s => s.StartsWith($"{sharedCookieName}=", StringComparison.Ordinal));
        }

        // 5. Stale/revoked appCookie + valid sharedCookie still authenticates via sharedCookie without overwriting it.
        var (_, freshToken) = gateway.StateStore.AddDevice("Re-paired iPhone", "mobile-browser");
        using (var staleReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/photos/"))
        {
            staleReq.Headers.Add("Cookie", $"{photosCookieName}=revoked-old-token; {sharedCookieName}={freshToken}");
            using var staleResp = await raw.SendAsync(staleReq);
            Assert.Equal(HttpStatusCode.OK, staleResp.StatusCode);
            var setCookies = staleResp.Headers.GetValues("Set-Cookie").ToArray();
            Assert.DoesNotContain(setCookies, s => s.StartsWith($"{sharedCookieName}=", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Get_pair_redirects_when_authenticated_without_code_and_renders_page_when_code_present_or_unauthenticated(bool useHttps)
    {
        await using var scratch = new ScratchHost();
        await using var photos = await FakeUpstreamApp.StartAsync(scratch, "photos");
        await using var gateway = await StartGatewayAsync(scratch);

        var (device, token) = gateway.StateStore.AddDevice("Paired Browser", "browser");
        var baseUrl = useHttps
            ? $"https://127.0.0.1:{gateway.ListeningPort}"
            : $"http://127.0.0.1:{gateway.ListeningHttpPort}";
        var sharedCookieName = NetworkGatewayService.GatewayCookieName(useHttps);
        var wrongSchemeCookieName = NetworkGatewayService.GatewayCookieName(!useHttps);

        using var raw = CreateRawClient(allowAutoRedirect: false);

        // 1. GET /pair?app=study with valid minnex_gw[_http] redirects 302 to /study/.
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/pair?app=study"))
        {
            req.Headers.Add("Cookie", $"{sharedCookieName}={token}");
            using var resp = await raw.SendAsync(req);
            Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
            Assert.Equal("/study/", resp.Headers.Location?.ToString());
        }

        // 2. GET /pair?app=home with valid minnex_gw[_http] redirects 302 to /.
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/pair?app=home"))
        {
            req.Headers.Add("Cookie", $"{sharedCookieName}={token}");
            using var resp = await raw.SendAsync(req);
            Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
            Assert.Equal("/", resp.Headers.Location?.ToString());
        }

        // 3. GET /pair?code=ABCD-EFGH (and /pair?app=study&code=ABCD-EFGH) still renders pairing HTML even with valid cookie!
        foreach (var path in new[] { "/pair?code=ABCD-EFGH", "/pair?app=study&code=ABCD-EFGH" })
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{path}");
            req.Headers.Add("Cookie", $"{sharedCookieName}={token}");
            using var resp = await raw.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var html = await resp.Content.ReadAsStringAsync();
            Assert.Contains("id=\"pair-form\"", html, StringComparison.Ordinal);
            Assert.Contains("ABCD-EFGH", html, StringComparison.Ordinal);
        }

        // 4. Wrong-scheme shared cookie does NOT trigger redirect on /pair?app=study.
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/pair?app=study"))
        {
            req.Headers.Add("Cookie", $"{wrongSchemeCookieName}={token}");
            using var resp = await raw.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Contains("id=\"pair-form\"", await resp.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        // 5. Revoked shared cookie does NOT redirect (prevents redirect loop) and shows the pairing page.
        Assert.True(gateway.StateStore.RevokeDevice(device.Id));
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/pair?app=study"))
        {
            req.Headers.Add("Cookie", $"{sharedCookieName}={token}");
            using var resp = await raw.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Contains("id=\"pair-form\"", await resp.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Security_suite_sso_cookie_never_authenticates_node_routes_and_proxy_strips_all_cookies_upstream()
    {
        await using var scratch = new ScratchHost();
        await using var photos = await FakeUpstreamApp.StartAsync(scratch, "photos");
        await using var study = await FakeUpstreamApp.StartAsync(scratch, "study");
        await using var gateway = await StartGatewayAsync(scratch, remoteCompute: true);

        var pause = new PauseControl();
        using var pool = new ComputePoolManager(
            scratch.Paths.State,
            new StubAnalysisEngine(),
            gateway,
            pause,
            () => []);
        gateway.AttachComputePool(pool);

        var (device, token) = gateway.StateStore.AddDevice("Paired Phone", "mobile-browser");
        var httpsBase = $"https://127.0.0.1:{gateway.ListeningPort}";
        var httpBase = $"http://127.0.0.1:{gateway.ListeningHttpPort}";

        using var raw = CreateRawClient(allowAutoRedirect: false);

        // 1. Sanity check: Bearer token authenticates /node/v1/status with 200 OK.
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

        // 3. HTTP /node/v1/status MUST reject minnex_gw_http cookie with 403 https_required.
        using (var httpNodeReq = new HttpRequestMessage(HttpMethod.Get, $"{httpBase}/node/v1/status"))
        {
            httpNodeReq.Headers.Add("Cookie", $"minnex_gw_http={token}");
            using var resp = await raw.SendAsync(httpNodeReq);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
            var errCode = (string?)JsonNode.Parse(await resp.Content.ReadAsStringAsync())!["error"]?["code"];
            Assert.Equal("https_required", errCode);
        }

        // 4. POST /pair/session for app="node" MUST NOT emit minnex_gw, whereas app="photos" emits both.
        using (var nodeSessionReq = new HttpRequestMessage(HttpMethod.Post, $"{httpsBase}/pair/session")
        {
            Content = JsonContent.Create(new { app = "node" }),
        })
        {
            nodeSessionReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            nodeSessionReq.Headers.Add("Origin", httpsBase);
            using var resp = await raw.SendAsync(nodeSessionReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var setCookies = resp.Headers.GetValues("Set-Cookie").ToArray();
            Assert.Single(setCookies, s => s.StartsWith("minnex_node_gw=", StringComparison.Ordinal));
            Assert.DoesNotContain(setCookies, s => s.StartsWith("minnex_gw=", StringComparison.Ordinal));
        }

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

        // 5. GatewayProxy strips 100% of Cookie headers before forwarding upstream (neither minnex_gw nor arbitrary cookies reach upstream).
        using (var studyReq = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/study/"))
        {
            studyReq.Headers.Add("Cookie", $"minnex_gw={token}; minnex_photos_gw={token}; custom_cookie=secret");
            using var resp = await raw.SendAsync(studyReq);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal(1, study.RequestCount);
            Assert.False(study.LastHadCookieHeader);
            Assert.Equal("", study.LastCookieHeader);
            Assert.Equal($"Bearer {study.Token}", study.LastAuthorization);
            Assert.DoesNotContain(token, study.LastAuthorization!, StringComparison.Ordinal);
        }

        // 6. Device revocation immediately invalidates minnex_gw on interactive apps.
        Assert.True(gateway.StateStore.RevokeDevice(device.Id));
        using (var revokedReq = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/study/"))
        {
            revokedReq.Headers.Add("Cookie", $"minnex_gw={token}");
            using var resp = await raw.SendAsync(revokedReq);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        }
    }
}
