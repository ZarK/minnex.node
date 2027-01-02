using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.Node.Host.Broker;
using Minnex.Node.Host.Network;
using Minnex.Node.Host.Pool;
using Minnex.Node.Host.Transports;
using Minnex.Node.Host.Tray;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NetVips;

namespace Minnex.Node.Host.Tests;

/// <summary>
/// Tests for multi-Node compute pool scheduling (SEFT, preemption, failover), remote library.analyze parity and
/// ModelPin verification, hardware and live throughput metrics, pause/autostart/remote-compute controls, and
/// Electron-free platform tray adapters (including zero-warning headless Linux degradation).
/// </summary>
public sealed class ComputePoolTests
{
    static readonly byte[] Fixture512Png = MakePngFixture(512, 384, r: 42, g: 128, b: 210);
    static readonly byte[] Fixture1024Png = MakePngFixture(1024, 768, r: 190, g: 80, b: 64);

    static byte[] MakePngFixture(int width, int height, byte r, byte g, byte b)
    {
        using var baseImg = Image.Black(width, height, bands: 3);
        using var colored = baseImg.Linear([1, 1, 1], [r, g, b]).Cast(Enums.BandFormat.Uchar);
        return colored.PngsaveBuffer();
    }

    static byte[] MakeVariantPngFixture(int width, int height, int index) =>
        MakePngFixture(width, height, (byte)((index * 37) % 250), (byte)((index * 73 + 20) % 250), (byte)((index * 19 + 90) % 250));

    [Fact]
    public async Task Remote_library_analyze_over_tls13_matches_local_execution_byte_for_byte_on_512px_and_1024px_fixtures()
    {
        var engine = new DeterministicDecodeLibraryEngine(delayMsPerItem: 2);
        await using var peerHost = await StartPoolNodeAsync(
            computerName: "Worker GPU Node",
            libraryEngine: engine,
            remoteCompute: true,
            enableNetwork: true);

        var peerGateway = peerHost.App.Services.GetRequiredService<NetworkGatewayService>();
        Assert.True(peerGateway.IsListening);
        var (token, certSha256) = await PairDeviceViaSpake2Async(peerGateway, "Coordinator Node");

        // Build exact ModelPins from catalog for requested stages.
        var stages = new[] { "visual", "sensitivity", "copy", "faces", "pets", "ocr", "food" };
        var expectedModels = LibraryAnalyzeContract.CatalogModelsForStages(stages);
        var pins = expectedModels.ToDictionary(m => m.Id, m => new ModelPin(m.Id, m.Sha256), StringComparer.Ordinal);

        var request = new LibraryAnalyzeRequest(
            Items:
            [
                new LibraryAnalyzeItem("img-1", Fixture512Png, Fixture1024Png),
                new LibraryAnalyzeItem("img-2", MakeVariantPngFixture(512, 512, 2), MakeVariantPngFixture(1024, 1024, 2)),
            ],
            Stages: stages,
            ModelPins: pins,
            Lane: "background");

        // 1. Run directly in-process.
        var localResult = await engine.AnalyzeAsync(request, "local", CancellationToken.None);

        // 2. Run remotely over real TLS 1.3 HTTPS gateway (/node/v1/library/analyze) using HttpPeerAnalysisClient.
        using var peerClient = new HttpPeerAnalysisClient();
        var peerConfig = new PoolPeerConfig(
            Id: "worker-gpu",
            Name: "Worker GPU Node",
            BaseUrl: peerGateway.GatewayUrl!,
            BearerToken: token,
            TlsCertSha256: certSha256,
            Enabled: true);
        var remoteResult = await peerClient.AnalyzeAsync(peerConfig, request, CancellationToken.None);

        // Assert byte-identical JSON outputs and exact model digests.
        var localResultsBytes = JsonSerializer.SerializeToUtf8Bytes(localResult.Results, NodeJson.Options);
        var remoteResultsBytes = JsonSerializer.SerializeToUtf8Bytes(remoteResult.Results, NodeJson.Options);
        Assert.Equal(localResultsBytes, remoteResultsBytes);

        var localModelsBytes = JsonSerializer.SerializeToUtf8Bytes(localResult.Models, NodeJson.Options);
        var remoteModelsBytes = JsonSerializer.SerializeToUtf8Bytes(remoteResult.Models, NodeJson.Options);
        Assert.Equal(localModelsBytes, remoteModelsBytes);

        // Verify both 512 px and 1024 px fixtures were genuinely decoded with expected dimensions.
        Assert.Equal(512, (int)remoteResult.Results[0].Outputs["visual"]!["width"]!);
        Assert.Equal(1024, (int)remoteResult.Results[0].Outputs["faces"]!["width"]!);
    }

    [Fact]
    public async Task Remote_and_local_library_analyze_refuse_model_pin_digest_mismatch_with_409()
    {
        var engine = new DeterministicDecodeLibraryEngine();
        await using var host = await StartPoolNodeAsync(
            computerName: "Pin Guard Node",
            libraryEngine: engine,
            remoteCompute: true,
            enableNetwork: true);

        var gateway = host.App.Services.GetRequiredService<NetworkGatewayService>();
        var (token, certSha256) = await PairDeviceViaSpake2Async(gateway, "Peer Caller");

        var stages = new[] { "visual", "faces" };
        var catalogModel = LibraryAnalyzeContract.CatalogModelsForStages(stages)[0];
        var badSha = (catalogModel.Sha256![0] == 'a' ? "b" : "a") + catalogModel.Sha256[1..];
        var badPins = new Dictionary<string, ModelPin>(StringComparer.Ordinal)
        {
            [catalogModel.Id] = new ModelPin(catalogModel.Id, badSha),
        };
        var badRequest = new LibraryAnalyzeRequest(
            Items: [new LibraryAnalyzeItem("img-pin", Fixture512Png, Fixture1024Png)],
            Stages: stages,
            ModelPins: badPins,
            Lane: "background");

        // 1. Local /v1/library/analyze refuses with 409 model_mismatch.
        using var localClient = AuthenticatedClient(host);
        using var localResp = await localClient.PostAsJsonAsync("/v1/library/analyze", LibraryAnalyzeContract.ToJson(badRequest), NodeJson.Options);
        Assert.Equal(HttpStatusCode.Conflict, localResp.StatusCode);
        var localJson = JsonNode.Parse(await localResp.Content.ReadAsStringAsync());
        Assert.Equal("model_mismatch", (string?)localJson?["error"]?["code"]);

        // 2. Pool /v1/pool/analyze refuses with 409 model_mismatch.
        using var poolResp = await localClient.PostAsJsonAsync("/v1/pool/analyze", LibraryAnalyzeContract.ToJson(badRequest), NodeJson.Options);
        Assert.Equal(HttpStatusCode.Conflict, poolResp.StatusCode);
        var poolJson = JsonNode.Parse(await poolResp.Content.ReadAsStringAsync());
        Assert.Equal("model_mismatch", (string?)poolJson?["error"]?["code"]);

        // 3. Remote TLS 1.3 /node/v1/library/analyze refuses with 409 model_mismatch (non-retryable).
        using var peerClient = new HttpPeerAnalysisClient();
        var peer = new PoolPeerConfig("pin-guard", "Pin Guard Node", gateway.GatewayUrl!, token, certSha256);
        var ex = await Assert.ThrowsAsync<PeerNodeException>(() => peerClient.AnalyzeAsync(peer, badRequest, CancellationToken.None));
        Assert.False(ex.Retryable);
        Assert.Equal(409, ex.StatusCode);
        Assert.Equal("model_mismatch", ex.Code);
    }

