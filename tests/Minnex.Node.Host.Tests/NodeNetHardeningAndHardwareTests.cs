using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Authentication;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Pool;
using Minnex.Node.Host.Transports;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Minnex.Node.Host.Tests;

public sealed class NodeNetHardeningAndHardwareTests
{
    sealed class ThrowingTailscaleProvider : ITailscaleCertProvider
    {
        public int Calls { get; private set; }
        public (string DnsName, string CertPemPath, string KeyPemPath)? TryAcquireCertificate(string tlsDir)
        {
            Calls++;
            return null;
        }
    }

    sealed class ScriptedPeerClient(Func<PoolPeerConfig, LibraryAnalyzeRequest, CancellationToken, Task<LibraryAnalyzeResponse>> handler) : IPeerAnalysisClient
    {
        public Task<LibraryAnalyzeResponse> AnalyzeAsync(PoolPeerConfig peer, LibraryAnalyzeRequest request, CancellationToken ct) =>
            handler(peer, request, ct);
        public void Dispose() { }
    }

    sealed class NoOpLibraryEngine : ILibraryAnalysisEngine
    {
        public IReadOnlyList<ModelUsed> ModelsForStages(IReadOnlyList<string> stages) =>
            LibraryAnalyzeContract.CatalogModelsForStages(stages);

        public Task<LibraryAnalyzeResponse> AnalyzeAsync(LibraryAnalyzeRequest request, string nodeId, CancellationToken ct)
        {
            var results = request.Items.Select((i, idx) =>
                new LibraryAnalyzeItemResult(i.Id, TestStageOutputs.BuildOutputsForStages(request.Stages, idx))).ToArray();
            return Task.FromResult(new LibraryAnalyzeResponse(results, ModelsForStages(request.Stages), nodeId, "cpu"));
        }
    }

