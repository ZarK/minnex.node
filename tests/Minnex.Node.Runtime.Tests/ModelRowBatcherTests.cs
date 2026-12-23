using Minnex.Node.Runtime;

namespace Minnex.Node.Runtime.Tests;

/// <summary>
/// The row batcher: a caller alone runs at once, the callers that arrive while a run goes join the next one with
/// their outputs in order, a caller with more rows than a run holds gets several runs, a failed run fails only
/// its own callers, and every run asks the model lane with the priority of its callers, never with the priority of
/// the caller that came first.
/// </summary>
public sealed class ModelRowBatcherTests
{

    private static readonly ModelWorkPriority Caller = ModelWorkPriority.Background("embed_image", 30);

    private static float[] Row(float value) => new[] { value, value + 0.5f };

    /// <summary>A run's outputs: each row's first value doubled, so a caller can tell its own outputs.</summary>
    private static float[][] Outputs(float[] input, int rows) =>
            Enumerable.Range(0, rows).Select(row => new[] { input[row * 2] * 2 }).ToArray();

    [Fact]
    public async Task ALoneCallerRunsAtOnceAsync()
    {
        var runs = new List<int>();
        var batcher = new ModelRowBatcher<float[]>(2, 8, (input, rows, _, _) =>
        {
            lock (runs)
            {
                runs.Add(rows);
            }

            return Task.FromResult(Outputs(input, rows));
        });

        var outputs = await batcher.RunAsync(new[] { Row(1), Row(2), Row(3) }, Caller, CancellationToken.None);

        Require(runs.SequenceEqual(new[] { 3 }), $"A caller alone gets one run of its rows; got runs of {string.Join(", ", runs)}.");
        Require(outputs.Select(output => output[0]).SequenceEqual(new[] { 2f, 4f, 6f }), "The outputs come back in the caller's order.");
    }

    [Fact]
    public async Task CallersThatArriveDuringARunJoinTheNextAsync()
    {
        var runs = new List<float[]>();
        var firstRunStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batcher = new ModelRowBatcher<float[]>(2, 8, async (input, rows, _, _) =>
        {
            bool first;
            lock (runs)
            {
                first = runs.Count == 0;
                runs.Add(Enumerable.Range(0, rows).Select(row => input[row * 2]).ToArray());
            }

            if (first)
            {
                firstRunStarted.SetResult();
                await releaseFirstRun.Task;
            }

            return Outputs(input, rows);
        });

        var first = batcher.RunAsync(new[] { Row(1) }, Caller, CancellationToken.None);
        await firstRunStarted.Task;
        var second = batcher.RunAsync(new[] { Row(10), Row(11) }, Caller, CancellationToken.None);
        var third = batcher.RunAsync(new[] { Row(20) }, Caller, CancellationToken.None);
        var fourth = batcher.RunAsync(new[] { Row(30), Row(31), Row(32) }, Caller, CancellationToken.None);
        releaseFirstRun.SetResult();
        await Task.WhenAll(first, second, third, fourth);

        Require(runs.Count == 2, $"The three callers that arrived during the first run share one run; got {runs.Count} runs.");
        Require(runs[1].SequenceEqual(new[] { 10f, 11f, 20f, 30f, 31f, 32f }), $"The next run holds their rows in arrival order; got {string.Join(", ", runs[1])}.");
        Require((await second).Select(output => output[0]).SequenceEqual(new[] { 20f, 22f }), "The second caller gets its own outputs.");
        Require((await third).Select(output => output[0]).SequenceEqual(new[] { 40f }), "The third caller gets its own output.");
        Require((await fourth).Select(output => output[0]).SequenceEqual(new[] { 60f, 62f, 64f }), "The fourth caller gets its own outputs.");
    }

    [Fact]
    public async Task ACallerWithMoreRowsThanARunHoldsGetsSeveralRunsAsync()
    {
        var runs = new List<int>();
        var batcher = new ModelRowBatcher<float[]>(2, 4, (input, rows, _, _) =>
        {
            lock (runs)
            {
                runs.Add(rows);
            }

            return Task.FromResult(Outputs(input, rows));
        });

        var outputs = await batcher.RunAsync(Enumerable.Range(0, 10).Select(value => Row(value)).ToArray(), Caller, CancellationToken.None);

        Require(runs.SequenceEqual(new[] { 4, 4, 2 }), $"Ten rows go in runs of at most four; got runs of {string.Join(", ", runs)}.");
        Require(outputs.Select(output => output[0]).SequenceEqual(Enumerable.Range(0, 10).Select(value => value * 2f)), "The outputs of the runs come back in order.");
    }

