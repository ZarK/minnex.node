using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Dashboard;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Packs;
using Minnex.Node.Host.Pool;
using Minnex.Node.Host.Transports;
using Minnex.Node.Host.Tray;
using Minnex.Node.Runtime;

namespace Minnex.Node.Host.Tests;

public sealed class DashboardAndPeerPacksTests
{
    sealed class NoTailscaleProvider : ITailscaleCertProvider
    {
        public static readonly NoTailscaleProvider Instance = new();
        public (string DnsName, string CertPemPath, string KeyPemPath)? TryAcquireCertificate(string tlsDir) => null;
    }

    sealed class ScratchEnv : IAsyncDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("mxn-dash-").FullName;
        public NodePaths Paths { get; }
        public string PacksDir { get; }
        public string AutostartDir { get; }

        public ScratchEnv()
        {
            Paths = new NodePaths(
                Path.Combine(Root, "data"),
                Path.Combine(Root, "cache"),
                Path.Combine(Root, "logs"),
                Path.Combine(Root, "state"),
                Path.Combine(Root, "apps"));
            PacksDir = Path.Combine(Root, "packs");
            AutostartDir = Path.Combine(Root, "autostart");
            Paths.EnsureCreated();
            Directory.CreateDirectory(PacksDir);
            Directory.CreateDirectory(AutostartDir);
        }

        public string? Env(string name) => name switch
        {
            "MINNEX_HOME" => Path.Combine(Root, "home"),
            "MINNEX_NODE_HOME" => Paths.Data,
            "MINNEX_APPS_DIR" => Paths.Apps,
            "MINNEX_PACKS_DIR" => PacksDir,
            "MINNEX_LOCAL_ROOT" => Path.Combine(Root, "local"),
            "MINNEX_AUTOSTART_DIR" => AutostartDir,
            "MINNEX_DISABLE_TRAY" => "1",
            "MINNEX_MODEL_DEVICE" => "cpu",
            _ => null,
        };

        public AutostartEnvironment CreateAutostart() =>
            new("windows", AutostartDir, Path.Combine(Root, "minnex-node.exe"));

        public ValueTask DisposeAsync()
        {
            try { Directory.Delete(Root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return ValueTask.CompletedTask;
        }
    }

    static HttpClient CreateLoopbackTokenClient(LoopbackTokenTransport transport, WebApplication host)
    {
        var ep = transport.Started(host);
        var client = new HttpClient { BaseAddress = new Uri(ep.Url!) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", transport.Token);
        return client;
    }

    static HttpClient CreateGatewayHttpsClient()
    {
        var handler = new SocketsHttpHandler
        {
            SslOptions =
            {
                EnabledSslProtocols = OperatingSystem.IsMacOS()
                    ? (SslProtocols.Tls12 | SslProtocols.Tls13)
                    : SslProtocols.Tls13,
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            },
        };
        return new HttpClient(handler);
    }

    static PackManifest MakeSyntheticPack(string id, string title, byte[] content, bool requireAcceptance = false, byte[]? licenseBytes = null)
    {
        var fileSha = Convert.ToHexStringLower(SHA256.HashData(content));
        var files = new List<PackFile>
        {
            new(
                Path: "model.onnx",
                Bytes: content.LongLength,
                Sha256: fileSha,
                Url: $"https://packs.example/{id}/model.onnx"),
        };

        string? licenseFile = null;
        if (requireAcceptance)
        {
            var lic = licenseBytes ?? Encoding.UTF8.GetBytes($"Synthetic license terms for {id}.\n");
            var licSha = Convert.ToHexStringLower(SHA256.HashData(lic));
            licenseFile = "LICENSE.txt";
            files.Add(new PackFile(
                Path: licenseFile,
                Bytes: lic.LongLength,
                Sha256: licSha,
                Url: $"https://packs.example/{id}/LICENSE.txt"));
        }

        return new PackManifest(
            Format: PackManifest.FormatName,
            Id: id,
            Version: "1.0.0",
            Title: title,
            Kind: "model",
            Engine: "onnx",
            Capabilities: ["embed.image"],
            Origin: "upstream",
            DerivedFrom: null,
            Source: new PackSource("Minnex Test", $"https://packs.example/{id}", "1.0.0"),
            License: new PackLicense(
                Spdx: requireAcceptance ? "LicenseRef-Test" : "MIT",
                Url: $"https://packs.example/{id}/license",
                File: licenseFile,
                Commercial: "yes",
                Limits: [],
                Attribution: null,
                Acceptance: requireAcceptance ? "required" : "none"),
            Hardware: null,
            Files: files);
    }

    sealed class SyntheticPackHandler(IReadOnlyDictionary<string, Func<CancellationToken, Task<byte[]>>> routes) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.ToString() ?? "";
            if (!routes.TryGetValue(url, out var factory))
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            var data = await factory(cancellationToken);
            if (request.Method == HttpMethod.Head)
            {
                var head = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
                head.Content.Headers.ContentLength = data.LongLength;
                return head;
            }
            var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
            resp.Content.Headers.ContentLength = data.LongLength;
            return resp;
        }
    }

