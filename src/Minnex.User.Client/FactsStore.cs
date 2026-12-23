using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Minnex.User.Client;

/// <summary>A correction in the outbox.</summary>
public sealed record OutboxItem(string Hub, JsonObject Correction, string? LocalId, OutboxRefusal? Refused, int Attempts, string SavedAt);

/// <summary>The hub refused the correction (400): the error, and the app version that saw it.</summary>
public sealed record OutboxRefusal(string Code, string Message, string? Field, string AppVersion, bool Cleared);

/// <summary>A correction that the hub stored and did not apply (facts.md, Held reasons).</summary>
public sealed record HeldMark(string Hub, JsonObject Correction, string? Record, string Code, string Message, string HeldAt);

/// <summary>A record of the local copy, with the hub's fields and the person's edits that wait.</summary>
public sealed record LocalRecord(string Hub, string Id, string Kind, long Version, string State, bool Removed, string? MergedInto, JsonObject Record);

/// <summary>What Save returns: the correction as it waits in the outbox, and the local id of a create.</summary>
public sealed record SavedCorrection(JsonObject Correction, string? LocalId);

/// <summary>A correction of a batch to send.</summary>
public sealed record OutboxSend(long Seq, JsonObject Correction, string? LocalId);

/// <summary>
/// The outbox, the held marks, the record ids of the app's creates, the feed cursor, and the local copy, in the app's
/// own SQLite database (decision 44). The tables have the prefix minnex_facts_, the same as @tjalve/minnex-user-client.
/// The migrations are recorded in the client's own table minnex_facts_migrations (scope minnex-user-client), so the
/// client never touches a migration table of the app, whatever its shape. The store works on the app's ADO.NET connection: pass
/// the app's transaction to <see cref="Save"/> so that the app's own edit and the correction commit together.
/// </summary>
public sealed class FactsStore
{
    public const string Scope = "minnex-user-client";

    public const string Migration0001Name = "0001_outbox.sql";

    /// <summary>The first migration: the same SQL as the TypeScript client.</summary>
    public const string Migration0001 = """

CREATE TABLE minnex_facts_outbox (
  seq INTEGER PRIMARY KEY AUTOINCREMENT,
  hub TEXT NOT NULL CHECK (hub IN ('user', 'contacts')),
  id TEXT NOT NULL UNIQUE,
  created_ms INTEGER NOT NULL,
  local_id TEXT,
  correction TEXT NOT NULL,
  refused TEXT,
  refused_version TEXT,
  mark_cleared INTEGER NOT NULL DEFAULT 0,
  attempts INTEGER NOT NULL DEFAULT 0,
  saved_at TEXT NOT NULL
);
CREATE INDEX minnex_facts_outbox_order ON minnex_facts_outbox (hub, created_ms, seq);

CREATE TABLE minnex_facts_held (
  id TEXT PRIMARY KEY,
  hub TEXT NOT NULL,
  created_ms INTEGER NOT NULL,
  correction TEXT NOT NULL,
  record TEXT,
  code TEXT NOT NULL,
  message TEXT NOT NULL,
  held_at TEXT NOT NULL
);

CREATE TABLE minnex_facts_local_id (
  hub TEXT NOT NULL,
  local_id TEXT NOT NULL,
  record TEXT NOT NULL,
  PRIMARY KEY (hub, local_id)
);

CREATE TABLE minnex_facts_cursor (
  hub TEXT PRIMARY KEY,
  cursor TEXT NOT NULL,
  updated_at TEXT NOT NULL
);

CREATE TABLE minnex_facts_copy (
  hub TEXT NOT NULL,
  id TEXT NOT NULL,
  kind TEXT NOT NULL,
  version INTEGER NOT NULL,
  state TEXT NOT NULL,
  removed INTEGER NOT NULL DEFAULT 0,
  merged_into TEXT,
  record TEXT NOT NULL,
  updated_at TEXT NOT NULL,
  PRIMARY KEY (hub, id)
);

""";

    public const string Migration0002Name = "0002_read_back.sql";

    /// <summary>The records to read back once after a write, kept until the read is applied: the same SQL as the TypeScript client.</summary>
    public const string Migration0002 = """

CREATE TABLE minnex_facts_read_back (
  hub TEXT NOT NULL,
  record TEXT NOT NULL,
  added_at TEXT NOT NULL,
  PRIMARY KEY (hub, record)
);

""";

