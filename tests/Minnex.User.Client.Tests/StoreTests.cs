using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Minnex.User.Client.Tests;

/// <summary>The outbox, the marks, and the local copy on a real SQLite database, with hub answers in the shape of the contract.</summary>
public sealed class StoreTests : IDisposable
{
    const string Trip = "trip_0123456789abcdef0123456789abcdef";
    readonly SqliteConnection _db;
    readonly FactsStore _store;

    public StoreTests()
    {
        _db = new SqliteConnection("Data Source=:memory:");
        _db.Open();
        _store = new FactsStore(_db, "photos");
        _store.Install();
    }

    public void Dispose() => _db.Dispose();

    static JsonObject TripRecord(long version, string title, params string[] countries) => new()
    {
        ["id"] = Trip, ["kind"] = "trip", ["version"] = version, ["state"] = "active", ["origin"] = "inferred", ["confidence"] = 0.9, ["review"] = false,
        ["fields"] = new JsonObject { ["title"] = title, ["firstDay"] = "2025-05-01", ["lastDay"] = "2025-05-06", ["countries"] = new JsonArray(countries.Select(c => (JsonNode?)c).ToArray()) },
        ["provenance"] = new JsonObject(), ["alternatives"] = new JsonObject(), ["corrected"] = new JsonArray(), ["claims"] = new JsonArray(), ["sources"] = new JsonArray(),
        ["createdAt"] = "2026-10-25T10:00:00Z", ["updatedAt"] = "2026-10-25T10:00:00Z",
    };

    static JsonObject Upsert(JsonObject record, string cursor) => new()
    {
        ["cursor"] = cursor, ["op"] = "upsert", ["id"] = (string?)record["id"], ["kind"] = (string?)record["kind"], ["version"] = record["version"]?.DeepClone(),
        ["at"] = "2026-10-25T10:00:00Z", ["record"] = record,
    };

    static JsonArray Results(params JsonObject[] results) => new(results.Select(r => (JsonNode?)r).ToArray());

    static JsonObject Set(string record, string field, JsonNode value, string? createdAt = null)
    {
        var c = new JsonObject { ["op"] = "set", ["record"] = record, ["fields"] = new JsonObject { [field] = value } };
        if (createdAt is not null) c["createdAt"] = createdAt;
        return c;
    }

    long Scalar(string sql)
    {
        using var command = _db.CreateCommand();
        command.CommandText = sql;
        return (long)command.ExecuteScalar()!;
    }

    static void Exec(SqliteConnection db, string sql)
    {
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    [Fact]
    public void InstallsTheSameMigrationsAsTheTypeScriptClientOnce()
    {
        _store.Install();
        Assert.Equal(2L, Scalar("SELECT count(*) FROM minnex_facts_migrations WHERE scope = 'minnex-user-client'"));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM sqlite_master WHERE name = 'schema_migrations'"));
        foreach (var sql in new[] { FactsStore.Migration0001, FactsStore.Migration0002 })
        {
            Assert.StartsWith("\nCREATE TABLE minnex_facts_", sql.Replace("\r\n", "\n"));
            Assert.EndsWith(");\n", sql.Replace("\r\n", "\n"));
        }
    }

    [Fact]
    public void InstallsBesideThePhotosMigrationTableWithoutTouchingIt()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        // The bootstrap of the Photos library database (minnex.photos, sidecar Program.cs).
        Exec(db, """
            CREATE TABLE IF NOT EXISTS schema_migrations (
              migration_id TEXT PRIMARY KEY,
              applied_at_utc TEXT NOT NULL DEFAULT (strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
              description TEXT NOT NULL
            );
            INSERT OR IGNORE INTO schema_migrations (migration_id, description) VALUES ('0001_bootstrap', 'Local library SQLite bootstrap metadata');
            """);
        var store = new FactsStore(db, "photos");
        store.Install();
        store.Install();
        // Photos goes on with its own table after the client installed its tables.
        Exec(db, "INSERT OR IGNORE INTO schema_migrations (migration_id, description) VALUES ('0002_next', 'Next')");
        using var command = db.CreateCommand();
        command.CommandText = "SELECT (SELECT count(*) FROM schema_migrations), (SELECT count(*) FROM minnex_facts_migrations)";
        using var reader = command.ExecuteReader();
        reader.Read();
        Assert.Equal(2L, reader.GetInt64(0));
        Assert.Equal(2L, reader.GetInt64(1));
        reader.Close();
        store.Save(Hubs.User, Set(Trip, "title", "Porto"));
        Assert.Single(store.Outbox(Hubs.User));
    }