    [Fact]
    public async Task Remote_library_analyze_refuses_when_remote_compute_is_disabled()
    {
        var engine = new DeterministicDecodeLibraryEngine();
        await using var host = await StartPoolNodeAsync(
            computerName: "Private Node",
            libraryEngine: engine,
            remoteCompute: false,
            enableNetwork: true,
            sharedApps: ["photos"]);

        var gateway = host.App.Services.GetRequiredService<NetworkGatewayService>();
        var (_, token) = gateway.StateStore.AddDevice(
            "Peer Caller",
            Tjalve.Minnex.Storage.Security.DeviceKinds.Node,
            approvedGrants: [TestStageOutputs.PhotosComputeGrant()]);
        var certSha256 = gateway.ServerCertSha256!;

        using var peerClient = new HttpPeerAnalysisClient();
        var peer = new PoolPeerConfig("private", "Private Node", gateway.GatewayUrl!, token, certSha256);
        var req = new LibraryAnalyzeRequest([new LibraryAnalyzeItem("img-1", Fixture512Png)], ["visual"]);

        var ex = await Assert.ThrowsAsync<PeerNodeException>(() => peerClient.AnalyzeAsync(peer, req, CancellationToken.None));
        Assert.Equal(403, ex.StatusCode);
        Assert.Equal("capability_disabled", ex.Code);
    }

    [Fact]
    public async Task Scheduler_distributes_batches_proportionally_by_shortest_expected_finish_time()
    {
        var localEngine = new DeterministicDecodeLibraryEngine(delayMsPerItem: 75);
        var fastPeerClient = new ScriptedPeerAnalysisClient(async (peer, req, ct) =>
        {
            await Task.Delay(Math.Max(4, req.Items.Count * 10), ct);
            return await localEngine.AnalyzeImmediateAsync(req, peer.Id);
        });

        await using var host = await StartPoolNodeAsync(
            computerName: "Slow Laptop",
            libraryEngine: localEngine,
            peerClient: fastPeerClient,
            hardwareProbe: new FakeHardwareProbe("AMD Ryzen 5", 8, null, null));

        var pool = host.App.Services.GetRequiredService<ComputePoolManager>();
        pool.UpsertPeer(new PoolPeerConfig(
            Id: "fast-gpu-desktop",
            Name: "Fast GPU Desktop",
            BaseUrl: "https://127.0.0.1:21500",
            BearerToken: "paired-token-1",
            Enabled: true,
            CpuModel: "AMD Ryzen 9",
            CpuCores: 16,
            GpuModel: "NVIDIA RTX 5090",
            GpuVramBytes: 32L << 30,
            InitialMsPerItem: 10.0));

        var items = Enumerable.Range(0, 24)
            .Select(i => new LibraryAnalyzeItem($"item-{i:D2}", Fixture512Png))
            .ToArray();

        var result = await pool.AnalyzePoolAsync(new LibraryAnalyzeRequest(items, ["visual"], Lane: "background"));

        Assert.Equal(24, result.Results.Count);
        Assert.Equal(items.Select(i => i.Id), result.Results.Select(r => r.Id));
        Assert.Equal(0, result.FailoverRequeues);

        var peerCount = result.ItemsByNode.GetValueOrDefault("fast-gpu-desktop");
        var localCount = result.ItemsByNode.GetValueOrDefault(ComputePoolManager.LocalNodeId);
        Assert.Equal(24, peerCount + localCount);
        Assert.True(peerCount > localCount * 2, $"Expected fast GPU peer ({peerCount}) to process >2x slower local CPU ({localCount}).");
    }

    [Fact]
    public async Task Live_and_interactive_calls_preempt_waiting_background_batches()
    {
        var startedOrder = new ConcurrentQueue<string>();
        var firstChunkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstChunk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var bgCounter = 0;

        var engine = new InstrumentedLibraryEngine(async (req, nodeId, ct) =>
        {
            var tag = $"{req.Lane}:{req.Items[0].Id}";
            startedOrder.Enqueue(tag);
            if (req.Lane == "background" && Interlocked.Increment(ref bgCounter) == 1)
            {
                firstChunkStarted.TrySetResult();
                await releaseFirstChunk.Task.WaitAsync(ct);
            }
            else
            {
                await Task.Delay(15, ct);
            }
            return DeterministicDecodeLibraryEngine.BuildSyntheticResponse(req, nodeId);
        });

        await using var host = await StartPoolNodeAsync(computerName: "Preempt Node", libraryEngine: engine);
        var pool = host.App.Services.GetRequiredService<ComputePoolManager>();

        // Enqueue a 12-item background batch (split into multiple chunks).
        var bgItems = Enumerable.Range(0, 12)
            .Select(i => new LibraryAnalyzeItem($"bg-{i:D2}", Fixture512Png))
            .ToArray();
        var bgTask = pool.AnalyzePoolAsync(new LibraryAnalyzeRequest(bgItems, ["visual"], Lane: "background"));

        await firstChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // While chunk 1 of background is active and chunks 2..N are waiting, submit interactive then live calls.
        var interactiveTask = pool.AnalyzePoolAsync(new LibraryAnalyzeRequest(
            [new LibraryAnalyzeItem("int-1", Fixture512Png)], ["visual"], Lane: "interactive"));
        var liveTask = pool.AnalyzePoolAsync(new LibraryAnalyzeRequest(
            [new LibraryAnalyzeItem("live-1", Fixture512Png)], ["visual"], Lane: "live"));

        // Yield briefly so both high-priority tasks enter the priority queue before releasing chunk 1.
        await Task.Delay(30);
        releaseFirstChunk.TrySetResult();

        await Task.WhenAll(bgTask, interactiveTask, liveTask);

        var order = startedOrder.ToArray();
        var liveIndex = Array.FindIndex(order, x => x.StartsWith("live:", StringComparison.Ordinal));
        var interactiveIndex = Array.FindIndex(order, x => x.StartsWith("interactive:", StringComparison.Ordinal));
        var secondBgIndex = Array.FindIndex(order, 1, x => x.StartsWith("background:", StringComparison.Ordinal));

        Assert.True(liveIndex > 0, $"Expected live call after initial in-flight chunk; order={string.Join(", ", order)}");
        Assert.True(liveIndex < interactiveIndex, $"Expected live ({liveIndex}) before interactive ({interactiveIndex}); order={string.Join(", ", order)}");
        Assert.True(interactiveIndex < secondBgIndex, $"Expected interactive ({interactiveIndex}) before waiting background ({secondBgIndex}); order={string.Join(", ", order)}");
    }

    [Fact]
    public async Task Mid_run_peer_disconnect_fails_over_automatically_with_zero_failed_items()
    {
        var localEngine = new DeterministicDecodeLibraryEngine(delayMsPerItem: 12);
        var peerCalls = 0;
        var flakyPeerClient = new ScriptedPeerAnalysisClient(async (peer, req, ct) =>
        {
            var call = Interlocked.Increment(ref peerCalls);
            if (call == 1)
            {
                await Task.Delay(5, ct);
                return await localEngine.AnalyzeImmediateAsync(req, peer.Id);
            }
            // Drop offline mid-run!
            throw new PeerNodeException(retryable: true, statusCode: null, "peer_unreachable", "Simulated peer disconnect.");
        });

        await using var host = await StartPoolNodeAsync(
            computerName: "Resilient Local Node",
            libraryEngine: localEngine,
            peerClient: flakyPeerClient);

        var pool = host.App.Services.GetRequiredService<ComputePoolManager>();
        pool.UpsertPeer(new PoolPeerConfig(
            Id: "flaky-gpu-peer",
            Name: "Flaky GPU Peer",
            BaseUrl: "https://127.0.0.1:21502",
            BearerToken: "token-flaky",
            Enabled: true,
            GpuModel: "NVIDIA RTX 4080",
            GpuVramBytes: 16L << 30,
            InitialMsPerItem: 5.0));

        var items = Enumerable.Range(0, 16)
            .Select(i => new LibraryAnalyzeItem($"photo-{i:D2}", Fixture512Png))
            .ToArray();

        var result = await pool.AnalyzePoolAsync(new LibraryAnalyzeRequest(items, ["visual"], Lane: "background"));

        Assert.Equal(16, result.Results.Count);
        Assert.Equal(items.Select(i => i.Id), result.Results.Select(r => r.Id));
        Assert.True(result.FailoverRequeues >= 1, "Expected at least one mid-run failover requeue.");

        var status = pool.GetPoolStatus();
        var peerView = status.Nodes.Single(n => n.Id == "flaky-gpu-peer");
        Assert.False(peerView.Online);
        Assert.Equal("offline", peerView.State);
    }