    /// <summary>The table in which the client records its migrations.</summary>
    public const string MigrationsTable = "minnex_facts_migrations";

    static readonly (string Name, string Sql)[] Migrations = [(Migration0001Name, Migration0001), (Migration0002Name, Migration0002)];

    readonly DbConnection _db;

    public FactsStore(DbConnection connection, string app)
    {
        _db = connection;
        App = app;
    }

    /// <summary>The app id that each correction carries.</summary>
    public string App { get; }

    // ------------------------------------------------------------ SQL

    sealed class Row(Dictionary<string, object?> values)
    {
        public string? S(string name) => values[name] is DBNull or null ? null : Convert.ToString(values[name], System.Globalization.CultureInfo.InvariantCulture);
        public long L(string name) => Convert.ToInt64(values[name], System.Globalization.CultureInfo.InvariantCulture);
    }

    DbCommand Command(DbTransaction? tx, string sql, object?[] args)
    {
        var command = _db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        for (var i = 0; i < args.Length; i++)
        {
            var p = command.CreateParameter();
            p.ParameterName = $"@p{i}";
            p.Value = args[i] ?? DBNull.Value;
            command.Parameters.Add(p);
        }
        return command;
    }

    int Exec(DbTransaction? tx, string sql, params object?[] args)
    {
        using var command = Command(tx, sql, args);
        return command.ExecuteNonQuery();
    }

