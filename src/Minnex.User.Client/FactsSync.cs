using System.Data.Common;
using System.Text.Json.Nodes;

namespace Minnex.User.Client;

/// <summary>The options of <see cref="FactsSync"/>.</summary>
public sealed record FactsSyncOptions
{
    /// <summary>The app id that each correction carries: the app in which the person acted.</summary>
    public required string App { get; init; }

    /// <summary>The app's version. A correction that a hub refused (400) is tried again when this changes.</summary>
    public required string AppVersion { get; init; }

    /// <summary>The hubs to keep in sync. Default user.</summary>
    public IReadOnlyList<string> Hubs { get; init; } = [Client.Hubs.User];

    /// <summary>How the sync reaches a hub. Default: EnsureUserAsync or EnsureContactsAsync with <see cref="Launcher"/>.</summary>
    public Func<string, CancellationToken, Task<HubApi>>? Connect { get; init; }

    /// <summary>Options for EnsureUserAsync and EnsureContactsAsync (Start = false never starts a hub).</summary>
    public EnsureHubOptions Launcher { get; init; } = new();

    /// <summary>The first wait after a failure; it doubles up to MaxBackoff.</summary>
    public TimeSpan MinBackoff { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How often the background sync reads the change feed when nothing else wakes it.</summary>
    public TimeSpan Poll { get; init; } = TimeSpan.FromSeconds(30);

    public Action<string>? Log { get; init; }

    /// <summary>
    /// Runs after a hub answered a corrections write and before the outbox records the answer. For tests of a lost
    /// answer: a process that stops here sends the same corrections again at its next start, and the hub stores each id once.
    /// </summary>
    public Func<string, JsonArray, JsonArray, Task>? AfterSend { get; init; }
}

/// <summary>What one round of the sync did for a hub.</summary>
public sealed record SyncReport(string Hub)
{
    public int Delivered { get; set; }
    public int Repeats { get; set; }
    public int Held { get; set; }
    public int Refused { get; set; }
    public int ReadBack { get; set; }
    public int Applied { get; set; }
    public int Waiting { get; set; }
    public string? Error { get; set; }
}

/// <summary>The state of a hub's sync, for a "waiting to sync" sign.</summary>
public sealed record SyncStatus(string Hub, int Waiting, int Held, int Refused, int Failures, string? LastError, DateTimeOffset? RetryAt);

/// <summary>
/// The background sync of decision 44 for one app: it saves the person's edits with their corrections in the app's
/// database, sends the outbox of each hub in createdAt order whenever the hub can be reached (starting it on demand),
/// retries with a backoff that survives restarts because the outbox is in the app's database, and applies the change
/// feed to the local copy without overwriting edits that wait.
/// </summary>
public sealed class FactsSync : IAsyncDisposable
{
    public const int MaxBatch = 500;

    readonly FactsSyncOptions _options;
    readonly DbConnection _connection;
    readonly object _gate = new();
    readonly Dictionary<string, HubApi> _clients = new(StringComparer.Ordinal);
    readonly Dictionary<string, (int Failures, DateTimeOffset RetryAt, string? LastError)> _state = new(StringComparer.Ordinal);
    readonly SemaphoreSlim _busy = new(1, 1);
    CancellationTokenSource? _stop;
    Task? _loop;
    TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    volatile bool _pending;

    /// <summary>
    /// The sync on the app's SQLite database. <paramref name="openConnection"/> makes a connection to it: the sync keeps
    /// its own connection, so the background sync never uses the app's connection from another thread. Installs the
    /// client's tables.
    /// </summary>
    public FactsSync(Func<DbConnection> openConnection, FactsSyncOptions options)
    {
        _options = options;
        _connection = openConnection();
        if (_connection.State != System.Data.ConnectionState.Open) _connection.Open();
        Store = new FactsStore(_connection, options.App);
        Store.Install();
        foreach (var hub in options.Hubs) _state[hub] = (0, DateTimeOffset.MinValue, null);
    }

    /// <summary>The store on the sync's own connection. Use it only through the methods of the sync, which take its lock.</summary>
    internal FactsStore Store { get; }

    T Db<T>(Func<FactsStore, T> body)
    {
        lock (_gate) return body(Store);
    }

    /// <summary>One record of the local copy, by the hub's id or by the local id of a create.</summary>
    public LocalRecord? Record(string hub, string id) => Db(s => s.Record(hub, id));

    /// <summary>The records of the local copy, without removed ones unless asked.</summary>
    public IReadOnlyList<LocalRecord> Records(string hub, string? kind = null, bool includeRemoved = false) => Db(s => s.Records(hub, kind, includeRemoved));

    /// <summary>The corrections that wait in a hub's outbox, in createdAt order.</summary>
    public IReadOnlyList<OutboxItem> Outbox(string hub) => Db(s => s.Outbox(hub));

    /// <summary>The held marks of a hub.</summary>
    public IReadOnlyList<HeldMark> Held(string hub) => Db(s => s.Held(hub));

