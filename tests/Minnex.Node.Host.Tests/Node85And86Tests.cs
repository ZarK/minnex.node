using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Pool;
using Minnex.Node.Host.Tray;

namespace Minnex.Node.Host.Tests;

/// <summary>
/// Regression tests for ZarK/minnex.node#85 (macOS LaunchServices -psn_* + Windows hidden autostart launcher)
/// and ZarK/minnex.node#86 (separate high-throughput compute rate-limit bucket, clean 429 Retry-After backoff,
/// and no optimistic offline -> running -> offline flicker).
/// </summary>
public sealed class Node85And86Tests
{
    [Fact]
    public void NodeOptions_ignores_macOS_launchservices_psn_argument()
    {
        var opts = NodeOptions.Parse(["-psn_0_123456", "--idle-timeout-seconds", "0"]);
        Assert.Equal(TimeSpan.Zero, opts.IdleTimeout);
        Assert.True(opts.IdleTimeoutFromFlag);
    }

    [Fact]
    public void AutostartManager_windows_writes_hidden_vbs()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"minnex-autostart-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var exePath = Path.Combine(dir, "minnex-node.exe");
            var mgr = new AutostartManager(new AutostartEnvironment("windows", dir, exePath));
            var status = mgr.SetEnabled(true);

            Assert.True(status.Enabled);
            Assert.EndsWith("MinnexNode.vbs", status.EntryPath, StringComparison.Ordinal);
            var vbs = File.ReadAllText(status.EntryPath);
            Assert.Contains("WScript.Shell", vbs, StringComparison.Ordinal);
            Assert.Contains(", 0, False", vbs, StringComparison.Ordinal);
            Assert.Contains("serve", vbs, StringComparison.Ordinal);

            var disabled = mgr.SetEnabled(false);
            Assert.False(disabled.Enabled);
            Assert.False(File.Exists(status.EntryPath));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Gateway_compute_batch_bucket_allows_high_bursts_while_pair_remains_strictly_rate_limited()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"minnex-gw86-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var paths = CreateIsolatedPaths(dir);
        var settings = NodeSettings.Load(paths.Data);
        settings.Network = new NetworkSettings(Enabled: true, Port: null, BindAddress: "127.0.0.1", RemoteCompute: true);
        var rateLimits = new GatewayRateLimitOptions(
            DevicePermitLimit: 3,
            DeviceWindow: TimeSpan.FromMinutes(1),
            PairIpPermitLimit: 2,
            PairIpWindow: TimeSpan.FromMinutes(1),
            ComputePermitLimit: 200,
            ComputeWindow: TimeSpan.FromMinutes(1));

        await using var gateway = new NetworkGatewayService(
            paths,
            settings,
            mdnsPacketSink: _ => { },
            defaultComputerName: () => "Rate Limit Test Node",
            rateLimits: rateLimits);
        var pause = new PauseControl();
        using var pool = new ComputePoolManager(
            paths.State,
            new StubAnalysisEngine(),
            gateway,
            pause,
            () => []);
        gateway.AttachComputePool(pool);
        await gateway.StartIfEnabledAsync();

        var token = gateway.StateStore.AddDevice(
            "Paired Peer",
            "desktop",
            approvedGrants: [TestStageOutputs.PhotosComputeGrant()]).Token;
        using var client = CreatePinnedLoopbackClient(gateway.ServerCertSha256!);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var analyzePayload = LibraryAnalyzeContract.ToJson(MakeSingleItemRequest("img-1"));