    List<Row> Query(DbTransaction? tx, string sql, params object?[] args)
    {
        using var command = Command(tx, sql, args);
        using var reader = command.ExecuteReader();
        var rows = new List<Row>();
        while (reader.Read())
        {
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < reader.FieldCount; i++) values[reader.GetName(i)] = reader.GetValue(i);
            rows.Add(new Row(values));
        }
        return rows;
    }

    Row? One(DbTransaction? tx, string sql, params object?[] args) => Query(tx, sql, args).FirstOrDefault();

    /// <summary>Runs body in the caller's transaction, or in a new one that commits when body returns.</summary>
    T InTransaction<T>(DbTransaction? outer, Func<DbTransaction, T> body)
    {
        if (outer is not null) return body(outer);
        using var tx = _db.BeginTransaction();
        var result = body(tx);
        tx.Commit();
        return result;
    }

    void InTransaction(DbTransaction? outer, Action<DbTransaction> body) => InTransaction<int>(outer, tx => { body(tx); return 0; });

    static string Now() => Corrections.UtcText(DateTimeOffset.UtcNow);

    static JsonObject Obj(string? text) => JsonNode.Parse(text!)!.AsObject();

    // ------------------------------------------------------------ install

    /// <summary>
    /// Installs or updates the tables. The migrations are recorded in minnex_facts_migrations with the scope
    /// minnex-user-client and a checksum; a migration table of the app (schema_migrations or another) is never touched.
    /// </summary>
    public void Install()
    {
        Exec(null, """
            CREATE TABLE IF NOT EXISTS minnex_facts_migrations (
              scope TEXT NOT NULL,
              name TEXT NOT NULL,
              applied_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
              checksum TEXT NOT NULL,
              PRIMARY KEY (scope, name)
            )
            """);
        static string Checksum(string sql) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql.Replace("\r\n", "\n"))));
        InTransaction(null, tx =>
        {
            var done = Query(tx, "SELECT name, checksum FROM minnex_facts_migrations WHERE scope = @p0", Scope).ToDictionary(r => r.S("name")!, r => r.S("checksum"));
            var unknown = done.Keys.Where(n => !Migrations.Any(m => m.Name == n)).ToList();
            if (unknown.Count > 0)
                throw new InvalidOperationException($"The database was written by a newer version: it applied {Scope} migrations that this version does not have ({string.Join(", ", unknown)}). Update the app.");
            foreach (var (name, sql) in Migrations)
            {
                var checksum = Checksum(sql);
                if (done.TryGetValue(name, out var stored))
                {
                    if (stored != checksum) throw new InvalidOperationException($"The {Scope} migration {name} changed after the database applied it.");
                    continue;
                }
                Exec(tx, sql);
                Exec(tx, "INSERT INTO minnex_facts_migrations (scope, name, checksum) VALUES (@p0, @p1, @p2)", Scope, name, checksum);
            }
        });
    }

    // ------------------------------------------------------------ saving

    /// <summary>
    /// Saves a person's edit: applies it to the local copy and puts the correction in the outbox, in one transaction
    /// (the app's, when it passes one). It never fails because a hub is stopped or failing (decision 44). id, createdAt,
    /// and app are made now when the correction leaves them out.
    /// </summary>
    public SavedCorrection Save(string hub, JsonObject input, DbTransaction? transaction = null)
    {
        if (!Hubs.IsHub(hub)) throw new ArgumentException($"{hub} is not a facts hub.", nameof(hub));
        var now = DateTimeOffset.UtcNow;
        var correction = (JsonObject)input.DeepClone();
        correction["id"] ??= Corrections.NewCorrectionId(now);
        correction["createdAt"] ??= Corrections.UtcText(now);
        correction["app"] ??= App;
        Corrections.Check(hub, correction);
        var localId = (string?)correction["op"] == "create" ? Corrections.NewLocalId(now) : null;
        InTransaction(transaction, tx =>
        {
            Exec(tx, "INSERT INTO minnex_facts_outbox (hub, id, created_ms, local_id, correction, saved_at) VALUES (@p0, @p1, @p2, @p3, @p4, @p5)",
                hub, (string)correction["id"]!, Corrections.CreatedMs((string)correction["createdAt"]!), localId, correction.ToJsonString(), Now());
            ApplyEdit(tx, hub, correction, localId);
        });
        return new SavedCorrection(correction, localId);
    }

    sealed record OutboxRow(long Seq, string Hub, string Id, long CreatedMs, string? LocalId, string Correction, string? Refused, string? RefusedVersion, bool MarkCleared, int Attempts, string SavedAt);

    List<OutboxRow> Rows(DbTransaction? tx, string hub) =>
        Query(tx, "SELECT * FROM minnex_facts_outbox WHERE hub = @p0 ORDER BY created_ms, seq", hub)
            .Select(r => new OutboxRow(r.L("seq"), r.S("hub")!, r.S("id")!, r.L("created_ms"), r.S("local_id"), r.S("correction")!, r.S("refused"),
                r.S("refused_version"), r.L("mark_cleared") == 1, (int)r.L("attempts"), r.S("saved_at")!))
            .ToList();

    /// <summary>The items of a hub's outbox in createdAt order, then in the order they were saved.</summary>
    public IReadOnlyList<OutboxItem> Outbox(string hub, DbTransaction? transaction = null) =>
        Rows(transaction, hub).Select(r =>
        {
            OutboxRefusal? refused = null;
            if (r.Refused is not null)
            {
                var e = Obj(r.Refused);
                refused = new OutboxRefusal((string)e["code"]!, (string)e["message"]!, (string?)e["field"], r.RefusedVersion ?? "", r.MarkCleared);
            }
            return new OutboxItem(r.Hub, Obj(r.Correction), r.LocalId, refused, r.Attempts, r.SavedAt);
        }).ToList();

    /// <summary>The held marks of a hub.</summary>
    public IReadOnlyList<HeldMark> Held(string hub, DbTransaction? transaction = null) =>
        Query(transaction, "SELECT * FROM minnex_facts_held WHERE hub = @p0 ORDER BY created_ms, id", hub)
            .Select(r => new HeldMark(r.S("hub")!, Obj(r.S("correction")), r.S("record"), r.S("code")!, r.S("message")!, r.S("held_at")!))
            .ToList();

    /// <summary>The record id that the hub gave the create of a local id.</summary>
    public string? RecordIdOf(string hub, string localId, DbTransaction? transaction = null) =>
        One(transaction, "SELECT record FROM minnex_facts_local_id WHERE hub = @p0 AND local_id = @p1", hub, localId)?.S("record");

    /// <summary>The id under which the local copy keeps a record: the hub's id once a create has one, else the local id.</summary>
    public string CurrentId(string hub, string id, DbTransaction? transaction = null) =>
        Corrections.IsLocalId(id) ? RecordIdOf(hub, id, transaction) ?? id : id;

    /// <summary>
    /// The person removes a local entry: its unknown-record marks and the marks of refused corrections clear, and the
    /// local copy forgets the record. Nothing is sent for it.
    /// </summary>
    public void RemoveLocalEntry(string hub, string id, DbTransaction? transaction = null) => InTransaction(transaction, tx =>
    {
        var record = CurrentId(hub, id, tx);
        Exec(tx, "DELETE FROM minnex_facts_held WHERE hub = @p0 AND record = @p1 AND code = 'unknown-record'", hub, record);
        foreach (var row in Rows(tx, hub).Where(r => r.Refused is not null))
            if (Corrections.TargetsOf(Obj(row.Correction), row.LocalId).Any(t => CurrentId(hub, t.Record, tx) == record))
                Exec(tx, "UPDATE minnex_facts_outbox SET mark_cleared = 1 WHERE seq = @p0", row.Seq);
        Exec(tx, "DELETE FROM minnex_facts_copy WHERE hub = @p0 AND id = @p1", hub, record);
    });

    // ------------------------------------------------------------ sending

    /// <summary>
    /// The next corrections to send, at most <paramref name="limit"/>, in createdAt order: a correction that the hub
    /// refused is left out until the app version changes, with the corrections that refer to its local id; the batch
    /// ends before the first correction that refers to a local id whose create has no record id yet.
    /// </summary>
    public IReadOnlyList<OutboxSend> NextBatch(string hub, string appVersion, int limit = 500)
    {
        var batch = new List<OutboxSend>();
        var blocked = new HashSet<string>(StringComparer.Ordinal);
        var rows = Rows(null, hub);
        var pendingCreates = rows.Where(r => r.LocalId is not null).Select(r => r.LocalId!).ToHashSet(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var c = Obj(row.Correction);
            if (row.Refused is not null && row.RefusedVersion == appVersion)
            {
                if (row.LocalId is not null) blocked.Add(row.LocalId);
                continue;
            }
            var refs = Corrections.LocalRefs(c).Where(l => l != row.LocalId).ToList();
            if (refs.Any(blocked.Contains))
            {
                if (row.LocalId is not null) blocked.Add(row.LocalId);
                continue;
            }
            var unresolved = refs.Where(l => RecordIdOf(hub, l) is null).ToList();
            if (unresolved.Count > 0)
            {
                if (unresolved.Any(pendingCreates.Contains)) break;
                MarkRefused(row.Seq, "unknown-local-id", $"The correction refers to {string.Join(", ", unresolved)}, which no create in the outbox makes.", null, appVersion);
                if (row.LocalId is not null) blocked.Add(row.LocalId);
                continue;
            }
            batch.Add(new OutboxSend(row.Seq, Corrections.WithRecordIds(c, l => RecordIdOf(hub, l)), row.LocalId));
            if (batch.Count >= limit) break;
        }
        return batch;
    }

    /// <summary>Counts a send attempt.</summary>
    public void CountAttempt(IEnumerable<long> seqs) => InTransaction(null, tx =>
    {
        foreach (var seq in seqs) Exec(tx, "UPDATE minnex_facts_outbox SET attempts = attempts + 1 WHERE seq = @p0", seq);
    });

    /// <summary>The hub refused the correction (400): it stays in the outbox with the error as its mark.</summary>
    public void MarkRefused(long seq, string code, string message, string? field, string appVersion)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (field is not null) error["field"] = field;
        Exec(null, "UPDATE minnex_facts_outbox SET refused = @p0, refused_version = @p1, mark_cleared = 0 WHERE seq = @p2", error.ToJsonString(), appVersion, seq);
    }

    /// <summary>
    /// The hub stored these corrections: each leaves the outbox; a create gives its local id the record id; a held
    /// correction keeps its mark; a stored correction clears the marks that it decides; the local copy takes the version
    /// of each result. Returns the records to read back once: those with overridden, superseded, repeatOf, or a record
    /// other than the one in the correction.
    /// </summary>
    public IReadOnlyList<string> Stored(string hub, IReadOnlyList<OutboxSend> sent, JsonArray results)
    {
        var readBack = new List<string>();
        InTransaction(null, tx =>
        {
            for (var i = 0; i < results.Count && i < sent.Count; i++)
            {
                if (results[i] is not JsonObject result) continue;
                var item = sent[i];
                var c = item.Correction;
                if ((string?)result["id"] != (string?)c["id"]) continue;
                var record = (string?)result["record"];
                Exec(tx, "DELETE FROM minnex_facts_outbox WHERE seq = @p0", item.Seq);
                if (item.LocalId is not null && record is not null)
                {
                    Exec(tx, "INSERT OR REPLACE INTO minnex_facts_local_id (hub, local_id, record) VALUES (@p0, @p1, @p2)", hub, item.LocalId, record);
                    RenameCopy(tx, hub, item.LocalId, record);
                }
                ClearMarks(tx, hub, c, item.LocalId);
                if ((string?)result["status"] == "held")
                {
                    Exec(tx, "INSERT OR REPLACE INTO minnex_facts_held (id, hub, created_ms, correction, record, code, message, held_at) VALUES (@p0, @p1, @p2, @p3, @p4, @p5, @p6, @p7)",
                        (string)c["id"]!, hub, Corrections.CreatedMs((string)c["createdAt"]!), c.ToJsonString(), record ?? (string?)c["record"],
                        (string?)result["reason"]?["code"] ?? "held", (string?)result["reason"]?["message"] ?? "", Now());
                }
                if (record is not null && result["version"] is JsonValue v && v.TryGetValue<long>(out var version))
                    Exec(tx, "UPDATE minnex_facts_copy SET version = @p0 WHERE hub = @p1 AND id = @p2 AND version < @p0", version, hub, record);
                var other = record is not null && record != (string?)c["record"];
                if (record is not null && (result["overridden"] is not null || (string?)result["status"] == "superseded" || result["repeatOf"] is not null || other)
                    && !readBack.Contains(record))
                    readBack.Add(record);
            }
            // In the same transaction as the outbox delete, so a read back that fails or never runs is done in a later round.
            var now = Now();
            foreach (var record in readBack)
                Exec(tx, "INSERT OR IGNORE INTO minnex_facts_read_back (hub, record, added_at) VALUES (@p0, @p1, @p2)", hub, record, now);
        });
        return readBack;
    }

    /// <summary>The records that wait to be read back once (user-records.md, Reading back), oldest first.</summary>
    public IReadOnlyList<string> ReadBacks(string hub) =>
        Query(null, "SELECT record FROM minnex_facts_read_back WHERE hub = @p0 ORDER BY added_at, record", hub).Select(r => r.S("record")!).ToList();

    /// <summary>
    /// A record was read back: the record (null when the hub no longer has it) goes into the local copy and the record
    /// leaves the read-back table, in one transaction. Returns whether the local copy took it.
    /// </summary>
    public bool ReadBackDone(string hub, string id, JsonObject? record) => InTransaction(null, tx =>
    {
        var applied = false;
        if (record is not null)
        {
            var change = new JsonObject { ["op"] = "upsert", ["id"] = (string?)record["id"], ["kind"] = (string?)record["kind"], ["version"] = record["version"]?.DeepClone(), ["record"] = record.DeepClone() };
            applied = ApplyChange(hub, change, tx);
        }
        Exec(tx, "DELETE FROM minnex_facts_read_back WHERE hub = @p0 AND record = @p1", hub, id);
        return applied;
    });

    /// <summary>The marks that a stored correction decides clear: a later correction of the same field or the same record.</summary>
    void ClearMarks(DbTransaction tx, string hub, JsonObject c, string? localId)
    {
        var created = Corrections.CreatedMs((string)c["createdAt"]!);
        var op = (string?)c["op"];
        var targets = Corrections.TargetsOf(c, localId).Select(t => t with { Record = CurrentId(hub, t.Record, tx) }).ToList();
        if (targets.Count == 0) return;
        bool Decides(JsonObject other, string? otherLocal, string? code)
        {
            if (Corrections.CreatedMs((string)other["createdAt"]!) > created) return false;
            if (code == "record-rejected")
                return op is "reject" or "restore" && targets.Any(t => t.Record == CurrentId(hub, (string?)other["record"] ?? "", tx));
            if (code == "record-removed") return false; // clears when the feed gives the record again
            return Corrections.TargetsOf(other, otherLocal).Any(o => targets.Any(t =>
                t.Record == CurrentId(hub, o.Record, tx) &&
                (op is "reject" or "restore" or "merge" || t.Fields is null || o.Fields is null || o.Fields.Any(f => t.Fields.Contains(f)))));
        }
        foreach (var h in Query(tx, "SELECT id, correction, code FROM minnex_facts_held WHERE hub = @p0", hub))
            if (h.S("id") != (string?)c["id"] && Decides(Obj(h.S("correction")), null, h.S("code")))
                Exec(tx, "DELETE FROM minnex_facts_held WHERE id = @p0", h.S("id"));
        foreach (var row in Rows(tx, hub))
            if (row.Refused is not null && !row.MarkCleared && Decides(Obj(row.Correction), row.LocalId, null))
                Exec(tx, "UPDATE minnex_facts_outbox SET mark_cleared = 1 WHERE seq = @p0", row.Seq);
    }

    // ------------------------------------------------------------ the feed and the local copy

    /// <summary>The cursor of the last change that the app applied.</summary>
    public string? Cursor(string hub) => One(null, "SELECT cursor FROM minnex_facts_cursor WHERE hub = @p0", hub)?.S("cursor");

    /// <summary>Applies changes of the feed and stores the cursor of the last one, in one transaction.</summary>
    public int ApplyChanges(string hub, JsonArray changes)
    {
        if (changes.Count == 0) return 0;
        return InTransaction(null, tx =>
        {
            var applied = 0;
            foreach (var change in changes.OfType<JsonObject>())
                if (ApplyChange(hub, change, tx)) applied++;
            Exec(tx, "INSERT INTO minnex_facts_cursor (hub, cursor, updated_at) VALUES (@p0, @p1, @p2) ON CONFLICT (hub) DO UPDATE SET cursor = excluded.cursor, updated_at = excluded.updated_at",
                hub, (string)changes[^1]!["cursor"]!, Now());
            return applied;
        });
    }

    sealed record CopyRow(string Hub, string Id, string Kind, long Version, string State, bool Removed, string? MergedInto, string Record);

    CopyRow? Copy(DbTransaction? tx, string hub, string id) =>
        One(tx, "SELECT * FROM minnex_facts_copy WHERE hub = @p0 AND id = @p1", hub, id) is { } r
            ? new CopyRow(r.S("hub")!, r.S("id")!, r.S("kind")!, r.L("version"), r.S("state")!, r.L("removed") == 1, r.S("merged_into"), r.S("record")!)
            : null;

    /// <summary>
    /// Applies one change (op, id, kind, version, record, mergedInto) to the local copy: when its version is equal to or
    /// higher than the local version, to every field that is not protected. A protected field keeps its local value, so
    /// the screen never jumps back to an older value. Returns false when the change is older than the local copy.
    /// </summary>
    public bool ApplyChange(string hub, JsonObject change, DbTransaction? transaction = null) => InTransaction(transaction, tx =>
    {
        var id = (string)change["id"]!;
        var version = (long)change["version"]!;
        var local = Copy(tx, hub, id);
        if (local is not null && version < local.Version) return false;
        var op = (string?)change["op"];
        if (op == "upsert") Exec(tx, "DELETE FROM minnex_facts_held WHERE hub = @p0 AND record = @p1 AND code = 'record-removed'", hub, id);
        if (op == "remove")
        {
            if (local is not null)
                Exec(tx, "UPDATE minnex_facts_copy SET version = @p0, removed = 1, merged_into = @p1, updated_at = @p2 WHERE hub = @p3 AND id = @p4",
                    version, (string?)change["mergedInto"], Now(), hub, id);
            return true;
        }
        var incoming = (JsonObject)change["record"]!.DeepClone();
        var guarded = ProtectedFields(hub, id, tx);
        if (local is not null && guarded.Count > 0)
        {
            var mine = Obj(local.Record);
            var fields = incoming["fields"] as JsonObject ?? [];
            var mineFields = mine["fields"] as JsonObject ?? [];
            if (guarded.Contains("*"))
            {
                incoming["fields"] = mineFields.DeepClone();
                incoming["state"] = mine["state"]?.DeepClone();
            }
            else
            {
                foreach (var f in guarded)
                {
                    if (f == "state") incoming["state"] = mine["state"]?.DeepClone();
                    else if (mineFields.ContainsKey(f)) fields[f] = mineFields[f]?.DeepClone();
                    else fields.Remove(f);
                }
            }
        }
        Exec(tx, """
            INSERT INTO minnex_facts_copy (hub, id, kind, version, state, removed, merged_into, record, updated_at) VALUES (@p0, @p1, @p2, @p3, @p4, 0, @p5, @p6, @p7)
            ON CONFLICT (hub, id) DO UPDATE SET kind = excluded.kind, version = excluded.version, state = excluded.state, removed = 0,
              merged_into = excluded.merged_into, record = excluded.record, updated_at = excluded.updated_at
            """, hub, id, (string)change["kind"]!, version, (string?)incoming["state"] ?? "active", (string?)incoming["mergedInto"], incoming.ToJsonString(), Now());
        return true;
    });

    /// <summary>
    /// The protected fields of a record: those of the corrections in the outbox and of the corrections with a mark (held,
    /// or refused and not cleared). "*" protects the whole record, "state" the state.
    /// </summary>
    public IReadOnlySet<string> ProtectedFields(string hub, string id, DbTransaction? transaction = null)
    {
        var output = new HashSet<string>(StringComparer.Ordinal);
        void Add(JsonObject c, string? localId)
        {
            foreach (var t in Corrections.TargetsOf(c, localId))
            {
                if (CurrentId(hub, t.Record, transaction) != id) continue;
                if (t.Fields is null) output.Add("*");
                else output.UnionWith(t.Fields);
            }
        }
        foreach (var row in Rows(transaction, hub))
            if (!(row.Refused is not null && row.MarkCleared)) Add(Obj(row.Correction), row.LocalId);
        foreach (var h in Query(transaction, "SELECT correction FROM minnex_facts_held WHERE hub = @p0", hub)) Add(Obj(h.S("correction")), null);
        return output;
    }

    /// <summary>One record of the local copy, by the hub's id or by the local id of a create.</summary>
    public LocalRecord? Record(string hub, string id)
    {
        var row = Copy(null, hub, CurrentId(hub, id));
        return row is null ? null : Local(row);
    }

    /// <summary>The records of the local copy, without removed ones unless asked.</summary>
    public IReadOnlyList<LocalRecord> Records(string hub, string? kind = null, bool includeRemoved = false) =>
        Query(null, "SELECT * FROM minnex_facts_copy WHERE hub = @p0 AND (@p1 IS NULL OR kind = @p1) ORDER BY kind, id", hub, kind)
            .Select(r => new CopyRow(r.S("hub")!, r.S("id")!, r.S("kind")!, r.L("version"), r.S("state")!, r.L("removed") == 1, r.S("merged_into"), r.S("record")!))
            .Where(r => includeRemoved || !r.Removed)
            .Select(Local)
            .ToList();

    static LocalRecord Local(CopyRow r) => new(r.Hub, r.Id, r.Kind, r.Version, r.State, r.Removed, r.MergedInto, Obj(r.Record));

    /// <summary>The person's edit in the local copy, at once, so the screen shows it as saved.</summary>
    void ApplyEdit(DbTransaction tx, string hub, JsonObject c, string? localId)
    {
        var now = Now();
        var op = (string?)c["op"];
        if (op == "create")
        {
            var fields = (JsonObject)c["fields"]!.DeepClone();
            var record = new JsonObject
            {
                ["id"] = localId,
                ["kind"] = (string?)c["kind"],
                ["version"] = 0,
                ["state"] = "active",
                ["origin"] = "user",
                ["confidence"] = 1,
                ["review"] = false,
                ["fields"] = fields,
                ["provenance"] = new JsonObject(),
                ["alternatives"] = new JsonObject(),
                ["corrected"] = new JsonArray(fields.Select(e => (JsonNode?)JsonValue.Create(e.Key)).ToArray()),
                ["claims"] = new JsonArray(),
                ["sources"] = c["sources"]?.DeepClone() ?? new JsonArray(),
                ["createdAt"] = (string?)c["createdAt"],
                ["updatedAt"] = (string?)c["createdAt"],
            };
            Exec(tx, "INSERT INTO minnex_facts_copy (hub, id, kind, version, state, record, updated_at) VALUES (@p0, @p1, @p2, 0, 'active', @p3, @p4)",
                hub, localId, (string?)c["kind"], record.ToJsonString(), now);
            return;
        }
        void Update(string id, Action<JsonObject> change, (bool Removed, string? MergedInto)? merged = null)
        {
            var row = Copy(tx, hub, CurrentId(hub, id, tx));
            if (row is null) return;
            var r = Obj(row.Record);
            change(r);
            Exec(tx, "UPDATE minnex_facts_copy SET record = @p0, state = @p1, removed = @p2, merged_into = @p3, updated_at = @p4 WHERE hub = @p5 AND id = @p6",
                r.ToJsonString(), (string?)r["state"] ?? row.State, (merged?.Removed ?? row.Removed) ? 1 : 0, merged is { } m ? m.MergedInto : row.MergedInto, now, hub, row.Id);
        }
        switch (op)
        {
            case "set":
                Update((string)c["record"]!, r =>
                {
                    if (r["fields"] is not JsonObject fields) r["fields"] = fields = [];
                    var corrected = (r["corrected"] as JsonArray)?.Select(x => (string?)x).Where(x => x is not null).Select(x => x!).ToList() ?? [];
                    foreach (var (k, v) in (JsonObject)c["fields"]!)
                    {
                        fields[k] = IsListEdit(v) ? EditList(fields[k], (JsonObject)v!) : v?.DeepClone();
                        if (!corrected.Contains(k)) corrected.Add(k);
                    }
                    r["corrected"] = new JsonArray(corrected.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
                });
                break;
            case "clear":
                // The inferred value is not known here; the field keeps its value until the hub's record comes back.
                Update((string)c["record"]!, r =>
                {
                    var names = (c["names"] as JsonArray)?.Select(x => (string?)x).ToHashSet() ?? [];
                    var corrected = (r["corrected"] as JsonArray)?.Select(x => (string?)x).Where(x => x is not null && !names.Contains(x)).ToList() ?? [];
                    r["corrected"] = new JsonArray(corrected.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
                });
                break;
            case "reject":
                Update((string)c["record"]!, r => r["state"] = "rejected");
                break;
            case "restore":
                Update((string)c["record"]!, r => r["state"] = "active");
                break;
            case "merge":
            {
                var ids = ((JsonArray)c["records"]!).Select(x => CurrentId(hub, (string)x!, tx)).ToList();
                foreach (var id in ids.Skip(1)) Update(id, _ => { }, (true, ids[0]));
                break;
            }
            case "unmerge":
                Update((string)c["record"]!, r => r.Remove("mergedInto"), (false, null));
                break;
        }
    }

    void RenameCopy(DbTransaction tx, string hub, string localId, string record)
    {
        var row = Copy(tx, hub, localId);
        if (row is null) return;
        if (Copy(tx, hub, record) is not null)
        {
            // The hub's record arrived first (the feed, or a create that repeats an earlier one): keep it.
            Exec(tx, "DELETE FROM minnex_facts_copy WHERE hub = @p0 AND id = @p1", hub, localId);
            return;
        }
        var r = Obj(row.Record);
        r["id"] = record;
        Exec(tx, "UPDATE minnex_facts_copy SET id = @p0, record = @p1 WHERE hub = @p2 AND id = @p3", record, r.ToJsonString(), hub, localId);
    }

    static bool IsListEdit(JsonNode? v) =>
        v is JsonObject o && o.Count > 0 && o.All(e => e.Key is "add" or "remove");

    /// <summary>A list edit over the local list: removed elements go, added ones join when they are not there.</summary>
    static JsonArray EditList(JsonNode? current, JsonObject edit)
    {
        string Key(JsonNode? v) => v?.ToJsonString() ?? "null";
        var removed = (edit["remove"] as JsonArray)?.Select(Key).ToHashSet() ?? [];
        var output = (current as JsonArray)?.Where(v => !removed.Contains(Key(v))).Select(v => v?.DeepClone()).ToList() ?? [];
        foreach (var v in edit["add"] as JsonArray ?? [])
            if (!output.Any(x => Key(x) == Key(v))) output.Add(v?.DeepClone());
        return new JsonArray(output.ToArray());
    }
}
