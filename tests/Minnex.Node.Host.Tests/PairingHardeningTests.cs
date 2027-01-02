using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Dashboard;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Packs;
using Minnex.Node.Host.Tray;
using Minnex.Node.Host.Transports;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Minnex.Node.Host.Tests;

/// <summary>
/// Regression tests for dashboard and peer-pairing hardening: SPAKE2-bound certificate pin and
/// token, detached stdio, the countdown request storm, strict toggles, the shared settings lock, closing the pairing
/// window with network sharing, gateway error isolation, the local pipe options, and 400 on a non-JSON ui/open.
/// Every listener in this file binds 127.0.0.1 only.
/// </summary>
public class PairingHardeningTests
{
    const string PeerCode = "MXMX-2345";

    sealed class Scratch : IAsyncDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("mxn-pairh-").FullName;
        public NodePaths Paths { get; }

        public Scratch()
        {
            Paths = new NodePaths(
                Path.Combine(Root, "data"), Path.Combine(Root, "cache"), Path.Combine(Root, "logs"),
                Path.Combine(Root, "state"), Path.Combine(Root, "apps"));
            Paths.EnsureCreated();
            Directory.CreateDirectory(Path.Combine(Root, "autostart"));
        }

        public AutostartEnvironment Autostart() => new("windows", Path.Combine(Root, "autostart"), Path.Combine(Root, "minnex-node.exe"));

