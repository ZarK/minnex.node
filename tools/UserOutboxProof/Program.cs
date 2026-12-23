// A small app on Minnex.User.Client, for the proof run: it keeps its own table of edits and the client's outbox and
// local copy in one SQLite database, and syncs with the real Minnex.User. It uses the folders of this user, or those that
// the environment names (LOCALAPPDATA, MINNEX_HOME, MINNEX_APPS_DIR, MINNEX_SERVICES_DIR).
//
//   user-outbox-proof --db <file> --app <id> [--no-start] <command>
//     pull                          read the change feed into the local copy (no send)
//     sync                          send the outbox, then read the feed
//     set <record> <field> <json>   save an edit (the app's table and the outbox in one transaction), then try to send
//     save <correction json>        save any correction (create, set, clear, merge, ...) the same way, then try to send;
//                                   it prints the local id of a create
//     show <record>                 the local copy of a record, with its protected fields
//     list                          the records of the local copy
//     outbox                        the corrections that wait, with the mark of a refused one
//     held                          the held marks
//     edits                         the app's own log of edits: id, createdAt, op, record, field, value, and whether
//                                   the edit waits in the outbox with a refused mark
//   --expect <name=value,...>: the sync report must have these values (delivered=2,waiting=0); otherwise exit code 4.
//   user-outbox-proof fixtures <minnex.core contracts/fixtures>
//                                 reads every user and contacts fixture into its generated type and writes it back
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Minnex.User.Client;
using Minnex.Node.Tools.UserOutboxProof;
using Microsoft.Data.Sqlite;

var argv = args.ToList();
string? Flag(string name)
{
    var i = argv.IndexOf(name);
    if (i < 0 || i + 1 >= argv.Count) return null;
    var v = argv[i + 1];
    argv.RemoveRange(i, 2);
    return v;
}
bool Has(string name) => argv.Remove(name);

if (argv.FirstOrDefault() == "fixtures") return Fixtures.Run(argv[1]);

var file = Flag("--db");
var app = Flag("--app") ?? "proofcs";
var noStart = Has("--no-start");
var expect = Flag("--expect");
var exitCode = 0;
if (file is null || argv.Count == 0)
{
    Console.Error.WriteLine("Usage: user-outbox-proof --db <file> --app <id> [--no-start] <pull|sync|set|save|show|list|outbox|held|edits> ...");
    return 2;
}
var command = argv[0];
var rest = argv.Skip(1).ToList();

var connectionString = new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString();
using var db = new SqliteConnection(connectionString);
db.Open();
Exec("PRAGMA journal_mode = WAL");
Exec("CREATE TABLE IF NOT EXISTS proof_edits (id TEXT PRIMARY KEY, created_at TEXT NOT NULL, op TEXT NOT NULL, record TEXT NOT NULL, field TEXT NOT NULL, value TEXT NOT NULL)");

await using var sync = new FactsSync(() => new SqliteConnection(connectionString), new FactsSyncOptions
{
    App = app,
    AppVersion = "0.1.0",
    Connect = async (hub, ct) =>
    {
        var client = await UserApi.EnsureUserAsync(new EnsureHubOptions { Start = !noStart }, ct);
        var l = client.Launch!;
        Console.WriteLine($"  EnsureUserAsync: {l.Action}, Minnex User {l.Record.Version}, process {l.Record.Running!.Pid}, {l.Record.Running.Url}");
        return client;
    },
});

void Print(SyncReport r)
{
    Console.WriteLine(
        $"  {r.Hub}: delivered {r.Delivered}, repeats {r.Repeats}, held {r.Held}, refused {r.Refused}, read back {r.ReadBack}, feed changes applied {r.Applied}, waiting {r.Waiting}" +
        (r.Error is null ? "" : $", not reached: {r.Error}"));
    if (expect is null) return;
    var values = new Dictionary<string, int>
    {
        ["delivered"] = r.Delivered, ["repeats"] = r.Repeats, ["held"] = r.Held, ["refused"] = r.Refused,
        ["readBack"] = r.ReadBack, ["applied"] = r.Applied, ["waiting"] = r.Waiting,
    };
    var wrong = expect.Split(',').Select(p => p.Split('=')).Where(p => !values.TryGetValue(p[0], out var v) || v.ToString(System.Globalization.CultureInfo.InvariantCulture) != p[1])
        .Select(p => $"{p[0]} {(values.TryGetValue(p[0], out var v) ? v.ToString(System.Globalization.CultureInfo.InvariantCulture) : "unknown")}, expected {p[1]}").ToList();
    Console.WriteLine(wrong.Count > 0 ? $"  EXPECTATION FAILED: {string.Join("; ", wrong)}" : $"  as expected: {expect}");
    if (wrong.Count > 0) exitCode = 4;
}
var jsonOptions = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
string Brief(LocalRecord r)
{
    var o = new JsonObject { ["id"] = r.Id, ["version"] = r.Version, ["state"] = r.State };
    if (r.Removed) { o["removed"] = true; o["mergedInto"] = r.MergedInto; }
    if (r.Kind == "trip")
    {
        o["title"] = r.Record["fields"]?["title"]?.DeepClone();
        o["countries"] = r.Record["fields"]?["countries"]?.DeepClone();
    }
    else o["fields"] = r.Record["fields"]?.DeepClone();
    return o.ToJsonString(jsonOptions);
}