    [Fact]
    public async Task Stalling_https_peer_times_out_within_deadline_and_fails_over_cleanly()
    {
        var stallRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stallingEngine = new InstrumentedLibraryEngine(async (req, nodeId, ct) =>
        {
            await stallRelease.Task.WaitAsync(ct);
            return DeterministicDecodeLibraryEngine.BuildSyntheticResponse(req, nodeId);
        });

        await using var peerHost = await StartPoolNodeAsync(
            computerName: "Stalling Peer",
            libraryEngine: stallingEngine,
            remoteCompute: true,
            enableNetwork: true);

        var peerGateway = peerHost.App.Services.GetRequiredService<NetworkGatewayService>();
        var (token, certSha256) = await PairDeviceViaSpake2Async(peerGateway, "Coordinator");

        using var shortTimeoutClient = new HttpPeerAnalysisClient(requestTimeout: TimeSpan.FromMilliseconds(300));
        await using var coordinator = await StartPoolNodeAsync(
            computerName: "Coordinator",
            libraryEngine: new DeterministicDecodeLibraryEngine(delayMsPerItem: 5),
            peerClient: shortTimeoutClient);

        var pool = coordinator.App.Services.GetRequiredService<ComputePoolManager>();
        pool.UpsertPeer(new PoolPeerConfig(
            Id: "stalling-peer",
            Name: "Stalling Peer",
            BaseUrl: peerGateway.GatewayUrl!,
            BearerToken: token,
            TlsCertSha256: certSha256,
            Enabled: true,
            InitialMsPerItem: 2.0));

        var items = Enumerable.Range(0, 4).Select(i => new LibraryAnalyzeItem($"s-{i}", Fixture512Png)).ToArray();
        var result = await pool.AnalyzePoolAsync(new LibraryAnalyzeRequest(items, ["visual"]));

        stallRelease.TrySetResult();
        Assert.Equal(4, result.Results.Count);
        Assert.True(result.FailoverRequeues >= 1);
        Assert.Equal(4, result.ItemsByNode.GetValueOrDefault(ComputePoolManager.LocalNodeId));
        Assert.False(pool.GetPoolStatus().Nodes.Single(n => n.Id == "stalling-peer").Online);
    }

