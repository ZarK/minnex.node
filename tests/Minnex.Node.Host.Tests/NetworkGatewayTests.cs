using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Transports;

namespace Minnex.Node.Host.Tests;

/// <summary>
/// End-to-end integration and negative tests for the single HTTPS network gateway,
/// subpath /<app>/ reverse proxy, SPAKE2 QR pairing, 5-attempt lockout, per-device revocation,
/// on-demand mDNS, Tailscale/custom vs local CA TLS, and Apple .mobileconfig bootstrap.
/// </summary>
public class NetworkGatewayTests
{
    sealed class ScratchHost : IAsyncDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("mxn-gw-").FullName;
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

    sealed class FakeLocalApp : IAsyncDisposable
    {
        readonly WebApplication _app;
        public int Port { get; }
        public string Token { get; } = "local-app-secret-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        public string TokenFile { get; }
        public int RequestCount { get; private set; }
        public string? LastAuthorization { get; private set; }
        public string? LastForwardedPrefix { get; private set; }

        FakeLocalApp(WebApplication app, int port, string tokenFile)
        {
            _app = app;
            Port = port;
            TokenFile = tokenFile;
        }

        public static async Task<FakeLocalApp> StartAsync(string appsDir, string stateDir, string appId)
        {
            var tokenFile = Path.Combine(stateDir, $"{appId}-token");
            File.WriteAllText(tokenFile, "");

            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            FakeLocalApp? holder = null;

            app.MapGet("/hello", (HttpContext ctx) =>
            {
                holder!.RequestCount++;
                holder.LastAuthorization = ctx.Request.Headers.Authorization.ToString();
                holder.LastForwardedPrefix = ctx.Request.Headers["X-Forwarded-Prefix"].ToString();
                return Results.Json(new
                {
                    ok = true,
                    prefix = holder.LastForwardedPrefix,
                    host = ctx.Request.Host.Value,
                });
            });

            app.MapPost("/upload", async (HttpContext ctx) =>
            {
                holder!.RequestCount++;
                holder.LastAuthorization = ctx.Request.Headers.Authorization.ToString();
                holder.LastForwardedPrefix = ctx.Request.Headers["X-Forwarded-Prefix"].ToString();
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[16384];
                long total = 0;
                while (true)
                {
                    var read = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted);
                    if (read == 0) break;
                    sha.AppendData(buffer, 0, read);
                    total += read;
                }
                return Results.Json(new
                {
                    bytes = total,
                    sha256 = Convert.ToHexStringLower(sha.GetHashAndReset()),
                    prefix = holder.LastForwardedPrefix,
                });
            });

            app.MapGet("/download", async (HttpContext ctx) =>
            {
                holder!.RequestCount++;
                holder.LastForwardedPrefix = ctx.Request.Headers["X-Forwarded-Prefix"].ToString();
                var payload = new byte[128 * 1024];
                new Random(42).NextBytes(payload);
                ctx.Response.ContentType = "application/octet-stream";
                ctx.Response.ContentLength = payload.Length;
                await ctx.Response.Body.WriteAsync(payload, ctx.RequestAborted);
            });

            app.MapGet("/events", async (HttpContext ctx) =>
            {
                holder!.RequestCount++;
                holder.LastForwardedPrefix = ctx.Request.Headers["X-Forwarded-Prefix"].ToString();
                ctx.Response.ContentType = "text/event-stream";
                for (var i = 1; i <= 3; i++)
                {
                    await ctx.Response.WriteAsync($"data: event-{i} prefix={holder.LastForwardedPrefix}\n\n", ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                }
            });

            await app.StartAsync();
            var uri = new Uri(NodeTransports.ListenAddress(app));
            holder = new FakeLocalApp(app, uri.Port, tokenFile);
            File.WriteAllText(tokenFile, holder.Token);

            var record = new JsonObject
            {
                ["format"] = "minnex.app/1",
                ["app"] = appId,
                ["name"] = $"Test {appId}",
                ["kind"] = "app",
                ["version"] = "1.0.0",
                ["executable"] = Path.Combine(stateDir, $"{appId}.exe"),
                ["running"] = new JsonObject
                {
                    ["pid"] = Environment.ProcessId,
                    ["startedAt"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    ["url"] = $"http://127.0.0.1:{uri.Port}",
                    ["tokenFile"] = tokenFile,
                },
            };
            File.WriteAllText(Path.Combine(appsDir, $"{appId}.json"), record.ToJsonString());
            return holder;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    sealed class NoTailscaleProvider : ITailscaleCertProvider
    {
        public static readonly NoTailscaleProvider Instance = new();
        public (string DnsName, string CertPemPath, string KeyPemPath)? TryAcquireCertificate(string tlsDir) => null;
    }

    sealed class FakeTailscaleProvider(string dnsName) : ITailscaleCertProvider
    {
        public (string DnsName, string CertPemPath, string KeyPemPath)? TryAcquireCertificate(string tlsDir)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest($"CN={dnsName}", key, HashAlgorithmName.SHA256);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(dnsName);
            san.AddDnsName("localhost");
            san.AddIpAddress(IPAddress.Loopback);
            req.CertificateExtensions.Add(san.Build());
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(90));
            var certPath = Path.Combine(tlsDir, "tailscale-test-cert.pem");
            var keyPath = Path.Combine(tlsDir, "tailscale-test-key.pem");
            File.WriteAllText(certPath, cert.ExportCertificatePem() + "\n");
            File.WriteAllText(keyPath, key.ExportPkcs8PrivateKeyPem() + "\n");
            return (dnsName, certPath, keyPath);
        }
    }

