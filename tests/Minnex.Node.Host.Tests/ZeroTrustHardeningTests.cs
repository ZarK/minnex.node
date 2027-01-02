using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Minnex.Node.Client;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Pool;
using Minnex.Node.Host.Transports;
using Minnex.Node.Host.Updates;
using Tjalve.Minnex.Storage.Security;
using ClientEndpoint = Minnex.Node.Client.NodeEndpoint;
using ModelUsed = Minnex.Node.Host.Broker.ModelUsed;

namespace Minnex.Node.Host.Tests;

/// <summary>
/// Targeted regression suite verifying Findings 1–5, 8, 10, 11, Decision Z4 outbound compute privacy across all
/// 7 canonical <c>DataCategory</c> values, legacy <c>network-state/1 -&gt; /2</c> fail-closed migration,
/// transactional rebind (<c>TB-006</c>/<c>TB-007</c>), Scope 2 persistence across restarts, anti-resurrection,
/// unified private+gateway <c>NodeDrain</c> (<c>503 drain_timeout</c>), strict output validation, and
/// <c>Minnex.Node.Client</c> zero-trust endpoint round-trips.
/// </summary>
public sealed class ZeroTrustHardeningTests
{
    static readonly byte[] TinyImageBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];

    sealed class ScratchHost : IAsyncDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("mxn-zth-").FullName;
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

    static HttpClient CreateGatewayHttpsClient() =>
        new(new HttpClientHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        });

    static string Sha256Hex(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    // ----------------------------------------------------------------------------------------------------
    // 1. Legacy network-state/1 -> /2 fail-closed migration, /confirm, per-grant revocation, invite close
    // ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task NetworkState_v1_to_v2_migration_enforces_fail_closed_confirmation_and_per_grant_revocation()
    {
        await using var scratch = new ScratchHost();

        const string legacyNodeToken = "legacy-node-token-123456";
        const string legacyPhoneToken = "legacy-phone-token-654321";

        // Write a real legacy network-state/1 JSON file before booting Minnex.Node.
        var legacyState = new JsonObject
        {
            ["format"] = "minnex.node.network-state/1",
            ["computerName"] = "Home Server",
            ["gatewayPort"] = null,
            ["devices"] = new JsonArray
            {
                new JsonObject
                {
                    ["id"] = "dev_1111111111111111",
                    ["label"] = "Gaming Desktop",
                    ["kind"] = "node",
                    ["tokenSha256"] = Sha256Hex(legacyNodeToken),
                    ["createdAt"] = "2026-06-01T10:00:00Z",
                    ["lastActiveAt"] = "2026-06-02T10:00:00Z",
                },
                new JsonObject
                {
                    ["id"] = "dev_2222222222222222",
                    ["label"] = "Phone",
                    ["kind"] = "mobile-browser",
                    ["tokenSha256"] = Sha256Hex(legacyPhoneToken),
                    ["createdAt"] = "2026-06-01T10:00:00Z",
                    ["lastActiveAt"] = "2026-06-02T10:00:00Z",
                },
            },
        };
        await File.WriteAllTextAsync(Path.Combine(scratch.Paths.State, "network-state.json"), legacyState.ToJsonString());

        // Start a minimal upstream Photos app.
        var appToken = "photos-tok-" + Guid.NewGuid().ToString("N");
        var appTokenFile = Path.Combine(scratch.Paths.State, "photos.token");
        await File.WriteAllTextAsync(appTokenFile, appToken);
        var upBuilder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        upBuilder.Configuration.Sources.Clear();
        upBuilder.Logging.ClearProviders();
        upBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var upstream = upBuilder.Build();
        upstream.MapGet("/api/ping", () => Results.Json(new { ok = true }));
        await upstream.StartAsync();
        await File.WriteAllTextAsync(Path.Combine(scratch.Paths.Apps, "photos.json"), new JsonObject
        {
            ["format"] = "minnex.app/1",
            ["app"] = "photos",
            ["name"] = "Minnex Photos",
            ["kind"] = "app",
            ["version"] = "1.0.0",
            ["executable"] = Path.Combine(scratch.Paths.State, "minnex-photos"),
            ["running"] = new JsonObject
            {
                ["pid"] = Environment.ProcessId,
                ["startedAt"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                ["url"] = NodeTransports.ListenAddress(upstream),
                ["tokenFile"] = appTokenFile,
            },
        }.ToJsonString());

        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.SecurityPolicy = TestStageOutputs.PolicyWith(
            bindAddress: "127.0.0.1",
            acceptCompute: true,
            allowRemoteAdmin: true,
            sharedApps: ["photos", "study"]);
        settings.Save(scratch.Paths.Data);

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
            libraryEngine: new SimpleValidEngine());
        await host.StartAsync();

        try
        {
            var gateway = host.Services.GetRequiredService<NetworkGatewayService>();
            var gwBase = $"https://127.0.0.1:{gateway.ListeningPort!.Value}";
            var localUrl = NodeTransports.ListenAddress(host);
            using var nodeApi = new NodeApi(ClientEndpoint.ForUrl(new Uri(localUrl), transport.Token));
            using var gwClient = CreateGatewayHttpsClient();

            // Verify network-state.json was upgraded to v2 with 0600 permissions.
            var persistedJson = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(scratch.Paths.State, "network-state.json")))!.AsObject();
            Assert.Equal("minnex.node.network-state/2", (string?)persistedJson["format"]);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(scratch.Paths.State, "network-state.json")));

            // 1. Migrated legacy "node" device: compute:submit (photos/media_vision) works, viewer & admin are denied!
            var batchJson = LibraryAnalyzeContract.ToJson(new LibraryAnalyzeRequest(
                [new LibraryAnalyzeItem("m1", TinyImageBytes)], ["visual"], SourceApp: "photos", DataCategory: DataCategories.MediaVision));
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/node/v1/library/analyze")
            {
                Content = new StringContent(batchJson.ToJsonString(), Encoding.UTF8, "application/json"),
            })
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", legacyNodeToken);
                Assert.Equal(HttpStatusCode.OK, (await gwClient.SendAsync(req)).StatusCode);
            }
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/api/ping"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", legacyNodeToken);
                var resp = await gwClient.SendAsync(req);
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
                Assert.Equal("grant_missing", (string?)(await resp.Content.ReadFromJsonAsync<JsonObject>())?["error"]?["code"]);
            }
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/node/v1/admin/update") { Content = JsonContent.Create(new { }) })
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", legacyNodeToken);
                var resp = await gwClient.SendAsync(req);
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
                Assert.Equal("grant_missing", (string?)(await resp.Content.ReadFromJsonAsync<JsonObject>())?["error"]?["code"]);
            }

            // 2. Migrated legacy "mobile-browser" device: fail-closed 403 legacy_confirmation_required until confirmed!
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/api/ping"))
            {
                req.Headers.Add("Cookie", $"minnex_photos_gw={legacyPhoneToken}");
                var resp = await gwClient.SendAsync(req);
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
                Assert.Equal("legacy_confirmation_required", (string?)(await resp.Content.ReadFromJsonAsync<JsonObject>())?["error"]?["code"]);
            }

            // Confirm via Minnex.Node.Client (POST /v1/network/devices/{id}/confirm) with two separate grants (photos + study).
            var confirmed = await nodeApi.ConfirmLegacyDeviceAsync("dev_2222222222222222",
            [
                ApprovedGrantTemplate.AppView("photos"),
                ApprovedGrantTemplate.AppView("study"),
            ]);
            Assert.Equal(MigrationStates.Explicit, (string?)confirmed["migrationState"]);
            var confirmedGrants = confirmed["grants"]!.AsArray();
            Assert.Equal(2, confirmedGrants.Count);
            var photosGrantId = (string)confirmedGrants.Single(g => (string?)g!["target"]?["app"] == "photos")!["grantId"]!;

            // Now Phone succeeds on /photos/api/ping!
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/api/ping"))
            {
                req.Headers.Add("Cookie", $"minnex_photos_gw={legacyPhoneToken}");
                Assert.Equal(HttpStatusCode.OK, (await gwClient.SendAsync(req)).StatusCode);
            }

            // 3. Per-grant revocation via Minnex.Node.Client (DELETE /v1/network/devices/{id}/grants/{grantId})
            //    revokes ONLY the photos grant while keeping the study grant intact!
            var afterRevoke = await nodeApi.RevokeDeviceGrantAsync("dev_2222222222222222", photosGrantId);
            Assert.True((bool)afterRevoke["revoked"]!);
            Assert.Single(afterRevoke["device"]!["grants"]!.AsArray());

            using (var req = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/api/ping"))
            {
                req.Headers.Add("Cookie", $"minnex_photos_gw={legacyPhoneToken}");
                var resp = await gwClient.SendAsync(req);
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
                Assert.Equal("grant_missing", (string?)(await resp.Content.ReadFromJsonAsync<JsonObject>())?["error"]?["code"]);
            }

            // 4. Scoped invite close via Minnex.Node.Client closes ONLY the targeted invite while keeping another open!
            var inv1 = await nodeApi.OpenScopedPairingAsync(new ScopedPairRequest([ApprovedGrantTemplate.AppView("photos")], App: "photos"));
            var inv2 = await nodeApi.OpenScopedPairingAsync(new ScopedPairRequest([ApprovedGrantTemplate.AppView("study")], App: "study"));
            var inv1Id = (string)inv1["inviteId"]!;
            var inv2Id = (string)inv2["inviteId"]!;
            await nodeApi.ClosePairingInviteAsync(inv1Id);
            var remaining = gateway.GetActivePairingSessions();
            Assert.DoesNotContain(remaining, s => s.InviteId == inv1Id);
            Assert.Contains(remaining, s => s.InviteId == inv2Id);
        }
        finally
        {
            await host.StopAsync();
            await upstream.StopAsync();
        }
    }

    // ----------------------------------------------------------------------------------------------------
    // 2. Transactional rebind (TB-006 restriction safety, TB-007 save-failure socket cleanup) & boundEndpoints
    // ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Transactional_rebind_enforces_TB006_restriction_safety_TB007_socket_cleanup_and_boundEndpoints()
    {
        // TB-006: Transition from active listener to tailscaleOnly: true when no Tailscale interface is active
        // MUST fail with 503 tailscale_interface_unavailable and NEVER restart the broader previous listener!
        await using (var scratch = new ScratchHost())
        {
            var settings = NodeSettings.Load(scratch.Paths.Data);
            settings.SecurityPolicy = TestStageOutputs.PolicyWith(bindAddress: "127.0.0.1", acceptCompute: true);
            settings.Save(scratch.Paths.Data);

            await using var gateway = new NetworkGatewayService(
                scratch.Paths,
                settings,
                mdnsPacketSink: _ => { },
                tailscale: NoTailscaleProvider.Instance,
                activeInterfaces: () => [new NetworkInterfaceAddress("192.168.1.40", "lan")]);
            await gateway.StartIfEnabledAsync();
            Assert.True(gateway.IsListening);
            var priorPort = gateway.ListeningPort!.Value;

            // boundEndpoints reports exact bound loopback socket, and BuildPairingAddressOptions intersects strictly (no LAN IP!).
            var statusBefore = gateway.GetStatus();
            var bound = Assert.Single(statusBefore.BoundEndpoints ?? []);
            Assert.Equal("127.0.0.1", bound.Address);
            Assert.Equal(priorPort, bound.Port);
            Assert.Equal("loopback", bound.InterfaceKind);
            var pairOptions = gateway.BuildPairingAddressOptions("photos", "inv_0123456789abcdef", "ABCD-EFGH");
            Assert.All(pairOptions, opt => Assert.Equal("127.0.0.1", opt.Address));

            // Attempt restriction to tailscaleOnly with zero Tailscale NICs:
            var restricted = gateway.CurrentPolicy with
            {
                Transport = gateway.CurrentPolicy.Transport with { TailscaleEnabled = true, TailscaleOnly = true, BindAddress = null },
            };
            var ex = await Assert.ThrowsAsync<GatewayPolicyException>(() => gateway.UpdatePolicyAsync(restricted));
            Assert.Equal(503, ex.Status);
            Assert.Equal("tailscale_interface_unavailable", ex.Code);

            // CRITICAL TB-006 invariant: previous broader listener MUST remain STOPPED (0 orphan sockets)!
            Assert.False(gateway.IsListening);
            Assert.Null(gateway.ListeningPort);
            Assert.Empty(gateway.GetStatus().BoundEndpoints ?? []);
            await AssertPortClosedAsync(priorPort);
        }

        // TB-007: Injected IO failure while saving settings.json during expansion MUST dispose the newly bound
        // Kestrel listener immediately, leaving 0 orphan sockets and listening: false!
        await using (var scratch = new ScratchHost())
        {
            var settings = NodeSettings.Load(scratch.Paths.Data);
            var failSaves = false;
            await using var gateway = new NetworkGatewayService(
                scratch.Paths,
                settings,
                mdnsPacketSink: _ => { },
                tailscale: NoTailscaleProvider.Instance,
                saveSettings: (s, dir) =>
                {
                    if (failSaves) throw new IOException("Simulated disk full while persisting settings.json.");
                    s.Save(dir);
                });

            Assert.False(gateway.IsListening);
            failSaves = true;

            var chosenPort = GatewayPortSelector.SelectFreePort(IPAddress.Loopback);
            var expandingPolicy = TestStageOutputs.PolicyWith(bindAddress: "127.0.0.1", acceptCompute: true);
            expandingPolicy = expandingPolicy with { Transport = expandingPolicy.Transport with { Port = chosenPort } };

            await Assert.ThrowsAsync<IOException>(() => gateway.UpdatePolicyAsync(expandingPolicy));
            Assert.False(gateway.IsListening);
            Assert.Null(gateway.ListeningPort);
            Assert.Empty(gateway.GetStatus().BoundEndpoints ?? []);
            await AssertPortClosedAsync(chosenPort);
        }
    }

    // ----------------------------------------------------------------------------------------------------
    // 3. Scope 2 local worker disabled & pause persist across restart (never silently running locally)
    // ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Scope2_local_worker_disabled_and_pause_persist_across_restart_and_never_fallback_locally()
    {
        await using var scratch = new ScratchHost();
        var engine = new SimpleValidEngine();

        // Boot 1: Disable Scope 2 local worker + set indefinite pause, prove 503 local_worker_disabled and 0 local runs.
        var transport1 = new LoopbackTokenTransport(scratch.Paths.State);
        await using (var host1 = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            scratch.Paths,
            transport1,
            NodeSettings.Load(scratch.Paths.Data),
            devices: () => TestNode.Devices,
            credentials: new MemoryCredentialStore(),
            mdnsPacketSink: _ => { },
            tailscale: NoTailscaleProvider.Instance,
            libraryEngine: engine))
        {
            await host1.StartAsync();
            try
            {
                var localUrl = NodeTransports.ListenAddress(host1);
                using var nodeApi = new NodeApi(ClientEndpoint.ForUrl(new Uri(localUrl), transport1.Token));
                using var localHttp = new HttpClient { BaseAddress = new Uri(localUrl) };
                localHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", transport1.Token);

                var localNodeView = await nodeApi.SetLocalWorkerEnabledAsync(false);
                Assert.False((bool)localNodeView["enabled"]!);
                Assert.Equal("disabled", (string?)localNodeView["state"]);

                var payload = LibraryAnalyzeContract.ToJson(new LibraryAnalyzeRequest(
                    [new LibraryAnalyzeItem("s2-1", TinyImageBytes)], ["visual"]));
                using (var localResp = await localHttp.PostAsJsonAsync("/v1/library/analyze", payload, NodeJson.Options))
                {
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, localResp.StatusCode);
                    Assert.Equal("local_worker_disabled", (string?)(await localResp.Content.ReadFromJsonAsync<JsonObject>())?["error"]?["code"]);
                }
                using (var poolResp = await localHttp.PostAsJsonAsync("/v1/pool/analyze", payload, NodeJson.Options))
                {
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, poolResp.StatusCode);
                    Assert.Equal("local_worker_disabled", (string?)(await poolResp.Content.ReadFromJsonAsync<JsonObject>())?["error"]?["code"]);
                }
                Assert.Equal(0, engine.CallCount);

                // Also persist an indefinite pause.
                using (var pauseResp = await localHttp.PostAsJsonAsync("/v1/controls/pause", new { untilResumed = true }))
                    Assert.Equal(HttpStatusCode.OK, pauseResp.StatusCode);
            }
            finally
            {
                await host1.StopAsync();
            }
        }

        // Boot 2: Fresh NodeHost on same scratch dir MUST load persisted localWorkerEnabled=false & paused=true!
        var transport2 = new LoopbackTokenTransport(scratch.Paths.State);
        await using (var host2 = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            scratch.Paths,
            transport2,
            NodeSettings.Load(scratch.Paths.Data),
            devices: () => TestNode.Devices,
            credentials: new MemoryCredentialStore(),
            mdnsPacketSink: _ => { },
            tailscale: NoTailscaleProvider.Instance,
            libraryEngine: engine))
        {
            await host2.StartAsync();
            try
            {
                var pool = host2.Services.GetRequiredService<ComputePoolManager>();
                Assert.False(pool.LocalWorkerEnabled);
                Assert.True(pool.Pause.IsPaused);
                Assert.Equal("indefinite", pool.Pause.GetStatus().Mode);

                var localUrl = NodeTransports.ListenAddress(host2);
                using var localHttp = new HttpClient { BaseAddress = new Uri(localUrl) };
                localHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", transport2.Token);
                var payload = LibraryAnalyzeContract.ToJson(new LibraryAnalyzeRequest(
                    [new LibraryAnalyzeItem("s2-2", TinyImageBytes)], ["visual"]));
                using var resp = await localHttp.PostAsJsonAsync("/v1/pool/analyze", payload, NodeJson.Options);
                Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
                Assert.Equal("local_worker_disabled", (string?)(await resp.Content.ReadFromJsonAsync<JsonObject>())?["error"]?["code"]);
                Assert.Equal(0, engine.CallCount);
            }
            finally
            {
                await host2.StopAsync();
            }
        }
    }

    // ----------------------------------------------------------------------------------------------------
    // 4. Finding 5: Generation anti-resurrection on quick disable/re-enable & stale peer completion discard
    // ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Finding5_anti_resurrection_blocks_queued_job_on_quick_disable_reenable_and_discards_stale_peer_completion()
    {
        await using var scratch = new ScratchHost();
        var engine = new BlockingValidEngine();
        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.SecurityPolicy = TestStageOutputs.PolicyWith(
            bindAddress: "127.0.0.1",
            acceptCompute: true,
            sendCompute: true,
            sharedApps: ["photos"]);
        settings.Save(scratch.Paths.Data);

        var peerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePeer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var peerClient = new GuardedScriptedPeerClient(async (peer, req, _, _) =>
        {
            peerEntered.TrySetResult();
            await releasePeer.Task; // Deliberately ignores ct so it returns a LATE completion after RemovePeer!
            return SimpleValidEngine.MakeValidResponse(req, peer.Id);
        });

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
            libraryEngine: engine,
            peerClient: peerClient);
        await host.StartAsync();

        try
        {
            var gateway = host.Services.GetRequiredService<NetworkGatewayService>();
            var pool = host.Services.GetRequiredService<ComputePoolManager>();
            var (_, workerToken) = gateway.StateStore.AddDevice("Gaming Desktop", DeviceKinds.Node, [TestStageOutputs.PhotosComputeGrant()]);
            var gwBase = $"https://127.0.0.1:{gateway.ListeningPort!.Value}";
            using var gwClient = CreateGatewayHttpsClient();

            // Part A: Quick disable -> re-enable of acceptCompute while Job 2 is waiting on _localExecutionGate
            // MUST permanently reject Job 2 (zero starts, anti-resurrection!).
            var (j1Entered, releaseJ1) = engine.ArmBlock("ar-1");
            var req1 = LibraryAnalyzeContract.ToJson(new LibraryAnalyzeRequest(
                [new LibraryAnalyzeItem("ar-1", TinyImageBytes)], ["visual"], SourceApp: "photos", DataCategory: DataCategories.MediaVision));
            var req2 = LibraryAnalyzeContract.ToJson(new LibraryAnalyzeRequest(
                [new LibraryAnalyzeItem("ar-2", TinyImageBytes)], ["visual"], SourceApp: "photos", DataCategory: DataCategories.MediaVision));

            var t1 = Task.Run(async () =>
            {
                using var m = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/node/v1/library/analyze")
                {
                    Content = new StringContent(req1.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", workerToken);
                return await gwClient.SendAsync(m);
            });
            await j1Entered.WaitAsync(TimeSpan.FromSeconds(5));

            var t2 = Task.Run(async () =>
            {
                using var m = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/node/v1/library/analyze")
                {
                    Content = new StringContent(req2.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", workerToken);
                return await gwClient.SendAsync(m);
            });
            await Task.Delay(120);

            // Quickly disable acceptCompute (photos share keeps HTTPS listener alive!) and IMMEDIATELY re-enable it!
            var cur = gateway.CurrentPolicy;
            await gateway.UpdatePolicyAsync(cur with { Capabilities = cur.Capabilities with { AcceptCompute = cur.Capabilities.AcceptCompute with { Enabled = false } } });
            await gateway.UpdatePolicyAsync(gateway.CurrentPolicy with { Capabilities = gateway.CurrentPolicy.Capabilities with { AcceptCompute = cur.Capabilities.AcceptCompute with { Enabled = true } } });

            releaseJ1.SetResult();
            _ = await t1;
            using var resp2 = await t2;
            Assert.Equal(HttpStatusCode.Forbidden, resp2.StatusCode);
            Assert.Equal("capability_disabled", (string?)(await resp2.Content.ReadFromJsonAsync<JsonObject>())?["error"]?["code"]);
            Assert.Equal(0, engine.StartsFor("ar-2"));
            Assert.All(pool.GetPoolStatus().Nodes, n => Assert.Equal(0, n.InFlightItems));

            // Part B: Remove outbound peer mid-flight -> late completion is discarded cleanly without resurrecting peer!
            pool.SetLocalWorkerEnabled(false);
            pool.UpsertPeer(new PoolPeerConfig("peer-late", "Gaming Desktop", "https://127.0.0.1:29998", "tok-late", InitialMsPerItem: 5));

            var poolRun = pool.AnalyzePoolAsync(new LibraryAnalyzeRequest(
                [new LibraryAnalyzeItem("late-1", TinyImageBytes)], ["visual"], SourceApp: "photos", DataCategory: DataCategories.MediaVision));
            await peerEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(pool.RemovePeer("peer-late"));
            releasePeer.SetResult();

            var ex = await Assert.ThrowsAsync<NodeFailure>(() => poolRun);
            Assert.Equal(503, ex.Status);
            Assert.DoesNotContain(pool.GetPoolStatus().Nodes, n => n.Id == "peer-late");
            Assert.All(pool.GetPoolStatus().Nodes, n => Assert.Equal(0, n.InFlightItems));
        }
        finally
        {
            await host.StopAsync();
        }
    }

    // ----------------------------------------------------------------------------------------------------
    // 5. Decision Z4: Outbound compute privacy gate across all 7 DataCategory values (0 bytes on denial)
    // ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Outbound_compute_privacy_gate_enforces_all_7_data_categories_with_zero_bytes_sent_on_denial()
    {
        await using var scratch = new ScratchHost();
        var callsByPeer = new Dictionary<string, int>(StringComparer.Ordinal);
        var peerClient = new GuardedScriptedPeerClient((peer, req, guard, _) =>
        {
            if (guard is not null && !guard())
                throw new OperationCanceledException("Guard blocked send.");
            lock (callsByPeer)
                callsByPeer[peer.Id] = callsByPeer.GetValueOrDefault(peer.Id, 0) + 1;
            return Task.FromResult(SimpleValidEngine.MakeValidResponse(req, peer.Id));
        });

        var settings = NodeSettings.Load(scratch.Paths.Data);
        // Start with default sendCompute: false + 0 inbound ports!
        settings.Save(scratch.Paths.Data);

        await using var gateway = new NetworkGatewayService(scratch.Paths, settings, mdnsPacketSink: _ => { }, tailscale: NoTailscaleProvider.Instance);
        await gateway.StartIfEnabledAsync();
        Assert.False(gateway.IsListening); // Zero inbound ports!

        var pause = new PauseControl();
        using var pool = new ComputePoolManager(
            scratch.Paths.State,
            new SimpleValidEngine(),
            gateway,
            pause,
            () => [],
            peerClient: peerClient);
        pool.SetLocalWorkerEnabled(false);

        pool.UpsertPeer(new PoolPeerConfig("gaming-desktop", "Gaming Desktop", "https://127.0.0.1:28011", "tok-gd", InitialMsPerItem: 5));
        pool.UpsertPeer(new PoolPeerConfig("home-server", "Home Server", "https://127.0.0.1:28012", "tok-hs", InitialMsPerItem: 10));

        // 1. With default sendCompute.enabled == false, ZERO calls hit any peer even for media_vision!
        var deniedDefault = await Assert.ThrowsAsync<NodeFailure>(() => pool.AnalyzePoolAsync(new LibraryAnalyzeRequest(
            [new LibraryAnalyzeItem("def-1", TinyImageBytes)], ["visual"], SourceApp: "photos", DataCategory: DataCategories.MediaVision)));
        Assert.Equal(503, deniedDefault.Status);
        Assert.Empty(callsByPeer);
        Assert.False(gateway.IsListening);

        // 2. Enable sendCompute (still ZERO inbound ports!) with Gaming Desktop (photos + media_vision) and Home Server (all non-medical).
        var policy = gateway.CurrentPolicy with
        {
            Capabilities = gateway.CurrentPolicy.Capabilities with
            {
                SendCompute = new SendComputeCapability(Enabled: true, LocalOnlyCategories: [DataCategories.HealthMedical]),
            },
            OutboundPeers = new Dictionary<string, OutboundPeerPolicy>(StringComparer.Ordinal)
            {
                ["gaming-desktop"] = new(
                    "gaming-desktop", "Gaming Desktop", Enabled: true,
                    ScopeAllowList.Of(["photos"]),
                    ScopeAllowList.Of([DataCategories.MediaVision]),
                    DeniedDataCategories: null, PeerGeneration: 1),
                ["home-server"] = new(
                    "home-server", "Home Server", Enabled: true,
                    ScopeAllowList.Wildcard,
                    ScopeAllowList.Of([
                        DataCategories.MediaVision,
                        DataCategories.MapsPlaces,
                        DataCategories.PublicCorpus,
                        DataCategories.PersonalNotes,
                        DataCategories.Correspondence,
                        DataCategories.Financial,
                    ]),
                    DeniedDataCategories: null, PeerGeneration: 1),
            },
        };
        await gateway.UpdatePolicyAsync(policy);
        Assert.False(gateway.IsListening); // Enabling sendCompute + outbound peers MUST open 0 inbound ports!

        // 3. Evaluate every single one of the 7 canonical DataCategory values:
        // health_medical -> local-only -> ZERO bytes sent to ANY peer!
        await Assert.ThrowsAsync<NodeFailure>(() => pool.AnalyzePoolAsync(new LibraryAnalyzeRequest(
            [new LibraryAnalyzeItem("cat-health", TinyImageBytes)], ["visual"], SourceApp: "health", DataCategory: DataCategories.HealthMedical)));
        Assert.Empty(callsByPeer);

        // personal_notes, correspondence, financial, maps_places, public_corpus -> ONLY home-server (0 calls to gaming-desktop!).
        foreach (var (app, category) in new[]
        {
            ("study", DataCategories.PublicCorpus),
            ("photos", DataCategories.MapsPlaces),
            ("notes", DataCategories.PersonalNotes),
            ("conversations", DataCategories.Correspondence),
            ("finance", DataCategories.Financial),
        })
        {
            var res = await pool.AnalyzePoolAsync(new LibraryAnalyzeRequest(
                [new LibraryAnalyzeItem($"cat-{category}", TinyImageBytes)], ["visual"], SourceApp: app, DataCategory: category));
            Assert.Equal(1, res.ItemsByNode.GetValueOrDefault("home-server"));
            Assert.Equal(0, callsByPeer.GetValueOrDefault("gaming-desktop", 0));
        }
        Assert.Equal(5, callsByPeer["home-server"]);
        Assert.Equal(0, callsByPeer.GetValueOrDefault("gaming-desktop", 0));

        // photos + media_vision: disable home-server so Gaming Desktop is the sole eligible peer and verify it runs cleanly.
        pool.SetPeerEnabled("home-server", false);
        var mediaRes = await pool.AnalyzePoolAsync(new LibraryAnalyzeRequest(
            [new LibraryAnalyzeItem("cat-media", TinyImageBytes)], ["visual"], SourceApp: "photos", DataCategory: DataCategories.MediaVision));
        Assert.Equal(1, mediaRes.ItemsByNode.GetValueOrDefault("gaming-desktop"));
        Assert.Equal(1, callsByPeer["gaming-desktop"]);

        // With home-server disabled, personal_notes must NEVER route to Gaming Desktop (0 extra calls).
        await Assert.ThrowsAsync<NodeFailure>(() => pool.AnalyzePoolAsync(new LibraryAnalyzeRequest(
            [new LibraryAnalyzeItem("cat-notes-blocked", TinyImageBytes)], ["visual"], SourceApp: "notes", DataCategory: DataCategories.PersonalNotes)));
        Assert.Equal(1, callsByPeer["gaming-desktop"]);
    }

    // ----------------------------------------------------------------------------------------------------
    // 6. Finding 8: Unified WorkAdmissionTracker + NodeDrain across private & gateway -> 503 drain_timeout
    // ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Finding8_unified_drain_tracks_both_listeners_returns_draining_health_and_aborts_update_with_503_drain_timeout()
    {
        await using var scratch = new ScratchHost();
        var engine = new BlockingValidEngine();
        var installDir = Path.Combine(scratch.Root, "install");
        Directory.CreateDirectory(installDir);
        await File.WriteAllTextAsync(Path.Combine(installDir, "version.txt"), "0.9.1");

        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.SecurityPolicy = TestStageOutputs.PolicyWith(
            bindAddress: "127.0.0.1",
            acceptCompute: true,
            allowRemoteAdmin: true,
            sharedApps: ["photos"]);
        settings.Save(scratch.Paths.Data);

        var updateEnv = new NodeUpdateEnvironment(
            InstalledVersion: "0.9.1",
            TargetRid: System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier,
            InstallKind: "standalone-tarball",
            IsStandalone: true,
            InstallDirectory: installDir,
            FeedUrl: "https://updates.invalid.example/minnex-update.json",
            TrustAnchors: [],
            DrainWaitTimeout: TimeSpan.FromMilliseconds(350));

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
            libraryEngine: engine,
            updateEnvironment: updateEnv);
        await host.StartAsync();

        try
        {
            var gateway = host.Services.GetRequiredService<NetworkGatewayService>();
            var (_, adminToken) = gateway.StateStore.AddDevice(
                "Laptop",
                DeviceKinds.Desktop,
                [ApprovedGrantTemplate.AdminUpdate(), TestStageOutputs.PhotosComputeGrant()]);
            var gwBase = $"https://127.0.0.1:{gateway.ListeningPort!.Value}";
            var localUrl = NodeTransports.ListenAddress(host);

            using var localHttp = new HttpClient { BaseAddress = new Uri(localUrl) };
            localHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", transport.Token);
            using var gwClient = CreateGatewayHttpsClient();

            // Hold ONE single local /v1/library/analyze job in flight (proving Held <= 1 heuristic is GONE!).
            var (jobEntered, releaseJob) = engine.ArmBlock("drain-blocker");
            var jobPayload = LibraryAnalyzeContract.ToJson(new LibraryAnalyzeRequest(
                [new LibraryAnalyzeItem("drain-blocker", TinyImageBytes)], ["visual"]));
            var activeLocalJob = localHttp.PostAsJsonAsync("/v1/library/analyze", jobPayload, NodeJson.Options);
            await jobEntered.WaitAsync(TimeSpan.FromSeconds(5));

            // Acquire handover coordinator lease and pause new work across BOTH private and gateway listeners.
            var drain = host.Services.GetRequiredService<NodeDrain>();
            using var coordinatorLease = drain.AcquireHandoverCoordinator(out var adminOpId);
            var pauseLease = drain.PauseNewWork();
            try
            {
                Assert.True(drain.RefusingNewWork);

                // During drain: BOTH private /health AND gateway /node/health report status: "draining",
                // and new work on BOTH listeners returns 503 draining!
                var privateHealth = await localHttp.GetFromJsonAsync<JsonObject>("/health");
                Assert.Equal("draining", (string?)privateHealth?["status"]);

                using (var gwHealthReq = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/node/health"))
                {
                    gwHealthReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
                    var gwHealthResp = await gwClient.SendAsync(gwHealthReq);
                    Assert.Equal(HttpStatusCode.OK, gwHealthResp.StatusCode);
                    Assert.Equal("draining", (string?)(await gwHealthResp.Content.ReadFromJsonAsync<JsonObject>())?["status"]);
                }

                using (var newPrivateReq = await localHttp.PostAsJsonAsync("/v1/library/analyze", jobPayload, NodeJson.Options))
                {
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, newPrivateReq.StatusCode);
                    Assert.Equal("draining", (string?)(await newPrivateReq.Content.ReadFromJsonAsync<JsonObject>())?["error"]?["code"]);
                }
                using (var newGwReq = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/"))
                {
                    newGwReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
                    var newGwResp = await gwClient.SendAsync(newGwReq);
                    Assert.Equal(HttpStatusCode.ServiceUnavailable, newGwResp.StatusCode);
                    Assert.Equal("draining", (string?)(await newGwResp.Content.ReadFromJsonAsync<JsonObject>())?["error"]?["code"]);
                }

                // Explicit operation-ID exclusion sees the 1 active local job (never fooled by Held <= 1!) and times out cleanly!
                var waitResult = await drain.Work.WaitForDrainAsync(TimeSpan.FromMilliseconds(250), excludedOperationId: adminOpId);
                Assert.False(waitResult.Drained);
                Assert.True(waitResult.TimedOut);
                Assert.True(waitResult.RemainingCount >= 1);
                Assert.Contains("ComputeJob", waitResult.ActiveKinds);

                // Releasing the job lets WaitForDrainAsync drain cleanly!
                releaseJob.SetResult();
                using var completedJob = await activeLocalJob;
                Assert.Equal(HttpStatusCode.OK, completedJob.StatusCode);

                var drainedResult = await drain.Work.WaitForDrainAsync(TimeSpan.FromSeconds(2), excludedOperationId: adminOpId);
                Assert.True(drainedResult.Drained);
                Assert.Equal(0, drainedResult.RemainingCount);
            }
            finally
            {
                pauseLease.Dispose();
            }

            Assert.False(drain.RefusingNewWork);
            var recoveredHealth = await localHttp.GetFromJsonAsync<JsonObject>("/health");
            Assert.Equal("ok", (string?)recoveredHealth?["status"]);
        }
        finally
        {
            await host.StopAsync();
        }
    }

    // ----------------------------------------------------------------------------------------------------
    // 7. Finding 10: Strict offloaded output validation, request-order reassembly & cross-chunk model parity
    // ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Finding10_strict_output_validation_rejects_malformed_results_reassembles_order_and_enforces_cross_chunk_model_parity()
    {
        // 1. Duplicate request item IDs -> 400 duplicate_item_id!
        var dupReqJson = new JsonObject
        {
            ["items"] = new JsonArray
            {
                new JsonObject { ["id"] = "dup-1", ["medium512"] = Convert.ToBase64String(TinyImageBytes) },
                new JsonObject { ["id"] = "dup-1", ["medium512"] = Convert.ToBase64String(TinyImageBytes) },
            },
            ["stages"] = new JsonArray { "visual" },
        };
        var dupEx = Assert.Throws<NodeFailure>(() => LibraryAnalyzeContract.ParseJson(dupReqJson));
        Assert.Equal(400, dupEx.Status);
        Assert.Equal("duplicate_item_id", dupEx.Code);

        var twoItemReq = new LibraryAnalyzeRequest(
            [new LibraryAnalyzeItem("a", TinyImageBytes), new LibraryAnalyzeItem("b", TinyImageBytes)],
            ["visual", "sensitivity"]);
        var models = LibraryAnalyzeContract.CatalogModelsForStages(twoItemReq.Stages);

        // 2. Duplicate response ID at matching count (["a", "a"] for ["a", "b"]) -> rejected!
        var dupResp = new LibraryAnalyzeResponse(
            [
                new LibraryAnalyzeItemResult("a", TestStageOutputs.BuildOutputsForStages(twoItemReq.Stages, 0)),
                new LibraryAnalyzeItemResult("a", TestStageOutputs.BuildOutputsForStages(twoItemReq.Stages, 1)),
            ],
            models, "peer-bad", "gpu");
        var pEx1 = Assert.Throws<LibraryAnalyzeValidationException>(() => LibraryAnalyzeContract.ValidateResponse(twoItemReq, dupResp));
        Assert.Equal("duplicate_result_ids", pEx1.Code);

        // 3. Missing stage output -> rejected!
        var missingStageResp = new LibraryAnalyzeResponse(
            [
                new LibraryAnalyzeItemResult("a", new JsonObject { ["visual"] = TestStageOutputs.BuildStageOutput("visual") }),
                new LibraryAnalyzeItemResult("b", TestStageOutputs.BuildOutputsForStages(twoItemReq.Stages)),
            ],
            models, "peer-bad", "gpu");
        Assert.Throws<LibraryAnalyzeValidationException>(() => LibraryAnalyzeContract.ValidateResponse(twoItemReq, missingStageResp));

        // 4. Wrong embedding dimension (128 instead of 768) -> rejected!
        var wrongDimOut = TestStageOutputs.BuildOutputsForStages(twoItemReq.Stages);
        wrongDimOut["visual"]!["embedding"] = TestStageOutputs.UnitVector(128);
        var wrongDimResp = new LibraryAnalyzeResponse(
            [
                new LibraryAnalyzeItemResult("a", wrongDimOut),
                new LibraryAnalyzeItemResult("b", TestStageOutputs.BuildOutputsForStages(twoItemReq.Stages)),
            ],
            models, "peer-bad", "gpu");
        Assert.Throws<LibraryAnalyzeValidationException>(() => LibraryAnalyzeContract.ValidateResponse(twoItemReq, wrongDimResp));

        // 5. Out-of-range sensitivity score (1.5) -> rejected!
        var badScoreOut = TestStageOutputs.BuildOutputsForStages(twoItemReq.Stages);
        badScoreOut["sensitivity"]!["score"] = 1.5;
        var badScoreResp = new LibraryAnalyzeResponse(
            [
                new LibraryAnalyzeItemResult("a", badScoreOut),
                new LibraryAnalyzeItemResult("b", TestStageOutputs.BuildOutputsForStages(twoItemReq.Stages)),
            ],
            models, "peer-bad", "gpu");
        Assert.Throws<LibraryAnalyzeValidationException>(() => LibraryAnalyzeContract.ValidateResponse(twoItemReq, badScoreResp));

        // 6. Reversed valid order (["b", "a"]) -> deterministically reassembled as ["a", "b"]!
        var reversedResp = new LibraryAnalyzeResponse(
            [
                new LibraryAnalyzeItemResult("b", TestStageOutputs.BuildOutputsForStages(twoItemReq.Stages, 2)),
                new LibraryAnalyzeItemResult("a", TestStageOutputs.BuildOutputsForStages(twoItemReq.Stages, 1)),
            ],
            models, "peer-ok", "gpu");
        LibraryAnalyzeContract.ValidateResponse(twoItemReq, reversedResp);
        var ordered = LibraryAnalyzeContract.ReassembleInRequestOrder(twoItemReq, reversedResp.Results);
        Assert.Equal(["a", "b"], ordered.Select(r => r.Id).ToArray());

        // 7. Cross-chunk model digest mismatch across 2 chunks in ComputePool -> terminal 409 model_mismatch!
        await using var scratch = new ScratchHost();
        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.SecurityPolicy = TestStageOutputs.PolicyWith(sendCompute: true);
        await using var gateway = new NetworkGatewayService(scratch.Paths, settings, mdnsPacketSink: _ => { }, tailscale: NoTailscaleProvider.Instance);

        var chunkCalls = 0;
        var mismatchPeer = new GuardedScriptedPeerClient((peer, req, _, _) =>
        {
            var idx = Interlocked.Increment(ref chunkCalls);
            var sha = idx == 1 ? new string('a', 64) : new string('b', 64);
            var results = req.Items.Select((it, i) =>
                new LibraryAnalyzeItemResult(it.Id, TestStageOutputs.BuildOutputsForStages(req.Stages, i))).ToArray();
            return Task.FromResult(new LibraryAnalyzeResponse(
                results,
                [new ModelUsed("siglip2-base-patch16-224", "1.0.0", sha)],
                peer.Id,
                "gpu"));
        });

        using var pool = new ComputePoolManager(
            scratch.Paths.State,
            new SimpleValidEngine(),
            gateway,
            new PauseControl(),
            () => [],
            peerClient: mismatchPeer);
        pool.SetLocalWorkerEnabled(false);
        pool.UpsertPeer(new PoolPeerConfig("peer-drift", "Gaming Desktop", "https://127.0.0.1:28099", "tok", InitialMsPerItem: 5));

        // 8 items = 2 chunks of 4 -> chunk 1 returns sha 'aaa...', chunk 2 returns sha 'bbb...' -> 409 model_mismatch!
        var eightItems = Enumerable.Range(0, 8).Select(i => new LibraryAnalyzeItem($"c-{i}", TinyImageBytes)).ToArray();
        var mismatchEx = await Assert.ThrowsAsync<NodeFailure>(() =>
            pool.AnalyzePoolAsync(new LibraryAnalyzeRequest(eightItems, ["visual"], SourceApp: "photos", DataCategory: DataCategories.MediaVision)));
        Assert.Equal(409, mismatchEx.Status);
        Assert.Equal("model_mismatch", mismatchEx.Code);
    }

    static async Task AssertPortClosedAsync(int port)
    {
        using var tcp = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(() => tcp.ConnectAsync(IPAddress.Loopback, port));
    }

    sealed class SimpleValidEngine : ILibraryAnalysisEngine
    {
        int _calls;
        public int CallCount => Volatile.Read(ref _calls);

        public IReadOnlyList<ModelUsed> ModelsForStages(IReadOnlyList<string> stages) =>
            LibraryAnalyzeContract.CatalogModelsForStages(stages);

        public Task<LibraryAnalyzeResponse> AnalyzeAsync(LibraryAnalyzeRequest request, string nodeId, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(MakeValidResponse(request, nodeId));
        }

        public static LibraryAnalyzeResponse MakeValidResponse(LibraryAnalyzeRequest request, string nodeId) =>
            new(
                request.Items.Select((item, idx) =>
                    new LibraryAnalyzeItemResult(item.Id, TestStageOutputs.BuildOutputsForStages(request.Stages, idx))).ToArray(),
                LibraryAnalyzeContract.CatalogModelsForStages(request.Stages),
                nodeId,
                "cpu");
    }

    sealed class BlockingValidEngine : ILibraryAnalysisEngine
    {
        readonly object _gate = new();
        string? _blockItem;
        TaskCompletionSource? _entered;
        TaskCompletionSource? _release;
        readonly Dictionary<string, int> _starts = new(StringComparer.Ordinal);

        public IReadOnlyList<ModelUsed> ModelsForStages(IReadOnlyList<string> stages) =>
            LibraryAnalyzeContract.CatalogModelsForStages(stages);

        public (Task Entered, TaskCompletionSource Release) ArmBlock(string itemId)
        {
            lock (_gate)
            {
                _blockItem = itemId;
                _entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return (_entered.Task, _release);
            }
        }

        public int StartsFor(string itemId) { lock (_gate) return _starts.GetValueOrDefault(itemId, 0); }

        public async Task<LibraryAnalyzeResponse> AnalyzeAsync(LibraryAnalyzeRequest request, string nodeId, CancellationToken ct)
        {
            TaskCompletionSource? entered = null;
            TaskCompletionSource? release = null;
            lock (_gate)
            {
                foreach (var it in request.Items)
                {
                    _starts[it.Id] = _starts.GetValueOrDefault(it.Id, 0) + 1;
                    if (_blockItem is not null && string.Equals(it.Id, _blockItem, StringComparison.Ordinal))
                    {
                        entered = _entered;
                        release = _release;
                        _blockItem = null;
                    }
                }
            }
            if (entered is not null && release is not null)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            return SimpleValidEngine.MakeValidResponse(request, nodeId);
        }
    }

    sealed class GuardedScriptedPeerClient(
        Func<PoolPeerConfig, LibraryAnalyzeRequest, Func<bool>?, CancellationToken, Task<LibraryAnalyzeResponse>> handler) : IGuardedPeerAnalysisClient
    {
        public Task<LibraryAnalyzeResponse> AnalyzeAsync(PoolPeerConfig peer, LibraryAnalyzeRequest request, CancellationToken ct) =>
            handler(peer, request, null, ct);

        public Task<LibraryAnalyzeResponse> AnalyzeAsync(PoolPeerConfig peer, LibraryAnalyzeRequest request, Func<bool>? preSendGuard, CancellationToken ct) =>
            handler(peer, request, preSendGuard, ct);

        public void Dispose() { }
    }
}
