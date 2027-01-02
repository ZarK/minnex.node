using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Packs;
using Minnex.Node.Host.Pool;
using Minnex.Node.Host.Transports;
using Minnex.Node.Runtime;

namespace Minnex.Node.Host.Tests;

/// <summary>
/// Regression tests for library-sharing gateway static-file routing, browser burst rate limits,
/// bodyless PATCH/POST/PUT proxy semantics, unauthenticated HTML navigation redirects,
/// catalog pack version mismatch detection/ensure, and structured ModelUnavailableException errors.
/// </summary>
public sealed class GatewayFilesAndPackVersionsTests
{
    sealed class ScratchHost : IAsyncDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("mxn-gwpack-").FullName;
        public NodePaths Paths { get; }
        public string PacksDir => Path.Combine(Root, "packs");

        public ScratchHost()
        {
            Paths = new NodePaths(
                Data: Path.Combine(Root, "data"),
                Cache: Path.Combine(Root, "cache"),
                Logs: Path.Combine(Root, "logs"),
                State: Path.Combine(Root, "state"),
                Apps: Path.Combine(Root, "apps"));
            Paths.EnsureCreated();
            Directory.CreateDirectory(PacksDir);
        }

        public string? Env(string name) => name switch
        {
            "MINNEX_HOME" => Path.Combine(Root, "home"),
            "MINNEX_NODE_HOME" => Paths.Data,
            "MINNEX_APPS_DIR" => Paths.Apps,
            "MINNEX_PACKS_DIR" => PacksDir,
            "MINNEX_LOCAL_ROOT" => Path.Combine(Root, "local"),
            "MINNEX_DISABLE_TRAY" => "1",
            _ => null,
        };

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

    sealed class FakeUpstreamApp : IAsyncDisposable
    {
        readonly WebApplication _app;
        public string BaseUrl { get; }
        public string? LastMethod { get; private set; }
        public string? LastTransferEncoding { get; private set; }
        public long? LastContentLength { get; private set; }
        public string? LastContentType { get; private set; }
        public string? LastBodyText { get; private set; }

        FakeUpstreamApp(WebApplication app, string baseUrl)
        {
            _app = app;
            BaseUrl = baseUrl;
        }

        public static async Task<FakeUpstreamApp> StartAsync(ScratchHost scratch, string appId)
        {
            var tokenFile = Path.Combine(scratch.Paths.State, $"{appId}.token");
            await File.WriteAllTextAsync(tokenFile, "local-app-secret");

            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            FakeUpstreamApp? holder = null;

            app.MapGet("/", () => Results.Content("<html><body>Photos</body></html>", "text/html; charset=utf-8"));
            app.MapGet("/ui/tokens.css", () => Results.Text(":root { --bg: #fff; }", "text/css"));
            app.MapGet("/app.mjs", () => Results.Text("export const ok = true;", "application/javascript"));
            app.MapGet("/ui/fonts/inter.woff2", () => Results.Bytes("WOFF2-FAKE"u8.ToArray(), "font/woff2"));
            app.MapGet("/api/app/items/{id}/thumb.jpg", (string id) => Results.Bytes(Encoding.UTF8.GetBytes($"JPEG-{id}"), "image/jpeg"));
            app.MapGet("/api/app/summary", () => Results.Json(new { items = 42 }));
            app.MapGet("/assets/mod-{idx}.mjs", (string idx) => Results.Text($"export const i = {idx};", "application/javascript"));

            async Task<IResult> HandleMutation(HttpContext ctx)
            {
                holder!.LastMethod = ctx.Request.Method;
                holder.LastTransferEncoding = ctx.Request.Headers.TransferEncoding.ToString();
                holder.LastContentLength = ctx.Request.ContentLength;
                holder.LastContentType = ctx.Request.ContentType;
                using var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8);
                holder.LastBodyText = await reader.ReadToEndAsync(ctx.RequestAborted);
                if (!string.IsNullOrEmpty(holder.LastTransferEncoding) && string.IsNullOrEmpty(holder.LastContentType))
                {
                    return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
                }
                return Results.Json(new
                {
                    ok = true,
                    method = holder.LastMethod,
                    transferEncoding = holder.LastTransferEncoding,
                    contentLength = holder.LastContentLength,
                    bodyLength = holder.LastBodyText.Length,
                });
            }

            app.MapMethods("/api/app/jobs/{id}/pause", ["PATCH", "POST", "PUT"], (Func<HttpContext, Task<IResult>>)HandleMutation);