    static HttpClient CreateGatewayHttpsClient(out Func<string?> getObservedCertSha256, out Func<SslProtocols> getProtocol)
    {
        string? observedSha = null;
        var observedProto = SslProtocols.None;
        var expectedProto = OperatingSystem.IsMacOS() ? SslProtocols.Tls12 : SslProtocols.Tls13;
        var handler = new SocketsHttpHandler
        {
            UseCookies = false,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = expectedProto,
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                {
                    if (cert is X509Certificate2 x509)
                        observedSha = Convert.ToHexStringLower(x509.GetCertHash(HashAlgorithmName.SHA256));
                    observedProto = expectedProto;
                    return cert is not null;
                },
            },
        };
        getObservedCertSha256 = () => observedSha;
        getProtocol = () => observedProto;
        return new HttpClient(handler);
    }

    static HttpClient CreateLocalApiClient(LoopbackTokenTransport transport, WebApplication host)
    {
        var client = new HttpClient { BaseAddress = new Uri(NodeTransports.ListenAddress(host)) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", transport.Token);
        return client;
    }

    [Fact]
    public async Task Default_startup_opens_zero_tcp_listeners_and_sends_zero_mdns_packets()
    {
        await using var scratch = new ScratchHost();
        var mdnsPackets = new List<byte[]>();
        var settings = NodeSettings.Load(scratch.Paths.Data);
        var transport = new LoopbackTokenTransport(scratch.Paths.State);
        await using var host = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            scratch.Paths,
            transport,
            settings,
            mdnsPacketSink: mdnsPackets.Add,
            tailscale: NoTailscaleProvider.Instance,
            defaultComputerName: () => "Studio Desk");
        await host.StartAsync();

        var gateway = host.Services.GetRequiredService<NetworkGatewayService>();
        Assert.False(gateway.IsListening);
        Assert.Null(gateway.ListeningPort);
        Assert.Null(gateway.GatewayUrl);
        Assert.False(gateway.KeepsResident);
        Assert.False(gateway.Mdns.IsActive);
        Assert.Empty(mdnsPackets);

        using var local = CreateLocalApiClient(transport, host);
        var status = await local.GetFromJsonAsync<JsonObject>("/v1/network/status");
        Assert.NotNull(status);
        Assert.False(status!["enabled"]!.GetValue<bool>());
        Assert.False(status["listening"]!.GetValue<bool>());
        Assert.False(status["mdnsActive"]!.GetValue<bool>());
        Assert.Equal("Studio Desk", status["computerName"]!.GetValue<string>());

        await host.StopAsync();
    }

    [Fact]
    public void Port_selector_never_picks_80_443_ephemeral_or_excluded_ranges()
    {
        Assert.Throws<NodeSettingsException>(() => NetworkSettings.ValidatePort(80));
        Assert.Throws<NodeSettingsException>(() => NetworkSettings.ValidatePort(443));
        Assert.Throws<NodeSettingsException>(() => NetworkSettings.ValidatePort(1023));
        Assert.Throws<NodeSettingsException>(() => NetworkSettings.ValidatePort(0));
        Assert.Throws<NodeSettingsException>(() => NetworkSettings.ValidatePort(70000));

        const string sampleNetsh = """
            Protocol tcp Port Exclusion Ranges

            Start Port    End Port
            ----------    --------
                 18000       25000
                 30000       35000
            """;
        var excluded = GatewayPortSelector.ParseNetshExcludedRanges(sampleNetsh);
        Assert.Equal(2, excluded.Count);
        Assert.True(GatewayPortSelector.IsExcluded(80, excluded));
        Assert.True(GatewayPortSelector.IsExcluded(443, excluded));
        Assert.True(GatewayPortSelector.IsExcluded(20000, excluded));
        Assert.True(GatewayPortSelector.IsExcluded(49152, excluded));
        Assert.False(GatewayPortSelector.IsExcluded(26000, excluded));

        var chosen = GatewayPortSelector.SelectFreePort(IPAddress.Loopback, excludedRanges: excluded);
        Assert.InRange(chosen, GatewayPortSelector.PreferredRangeStart, GatewayPortSelector.PreferredRangeEnd);
        Assert.False(GatewayPortSelector.IsExcluded(chosen, excluded));
    }

