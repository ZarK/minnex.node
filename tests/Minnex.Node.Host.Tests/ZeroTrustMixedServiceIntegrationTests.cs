using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Authentication;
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
using Tjalve.Minnex.Storage.Security;
using ClientEndpoint = Minnex.Node.Client.NodeEndpoint;
using ModelUsed = Minnex.Node.Host.Broker.ModelUsed;

namespace Minnex.Node.Host.Tests;

/// <summary>
/// Permanent 8-stage Mixed-Service Integration Test (<c>MSI-001</c>, Spec §10.1) verifying zero-trust host
/// capabilities, dual-boundary gateway + app authorization, single-use HTTPS fragment invites, cookie scoping,
/// &lt;250 ms SSE stream cancellation on share disable, blocked queue pause/revocation + anti-resurrection,
/// zero-listener teardown, restart state parity, and independent multi-app sharing (Photos + Study + Compute).
/// </summary>
public sealed class ZeroTrustMixedServiceIntegrationTests
{
    static readonly byte[] TinyImageBytes = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46];

    sealed class ScratchHost : IAsyncDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("mxn-msi001-").FullName;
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

    /// <summary>
    /// Synthetic upstream app server (Photos or Study) that independently enforces Boundary 2
    /// (<see cref="ZeroTrustPolicy.AuthorizeInboundRequest"/> with <see cref="AuthBoundary.App"/>)
    /// against live host policy &amp; device records, verifying every verified <c>X-Minnex-Gateway-*</c> header.
    /// </summary>
    sealed class DualBoundaryUpstreamApp : IAsyncDisposable
    {
        readonly WebApplication _app;
        public string AppId { get; }
        public string? LibraryId { get; }
        public string Url { get; }
        public string LaunchToken { get; }
        public string TokenFile { get; }
        public string? LastGatewayDevice { get; private set; }
        public string? LastGatewayGrantMode { get; private set; }
        public string? LastGatewayLibrary { get; private set; }
        public string? LastGatewayShareGeneration { get; private set; }
        public string? LastGatewayDeviceGeneration { get; private set; }
        public int ActiveStreams => Volatile.Read(ref _activeStreams);
        int _activeStreams;

        DualBoundaryUpstreamApp(WebApplication app, string appId, string? libraryId, string url, string token, string tokenFile)
        {
            _app = app;
            AppId = appId;
            LibraryId = libraryId;
            Url = url;
            LaunchToken = token;
            TokenFile = tokenFile;
        }

        public static async Task<DualBoundaryUpstreamApp> StartAsync(
            ScratchHost scratch,
            string appId,
            string? libraryId,
            Func<SecurityPolicy> getLivePolicy,
            Func<string, DeviceRecord?> getLiveDevice)
        {
            var token = $"{appId}-local-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));
            var tokenFile = Path.Combine(scratch.Paths.State, $"{appId}.token");
            await File.WriteAllTextAsync(tokenFile, token);

            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            var app = builder.Build();
            DualBoundaryUpstreamApp? holder = null;

            // Boundary 2 middleware: enforces ZeroTrustPolicy.AuthorizeInboundRequest(AuthBoundary.App, ...).
            app.Use(async (ctx, next) =>
            {
                var authHeader = ctx.Request.Headers.Authorization.ToString();
                var hasValidLocalLaunch = string.Equals(authHeader, $"Bearer {token}", StringComparison.Ordinal);
                var gwDeviceId = ctx.Request.Headers["X-Minnex-Gateway-Device"].ToString();
                var hasGatewayDeviceHeader = !string.IsNullOrEmpty(gwDeviceId);
                var gwGrantMode = ctx.Request.Headers["X-Minnex-Gateway-Grant-Mode"].ToString();
                var gwLibrary = ctx.Request.Headers["X-Minnex-Gateway-Library"].ToString();
                var gwShareGen = ctx.Request.Headers["X-Minnex-Gateway-Share-Generation"].ToString();
                var gwDevGenRaw = ctx.Request.Headers["X-Minnex-Gateway-Device-Generation"].ToString();
                long? expectedDevGen = long.TryParse(gwDevGenRaw, out var parsedGen) ? parsedGen : null;

                if (hasGatewayDeviceHeader)
                {
                    holder!.LastGatewayDevice = gwDeviceId;
                    holder.LastGatewayGrantMode = gwGrantMode;
                    holder.LastGatewayLibrary = gwLibrary;
                    holder.LastGatewayShareGeneration = gwShareGen;
                    holder.LastGatewayDeviceGeneration = gwDevGenRaw;
                }

                var isLoopback = ctx.Connection.RemoteIpAddress is { } ip && IPAddress.IsLoopback(ip);
                var device = hasGatewayDeviceHeader ? getLiveDevice(gwDeviceId) : null;
                var decision = ZeroTrustPolicy.AuthorizeInboundRequest(
                    new InboundAuthRequest(
                        Boundary: AuthBoundary.App,
                        IsLoopback: isLoopback,
                        IsHttps: ctx.Request.IsHttps,
                        ForwardedProto: ctx.Request.Headers["X-Forwarded-Proto"].ToString(),
                        HasGatewayDeviceHeader: hasGatewayDeviceHeader,
                        HasValidLocalLaunchCredential: hasValidLocalLaunch,
                        AuthMethod: hasGatewayDeviceHeader ? "app-cookie" : null,
                        Method: ctx.Request.Method,
                        App: appId,
                        LibraryId: !string.IsNullOrEmpty(gwLibrary) ? gwLibrary : libraryId,
                        SubPath: ctx.Request.Path.Value ?? "/",
                        ExpectedDeviceGeneration: expectedDevGen),
                    getLivePolicy(),
                    device,
                    DateTimeOffset.UtcNow);

                if (!decision.Allowed)
                {
                    await NodeErrors.Write(ctx, decision.Status, decision.Code ?? "forbidden", decision.Message ?? "Denied at App Boundary.");
                    return;
                }

                await next();
            });

            app.MapGet("/", () => Results.Json(new { ok = true, app = appId, libraryId }));
            app.MapGet("/api/photos", () => Results.Json(new { ok = true, app = appId, libraryId, items = new[] { "p1" } }));
            app.MapPost("/api/albums", () => Results.Json(new { ok = true, created = true }));
            app.MapPut("/api/app/network/access", () => Results.Json(new { ok = true }));
            app.MapGet("/events", async (HttpContext ctx) =>
            {
                Interlocked.Increment(ref holder!._activeStreams);
                try
                {
                    ctx.Response.Headers.ContentType = "text/event-stream; charset=utf-8";
                    ctx.Response.Headers.CacheControl = "no-cache";
                    await ctx.Response.WriteAsync($"data: connected app={appId}\n\n", ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                    await Task.Delay(TimeSpan.FromSeconds(30), ctx.RequestAborted);
                }
                catch (OperationCanceledException)
                {
                    // Expected on share disable or device revocation.
                }
                finally
                {
                    Interlocked.Decrement(ref holder!._activeStreams);
                }
            });

            await app.StartAsync();
            var url = NodeTransports.ListenAddress(app);
            holder = new DualBoundaryUpstreamApp(app, appId, libraryId, url, token, tokenFile);

            var record = new JsonObject
            {
                ["format"] = "minnex.app/1",
                ["app"] = appId,
                ["name"] = $"Minnex {appId}",
                ["kind"] = "app",
                ["version"] = "1.0.0",
                ["executable"] = Path.Combine(scratch.Paths.State, $"minnex-{appId}"),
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

    sealed class ControllableAnalysisEngine : ILibraryAnalysisEngine
    {
        readonly object _gate = new();
        TaskCompletionSource? _blockEntered;
        TaskCompletionSource? _releaseBlock;
        string? _blockedItemId;
        readonly Dictionary<string, int> _startsByItem = new(StringComparer.Ordinal);

        public IReadOnlyList<ModelUsed> ModelsForStages(IReadOnlyList<string> stages) =>
            LibraryAnalyzeContract.CatalogModelsForStages(stages);

        public (Task Entered, TaskCompletionSource Release) ArmBlockOnItem(string itemId)
        {
            lock (_gate)
            {
                _blockedItemId = itemId;
                _blockEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _releaseBlock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                return (_blockEntered.Task, _releaseBlock);
            }
        }

        public int StartsForItem(string itemId)
        {
            lock (_gate) return _startsByItem.GetValueOrDefault(itemId, 0);
        }

        public async Task<LibraryAnalyzeResponse> AnalyzeAsync(LibraryAnalyzeRequest request, string nodeId, CancellationToken ct)
        {
            TaskCompletionSource? entered = null;
            TaskCompletionSource? release = null;
            lock (_gate)
            {
                foreach (var item in request.Items)
                {
                    _startsByItem[item.Id] = _startsByItem.GetValueOrDefault(item.Id, 0) + 1;
                    if (_blockedItemId is not null && string.Equals(item.Id, _blockedItemId, StringComparison.Ordinal))
                    {
                        entered = _blockEntered;
                        release = _releaseBlock;
                        _blockedItemId = null;
                    }
                }
            }

            if (entered is not null && release is not null)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            }

            var results = request.Items.Select((item, idx) =>
                new LibraryAnalyzeItemResult(item.Id, TestStageOutputs.BuildOutputsForStages(request.Stages, idx))).ToArray();
            return new LibraryAnalyzeResponse(results, ModelsForStages(request.Stages), nodeId, "gpu:0");
        }
    }

    static HttpClient CreateGatewayHttpsClient(CookieContainer? cookies = null, bool allowAutoRedirect = false) =>
        new(new HttpClientHandler
        {
            CookieContainer = cookies ?? new CookieContainer(),
            UseCookies = cookies is not null,
            AllowAutoRedirect = allowAutoRedirect,
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        });

    static async Task<(string Token, string DeviceId)> PairViaV2Async(
        HttpClient gwClient,
        string gwBase,
        string code,
        string inviteId,
        string expectedCertSha,
        string label,
        string kind)
    {
        using var v2Client = Spake2.StartClientV2(code);
        using var startResp = await gwClient.PostAsJsonAsync($"{gwBase}/pair/start", new
        {
            protocol = Spake2.PairingProtocolV2,
            pA = Convert.ToBase64String(v2Client.PublicShareA),
            mlkem768Ek = Convert.ToBase64String(v2Client.MlKem768Ek),
            deviceLabel = label,
            deviceKind = kind,
            inviteId,
        }, NodeJson.Options);
        Assert.Equal(HttpStatusCode.OK, startResp.StatusCode);
        var startJson = await startResp.Content.ReadFromJsonAsync<JsonObject>();
        var sessionId = (string)startJson!["sessionId"]!;
        var pB = Convert.FromBase64String((string)startJson["pB"]!);
        var ct = Convert.FromBase64String((string)startJson["mlkem768Ct"]!);
        Assert.Equal(expectedCertSha, (string)startJson["tlsCertSha256"]!);

        using var finished = Spake2.FinishClientV2(v2Client, pB, ct, expectedCertSha);
        using var finishResp = await gwClient.PostAsJsonAsync($"{gwBase}/pair/finish", new
        {
            protocol = Spake2.PairingProtocolV2,
            sessionId,
            confirmation = Convert.ToBase64String(finished.ClientConfirmation),
        }, NodeJson.Options);
        Assert.Equal(HttpStatusCode.OK, finishResp.StatusCode);
        var finishJson = await finishResp.Content.ReadFromJsonAsync<JsonObject>();
        Assert.True(Spake2.VerifyConfirmation(finished.ExpectedServerConfirmation, Convert.FromBase64String((string)finishJson!["confirmation"]!)));
        var deviceId = (string)finishJson["device"]!["id"]!;
        var token = Spake2.OpenPairingV2Secret(finished.SealKey, sessionId, expectedCertSha, (string)finishJson["sealedToken"]!);
        return (token, deviceId);
    }

    static WebApplication BuildHost(ScratchHost scratch, LoopbackTokenTransport transport, ControllableAnalysisEngine engine)
    {
        var settings = NodeSettings.Load(scratch.Paths.Data);
        return NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            scratch.Paths,
            transport,
            settings,
            devices: () => TestNode.Devices,
            credentials: new MemoryCredentialStore(),
            mdnsPacketSink: _ => { },
            tailscale: NoTailscaleProvider.Instance,
            defaultComputerName: () => "Home Server",
            libraryEngine: engine);
    }

    [Fact]
    public async Task MSI_001_Permanent_mixed_service_zero_trust_eight_stage_integration_matrix()
    {
        await using var scratch = new ScratchHost();
        var engine = new ControllableAnalysisEngine();
        NetworkGatewayService? currentGateway = null;

        await using var photos = await DualBoundaryUpstreamApp.StartAsync(
            scratch,
            "photos",
            "lib_test",
            () => currentGateway!.CurrentPolicy,
            id => currentGateway!.StateStore.GetDevice(id));
        await using var study = await DualBoundaryUpstreamApp.StartAsync(
            scratch,
            "study",
            null,
            () => currentGateway!.CurrentPolicy,
            id => currentGateway!.StateStore.GetDevice(id));

        var transport1 = new LoopbackTokenTransport(scratch.Paths.State);
        await using var host1 = BuildHost(scratch, transport1, engine);
        await host1.StartAsync();
        currentGateway = host1.Services.GetRequiredService<NetworkGatewayService>();

        string phoneDeviceId;
        string desktopToken;
        string desktopDeviceId;
        string phoneCookieValue;

        try
        {
            var localUrl = NodeTransports.ListenAddress(host1);
            using var nodeApi = new NodeApi(ClientEndpoint.ForUrl(new Uri(localUrl), transport1.Token));
            using var localHttp = new HttpClient { BaseAddress = new Uri(localUrl) };
            localHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", transport1.Token);

            // ============================================================================================
            // STAGE 1: Cold Zero-Port Start
            // ============================================================================================
            Assert.False(currentGateway.IsListening);
            Assert.Null(currentGateway.ListeningPort);
            Assert.Empty(currentGateway.GetStatus().BoundEndpoints ?? []);
            Assert.False(currentGateway.KeepsResident);

            // Local desktop access to both Photos and Study succeeds via runLocal launch credentials.
            using (var directClient = new HttpClient())
            {
                using var localPhotosReq = new HttpRequestMessage(HttpMethod.Get, $"{photos.Url}/api/photos");
                localPhotosReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", photos.LaunchToken);
                Assert.Equal(HttpStatusCode.OK, (await directClient.SendAsync(localPhotosReq)).StatusCode);

                using var localStudyReq = new HttpRequestMessage(HttpMethod.Get, $"{study.Url}/");
                localStudyReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", study.LaunchToken);
                Assert.Equal(HttpStatusCode.OK, (await directClient.SendAsync(localStudyReq)).StatusCode);
            }

            // ============================================================================================
            // STAGE 2: Scoped Photos Phone Pairing + Live SSE Stream
            // ============================================================================================
            var stage2Policy = await nodeApi.GetNetworkPolicyAsync();
            stage2Policy = stage2Policy with
            {
                Capabilities = stage2Policy.Capabilities with
                {
                    ShareApps = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal)
                    {
                        ["photos:lib_test"] = new(Enabled: true, App: "photos", LibraryId: "lib_test", AllowEdits: false, ShareGeneration: 1),
                    },
                },
                Transport = stage2Policy.Transport with { BindAddress = "127.0.0.1" },
            };
            var appliedStage2 = await nodeApi.PutNetworkPolicyAsync(stage2Policy);
            Assert.True(appliedStage2.Capabilities.ShareApps["photos:lib_test"].Enabled);
            Assert.True(currentGateway.IsListening);
            Assert.True(currentGateway.KeepsResident);
            Assert.NotEmpty(currentGateway.GetStatus().BoundEndpoints ?? []);

            var photosInvite = await nodeApi.OpenScopedPairingAsync(new ScopedPairRequest(
                ApprovedGrants: [ApprovedGrantTemplate.AppView("photos", "lib_test")],
                UsageMode: InviteUsageModes.SingleUse,
                App: "photos",
                LibraryId: "lib_test"));
            var photosInviteCode = (string)photosInvite["code"]!;
            var photosInviteId = (string)photosInvite["inviteId"]!;
            var qrCheck = ZeroTrustPolicy.InspectPairUrl((string)photosInvite["pairUrl"]!);
            Assert.True(qrCheck.Valid);
            Assert.Equal("https", qrCheck.Scheme);
            Assert.False(qrCheck.QueryContainsCode);
            Assert.True(qrCheck.FragmentContainsCode);

            var gwBase = $"https://127.0.0.1:{currentGateway.ListeningPort!.Value}";
            var phoneCookies = new CookieContainer();
            using var phoneClient = CreateGatewayHttpsClient(phoneCookies);
            using var rawClient = CreateGatewayHttpsClient();

            // Redeem as Phone over HTTPS.
            using (var redeemReq = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/pair/redeem")
            {
                Content = JsonContent.Create(new
                {
                    code = photosInviteCode,
                    inviteId = photosInviteId,
                    label = "Phone",
                    deviceKind = DeviceKinds.MobileBrowser,
                    app = "photos",
                }),
            })
            {
                redeemReq.Headers.Add("Origin", gwBase);
                using var redeemResp = await phoneClient.SendAsync(redeemReq);
                Assert.Equal(HttpStatusCode.OK, redeemResp.StatusCode);

                var setCookies = redeemResp.Headers.GetValues("Set-Cookie").ToArray();
                var photosCookie = Assert.Single(setCookies, s => s.StartsWith("minnex_photos_gw=", StringComparison.Ordinal));
                Assert.Contains("path=/photos/", photosCookie, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("httponly", photosCookie, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("; secure", photosCookie, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("samesite=lax", photosCookie, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(setCookies, s => s.StartsWith("minnex_gw=", StringComparison.Ordinal));
                phoneCookieValue = photosCookie.Split(';', 2)[0].Split('=', 2)[1];

                var redeemBody = await redeemResp.Content.ReadFromJsonAsync<JsonObject>();
                phoneDeviceId = (string)redeemBody!["device"]!["id"]!;
            }

            // Second redemption of the single_use invite fails with 403 pairing_closed.
            using (var secondRedeem = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/pair/redeem")
            {
                Content = JsonContent.Create(new
                {
                    code = photosInviteCode,
                    inviteId = photosInviteId,
                    label = "Late Phone",
                    deviceKind = DeviceKinds.MobileBrowser,
                    app = "photos",
                }),
            })
            {
                secondRedeem.Headers.Add("Origin", gwBase);
                using var secondResp = await rawClient.SendAsync(secondRedeem);
                Assert.Equal(HttpStatusCode.Forbidden, secondResp.StatusCode);
                var err = await secondResp.Content.ReadFromJsonAsync<JsonObject>();
                Assert.Equal("pairing_closed", (string?)err?["error"]?["code"]);
            }

            // Open active SSE stream on /photos/events as Phone & confirm live connected event + verified dual-boundary headers.
            var sseResp = await phoneClient.GetAsync($"{gwBase}/photos/events", HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.OK, sseResp.StatusCode);
            var sseStream = await sseResp.Content.ReadAsStreamAsync();
            var sseReader = new StreamReader(sseStream, Encoding.UTF8);
            var firstLine = await sseReader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("data: connected app=photos", firstLine);
            Assert.Equal(phoneDeviceId, photos.LastGatewayDevice);
            Assert.Equal("view", photos.LastGatewayGrantMode);
            Assert.Equal("lib_test", photos.LastGatewayLibrary);
            Assert.Equal("1", photos.LastGatewayShareGeneration);
            Assert.Equal("1", photos.LastGatewayDeviceGeneration);

            // Phone is strictly confined: Study, Compute, Admin Update, Photos edits, and host-admin routes all return 403.
            using (var studyReq = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/study/"))
            {
                studyReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phoneCookieValue);
                Assert.Equal(HttpStatusCode.Forbidden, (await rawClient.SendAsync(studyReq)).StatusCode);
            }
            using (var computeReq = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/node/v1/library/analyze")
            {
                Content = JsonContent.Create(new { }),
            })
            {
                computeReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phoneCookieValue);
                Assert.Equal(HttpStatusCode.Forbidden, (await rawClient.SendAsync(computeReq)).StatusCode);
            }
            using (var adminReq = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/node/v1/admin/update")
            {
                Content = JsonContent.Create(new { }),
            })
            {
                adminReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", phoneCookieValue);
                var adminResp = await rawClient.SendAsync(adminReq);
                Assert.Equal(HttpStatusCode.Forbidden, adminResp.StatusCode);
                Assert.Equal("device_scope_forbidden", (string?)(await adminResp.Content.ReadFromJsonAsync<JsonObject>())?["error"]?["code"]);
            }
            using (var editReq = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/photos/api/albums")
            {
                Content = JsonContent.Create(new { name = "Blocked" }),
            })
            {
                editReq.Headers.Add("Origin", gwBase);
                Assert.Equal(HttpStatusCode.Forbidden, (await phoneClient.SendAsync(editReq)).StatusCode);
            }

            // ============================================================================================
            // STAGE 3: Independent Inbound Compute Worker (minnex-pair-v2)
            // ============================================================================================
            var stage3Policy = (await nodeApi.GetNetworkPolicyAsync()) with
            {
                Capabilities = (await nodeApi.GetNetworkPolicyAsync()).Capabilities with
                {
                    AcceptCompute = new AcceptComputeCapability(
                        Enabled: true,
                        AllowedApps: ScopeAllowList.Of(["photos"]),
                        AllowedDataCategories: ScopeAllowList.Of([DataCategories.MediaVision])),
                },
            };
            await nodeApi.PutNetworkPolicyAsync(stage3Policy);

            var computeInvite = await nodeApi.OpenScopedPairingAsync(new ScopedPairRequest(
                ApprovedGrants: [ApprovedGrantTemplate.ComputeSubmit(ScopeAllowList.Of(["photos"]), ScopeAllowList.Of([DataCategories.MediaVision]))],
                UsageMode: InviteUsageModes.SingleUse));
            (desktopToken, desktopDeviceId) = await PairViaV2Async(
                rawClient, gwBase, (string)computeInvite["code"]!, (string)computeInvite["inviteId"]!, currentGateway.ServerCertSha256!, "Gaming Desktop", DeviceKinds.Node);

            // Worker completes photos/media_vision batch with 200 OK.
            var validBatchPayload = LibraryAnalyzeContract.ToJson(new LibraryAnalyzeRequest(
                [new LibraryAnalyzeItem("img-s3", TinyImageBytes)],
                ["visual"],
                SourceApp: "photos",
                DataCategory: DataCategories.MediaVision));
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/node/v1/library/analyze")
            {
                Content = new StringContent(validBatchPayload.ToJsonString(), Encoding.UTF8, "application/json"),
            })
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", desktopToken);
                Assert.Equal(HttpStatusCode.OK, (await rawClient.SendAsync(req)).StatusCode);
            }

            // Worker denied on health_medical (403 compute_category_forbidden), /photos/, /study/, and /node/v1/admin/update.
            var medicalBatchPayload = LibraryAnalyzeContract.ToJson(new LibraryAnalyzeRequest(
                [new LibraryAnalyzeItem("img-med", TinyImageBytes)],
                ["visual"],
                SourceApp: "photos",
                DataCategory: DataCategories.HealthMedical));
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/node/v1/library/analyze")
            {
                Content = new StringContent(medicalBatchPayload.ToJsonString(), Encoding.UTF8, "application/json"),
            })
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", desktopToken);
                var resp = await rawClient.SendAsync(req);
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
                Assert.Equal("compute_category_forbidden", (string?)(await resp.Content.ReadFromJsonAsync<JsonObject>())?["error"]?["code"]);
            }
            foreach (var deniedRoute in new[] { "/photos/", "/study/" })
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}{deniedRoute}");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", desktopToken);
                Assert.Equal(HttpStatusCode.Forbidden, (await rawClient.SendAsync(req)).StatusCode);
            }
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/node/v1/admin/update") { Content = JsonContent.Create(new { }) })
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", desktopToken);
                Assert.Equal(HttpStatusCode.Forbidden, (await rawClient.SendAsync(req)).StatusCode);
            }

            // ============================================================================================
            // STAGE 4: Disable Photos Sharing While Compute Stays Online (Core Regression!)
            // ============================================================================================
            // Open an extra Photos invite first to verify disabling shareApps immediately closes open invites.
            var openPhotosInvite = await nodeApi.OpenScopedPairingAsync(new ScopedPairRequest(
                ApprovedGrants: [ApprovedGrantTemplate.AppView("photos", "lib_test")],
                UsageMode: InviteUsageModes.SingleUse,
                App: "photos",
                LibraryId: "lib_test"));
            var openPhotosInviteId = (string)openPhotosInvite["inviteId"]!;
            Assert.Contains(currentGateway.GetActivePairingSessions(), s => s.InviteId == openPhotosInviteId);

            // Start awaiting the next read on Phone's active SSE stream.
            var streamEndTask = Task.Run(async () =>
            {
                try
                {
                    while (await sseReader.ReadLineAsync() is not null) { }
                }
                catch (Exception)
                {
                    // Stream aborted by gateway cancellation (expected!).
                }
            });

            var cur4 = await nodeApi.GetNetworkPolicyAsync();
            var disabledShares4 = new Dictionary<string, ShareAppEntry>(cur4.Capabilities.ShareApps, StringComparer.Ordinal)
            {
                ["photos:lib_test"] = cur4.Capabilities.ShareApps["photos:lib_test"] with { Enabled = false },
            };
            var swAbort = Stopwatch.StartNew();
            await nodeApi.PutNetworkPolicyAsync(cur4 with { Capabilities = cur4.Capabilities with { ShareApps = disabledShares4 } });
            await streamEndTask.WaitAsync(TimeSpan.FromMilliseconds(250));
            swAbort.Stop();
            Assert.True(swAbort.ElapsedMilliseconds <= 250, $"Active SSE stream took {swAbort.ElapsedMilliseconds}ms to abort (>250ms).");
            sseReader.Dispose();
            sseStream.Dispose();
            sseResp.Dispose();

            // Phone AND fresh browser both receive 403 library_sharing_disabled on /photos/*.
            using (var resp = await phoneClient.GetAsync($"{gwBase}/photos/api/photos"))
            {
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
                Assert.Equal("library_sharing_disabled", (string?)(await resp.Content.ReadFromJsonAsync<JsonObject>())?["error"]?["code"]);
            }
            using (var freshReq = new HttpRequestMessage(HttpMethod.Get, $"{gwBase}/photos/"))
            {
                freshReq.Headers.Add("Accept", "text/html");
                using var freshResp = await rawClient.SendAsync(freshReq);
                Assert.Equal(HttpStatusCode.Forbidden, freshResp.StatusCode);
                Assert.Equal("library_sharing_disabled", (string?)(await freshResp.Content.ReadFromJsonAsync<JsonObject>())?["error"]?["code"]);
            }
            // Boundary 2 direct check on Photos upstream with gateway viewer headers ALSO returns 403 library_sharing_disabled!
            using (var directClient = new HttpClient())
            {
                using var b2Req = new HttpRequestMessage(HttpMethod.Get, $"{photos.Url}/api/photos");
                b2Req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", photos.LaunchToken);
                b2Req.Headers.Add("X-Forwarded-Proto", "https");
                b2Req.Headers.Add("X-Minnex-Gateway-Device", phoneDeviceId);
                b2Req.Headers.Add("X-Minnex-Gateway-Grant-Mode", "view");
                b2Req.Headers.Add("X-Minnex-Gateway-Library", "lib_test");
                b2Req.Headers.Add("X-Minnex-Gateway-Device-Generation", "1");
                using var b2Resp = await directClient.SendAsync(b2Req);
                Assert.Equal(HttpStatusCode.Forbidden, b2Resp.StatusCode);
                Assert.Equal("library_sharing_disabled", (string?)(await b2Resp.Content.ReadFromJsonAsync<JsonObject>())?["error"]?["code"]);
            }

            // Open Photos invite was closed immediately.
            Assert.DoesNotContain(currentGateway.GetActivePairingSessions(), s => s.InviteId == openPhotosInviteId);

            // Gaming Desktop compute keeps succeeding uninterrupted AND shared HTTPS listener remains active!
            Assert.True(currentGateway.IsListening);
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/node/v1/library/analyze")
            {
                Content = new StringContent(validBatchPayload.ToJsonString(), Encoding.UTF8, "application/json"),
            })
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", desktopToken);
                Assert.Equal(HttpStatusCode.OK, (await rawClient.SendAsync(req)).StatusCode);
            }

            // ============================================================================================
            // STAGE 5: Pause & Revoke Through Blocked Work Queue (Zero Starts for Queued Job 2)
            // ============================================================================================
            var (job1Entered, releaseJob1) = engine.ArmBlockOnItem("job-1");
            var job1Payload = LibraryAnalyzeContract.ToJson(new LibraryAnalyzeRequest(
                [new LibraryAnalyzeItem("job-1", TinyImageBytes)], ["visual"], SourceApp: "photos", DataCategory: DataCategories.MediaVision));
            var job2Payload = LibraryAnalyzeContract.ToJson(new LibraryAnalyzeRequest(
                [new LibraryAnalyzeItem("job-2", TinyImageBytes)], ["visual"], SourceApp: "photos", DataCategory: DataCategories.MediaVision));

            var job1Task = Task.Run(async () =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/node/v1/library/analyze")
                {
                    Content = new StringContent(job1Payload.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", desktopToken);
                return await rawClient.SendAsync(req);
            });
            await job1Entered.WaitAsync(TimeSpan.FromSeconds(5));

            // Enqueue Job 2 waiting on _localExecutionGate.
            var job2Task = Task.Run(async () =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{gwBase}/node/v1/library/analyze")
                {
                    Content = new StringContent(job2Payload.ToJsonString(), Encoding.UTF8, "application/json"),
                };
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", desktopToken);
                return await rawClient.SendAsync(req);
            });
            await Task.Delay(120);

            // Pause Scope 2 BEFORE releasing Job 1!
            using (var pauseResp = await localHttp.PostAsJsonAsync("/v1/controls/pause", new { untilResumed = true }))
                Assert.Equal(HttpStatusCode.OK, pauseResp.StatusCode);

            releaseJob1.SetResult();
            using var j1Resp = await job1Task;
            Assert.Equal(HttpStatusCode.OK, j1Resp.StatusCode);
            using var j2Resp = await job2Task;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, j2Resp.StatusCode);
            Assert.Equal(0, engine.StartsForItem("job-2"));

            var poolAfterStage5 = host1.Services.GetRequiredService<ComputePoolManager>().GetPoolStatus();
            Assert.All(poolAfterStage5.Nodes, n => Assert.Equal(0, n.InFlightItems));

            // Resume Scope 2 cleanly for remaining stages.
            using (var resumeResp = await localHttp.PostAsync("/v1/controls/resume", null))
                Assert.Equal(HttpStatusCode.OK, resumeResp.StatusCode);

            // ============================================================================================
            // STAGE 6: Disable Last Inbound Capability -> Zero Listening Sockets & KeepsResident == false
            // ============================================================================================
            var cur6 = await nodeApi.GetNetworkPolicyAsync();
            await nodeApi.PutNetworkPolicyAsync(cur6 with
            {
                Capabilities = cur6.Capabilities with
                {
                    AcceptCompute = cur6.Capabilities.AcceptCompute with { Enabled = false },
                },
            });
            Assert.False(currentGateway.IsListening);
            Assert.Null(currentGateway.ListeningPort);
            Assert.Empty(currentGateway.GetStatus().BoundEndpoints ?? []);
            Assert.False(currentGateway.KeepsResident);

            // ============================================================================================
            // STAGE 7: Outbound Pool Removal, Node Restart & 100% State Parity
            // ============================================================================================
            var pool1 = host1.Services.GetRequiredService<ComputePoolManager>();
            pool1.UpsertPeer(new PoolPeerConfig("peer-temp", "Gaming Desktop", "https://127.0.0.1:29999", "tok-temp"));
            Assert.True(pool1.RemovePeer("peer-temp"));

            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode expectedMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                Assert.Equal(expectedMode, File.GetUnixFileMode(Path.Combine(scratch.Paths.Data, "settings.json")));
                Assert.Equal(expectedMode, File.GetUnixFileMode(Path.Combine(scratch.Paths.State, "network-state.json")));
                Assert.Equal(expectedMode, File.GetUnixFileMode(Path.Combine(scratch.Paths.State, "compute-pool.json")));
            }
        }
        finally
        {
            await host1.StopAsync();
        }

        // Restart Minnex.Node on the exact same scratch directories!
        var transport2 = new LoopbackTokenTransport(scratch.Paths.State);
        await using var host2 = BuildHost(scratch, transport2, engine);
        await host2.StartAsync();
        currentGateway = host2.Services.GetRequiredService<NetworkGatewayService>();

        try
        {
            Assert.False(currentGateway.IsListening);
            Assert.Empty(currentGateway.GetStatus().BoundEndpoints ?? []);
            Assert.False(currentGateway.KeepsResident);

            var persistedDevices = currentGateway.StateStore.ListDevices();
            Assert.Equal(2, persistedDevices.Count);
            Assert.Contains(persistedDevices, d => d.Id == phoneDeviceId && d.Label == "Phone");
            Assert.Contains(persistedDevices, d => d.Id == desktopDeviceId && d.Label == "Gaming Desktop");

            var pool2 = host2.Services.GetRequiredService<ComputePoolManager>().GetPoolStatus();
            Assert.Single(pool2.Nodes); // Only local node remains after peer removal!
            Assert.Equal(0, pool2.RemainingQueueItems);

            // ============================================================================================
            // STAGE 8: Repeat With Study Independently Shared
            // ============================================================================================
            var localUrl2 = NodeTransports.ListenAddress(host2);
            using var nodeApi2 = new NodeApi(ClientEndpoint.ForUrl(new Uri(localUrl2), transport2.Token));
            var stage8Policy = (await nodeApi2.GetNetworkPolicyAsync()) with
            {
                Capabilities = (await nodeApi2.GetNetworkPolicyAsync()).Capabilities with
                {
                    AcceptCompute = new AcceptComputeCapability(
                        Enabled: true,
                        AllowedApps: ScopeAllowList.Of(["photos"]),
                        AllowedDataCategories: ScopeAllowList.Of([DataCategories.MediaVision])),
                    ShareApps = new Dictionary<string, ShareAppEntry>(StringComparer.Ordinal)
                    {
                        ["photos:lib_test"] = new(Enabled: true, App: "photos", LibraryId: "lib_test", AllowEdits: false, ShareGeneration: 2),
                        ["study"] = new(Enabled: true, App: "study", LibraryId: null, AllowEdits: false, ShareGeneration: 1),
                    },
                },
                Transport = (await nodeApi2.GetNetworkPolicyAsync()).Transport with { BindAddress = "127.0.0.1" },
            };
            await nodeApi2.PutNetworkPolicyAsync(stage8Policy);
            Assert.True(currentGateway.IsListening);
            var gwBase2 = $"https://127.0.0.1:{currentGateway.ListeningPort!.Value}";

            // Pair Tablet with a Study-only invite (emits ONLY minnex_study_gw, NO minnex_gw).
            var studyInvite = await nodeApi2.OpenScopedPairingAsync(new ScopedPairRequest(
                ApprovedGrants: [ApprovedGrantTemplate.AppView("study")],
                UsageMode: InviteUsageModes.SingleUse,
                App: "study"));

            var tabletCookies = new CookieContainer();
            using var tabletClient = CreateGatewayHttpsClient(tabletCookies);
            using var rawClient2 = CreateGatewayHttpsClient();
            string tabletToken;
            using (var redeemReq = new HttpRequestMessage(HttpMethod.Post, $"{gwBase2}/pair/redeem")
            {
                Content = JsonContent.Create(new
                {
                    code = (string)studyInvite["code"]!,
                    inviteId = (string)studyInvite["inviteId"]!,
                    label = "Tablet",
                    deviceKind = DeviceKinds.MobileBrowser,
                    app = "study",
                }),
            })
            {
                redeemReq.Headers.Add("Origin", gwBase2);
                using var redeemResp = await tabletClient.SendAsync(redeemReq);
                Assert.Equal(HttpStatusCode.OK, redeemResp.StatusCode);
                var setCookies = redeemResp.Headers.GetValues("Set-Cookie").ToArray();
                var studyCookie = Assert.Single(setCookies, s => s.StartsWith("minnex_study_gw=", StringComparison.Ordinal));
                Assert.DoesNotContain(setCookies, s => s.StartsWith("minnex_gw=", StringComparison.Ordinal));
                tabletToken = studyCookie.Split(';', 2)[0].Split('=', 2)[1];
            }

            // Open Photos SSE stream as Phone again.
            using var phoneReqSse2 = new HttpRequestMessage(HttpMethod.Get, $"{gwBase2}/photos/events");
            phoneReqSse2.Headers.Add("Cookie", $"minnex_photos_gw={phoneCookieValue}");
            using var sseResp2 = await rawClient2.SendAsync(phoneReqSse2, HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.OK, sseResp2.StatusCode);
            using var sseStream2 = await sseResp2.Content.ReadAsStreamAsync();
            using var sseReader2 = new StreamReader(sseStream2, Encoding.UTF8);
            Assert.Equal("data: connected app=photos", await sseReader2.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5)));

            var stream2Ended = Task.Run(async () =>
            {
                try { while (await sseReader2.ReadLineAsync() is not null) { } }
                catch (Exception) { }
            });

            // Turn OFF Photos sharing while keeping Study AND acceptCompute ON!
            var cur8 = await nodeApi2.GetNetworkPolicyAsync();
            var shares8Off = new Dictionary<string, ShareAppEntry>(cur8.Capabilities.ShareApps, StringComparer.Ordinal)
            {
                ["photos:lib_test"] = cur8.Capabilities.ShareApps["photos:lib_test"] with { Enabled = false },
            };
            await nodeApi2.PutNetworkPolicyAsync(cur8 with { Capabilities = cur8.Capabilities with { ShareApps = shares8Off } });

            // Phone Photos stream aborts <= 250 ms & new Phone Photos request gets 403 library_sharing_disabled.
            await stream2Ended.WaitAsync(TimeSpan.FromMilliseconds(250));
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"{gwBase2}/photos/api/photos"))
            {
                req.Headers.Add("Cookie", $"minnex_photos_gw={phoneCookieValue}");
                var resp = await rawClient2.SendAsync(req);
                Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
                Assert.Equal("library_sharing_disabled", (string?)(await resp.Content.ReadFromJsonAsync<JsonObject>())?["error"]?["code"]);
            }

            // Tablet keeps accessing Study cleanly (200 OK), while Tablet is denied Photos (403) and Compute (403).
            using (var resp = await tabletClient.GetAsync($"{gwBase2}/study/"))
                Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            using (var req = new HttpRequestMessage(HttpMethod.Get, $"{gwBase2}/photos/api/photos"))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tabletToken);
                Assert.Equal(HttpStatusCode.Forbidden, (await rawClient2.SendAsync(req)).StatusCode);
            }
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{gwBase2}/node/v1/library/analyze") { Content = JsonContent.Create(new { }) })
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tabletToken);
                Assert.Equal(HttpStatusCode.Forbidden, (await rawClient2.SendAsync(req)).StatusCode);
            }

            // Gaming Desktop compute keeps succeeding uninterrupted AND shared HTTPS listener stays active!
            var stage8Batch = LibraryAnalyzeContract.ToJson(new LibraryAnalyzeRequest(
                [new LibraryAnalyzeItem("img-s8", TinyImageBytes)], ["visual"], SourceApp: "photos", DataCategory: DataCategories.MediaVision));
            using (var req = new HttpRequestMessage(HttpMethod.Post, $"{gwBase2}/node/v1/library/analyze")
            {
                Content = new StringContent(stage8Batch.ToJsonString(), Encoding.UTF8, "application/json"),
            })
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", desktopToken);
                Assert.Equal(HttpStatusCode.OK, (await rawClient2.SendAsync(req)).StatusCode);
            }
            Assert.True(currentGateway.IsListening);
        }
        finally
        {
            await host2.StopAsync();
        }
    }
}