            await app.StartAsync();
            var url = NodeTransports.ListenAddress(app);
            holder = new FakeUpstreamApp(app, url);

            var record = new JsonObject
            {
                ["format"] = "minnex.app/1",
                ["app"] = appId,
                ["name"] = "Minnex Photos",
                ["kind"] = "app",
                ["version"] = "0.9.0",
                ["executable"] = Path.Combine(scratch.Paths.State, $"minnex-{appId}.exe"),
                ["running"] = new JsonObject
                {
                    ["pid"] = Environment.ProcessId,
                    ["startedAt"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    ["url"] = url,
                    ["tokenFile"] = tokenFile,
                },
            };
            await File.WriteAllTextAsync(Path.Combine(scratch.Paths.Apps, $"{appId}.json"), record.ToJsonString());
            return holder;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    sealed class SyntheticPackHandler(Dictionary<string, byte[]> files) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = request.RequestUri?.AbsoluteUri ?? "";
            if (!files.TryGetValue(key, out var bytes))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
            resp.Content.Headers.ContentLength = bytes.Length;
            return Task.FromResult(resp);
        }
    }

    sealed class ThrowingModelUnavailableEngine(ModelUnavailableException toThrow) : ILibraryAnalysisEngine
    {
        public IReadOnlyList<ModelUsed> ModelsForStages(IReadOnlyList<string> stages) =>
            LibraryAnalyzeContract.CatalogModelsForStages(stages);

        public Task<LibraryAnalyzeResponse> AnalyzeAsync(LibraryAnalyzeRequest request, string nodeId, CancellationToken ct) =>
            Task.FromException<LibraryAnalyzeResponse>(toThrow);
    }