    /// <summary>The fields of a record that keep their local value: those of corrections that wait or have a mark.</summary>
    public IReadOnlySet<string> ProtectedFields(string hub, string id) => Db(s => s.ProtectedFields(hub, s.CurrentId(hub, id)));

    /// <summary>The record id that the hub gave the create of a local id.</summary>
    public string? RecordIdOf(string hub, string localId) => Db(s => s.RecordIdOf(hub, localId));

    /// <summary>The person removes a local entry: its marks clear and the local copy forgets it. Nothing is sent.</summary>
    public void RemoveLocalEntry(string hub, string id) => Db(s => { s.RemoveLocalEntry(hub, id); return 0; });

    public IReadOnlyList<string> Hubs => _options.Hubs;

    /// <summary>
    /// Saves a person's edit at once: the local copy and the outbox in one transaction (the app's, when it passes one,
    /// so the app's own tables change in the same transaction). Then it wakes the background sync. With an app
    /// transaction, the background sync cannot see the correction before the app commits: call <see cref="Wake"/> after
    /// the commit, or the correction goes at the next poll.
    /// </summary>
    public SavedCorrection Save(string hub, JsonObject correction, DbTransaction? transaction = null)
    {
        HubOf(hub);
        var saved = transaction is not null
            ? new FactsStore(transaction.Connection ?? throw new ArgumentException("The transaction has no connection.", nameof(transaction)), _options.App).Save(hub, correction, transaction)
            : Db(s => s.Save(hub, correction));
        _pending = true;
        _wake.TrySetResult();
        return saved;
    }

    /// <summary>Wakes the background sync, for example after the app committed a transaction that saved corrections.</summary>
    public void Wake()
    {
        _pending = true;
        _wake.TrySetResult();
    }

    /// <summary>Sends what waits and reads the feed, for each hub. A hub that cannot be reached is reported, never thrown.</summary>
    public async Task<IReadOnlyList<SyncReport>> SyncOnceAsync(CancellationToken cancellationToken = default)
    {
        var reports = new List<SyncReport>();
        foreach (var hub in Hubs) reports.Add(await RoundAsync(hub, true, true, cancellationToken).ConfigureAwait(false));
        return reports;
    }

    /// <summary>Sends what waits, without reading the feed.</summary>
    public Task<SyncReport> SendAsync(string hub, CancellationToken cancellationToken = default) => RoundAsync(hub, true, false, cancellationToken);

    /// <summary>Reads the feed into the local copy, without sending.</summary>
    public Task<SyncReport> PullAsync(string hub, CancellationToken cancellationToken = default) => RoundAsync(hub, false, true, cancellationToken);

    public SyncStatus Status(string hub)
    {
        var items = Outbox(hub);
        var s = _state.GetValueOrDefault(hub);
        return new SyncStatus(hub, items.Count, Held(hub).Count, items.Count(i => i.Refused is not null), s.Failures, s.LastError,
            s.RetryAt > DateTimeOffset.UtcNow ? s.RetryAt : null);
    }

    /// <summary>Starts the background sync. It runs until StopAsync.</summary>
    public void Start()
    {
        if (_loop is not null) return;
        _stop = new CancellationTokenSource();
        _loop = Task.Run(() => BackgroundAsync(_stop.Token));
    }

    public async Task StopAsync()
    {
        if (_loop is null) return;
        _stop!.Cancel();
        _wake.TrySetResult();
        try { await _loop.ConfigureAwait(false); } catch (OperationCanceledException) { }
        _loop = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        foreach (var client in _clients.Values) client.Dispose();
        _clients.Clear();
        lock (_gate) _connection.Dispose();
    }