    [Fact]
    public async Task OpenCommand_starts_or_connects_to_Node_and_enforces_Host_Cookie_Origin_single_use_expiry_and_CSP()
    {
        await using var scratch = new ScratchEnv();
        var clock = new ManualTime(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
        var settings = NodeSettings.Load(scratch.Paths.Data);
        var transport = new LoopbackTokenTransport(scratch.Paths.State);

        WebApplication? startedHost = null;
        try
        {
            var browserLaunched = false;
            var stdout = new StringWriter();
            var stderr = new StringWriter();

            // 1. Node is initially stopped: OpenCommand invokes startDetachedNode, waits for node.json + /health, and prints JSON without launching browser.
            var exit = await OpenCommand.Run(
                ["--no-browser", "--json", "--data", scratch.Paths.Data],
                stdout,
                stderr,
                env: scratch.Env,
                startDetachedNode: async (_, _, ct) =>
                {
                    startedHost = NodeHost.Build(
                        new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
                        scratch.Paths,
                        transport,
                        settings,
                        time: clock,
                        devices: () => TestNode.Devices,
                        packs: idle => new PackStore(scratch.Paths.Data, [], new HttpClient(), env: scratch.Env, time: clock, idle: idle, markPacksFolder: _ => { }),
                        credentials: new MemoryCredentialStore(),
                        mdnsPacketSink: _ => { },
                        tailscale: NoTailscaleProvider.Instance,
                        autostartEnvironment: scratch.CreateAutostart());
                    await startedHost.StartAsync(ct);
                    return true;
                },
                launchBrowser: _ => browserLaunched = true);

            Assert.Equal(0, exit);
            Assert.False(browserLaunched);
            var openResult = JsonSerializer.Deserialize<DashboardOpenResponse>(stdout.ToString(), NodeJson.Options);
            Assert.NotNull(openResult);
            Assert.True(openResult!.StartedNode);
            Assert.StartsWith($"http://127.0.0.1:{openResult.Port}/auth?code=", openResult.Url, StringComparison.Ordinal);

            // Second call while Node already runs connects directly (StartedNode == false) and invokes launchBrowser when --no-browser is omitted.
            string? launchedUrl = null;
            var stdout2 = new StringWriter();
            var exit2 = await OpenCommand.Run(
                ["--json", "--section", "pair", "--data", scratch.Paths.Data],
                stdout2,
                new StringWriter(),
                env: scratch.Env,
                launchBrowser: u => launchedUrl = u);
            Assert.Equal(0, exit2);
            var openResult2 = JsonSerializer.Deserialize<DashboardOpenResponse>(stdout2.ToString(), NodeJson.Options);
            Assert.NotNull(openResult2);
            Assert.False(openResult2!.StartedNode);
            Assert.Equal(openResult.Port, openResult2.Port);
            Assert.Equal(openResult2.Url, launchedUrl);
            Assert.Contains("section=pair", openResult2.Url, StringComparison.Ordinal);

            using var rawClient = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
            var baseUrl = $"http://127.0.0.1:{openResult.Port}";

            // 2. Negative case: non-loopback or wrong-port Host headers return 421 Misdirected Request (DNS rebinding defense).
            foreach (var badHost in new[] { "evil.example", $"evil.example:{openResult.Port}", "127.0.0.1", "127.0.0.1:1" })
            {
                using var rebindReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/dashboard");
                rebindReq.Headers.Host = badHost;
                using var rebindResp = await rawClient.SendAsync(rebindReq);
                Assert.Equal((HttpStatusCode)421, rebindResp.StatusCode);
            }

            // 3. Negative case: unauthenticated requests and forged session cookies return 401 Unauthorized.
            foreach (var route in new[] { "/", "/dashboard.js", "/v1/dashboard", "/v1/status" })
            {
                using var unauthResp = await rawClient.GetAsync($"{baseUrl}{route}");
                Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);
            }
            using (var forgedReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/v1/dashboard"))
            {
                forgedReq.Headers.Add("Cookie", $"{DashboardService.CookieName}=forged_marker_token_12345");
                using var forgedResp = await rawClient.SendAsync(forgedReq);
                Assert.Equal(HttpStatusCode.Unauthorized, forgedResp.StatusCode);
            }

            // 4. Positive handoff: single-use /auth?code=... sets HttpOnly SameSite=Strict cookie and redirects 303 to /.
            string sessionCookie;
            using (var authResp = await rawClient.GetAsync(openResult.Url))
            {
                Assert.Equal(HttpStatusCode.SeeOther, authResp.StatusCode);
                Assert.Equal("/", authResp.Headers.Location?.OriginalString);
                Assert.True(authResp.Headers.TryGetValues("Content-Security-Policy", out var cspValues));
                var csp = string.Join(";", cspValues!);
                Assert.Contains("default-src 'none'", csp, StringComparison.Ordinal);
                Assert.Contains("script-src 'self'", csp, StringComparison.Ordinal);
                Assert.Contains("style-src 'self'", csp, StringComparison.Ordinal);
                Assert.DoesNotContain("unsafe-inline", csp, StringComparison.OrdinalIgnoreCase);

                var setCookie = Assert.Single(authResp.Headers.GetValues("Set-Cookie"));
                Assert.Contains($"{DashboardService.CookieName}=", setCookie, StringComparison.Ordinal);
                Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("samesite=strict", setCookie, StringComparison.OrdinalIgnoreCase);
                sessionCookie = setCookie.Split(';', 2)[0];
            }

            // 5. Negative case: replaying the same one-time /auth?code=... URL fails with 401.
            using (var replayResp = await rawClient.GetAsync(openResult.Url))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, replayResp.StatusCode);
            }

            // 6. Negative case: advancing clock past 60 seconds expires the unredeemed openResult2 launch code!
            clock.Advance(TimeSpan.FromSeconds(61));
            using (var expiredResp = await rawClient.GetAsync(openResult2.Url))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, expiredResp.StatusCode);
            }

            // 7. Authenticated static assets have zero external URLs, zero inline scripts, and zero inline style attributes.
            foreach (var assetPath in new[] { "/", "/dashboard.css", "/dashboard.js", "/minnex-mark.svg" })
            {
                using var assetReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{assetPath}");
                assetReq.Headers.Add("Cookie", sessionCookie);
                using var assetResp = await rawClient.SendAsync(assetReq);
                Assert.Equal(HttpStatusCode.OK, assetResp.StatusCode);
                var body = await assetResp.Content.ReadAsStringAsync();
                if (assetPath == "/")
                {
                    Assert.DoesNotContain("style=", body, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("src=\"http", body, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("href=\"http", body, StringComparison.OrdinalIgnoreCase);
                }
                if (assetPath == "/minnex-mark.svg")
                {
                    Assert.Contains("#f7f2e4", body, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("#95421d", body, StringComparison.OrdinalIgnoreCase);
                }
            }

            // 8. Negative case: mutating requests without Origin or with cross-site Origin return 403 invalid_origin.
            using (var noOriginReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/controls/pause")
            {
                Content = new StringContent("{\"durationMinutes\":60}", Encoding.UTF8, "application/json"),
            })
            {
                noOriginReq.Headers.Add("Cookie", sessionCookie);
                using var noOriginResp = await rawClient.SendAsync(noOriginReq);
                Assert.Equal(HttpStatusCode.Forbidden, noOriginResp.StatusCode);
            }
            using (var badOriginReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/v1/controls/pause")
            {
                Content = new StringContent("{\"durationMinutes\":60}", Encoding.UTF8, "application/json"),
            })
            {
                badOriginReq.Headers.Add("Cookie", sessionCookie);
                badOriginReq.Headers.Add("Origin", "http://evil.example");
                using var badOriginResp = await rawClient.SendAsync(badOriginReq);
                Assert.Equal(HttpStatusCode.Forbidden, badOriginResp.StatusCode);
            }
        }
        finally
        {
            if (startedHost is not null)
            {
                await startedHost.StopAsync();
                await startedHost.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task Dashboard_API_drives_controls_pairing_SVG_backends_routes_pack_cancel_and_pool_peer_pairing()
    {
        await using var hostScratch = new ScratchEnv();
        await using var peerScratch = new ScratchEnv();

        // Set up a slow synthetic pack download so we can test live install -> cancel -> remove on the dashboard API.
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var packBytes = Encoding.UTF8.GetBytes("synthetic-model-weights-v1");
        var slowPack = MakeSyntheticPack("test-embed-pack", "Synthetic Embed Model", packBytes);
        var licensedContent = Encoding.UTF8.GetBytes("licensed-model-weights");
        var licText = Encoding.UTF8.GetBytes("Accept these synthetic terms before installing.\n");
        var licensedPack = MakeSyntheticPack("test-licensed-pack", "Licensed Vision Model", licensedContent, requireAcceptance: true, licenseBytes: licText);

        var packRoutes = new Dictionary<string, Func<CancellationToken, Task<byte[]>>>(StringComparer.Ordinal)
        {
            [$"https://packs.example/{slowPack.Id}/model.onnx"] = async ct =>
            {
                slowStarted.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
                return packBytes;
            },
            [$"https://packs.example/{licensedPack.Id}/LICENSE.txt"] = _ => Task.FromResult(licText),
            [$"https://packs.example/{licensedPack.Id}/model.onnx"] = _ => Task.FromResult(licensedContent),
        };

        var hostSettings = NodeSettings.Load(hostScratch.Paths.Data);
        hostSettings.Network = new NetworkSettings(Enabled: false, BindAddress: "127.0.0.1");
        hostSettings.Save(hostScratch.Paths.Data);
        var hostTransport = new LoopbackTokenTransport(hostScratch.Paths.State);
        await using var host = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            hostScratch.Paths,
            hostTransport,
            hostSettings,
            devices: () => TestNode.Devices,
            packs: idle => new PackStore(
                hostScratch.Paths.Data,
                [slowPack, licensedPack],
                new HttpClient(new SyntheticPackHandler(packRoutes)),
                env: hostScratch.Env,
                idle: idle,
                markPacksFolder: _ => { }),
            credentials: new MemoryCredentialStore(),
            mdnsPacketSink: _ => { },
            tailscale: NoTailscaleProvider.Instance,
            autostartEnvironment: hostScratch.CreateAutostart(),
            defaultComputerName: () => "Primary Studio");
        await host.StartAsync();

        // Second Node acting as a remote compute peer on 127.0.0.1 HTTPS.
        var peerSettings = NodeSettings.Load(peerScratch.Paths.Data);
        peerSettings.Network = new NetworkSettings(Enabled: true, BindAddress: "127.0.0.1", RemoteCompute: true);
        peerSettings.Save(peerScratch.Paths.Data);
        var peerTransport = new LoopbackTokenTransport(peerScratch.Paths.State);
        await using var peerHost = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            peerScratch.Paths,
            peerTransport,
            peerSettings,
            devices: () => TestNode.Devices,
            packs: idle => new PackStore(peerScratch.Paths.Data, [], new HttpClient(), env: peerScratch.Env, idle: idle, markPacksFolder: _ => { }),
            credentials: new MemoryCredentialStore(),
            mdnsPacketSink: _ => { },
            tailscale: NoTailscaleProvider.Instance,
            autostartEnvironment: peerScratch.CreateAutostart(),
            defaultComputerName: () => "Render Peer");
        await peerHost.StartAsync();

        try
        {
            // Authenticate a browser dashboard session on Primary Studio.
            var dashboard = host.Services.GetRequiredService<DashboardService>();
            var opened = await dashboard.OpenSessionAsync();
            using var uiHttp = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
            {
                BaseAddress = new Uri(opened.BaseUrl),
            };
            string cookie;
            using (var auth = await uiHttp.GetAsync(opened.Url))
            {
                Assert.Equal(HttpStatusCode.SeeOther, auth.StatusCode);
                cookie = Assert.Single(auth.Headers.GetValues("Set-Cookie")).Split(';', 2)[0];
            }
            uiHttp.DefaultRequestHeaders.Add("Cookie", cookie);
            uiHttp.DefaultRequestHeaders.Add("Origin", opened.BaseUrl);

            // 1. Controls: Rename, Pause/Resume, Autostart, RemoteCompute, and persisted Tray toggle.
            Assert.Equal(HttpStatusCode.OK, (await uiHttp.PutAsJsonAsync("/v1/network/computer-name", new { computerName = "Studio Alpha" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await uiHttp.PostAsJsonAsync("/v1/controls/pause", new { untilResumed = true })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await uiHttp.PostAsJsonAsync("/v1/controls/resume", new { })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await uiHttp.PutAsJsonAsync("/v1/controls/autostart", new { enabled = true })).StatusCode);
            Assert.True(File.Exists(Path.Combine(hostScratch.AutostartDir, "MinnexNode.vbs")));
            Assert.Equal(HttpStatusCode.OK, (await uiHttp.PutAsJsonAsync("/v1/tray", new { enabled = false })).StatusCode);
            Assert.False(NodeSettings.Load(hostScratch.Paths.Data).TrayEnabled);

            // 2. Pair a computer or app: enable remote compute and generate inline SVG QR code + 8-char code.
            using (var pairResp = await uiHttp.PostAsJsonAsync("/v1/network/pair", new { enableRemoteCompute = true }))
            {
                Assert.Equal(HttpStatusCode.OK, pairResp.StatusCode);
                var pairSession = await pairResp.Content.ReadFromJsonAsync<PairSessionResponse>(NodeJson.Options);
                Assert.NotNull(pairSession);
                Assert.NotNull(pairSession!.QrSvg);
                Assert.Contains("<svg", pairSession.QrSvg, StringComparison.Ordinal);
                Assert.Matches(@"^[2-9A-HJ-NP-Z]{4}-[2-9A-HJ-NP-Z]{4}$", pairSession.Code);
                Assert.Contains("#code=", pairSession.PairUrl, StringComparison.Ordinal);
                Assert.DoesNotContain("?code=", pairSession.PairUrl, StringComparison.Ordinal);
            }
            Assert.Equal(HttpStatusCode.OK, (await uiHttp.DeleteAsync("/v1/network/pair")).StatusCode);

            // 3. Pair another compute Node into Primary Studio's compute pool via POST /v1/pool/pair!
            var peerGateway = peerHost.Services.GetRequiredService<NetworkGatewayService>();
            var peerWindow = await peerGateway.OpenPairingWindowAsync(enableRemoteCompute: true);
            var peerPairUrl = $"https://127.0.0.1:{peerGateway.ListeningPort}/pair?invite={peerWindow.InviteId}#code={peerWindow.Code}";
            using (var poolPairResp = await uiHttp.PostAsJsonAsync("/v1/pool/pair", new { pairUrl = peerPairUrl }))
            {
                Assert.Equal(HttpStatusCode.Created, poolPairResp.StatusCode);
                var addedNode = await poolPairResp.Content.ReadFromJsonAsync<PoolNodeView>(NodeJson.Options);
                Assert.NotNull(addedNode);
                Assert.Equal("Render Peer", addedNode!.ComputerName);

                Assert.Equal(HttpStatusCode.OK, (await uiHttp.PatchAsJsonAsync($"/v1/pool/nodes/{addedNode.Id}", new { enabled = false })).StatusCode);
                Assert.Equal(HttpStatusCode.OK, (await uiHttp.DeleteAsync($"/v1/pool/nodes/{addedNode.Id}")).StatusCode);
            }

            // 4. Inference Engines & Function Routing: register app function, add backend, route function, verify 409 in-use guard, reset to auto, remove backend.
            var regResp = await uiHttp.PostAsJsonAsync("/v1/apps/register", new
            {
                app = "photos",
                version = "0.8.0",
                functions = new[]
                {
                    new { name = "caption", capabilities = new[] { "chat" }, lane = "interactive", runsIn = "node", required = false, packs = Array.Empty<string>() },
                },
            });
            Assert.Equal(HttpStatusCode.OK, regResp.StatusCode);

            var bkResp = await uiHttp.PostAsJsonAsync("/v1/backends", new
            {
                url = "http://127.0.0.1:19434/v1",
                type = "openai",
                label = "Test Local Ollama",
                apiKey = "sk-synthetic-test-only",
                concurrency = 2,
            });
            Assert.Equal(HttpStatusCode.Created, bkResp.StatusCode);
            var bkView = await bkResp.Content.ReadFromJsonAsync<BackendView>(NodeJson.Options);
            Assert.NotNull(bkView);
            Assert.True(bkView!.HasKey);
            // Key must never appear in settings.json.
            Assert.DoesNotContain("sk-synthetic-test-only", File.ReadAllText(Path.Combine(hostScratch.Paths.Data, "settings.json")), StringComparison.Ordinal);

            var putRoutesResp = await uiHttp.PutAsJsonAsync("/v1/routes", new
            {
                @default = new { kind = "auto" },
                functions = new Dictionary<string, object>
                {
                    ["photos.caption"] = new { kind = "url", backend = bkView.Id, model = "gemma-4-12b" },
                },
            });
            Assert.Equal(HttpStatusCode.OK, putRoutesResp.StatusCode);

            // Negative case: deleting a backend while a function route points to it fails with 409 backend_in_use.
            var inUseDel = await uiHttp.DeleteAsync($"/v1/backends/{bkView.Id}");
            Assert.Equal(HttpStatusCode.Conflict, inUseDel.StatusCode);

            // Reset route to auto, then delete backend cleanly.
            Assert.Equal(HttpStatusCode.OK, (await uiHttp.PutAsJsonAsync("/v1/routes", new
            {
                @default = new { kind = "auto" },
                functions = new Dictionary<string, object>(),
            })).StatusCode);
            Assert.Equal(HttpStatusCode.NoContent, (await uiHttp.DeleteAsync($"/v1/backends/{bkView.Id}")).StatusCode);

            // 5. Packs: start slow install -> cancel -> license review/accept/install -> remove -> location move fixed check.
            var startSlow = await uiHttp.PostAsJsonAsync($"/v1/packs/{slowPack.Id}/install", new { });
            Assert.Equal(HttpStatusCode.Accepted, startSlow.StatusCode);
            await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var cancelResp = await uiHttp.PostAsJsonAsync($"/v1/packs/{slowPack.Id}/cancel", new { });
            Assert.Equal(HttpStatusCode.OK, cancelResp.StatusCode);
            var cancelledView = await cancelResp.Content.ReadFromJsonAsync<JsonObject>();
            Assert.Equal("not-installed", (string?)cancelledView?["state"]);
            Assert.Equal("cancelled", (string?)cancelledView?["install"]?["error"]?["code"]);

            // Licensed pack requires acceptance first (409 acceptance_required before accept).
            var prematureInstall = await uiHttp.PostAsJsonAsync($"/v1/packs/{licensedPack.Id}/install", new { });
            Assert.Equal(HttpStatusCode.Conflict, prematureInstall.StatusCode);

            var licResp = await uiHttp.GetAsync($"/v1/packs/{licensedPack.Id}/license");
            Assert.Equal(HttpStatusCode.OK, licResp.StatusCode);
            var licSha = Assert.Single(licResp.Headers.GetValues("Minnex-Text-Sha256"));

            var acceptResp = await uiHttp.PostAsJsonAsync($"/v1/packs/{licensedPack.Id}/accept", new
            {
                app = "node",
                version = "1.0.0",
                textSha256 = licSha,
            });
            Assert.Equal(HttpStatusCode.OK, acceptResp.StatusCode);

            Assert.Equal(HttpStatusCode.Accepted, (await uiHttp.PostAsJsonAsync($"/v1/packs/{licensedPack.Id}/install", new { })).StatusCode);
            for (var i = 0; i < 40; i++)
            {
                var check = await uiHttp.GetFromJsonAsync<JsonObject>($"/v1/packs/{licensedPack.Id}");
                if ((string?)check?["state"] == "installed") break;
                await Task.Delay(50);
            }
            var afterInstall = await uiHttp.GetFromJsonAsync<JsonObject>($"/v1/packs/{licensedPack.Id}");
            Assert.Equal("installed", (string?)afterInstall?["state"]);

            Assert.Equal(HttpStatusCode.OK, (await uiHttp.DeleteAsync($"/v1/packs/{licensedPack.Id}")).StatusCode);

            // Negative case: when MINNEX_PACKS_DIR is set, moving pack storage fails loudly with 409 location_fixed.
            var fixedMove = await uiHttp.PutAsJsonAsync("/v1/packs/location", new { path = Path.Combine(hostScratch.Root, "moved-packs") });
            Assert.Equal(HttpStatusCode.Conflict, fixedMove.StatusCode);
        }
        finally
        {
            await host.StopAsync();
            await peerHost.StopAsync();
        }
    }

    [Fact]
    public async Task PairCommand_allow_compute_enables_remoteCompute_and_peer_packs_ensure_enforces_auth_and_truthful_states()
    {
        await using var scratch = new ScratchEnv();
        var openBytes = Encoding.UTF8.GetBytes("open-siglip-weights");
        var openPack = MakeSyntheticPack("siglip2-test", "SigLIP 2 Test", openBytes);

        var gatedBytes = Encoding.UTF8.GetBytes("gated-weights");
        var gatedLic = Encoding.UTF8.GetBytes("Gated license terms.\n");
        var gatedPack = MakeSyntheticPack("gated-model-test", "Gated Model", gatedBytes, requireAcceptance: true, licenseBytes: gatedLic);

        var packRoutes = new Dictionary<string, Func<CancellationToken, Task<byte[]>>>(StringComparer.Ordinal)
        {
            [$"https://packs.example/{openPack.Id}/model.onnx"] = _ => Task.FromResult(openBytes),
            [$"https://packs.example/{gatedPack.Id}/LICENSE.txt"] = _ => Task.FromResult(gatedLic),
            [$"https://packs.example/{gatedPack.Id}/model.onnx"] = _ => Task.FromResult(gatedBytes),
        };

        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.SecurityPolicy = TestStageOutputs.PolicyWith(bindAddress: "127.0.0.1", acceptCompute: false, sharedApps: ["photos"]);
        settings.Save(scratch.Paths.Data);

        var transport = new LoopbackTokenTransport(scratch.Paths.State);
        await using var host = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            scratch.Paths,
            transport,
            settings,
            devices: () => TestNode.Devices,
            packs: idle => new PackStore(
                scratch.Paths.Data,
                [openPack, gatedPack],
                new HttpClient(new SyntheticPackHandler(packRoutes)),
                env: scratch.Env,
                idle: idle,
                markPacksFolder: _ => { }),
            credentials: new MemoryCredentialStore(),
            mdnsPacketSink: _ => { },
            tailscale: NoTailscaleProvider.Instance,
            autostartEnvironment: scratch.CreateAutostart(),
            defaultComputerName: () => "Initial Box");
        await host.StartAsync();

        try
        {
            // 1. Without --allow-compute while remoteCompute is false, minnex-node pair prints a clear one-line hint.
            var hintOut = new StringWriter();
            var hintExit = await PairCommand.Run(["--data", scratch.Paths.Data], hintOut, new StringWriter(), scratch.Env);
            Assert.Equal(0, hintExit);
            Assert.Contains("--allow-compute", hintOut.ToString(), StringComparison.Ordinal);
            Assert.False(NodeSettings.Load(scratch.Paths.Data).Network.RemoteCompute);

            // Pair a peer client while remoteCompute is still false to verify 403 remote_compute_disabled on /node/v1/packs/ensure.
            var codeMatch1 = Regex.Match(hintOut.ToString(), @"Pairing code:\s+([2-9A-HJ-NP-Z]{4}-[2-9A-HJ-NP-Z]{4})");
            Assert.True(codeMatch1.Success);
            var port = host.Services.GetRequiredService<NetworkGatewayService>().ListeningPort!.Value;
            var gwBase = $"https://127.0.0.1:{port}";
            using var gwHttp = CreateGatewayHttpsClient();

            string pairedToken;
            {
                var spake = Spake2.StartClient(codeMatch1.Groups[1].Value);
                var sResp = await gwHttp.PostAsJsonAsync($"{gwBase}/pair/start", new
                {
                    pA = Convert.ToBase64String(spake.PublicShareA),
                    deviceLabel = "Peer Desktop",
                    deviceKind = "node",
                });
                var sJson = await sResp.Content.ReadFromJsonAsync<JsonObject>();
                var fin = Spake2.FinishClient(spake, Convert.FromBase64String(sJson!["pB"]!.GetValue<string>()));
                var fResp = await gwHttp.PostAsJsonAsync($"{gwBase}/pair/finish", new
                {
                    sessionId = sJson["sessionId"]!.GetValue<string>(),
                    confirmation = Convert.ToBase64String(fin.ClientConfirmation),
                });
                Assert.Equal(HttpStatusCode.OK, fResp.StatusCode);
                var fJson = await fResp.Content.ReadFromJsonAsync<JsonObject>();
                pairedToken = Spake2.OpenPairingSecret(
                    fin.SharedKey,
                    sJson["sessionId"]!.GetValue<string>(),
                    fJson!["tlsCertSha256"]!.GetValue<string>(),
                    fJson["sealedToken"]!.GetValue<string>());
            }

            // 2. Negative cases on /node/v1/packs and /node/v1/packs/ensure:
            // (a) Unauthenticated or forged token -> 401 Unauthorized.
            using (var unauthEnsure = await gwHttp.PostAsJsonAsync($"{gwBase}/node/v1/packs/ensure", new { packIds = new[] { openPack.Id } }))
            {
                Assert.Equal(HttpStatusCode.Unauthorized, unauthEnsure.StatusCode);
            }
            using (var forgedReq = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/node/v1/packs"))
            {
                forgedReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "forged_peer_token");
                using var forgedResp = await gwHttp.SendAsync(forgedReq);
                Assert.Equal(HttpStatusCode.Unauthorized, forgedResp.StatusCode);
            }

            // (b) Valid paired viewer token while AllowRemoteCompute is false -> 403 capability_disabled.
            using (var disabledReq = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/node/v1/packs/ensure")
            {
                Content = JsonContent.Create(new { packIds = new[] { openPack.Id } }),
            })
            {
                disabledReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pairedToken);
                using var disabledResp = await gwHttp.SendAsync(disabledReq);
                Assert.Equal(HttpStatusCode.Forbidden, disabledResp.StatusCode);
                var errJson = await disabledResp.Content.ReadFromJsonAsync<JsonObject>();
                Assert.Equal("capability_disabled", (string?)errJson?["error"]?["code"]);
            }

            // 3. Run `minnex-node pair --allow-compute --computer-name "Compute Box"` -> enables remoteCompute and opens valid SPAKE2 session in one step!
            var allowOut = new StringWriter();
            var allowExit = await PairCommand.Run(
                ["--allow-compute", "--computer-name", "Compute Box", "--data", scratch.Paths.Data],
                allowOut,
                new StringWriter(),
                scratch.Env);
            Assert.Equal(0, allowExit);
            Assert.Contains("Compute Box", allowOut.ToString(), StringComparison.Ordinal);
            Assert.Contains("Remote AI:     enabled", allowOut.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("Note: Pass --allow-compute", allowOut.ToString(), StringComparison.Ordinal);
            Assert.True(NodeSettings.Load(scratch.Paths.Data).Network.RemoteCompute);

            // Pair a compute-granted peer using the new --allow-compute invite code.
            var codeMatch2 = Regex.Match(allowOut.ToString(), @"Pairing code:\s+([2-9A-HJ-NP-Z]{4}-[2-9A-HJ-NP-Z]{4})");
            Assert.True(codeMatch2.Success);
            {
                var spake2 = Spake2.StartClient(codeMatch2.Groups[1].Value);
                var sResp2 = await gwHttp.PostAsJsonAsync($"{gwBase}/pair/start", new
                {
                    pA = Convert.ToBase64String(spake2.PublicShareA),
                    deviceLabel = "Compute Peer",
                    deviceKind = "node",
                });
                var sJson2 = await sResp2.Content.ReadFromJsonAsync<JsonObject>();
                var fin2 = Spake2.FinishClient(spake2, Convert.FromBase64String(sJson2!["pB"]!.GetValue<string>()));
                var fResp2 = await gwHttp.PostAsJsonAsync($"{gwBase}/pair/finish", new
                {
                    sessionId = sJson2["sessionId"]!.GetValue<string>(),
                    confirmation = Convert.ToBase64String(fin2.ClientConfirmation),
                });
                Assert.Equal(HttpStatusCode.OK, fResp2.StatusCode);
                var fJson2 = await fResp2.Content.ReadFromJsonAsync<JsonObject>();
                pairedToken = Spake2.OpenPairingSecret(
                    fin2.SharedKey,
                    sJson2["sessionId"]!.GetValue<string>(),
                    fJson2!["tlsCertSha256"]!.GetValue<string>(),
                    fJson2["sealedToken"]!.GetValue<string>());
            }

            // Negative CLI cases for PairCommand.
            Assert.Equal(2, await PairCommand.Run(["--computer-name"], new StringWriter(), new StringWriter(), scratch.Env));
            Assert.Equal(2, await PairCommand.Run(["--computer-name", "bad\nname"], new StringWriter(), new StringWriter(), scratch.Env));

            // 4. Negative input validation on POST /node/v1/packs/ensure (unknown pack ID, empty list, >64 items).
            gwHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", pairedToken);
            using (var unknownResp = await gwHttp.PostAsJsonAsync($"{gwBase}/node/v1/packs/ensure", new { packIds = new[] { openPack.Id, "nonexistent-pack" } }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, unknownResp.StatusCode);
            }
            using (var emptyResp = await gwHttp.PostAsJsonAsync($"{gwBase}/node/v1/packs/ensure", new { packIds = Array.Empty<string>() }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, emptyResp.StatusCode);
            }
            using (var tooManyResp = await gwHttp.PostAsJsonAsync($"{gwBase}/node/v1/packs/ensure", new { packIds = Enumerable.Range(0, 65).Select(i => $"p{i}").ToArray() }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, tooManyResp.StatusCode);
            }

            // 5. Positive POST /node/v1/packs/ensure: starts install for openPack ("started") and truthfully reports "needs_acceptance" for gatedPack!
            using (var ensureResp = await gwHttp.PostAsJsonAsync($"{gwBase}/node/v1/packs/ensure", new { packIds = new[] { openPack.Id, gatedPack.Id } }))
            {
                Assert.Equal(HttpStatusCode.Accepted, ensureResp.StatusCode);
                var body = await ensureResp.Content.ReadFromJsonAsync<JsonObject>();
                var items = body!["items"]!.AsArray();
                Assert.Equal(2, items.Count);
                Assert.Equal("started", (string?)items[0]?["action"]);
                Assert.Equal("needs_acceptance", (string?)items[1]?["state"]);
                Assert.Equal("needs_acceptance", (string?)items[1]?["action"]);
            }

            // Wait for openPack background download to complete and verify GET /node/v1/packs lists it as installed (without leaking local paths).
            for (var i = 0; i < 40; i++)
            {
                var listJson = await gwHttp.GetFromJsonAsync<JsonObject>($"{gwBase}/node/v1/packs");
                var openEntry = listJson!["items"]!.AsArray().First(x => (string?)x?["id"] == openPack.Id)!;
                if ((string?)openEntry["state"] == "installed")
                {
                    Assert.Null(openEntry["path"]);
                    break;
                }
                await Task.Delay(50);
            }
            var finalPacks = await gwHttp.GetFromJsonAsync<JsonObject>($"{gwBase}/node/v1/packs");
            Assert.Equal("installed", (string?)finalPacks!["items"]!.AsArray().First(x => (string?)x?["id"] == openPack.Id)?["state"]);
            Assert.Equal("needs-acceptance", (string?)finalPacks["items"]!.AsArray().First(x => (string?)x?["id"] == gatedPack.Id)?["state"]);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    [Fact]
    public async Task OpenCommand_spawns_real_detached_process_when_Node_is_stopped_and_drains_cleanly()
    {
        await using var scratch = new ScratchEnv();
        var stdout = new StringWriter();
        var stderr = new StringWriter();

        try
        {
            var exit = await OpenCommand.Run(
                ["--no-browser", "--json", "--data", scratch.Paths.Data],
                stdout,
                stderr,
                env: scratch.Env);
            Assert.Equal(0, exit);

            var opened = JsonSerializer.Deserialize<DashboardOpenResponse>(stdout.ToString(), NodeJson.Options);
            Assert.NotNull(opened);
            Assert.True(opened!.StartedNode);
            Assert.True(opened.Port > 0);

            using var uiClient = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false });
            using var handoff = await uiClient.GetAsync(opened.Url);
            Assert.Equal(HttpStatusCode.SeeOther, handoff.StatusCode);
            var cookie = Assert.Single(handoff.Headers.GetValues("Set-Cookie")).Split(';', 2)[0];

            using var dashReq = new HttpRequestMessage(HttpMethod.Get, $"{opened.BaseUrl}/v1/dashboard");
            dashReq.Headers.Add("Cookie", cookie);
            using var dashResp = await uiClient.SendAsync(dashReq);
            Assert.Equal(HttpStatusCode.OK, dashResp.StatusCode);
        }
        finally
        {
            var rec = Tjalve.Minnex.Storage.Surfaces.AppRecord.Read(NodePaths.AppId, scratch.Paths.Apps);
            if (rec?.Running is { } running)
            {
                try
                {
                    using var local = OpenCommand.CreateLocalClient(running, out var baseUri, out var bearer);
                    using var drainReq = new HttpRequestMessage(HttpMethod.Post, new Uri(baseUri, "/v1/drain"));
                    if (bearer is not null) drainReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
                    await local.SendAsync(drainReq);
                }
                catch { }

                if (running.Pid is { } pid && pid > 0)
                {
                    try
                    {
                        using var proc = System.Diagnostics.Process.GetProcessById(pid);
                        if (!proc.WaitForExit(3000))
                            proc.Kill(entireProcessTree: true);
                    }
                    catch { }
                }
            }
        }
    }
}