    [Fact]
    public async Task Terminal_chunk_failure_cancels_remaining_sibling_chunks_immediately()
    {
        var executedChunks = 0;
        var peerClient = new ScriptedPeerAnalysisClient((_, _, _) =>
        {
            Interlocked.Increment(ref executedChunks);
            throw new PeerNodeException(retryable: false, statusCode: 409, "model_mismatch", "Peer model digest mismatch.");
        });

        await using var host = await StartPoolNodeAsync(
            computerName: "FailFast Coordinator",
            libraryEngine: new DeterministicDecodeLibraryEngine(delayMsPerItem: 25),
            peerClient: peerClient);

        var pool = host.App.Services.GetRequiredService<ComputePoolManager>();
        pool.Pause.PauseIndefinitely();
        pool.UpsertPeer(new PoolPeerConfig(
            Id: "mismatched-peer",
            Name: "Mismatched Peer",
            BaseUrl: "https://127.0.0.1:21504",
            BearerToken: "token-mismatch",
            Enabled: true,
            InitialMsPerItem: 5.0));

        // 24 items split into 6 chunks of 4; chunk 1 fails terminally with 409 model_mismatch and must cancel chunks 2..6 immediately.
        var items = Enumerable.Range(0, 24).Select(i => new LibraryAnalyzeItem($"ff-{i:D2}", Fixture512Png)).ToArray();
        var ex = await Assert.ThrowsAsync<NodeFailure>(() =>
            pool.AnalyzePoolAsync(new LibraryAnalyzeRequest(items, ["visual"])));
        Assert.Equal(409, ex.Status);
        Assert.Equal("model_mismatch", ex.Code);

        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref executedChunks));
    }

    [Fact]
    public async Task Terminal_chunk_failure_always_propagates_NodeFailure_under_repeated_sibling_cancellation()
    {
        var peerClient = new ScriptedPeerAnalysisClient((_, _, _) =>
            throw new PeerNodeException(retryable: false, statusCode: 409, "model_mismatch", "Peer model digest mismatch."));

        await using var host = await StartPoolNodeAsync(
            computerName: "FailFast Stress Coordinator",
            libraryEngine: new DeterministicDecodeLibraryEngine(delayMsPerItem: 10),
            peerClient: peerClient);

        var pool = host.App.Services.GetRequiredService<ComputePoolManager>();
        pool.Pause.PauseIndefinitely();
        pool.UpsertPeer(new PoolPeerConfig(
            Id: "mismatched-peer",
            Name: "Mismatched Peer",
            BaseUrl: "https://127.0.0.1:21509",
            BearerToken: "token-mismatch",
            Enabled: true,
            InitialMsPerItem: 5.0));

        var items = Enumerable.Range(0, 24).Select(i => new LibraryAnalyzeItem($"ff-stress-{i:D2}", Fixture512Png)).ToArray();
        for (var iteration = 0; iteration < 50; iteration++)
        {
            var ex = await Assert.ThrowsAsync<NodeFailure>(() =>
                pool.AnalyzePoolAsync(new LibraryAnalyzeRequest(items, ["visual"])));
            Assert.Equal(409, ex.Status);
            Assert.Equal("model_mismatch", ex.Code);
        }
    }

    [Fact]
    public async Task Caller_cancellation_throws_OperationCanceledException_and_cancels_remaining_chunks()
    {
        var firstChunkStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executedChunks = 0;
        var peerClient = new ScriptedPeerAnalysisClient(async (_, _, ct) =>
        {
            Interlocked.Increment(ref executedChunks);
            firstChunkStarted.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
            throw new InvalidOperationException("Unreachable after cancellation.");
        });

        await using var host = await StartPoolNodeAsync(
            computerName: "Caller Cancel Coordinator",
            libraryEngine: new DeterministicDecodeLibraryEngine(delayMsPerItem: 10),
            peerClient: peerClient);

        var pool = host.App.Services.GetRequiredService<ComputePoolManager>();
        pool.Pause.PauseIndefinitely();
        pool.UpsertPeer(new PoolPeerConfig(
            Id: "slow-peer",
            Name: "Slow Peer",
            BaseUrl: "https://127.0.0.1:21510",
            BearerToken: "token-slow",
            Enabled: true,
            InitialMsPerItem: 5.0));

        var items = Enumerable.Range(0, 24).Select(i => new LibraryAnalyzeItem($"cc-{i:D2}", Fixture512Png)).ToArray();
        using var callerCts = new CancellationTokenSource();
        var run = pool.AnalyzePoolAsync(new LibraryAnalyzeRequest(items, ["visual"]), callerCts.Token);
        await firstChunkStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        callerCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await Task.Delay(50);
        Assert.Equal(1, Volatile.Read(ref executedChunks));
    }

    [Fact]
    public async Task Paused_local_node_routes_pool_work_to_enabled_peer_node()
    {
        var localEngine = new DeterministicDecodeLibraryEngine(delayMsPerItem: 5);
        var peerClient = new ScriptedPeerAnalysisClient((peer, req, _) => localEngine.AnalyzeImmediateAsync(req, peer.Id));

        await using var host = await StartPoolNodeAsync(
            computerName: "Paused Local",
            libraryEngine: localEngine,
            peerClient: peerClient);

        var pool = host.App.Services.GetRequiredService<ComputePoolManager>();
        pool.UpsertPeer(new PoolPeerConfig(
            Id: "helper-node",
            Name: "Helper Node",
            BaseUrl: "https://127.0.0.1:21503",
            BearerToken: "token-helper",
            Enabled: true,
            InitialMsPerItem: 15.0));

        pool.Pause.PauseFor(TimeSpan.FromHours(1));

        var items = Enumerable.Range(0, 6).Select(i => new LibraryAnalyzeItem($"p-{i}", Fixture512Png)).ToArray();
        var result = await pool.AnalyzePoolAsync(new LibraryAnalyzeRequest(items, ["visual"]));

        Assert.Equal(6, result.Results.Count);
        Assert.Equal(6, result.ItemsByNode.GetValueOrDefault("helper-node"));
        Assert.Equal(0, result.ItemsByNode.GetValueOrDefault(ComputePoolManager.LocalNodeId));
    }

    [Fact]
    public async Task Status_and_queue_report_hardware_metrics_active_stage_live_speed_and_remaining_queue()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        var engine = new InstrumentedLibraryEngine(async (req, nodeId, ct) =>
        {
            if (Interlocked.Increment(ref callCount) == 1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
            }
            await Task.Delay(10, ct);
            return DeterministicDecodeLibraryEngine.BuildSyntheticResponse(req, nodeId);
        });

        await using var host = await StartPoolNodeAsync(
            computerName: "Studio Workstation",
            libraryEngine: engine,
            hardwareProbe: new FakeHardwareProbe("AMD Ryzen 9 9950X", 32, "NVIDIA RTX 5090", 32L << 30));

        using var client = AuthenticatedClient(host);

        // Register a paired peer via HTTP API and ensure bearerToken is never echoed back.
        using var addResp = await client.PostAsJsonAsync("/v1/pool/nodes", new PoolPeerConfig(
            Id: "office-mac",
            Name: "Office Mac Studio",
            BaseUrl: "https://127.0.0.1:21501",
            BearerToken: "super-secret-peer-token",
            Enabled: true,
            IpAddresses: ["127.0.0.1"],
            OperatingSystem: "macos",
            CpuModel: "Apple M4 Max",
            CpuCores: 16,
            GpuModel: "Apple M4 Max 40-core GPU",
            GpuVramBytes: 64L << 30,
            InitialMsPerItem: 20.0), NodeJson.Options);
        Assert.Equal(HttpStatusCode.Created, addResp.StatusCode);
        var addBody = await addResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain("super-secret-peer-token", addBody);

        // Start a local batch so we can inspect activeStage + remainingQueueItems mid-flight.
        var reqBody = LibraryAnalyzeContract.ToJson(new LibraryAnalyzeRequest(
            [new LibraryAnalyzeItem("a1", Fixture512Png), new LibraryAnalyzeItem("a2", Fixture512Png)],
            ["visual", "ocr"],
            Lane: "background"));
        var inFlightCall = client.PostAsJsonAsync("/v1/library/analyze", reqBody, NodeJson.Options);

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var statusWhileRunning = JsonNode.Parse(await client.GetStringAsync("/v1/status"))!;
        Assert.Equal("Studio Workstation", (string?)statusWhileRunning["node"]?["computerName"]);
        Assert.NotEmpty(statusWhileRunning["node"]!["ipAddresses"]!.AsArray());
        Assert.Equal("AMD Ryzen 9 9950X", (string?)statusWhileRunning["node"]?["cpuModel"]);
        Assert.Equal(32, (int?)statusWhileRunning["node"]?["cpuCores"]);
        Assert.Equal("NVIDIA RTX 5090", (string?)statusWhileRunning["node"]?["gpuModel"]);
        Assert.Equal(32L << 30, (long?)statusWhileRunning["node"]?["gpuVramBytes"]);
        Assert.Equal("running", (string?)statusWhileRunning["node"]?["state"]);
        Assert.Equal("visual+ocr", (string?)statusWhileRunning["node"]?["activeStage"]);

        var queueWhileRunning = JsonNode.Parse(await client.GetStringAsync("/v1/queue"))!;
        Assert.NotNull(queueWhileRunning["items"]);
        Assert.True((int)queueWhileRunning["remainingQueueItems"]! >= 2);
        Assert.True((double)queueWhileRunning["combinedItemsPerSecond"]! > 0);
        Assert.Equal(2, queueWhileRunning["pool"]!["nodes"]!.AsArray().Count);

        release.TrySetResult();
        using var completedResp = await inFlightCall;
        Assert.Equal(HttpStatusCode.OK, completedResp.StatusCode);

        var statusAfter = JsonNode.Parse(await client.GetStringAsync("/v1/status"))!;
        Assert.True((double)statusAfter["node"]!["itemsPerSecond"]! > 0);
        Assert.True((double)statusAfter["pool"]!["combinedItemsPerSecond"]! > 0);
        Assert.Equal(0, (int)statusAfter["pool"]!["remainingQueueItems"]!);
    }

    [Fact]
    public async Task Pause_autostart_and_remote_compute_work_via_http_api_and_tray_adapter_in_scratch_dirs()
    {
        var fakeTime = new ManualTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var scratchRoot = Directory.CreateTempSubdirectory("mxn-autostart-").FullName;
        try
        {
            var fakeExe = Path.Combine(scratchRoot, "minnex-node.exe");
            var autostartEnv = new AutostartEnvironment("windows", Path.Combine(scratchRoot, "startup"), fakeExe);

            await using var host = await StartPoolNodeAsync(
                computerName: "Controls Test Node",
                libraryEngine: new DeterministicDecodeLibraryEngine(),
                time: fakeTime,
                autostartEnvironment: autostartEnv);

            using var client = AuthenticatedClient(host);

            // 1. Pause for 1 hour via HTTP API -> local analysis returns 503 node_paused.
            using var pauseResp = await client.PostAsJsonAsync("/v1/controls/pause", new { durationMinutes = 60 }, NodeJson.Options);
            Assert.Equal(HttpStatusCode.OK, pauseResp.StatusCode);
            var pauseJson = JsonNode.Parse(await pauseResp.Content.ReadAsStringAsync())!;
            Assert.True((bool)pauseJson["paused"]!);
            Assert.Equal("timed", (string?)pauseJson["mode"]);

            var sampleReq = LibraryAnalyzeContract.ToJson(new LibraryAnalyzeRequest([new LibraryAnalyzeItem("p1", Fixture512Png)], ["visual"]));
            using var blockedResp = await client.PostAsJsonAsync("/v1/library/analyze", sampleReq, NodeJson.Options);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, blockedResp.StatusCode);
            Assert.Equal("node_paused", (string?)JsonNode.Parse(await blockedResp.Content.ReadAsStringAsync())?["error"]?["code"]);

            // Tray menu reflects timed pause.
            var trayMenu = JsonNode.Parse(await client.GetStringAsync("/v1/tray/menu"))!;
            var menuItems = trayMenu["items"]!.AsArray();
            Assert.Equal(6, menuItems.Count);
            Assert.Equal(TrayController.ActionQuit, (string?)menuItems[^1]?["id"]);
            var pauseSub = menuItems.Single(i => (string?)i?["id"] == "pause")!;
            Assert.True((bool)pauseSub["checked"]!);
            Assert.True((bool)pauseSub["children"]!.AsArray().Single(c => (string?)c?["id"] == "pause-1h")!["checked"]!);

            // Advance 61 minutes -> 1-hour pause automatically expires!
            fakeTime.Advance(TimeSpan.FromMinutes(61));
            using var unblockedResp = await client.PostAsJsonAsync("/v1/library/analyze", sampleReq, NodeJson.Options);
            Assert.Equal(HttpStatusCode.OK, unblockedResp.StatusCode);

            // 2. Pause "Until resumed" via Tray action -> stays paused after 24 hours -> Resume via Tray action.
            using var indefResp = await client.PostAsJsonAsync("/v1/tray/action", new { action = TrayController.ActionPauseIndefinite }, NodeJson.Options);
            Assert.Equal(HttpStatusCode.OK, indefResp.StatusCode);
            fakeTime.Advance(TimeSpan.FromHours(24));
            var controlsWhileIndef = JsonNode.Parse(await client.GetStringAsync("/v1/controls"))!;
            Assert.True((bool)controlsWhileIndef["pause"]!["paused"]!);
            Assert.Equal("indefinite", (string?)controlsWhileIndef["pause"]!["mode"]);

            using var resumeResp = await client.PostAsJsonAsync("/v1/tray/action", new { action = TrayController.ActionResume }, NodeJson.Options);
            Assert.Equal(HttpStatusCode.OK, resumeResp.StatusCode);
            var controlsAfterResume = JsonNode.Parse(await client.GetStringAsync("/v1/controls"))!;
            Assert.False((bool)controlsAfterResume["pause"]!["paused"]!);

            // 3. Toggle autostart via HTTP API and verify file created in scratch Startup dir, then toggle off via Tray action!
            using var enableAutoResp = await client.PutAsJsonAsync("/v1/controls/autostart", new { enabled = true }, NodeJson.Options);
            Assert.Equal(HttpStatusCode.OK, enableAutoResp.StatusCode);
            var autoJson = JsonNode.Parse(await enableAutoResp.Content.ReadAsStringAsync())!;
            Assert.True((bool)autoJson["enabled"]!);
            var entryPath = (string)autoJson["entryPath"]!;
            Assert.StartsWith(scratchRoot, entryPath, StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(entryPath));

            using var trayToggleAuto = await client.PostAsJsonAsync("/v1/tray/action", new { action = TrayController.ActionToggleAutostart }, NodeJson.Options);
            Assert.Equal(HttpStatusCode.OK, trayToggleAuto.StatusCode);
            Assert.False(File.Exists(entryPath));

            // 4. Toggle "Allow paired computers to run AI jobs on this computer" via Tray action & verify HTTP controls match.
            using var trayRemoteResp = await client.PostAsJsonAsync("/v1/tray/action", new { action = TrayController.ActionToggleRemoteCompute }, NodeJson.Options);
            Assert.Equal(HttpStatusCode.OK, trayRemoteResp.StatusCode);
            var controlsAfterRemote = JsonNode.Parse(await client.GetStringAsync("/v1/controls"))!;
            Assert.True((bool)controlsAfterRemote["allowRemoteCompute"]!);

            // 5. Verify macOS and Linux scratch autostart managers + negative path validation.
            var macDir = Path.Combine(scratchRoot, "LaunchAgents");
            var macMgr = new AutostartManager(new AutostartEnvironment("macos", macDir, Path.Combine(scratchRoot, "minnex-node")));
            var macOn = macMgr.SetEnabled(true);
            Assert.True(macOn.Enabled);
            Assert.Contains("local.minnex.node", File.ReadAllText(macOn.EntryPath));
            Assert.False(macMgr.SetEnabled(false).Enabled);
            Assert.False(File.Exists(macOn.EntryPath));

            var linuxDir = Path.Combine(scratchRoot, "systemd-user");
            var linuxMgr = new AutostartManager(new AutostartEnvironment("linux", linuxDir, Path.Combine(scratchRoot, "minnex-node")));
            var linuxOn = linuxMgr.SetEnabled(true);
            Assert.True(linuxOn.Enabled);
            Assert.Contains("ExecStart=", File.ReadAllText(linuxOn.EntryPath));
            Assert.True(File.Exists(Path.Combine(linuxDir, "default.target.wants", "minnex-node.service")));
            Assert.False(linuxMgr.SetEnabled(false).Enabled);
            Assert.False(File.Exists(linuxOn.EntryPath));

            // Negative case: relative or shell-injection path rejected.
            var badMgr = new AutostartManager(new AutostartEnvironment("linux", linuxDir, "relative/minnex-node"));
            Assert.Equal("invalid_input", Assert.Throws<NodeFailure>(() => badMgr.SetEnabled(true)).Code);
            var injectedMgr = new AutostartManager(new AutostartEnvironment("windows", Path.Combine(scratchRoot, "s2"), Path.Combine(scratchRoot, "node&calc.exe")));
            Assert.Equal("invalid_input", Assert.Throws<NodeFailure>(() => injectedMgr.SetEnabled(true)).Code);
        }
        finally
        {
            try { Directory.Delete(scratchRoot, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Windows_tray_icon_shows_runs_menu_commands_opens_the_dashboard_and_stops_cleanly()
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive) return;

        await using var host = await StartPoolNodeAsync(computerName: "Win Tray", libraryEngine: new DeterministicDecodeLibraryEngine(), trayAdapter: new DisabledTray());
        var services = host.App.Services;
        var pool = services.GetRequiredService<ComputePoolManager>();
        var opened = new List<string>();
        var controller = new TrayController(
            pool,
            services.GetRequiredService<NetworkGatewayService>(),
            services.GetRequiredService<AutostartManager>(),
            _ => Task.FromResult<string?>("http://127.0.0.1:9/auth?code=test"),
            url => { lock (opened) opened.Add(url); return true; });

        using var tray = new WindowsNotifyIconTray(true);
        Assert.Equal(IntPtr.Zero, tray.WindowHandle);

        // 1. Start shows the icon: the hidden window exists, the tray is active, and nothing opened yet.
        var started = tray.Start(controller);
        Assert.True(started.Active, started.Reason);
        Assert.Equal("windows-shell-notifyicon", started.Backend);
        Assert.Empty(started.Warnings);
        var window = tray.WindowHandle;
        Assert.NotEqual(IntPtr.Zero, window);
        Assert.True(IsWindow(window));
        Assert.Empty(opened);

        // 2. A menu command reaches the controller: pausing for one hour changes the real pool state.
        var pauseCommand = WindowsNotifyIconTray.CommandIdFor(controller.BuildMenu(), TrayController.ActionPauseOneHour);
        Assert.True(pauseCommand > 0);
        Assert.False(pool.Pause.GetStatus().Paused);
        SendMessageW(window, 0x0111, (IntPtr)pauseCommand, IntPtr.Zero);
        await WaitUntilAsync(() => pool.Pause.GetStatus().Paused);
        Assert.True(pool.Pause.GetStatus().Paused);

        // 3. The menu follows the change: the pause item is checked and the status line says paused.
        var menu = controller.BuildMenu();
        Assert.Equal("paused", menu.State);
        Assert.Contains("Paused", menu.StatusLine);
        pool.Pause.Resume();

        // 4. A click on the icon opens the dashboard address that the controller gives. A failed open is not applied.
        SendMessageW(window, 0x8001, IntPtr.Zero, (IntPtr)0x0400);
        await WaitUntilAsync(() => { lock (opened) return opened.Count > 0; });
        lock (opened) Assert.Equal("http://127.0.0.1:9/auth?code=test", Assert.Single(opened));

        // 5. A command that is not in the menu does nothing and does not crash the window.
        SendMessageW(window, 0x0111, (IntPtr)9999, IntPtr.Zero);
        Assert.True(IsWindow(window));

        // 6. Stop removes the icon and the window. A second Stop is safe. Start works again.
        tray.Stop();
        Assert.False(tray.IsActive);
        Assert.Equal(IntPtr.Zero, tray.WindowHandle);
        Assert.False(IsWindow(window));
        tray.Stop();
        var again = tray.Start(controller);
        Assert.True(again.Active, again.Reason);
        var window2 = tray.WindowHandle;
        Assert.NotEqual(IntPtr.Zero, window2);
        Assert.True(IsWindow(window2));
        tray.Stop();
        Assert.Equal(IntPtr.Zero, tray.WindowHandle);
        Assert.False(IsWindow(window2));
    }

    [Fact]
    public async Task Windows_tray_refuses_to_show_when_not_allowed_and_when_disabled_by_variable()
    {
        await using var host = await StartPoolNodeAsync(computerName: "Win Tray Off", libraryEngine: new DeterministicDecodeLibraryEngine(), trayAdapter: new DisabledTray());
        var controller = host.App.Services.GetRequiredService<TrayController>();

        using var blocked = new WindowsNotifyIconTray(allowNativeShellIcon: false);
        var result = blocked.Start(controller);
        Assert.False(result.Active);
        Assert.Equal("windows-headless-noop", result.Backend);
        Assert.Empty(result.Warnings);
        Assert.Equal(IntPtr.Zero, blocked.WindowHandle);

        var disabled = new DisabledTray();
        var off = disabled.Start(controller);
        Assert.False(off.Active);
        Assert.Equal("disabled", off.Backend);
        Assert.False(disabled.IsActive);
        disabled.Stop();
        disabled.Stop();
    }

    [Fact]
    public async Task Tray_enabled_toggle_removes_and_restores_the_native_icon_while_Node_keeps_serving()
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive) return;

        var adapter = new WindowsNotifyIconTray(true);
        await using var host = await StartPoolNodeAsync(computerName: "Win Tray Toggle", libraryEngine: new DeterministicDecodeLibraryEngine(), trayAdapter: adapter);
        using var client = AuthenticatedClient(host);

        // The Node starts with the icon shown.
        Assert.True(adapter.IsActive);
        var initialWindow = adapter.WindowHandle;
        Assert.NotEqual(IntPtr.Zero, initialWindow);
        Assert.True(IsWindow(initialWindow));

        // Turn it off: the icon is gone at once, the answer says so, and the Node still answers.
        using var off = await client.PutAsJsonAsync("/v1/tray", new { enabled = false }, NodeJson.Options);
        Assert.Equal(HttpStatusCode.OK, off.StatusCode);
        var offBody = JsonNode.Parse(await off.Content.ReadAsStringAsync())!;
        Assert.False(offBody["enabled"]!.GetValue<bool>());
        Assert.False(offBody["active"]!.GetValue<bool>());
        Assert.Equal(IntPtr.Zero, adapter.WindowHandle);
        Assert.False(IsWindow(initialWindow));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);

        // The saved setting is false, so a restart would keep the icon off.
        Assert.False(host.App.Services.GetRequiredService<NodeSettings>().TrayEnabled);

        // Turn it on again without a restart.
        using var on = await client.PutAsJsonAsync("/v1/tray", new { enabled = true }, NodeJson.Options);
        var onBody = JsonNode.Parse(await on.Content.ReadAsStringAsync())!;
        Assert.True(onBody["enabled"]!.GetValue<bool>());
        Assert.True(onBody["active"]!.GetValue<bool>());
        var restoredWindow = adapter.WindowHandle;
        Assert.NotEqual(IntPtr.Zero, restoredWindow);
        Assert.True(IsWindow(restoredWindow));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
    }

    static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline)
            await Task.Delay(25);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    static extern bool IsWindow(IntPtr hwnd);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern IntPtr SendMessageW(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
    [Fact]
    public async Task Tray_host_shows_and_removes_the_icon_live_and_survives_an_adapter_that_fails()
    {
        await using var host = await StartPoolNodeAsync(computerName: "Tray Live", libraryEngine: new DeterministicDecodeLibraryEngine(), trayAdapter: new DisabledTray());
        var controller = host.App.Services.GetRequiredService<TrayController>();
        var settings = host.App.Services.GetRequiredService<NodeSettings>();
        var adapter = new CountingTray();
        var logger = new CapturingLogger<SystemTrayHostedService>();
        var service = new SystemTrayHostedService(adapter, controller, settings, logger);

        // Enabled at start: the icon is shown once. A second Apply(true) does not start it again.
        await service.StartAsync(CancellationToken.None);
        Assert.True(adapter.IsActive);
        service.Apply(true);
        Assert.Equal(1, adapter.Starts);

        // Disabled: the icon is removed at once and the result says why.
        var off = service.Apply(false);
        Assert.False(adapter.IsActive);
        Assert.False(off.Active);
        Assert.Equal(1, adapter.Stops);

        // Enabled again: the icon is back without a restart.
        Assert.True(service.Apply(true).Active);
        Assert.Equal(2, adapter.Starts);

        // A menu change reaches the adapter.
        await controller.ActivateAsync(TrayController.ActionResume);
        Assert.NotNull(adapter.LastMenu);

        // An adapter that throws gives an inactive result with a reason, never an exception.
        var failing = new SystemTrayHostedService(new CountingTray { FailStart = true }, controller, settings, logger);
        var failed = failing.Apply(true);
        Assert.False(failed.Active);
        Assert.Contains("could not start", failed.Reason);
        Assert.Empty(logger.WarningsOrErrors);

        // After the Node stops, Apply cannot show the icon again.
        await service.StopAsync(CancellationToken.None);
        Assert.False(service.Apply(true).Active);
        Assert.False(adapter.IsActive);
    }

    [Fact]
    public async Task Tray_click_that_cannot_open_the_browser_reports_not_applied_and_a_throwing_action_never_escapes()
    {
        await using var host = await StartPoolNodeAsync(computerName: "Tray Click", libraryEngine: new DeterministicDecodeLibraryEngine(), trayAdapter: new DisabledTray());
        var services = host.App.Services;
        TrayController Make(Func<CancellationToken, Task<string?>> url, Func<string, bool> launch) => new(
            services.GetRequiredService<ComputePoolManager>(),
            services.GetRequiredService<NetworkGatewayService>(),
            services.GetRequiredService<AutostartManager>(),
            url,
            launch);

        // The browser refuses: the click is not applied and the message says so.
        var refused = await Make(_ => Task.FromResult<string?>("http://127.0.0.1:9/"), _ => false).ActivateAsync(TrayController.ActionOpenStatus);
        Assert.False(refused.Applied);
        Assert.Contains("browser", refused.Message);

        // The dashboard gives no address: not applied.
        var none = await Make(_ => Task.FromResult<string?>(null), _ => true).ActivateAsync(TrayController.ActionOpenStatus);
        Assert.False(none.Applied);

        // The dashboard throws: the click does not throw and is not applied.
        var thrown = await Make(_ => throw new InvalidOperationException("no dashboard"), _ => true).ActivateAsync(TrayController.ActionOpenStatus);
        Assert.False(thrown.Applied);
        Assert.Contains("no dashboard", thrown.Message);

        // An unknown action is not applied and does not throw. The menu changed event still comes.
        var changed = 0;
        var controller = Make(_ => Task.FromResult<string?>("http://127.0.0.1:9/"), _ => true);
        controller.MenuChanged += _ => changed++;
        var unknown = await controller.ActivateAsync("no-such-action");
        Assert.False(unknown.Applied);
        Assert.Equal(1, changed);

        // A cancelled click is not swallowed as an error.
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Make(ct => Task.FromCanceled<string?>(ct), _ => true).ActivateAsync(TrayController.ActionOpenStatus, cancelled.Token));
    }

    [Fact]
    public async Task Tray_menu_includes_quit_and_activates_shutdown_callback()
    {
        await using var host = await StartPoolNodeAsync(computerName: "Quit Tray", libraryEngine: new DeterministicDecodeLibraryEngine(), trayAdapter: new DisabledTray());
        var services = host.App.Services;
        var quitCalls = 0;
        var controller = new TrayController(
            services.GetRequiredService<ComputePoolManager>(),
            services.GetRequiredService<NetworkGatewayService>(),
            services.GetRequiredService<AutostartManager>(),
            requestQuit: () => quitCalls++);

        var menu = controller.BuildMenu();
        var quitItem = menu.Items[^1];
        Assert.Equal(TrayController.ActionQuit, quitItem.Id);
        Assert.Equal("Quit Minnex Node", quitItem.Label);
        Assert.Equal("action", quitItem.Kind);
        Assert.True(quitItem.Enabled);

        var result = await controller.ActivateAsync(TrayController.ActionQuit);
        Assert.True(result.Applied);
        Assert.Equal(1, quitCalls);

        // Also confirm the host-wired TrayController calls IHostApplicationLifetime.StopApplication().
        var lifetime = host.App.Lifetime;
        var hostController = services.GetRequiredService<TrayController>();
        Assert.True(hostController.BuildMenu().Items[^1].Enabled);
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);
        var hostResult = await hostController.ActivateAsync(TrayController.ActionQuit);
        Assert.True(hostResult.Applied);
        Assert.True(lifetime.ApplicationStopping.IsCancellationRequested);
    }

    [Fact]
    public void Tray_factory_gives_no_tray_when_MINNEX_DISABLE_TRAY_is_one()
    {
        var saved = Environment.GetEnvironmentVariable("MINNEX_DISABLE_TRAY");
        try
        {
            Environment.SetEnvironmentVariable("MINNEX_DISABLE_TRAY", "1");
            using var tray = SystemTrayFactory.CreateDefault();
            Assert.IsType<DisabledTray>(tray);
            Assert.False(tray.IsActive);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MINNEX_DISABLE_TRAY", saved);
        }
    }

    sealed class CountingTray : ISystemTrayAdapter
    {
        public int Starts { get; private set; }
        public int Stops { get; private set; }
        public bool FailStart { get; init; }
        public TrayMenuSnapshot? LastMenu { get; private set; }
        public string BackendName => "counting";
        public bool IsActive { get; private set; }

        public TrayStartResult Start(TrayController controller)
        {
            if (FailStart) throw new InvalidOperationException("boom");
            Starts++;
            IsActive = true;
            controller.MenuChanged += menu => LastMenu = menu;
            return new TrayStartResult(true, BackendName, "ready", []);
        }

        public void RefreshMenu(TrayMenuSnapshot snapshot) => LastMenu = snapshot;

        public void Stop()
        {
            if (IsActive) Stops++;
            IsActive = false;
        }

        public void Dispose() => Stop();
    }
    [Fact]
    public async Task Tray_stays_off_at_startup_when_settings_turn_it_off()
    {
        await using var host = await StartPoolNodeAsync(computerName: "Tray Off", libraryEngine: new DeterministicDecodeLibraryEngine());
        var controller = host.App.Services.GetRequiredService<TrayController>();
        using var tray = new LinuxStatusNotifierTray(new FakeDBusProbe(hasSession: true, hasWatcher: true));
        var hosted = new SystemTrayHostedService(tray, controller, host.App.Services.GetRequiredService<NodeSettings>() with { TrayEnabled = false }, new CapturingLogger<SystemTrayHostedService>());
        await hosted.StartAsync(CancellationToken.None);

        Assert.NotNull(hosted.StartResult);
        Assert.False(hosted.StartResult!.Active);
        Assert.Null(tray.LastMenu);
    }

    [Fact]
    public async Task Headless_linux_tray_adapter_runs_cleanly_with_zero_warnings_or_errors()
    {
        await using var host = await StartPoolNodeAsync(
            computerName: "Headless Linux Server",
            libraryEngine: new DeterministicDecodeLibraryEngine(),
            trayAdapter: new LinuxStatusNotifierTray(new FakeDBusProbe(hasSession: false, hasWatcher: false)));

        var controller = host.App.Services.GetRequiredService<TrayController>();
        var logger = new CapturingLogger<SystemTrayHostedService>();

        // 1. Headless Linux without D-Bus / StatusNotifierWatcher degrades silently with zero warnings or errors.
        using var headlessTray = new LinuxStatusNotifierTray(new FakeDBusProbe(hasSession: false, hasWatcher: false));
        var hosted = new SystemTrayHostedService(headlessTray, controller, host.App.Services.GetRequiredService<NodeSettings>(), logger);
        await hosted.StartAsync(CancellationToken.None);

        Assert.NotNull(hosted.StartResult);
        Assert.False(hosted.StartResult!.Active);
        Assert.Equal("headless-noop", hosted.StartResult.Backend);
        Assert.Empty(hosted.StartResult.Warnings);
        Assert.Empty(logger.WarningsOrErrors);

        // Refreshing menu on headless tray is a clean no-op with zero exceptions.
        headlessTray.RefreshMenu(controller.BuildMenu());
        await hosted.StopAsync(CancellationToken.None);

        // 2. Desktop Linux with org.kde.StatusNotifierWatcher activates linux-dbus-sni with all 6 menu items.
        using var desktopTray = new LinuxStatusNotifierTray(new FakeDBusProbe(hasSession: true, hasWatcher: true));
        var startResult = desktopTray.Start(controller);
        Assert.True(startResult.Active);
        Assert.Equal("linux-dbus-sni", startResult.Backend);
        Assert.Empty(startResult.Warnings);
        Assert.NotNull(desktopTray.LastMenu);
        Assert.Equal(6, desktopTray.LastMenu!.Items.Count);
    }

    // --- Test Helpers ---

    static async Task<TestNode> StartPoolNodeAsync(
        string computerName,
        ILibraryAnalysisEngine libraryEngine,
        IPeerAnalysisClient? peerClient = null,
        IHardwareProbe? hardwareProbe = null,
        bool remoteCompute = false,
        bool enableNetwork = false,
        bool sendCompute = true,
        string[]? sharedApps = null,
        TimeProvider? time = null,
        AutostartEnvironment? autostartEnvironment = null,
        ISystemTrayAdapter? trayAdapter = null)
    {
        var root = TestNode.NewRoot();
        var paths = TestNode.PathsIn(root);
        paths.EnsureCreated();
        var transport = new LoopbackTokenTransport(paths.State);
        var settings = NodeSettings.Load(paths.Data);
        settings.SecurityPolicy = TestStageOutputs.PolicyWith(
            bindAddress: "127.0.0.1",
            acceptCompute: remoteCompute,
            sendCompute: sendCompute,
            sharedApps: sharedApps ?? (enableNetwork && !remoteCompute ? ["photos"] : null));
        var app = NodeHost.Build(
            new NodeOptions { Spike = true },
            paths,
            transport,
            settings,
            time: time,
            devices: () => TestNode.Devices,
            packs: idle => new Packs.PackStore(paths.Data, [], new HttpClient(),
                env: name => name == Runtime.PackStoreRoot.EnvironmentName ? Path.Combine(root, "packs") : null, idle: idle),
            native: new OnnxEngine(new Packs.PackStore(paths.Data, [], new HttpClient(),
                env: name => name == Runtime.PackStoreRoot.EnvironmentName ? Path.Combine(root, "packs") : null)),
            credentials: new MemoryCredentialStore(),
            inputIdle: () => TimeSpan.Zero,
            mdnsPacketSink: _ => { },
            tailscale: NoTailscale.Instance,
            defaultComputerName: () => computerName,
            libraryEngine: libraryEngine,
            peerClient: peerClient,
            hardwareProbe: hardwareProbe,
            autostartEnvironment: autostartEnvironment ?? new AutostartEnvironment("linux", Path.Combine(root, "autostart"), Path.Combine(root, "minnex-node")),
            trayAdapter: trayAdapter ?? new LinuxStatusNotifierTray(new FakeDBusProbe(false, false)));

        await app.StartAsync();
        // Wrap in a thin disposable wrapper matching TestNode's cleanup pattern.
        return TestNodeFromBuilt(root, paths, transport, app);
    }

    static HttpClient AuthenticatedClient(TestNode host)
    {
        var client = host.Client();
        if (host.Endpoint.TokenFile is { } tokenFile && File.Exists(tokenFile))
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", File.ReadAllText(tokenFile).Trim());
        return client;
    }

    static TestNode TestNodeFromBuilt(string root, NodePaths paths, INodeTransport transport, WebApplication app)
    {
        var ctor = typeof(TestNode).GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)[0];
        return (TestNode)ctor.Invoke([root, paths, transport, app]);
    }

    static async Task<(string Token, string CertSha256)> PairDeviceViaSpake2Async(NetworkGatewayService gateway, string label)
    {
        var session = await gateway.OpenPairingWindowAsync();
        var certSha256 = gateway.ServerCertSha256!;

        var handler = new SocketsHttpHandler
        {
            SslOptions =
            {
                EnabledSslProtocols = OperatingSystem.IsMacOS()
                    ? (SslProtocols.Tls12 | SslProtocols.Tls13)
                    : SslProtocols.Tls13,
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    cert is not null && string.Equals(Convert.ToHexStringLower(SHA256.HashData(cert.GetRawCertData())), certSha256, StringComparison.Ordinal),
            },
        };
        using var client = new HttpClient(handler, disposeHandler: true) { BaseAddress = new Uri(session.GatewayUrl) };

        var clientSession = Spake2.StartClient(session.Code);
        using var startResp = await client.PostAsJsonAsync("/pair/start", new { pA = Convert.ToBase64String(clientSession.PublicShareA), deviceLabel = label, deviceKind = "node" }, NodeJson.Options);
        startResp.EnsureSuccessStatusCode();
        var startJson = JsonNode.Parse(await startResp.Content.ReadAsStringAsync())!;
        var sessionId = (string)startJson["sessionId"]!;
        var pB = Convert.FromBase64String((string)startJson["pB"]!);

        var finished = Spake2.FinishClient(clientSession, pB);
        using var finishResp = await client.PostAsJsonAsync("/pair/finish", new { sessionId, confirmation = Convert.ToBase64String(finished.ClientConfirmation) }, NodeJson.Options);
        finishResp.EnsureSuccessStatusCode();
        var finishJson = JsonNode.Parse(await finishResp.Content.ReadAsStringAsync())!;
        var serverConfirm = Convert.FromBase64String((string)finishJson["confirmation"]!);
        Assert.True(CryptographicOperations.FixedTimeEquals(finished.ExpectedServerConfirmation, serverConfirm));

        Assert.Equal(certSha256, (string)finishJson["tlsCertSha256"]!);
        return (Spake2.OpenPairingSecret(finished.SharedKey, sessionId, certSha256, (string)finishJson["sealedToken"]!), certSha256);
    }

    sealed class NoTailscale : ITailscaleCertProvider
    {
        public static readonly NoTailscale Instance = new();
        public (string DnsName, string CertPemPath, string KeyPemPath)? TryAcquireCertificate(string tlsDir) => null;
    }

    sealed class DeterministicDecodeLibraryEngine(int delayMsPerItem = 0) : ILibraryAnalysisEngine
    {
        public IReadOnlyList<ModelUsed> ModelsForStages(IReadOnlyList<string> stages) =>
            LibraryAnalyzeContract.CatalogModelsForStages(stages);

        public async Task<LibraryAnalyzeResponse> AnalyzeAsync(LibraryAnalyzeRequest request, string nodeId, CancellationToken ct)
        {
            var models = ModelsForStages(request.Stages);
            LibraryAnalyzeContract.VerifyModelPins(request.ModelPins, models);
            if (delayMsPerItem > 0)
                await Task.Delay(Math.Max(1, delayMsPerItem * request.Items.Count), ct);
            return BuildDecodedResponse(request, models, nodeId);
        }

        public Task<LibraryAnalyzeResponse> AnalyzeImmediateAsync(LibraryAnalyzeRequest request, string nodeId)
        {
            var models = ModelsForStages(request.Stages);
            LibraryAnalyzeContract.VerifyModelPins(request.ModelPins, models);
            return Task.FromResult(BuildDecodedResponse(request, models, nodeId));
        }

        static LibraryAnalyzeResponse BuildDecodedResponse(LibraryAnalyzeRequest request, IReadOnlyList<ModelUsed> models, string nodeId)
        {
            var results = new List<LibraryAnalyzeItemResult>(request.Items.Count);
            foreach (var item in request.Items)
            {
                var med = ImageInputs.Decode(item.Medium512, 512);
                var lg = ImageInputs.Decode(item.Large1024 ?? item.Medium512, 1024);
                var medHash = Convert.ToHexStringLower(SHA256.HashData(med.Rgb));
                var lgHash = Convert.ToHexStringLower(SHA256.HashData(lg.Rgb));
                var outputs = new JsonObject();
                foreach (var stage in request.Stages)
                {
                    var useLarge = stage is "faces" or "pets" or "ocr";
                    var img = useLarge ? lg : med;
                    var hash = useLarge ? lgHash : medHash;
                    var seed = hash[0] + hash[1];
                    outputs[stage] = TestStageOutputs.BuildStageOutput(stage, seed, img.Width, img.Height, hash);
                }
                results.Add(new LibraryAnalyzeItemResult(item.Id, outputs));
            }
            return new LibraryAnalyzeResponse(results, models, nodeId, "gpu:0");
        }

        public static LibraryAnalyzeResponse BuildSyntheticResponse(LibraryAnalyzeRequest request, string nodeId)
        {
            var models = LibraryAnalyzeContract.CatalogModelsForStages(request.Stages);
            var results = request.Items.Select((item, idx) =>
                new LibraryAnalyzeItemResult(item.Id, TestStageOutputs.BuildOutputsForStages(request.Stages, idx))).ToArray();
            return new LibraryAnalyzeResponse(results, models, nodeId, "cpu");
        }
    }

    sealed class InstrumentedLibraryEngine(
        Func<LibraryAnalyzeRequest, string, CancellationToken, Task<LibraryAnalyzeResponse>> handler) : ILibraryAnalysisEngine
    {
        public IReadOnlyList<ModelUsed> ModelsForStages(IReadOnlyList<string> stages) =>
            LibraryAnalyzeContract.CatalogModelsForStages(stages);

        public Task<LibraryAnalyzeResponse> AnalyzeAsync(LibraryAnalyzeRequest request, string nodeId, CancellationToken ct)
        {
            LibraryAnalyzeContract.VerifyModelPins(request.ModelPins, ModelsForStages(request.Stages));
            return handler(request, nodeId, ct);
        }
    }

    sealed class ScriptedPeerAnalysisClient(
        Func<PoolPeerConfig, LibraryAnalyzeRequest, CancellationToken, Task<LibraryAnalyzeResponse>> handler) : IPeerAnalysisClient
    {
        public Task<LibraryAnalyzeResponse> AnalyzeAsync(PoolPeerConfig peer, LibraryAnalyzeRequest request, CancellationToken ct) =>
            handler(peer, request, ct);

        public void Dispose() { }
    }

    sealed class FakeHardwareProbe(string cpuModel, int cpuCores, string? gpuModel, long? gpuVramBytes) : IHardwareProbe
    {
        public HardwareSnapshot Probe(IReadOnlyList<NodeDevice> devices) =>
            new("linux", cpuModel, cpuCores, gpuModel, gpuVramBytes);
    }

    sealed class FakeDBusProbe(bool hasSession, bool hasWatcher) : IDBusSessionProbe
    {
        public bool HasDesktopSession() => hasSession;
        public bool HasStatusNotifierWatcher() => hasWatcher;
    }

    sealed class ManualTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> WarningsOrErrors { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                WarningsOrErrors.Add($"{logLevel}: {formatter(state, exception)}");
        }
    }
}