    [Fact]
    public async Task Enabling_gateway_persists_port_across_restart_and_proxies_uploads_downloads_and_sse()
    {
        await using var scratch = new ScratchHost();
        await using var photos = await FakeLocalApp.StartAsync(scratch.Paths.Apps, scratch.Paths.State, "photos");
        var mdnsPackets = new List<byte[]>();

        int persistedPort;
        string pairedToken;
        string deviceId;
        string? observedSha;

        // First boot: enable network sharing on 127.0.0.1, pair via SPAKE2, test proxy & streaming.
        {
            var settings = NodeSettings.Load(scratch.Paths.Data);
            var transport = new LoopbackTokenTransport(scratch.Paths.State);
            await using var host = NodeHost.Build(
                new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
                scratch.Paths,
                transport,
                settings,
                mdnsPacketSink: mdnsPackets.Add,
                tailscale: NoTailscaleProvider.Instance,
                defaultComputerName: () => "Test Workstation");
            await host.StartAsync();

            using var local = CreateLocalApiClient(transport, host);
            var policy = TestStageOutputs.PolicyWith(bindAddress: "127.0.0.1", sharedApps: ["photos"], allowEdits: true);
            var policyResp = await local.PutAsJsonAsync("/v1/network/policy", policy.ToJson(), NodeJson.Options);
            Assert.Equal(HttpStatusCode.OK, policyResp.StatusCode);
            var status = await local.GetFromJsonAsync<JsonObject>("/v1/network/status");
            Assert.True(status!["listening"]!.GetValue<bool>());
            persistedPort = status["port"]!.GetValue<int>();
            Assert.InRange(persistedPort, NetworkSettings.MinUnprivilegedPort, NetworkSettings.MaxPreferredPort);
            Assert.NotEqual(80, persistedPort);
            Assert.NotEqual(443, persistedPort);
            Assert.True(host.Services.GetRequiredService<NetworkGatewayService>().KeepsResident);
            Assert.Empty(mdnsPackets); // Still zero mDNS packets until a pairing window opens!

            // Negative case: invalid privileged port rejected loudly.
            var badPortResp = await local.PutAsJsonAsync("/v1/network/settings", new { port = 443 });
            Assert.Equal(HttpStatusCode.BadRequest, badPortResp.StatusCode);

            // Rename computer name and verify persistence.
            var renameResp = await local.PutAsJsonAsync("/v1/network/computer-name", new { computerName = "Home GPU Server" });
            Assert.Equal(HttpStatusCode.OK, renameResp.StatusCode);

            // Open scoped pairing window for photos (view + edit) -> mDNS fires once with computer name, gateway URL, and shared apps.
            var pairPayload = new
            {
                approvedGrants = new object[]
                {
                    Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate.AppView("photos").ToJson(),
                    Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate.AppEdit("photos").ToJson(),
                },
            };
            var pairResp = await local.PostAsJsonAsync("/v1/network/pair", pairPayload, NodeJson.Options);
            Assert.Equal(HttpStatusCode.OK, pairResp.StatusCode);
            var pairJson = await pairResp.Content.ReadFromJsonAsync<JsonObject>();
            var code = pairJson!["code"]!.GetValue<string>();
            Assert.Matches("^[2-9A-HJ-NP-Z]{4}-[2-9A-HJ-NP-Z]{4}$", code);
            Assert.Contains("##", pairJson["qrAscii"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Single(mdnsPackets);
            var mdnsText = Encoding.UTF8.GetString(mdnsPackets[0]);
            Assert.Contains("Home GPU Server", mdnsText, StringComparison.Ordinal);
            Assert.Contains("photos", mdnsText, StringComparison.Ordinal);

            using var gwClient = CreateGatewayHttpsClient(out var getSha, out var getProto);
            var gwBase = $"https://127.0.0.1:{persistedPort}";

            // Negative case: unauthenticated request to /photos/hello is rejected with 401 before touching backend.
            var unauth = await gwClient.GetAsync($"{gwBase}/photos/hello");
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
            Assert.Equal(0, photos.RequestCount);

            // End-to-end RFC 9382 SPAKE2 pairing over HTTPS TLS 1.3.
            var clientSpake = Spake2.StartClient(code);
            var startResp = await gwClient.PostAsJsonAsync($"{gwBase}/pair/start", new
            {
                pA = Convert.ToBase64String(clientSpake.PublicShareA),
                deviceLabel = "iPhone (Safari)",
                deviceKind = "browser",
            });
            Assert.Equal(HttpStatusCode.OK, startResp.StatusCode);
            var startJson = await startResp.Content.ReadFromJsonAsync<JsonObject>();
            var sessionId = startJson!["sessionId"]!.GetValue<string>();
            var pB = Convert.FromBase64String(startJson["pB"]!.GetValue<string>());
            var clientFinish = Spake2.FinishClient(clientSpake, pB);

            var finishResp = await gwClient.PostAsJsonAsync($"{gwBase}/pair/finish", new
            {
                sessionId,
                confirmation = Convert.ToBase64String(clientFinish.ClientConfirmation),
            });
            Assert.Equal(HttpStatusCode.OK, finishResp.StatusCode);
            var finishJson = await finishResp.Content.ReadFromJsonAsync<JsonObject>();
            var serverConf = Convert.FromBase64String(finishJson!["confirmation"]!.GetValue<string>());
            Assert.True(Spake2.VerifyConfirmation(clientFinish.ExpectedServerConfirmation, serverConf));
            deviceId = finishJson["device"]!["id"]!.GetValue<string>();
            observedSha = getSha();
            Assert.Equal(observedSha, finishJson["tlsCertSha256"]!.GetValue<string>());
            Assert.Null(finishJson["token"]);
            pairedToken = Spake2.OpenPairingSecret(clientFinish.SharedKey, sessionId, observedSha!, finishJson["sealedToken"]!.GetValue<string>());
            Assert.Equal(OperatingSystem.IsMacOS() ? SslProtocols.Tls12 : SslProtocols.Tls13, getProto());

            // Authenticated proxy request: injects X-Forwarded-Prefix: /photos and uses local app token (never paired token).
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/hello"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pairedToken);
                var resp = await gwClient.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                var body = await resp.Content.ReadFromJsonAsync<JsonObject>();
                Assert.Equal("/photos", body!["prefix"]!.GetValue<string>());
                Assert.Equal($"Bearer {photos.Token}", photos.LastAuthorization);
                Assert.DoesNotContain(pairedToken, photos.LastAuthorization!, StringComparison.Ordinal);
            }

            // Streaming upload (256 KB).
            var uploadData = new byte[256 * 1024];
            new Random(7).NextBytes(uploadData);
            var expectedUploadSha = Convert.ToHexStringLower(SHA256.HashData(uploadData));
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/photos/upload") { Content = new ByteArrayContent(uploadData) })
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pairedToken);
                var resp = await gwClient.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                var body = await resp.Content.ReadFromJsonAsync<JsonObject>();
                Assert.Equal(uploadData.Length, body!["bytes"]!.GetValue<long>());
                Assert.Equal(expectedUploadSha, body["sha256"]!.GetValue<string>());
                Assert.Equal("/photos", body["prefix"]!.GetValue<string>());
            }

            // Streaming download (128 KB).
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/download"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pairedToken);
                var resp = await gwClient.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                var downloaded = await resp.Content.ReadAsByteArrayAsync();
                Assert.Equal(128 * 1024, downloaded.Length);
            }

