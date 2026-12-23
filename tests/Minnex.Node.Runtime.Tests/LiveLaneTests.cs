using System.Collections.Concurrent;
using Minnex.Node.Runtime;
using Microsoft.ML.OnnxRuntime;
using static Minnex.Node.Runtime.Tests.ModelTestSupport;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// The live lane: work of an open live session runs before interactive work, and while a session holds the lane, or
/// live work waits or runs, no new background batch starts. The batch that runs finishes.
/// </summary>
public sealed class LiveLaneTests : IDisposable
{
    private static readonly ModelWorkPriority Stage = ModelWorkPriority.Background("stage", 10);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly string root = CreateTempDirectory("live-lane-tests");
    private readonly string model;

    public LiveLaneTests()
    {
        model = WriteIdentityModel(root);
    }

    public void Dispose() => DeleteDirectoryWithRetry(root);

    [Fact]
    public async Task AHeldLaneStartsNoBackgroundWorkUntilTheHoldEnds()
    {
        using var lane = new ModelLane(ModelDevice.Cpu, path => new InferenceSession(path), TimeSpan.FromMinutes(5));
        var hold = lane.HoldLive();
        Assert.Equal(1, lane.Status().LiveHolds);

        var background = lane.Submit(model, Stage, (session, options) => 1);
        var query = lane.Submit(model, ModelWorkPriority.Interactive("search"), (session, options) => 2);
        var live = lane.Submit(model, ModelWorkPriority.Live("voice"), (session, options) => 3);
        Assert.Equal(3, await live.WaitAsync(Patience));
        Assert.Equal(2, await query.WaitAsync(Patience));

        await Task.Delay(300);
        Assert.False(background.IsCompleted, "Background work must not start while a live session holds the lane.");
        Assert.Equal(1, lane.Status().PendingBackground);

        hold.Dispose();
        hold.Dispose();
        Assert.Equal(1, await background.WaitAsync(Patience));
        Assert.Equal(0, lane.Status().LiveHolds);
    }

    [Fact]
    public async Task LiveWorkRunsBeforeWaitingInteractiveWork()
    {
        using var lane = new ModelLane(ModelDevice.Cpu, path => new InferenceSession(path), TimeSpan.FromMinutes(5));
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();

        // An interactive request holds the one thread of interactive and live work.
        var blocker = lane.Submit(model, ModelWorkPriority.Interactive("blocker"), (session, options) =>
        {
            started.Set();
            release.Wait(Patience);
            return 0;
        });
        Assert.True(started.Wait(Patience));

        var order = new ConcurrentQueue<string>();
        var query = lane.Submit(model, ModelWorkPriority.Interactive("search"), (session, options) => { order.Enqueue("interactive"); return 0; });
        var live = lane.Submit(model, ModelWorkPriority.Live("voice"), (session, options) => { order.Enqueue("live"); return 0; });
        Assert.Equal(1, lane.Status().PendingLive);

        release.Set();
        await Task.WhenAll(blocker, query, live).WaitAsync(Patience);
        Assert.Equal(["live", "interactive"], order.ToArray());
    }

    [Fact]
    public async Task WaitingLiveWorkHoldsBackgroundWorkWithoutAHold()
    {
        using var lane = new ModelLane(ModelDevice.Cpu, path => new InferenceSession(path), TimeSpan.FromMinutes(5));
        using var release = new ManualResetEventSlim();
        using var started = new ManualResetEventSlim();
        var live = lane.Submit(model, ModelWorkPriority.Live("voice"), (session, options) =>
        {
            started.Set();
            release.Wait(Patience);
            return 0;
        });
        Assert.True(started.Wait(Patience));

        var background = lane.Submit(model, Stage, (session, options) => 1);
        await Task.Delay(300);
        Assert.False(background.IsCompleted, "Background work must wait while live work runs.");

        release.Set();
        await live.WaitAsync(Patience);
        Assert.Equal(1, await background.WaitAsync(Patience));
    }

    [Fact]
    public async Task ARuntimeHoldCoversEveryLane()
    {
        var options = new ModelRuntimeOptions(root, "cpu", ModelCatalog.DefaultImageModelId, TimeSpan.FromMinutes(5), CpuThreads: 1);
        using var runtime = new ModelRuntime(options);
        var hold = runtime.HoldLive();
        Assert.All(runtime.Status().Lanes, lane => Assert.Equal(1, lane.LiveHolds));

        var background = runtime.RunAsync(model, Stage, (session, runOptions) => 1);
        var live = runtime.RunAsync(model, ModelWorkPriority.Live("voice"), (session, runOptions) => 2);
        Assert.Equal(2, await live.WaitAsync(Patience));
        await Task.Delay(300);
        Assert.False(background.IsCompleted);

        hold.Dispose();
        Assert.Equal(1, await background.WaitAsync(Patience));
        Assert.All(runtime.Status().Lanes, lane => Assert.Equal(0, lane.LiveHolds));
    }
}