        // 1. Authenticated POST /node/v1/library/analyze sustains 25 rapid calls even though DevicePermitLimit is 3.
        for (var i = 0; i < 25; i++)
        {
            using var resp = await client.PostAsJsonAsync($"{gateway.GatewayUrl}/node/v1/library/analyze", analyzePayload, NodeJson.Options);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        // 2. General authenticated control endpoint (/node/health) is still limited at DevicePermitLimit = 3.
        for (var i = 0; i < 3; i++)
        {
            using var resp = await client.GetAsync($"{gateway.GatewayUrl}/node/health");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
        using (var limited = await client.GetAsync($"{gateway.GatewayUrl}/node/health"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
            Assert.True(limited.Headers.Contains("Retry-After"));
        }

        // 3. Unauthenticated /pair/info remains strictly rate-limited at PairIpPermitLimit = 2.
        using var anonClient = CreatePinnedLoopbackClient(gateway.ServerCertSha256!);
        for (var i = 0; i < 2; i++)
        {
            using var resp = await anonClient.GetAsync($"{gateway.GatewayUrl}/pair/info");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
        using (var pairLimited = await anonClient.GetAsync($"{gateway.GatewayUrl}/pair/info"))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, pairLimited.StatusCode);
            Assert.True(pairLimited.Headers.Contains("Retry-After"));
        }
    }

    [Fact]
    public async Task ComputePool_handles_429_retry_after_without_marking_peer_error_or_offline()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"minnex-pool429-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var paths = CreateIsolatedPaths(dir);
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 19, 1, 0, 0, TimeSpan.Zero));
        var peerClient = new ScriptedPeerClient((_, _, _) =>
            throw new PeerNodeException(retryable: true, statusCode: 429, code: "rate_limited", message: "Too many requests.", retryAfter: TimeSpan.FromSeconds(12)));

        var settings429 = NodeSettings.Load(paths.Data);
        settings429.SecurityPolicy = TestStageOutputs.PolicyWith(sendCompute: true);
        await using var gateway = new NetworkGatewayService(paths, settings429, time: clock, mdnsPacketSink: _ => { });
        var pause = new PauseControl(clock);
        using var pool = new ComputePoolManager(
            paths.State,
            new StubAnalysisEngine(),
            gateway,
            pause,
            () => [],
            peerClient: peerClient,
            time: clock,
            localInitialMsPerItem: 500.0);

        pool.UpsertPeer(new PoolPeerConfig(
            Id: "peer-fast",
            Name: "Fast Peer",
            BaseUrl: "https://127.0.0.1:53120",
            BearerToken: "test-token",
            Enabled: true,
            InitialMsPerItem: 10.0));

        var req = MakeSingleItemRequest("item-1");
        var resp = await pool.AnalyzePoolAsync(req);
        Assert.Equal(1, resp.FailoverRequeues);
        Assert.Equal(1, resp.ItemsByNode["local"]);

        // Peer must stay online with NO error state after HTTP 429 Retry-After.
        var peerView = Assert.Single(pool.GetPoolStatus().Nodes, n => n.Id == "peer-fast");
        Assert.True(peerView.Online);
        Assert.Equal("online", peerView.State);
        Assert.Null(peerView.LastError);

        // Before Retry-After (12s) elapses, peer is skipped cleanly.
        clock.Advance(TimeSpan.FromSeconds(5));
        var callsBefore = peerClient.Calls;
        await pool.AnalyzePoolAsync(MakeSingleItemRequest("item-2"));
        Assert.Equal(callsBefore, peerClient.Calls);

        // After Retry-After elapses, peer becomes eligible again and succeeds.
        peerClient.Handler = (peer, r, _) => Task.FromResult(StubAnalysisEngine.BuildResponse(r, peer.Id));
        clock.Advance(TimeSpan.FromSeconds(10));
        var recovered = await pool.AnalyzePoolAsync(MakeSingleItemRequest("item-3"));
        Assert.Equal(1, recovered.ItemsByNode["peer-fast"]);
        Assert.Equal("online", Assert.Single(pool.GetPoolStatus().Nodes, n => n.Id == "peer-fast").State);
    }

    [Fact]
    public async Task ComputePool_does_not_optimistically_flicker_offline_peer_to_running_during_retry_probe()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"minnex-poolprobe-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var paths = CreateIsolatedPaths(dir);
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 12, 19, 1, 0, 0, TimeSpan.Zero));
        var peerClient = new ScriptedPeerClient((_, _, _) =>
            throw new PeerNodeException(retryable: true, statusCode: null, code: "peer_unreachable", message: "Connection refused."));

        var settings429 = NodeSettings.Load(paths.Data);
        settings429.SecurityPolicy = TestStageOutputs.PolicyWith(sendCompute: true);
        await using var gateway = new NetworkGatewayService(paths, settings429, time: clock, mdnsPacketSink: _ => { });
        var pause = new PauseControl(clock);
        using var pool = new ComputePoolManager(
            paths.State,
            new StubAnalysisEngine(),
            gateway,
            pause,
            () => [],
            peerClient: peerClient,
            time: clock,
            localInitialMsPerItem: 500.0);

        pool.UpsertPeer(new PoolPeerConfig(
            Id: "peer-down",
            Name: "Down Peer",
            BaseUrl: "https://127.0.0.1:53120",
            BearerToken: "test-token",
            Enabled: true,
            InitialMsPerItem: 10.0));

        // First call marks the unreachable peer offline.
        var firstResp = await pool.AnalyzePoolAsync(MakeSingleItemRequest("item-1"));
        Assert.Equal(1, firstResp.ItemsByNode["local"]);
        var offlineView = Assert.Single(pool.GetPoolStatus().Nodes, n => n.Id == "peer-down");
        Assert.False(offlineView.Online);
        Assert.Equal("offline", offlineView.State);

        // Advance past the 30s offline cooldown and hold the retry probe in flight.
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProbe = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peerClient.Handler = async (peer, r, ct) =>
        {
            probeStarted.TrySetResult();
            await releaseProbe.Task.WaitAsync(ct);
            return StubAnalysisEngine.BuildResponse(r, peer.Id);
        };
        clock.Advance(TimeSpan.FromSeconds(35));

        var probeTask = pool.AnalyzePoolAsync(MakeSingleItemRequest("item-2"));
        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // CRITICAL: while the retry probe is in flight, peer MUST remain "offline" (no offline -> running flicker).
        var duringProbeView = Assert.Single(pool.GetPoolStatus().Nodes, n => n.Id == "peer-down");
        Assert.False(duringProbeView.Online);
        Assert.Equal("offline", duringProbeView.State);
        Assert.Equal(1, duringProbeView.InFlightItems);

        // Once the probe actually succeeds, the peer transitions cleanly to online.
        releaseProbe.SetResult();
        var probeResp = await probeTask;
        Assert.Equal(1, probeResp.ItemsByNode["peer-down"]);
        var afterProbeView = Assert.Single(pool.GetPoolStatus().Nodes, n => n.Id == "peer-down");
        Assert.True(afterProbeView.Online);
        Assert.Equal("online", afterProbeView.State);
        Assert.Null(afterProbeView.LastError);
    }

    static NodePaths CreateIsolatedPaths(string root)
    {
        var paths = NodePaths.Resolve(
            NodePaths.CurrentPlatform,
            key => key switch
            {
                "MINNEX_NODE_HOME" => Path.Combine(root, "data"),
                "MINNEX_LOCAL_ROOT" => Path.Combine(root, "local"),
                "MINNEX_APPS_DIR" => Path.Combine(root, "apps"),
                "MINNEX_PACKS_DIR" => Path.Combine(root, "packs"),
                _ => null,
            },
            root,
            dataFlag: null);
        paths.EnsureCreated();
        return paths;
    }

    static LibraryAnalyzeRequest MakeSingleItemRequest(string id) =>
        new(
            Items: [new LibraryAnalyzeItem(id, [1, 2, 3])],
            Stages: ["visual"],
            ModelPins: new Dictionary<string, ModelPin>(StringComparer.Ordinal),
            Lane: "background");

    static HttpClient CreatePinnedLoopbackClient(string expectedSha256Hex)
    {
        var expectedBytes = Convert.FromHexString(expectedSha256Hex);
        var handler = new SocketsHttpHandler
        {
            SslOptions =
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    cert is not null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(cert.GetRawCertData()), expectedBytes),
            },
        };
        return new HttpClient(handler, disposeHandler: true);
    }

    sealed class StubAnalysisEngine : ILibraryAnalysisEngine
    {
        public IReadOnlyList<ModelUsed> ModelsForStages(IReadOnlyList<string> stages) =>
            [new ModelUsed("visual-stub", "1.0", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")];

        public Task<LibraryAnalyzeResponse> AnalyzeAsync(LibraryAnalyzeRequest request, string executedByNodeId, CancellationToken ct) =>
            Task.FromResult(BuildResponse(request, executedByNodeId));

        public static LibraryAnalyzeResponse BuildResponse(LibraryAnalyzeRequest request, string nodeId) =>
            new(
                request.Items.Select((i, idx) => new LibraryAnalyzeItemResult(i.Id, TestStageOutputs.BuildOutputsForStages(request.Stages, idx))).ToArray(),
                [new ModelUsed("visual-stub", "1.0", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")],
                nodeId,
                "stub-device");
    }

    sealed class ScriptedPeerClient(Func<PoolPeerConfig, LibraryAnalyzeRequest, CancellationToken, Task<LibraryAnalyzeResponse>> handler) : IPeerAnalysisClient
    {
        public int Calls;
        public Func<PoolPeerConfig, LibraryAnalyzeRequest, CancellationToken, Task<LibraryAnalyzeResponse>> Handler { get; set; } = handler;

        public Task<LibraryAnalyzeResponse> AnalyzeAsync(PoolPeerConfig peer, LibraryAnalyzeRequest request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Handler(peer, request, ct);
        }

        public void Dispose() { }
    }

    sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        long _ticks = start.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _ticks, delta.Ticks);
    }
}