    async Task BackgroundAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            // A save during the round wakes the next wait at once.
            _wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending = false;
            foreach (var hub in Hubs)
                if (_state[hub].RetryAt <= DateTimeOffset.UtcNow) await RoundAsync(hub, true, true, stop).ConfigureAwait(false);
            if (_pending) continue;
            var waits = Hubs.Select(h => _state[h].RetryAt - DateTimeOffset.UtcNow).Where(t => t > TimeSpan.Zero).Append(_options.Poll).Min();
            await Task.WhenAny(_wake.Task, Task.Delay(waits, stop)).ConfigureAwait(false);
        }
    }

    void HubOf(string hub)
    {
        if (!Hubs.Contains(hub)) throw new ArgumentException($"This sync is for {string.Join(" and ", Hubs)}, not {hub}.", nameof(hub));
    }

    async Task<HubApi> ClientAsync(string hub, CancellationToken ct)
    {
        if (_clients.TryGetValue(hub, out var client)) return client;
        client = _options.Connect is { } connect ? await connect(hub, ct).ConfigureAwait(false) : await Client.Hubs.EnsureAsync(hub, _options.Launcher, ct).ConfigureAwait(false);
        _clients[hub] = client;
        return client;
    }

    async Task<SyncReport> RoundAsync(string hub, bool send, bool pull, CancellationToken ct)
    {
        HubOf(hub);
        await _busy.WaitAsync(ct).ConfigureAwait(false);
        var report = new SyncReport(hub);
        try
        {
            // A read back that an earlier round could not finish (the hub stopped, the app quit) is done first.
            if (Db(st => st.ReadBacks(hub)).Count > 0) await ReadBackAsync(hub, await ClientAsync(hub, ct).ConfigureAwait(false), report, ct).ConfigureAwait(false);
            if (send && Db(st => st.NextBatch(hub, _options.AppVersion, 1)).Count > 0) await SendAllAsync(hub, report, ct).ConfigureAwait(false);
            if (pull) await PullAllAsync(hub, report, ct).ConfigureAwait(false);
            _state[hub] = (0, DateTimeOffset.MinValue, null);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // A hub that is stopped, starting, or failing: the edits wait, and the sync tries again later (decision 44).
            if (_clients.Remove(hub, out var failed)) failed.Dispose();
            var failures = _state[hub].Failures + 1;
            var wait = TimeSpan.FromTicks(Math.Min(_options.MaxBackoff.Ticks, _options.MinBackoff.Ticks * (1L << Math.Min(20, failures - 1))));
            _state[hub] = (failures, DateTimeOffset.UtcNow + wait, e.Message);
            report.Error = e.Message;
            _options.Log?.Invoke($"Minnex {hub} cannot be reached ({e.Message}). The edits wait; the next try is in {Math.Round(wait.TotalSeconds)} s.");
        }
        finally
        {
            report.Waiting = Outbox(hub).Count;
            _busy.Release();
        }
        return report;
    }

    async Task SendAllAsync(string hub, SyncReport report, CancellationToken ct)
    {
        var version = _options.AppVersion;
        while (true)
        {
            var batch = Db(st => st.NextBatch(hub, version, MaxBatch));
            if (batch.Count == 0) return;
            var client = await ClientAsync(hub, ct).ConfigureAwait(false);
            Db(st => { st.CountAttempt(batch.Select(b => b.Seq)); return 0; });
            bool progressed;
            try
            {
                progressed = await WriteAsync(hub, client, batch, report, ct).ConfigureAwait(false);
            }
            catch (HubApiException e) when (e.Status == 400)
            {
                // The hub refused the whole call: one at a time, so one bad correction never stops the others.
                progressed = false;
                foreach (var item in batch)
                {
                    try
                    {
                        if (await WriteAsync(hub, client, [item], report, ct).ConfigureAwait(false)) progressed = true;
                    }
                    catch (HubApiException single) when (single.Status == 400)
                    {
                        Db(st => { st.MarkRefused(item.Seq, single.Code, single.Message, single.Field, version); return 0; });
                        report.Refused++;
                        progressed = true;
                    }
                }
            }
            if (!progressed) return;
        }
    }

    async Task<bool> WriteAsync(string hub, HubApi client, IReadOnlyList<OutboxSend> batch, SyncReport report, CancellationToken ct)
    {
        var corrections = new JsonArray(batch.Select(b => (JsonNode?)b.Correction.DeepClone()).ToArray());
        var output = await client.CorrectionsWriteJsonAsync(corrections, ct).ConfigureAwait(false);
        var results = output["results"] as JsonArray ?? [];
        if (_options.AfterSend is { } after) await after(hub, corrections, results).ConfigureAwait(false);
        Db(st => st.Stored(hub, batch, results));
        var matched = 0;
        for (var i = 0; i < results.Count; i++)
        {
            var r = results[i];
            if ((bool?)r?["repeat"] == true) report.Repeats++;
            if ((string?)r?["status"] == "held") report.Held++;
            if (i < batch.Count && (string?)r?["id"] == (string?)batch[i].Correction["id"]) matched++;
        }
        report.Delivered += matched;
        await ReadBackAsync(hub, client, report, ct).ConfigureAwait(false);
        return matched > 0;
    }

    /// <summary>Reads back each record in the read-back table once; a record leaves the table only after its read is applied.</summary>
    async Task ReadBackAsync(string hub, HubApi client, SyncReport report, CancellationToken ct)
    {
        foreach (var id in Db(st => st.ReadBacks(hub)))
        {
            var record = await client.GetRecordJsonAsync(id, ct).ConfigureAwait(false);
            if (Db(st => st.ReadBackDone(hub, id, record))) report.ReadBack++;
        }
    }

    async Task PullAllAsync(string hub, SyncReport report, CancellationToken ct)
    {
        var client = await ClientAsync(hub, ct).ConfigureAwait(false);
        while (true)
        {
            var page = await client.ChangesListJsonAsync(Db(st => st.Cursor(hub)), 500, ct).ConfigureAwait(false);
            var items = page["items"] as JsonArray ?? [];
            report.Applied += Db(st => st.ApplyChanges(hub, items));
            if (page["next"] is null || items.Count == 0) return;
        }
    }
}