    static HttpClient CreateGatewayClient(bool allowAutoRedirect = false, bool http2 = false)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = allowAutoRedirect,
            UseCookies = false,
            EnableMultipleHttp2Connections = true,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            },
        };
        return new HttpClient(handler)
        {
            DefaultRequestVersion = http2 ? HttpVersion.Version20 : HttpVersion.Version11,
            DefaultVersionPolicy = http2 ? HttpVersionPolicy.RequestVersionExact : HttpVersionPolicy.RequestVersionOrLower,
        };
    }

    static PackManifest MakeCatalogPack(string id, string version, byte[] payload, string url)
    {
        var sha = Convert.ToHexStringLower(SHA256.HashData(payload));
        return new PackManifest(
            Format: PackManifest.FormatName,
            Id: id,
            Version: version,
            Title: $"{id} {version}",
            Kind: "model",
            Engine: "onnx",
            Capabilities: ["embed.image"],
            Origin: "upstream",
            DerivedFrom: null,
            Source: new PackSource("Minnex Test", $"https://packs.example/{id}", version),
            License: new PackLicense("MIT", $"https://packs.example/{id}/license", null, "allowed", [], null, "none"),
            Hardware: null,
            Files: [new PackFile("model.onnx", payload.LongLength, sha, url)]);
    }

    static void InstallPackOnDisk(string packsRoot, PackManifest manifest, byte[] payload, bool setActive)
    {
        var folder = Path.Combine(packsRoot, manifest.Folder);
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "model.onnx"), payload);
        File.WriteAllText(Path.Combine(folder, PackStore.ManifestFileName), manifest.Write() + "\n");

        if (setActive)
        {
            var indexPath = Path.Combine(packsRoot, PackStore.IndexFileName);
            var index = File.Exists(indexPath)
                ? JsonNode.Parse(File.ReadAllText(indexPath))!.AsObject()
                : new JsonObject { ["format"] = PackStore.IndexFormat, ["packs"] = new JsonObject() };
            index["packs"]!.AsObject()[manifest.Id] = new JsonObject
            {
                ["version"] = manifest.Version,
                ["digest"] = manifest.Digest,
                ["folder"] = manifest.Folder,
                ["activatedAt"] = "2026-01-01T00:00:00Z",
            };
            File.WriteAllText(indexPath, index.ToJsonString(NodeJson.Indented) + "\n");
        }
    }

    [Fact]
    public async Task Gateway_proxies_paths_with_file_extensions_over_https()
    {
        await using var scratch = new ScratchHost();
        await using var photos = await FakeUpstreamApp.StartAsync(scratch, "photos");
        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.SecurityPolicy = settings.SecurityPolicy with
        {
            Capabilities = settings.SecurityPolicy.Capabilities with
            {
                ShareApps = new Dictionary<string, Tjalve.Minnex.Storage.Security.ShareAppEntry>(StringComparer.Ordinal)
                {
                    ["photos"] = new(Enabled: true, App: "photos", LibraryId: null, AllowEdits: false, ShareGeneration: 1),
                },
            },
            Transport = settings.SecurityPolicy.Transport with { BindAddress = "127.0.0.1" },
        };
        settings.Save(scratch.Paths.Data);

        await using var gateway = new NetworkGatewayService(
            scratch.Paths, settings, mdnsPacketSink: _ => { }, tailscale: NoTailscaleProvider.Instance);
        await gateway.StartIfEnabledAsync();

        var (_, token) = gateway.StateStore.AddDevice(
            "Viewer Browser",
            "browser",
            approvedGrants: [Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate.AppView("photos")]);
        var httpsBase = $"https://127.0.0.1:{gateway.ListeningPort}";

        using var client = CreateGatewayClient();
        var paths = new (string Path, string ExpectedMediaType, string ExpectedText)[]
        {
            ("/photos/ui/tokens.css", "text/css", "--bg: #fff"),
            ("/photos/app.mjs", "application/javascript", "export const ok = true;"),
            ("/photos/ui/fonts/inter.woff2", "font/woff2", "WOFF2-FAKE"),
            ("/photos/api/app/items/1/thumb.jpg", "image/jpeg", "JPEG-1"),
        };

        foreach (var (path, expectedType, expectedText) in paths)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}{path}");
            req.Headers.Add("Cookie", $"minnex_photos_gw={token}");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal(expectedType, resp.Content.Headers.ContentType?.MediaType);
            var body = await resp.Content.ReadAsStringAsync();
            Assert.Contains(expectedText, body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Gateway_default_rate_limit_handles_250_rapid_authenticated_browser_requests_without_429()
    {
        await using var scratch = new ScratchHost();
        await using var photos = await FakeUpstreamApp.StartAsync(scratch, "photos");
        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.SecurityPolicy = settings.SecurityPolicy with
        {
            Capabilities = settings.SecurityPolicy.Capabilities with
            {
                ShareApps = new Dictionary<string, Tjalve.Minnex.Storage.Security.ShareAppEntry>(StringComparer.Ordinal)
                {
                    ["photos"] = new(Enabled: true, App: "photos", LibraryId: null, AllowEdits: false, ShareGeneration: 1),
                },
            },
            Transport = settings.SecurityPolicy.Transport with { BindAddress = "127.0.0.1" },
        };
        settings.Save(scratch.Paths.Data);

        // Use GatewayRateLimitOptions.Default (no override).
        await using var gateway = new NetworkGatewayService(
            scratch.Paths, settings, mdnsPacketSink: _ => { }, tailscale: NoTailscaleProvider.Instance);
        await gateway.StartIfEnabledAsync();

        var (_, token) = gateway.StateStore.AddDevice(
            "Phone Safari",
            "mobile-browser",
            approvedGrants: [Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate.AppView("photos")]);
        var httpsBase = $"https://127.0.0.1:{gateway.ListeningPort}";
        using var client = CreateGatewayClient(http2: true);

        const int totalRequests = 250;
        var tasks = Enumerable.Range(0, totalRequests).Select(async i =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/photos/assets/mod-{i}.mjs")
            {
                Version = client.DefaultRequestVersion,
                VersionPolicy = client.DefaultVersionPolicy,
            };
            req.Headers.Add("Cookie", $"minnex_photos_gw={token}");
            using var resp = await client.SendAsync(req);
            return resp.StatusCode;
        }).ToArray();

        var statuses = await Task.WhenAll(tasks);
        Assert.Equal(totalRequests, statuses.Length);
        Assert.DoesNotContain(HttpStatusCode.TooManyRequests, statuses);
        Assert.All(statuses, code => Assert.Equal(HttpStatusCode.OK, code));
    }

    [Fact]
    public async Task GatewayProxy_does_not_attach_chunked_stream_content_on_bodyless_patch_post_put()
    {
        await using var scratch = new ScratchHost();
        await using var photos = await FakeUpstreamApp.StartAsync(scratch, "photos");
        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.SecurityPolicy = settings.SecurityPolicy with
        {
            Capabilities = settings.SecurityPolicy.Capabilities with
            {
                ShareApps = new Dictionary<string, Tjalve.Minnex.Storage.Security.ShareAppEntry>(StringComparer.Ordinal)
                {
                    ["photos"] = new(Enabled: true, App: "photos", LibraryId: null, AllowEdits: true, ShareGeneration: 1),
                },
            },
            Transport = settings.SecurityPolicy.Transport with { BindAddress = "127.0.0.1" },
        };
        settings.Save(scratch.Paths.Data);

        await using var gateway = new NetworkGatewayService(
            scratch.Paths, settings, mdnsPacketSink: _ => { }, tailscale: NoTailscaleProvider.Instance);
        await gateway.StartIfEnabledAsync();

        var (_, token) = gateway.StateStore.AddDevice(
            "Viewer Browser",
            "browser",
            approvedGrants:
            [
                Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate.AppView("photos"),
                Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate.AppEdit("photos"),
            ]);
        var httpsBase = $"https://127.0.0.1:{gateway.ListeningPort}";

        // Test over HTTP/2 and HTTP/1.1 (both over HTTPS) for bodyless PATCH, POST, and PUT.
        using var h2Client = CreateGatewayClient(http2: true);
        using var h1Client = CreateGatewayClient(http2: false);

        foreach (var client in new[] { h2Client, h1Client })
        {
            foreach (var method in new[] { HttpMethod.Patch, HttpMethod.Post, HttpMethod.Put })
            {
                using var req = new HttpRequestMessage(method, $"{httpsBase}/photos/api/app/jobs/1/pause")
                {
                    Version = client.DefaultRequestVersion,
                    VersionPolicy = client.DefaultVersionPolicy,
                };
                req.Headers.Add("Cookie", $"minnex_photos_gw={token}");
                req.Headers.Add("Origin", httpsBase);
                using var resp = await client.SendAsync(req);

                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.True(string.IsNullOrEmpty(photos.LastTransferEncoding), $"Expected no Transfer-Encoding for bodyless {method} over {httpsBase}, got '{photos.LastTransferEncoding}'.");
                Assert.True(photos.LastContentLength is null or 0, $"Expected null or 0 Content-Length for bodyless {method}, got {photos.LastContentLength}.");
                Assert.Equal("", photos.LastBodyText);
            }
        }

        // Verify POST with a JSON body still forwards body and Content-Type cleanly over HTTP/2.
        using (var postWithBody = new HttpRequestMessage(HttpMethod.Post, $"{httpsBase}/photos/api/app/jobs/1/pause")
        {
            Version = h2Client.DefaultRequestVersion,
            VersionPolicy = h2Client.DefaultVersionPolicy,
            Content = new StringContent("{\"reason\":\"user\"}", Encoding.UTF8, "application/json"),
        })
        {
            postWithBody.Headers.Add("Cookie", $"minnex_photos_gw={token}");
            postWithBody.Headers.Add("Origin", httpsBase);
            using var resp = await h2Client.SendAsync(postWithBody);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal("{\"reason\":\"user\"}", photos.LastBodyText);
            Assert.Contains("application/json", photos.LastContentType ?? "", StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Unauthenticated_browser_html_navigation_redirects_to_pair_while_api_and_json_return_401()
    {
        await using var scratch = new ScratchHost();
        await using var photos = await FakeUpstreamApp.StartAsync(scratch, "photos");
        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.SecurityPolicy = TestStageOutputs.PolicyWith(bindAddress: "127.0.0.1", sharedApps: ["photos"]);
        settings.Save(scratch.Paths.Data);

        await using var gateway = new NetworkGatewayService(
            scratch.Paths, settings, mdnsPacketSink: _ => { }, tailscale: NoTailscaleProvider.Instance);
        await gateway.StartIfEnabledAsync();

        var httpsBase = $"https://127.0.0.1:{gateway.ListeningPort}";
        using var client = CreateGatewayClient(allowAutoRedirect: false);

        // 1. Browser HTML navigation to GET /photos/ redirects 302 to /pair?app=photos.
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/photos/"))
        {
            req.Headers.Add("Accept", "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Redirect, resp.StatusCode);
            Assert.Equal("/pair?app=photos", resp.Headers.Location?.ToString());
        }

        // 2. GET /photos/api/app/summary returns 401 JSON even when Accept includes text/html.
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/photos/api/app/summary"))
        {
            req.Headers.Add("Accept", "text/html,application/json");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            var json = await resp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("unauthorized", (string?)json?["error"]?["code"]);
        }

        // 3. GET /photos/ with Accept: application/json returns 401 JSON.
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/photos/"))
        {
            req.Headers.Add("Accept", "application/json");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            var json = await resp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("unauthorized", (string?)json?["error"]?["code"]);
        }

        // 4. POST /photos/ with Accept: text/html returns 401 JSON (never redirect non-GET/HEAD).
        using (var req = new HttpRequestMessage(HttpMethod.Post, $"{httpsBase}/photos/"))
        {
            req.Headers.Add("Accept", "text/html");
            req.Headers.Add("Origin", httpsBase);
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            var json = await resp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("unauthorized", (string?)json?["error"]?["code"]);
        }

        // 5. GET /photos/ with an invalid Authorization Bearer token returns 401 JSON even with Accept: text/html.
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/photos/"))
        {
            req.Headers.Add("Accept", "text/html");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "invalid_token");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            var json = await resp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("unauthorized", (string?)json?["error"]?["code"]);
        }

        // 6. GET /node/v1/status with Accept: text/html returns 401 JSON (node is never a browser viewer app).
        using (var req = new HttpRequestMessage(HttpMethod.Get, $"{httpsBase}/node/v1/status"))
        {
            req.Headers.Add("Accept", "text/html");
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
            var json = await resp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("unauthorized", (string?)json?["error"]?["code"]);
        }
    }

    [Fact]
    public async Task Stale_active_pack_version_reports_not_installed_and_peer_ensure_installs_catalog_version()
    {
        await using var scratch = new ScratchHost();

        var packId = ModelCatalog.DefaultImageModelId;
        var oldBytes = Encoding.UTF8.GetBytes("old-memex-model-bytes");
        var newBytes = Encoding.UTF8.GetBytes("new-minnex-model-bytes");
        var oldManifest = MakeCatalogPack(packId, "1.0.0-memex.1", oldBytes, $"https://packs.example/{packId}/old/model.onnx");
        var newManifest = MakeCatalogPack(packId, "1.0.0-minnex.1", newBytes, $"https://packs.example/{packId}/new/model.onnx");

        // Pre-populate packs.json with the older active version on disk.
        InstallPackOnDisk(scratch.PacksDir, oldManifest, oldBytes, setActive: true);

        var packRoutes = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [$"https://packs.example/{packId}/new/model.onnx"] = newBytes,
        };
        var store = new PackStore(
            scratch.Paths.Data,
            [newManifest],
            new HttpClient(new SyntheticPackHandler(packRoutes)),
            env: scratch.Env,
            markPacksFolder: _ => { });

        // 1. PackStore reports not-installed (NOT installed!) when active version differs from catalog pinned version.
        var before = store.Get(packId);
        Assert.Equal("not-installed", before.State);
        Assert.Equal("1.0.0-memex.1", before.Active);
        Assert.Equal("1.0.0-minnex.1", before.Manifest.Version);

        // 2. LibraryAnalyzer pre-check rejects the stale pack cleanly with 409 pack_missing instead of letting ModelRegistry fail later.
        var analyzer = new RuntimeLibraryAnalysisEngine(store);
        var analyzeReq = new LibraryAnalyzeRequest(
            Items: [new LibraryAnalyzeItem("img-1", [0xFF, 0xD8, 0xFF, 0xE0])],
            Stages: ["visual"]);
        var precheckEx = await Assert.ThrowsAsync<NodeFailure>(() => analyzer.AnalyzeAsync(analyzeReq, "local", CancellationToken.None));
        Assert.Equal(409, precheckEx.Status);
        Assert.Equal("pack_missing", precheckEx.Code);

        // 3. POST /node/v1/packs/ensure starts installing the catalog's pinned 1.0.0-minnex.1 version and activates it.
        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.Network = new NetworkSettings(Enabled: true, BindAddress: "127.0.0.1", RemoteCompute: true);
        settings.Save(scratch.Paths.Data);

        await using var gateway = new NetworkGatewayService(
            scratch.Paths, settings, mdnsPacketSink: _ => { }, tailscale: NoTailscaleProvider.Instance);
        gateway.AttachPackStore(store);
        await gateway.StartIfEnabledAsync();

        var (_, peerToken) = gateway.StateStore.AddDevice(
            "Peer Compute Node",
            "node",
            approvedGrants: [TestStageOutputs.PhotosComputeGrant()]);
        var httpsBase = $"https://127.0.0.1:{gateway.ListeningPort}";
        using var client = CreateGatewayClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", peerToken);

        using (var ensureResp = await client.PostAsJsonAsync($"{httpsBase}/node/v1/packs/ensure", new { packIds = new[] { packId } }))
        {
            Assert.Equal(HttpStatusCode.Accepted, ensureResp.StatusCode);
            var body = await ensureResp.Content.ReadFromJsonAsync<JsonObject>();
            var item = Assert.Single(body!["items"]!.AsArray());
            Assert.Equal("started", (string?)item?["action"]);
            Assert.Equal("1.0.0-minnex.1", (string?)item?["version"]);
        }

        // Wait for background install to activate 1.0.0-minnex.1.
        for (var i = 0; i < 60; i++)
        {
            if (store.Get(packId).State == "installed") break;
            await Task.Delay(50);
        }

        var after = store.Get(packId);
        Assert.Equal("installed", after.State);
        Assert.Equal("1.0.0-minnex.1", after.Active);

        // Subsequent /node/v1/packs/ensure now returns 200 OK action: "none" with version 1.0.0-minnex.1.
        using (var secondResp = await client.PostAsJsonAsync($"{httpsBase}/node/v1/packs/ensure", new { packIds = new[] { packId } }))
        {
            Assert.Equal(HttpStatusCode.OK, secondResp.StatusCode);
            var body = await secondResp.Content.ReadFromJsonAsync<JsonObject>();
            var item = Assert.Single(body!["items"]!.AsArray());
            Assert.Equal("installed", (string?)item?["state"]);
            Assert.Equal("none", (string?)item?["action"]);
            Assert.Equal("1.0.0-minnex.1", (string?)item?["version"]);
        }
    }

    [Theory]
    [InlineData(ModelInstallState.NotInstalled, HttpStatusCode.Conflict)]
    [InlineData(ModelInstallState.Failed, HttpStatusCode.ServiceUnavailable)]
    public async Task ModelUnavailableException_on_library_analyze_returns_structured_model_unavailable_error(
        ModelInstallState state,
        HttpStatusCode expectedStatus)
    {
        await using var scratch = new ScratchHost();
        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.Network = new NetworkSettings(Enabled: true, BindAddress: "127.0.0.1", RemoteCompute: true);
        settings.Save(scratch.Paths.Data);

        var thrown = new ModelUnavailableException(
            ModelCatalog.DefaultImageModelId,
            state,
            "SigLIP 2 is missing its pinned vision_model.onnx.");
        var engine = new ThrowingModelUnavailableEngine(thrown);

        // 1. Remote gateway POST /node/v1/library/analyze returns structured 409/503 model_unavailable (never 500 internal).
        var transport = new LoopbackTokenTransport(scratch.Paths.State);
        await using var host = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            scratch.Paths,
            transport,
            settings,
            devices: () => TestNode.Devices,
            credentials: new MemoryCredentialStore(),
            mdnsPacketSink: _ => { },
            tailscale: NoTailscaleProvider.Instance,
            libraryEngine: engine);
        await host.StartAsync();

        try
        {
            var gateway = host.Services.GetRequiredService<NetworkGatewayService>();
            var (_, peerToken) = gateway.StateStore.AddDevice(
                "Peer Node",
                "node",
                approvedGrants: [TestStageOutputs.PhotosComputeGrant()]);
            var payload = LibraryAnalyzeContract.ToJson(new LibraryAnalyzeRequest(
                Items: [new LibraryAnalyzeItem("img-1", [0xFF, 0xD8, 0xFF, 0xE0])],
                Stages: ["visual"]));

            using var gwClient = CreateGatewayClient();
            gwClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", peerToken);
            using var gwResp = await gwClient.PostAsJsonAsync($"{gateway.GatewayUrl}/node/v1/library/analyze", payload, NodeJson.Options);
            Assert.Equal(expectedStatus, gwResp.StatusCode);
            var gwJson = await gwResp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("model_unavailable", (string?)gwJson?["error"]?["code"]);
            Assert.Contains("vision_model.onnx", (string?)gwJson?["error"]?["message"] ?? "", StringComparison.Ordinal);

            // 2. Local POST /v1/library/analyze (via WorkEndpoints.Answer) also returns structured 409/503 model_unavailable.
            using var localClient = new HttpClient { BaseAddress = new Uri(NodeTransports.ListenAddress(host)) };
            localClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", transport.Token);
            using var localResp = await localClient.PostAsJsonAsync("/v1/library/analyze", payload, NodeJson.Options);
            Assert.Equal(expectedStatus, localResp.StatusCode);
            var localJson = await localResp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("model_unavailable", (string?)localJson?["error"]?["code"]);
        }
        finally
        {
            await host.StopAsync();
        }
    }
}