    sealed class ScratchDir : IAsyncDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"minnex-net-{Guid.NewGuid():N}");
        public NodePaths Paths { get; }

        public ScratchDir()
        {
            Directory.CreateDirectory(Root);
            Paths = new NodePaths(
                Data: Path.Combine(Root, "data"),
                Cache: Path.Combine(Root, "cache"),
                State: Path.Combine(Root, "state"),
                Logs: Path.Combine(Root, "logs"),
                Apps: Path.Combine(Root, "apps"));
            Paths.EnsureCreated();
        }

        public ValueTask DisposeAsync()
        {
            try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return ValueTask.CompletedTask;
        }
    }

    static HttpClient CreateInsecureLoopbackClient() =>
        new(new SocketsHttpHandler
        {
            UseProxy = false,
            SslOptions =
            {
                EnabledSslProtocols = SslProtocols.None,
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
            },
        })
        {
            Timeout = TimeSpan.FromSeconds(10),
        };

    [Fact]
    public async Task Issue82_default_NodeHost_wires_non_null_OnnxEngine_into_RuntimeLibraryAnalysisEngine()
    {
        await using var scratch = new ScratchDir();
        var settings = NodeSettings.Load(scratch.Paths.Data);
        var transport = new LoopbackTokenTransport(scratch.Paths.State);

        await using var host = NodeHost.Build(
            new NodeOptions { DevLoopback = true, IdleTimeout = TimeSpan.Zero },
            scratch.Paths,
            transport,
            settings,
            mdnsPacketSink: _ => { },
            tailscale: new ThrowingTailscaleProvider());

        var broker = host.Services.GetRequiredService<NodeBroker>();
        var engine = host.Services.GetRequiredService<ILibraryAnalysisEngine>();

        var runtimeEngine = Assert.IsType<RuntimeLibraryAnalysisEngine>(engine);
        var expectedOnnx = Assert.IsType<OnnxEngine>(broker.Native);

        // Inspect private field/primary-ctor capture via reflection to verify it is the exact NodeBroker.Native instance (not null).
        var onnxFields = typeof(RuntimeLibraryAnalysisEngine)
            .GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Where(f => f.FieldType == typeof(OnnxEngine))
            .ToArray();
        Assert.NotEmpty(onnxFields);
        var wiredOnnx = onnxFields.Select(f => f.GetValue(runtimeEngine)).FirstOrDefault();
        Assert.Same(expectedOnnx, wiredOnnx);
    }

    [Fact]
    public async Task Issue82_pool_distinguishes_peer_5xx_error_from_transport_offline()
    {
        await using var scratch = new ScratchDir();
        var settings = NodeSettings.Load(scratch.Paths.Data);
        settings.SecurityPolicy = TestStageOutputs.PolicyWith(sendCompute: true);
        await using var gateway = new NetworkGatewayService(scratch.Paths, settings, mdnsPacketSink: _ => { });
        var pause = new PauseControl();

        var peerClient = new ScriptedPeerClient((peer, _, _) =>
            peer.Id == "peer-5xx"
                ? Task.FromException<LibraryAnalyzeResponse>(new PeerNodeException(true, 503, "function_unavailable", "ONNX runtime unavailable."))
                : Task.FromException<LibraryAnalyzeResponse>(new PeerNodeException(true, null, "peer_unreachable", "Connection refused.")));

        using var pool = new ComputePoolManager(
            scratch.Paths.State,
            new NoOpLibraryEngine(),
            gateway,
            pause,
            () => [],
            peerClient: peerClient,
            localInitialMsPerItem: 5000);

        pool.UpsertPeer(new PoolPeerConfig("peer-5xx", "Reachable 5xx", "https://127.0.0.1:28001", "tok-1", InitialMsPerItem: 1));
        pool.UpsertPeer(new PoolPeerConfig("peer-down", "Unreachable", "https://127.0.0.1:28002", "tok-2", InitialMsPerItem: 1));

        var request = new LibraryAnalyzeRequest(
            Items: [new LibraryAnalyzeItem("img-1", [1, 2, 3]), new LibraryAnalyzeItem("img-2", [4, 5, 6])],
            Stages: ["visual"]);

        await pool.AnalyzePoolAsync(request);

        var status = pool.GetPoolStatus();
        var p5xx = status.Nodes.Single(n => n.Id == "peer-5xx");
        var pDown = status.Nodes.Single(n => n.Id == "peer-down");

        Assert.True(p5xx.Online);
        Assert.Equal("error", p5xx.State);
        Assert.Contains("function_unavailable", p5xx.LastError, StringComparison.Ordinal);

        Assert.False(pDown.Online);
        Assert.Equal("offline", pDown.State);
        Assert.Contains("Connection refused", pDown.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Issue79_GatewayTlsManager_persists_leaf_cert_across_restarts_and_rotates_on_san_change()
    {
        await using var scratch = new ScratchDir();
        var settings = new NetworkSettings(Enabled: true, BindAddress: "127.0.0.1");
        var sans = new[] { IPAddress.Loopback, new IPAddress([192, 168, 1, 42]) };
        var tailscale = new ThrowingTailscaleProvider();

        string firstLeafSha;
        string firstCaSha;
        using (var mgr1 = new GatewayTlsManager(scratch.Paths.State, tailscale: tailscale).Resolve(settings, "Test Host", sans))
        {
            firstLeafSha = mgr1.ServerCertSha256;
            firstCaSha = mgr1.LocalRootCaSha256!;
        }

        // Tailscale must NOT be queried when TailscaleEnabled is false.
        Assert.Equal(0, tailscale.Calls);

        // Fresh manager instance on same state dir must reuse the exact same leaf and Root CA.
        using (var mgr2 = new GatewayTlsManager(scratch.Paths.State, tailscale: tailscale).Resolve(settings, "Test Host", sans))
        {
            Assert.Equal(firstCaSha, mgr2.LocalRootCaSha256);
            Assert.Equal(firstLeafSha, mgr2.ServerCertSha256);
        }

        // Adding a new SAN IP must rotate the leaf while preserving the Root CA.
        var expandedSans = new[] { IPAddress.Loopback, new IPAddress([192, 168, 1, 42]), new IPAddress([192, 168, 1, 99]) };
        using (var mgr3 = new GatewayTlsManager(scratch.Paths.State, tailscale: tailscale).Resolve(settings, "Test Host", expandedSans))
        {
            Assert.Equal(firstCaSha, mgr3.LocalRootCaSha256);
            Assert.NotEqual(firstLeafSha, mgr3.ServerCertSha256);
        }
    }

    [Fact]
    public async Task Issue78_Tailscale_only_bind_mode_fails_cleanly_when_unavailable_and_rejects_non_tailscale_addresses()
    {
        await using var scratch = new ScratchDir();
        var settings = NodeSettings.Load(scratch.Paths.Data);

        await using (var unavailable = new NetworkGatewayService(
            scratch.Paths, settings, mdnsPacketSink: _ => { }, tailscale: new ThrowingTailscaleProvider(), tailscaleAddress: () => null))
        {
            var ex = await Assert.ThrowsAsync<GatewayPolicyException>(() =>
                unavailable.UpdateSettingsAsync(new NetworkSettingsUpdate(RemoteCompute: true, TailscaleOnly: true)));
            Assert.Equal(503, ex.Status);
            Assert.Equal("tailscale_interface_unavailable", ex.Code);
            Assert.False(unavailable.IsListening);
        }

        // Strict Spec §5.2: tailscaleOnly rejects explicit non-Tailscale / wildcard bind addresses with 400 invalid_bind_conflict.
        await using (var conflict = new NetworkGatewayService(
            scratch.Paths, settings, mdnsPacketSink: _ => { }, tailscale: new ThrowingTailscaleProvider(), tailscaleAddress: () => null))
        {
            var ex = await Assert.ThrowsAsync<GatewayPolicyException>(() =>
                conflict.UpdateSettingsAsync(new NetworkSettingsUpdate(RemoteCompute: true, TailscaleOnly: true, BindAddress: "0.0.0.0")));
            Assert.Equal(400, ex.Status);
            Assert.Equal("invalid_bind_conflict", ex.Code);
            Assert.False(conflict.IsListening);
        }
    }

    [Fact]
    public async Task Issue78_per_device_rate_limiter_and_fail_closed_host_origin_checks()
    {
        await using var scratch = new ScratchDir();
        var settings = NodeSettings.Load(scratch.Paths.Data);
        var limits = new GatewayRateLimitOptions(
            DevicePermitLimit: 2,
            DeviceWindow: TimeSpan.FromMinutes(1),
            PairIpPermitLimit: 2,
            PairIpWindow: TimeSpan.FromMinutes(1));

        await using var gateway = new NetworkGatewayService(
            scratch.Paths,
            settings,
            mdnsPacketSink: _ => { },
            tailscale: new ThrowingTailscaleProvider(),
            rateLimits: limits);

        var status = await gateway.UpdateSettingsAsync(new NetworkSettingsUpdate(RemoteCompute: true, BindAddress: "127.0.0.1"));
        var baseUrl = $"https://127.0.0.1:{status.Port}";
        var (_, tokenA) = gateway.StateStore.AddDevice("Device A", "node", approvedGrants: [TestStageOutputs.PhotosComputeGrant()]);
        var (_, tokenB) = gateway.StateStore.AddDevice("Device B", "node", approvedGrants: [TestStageOutputs.PhotosComputeGrant()]);

        using var client = CreateInsecureLoopbackClient();

        // Fail-closed Origin check on /node/health (mismatched origin -> 403).
        using (var badOrigin = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/node/health"))
        {
            badOrigin.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);
            badOrigin.Headers.Add("Origin", "https://evil.example");
            using var resp = await client.SendAsync(badOrigin);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // Fail-closed Origin check on /pair/info as well (not just proxied routes).
        using (var badPairOrigin = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/pair/info"))
        {
            badPairOrigin.Headers.Add("Origin", "https://evil.example");
            using var resp = await client.SendAsync(badPairOrigin);
            Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
        }

        // Per-device rate limit: device A gets 2 allowed, 3rd returns 429 with Retry-After.
        for (var i = 0; i < 2; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/node/health");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);
            using var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        using (var throttled = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/node/health"))
        {
            throttled.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);
            using var resp = await client.SendAsync(throttled);
            Assert.Equal(HttpStatusCode.TooManyRequests, resp.StatusCode);
            Assert.True(resp.Headers.Contains("Retry-After"));
        }

        // Device B has its own partition and is still allowed.
        using (var reqB = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/node/health"))
        {
            reqB.Headers.Authorization = new AuthenticationHeaderValue("Bearer", tokenB);
            using var resp = await client.SendAsync(reqB);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
    }

    [Fact]
    public void Issue81_hardware_parsers_handle_macos_linux_and_placeholders()
    {
        Assert.True(DefaultHardwareProbe.IsPlaceholderGpuName("Apple graphics 0000"));
        Assert.True(DefaultHardwareProbe.IsPlaceholderGpuName("graphics 2204"));
        Assert.False(DefaultHardwareProbe.IsPlaceholderGpuName("NVIDIA GeForce RTX 4090"));

        var macMem = DefaultHardwareProbe.ParseMacOsMemSize("68719476736\n");
        Assert.Equal(64L * 1024 * 1024 * 1024, macMem);

        var macJson = """
            {
              "SPDisplaysDataType": [
                {
                  "spdisplays_renderer": "Apple M3 Max",
                  "spdisplays_cores": "40",
                  "spdisplays_vendor": "sppci_vendor_Apple"
                }
              ]
            }
            """;
        var (macGpu, macVram) = DefaultHardwareProbe.ParseMacOsDisplaysJson(macJson, "Apple M3 Max", macMem);
        Assert.Equal("Apple M3 Max (40-core GPU, unified memory)", macGpu);
        Assert.Equal(macMem, macVram);

        var linuxMem = DefaultHardwareProbe.ParseLinuxMemInfo("MemTotal:       32768000 kB\nMemFree: 1000000 kB\n");
        Assert.Equal(32768000L * 1024L, linuxMem);

        var (nvGpu, nvVram) = DefaultHardwareProbe.ParseNvidiaSmiCsv("NVIDIA GeForce RTX 4090, 24564\n");
        Assert.Equal("NVIDIA GeForce RTX 4090", nvGpu);
        Assert.Equal(24564L * 1024L * 1024L, nvVram);

        var lspciGpu = DefaultHardwareProbe.ParseLspciGpuLine(
            "01:00.0 VGA compatible controller: NVIDIA Corporation AD102 [GeForce RTX 4090] (rev a1)\n");
        Assert.Equal("NVIDIA GeForce RTX 4090", lspciGpu);

        Assert.Equal("AMD Ryzen 9 7950X 16-Core Processor", DefaultHardwareProbe.CleanCpuBrand("  AMD  Ryzen 9 7950X   16-Core Processor  "));

        var localProbe = new DefaultHardwareProbe().Probe([]);
        Assert.NotNull(localProbe.SystemMemoryBytes);
        Assert.True(localProbe.SystemMemoryBytes > 0);
        Assert.False(string.IsNullOrWhiteSpace(localProbe.CpuModel));
    }
}