        public ValueTask DisposeAsync()
        {
            try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return ValueTask.CompletedTask;
        }
    }

    sealed class NoTailscale : ITailscaleCertProvider
    {
        public static readonly NoTailscale Instance = new();
        public (string DnsName, string CertPemPath, string KeyPemPath)? TryAcquireCertificate(string tlsDir) => null;
    }

    sealed class LocalHost : IAsyncDisposable
    {
        public required WebApplication App { get; init; }
        public required HttpClient Client { get; init; }

        public static async Task<LocalHost> StartAsync(Scratch scratch)
        {
            var transport = new LoopbackTokenTransport(scratch.Paths.State);
            var app = NodeHost.Build(
                new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
                scratch.Paths,
                transport,
                NodeSettings.Load(scratch.Paths.Data),
                mdnsPacketSink: _ => { },
                tailscale: NoTailscale.Instance,
                autostartEnvironment: scratch.Autostart(),
                defaultComputerName: () => "Pairing Box");
            await app.StartAsync();
            var client = new HttpClient { BaseAddress = new Uri(transport.Started(app).Url!) };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", transport.Token);
            return new LocalHost { App = app, Client = client };
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await App.StopAsync();
            await App.DisposeAsync();
        }
    }

    public enum PeerMode
    {
        Honest,
        ReportForeignCert,
        OmitCert,
        PlaintextTokenOnly,
        SealUnderForeignCert,
        InvalidPublicShare,
    }

    /// <summary>
    /// A loopback HTTPS stand-in for a remote Node (or a LAN MITM) that runs the server side of SPAKE2 with
    /// <see cref="PeerCode"/> and then misbehaves on /pair/finish according to <see cref="PeerMode"/>.
    /// </summary>
    sealed class FakePeer : IAsyncDisposable
    {
        public const string Token = "peer-token-0123456789abcdef";
        public static readonly string ForeignCertSha = Convert.ToHexStringLower(SHA256.HashData("the real node's certificate"u8));

        readonly WebApplication _app;
        readonly X509Certificate2 _cert;
        public string CertSha { get; }
        public int Port { get; }

        FakePeer(WebApplication app, X509Certificate2 cert, int port)
        {
            _app = app;
            _cert = cert;
            Port = port;
            CertSha = Convert.ToHexStringLower(cert.GetCertHash(HashAlgorithmName.SHA256));
        }

        public string PairUrl => $"https://127.0.0.1:{Port}/pair?code={PeerCode}";

        public static async Task<FakePeer> StartAsync(PeerMode mode)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest("CN=fake-peer", key, HashAlgorithmName.SHA256);
            var san = new SubjectAlternativeNameBuilder();
            san.AddIpAddress(IPAddress.Loopback);
            req.CertificateExtensions.Add(san.Build());
            using var ephemeral = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
            var cert = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pkcs12), null);
            var certSha = Convert.ToHexStringLower(cert.GetCertHash(HashAlgorithmName.SHA256));

            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => l.UseHttps(cert)));
            var app = builder.Build();
            var sessions = new ConcurrentDictionary<string, Spake2.ServerChallenge>();

            app.MapPost("/pair/start", async (HttpContext ctx) =>
            {
                var body = await ctx.Request.ReadFromJsonAsync<JsonObject>();
                var challenge = Spake2.RespondServer(PeerCode, Convert.FromBase64String((string)body!["pA"]!));
                var sessionId = "hs_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
                sessions[sessionId] = challenge;
                var pB = mode == PeerMode.InvalidPublicShare
                    ? Convert.ToBase64String(new byte[] { 0x04 }.Concat(new byte[64]).ToArray())
                    : Convert.ToBase64String(challenge.PublicShareB);
                return Results.Json(new { sessionId, pB });
            });

            app.MapPost("/pair/finish", async (HttpContext ctx) =>
            {
                var body = await ctx.Request.ReadFromJsonAsync<JsonObject>();
                var sessionId = (string)body!["sessionId"]!;
                var challenge = sessions[sessionId];
                if (!Spake2.VerifyConfirmation(challenge.ExpectedClientConfirmation, Convert.FromBase64String((string)body["confirmation"]!)))
                    return Results.Json(new { error = new { code = "invalid_pairing_code", message = "bad" } }, statusCode: 403);
                var confirmation = Convert.ToBase64String(challenge.ServerConfirmation);
                return mode switch
                {
                    PeerMode.ReportForeignCert => Results.Json(new
                    {
                        confirmation,
                        tlsCertSha256 = ForeignCertSha,
                        sealedToken = Spake2.SealPairingSecret(challenge.SharedKey, sessionId, ForeignCertSha, Token),
                    }),
                    PeerMode.OmitCert => Results.Json(new
                    {
                        confirmation,
                        sealedToken = Spake2.SealPairingSecret(challenge.SharedKey, sessionId, certSha, Token),
                    }),
                    PeerMode.PlaintextTokenOnly => Results.Json(new { confirmation, token = Token, tlsCertSha256 = certSha }),
                    PeerMode.SealUnderForeignCert => Results.Json(new
                    {
                        confirmation,
                        tlsCertSha256 = certSha,
                        sealedToken = Spake2.SealPairingSecret(challenge.SharedKey, sessionId, ForeignCertSha, Token),
                    }),
                    _ => Results.Json(new
                    {
                        confirmation,
                        tlsCertSha256 = certSha,
                        sealedToken = Spake2.SealPairingSecret(challenge.SharedKey, sessionId, certSha, Token),
                    }),
                };
            });

            await app.StartAsync();
            var port = new Uri(NodeTransports.ListenAddress(app)).Port;
            return new FakePeer(app, cert, port);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _cert.Dispose();
        }
    }

    // ---- SPAKE2-bound certificate pin and token -------------------------------------------------------------

    [Fact]
    public void Sealed_pairing_token_opens_only_with_the_same_session_key_session_and_certificate()
    {
        var key = RandomNumberGenerator.GetBytes(16);
        var sha = Convert.ToHexStringLower(SHA256.HashData("cert"u8));
        var sealedToken = Spake2.SealPairingSecret(key, "hs_1", sha, "secret-token");

        Assert.DoesNotContain("secret-token", Encoding.UTF8.GetString(Convert.FromBase64String(sealedToken)), StringComparison.Ordinal);
        Assert.Equal("secret-token", Spake2.OpenPairingSecret(key, "hs_1", sha, sealedToken));

        var otherSha = Convert.ToHexStringLower(SHA256.HashData("mitm"u8));
        Assert.ThrowsAny<CryptographicException>(() => Spake2.OpenPairingSecret(key, "hs_1", otherSha, sealedToken));
        Assert.ThrowsAny<CryptographicException>(() => Spake2.OpenPairingSecret(key, "hs_2", sha, sealedToken));
        Assert.ThrowsAny<CryptographicException>(() => Spake2.OpenPairingSecret(RandomNumberGenerator.GetBytes(16), "hs_1", sha, sealedToken));

        var tampered = Convert.FromBase64String(sealedToken);
        tampered[^1] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() => Spake2.OpenPairingSecret(key, "hs_1", sha, Convert.ToBase64String(tampered)));
        Assert.ThrowsAny<CryptographicException>(() => Spake2.OpenPairingSecret(key, "hs_1", "not-hex", sealedToken));
        Assert.Throws<ArgumentException>(() => Spake2.SealPairingSecret(key, "hs_1", "ABC", "x"));
    }

    [Fact]
    public void Pairing_manager_seals_the_token_under_Ke_and_refuses_to_pair_without_a_certificate_digest()
    {
        using var scratch = new TempDir();
        var manager = new PairingManager(new NetworkStateStore(scratch.Path, TimeProvider.System, () => "Box"));
        var sha = Convert.ToHexStringLower(SHA256.HashData("gateway-cert"u8));

        var window = manager.OpenWindow(usageMode: Tjalve.Minnex.Storage.Security.InviteUsageModes.MultiDeviceWindow);
        var client = Spake2.StartClient(window.Code);
        var start = manager.StartHandshake(Convert.ToBase64String(client.PublicShareA), "Peer", "node");
        var finished = Spake2.FinishClient(client, Convert.FromBase64String(start.PublicShareBBase64));
        var result = manager.FinishHandshake(start.SessionId, Convert.ToBase64String(finished.ClientConfirmation), sha);

        Assert.Equal(sha, result.ServerCertSha256);
        Assert.Equal(result.Token, Spake2.OpenPairingSecret(finished.SharedKey, start.SessionId, sha, result.SealedTokenBase64));

        var client2 = Spake2.StartClient(window.Code);
        var start2 = manager.StartHandshake(Convert.ToBase64String(client2.PublicShareA), "Peer 2", "node");
        var finished2 = Spake2.FinishClient(client2, Convert.FromBase64String(start2.PublicShareBBase64));
        var refused = Assert.Throws<PairingManager.PairingException>(() =>
            manager.FinishHandshake(start2.SessionId, Convert.ToBase64String(finished2.ClientConfirmation), null));
        Assert.Equal("tls_unavailable", refused.Code);

        // Single-use invite (default) automatically closes after the first successful redemption.
        var singleWindow = manager.OpenWindow();
        var singleClient = Spake2.StartClient(singleWindow.Code);
        var singleStart = manager.StartHandshake(Convert.ToBase64String(singleClient.PublicShareA), "Single Peer", "node", singleWindow.InviteId);
        var singleFin = Spake2.FinishClient(singleClient, Convert.FromBase64String(singleStart.PublicShareBBase64));
        _ = manager.FinishHandshake(singleStart.SessionId, Convert.ToBase64String(singleFin.ClientConfirmation), sha);
        Assert.Throws<PairingManager.PairingException>(() =>
            manager.StartHandshake(Convert.ToBase64String(singleClient.PublicShareA), "Second Peer", "node", singleWindow.InviteId));
    }

    [Theory]
    [InlineData(PeerMode.ReportForeignCert, 502, "tls_mismatch")]
    [InlineData(PeerMode.SealUnderForeignCert, 502, "tls_mismatch")]
    [InlineData(PeerMode.OmitCert, 502, "invalid_peer_response")]
    [InlineData(PeerMode.PlaintextTokenOnly, 502, "invalid_peer_response")]
    [InlineData(PeerMode.InvalidPublicShare, 502, "invalid_peer_response")]
    public async Task Pool_pairing_rejects_peers_that_do_not_bind_cert_and_token_to_SPAKE2(PeerMode mode, int status, string code)
    {
        await using var scratch = new Scratch();
        await using var peer = await FakePeer.StartAsync(mode);
        await using var host = await LocalHost.StartAsync(scratch);

        using var resp = await host.Client.PostAsJsonAsync("/v1/pool/pair", new { pairUrl = peer.PairUrl, id = "peer_rejected" });
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(status == (int)resp.StatusCode, body);
        Assert.Equal(code, (string?)JsonNode.Parse(body)!["error"]!["code"]);

        var nodes = JsonNode.Parse(await host.Client.GetStringAsync("/v1/pool/nodes"))!["items"]!.AsArray();
        Assert.DoesNotContain(nodes, n => (string?)n!["id"] == "peer_rejected");
    }

    [Fact]
    public async Task Pool_pairing_pins_the_SPAKE2_bound_certificate_of_an_honest_peer()
    {
        await using var scratch = new Scratch();
        await using var peer = await FakePeer.StartAsync(PeerMode.Honest);
        await using var host = await LocalHost.StartAsync(scratch);

        // Seed an unrelated outbound peer first to verify /v1/pool/pair merges atomically without clobbering existing peers.
        using (var seedResp = await host.Client.PatchAsync(
            "/v1/network/policy",
            new StringContent("""
            {
              "outboundPeers": {
                "peer_existing": {
                  "peerId": "peer_existing",
                  "label": "Existing Peer",
                  "enabled": true,
                  "allowedApps": ["study"],
                  "allowedDataCategories": ["public_corpus"]
                }
              }
            }
            """, Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.OK, seedResp.StatusCode);
        }

        using var resp = await host.Client.PostAsJsonAsync("/v1/pool/pair", new { pairUrl = peer.PairUrl, id = "peer_honest" });
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == HttpStatusCode.Created, body);

        var statePath = Directory.GetFiles(scratch.Root, "compute-pool.json", SearchOption.AllDirectories).Single();
        var persisted = JsonNode.Parse(File.ReadAllText(statePath))!["peers"]!.AsArray().Single(p => (string?)p!["id"] == "peer_honest")!;
        Assert.Equal(peer.CertSha, (string?)persisted["tlsCertSha256"]);
        Assert.Equal(FakePeer.Token, (string?)persisted["bearerToken"]);

        var policyAfterFirstPair = Tjalve.Minnex.Storage.Security.SecurityPolicy.FromJson(
            await host.Client.GetFromJsonAsync<JsonObject>("/v1/network/policy"));
        Assert.True(policyAfterFirstPair.Capabilities.SendCompute.Enabled);
        var honestPolicy = policyAfterFirstPair.OutboundPeers["peer_honest"];
        Assert.True(honestPolicy.Enabled);
        Assert.Equal(Tjalve.Minnex.Storage.Security.ScopeAllowList.Of(["photos"]), honestPolicy.AllowedApps);
        Assert.Equal(Tjalve.Minnex.Storage.Security.ScopeAllowList.Of([Tjalve.Minnex.Storage.Security.DataCategories.MediaVision]), honestPolicy.AllowedDataCategories);
        Assert.Equal(1, honestPolicy.PeerGeneration);
        Assert.True(policyAfterFirstPair.OutboundPeers.ContainsKey("peer_existing"));
        Assert.Equal(Tjalve.Minnex.Storage.Security.ScopeAllowList.Of(["study"]), policyAfterFirstPair.OutboundPeers["peer_existing"].AllowedApps);

        // Re-pairing the same peer rotates PeerGeneration monotonically (1 -> 2) inside _lifecycleGate.
        using var repairResp = await host.Client.PostAsJsonAsync("/v1/pool/pair", new { pairUrl = peer.PairUrl, id = "peer_honest" });
        Assert.Equal(HttpStatusCode.Created, repairResp.StatusCode);
        var policyAfterRepair = Tjalve.Minnex.Storage.Security.SecurityPolicy.FromJson(
            await host.Client.GetFromJsonAsync<JsonObject>("/v1/network/policy"));
        Assert.Equal(2, policyAfterRepair.OutboundPeers["peer_honest"].PeerGeneration);
        Assert.True(policyAfterRepair.OutboundPeers.ContainsKey("peer_existing"));
    }

    // ---- detached host never shares the caller's stdio ------------------------------------------------------

    [Fact]
    public void Detached_host_start_info_never_inherits_the_callers_stdio()
    {
        var posix = OpenCommand.BuildDetachedStartInfo("/opt/minnex/minnex-node", ["--data", "/d d"], windows: false);
        Assert.Equal("/bin/sh", posix.FileName);
        Assert.Equal(["-c", OpenCommand.PosixDetachScript, "/opt/minnex/minnex-node", "--data", "/d d"], posix.ArgumentList);
        Assert.Contains("</dev/null", OpenCommand.PosixDetachScript, StringComparison.Ordinal);
        Assert.Contains(">/dev/null 2>&1", OpenCommand.PosixDetachScript, StringComparison.Ordinal);
        Assert.False(posix.UseShellExecute);

        var win = OpenCommand.BuildDetachedStartInfo(@"C:\minnex\minnex-node.exe", ["--data", @"C:\d d"], windows: true);
        Assert.Equal(@"C:\minnex\minnex-node.exe", win.FileName);
        Assert.True(win.RedirectStandardInput);
        Assert.True(win.RedirectStandardOutput);
        Assert.True(win.RedirectStandardError);
        Assert.True(win.CreateNoWindow);
        Assert.False(win.UseShellExecute);
        Assert.Equal(["--data", @"C:\d d"], win.ArgumentList);
    }

    // ---- countdown request storm ----------------------------------------------------------------------------

    [Fact]
    public void Dashboard_countdown_rounds_up_and_refreshes_once_per_expiry_asynchronously()
    {
        var js = DashboardAssets.ScriptJs;
        Assert.Contains("Math.ceil((targetMs - Date.now()) / 1000)", js, StringComparison.Ordinal);
        Assert.DoesNotContain("Math.floor((targetMs - Date.now()) / 1000)", js, StringComparison.Ordinal);
        var tick = js[js.IndexOf("function updateCountdown", StringComparison.Ordinal)..];
        tick = tick[..tick.IndexOf("function renderPairAndDevices", StringComparison.Ordinal)];
        Assert.Contains("expiredRefreshFor !== expiresIso", tick, StringComparison.Ordinal);
        Assert.Contains("window.setTimeout(refreshAll", tick, StringComparison.Ordinal);
        Assert.DoesNotContain("refreshAll();", tick, StringComparison.Ordinal);
    }

    // ---- strict request bodies --------------------------------------------------------------------------

    [Fact]
    public async Task Toggles_without_enabled_return_400_and_change_nothing()
    {
        await using var scratch = new Scratch();
        await using var host = await LocalHost.StartAsync(scratch);
        var before = JsonNode.Parse(await host.Client.GetStringAsync("/v1/controls"))!.ToJsonString();

        foreach (var (method, path) in new[]
        {
            (HttpMethod.Put, "/v1/controls/autostart"),
            (HttpMethod.Put, "/v1/controls/remote-compute"),
            (HttpMethod.Put, "/v1/tray"),
            (HttpMethod.Patch, "/v1/pool/nodes/peer_x"),
        })
        {
            using var req = new HttpRequestMessage(method, path) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            using var resp = await host.Client.SendAsync(req);
            Assert.True(resp.StatusCode == HttpStatusCode.BadRequest, $"{method} {path}: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
        }

        Assert.Equal(before, JsonNode.Parse(await host.Client.GetStringAsync("/v1/controls"))!.ToJsonString());
    }

    [Fact]
    public async Task Ui_open_with_a_non_json_body_returns_400()
    {
        // The local pipe/socket transports (the default) have no content-type guard, so the endpoint itself must answer 400.
        await using var node = await TestNode.Start(paths => OperatingSystem.IsWindows()
            ? new NamedPipeTransport(NamedPipeTransport.NewPipeName())
            : new UnixSocketTransport(UnixSocketTransport.NewPath(paths.State)));
        using var client = node.Client();
        using var resp = await client.PostAsync("/v1/ui/open", new StringContent("section=pair", Encoding.UTF8, "text/plain"));
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    // ---- one lock for every settings writer ----------------------------------------------------------------

    [Fact]
    public async Task Settings_store_and_gateway_serialize_on_the_one_settings_lock()
    {
        await using var scratch = new Scratch();
        var settings = NodeSettings.Load(scratch.Paths.Data);
        var store = new SettingsStore(settings, scratch.Paths.Data);
        await using var gateway = new NetworkGatewayService(scratch.Paths, settings, tailscale: NoTailscale.Instance, mdnsPacketSink: _ => { });

        Task trayWrite;
        Task routeWrite;
        using (settings.Gate.EnterScope())
        {
            trayWrite = Task.Run(() => gateway.SetTrayEnabledAsync(false));
            routeWrite = Task.Run(() => store.SaveRoutes(store.Routes));
            Thread.Sleep(300);
            Assert.False(trayWrite.IsCompleted);
            Assert.False(routeWrite.IsCompleted);
        }
        await Task.WhenAll(trayWrite, routeWrite).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(NodeSettings.Load(scratch.Paths.Data).TrayEnabled);
    }

    // ---- disabling network sharing closes the pairing window -----------------------------------------------

    [Fact]
    public async Task Disabling_network_sharing_closes_the_open_pairing_window()
    {
        await using var scratch = new Scratch();
        await using var host = await LocalHost.StartAsync(scratch);
        var gateway = host.App.Services.GetRequiredService<NetworkGatewayService>();

        var policyOn = TestStageOutputs.PolicyWith(bindAddress: "127.0.0.1", sharedApps: ["photos"]);
        Tjalve.Minnex.Storage.Security.SecurityPolicy appliedOn;
        using (var on = await host.Client.PutAsJsonAsync("/v1/network/policy", policyOn.ToJson(), NodeJson.Options))
        {
            Assert.Equal(HttpStatusCode.OK, on.StatusCode);
            appliedOn = Tjalve.Minnex.Storage.Security.SecurityPolicy.FromJson(await on.Content.ReadFromJsonAsync<JsonObject>());
        }
        using (var pair = await host.Client.PostAsync("/v1/network/pair", new StringContent("{}", Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.OK, pair.StatusCode);
        Assert.True(gateway.Pairing.GetStatus().Active);

        var policyOff = TestStageOutputs.PolicyWith(bindAddress: "127.0.0.1") with { PolicyVersion = appliedOn.PolicyVersion };
        using (var off = await host.Client.PutAsJsonAsync("/v1/network/policy", policyOff.ToJson(), NodeJson.Options))
            Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        Assert.False(gateway.IsListening);
        Assert.False(gateway.KeepsResident);
        Assert.False(gateway.Pairing.GetStatus().Active);
        Assert.Null(gateway.Pairing.GetActiveWindow());
    }

    [Fact]
    public async Task Opening_pairing_with_enableRemoteCompute_starts_gateway_and_enables_remote_compute_atomically()
    {
        await using var scratch = new Scratch();
        await using var host = await LocalHost.StartAsync(scratch);
        var gateway = host.App.Services.GetRequiredService<NetworkGatewayService>();

        // 1. With zero inbound capabilities enabled, POST /v1/network/pair without enableRemoteCompute refuses fail-closed (403 capability_disabled).
        using (var bind = await host.Client.PutAsJsonAsync("/v1/network/settings", new { bindAddress = "127.0.0.1" }))
            Assert.Equal(HttpStatusCode.OK, bind.StatusCode);
        Assert.False(gateway.IsListening);
        Assert.False(gateway.CurrentSettings.Network.RemoteCompute);

        using (var deniedPair = await host.Client.PostAsJsonAsync("/v1/network/pair", new { ttlSeconds = 300 }))
        {
            Assert.Equal(HttpStatusCode.Forbidden, deniedPair.StatusCode);
            var err = JsonNode.Parse(await deniedPair.Content.ReadAsStringAsync())!;
            Assert.Equal("capability_disabled", (string?)err["error"]?["code"]);
        }
        Assert.False(gateway.IsListening);

        // 2. POST /v1/network/pair with enableRemoteCompute: true enables acceptCompute and starts HTTPS gateway atomically with #code= fragment URL!
        using (var computePair = await host.Client.PostAsJsonAsync("/v1/network/pair", new { ttlSeconds = 300, enableRemoteCompute = true }))
        {
            Assert.Equal(HttpStatusCode.OK, computePair.StatusCode);
            var json = JsonNode.Parse(await computePair.Content.ReadAsStringAsync())!;
            Assert.True((bool)json["remoteCompute"]!);
            Assert.Contains("#code=", (string)json["pairUrl"]!, StringComparison.Ordinal);
            Assert.DoesNotContain("?code=", (string)json["pairUrl"]!, StringComparison.Ordinal);
        }
        Assert.True(gateway.IsListening);
        Assert.True(gateway.CurrentSettings.Network.RemoteCompute);
        Assert.True(NodeSettings.Load(scratch.Paths.Data).Network.Enabled);
        Assert.True(NodeSettings.Load(scratch.Paths.Data).Network.RemoteCompute);
    }

    [Fact]
    public async Task Enabling_remote_compute_control_starts_gateway_in_one_step()
    {
        await using var scratch = new Scratch();
        await using var host = await LocalHost.StartAsync(scratch);
        var gateway = host.App.Services.GetRequiredService<NetworkGatewayService>();

        using (var bind = await host.Client.PutAsJsonAsync("/v1/network/settings", new { enabled = false, bindAddress = "127.0.0.1" }))
            Assert.Equal(HttpStatusCode.OK, bind.StatusCode);
        Assert.False(gateway.IsListening);

        using (var on = await host.Client.PutAsJsonAsync("/v1/controls/remote-compute", new { enabled = true }))
        {
            Assert.Equal(HttpStatusCode.OK, on.StatusCode);
            var json = JsonNode.Parse(await on.Content.ReadAsStringAsync())!;
            Assert.True((bool)json["allowRemoteCompute"]!);
        }
        Assert.True(gateway.IsListening);
        Assert.True(gateway.CurrentSettings.Network.Enabled);
        Assert.True(gateway.CurrentSettings.Network.RemoteCompute);

        using (var off = await host.Client.PutAsJsonAsync("/v1/controls/remote-compute", new { enabled = false }))
        {
            Assert.Equal(HttpStatusCode.OK, off.StatusCode);
            var json = JsonNode.Parse(await off.Content.ReadAsStringAsync())!;
            Assert.False((bool)json["allowRemoteCompute"]!);
        }
        Assert.False(gateway.CurrentSettings.Network.RemoteCompute);
    }

    [Fact]
    public async Task Pool_pair_propagates_pairing_closed_and_start_error_messages()
    {
        await using var hostScratch = new Scratch();
        await using var peerScratch = new Scratch();
        await using var host = await LocalHost.StartAsync(hostScratch);
        await using var peer = await LocalHost.StartAsync(peerScratch);
        var peerGateway = peer.App.Services.GetRequiredService<NetworkGatewayService>();

        using (var on = await peer.Client.PutAsJsonAsync("/v1/network/settings", new { remoteCompute = true, bindAddress = "127.0.0.1" }))
            Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        Assert.True(peerGateway.IsListening);
        Assert.False(peerGateway.Pairing.GetStatus().Active);

        var pairUrl = $"{peerGateway.GatewayUrl}/pair#code=ABCD-EFGH";
        using var resp = await host.Client.PostAsJsonAsync("/v1/pool/pair", new { pairUrl, code = "ABCD-EFGH", name = "Worker" });
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        var body = JsonNode.Parse(await resp.Content.ReadAsStringAsync())!;
        Assert.Equal("pairing_closed", (string?)body["error"]?["code"]);
        Assert.Equal(
            "No pairing session is currently open on that computer. Generate a compute invite code there first.",
            (string?)body["error"]?["message"]);
    }

    [Fact]
    public async Task Browser_cookie_pairing_end_to_end_redirects_redeems_locks_out_and_forwards_gateway_headers()
    {
        await using var scratch = new Scratch();
        // Start a real loopback upstream app registered as "photos".
        var launchToken = "photos-launch-token-" + Guid.NewGuid().ToString("N");
        var tokenFile = Path.Combine(scratch.Paths.State, "photos.token");
        await File.WriteAllTextAsync(tokenFile, launchToken);

        string? observedAuth = null;
        string? observedPrefix = null;
        string? observedProto = null;
        string? observedForwardedHost = null;
        string? observedGatewayDevice = null;
        string? observedOrigin = null;

        var upstreamBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        upstreamBuilder.Configuration.Sources.Clear();
        upstreamBuilder.Logging.ClearProviders();
        upstreamBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var upstream = upstreamBuilder.Build();
        upstream.MapGet("/", (HttpContext ctx) =>
        {
            observedAuth = ctx.Request.Headers.Authorization.ToString();
            observedPrefix = ctx.Request.Headers["X-Forwarded-Prefix"].ToString();
            observedProto = ctx.Request.Headers["X-Forwarded-Proto"].ToString();
            observedForwardedHost = ctx.Request.Headers["X-Forwarded-Host"].ToString();
            observedGatewayDevice = ctx.Request.Headers["X-Minnex-Gateway-Device"].ToString();
            return Results.Content("<html><body>Minnex Photos</body></html>", "text/html; charset=utf-8");
        });
        upstream.MapPost("/api/test", (HttpContext ctx) =>
        {
            observedAuth = ctx.Request.Headers.Authorization.ToString();
            observedPrefix = ctx.Request.Headers["X-Forwarded-Prefix"].ToString();
            observedProto = ctx.Request.Headers["X-Forwarded-Proto"].ToString();
            observedForwardedHost = ctx.Request.Headers["X-Forwarded-Host"].ToString();
            observedGatewayDevice = ctx.Request.Headers["X-Minnex-Gateway-Device"].ToString();
            observedOrigin = ctx.Request.Headers.Origin.ToString();
            return Results.Json(new { ok = true });
        });
        await upstream.StartAsync();
        try
        {
            var upstreamUrl = NodeTransports.ListenAddress(upstream);
            var appRecordJson = new JsonObject
            {
                ["format"] = "minnex.app/1",
                ["app"] = "photos",
                ["name"] = "Minnex Photos",
                ["kind"] = "app",
                ["version"] = "0.8.13",
                ["executable"] = Path.Combine(scratch.Paths.State, "minnex-photos.exe"),
                ["running"] = new JsonObject
                {
                    ["pid"] = Environment.ProcessId,
                    ["startedAt"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    ["url"] = upstreamUrl,
                    ["tokenFile"] = tokenFile,
                },
            };
            await File.WriteAllTextAsync(
                Path.Combine(scratch.Paths.Apps, "photos.json"),
                appRecordJson.ToJsonString());

            await using var host = await LocalHost.StartAsync(scratch);
            var policy = TestStageOutputs.PolicyWith(bindAddress: "127.0.0.1", sharedApps: ["photos"], allowEdits: true);
            using (var enable = await host.Client.PutAsJsonAsync("/v1/network/policy", policy.ToJson(), NodeJson.Options))
            {
                Assert.Equal(HttpStatusCode.OK, enable.StatusCode);
            }

            string code;
            string inviteId;
            int gwPort;
            using (var openResp = await host.Client.PostAsJsonAsync("/v1/network/pair", new
            {
                ttlSeconds = 300,
                usageMode = "multi_device_window",
                approvedGrants = new object[]
                {
                    Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate.AppView("photos").ToJson(),
                    Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate.AppEdit("photos").ToJson(),
                },
            }, NodeJson.Options))
            {
                Assert.Equal(HttpStatusCode.OK, openResp.StatusCode);
                var openJson = JsonNode.Parse(await openResp.Content.ReadAsStringAsync())!;
                code = (string)openJson["code"]!;
                inviteId = (string)openJson["inviteId"]!;
                gwPort = new Uri((string)openJson["gatewayUrl"]!).Port;
            }
            var gwBase = $"https://127.0.0.1:{gwPort}";

            var cookies = new CookieContainer();
            using var handler = new HttpClientHandler
            {
                CookieContainer = cookies,
                UseCookies = true,
                AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            };
            using var browser = new HttpClient(handler);

            // 1. Legacy GET /photos/pair?code=... strips the query secret via 303 See Other to /pair?app=photos!
            using (var redirResp = await browser.GetAsync($"{gwBase}/photos/pair?code={Uri.EscapeDataString(code)}"))
            {
                Assert.Equal(HttpStatusCode.SeeOther, redirResp.StatusCode);
                Assert.Equal("/pair?app=photos", redirResp.Headers.Location?.ToString());
                Assert.DoesNotContain(code, redirResp.Headers.Location?.ToString() ?? "", StringComparison.Ordinal);
            }

            // 1b. Legacy GET /pair?app=photos&code=... ALSO strips ?code= via 303 See Other (never prefilling/logging secret).
            using (var stripResp = await browser.GetAsync($"{gwBase}/pair?app=photos&code={Uri.EscapeDataString(code)}"))
            {
                Assert.Equal(HttpStatusCode.SeeOther, stripResp.StatusCode);
                Assert.Equal("/pair?app=photos", stripResp.Headers.Location?.ToString());
                Assert.Equal("no-store", stripResp.Headers.CacheControl?.ToString());
                Assert.Equal("no-referrer", stripResp.Headers.GetValues("Referrer-Policy").Single());
            }

            // 2. Clean GET /pair?app=photos&invite=... serves self-contained pairing page with JS #code= fragment extraction + CA downloads.
            using (var pageResp = await browser.GetAsync($"{gwBase}/pair?app=photos&invite={Uri.EscapeDataString(inviteId)}"))
            {
                Assert.Equal(HttpStatusCode.OK, pageResp.StatusCode);
                Assert.Equal("text/html", pageResp.Content.Headers.ContentType?.MediaType);
                var html = await pageResp.Content.ReadAsStringAsync();
                Assert.Contains("id=\"pair-form\"", html, StringComparison.Ordinal);
                Assert.Contains("window.location.hash", html, StringComparison.Ordinal);
                Assert.Contains("history.replaceState", html, StringComparison.Ordinal);
                Assert.Contains("/pair/redeem", html, StringComparison.Ordinal);
                Assert.Contains("/pair/ca.mobileconfig", html, StringComparison.Ordinal);
                Assert.Contains("/pair/ca.cer", html, StringComparison.Ordinal);
                Assert.DoesNotContain("\u00B7", html, StringComparison.Ordinal);
            }

            // 3. GET /pair/ca.cer returns DER certificate bytes.
            using (var cerResp = await browser.GetAsync($"{gwBase}/pair/ca.cer"))
            {
                Assert.Equal(HttpStatusCode.OK, cerResp.StatusCode);
                Assert.Equal("application/x-x509-ca-cert", cerResp.Content.Headers.ContentType?.MediaType);
                var der = await cerResp.Content.ReadAsByteArrayAsync();
                Assert.True(der.Length > 100);
            }

            // 4. 5 wrong attempts on POST /pair/redeem lock out the window on the 5th attempt (429).
            for (var attempt = 1; attempt <= 5; attempt++)
            {
                using var wrongReq = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/pair/redeem")
                {
                    Content = JsonContent.Create(new { code = "ZZZZ-9999", inviteId, deviceName = "Guest Phone", deviceKind = "mobile-browser", app = "photos" }),
                };
                wrongReq.Headers.Add("Origin", gwBase);
                using var wrongResp = await browser.SendAsync(wrongReq);
                var wrongBody = JsonNode.Parse(await wrongResp.Content.ReadAsStringAsync())!;
                if (attempt < 5)
                {
                    Assert.Equal(HttpStatusCode.Forbidden, wrongResp.StatusCode);
                    Assert.Equal("invalid_code", (string?)wrongBody["error"]?["code"]);
                }
                else
                {
                    Assert.Equal(HttpStatusCode.TooManyRequests, wrongResp.StatusCode);
                    Assert.Equal("pairing_locked", (string?)wrongBody["error"]?["code"]);
                }
            }

            // 5. Open a fresh multi-device window and redeem with the real code; verify cookie issuance & kind normalization.
            string freshCode;
            string freshInviteId;
            using (var openResp2 = await host.Client.PostAsJsonAsync("/v1/network/pair", new
            {
                ttlSeconds = 300,
                usageMode = "multi_device_window",
                approvedGrants = new object[]
                {
                    Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate.AppView("photos").ToJson(),
                    Tjalve.Minnex.Storage.Security.ApprovedGrantTemplate.AppEdit("photos").ToJson(),
                },
            }, NodeJson.Options))
            {
                Assert.Equal(HttpStatusCode.OK, openResp2.StatusCode);
                var openJson2 = JsonNode.Parse(await openResp2.Content.ReadAsStringAsync())!;
                freshCode = (string)openJson2["code"]!;
                freshInviteId = (string)openJson2["inviteId"]!;
            }

            // Mobile browser kind is preserved verbatim on /pair/redeem.
            using (var mobileReq = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/pair/redeem")
            {
                Content = JsonContent.Create(new { code = freshCode, inviteId = freshInviteId, deviceName = "Pocket Phone", deviceKind = "mobile-browser", app = "photos" }),
            })
            {
                mobileReq.Headers.Add("Origin", gwBase);
                using var mobileResp = await browser.SendAsync(mobileReq);
                Assert.Equal(HttpStatusCode.OK, mobileResp.StatusCode);
                var mobileJson = JsonNode.Parse(await mobileResp.Content.ReadAsStringAsync())!;
                Assert.Equal("mobile-browser", (string)mobileJson["device"]!["kind"]!);
            }

            // Passing "node" to /pair/redeem is coerced to "browser" (compute nodes must use SPAKE2).
            string pairedDeviceId;
            using (var redeemReq = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/pair/redeem")
            {
                Content = JsonContent.Create(new { code = freshCode, inviteId = freshInviteId, deviceName = "Tablet", deviceKind = "node", app = "photos" }),
            })
            {
                redeemReq.Headers.Add("Origin", gwBase);
                using var redeemResp = await browser.SendAsync(redeemReq);
                Assert.Equal(HttpStatusCode.OK, redeemResp.StatusCode);
                var redeemJson = JsonNode.Parse(await redeemResp.Content.ReadAsStringAsync())!;
                Assert.True((bool)redeemJson["ok"]!);
                Assert.Equal("photos", (string)redeemJson["app"]!);
                Assert.Equal("/photos/", (string)redeemJson["redirectUrl"]!);
                pairedDeviceId = (string)redeemJson["device"]!["id"]!;
                Assert.Equal("browser", (string)redeemJson["device"]!["kind"]!);

                var setCookies = redeemResp.Headers.GetValues("Set-Cookie").ToArray();
                var photosCookie = Assert.Single(setCookies, s => s.StartsWith("minnex_photos_gw=", StringComparison.Ordinal));
                Assert.Contains("path=/photos/", photosCookie, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("httponly", photosCookie, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("secure", photosCookie, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("samesite=lax", photosCookie, StringComparison.OrdinalIgnoreCase);
            }

            // 5b. GET /photos (no trailing slash) redirects 302 to /photos/ before cookie auth so Path=/photos/ cookies attach.
            using (var slashRedirResp = await browser.GetAsync($"{gwBase}/photos?view=recent"))
            {
                Assert.Equal(HttpStatusCode.Redirect, slashRedirResp.StatusCode);
                Assert.Equal("/photos/?view=recent", slashRedirResp.Headers.Location?.ToString());
            }

            // 6. Cookie-only GET /photos/ succeeds without Bearer header, with authentic forwarded headers.
            using (var getReq = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/"))
            {
                getReq.Headers.TryAddWithoutValidation("X-Minnex-Gateway-Device", "dev_spoofed");
                getReq.Headers.TryAddWithoutValidation("X-Forwarded-Host", "evil.example:9999");
                using var getResp = await browser.SendAsync(getReq);
                Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
                Assert.Equal($"Bearer {launchToken}", observedAuth);
                Assert.Equal("/photos", observedPrefix);
                Assert.Equal("https", observedProto);
                Assert.Equal($"127.0.0.1:{gwPort}", observedForwardedHost);
                Assert.Equal(pairedDeviceId, observedGatewayDevice);
            }

            // 7. Cookie-only POST /photos/api/test with matching Origin succeeds and forwards authentic headers.
            using (var postReq = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/photos/api/test")
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            })
            {
                postReq.Headers.Add("Origin", gwBase);
                postReq.Headers.TryAddWithoutValidation("X-Minnex-Gateway-Device", "dev_spoofed");
                using var postResp = await browser.SendAsync(postReq);
                Assert.Equal(HttpStatusCode.OK, postResp.StatusCode);
                Assert.Equal($"Bearer {launchToken}", observedAuth);
                Assert.Equal("/photos", observedPrefix);
                Assert.Equal($"127.0.0.1:{gwPort}", observedForwardedHost);
                Assert.Equal(pairedDeviceId, observedGatewayDevice);
                Assert.Equal(gwBase, observedOrigin);
            }
        }
        finally
        {
            await upstream.StopAsync();
        }
    }

    [Fact]
    public async Task Mandatory_https_rejects_requireHttps_false_and_serves_only_https_fragment_urls()
    {
        await using var scratch = new Scratch();
        var launchToken = "photos-https-token-" + Guid.NewGuid().ToString("N");
        var tokenFile = Path.Combine(scratch.Paths.State, "photos.token");
        await File.WriteAllTextAsync(tokenFile, launchToken);

        string? observedProto = null;
        string? observedForwardedHost = null;
        string? observedGatewayDevice = null;

        var upstreamBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        upstreamBuilder.Configuration.Sources.Clear();
        upstreamBuilder.Logging.ClearProviders();
        upstreamBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var upstream = upstreamBuilder.Build();
        upstream.MapGet("/", (HttpContext ctx) =>
        {
            observedProto = ctx.Request.Headers["X-Forwarded-Proto"].ToString();
            observedForwardedHost = ctx.Request.Headers["X-Forwarded-Host"].ToString();
            observedGatewayDevice = ctx.Request.Headers["X-Minnex-Gateway-Device"].ToString();
            return Results.Content("<html><body>Photos over HTTPS</body></html>", "text/html; charset=utf-8");
        });
        await upstream.StartAsync();
        try
        {
            var upstreamUrl = NodeTransports.ListenAddress(upstream);
            var appRecordJson = new JsonObject
            {
                ["format"] = "minnex.app/1",
                ["app"] = "photos",
                ["name"] = "Minnex Photos",
                ["kind"] = "app",
                ["version"] = "0.8.14",
                ["executable"] = Path.Combine(scratch.Paths.State, "minnex-photos.exe"),
                ["running"] = new JsonObject
                {
                    ["pid"] = Environment.ProcessId,
                    ["startedAt"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                    ["url"] = upstreamUrl,
                    ["tokenFile"] = tokenFile,
                },
            };
            await File.WriteAllTextAsync(Path.Combine(scratch.Paths.Apps, "photos.json"), appRecordJson.ToJsonString());

            await using var host = await LocalHost.StartAsync(scratch);

            // 1. Attempting to set requireHttps: false via /v1/network/settings is rejected with 400 https_required!
            using (var badReq = await host.Client.PutAsJsonAsync("/v1/network/settings", new { requireHttps = false }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, badReq.StatusCode);
                var err = JsonNode.Parse(await badReq.Content.ReadAsStringAsync())!;
                Assert.Equal("https_required", (string?)err["error"]?["code"]);
            }

            // 2. Enabling photos share + remote compute starts ONLY the HTTPS listener (zero HTTP port).
            var policy = TestStageOutputs.PolicyWith(bindAddress: "127.0.0.1", acceptCompute: true, sharedApps: ["photos"]);
            using (var enable = await host.Client.PutAsJsonAsync("/v1/network/policy", policy.ToJson(), NodeJson.Options))
                Assert.Equal(HttpStatusCode.OK, enable.StatusCode);

            var status = JsonNode.Parse(await host.Client.GetStringAsync("/v1/network/status"))!;
            Assert.True((bool)status["requireHttps"]!);
            Assert.Null(status["httpPort"]);
            var httpsPort = (int)status["port"]!;

            // 3. Pairing response emits ONLY https:// URLs with #code= fragments (never ?code= or http://).
            string code;
            string inviteId;
            using (var openResp = await host.Client.PostAsJsonAsync("/v1/network/pair", new { ttlSeconds = 300 }))
            {
                Assert.Equal(HttpStatusCode.OK, openResp.StatusCode);
                var openJson = JsonNode.Parse(await openResp.Content.ReadAsStringAsync())!;
                code = (string)openJson["code"]!;
                inviteId = (string)openJson["inviteId"]!;
                Assert.True((bool)openJson["requireHttps"]!);
                Assert.Null(openJson["httpPort"]);
                foreach (var item in openJson["addresses"]!.AsArray())
                {
                    var pUrl = (string)item!["pairUrl"]!;
                    var vUrl = (string)item["viewerPairUrl"]!;
                    Assert.StartsWith("https://", pUrl, StringComparison.Ordinal);
                    Assert.StartsWith("https://", vUrl, StringComparison.Ordinal);
                    Assert.Contains("#code=", pUrl, StringComparison.Ordinal);
                    Assert.DoesNotContain("?code=", pUrl, StringComparison.Ordinal);
                }
            }

            var httpsBase = $"https://127.0.0.1:{httpsPort}";
            var cookies = new CookieContainer();
            using var handler = new HttpClientHandler
            {
                CookieContainer = cookies,
                UseCookies = true,
                AllowAutoRedirect = false,
                ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
            };
            using var browser = new HttpClient(handler);

            using (var redeemReq = new HttpRequestMessage(HttpMethod.Post, $"{httpsBase}/pair/redeem")
            {
                Content = JsonContent.Create(new { code, inviteId, deviceName = "Phone", deviceKind = "mobile-browser", app = "photos" }),
            })
            {
                redeemReq.Headers.Add("Origin", httpsBase);
                using var redeemResp = await browser.SendAsync(redeemReq);
                Assert.Equal(HttpStatusCode.OK, redeemResp.StatusCode);
                var redeemJson = JsonNode.Parse(await redeemResp.Content.ReadAsStringAsync())!;
                var pairedDeviceId = (string)redeemJson["device"]!["id"]!;
                var photosCookie = Assert.Single(redeemResp.Headers.GetValues("Set-Cookie"), s => s.StartsWith("minnex_photos_gw=", StringComparison.Ordinal));
                Assert.Contains("; secure", photosCookie, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("httponly", photosCookie, StringComparison.OrdinalIgnoreCase);

                using var getResp = await browser.GetAsync($"{httpsBase}/photos/");
                Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
                Assert.Equal("https", observedProto);
                Assert.Equal($"127.0.0.1:{httpsPort}", observedForwardedHost);
                Assert.Equal(pairedDeviceId, observedGatewayDevice);
            }
        }
        finally
        {
            await upstream.StopAsync();
        }
    }

    sealed class FakeAutoTailscaleProvider(string dnsName, string certPath, string keyPath) : ITailscaleCertProvider
    {
        public int Calls { get; private set; }
        public (string DnsName, string CertPemPath, string KeyPemPath)? TryAcquireCertificate(string tlsDir)
        {
            Calls++;
            return (dnsName, certPath, keyPath);
        }
    }

    [Fact]
    public async Task Auto_tailscale_tls_activates_on_wildcard_bind_with_dual_sni_and_splits_viewer_vs_compute_urls()
    {
        await using var scratch = new Scratch();
        const string tsDns = "studio.tailnet.ts.net"; // memex-publish-allow: private-host
        var tsCertPath = Path.Combine(scratch.Root, "ts-cert.pem");
        var tsKeyPath = Path.Combine(scratch.Root, "ts-key.pem");

        using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            var req = new CertificateRequest($"CN={tsDns}", key, HashAlgorithmName.SHA256);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(tsDns);
            req.CertificateExtensions.Add(san.Build());
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30));
            await File.WriteAllTextAsync(tsCertPath, cert.ExportCertificatePem());
            await File.WriteAllTextAsync(tsKeyPath, key.ExportPkcs8PrivateKeyPem());
        }

        var provider = new FakeAutoTailscaleProvider(tsDns, tsCertPath, tsKeyPath);
        var tlsMgr = new GatewayTlsManager(scratch.Paths.State, tailscale: provider);

        var lanIp = IPAddress.Parse("192.168.1.40"); // memex-publish-allow: private-host
        var tsIp = IPAddress.Parse("100.64.10.20"); // memex-publish-allow: private-host
        // Wildcard bind (BindAddress = null) with TailscaleEnabled = false auto-detects Tailscale cert when a 100.64.x.y SAN exists!
        var wildcardSettings = new NetworkSettings(Enabled: true, BindAddress: null, TailscaleEnabled: false, TailscaleOnly: false);
        using var material = tlsMgr.Resolve(wildcardSettings, "Studio Host", [lanIp, tsIp]);

        Assert.Equal(1, provider.Calls);
        Assert.Equal("local-ca", material.Mode);
        Assert.True(material.TailscaleHttpsTrusted);
        Assert.Equal(tsDns, material.TailscaleDnsName);
        Assert.NotNull(material.TailscaleCertificate);
        Assert.NotNull(material.TailscaleCertSha256);
        Assert.NotEqual(material.ServerCertSha256, material.TailscaleCertSha256);

        // Verify HTTPS-only fragment-code URLs:
        // - LAN and Tailscale both use https://:<httpsPort> with #code=... fragment (never ?code=, never plain http://)
        // - Tailscale uses https://<tailscale-dns>:<httpsPort> (and omits duplicate Tailscale IPv4).
        var candidates = HostAddresses.SelectReachableAddresses(
        [
            new HostAddressCandidate(lanIp, "Ethernet", "Ethernet", System.Net.NetworkInformation.NetworkInterfaceType.Ethernet, 0, ""),
            new HostAddressCandidate(tsIp, "Tailscale", "Tailscale Tunnel", (System.Net.NetworkInformation.NetworkInterfaceType)53, 0, ""),
        ]);
        var options = NetworkGatewayService.BuildPairingAddressOptionsForCandidates(
            port: 34500,
            gatewayUrl: $"https://{lanIp}:34500",
            candidates: candidates,
            includeTailscale: true,
            tailscaleDnsName: tsDns,
            landingApp: "photos",
            inviteId: "inv_0123456789abcdef",
            code: "ABCD-EFGH");

        Assert.Equal(2, options.Count);
        var lanOpt = Assert.Single(options, o => o.Kind == "lan");
        Assert.Equal($"https://{lanIp}:34500/pair?app=photos&invite=inv_0123456789abcdef#code=ABCD-EFGH", lanOpt.PairUrl);
        Assert.Equal($"https://{lanIp}:34500/pair?app=photos&invite=inv_0123456789abcdef#code=ABCD-EFGH", lanOpt.ViewerPairUrl);
        Assert.DoesNotContain("?code=", lanOpt.PairUrl, StringComparison.Ordinal);

        var tsOpt = Assert.Single(options, o => o.Kind == "tailscale");
        Assert.Equal(tsDns, tsOpt.Address);
        Assert.Equal("Tailscale", tsOpt.Label);
        Assert.Equal($"https://{tsDns}:34500/pair?app=photos&invite=inv_0123456789abcdef#code=ABCD-EFGH", tsOpt.PairUrl);
        Assert.Equal($"https://{tsDns}:34500/pair?app=photos&invite=inv_0123456789abcdef#code=ABCD-EFGH", tsOpt.ViewerPairUrl);
    }

    // ---- gateway error handling --------------------------------------------------------------------------

    [Theory]
    [InlineData("pack", 409, "pack_conflict")]
    [InlineData("argument", 500, "pack_store_failed")]
    public async Task Peer_pack_list_maps_pack_store_faults_to_json_errors(string fault, int status, string code)
    {
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        await NetworkGatewayService.WritePeerPackListAsync(ctx, () => fault == "pack"
            ? throw new PackException(409, "pack_conflict", "busy")
            : throw new ArgumentException("C:\\secret\\path is bad"));

        Assert.Equal(status, ctx.Response.StatusCode);
        ctx.Response.Body.Position = 0;
        var body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
        Assert.Equal(code, (string?)JsonNode.Parse(body)!["error"]!["code"]);
        Assert.DoesNotContain("secret", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Gateway_exception_handler_answers_unhandled_errors_with_fixed_json()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        NetworkGatewayService.UseGatewayErrors(app);
        app.MapGet("/boom", string () => throw new InvalidOperationException("internal detail C:\\secret"));
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(NodeTransports.ListenAddress(app)) };
            using var resp = await client.GetAsync("/boom");
            var body = await resp.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.InternalServerError, resp.StatusCode);
            Assert.Equal("internal", (string?)JsonNode.Parse(body)!["error"]!["code"]);
            Assert.DoesNotContain("secret", body, StringComparison.Ordinal);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    // ---- pipe options and pack store isolation ---------------------------------------------------------

    [Fact]
    public void Pair_command_pipe_refuses_servers_of_other_users_on_Windows()
    {
        Assert.True(PairCommand.LocalPipeOptions.HasFlag(PipeOptions.Asynchronous));
        Assert.Equal(OperatingSystem.IsWindows(), PairCommand.LocalPipeOptions.HasFlag(PipeOptions.CurrentUserOnly));
    }

    [Fact]
    public void Dashboard_snapshot_isolates_pack_store_faults_but_not_cancellation()
    {
        Assert.True(DashboardService.IsPackStoreFault(new PackException(500, "pack_store", "broken manifest")));
        Assert.True(DashboardService.IsPackStoreFault(new IOException("disk")));
        Assert.True(DashboardService.IsPackStoreFault(new UnauthorizedAccessException("acl")));
        Assert.True(DashboardService.IsPackStoreFault(new System.Text.Json.JsonException("bad json")));
        Assert.False(DashboardService.IsPackStoreFault(new OperationCanceledException()));
    }

    sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("mxn-pairh-").FullName;
        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