    [Fact]
    public void InstallsBesideAMinnexSchemaTableWithoutAChecksum()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        // A database made by @minnex/schema 0.1: schema_migrations without checksum.
        Exec(db, """
            CREATE TABLE schema_migrations (scope TEXT NOT NULL, name TEXT NOT NULL, applied_at TEXT NOT NULL DEFAULT 'x', PRIMARY KEY (scope, name));
            INSERT INTO schema_migrations (scope, name) VALUES ('app', '0001_init.sql');
            """);
        var store = new FactsStore(db, "photos");
        store.Install();
        using (var command = db.CreateCommand())
        {
            command.CommandText = "SELECT count(*) FROM pragma_table_info('schema_migrations')";
            Assert.Equal(3L, (long)command.ExecuteScalar()!);
        }
        store.Save(Hubs.User, Set(Trip, "title", "Porto"));
        Assert.Single(store.Outbox(Hubs.User));
    }

    [Fact]
    public void SavesEveryCorrectionOfTheContactsFixtures()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "contacts");
        var corrections = Directory.GetFiles(folder, "corrections-*.request.json")
            .SelectMany(f => JsonNode.Parse(File.ReadAllText(f))!["corrections"]!.AsArray().Select(c => c!.AsObject()))
            .ToList();
        Assert.Equal(["create", "merge", "pin", "set", "unmerge"], corrections.Select(c => (string)c["op"]!).Distinct().Order());
        foreach (var c in corrections) _store.Save(Hubs.Contacts, (JsonObject)c.DeepClone());
        Assert.Equal(corrections.Count, _store.Outbox(Hubs.Contacts).Count);
        Assert.Throws<ArgumentException>(() => _store.Save(Hubs.Contacts, new JsonObject { ["op"] = "unmerge", ["person"] = "person_0123456789abcdef0123456789abcdef" }));
        Assert.Throws<ArgumentException>(() => _store.Save(Hubs.Contacts, new JsonObject { ["op"] = "pin", ["records"] = new JsonArray("person_0123456789abcdef0123456789abcdef") }));
    }

    [Fact]
    public void AnUnmergeShowsThePersonUnmergedAndProtectsIt()
    {
        const string a = "person_0123456789abcdef0123456789abcde1", b = "person_0123456789abcdef0123456789abcde2";
        static JsonObject Person(string id, long version, string? mergedInto)
        {
            var r = new JsonObject
            {
                ["id"] = id, ["kind"] = "person", ["version"] = version, ["state"] = "active", ["origin"] = "inferred", ["confidence"] = 1, ["review"] = false,
                ["fields"] = new JsonObject { ["name"] = "Jon Example", ["type"] = "person" }, ["provenance"] = new JsonObject(), ["alternatives"] = new JsonObject(),
                ["corrected"] = new JsonArray(), ["claims"] = new JsonArray(), ["sources"] = new JsonArray(), ["createdAt"] = "2026-10-25T10:00:00Z", ["updatedAt"] = "2026-10-25T10:00:00Z",
            };
            if (mergedInto is not null) r["mergedInto"] = mergedInto;
            return r;
        }
        _store.ApplyChanges(Hubs.Contacts, new JsonArray(Upsert(Person(a, 2, null), "c1"), Upsert(Person(b, 2, a), "c2")));
        Assert.Equal(a, _store.Record(Hubs.Contacts, b)!.MergedInto);
        _store.Save(Hubs.Contacts, new JsonObject { ["op"] = "unmerge", ["record"] = b });
        Assert.Null(_store.Record(Hubs.Contacts, b)!.MergedInto);
        Assert.Contains("*", _store.ProtectedFields(Hubs.Contacts, b));
        Assert.Empty(_store.ProtectedFields(Hubs.Contacts, a));
    }

    [Fact]
    public void KeepsARecordToReadBackUntilTheReadIsApplied()
    {
        _store.ApplyChanges(Hubs.User, new JsonArray(Upsert(TripRecord(1, "Lisbon", "PT"), "c1")));
        _store.Save(Hubs.User, Set(Trip, "title", "Mine (earlier)", "2026-10-25T10:00:01Z"));
        _store.ApplyChanges(Hubs.User, new JsonArray(Upsert(TripRecord(2, "Other app (later)", "PT"), "c2")));
        var batch = _store.NextBatch(Hubs.User, "1.0.0");
        var readBack = _store.Stored(Hubs.User, batch, Results(new JsonObject { ["id"] = (string?)batch[0].Correction["id"], ["status"] = "superseded", ["repeat"] = false, ["record"] = Trip, ["version"] = 2 }));
        Assert.Equal([Trip], readBack);
        // The read fails or the app quits here: the outbox is empty, and the record still waits to be read back.
        Assert.Empty(_store.Outbox(Hubs.User));
        Assert.Equal([Trip], _store.ReadBacks(Hubs.User));
        Assert.Equal("Mine (earlier)", (string?)_store.Record(Hubs.User, Trip)!.Record["fields"]!["title"]);
        // A later round reads it.
        Assert.True(_store.ReadBackDone(Hubs.User, Trip, TripRecord(2, "Other app (later)", "PT")));
        Assert.Empty(_store.ReadBacks(Hubs.User));
        Assert.Equal("Other app (later)", (string?)_store.Record(Hubs.User, Trip)!.Record["fields"]!["title"]);
    }

    [Fact]
    public void SavesTheAppsEditAndTheCorrectionInOneTransaction()
    {
        using (var create = _db.CreateCommand())
        {
            create.CommandText = "CREATE TABLE notes (text TEXT)";
            create.ExecuteNonQuery();
        }
        using (var tx = _db.BeginTransaction())
        {
            using var insert = _db.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO notes VALUES ('renamed the trip')";
            insert.ExecuteNonQuery();
            _store.Save(Hubs.User, Set(Trip, "title", "Porto"), tx);
            tx.Rollback();
        }
        Assert.Empty(_store.Outbox(Hubs.User));
        _store.Save(Hubs.User, Set(Trip, "title", "Porto"));
        var item = Assert.Single(_store.Outbox(Hubs.User));
        Assert.Matches("^cor_[0-9a-f]{32}$", (string)item.Correction["id"]!);
        Assert.Equal("photos", (string?)item.Correction["app"]);
    }

    [Fact]
    public void SendsInCreatedAtOrderAndLeavesTheOutboxOnlyWithAResult()
    {
        _store.Save(Hubs.User, Set(Trip, "title", "B", "2026-10-25T10:00:02Z"));
        _store.Save(Hubs.User, Set(Trip, "title", "A", "2026-10-25T10:00:01.500Z"));
        var batch = _store.NextBatch(Hubs.User, "1.0.0");
        Assert.Equal(["A", "B"], batch.Select(b => (string)b.Correction["fields"]!["title"]!));
        // Only the first one has a result (a lost answer for the second): the second stays.
        _store.Stored(Hubs.User, batch, Results(new JsonObject { ["id"] = (string?)batch[0].Correction["id"], ["status"] = "applied", ["repeat"] = false, ["record"] = Trip, ["version"] = 2 }));
        var left = Assert.Single(_store.Outbox(Hubs.User));
        Assert.Equal("B", (string)left.Correction["fields"]!["title"]!);
    }

    [Fact]
    public void KeepsAnEditThatWaitsWhenTheFeedBringsANewerVersion()
    {
        _store.ApplyChanges(Hubs.User, new JsonArray(Upsert(TripRecord(1, "Lisbon", "PT"), "c1")));
        _store.Save(Hubs.User, Set(Trip, "title", "Mine"));
        _store.ApplyChanges(Hubs.User, new JsonArray(Upsert(TripRecord(2, "Theirs", "PT", "ES"), "c2")));
        var local = _store.Record(Hubs.User, Trip)!;
        Assert.Equal("Mine", (string)local.Record["fields"]!["title"]!);
        Assert.Equal(2, local.Record["fields"]!["countries"]!.AsArray().Count);
        Assert.Equal(2, local.Version);
        Assert.Equal("c2", _store.Cursor(Hubs.User));
        // An older change never goes back.
        Assert.False(_store.ApplyChange(Hubs.User, Upsert(TripRecord(1, "Lisbon", "PT"), "c0")));
    }

    [Fact]
    public void GivesACreateItsRecordIdAndEndsTheBatchBeforeAnEditOfIt()
    {
        var created = _store.Save(Hubs.User, new JsonObject { ["op"] = "create", ["kind"] = "home", ["fields"] = new JsonObject { ["type"] = "home", ["town"] = "Bergen" } });
        _store.Save(Hubs.User, Set(created.LocalId!, "label", "The flat"));
        var batch = _store.NextBatch(Hubs.User, "1.0.0");
        Assert.Single(batch);
        const string home = "home_0123456789abcdef0123456789abcdef";
        var readBack = _store.Stored(Hubs.User, batch, Results(new JsonObject { ["id"] = (string?)batch[0].Correction["id"], ["status"] = "applied", ["repeat"] = false, ["record"] = home, ["version"] = 1 }));
        Assert.Equal([home], readBack);
        var next = Assert.Single(_store.NextBatch(Hubs.User, "1.0.0"));
        Assert.Equal(home, (string?)next.Correction["record"]);
        Assert.Equal("The flat", (string?)_store.Record(Hubs.User, created.LocalId!)!.Record["fields"]!["label"]);
    }

    [Fact]
    public void KeepsARefusedCorrectionUntilTheAppVersionChanges()
    {
        _store.Save(Hubs.User, Set(Trip, "nonsense", 1));
        var item = Assert.Single(_store.NextBatch(Hubs.User, "1.0.0"));
        _store.MarkRefused(item.Seq, "invalid_input", "fields.nonsense is not a field of a trip.", null, "1.0.0");
        Assert.Empty(_store.NextBatch(Hubs.User, "1.0.0"));
        Assert.Single(_store.NextBatch(Hubs.User, "1.0.1"));
        Assert.Contains("nonsense", _store.ProtectedFields(Hubs.User, Trip));
    }

    [Fact]
    public void ClearsAHeldMarkWithALaterCorrectionOfTheSameField()
    {
        _store.ApplyChanges(Hubs.User, new JsonArray(Upsert(TripRecord(1, "Lisbon", "PT"), "c1")));
        _store.Save(Hubs.User, new JsonObject { ["op"] = "clear", ["record"] = Trip, ["createdAt"] = "2026-10-25T10:00:01Z", ["names"] = new JsonArray("title") });
        var first = _store.NextBatch(Hubs.User, "1.0.0");
        _store.Stored(Hubs.User, first, Results(new JsonObject
        {
            ["id"] = (string?)first[0].Correction["id"], ["status"] = "held", ["repeat"] = false, ["record"] = Trip, ["version"] = 1,
            ["reason"] = new JsonObject { ["code"] = "required-field", ["message"] = "title is required." },
        }));
        Assert.Equal("required-field", Assert.Single(_store.Held(Hubs.User)).Code);
        Assert.Contains("title", _store.ProtectedFields(Hubs.User, Trip));
        _store.Save(Hubs.User, Set(Trip, "title", "Lisbon trip", "2026-10-25T10:00:02Z"));
        var second = _store.NextBatch(Hubs.User, "1.0.0");
        _store.Stored(Hubs.User, second, Results(new JsonObject { ["id"] = (string?)second[0].Correction["id"], ["status"] = "applied", ["repeat"] = false, ["record"] = Trip, ["version"] = 2 }));
        Assert.Empty(_store.Held(Hubs.User));
    }
}