            // Streaming SSE (text/event-stream).
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/events"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pairedToken);
                var resp = await gwClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
                Assert.Equal("text/event-stream", resp.Content.Headers.ContentType?.MediaType);
                var sse = await resp.Content.ReadAsStringAsync();
                Assert.Contains("data: event-1 prefix=/photos", sse, StringComparison.Ordinal);
                Assert.Contains("data: event-3 prefix=/photos", sse, StringComparison.Ordinal);
            }

            // Single-app cookie exchange (Path=/photos/) emits ONLY minnex_photos_gw (never minnex_gw without an explicit suite grant).
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/pair/session"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pairedToken);
                req.Content = JsonContent.Create(new { app = "photos" });
                var cookieResp = await gwClient.SendAsync(req);
                Assert.Equal(HttpStatusCode.OK, cookieResp.StatusCode);
                var setCookies = cookieResp.Headers.GetValues("Set-Cookie").ToArray();
                var setCookie = Assert.Single(setCookies, s => s.StartsWith("minnex_photos_gw=", StringComparison.Ordinal));
                Assert.Contains("path=/photos/", setCookie, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("httponly", setCookie, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("secure", setCookie, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(setCookies, s => s.StartsWith("minnex_gw=", StringComparison.Ordinal));

                using var cookieReq = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/hello");
                cookieReq.Headers.Add("Cookie", $"minnex_photos_gw={pairedToken}");
                var okByCookie = await gwClient.SendAsync(cookieReq);
                Assert.Equal(HttpStatusCode.OK, okByCookie.StatusCode);
            }

            // Negative case: traversal and unknown app routes rejected.
            foreach (var badRoute in new[] { "/photos/%2e%2e/secret", "/unknownapp/hello", "//photos/hello" })
            {
                using var badReq = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}{badRoute}");
                badReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pairedToken);
                var badResp = await gwClient.SendAsync(badReq);
                Assert.Equal(HttpStatusCode.BadRequest, badResp.StatusCode);
            }

            await host.StopAsync();
        }

        // Second boot (restart): must bind the exact same persisted port, preserve computerName, and enforce revocation!
        {
            var settings = NodeSettings.Load(scratch.Paths.Data);
            Assert.True(settings.Network.Enabled);
            Assert.Equal(persistedPort, settings.Network.Port);

            var transport = new LoopbackTokenTransport(scratch.Paths.State);
            await using var host = NodeHost.Build(
                new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
                scratch.Paths,
                transport,
                settings,
                tailscale: NoTailscaleProvider.Instance,
                mdnsPacketSink: mdnsPackets.Add);
            await host.StartAsync();

            var gateway = host.Services.GetRequiredService<NetworkGatewayService>();
            Assert.True(gateway.IsListening);
            Assert.Equal(persistedPort, gateway.ListeningPort);
            Assert.Equal("Home GPU Server", gateway.StateStore.ComputerName);

            using var gwClient = CreateGatewayHttpsClient(out _, out _);
            var gwBase = $"https://127.0.0.1:{persistedPort}";

            // Previously paired token still works after restart.
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/hello"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pairedToken);
                Assert.Equal(HttpStatusCode.OK, (await gwClient.SendAsync(req)).StatusCode);
            }

            // Immediate per-device revocation via DELETE /v1/network/devices/{id}.
            using var local = CreateLocalApiClient(transport, host);
            var revokeResp = await local.DeleteAsync($"/v1/network/devices/{deviceId}");
            Assert.Equal(HttpStatusCode.OK, revokeResp.StatusCode);

            // Negative case: revoked token is rejected immediately with 401 unauthorized.
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/hello"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pairedToken);
                var revoked = await gwClient.SendAsync(req);
                Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
            }

            await host.StopAsync();
        }
    }

    [Fact]
    public async Task Sixth_pairing_attempt_after_five_wrong_tries_is_rejected_and_closes_mdns()
    {
        await using var scratch = new ScratchHost();
        var mdnsPackets = new List<byte[]>();
        var settings = NodeSettings.Load(scratch.Paths.Data);
        var transport = new LoopbackTokenTransport(scratch.Paths.State);
        await using var host = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            scratch.Paths,
            transport,
            settings,
            tailscale: NoTailscaleProvider.Instance,
            mdnsPacketSink: mdnsPackets.Add);
        await host.StartAsync();

        using var local = CreateLocalApiClient(transport, host);
        var policy = TestStageOutputs.PolicyWith(bindAddress: "127.0.0.1", sharedApps: ["photos"]);
        Assert.Equal(HttpStatusCode.OK, (await local.PutAsJsonAsync("/v1/network/policy", policy.ToJson(), NodeJson.Options)).StatusCode);
        var pairResp = await local.PostAsync("/v1/network/pair", new StringContent("{}", Encoding.UTF8, "application/json"));
        var pairJson = await pairResp.Content.ReadFromJsonAsync<JsonObject>();
        var realCode = pairJson!["code"]!.GetValue<string>();
        var port = host.Services.GetRequiredService<NetworkGatewayService>().ListeningPort!.Value;
        var gateway = host.Services.GetRequiredService<NetworkGatewayService>();
        Assert.True(gateway.Mdns.IsActive);

        using var gwClient = CreateGatewayHttpsClient(out _, out _);
        var gwBase = $"https://127.0.0.1:{port}";

        // Five wrong SPAKE2 tries: 1..4 -> 403 invalid_pairing_code, 5th -> 429 pairing_locked.
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var wrongClient = Spake2.StartClient("AAAA-BBBB");
            var start = await gwClient.PostAsJsonAsync($"{gwBase}/pair/start", new
            {
                pA = Convert.ToBase64String(wrongClient.PublicShareA),
                deviceLabel = $"BadTry-{attempt}",
                deviceKind = "browser",
            });
            Assert.Equal(HttpStatusCode.OK, start.StatusCode);
            var startJson = await start.Content.ReadFromJsonAsync<JsonObject>();
            var pB = Convert.FromBase64String(startJson!["pB"]!.GetValue<string>());
            var wrongFinish = Spake2.FinishClient(wrongClient, pB);

            var finish = await gwClient.PostAsJsonAsync($"{gwBase}/pair/finish", new
            {
                sessionId = startJson["sessionId"]!.GetValue<string>(),
                confirmation = Convert.ToBase64String(wrongFinish.ClientConfirmation),
            });
            Assert.Equal(attempt == 5 ? HttpStatusCode.TooManyRequests : HttpStatusCode.Forbidden, finish.StatusCode);
        }

        // Session is now closed and mDNS stopped immediately!
        Assert.False(gateway.Mdns.IsActive);
        Assert.False(gateway.Pairing.GetStatus().Active);

        // 6th attempt even with the REAL code is rejected loudly with 403 pairing_closed.
        var sixth = Spake2.StartClient(realCode);
        var sixthResp = await gwClient.PostAsJsonAsync($"{gwBase}/pair/start", new
        {
            pA = Convert.ToBase64String(sixth.PublicShareA),
            deviceLabel = "SixthAttempt",
            deviceKind = "browser",
        });
        Assert.Equal(HttpStatusCode.Forbidden, sixthResp.StatusCode);
        var sixthBody = await sixthResp.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal("pairing_closed", sixthBody!["error"]!["code"]!.GetValue<string>());

        await host.StopAsync();
    }

    [Fact]
    public async Task Mobile_bootstrap_serves_valid_mobileconfig_on_local_ca_and_skips_it_on_tailscale()
    {
        // 1. Plain LAN (local CA): serves valid Apple .mobileconfig and SAN leaf certificate.
        await using (var scratch = new ScratchHost())
        {
            var settings = NodeSettings.Load(scratch.Paths.Data);
            settings.SecurityPolicy = TestStageOutputs.PolicyWith(bindAddress: "127.0.0.1", sharedApps: ["photos"]);
            settings.Save(scratch.Paths.Data);
            var transport = new LoopbackTokenTransport(scratch.Paths.State);
            await using var host = NodeHost.Build(
                new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
                scratch.Paths,
                transport,
                settings,
                mdnsPacketSink: _ => { },
                tailscale: NoTailscaleProvider.Instance,
                defaultComputerName: () => "Plain LAN Mac");
            await host.StartAsync();

            var gateway = host.Services.GetRequiredService<NetworkGatewayService>();
            Assert.Equal("local-ca", gateway.TlsMode);
            Assert.False(gateway.TrustedByDefault);

            // Private CA key exists in state/tls/ca-key.pem (0600 on Unix).
            var caKeyPath = Path.Combine(scratch.Paths.State, "tls", "ca-key.pem");
            var leafCertPath = Path.Combine(scratch.Paths.State, "tls", "leaf-cert.pem");
            Assert.True(File.Exists(caKeyPath));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(caKeyPath));

            using var leafCert = X509CertificateLoader.LoadCertificateFromFile(leafCertPath);
            var sanExt = leafCert.Extensions["2.5.29.17"];
            Assert.NotNull(sanExt);
            var sanText = sanExt!.Format(multiLine: false);
            Assert.Contains("localhost", sanText, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("127.0.0.1", sanText, StringComparison.Ordinal);

            using var gwClient = CreateGatewayHttpsClient(out _, out _);
            var gwBase = $"https://127.0.0.1:{gateway.ListeningPort}";

            var pairHtml = await gwClient.GetStringAsync($"{gwBase}/pair");
            Assert.Contains("/pair/ca.mobileconfig", pairHtml, StringComparison.Ordinal);
            Assert.Contains("Open", pairHtml, StringComparison.Ordinal);

            var mcResp = await gwClient.GetAsync($"{gwBase}/pair/ca.mobileconfig");
            Assert.Equal(HttpStatusCode.OK, mcResp.StatusCode);
            Assert.Equal(MobileConfigGenerator.ContentType, mcResp.Content.Headers.ContentType?.MediaType);
            var mcXml = await mcResp.Content.ReadAsStringAsync();
            var doc = XDocument.Parse(mcXml);
            Assert.Contains("com.apple.security.root", mcXml, StringComparison.Ordinal);
            Assert.Contains("Plain LAN Mac", mcXml, StringComparison.Ordinal);
            var dataNode = doc.Descendants("data").FirstOrDefault();
            Assert.NotNull(dataNode);
            var embeddedDer = Convert.FromBase64String(dataNode!.Value);
            using var embeddedCert = X509CertificateLoader.LoadCertificate(embeddedDer);
            using var caCert = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(scratch.Paths.State, "tls", "ca-cert.pem"));
            Assert.Equal(caCert.Thumbprint, embeddedCert.Thumbprint);

            await host.StopAsync();
        }

        // 2. Trusted Tailscale certificate active: skips .mobileconfig prompt and returns 404 on /pair/ca.mobileconfig.
        await using (var scratch = new ScratchHost())
        {
            var settings = NodeSettings.Load(scratch.Paths.Data);
            settings.SecurityPolicy = TestStageOutputs.PolicyWith(bindAddress: "127.0.0.1", tailscaleEnabled: true, sharedApps: ["photos"]);
            settings.Save(scratch.Paths.Data);
            var transport = new LoopbackTokenTransport(scratch.Paths.State);
            await using var host = NodeHost.Build(
                new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
                scratch.Paths,
                transport,
                settings,
                mdnsPacketSink: _ => { },
                tailscale: new FakeTailscaleProvider("workstation.tailnet.example"),
                defaultComputerName: () => "Tailscale Host");
            await host.StartAsync();

            var gateway = host.Services.GetRequiredService<NetworkGatewayService>();
            Assert.Equal("tailscale", gateway.TlsMode);
            Assert.True(gateway.TrustedByDefault);

            using var gwClient = CreateGatewayHttpsClient(out _, out _);
            var gwBase = $"https://127.0.0.1:{gateway.ListeningPort}";

            var pairHtml = await gwClient.GetStringAsync($"{gwBase}/pair");
            Assert.DoesNotContain("/pair/ca.mobileconfig", pairHtml, StringComparison.Ordinal);
            Assert.Contains("No certificate profile is needed", pairHtml, StringComparison.Ordinal);

            var mcResp = await gwClient.GetAsync($"{gwBase}/pair/ca.mobileconfig");
            Assert.Equal(HttpStatusCode.NotFound, mcResp.StatusCode);

            await host.StopAsync();
        }
    }

    [Fact]
    public async Task Pair_cli_prints_working_ascii_qr_and_code_and_fails_cleanly_when_stopped()
    {
        await using var scratch = new ScratchHost();
        string? TestEnv(string name) => name switch
        {
            "MINNEX_APPS_DIR" => scratch.Paths.Apps,
            "MINNEX_LOCAL_ROOT" => Path.Combine(scratch.Root, "local"),
            _ => null,
        };

        // Negative case: when Minnex.Node is not running, minnex-node pair exits 1 loudly.
        var errStopped = new StringWriter();
        var exitStopped = await PairCommand.Run(["--data", scratch.Paths.Data], new StringWriter(), errStopped, TestEnv);
        Assert.Equal(1, exitStopped);
        Assert.Contains("not running", errStopped.ToString(), StringComparison.OrdinalIgnoreCase);

        // Start host with explicit shared app and run minnex-node pair -> prints working ASCII QR and 8-char code that pairs via SPAKE2.
        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.SecurityPolicy = TestStageOutputs.PolicyWith(bindAddress: "127.0.0.1", sharedApps: ["photos"]);
        settings.Save(scratch.Paths.Data);
        var transport = new LoopbackTokenTransport(scratch.Paths.State);
        await using var host = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            scratch.Paths,
            transport,
            settings,
            mdnsPacketSink: _ => { },
            tailscale: NoTailscaleProvider.Instance,
            defaultComputerName: () => "CLI Pair Host");
        await host.StartAsync();

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await PairCommand.Run(["--data", scratch.Paths.Data], stdout, stderr, TestEnv);
        Assert.Equal(0, exit);
        var text = stdout.ToString();
        Assert.Contains("CLI Pair Host", text, StringComparison.Ordinal);
        Assert.Contains("##", text, StringComparison.Ordinal);
        var codeMatch = Regex.Match(text, @"Pairing code:\s+([2-9A-HJ-NP-Z]{4}-[2-9A-HJ-NP-Z]{4})");
        Assert.True(codeMatch.Success, text);
        var code = codeMatch.Groups[1].Value;

        // Prove the code printed by `minnex-node pair` actually completes SPAKE2 against the live gateway!
        var port = host.Services.GetRequiredService<NetworkGatewayService>().ListeningPort!.Value;
        using var gwClient = CreateGatewayHttpsClient(out _, out _);
        var clientSpake = Spake2.StartClient(code);
        var start = await gwClient.PostAsJsonAsync($"https://127.0.0.1:{port}/pair/start", new
        {
            pA = Convert.ToBase64String(clientSpake.PublicShareA),
            deviceLabel = "CLI Verified Client",
            deviceKind = "desktop",
        });
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var startJson = await start.Content.ReadFromJsonAsync<JsonObject>();
        var finishData = Spake2.FinishClient(clientSpake, Convert.FromBase64String(startJson!["pB"]!.GetValue<string>()));
        var finish = await gwClient.PostAsJsonAsync($"https://127.0.0.1:{port}/pair/finish", new
        {
            sessionId = startJson["sessionId"]!.GetValue<string>(),
            confirmation = Convert.ToBase64String(finishData.ClientConfirmation),
        });
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);

        await host.StopAsync();
    }

    [Fact]
    public async Task Custom_tls_certificate_skips_mobileconfig_and_resident_mode_prevents_idle_exit()
    {
        await using var scratch = new ScratchHost();

        // Generate a custom PEM certificate and key inside the scratch directory.
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddIpAddress(IPAddress.Loopback);
        req.CertificateExtensions.Add(san.Build());
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30));
        var certPath = Path.Combine(scratch.Root, "custom-cert.pem");
        var keyPath = Path.Combine(scratch.Root, "custom-key.pem");
        File.WriteAllText(certPath, cert.ExportCertificatePem() + "\n");
        File.WriteAllText(keyPath, key.ExportPkcs8PrivateKeyPem() + "\n");

        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.SecurityPolicy = TestStageOutputs.PolicyWith(
            bindAddress: "127.0.0.1",
            tlsCertPath: certPath,
            tlsKeyPath: keyPath,
            sharedApps: ["photos"]);
        settings.Save(scratch.Paths.Data);

        var transport = new LoopbackTokenTransport(scratch.Paths.State);
        await using var host = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.FromMilliseconds(250) },
            scratch.Paths,
            transport,
            settings,
            mdnsPacketSink: _ => { },
            tailscale: NoTailscaleProvider.Instance,
            defaultComputerName: () => "Custom TLS Node");
        await host.StartAsync();

        var gateway = host.Services.GetRequiredService<NetworkGatewayService>();
        Assert.Equal("custom", gateway.TlsMode);
        Assert.True(gateway.TrustedByDefault);
        Assert.True(gateway.KeepsResident);

        // Wait past the 250ms idle timeout: host must remain alive while network sharing is enabled.
        await Task.Delay(500);
        Assert.False(host.Lifetime.ApplicationStopping.IsCancellationRequested);

        using var gwClient = CreateGatewayHttpsClient(out _, out _);
        var mcResp = await gwClient.GetAsync($"https://127.0.0.1:{gateway.ListeningPort}/pair/ca.mobileconfig");
        Assert.Equal(HttpStatusCode.NotFound, mcResp.StatusCode);

        await host.StopAsync();
    }

    [Fact]
    public void Platform_tls_switch_keeps_network_framework_disabled_on_macos()
    {
        var hadPrevious = AppContext.TryGetSwitch(TlsDefaults.MacOsNetworkFrameworkSwitch, out var previous);
        try
        {
            AppContext.SetSwitch(TlsDefaults.MacOsNetworkFrameworkSwitch, false);
            TlsDefaults.ConfigurePlatformTls(isMacOs: false);
            Assert.True(AppContext.TryGetSwitch(TlsDefaults.MacOsNetworkFrameworkSwitch, out var afterNonMac));
            Assert.False(afterNonMac);

            // Even if previously turned on, ConfigurePlatformTls must keep UseNetworkFramework disabled on .NET 10 macOS
            // to avoid dotnet/runtime#136439 (SIGABRT in SafeDeleteNwContext callback after Dispose).
            AppContext.SetSwitch(TlsDefaults.MacOsNetworkFrameworkSwitch, true);
            TlsDefaults.ConfigurePlatformTls(isMacOs: true);
            Assert.True(AppContext.TryGetSwitch(TlsDefaults.MacOsNetworkFrameworkSwitch, out var afterMac));
            Assert.False(afterMac);
        }
        finally
        {
            AppContext.SetSwitch(TlsDefaults.MacOsNetworkFrameworkSwitch, hadPrevious && previous);
        }
    }

    [Fact]
    public async Task Gateway_tls_negotiates_http2_with_multiplexed_client()
    {
        await using var scratch = new ScratchHost();
        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.SecurityPolicy = TestStageOutputs.PolicyWith(bindAddress: "127.0.0.1", sharedApps: ["photos"]);
        settings.Save(scratch.Paths.Data);

        var transport = new LoopbackTokenTransport(scratch.Paths.State);
        await using var host = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            scratch.Paths,
            transport,
            settings,
            mdnsPacketSink: _ => { },
            tailscale: NoTailscaleProvider.Instance,
            defaultComputerName: () => "HTTP2 Gateway Node");
        await host.StartAsync();

        var gateway = host.Services.GetRequiredService<NetworkGatewayService>();
        Assert.NotNull(gateway.ListeningPort);
        Assert.NotNull(gateway.ServerCertSha256);

        var expectedSha = Convert.FromHexString(gateway.ServerCertSha256);
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            EnableMultipleHttp2Connections = true,
            SslOptions = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = SslProtocols.None,
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    cert is not null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(cert.GetRawCertData()), expectedSha),
            },
        };
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri($"https://127.0.0.1:{gateway.ListeningPort}"),
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };

        var concurrent = Enumerable.Range(0, 8).Select(async _ =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/pair/info")
            {
                Version = client.DefaultRequestVersion,
                VersionPolicy = client.DefaultVersionPolicy,
            };
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            return resp.Version;
        });
        var versions = await Task.WhenAll(concurrent);
        Assert.All(versions, version => Assert.Equal(HttpVersion.Version20, version));

        await host.StopAsync();
    }
}