    [Fact]
    public async Task AFailedRunFailsOnlyItsCallersAsync()
    {
        var fail = true;
        var batcher = new ModelRowBatcher<float[]>(2, 8, (input, rows, _, _) =>
                fail ? Task.FromException<float[][]>(new InvalidOperationException("device lost")) : Task.FromResult(Outputs(input, rows)));

        try
        {
            await batcher.RunAsync(new[] { Row(1) }, Caller, CancellationToken.None);
            throw new InvalidOperationException("A failed run should fail its caller.");
        }
        catch (InvalidOperationException ex) when (ex.Message == "device lost")
        {
        }

        fail = false;
        var outputs = await batcher.RunAsync(new[] { Row(5) }, Caller, CancellationToken.None);
        Require(outputs[0][0] == 10f, "A caller after a failed run gets its run.");
    }

    /// <summary>
    /// The callers of one batcher are the steps of several jobs, each in its own order: a caller alone runs at its own
    /// priority, also after a caller of another priority used the batcher before it, and a joined run asks with the best
    /// priority among its callers, named by the caller that has it.
    /// </summary>
    [Fact]
    public async Task ARunAsksWithTheBestPriorityOfItsCallersAsync()
    {
        var asked = new List<ModelWorkPriority>();
        var firstRunStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstRun = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = true;
        var batcher = new ModelRowBatcher<float[]>(2, 8, async (input, rows, priority, _) =>
        {
            lock (asked)
            {
                asked.Add(priority);
            }

            if (hold)
            {
                hold = false;
                firstRunStarted.SetResult();
                await releaseFirstRun.Task;
            }

            return Outputs(input, rows);
        });

        // The first job's caller, with the worst order, makes the batcher's first run and holds it.
        var late = ModelWorkPriority.Background("embed_image", 90);
        var first = batcher.RunAsync(new[] { Row(1) }, late, CancellationToken.None);
        await firstRunStarted.Task;
        var middle = ModelWorkPriority.Background("embed_image", 40);
        var best = ModelWorkPriority.Background("read_faces", 10);
        var joined = new[]
        {
            batcher.RunAsync(new[] { Row(2) }, middle, CancellationToken.None),
            batcher.RunAsync(new[] { Row(3) }, best, CancellationToken.None),
            batcher.RunAsync(new[] { Row(4) }, ModelWorkPriority.Background("embed_image", 10), CancellationToken.None),
        };
        releaseFirstRun.SetResult();
        await Task.WhenAll(joined.Append(first));

        // A later job's caller alone, after both.
        var later = ModelWorkPriority.Background("embed_image", 70);
        await batcher.RunAsync(new[] { Row(5) }, later, CancellationToken.None);

        Require(asked.Count == 3, $"Three runs: the first caller's, the joined one and the later caller's; got {asked.Count}.");
        Require(asked[0] == late, $"A caller alone runs at its own priority; the first run asked with {asked[0]}.");
        Require(asked[1] == best, $"A joined run asks with the best priority among its callers, named by the first caller that has it; it asked with {asked[1]}.");
        Require(asked[2] == later, $"A later caller runs at its own priority, not at the priority of the caller that used the batcher first; it asked with {asked[2]}.");

        // A request a person waits on goes before background work, whatever their numbers.
        var person = ModelWorkPriority.Interactive("search");
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var kinds = new List<ModelWorkPriority>();
        var holding = true;
        var shared = new ModelRowBatcher<float[]>(2, 8, async (input, rows, priority, _) =>
        {
            lock (kinds)
            {
                kinds.Add(priority);
            }

            if (holding)
            {
                holding = false;
                waiting.SetResult();
                await released.Task;
            }

            return Outputs(input, rows);
        });
        var background = shared.RunAsync(new[] { Row(1) }, ModelWorkPriority.Background("embed_image", 0), CancellationToken.None);
        await waiting.Task;
        var together = new[]
        {
            shared.RunAsync(new[] { Row(2) }, ModelWorkPriority.Background("embed_image", 0), CancellationToken.None),
            shared.RunAsync(new[] { Row(3) }, person, CancellationToken.None),
        };
        released.SetResult();
        await Task.WhenAll(together.Append(background));
        Require(kinds.Count == 2 && kinds[1] == person, $"A run that holds a request a person waits on asks as that request; it asked with {kinds.Last()}.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