switch (command)
{
    case "pull":
        Print(await sync.PullAsync(Hubs.User));
        break;
    case "sync":
        foreach (var r in await sync.SyncOnceAsync()) Print(r);
        break;
    case "set":
    {
        var (record, field, json) = (rest[0], rest[1], rest[2]);
        SavedCorrection saved;
        // The app's own edit and the correction in one transaction (decision 44).
        using (var tx = db.BeginTransaction())
        {
            saved = sync.Save(Hubs.User, new JsonObject { ["op"] = "set", ["record"] = record, ["fields"] = new JsonObject { [field] = JsonNode.Parse(json) } }, tx);
            Exec("INSERT INTO proof_edits (id, created_at, op, record, field, value) VALUES ($id, $at, 'set', $record, $field, $value)", tx,
                ("$id", (string)saved.Correction["id"]!), ("$at", (string)saved.Correction["createdAt"]!), ("$record", record), ("$field", field), ("$value", json));
            tx.Commit();
        }
        Console.WriteLine($"  saved {saved.Correction["id"]} at {saved.Correction["createdAt"]}: {record} {field} = {json}");
        Print(await sync.SendAsync(Hubs.User));
        break;
    }
    case "save":
    {
        var input = JsonNode.Parse(rest[0])!.AsObject();
        SavedCorrection saved;
        using (var tx = db.BeginTransaction())
        {
            saved = sync.Save(Hubs.User, input, tx);
            var c = saved.Correction;
            var record = (string?)c["record"] ?? saved.LocalId ?? string.Join("+", (c["records"] as JsonArray ?? []).Select(x => (string?)x));
            var field = c["fields"] is JsonObject f && f.Count > 0 ? string.Join(",", f.Select(e => e.Key))
                : c["names"] is JsonArray n && n.Count > 0 ? string.Join(",", n.Select(x => (string?)x)) : "*";
            Exec("INSERT INTO proof_edits (id, created_at, op, record, field, value) VALUES ($id, $at, $op, $record, $field, $value)", tx,
                ("$id", (string)c["id"]!), ("$at", (string)c["createdAt"]!), ("$op", (string)c["op"]!), ("$record", record), ("$field", field), ("$value", c.ToJsonString()));
            tx.Commit();
        }
        // What an app calls after its commit; the background sync does not run in this small app.
        sync.Wake();
        var sc = saved.Correction;
        var target = (string?)sc["record"] ?? string.Join(" + ", (sc["records"] as JsonArray ?? []).Select(x => (string?)x));
        Console.WriteLine($"  saved {sc["id"]} at {sc["createdAt"]}: {sc["op"]} {target}" + (saved.LocalId is null ? "" : $" local id {saved.LocalId}"));
        Print(await sync.SendAsync(Hubs.User));
        break;
    }
    case "held":
    {
        var held = sync.Held(Hubs.User);
        foreach (var h in held) Console.WriteLine($"  {h.Correction["id"]} {h.Correction["op"]} {h.Record} held: {h.Code}: {h.Message}");
        Console.WriteLine($"  {held.Count} held");
        break;
    }
    case "show":
    {
        var r = sync.Record(Hubs.User, rest[0])!;
        Console.WriteLine($"{Brief(r)} protected: [{string.Join(", ", sync.ProtectedFields(Hubs.User, r.Id))}]");
        break;
    }
    case "list":
        foreach (var r in sync.Records(Hubs.User)) Console.WriteLine($"  {Brief(r)}");
        break;
    case "outbox":
    {
        var items = sync.Outbox(Hubs.User);
        foreach (var i in items)
            Console.WriteLine($"  {i.Correction["id"]} {i.Correction["createdAt"]} {i.Correction["op"]} {i.Correction["record"]} {i.Correction["fields"]?.ToJsonString()} attempts {i.Attempts}" +
                (i.Refused is { } m ? $", refused by User (app version {m.AppVersion}): {m.Code}: {m.Message}" : ""));
        Console.WriteLine($"  {items.Count} waiting");
        break;
    }
    case "edits":
    {
        var list = new JsonArray();
        var refused = sync.Outbox(Hubs.User).Where(i => i.Refused is not null).Select(i => (string?)i.Correction["id"]).ToHashSet();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id, created_at, op, record, field, value FROM proof_edits ORDER BY created_at";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(new JsonObject
            {
                ["id"] = reader.GetString(0), ["createdAt"] = reader.GetString(1), ["op"] = reader.GetString(2), ["record"] = reader.GetString(3),
                ["field"] = reader.GetString(4), ["value"] = reader.GetString(5), ["refused"] = refused.Contains(reader.GetString(0)),
            });
        Console.WriteLine(list.ToJsonString());
        break;
    }
    default:
        Console.Error.WriteLine($"Unknown command {command}.");
        return 2;
}
return exitCode;

void Exec(string sql, SqliteTransaction? tx = null, params (string Name, object Value)[] values)
{
    using var cmd = db.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = sql;
    foreach (var (name, value) in values) cmd.Parameters.AddWithValue(name, value);
    cmd.ExecuteNonQuery();
}
