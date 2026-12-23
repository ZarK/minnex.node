namespace Minnex.Node.Runtime;

/// <summary>
/// Joins the rows that concurrent callers send one model into fuller runs. While a run of the model is queued or
/// running, the rows that arrive wait and go into the next run together, up to <see cref="MaxRows"/> rows; a caller
/// that finds the model idle gets its run at once. Under load the model lane sees few, full runs instead of one small
/// run per picture, and every run pays the device's fixed cost once. The rows of one caller stay together in one run
/// when they fit, and a caller with more rows than a run holds gets several runs of its own. Each caller brings its
/// own priority, and a run asks the model lane with the best priority of the callers whose rows it holds, so the
/// callers of several jobs, each in its own step order, share the runs without one job's order deciding for another.
/// </summary>
internal sealed class ModelRowBatcher<TOutput>
{
    private readonly Func<float[], int, ModelWorkPriority, CancellationToken, Task<TOutput[]>> run;
    private readonly object gate = new();
    private readonly Queue<Waiting> waiting = new();
    private bool dispatching;

    /// <param name="rowLength">The input values of one row.</param>
    /// <param name="maxRows">The most rows one run holds.</param>
    /// <param name="run">
    /// Runs the model over <c>rows</c> rows laid out one after another and asks the model lane with the priority it is
    /// given; returns one result per row.
    /// </param>
    public ModelRowBatcher(int rowLength, int maxRows, Func<float[], int, ModelWorkPriority, CancellationToken, Task<TOutput[]>> run)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rowLength, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRows, 1);
        RowLength = rowLength;
        MaxRows = maxRows;
        this.run = run ?? throw new ArgumentNullException(nameof(run));
    }

    public int RowLength { get; }

    public int MaxRows { get; }

    /// <summary>The outputs of <paramref name="rows"/>, in order, from the runs they join, asked for with <paramref name="priority"/>.</summary>
    public Task<TOutput[]> RunAsync(IReadOnlyList<float[]> rows, ModelWorkPriority priority, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return Task.FromResult(Array.Empty<TOutput>());
        }

        foreach (var row in rows)
        {
            if (row.Length != RowLength)
            {
                throw new ArgumentException($"A row has {row.Length} values; the model takes {RowLength}.", nameof(rows));
            }
        }

        var entry = new Waiting(rows, priority, cancellationToken);
        lock (gate)
        {
            waiting.Enqueue(entry);
            if (!dispatching)
            {
                dispatching = true;
                _ = Task.Run(DispatchAsync, CancellationToken.None);
            }
        }

        return entry.Result.Task;
    }

    /// <summary>
    /// Whether <paramref name="candidate"/> goes before <paramref name="best"/> on the model lane: live work first, then a
    /// request a person waits on, then preparation work, then background work by its priority, lower first.
    /// </summary>
    private static bool GoesBefore(ModelWorkPriority candidate, ModelWorkPriority best) =>
            Rank(candidate.Kind) != Rank(best.Kind) ? Rank(candidate.Kind) < Rank(best.Kind) : candidate.Priority < best.Priority;

    private static int Rank(ModelWorkKind kind) => kind switch
    {
        ModelWorkKind.Live => 0,
        ModelWorkKind.Interactive => 1,
        ModelWorkKind.Preparation => 2,
        _ => 3,
    };

    /// <summary>Runs the waiting rows, one full run after another, until none wait.</summary>
    private async Task DispatchAsync()
    {
        while (true)
        {
            var taken = new List<Waiting>();
            var rowCount = 0;
            lock (gate)
            {
                while (waiting.Count > 0)
                {
                    var next = waiting.Peek();
                    if (next.CancellationToken.IsCancellationRequested)
                    {
                        waiting.Dequeue();
                        next.Result.TrySetCanceled(next.CancellationToken);
                        continue;
                    }

                    if (taken.Count > 0 && rowCount + next.Rows.Count > MaxRows)
                    {
                        break;
                    }

                    taken.Add(waiting.Dequeue());
                    rowCount += next.Rows.Count;
                }

                if (taken.Count == 0)
                {
                    dispatching = false;
                    return;
                }
            }

            // The run serves every caller in it at the best priority among them, named by the caller that has it (the
            // first to arrive among equals).
            var priority = taken[0].Priority;
            foreach (var entry in taken)
            {
                if (GoesBefore(entry.Priority, priority))
                {
                    priority = entry.Priority;
                }
            }

            try
            {
                var outputs = new List<TOutput>(rowCount);
                var rows = taken.SelectMany(entry => entry.Rows).ToArray();
                for (var start = 0; start < rows.Length; start += MaxRows)
                {
                    var count = Math.Min(MaxRows, rows.Length - start);
                    var input = new float[count * RowLength];
                    for (var row = 0; row < count; row++)
                    {
                        rows[start + row].CopyTo(input.AsSpan(row * RowLength, RowLength));
                    }

                    // A run serves every caller in it, so one caller's cancellation does not cancel it.
                    outputs.AddRange(await run(input, count, priority, CancellationToken.None).ConfigureAwait(false));
                }

                var at = 0;
                foreach (var entry in taken)
                {
                    entry.Result.TrySetResult(outputs.GetRange(at, entry.Rows.Count).ToArray());
                    at += entry.Rows.Count;
                }
            }
            catch (Exception ex)
            {
                foreach (var entry in taken)
                {
                    entry.Result.TrySetException(ex);
                }
            }
        }
    }

    private sealed class Waiting(IReadOnlyList<float[]> rows, ModelWorkPriority priority, CancellationToken cancellationToken)
    {
        public IReadOnlyList<float[]> Rows { get; } = rows;

        public ModelWorkPriority Priority { get; } = priority;

        public CancellationToken CancellationToken { get; } = cancellationToken;

        public TaskCompletionSource<TOutput[]> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
