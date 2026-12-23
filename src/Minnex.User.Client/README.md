# Minnex.User.Client

The .NET client of the two facts hubs (MIT): Minnex.User, for facts about the owner, and the facts API of Minnex.Contacts, for facts about other people. The package id is `Tjalve.Minnex.User.Client`. It carries the sync, so apps do not each build it: what a person enters is saved in the app's own database at once and reaches the hub in the background.

- `UserApi` and `ContactsApi`: every operation of `openapi/user.v1.yaml` and `openapi/contacts.v1.yaml` (minnex.core) as a method, over the loopback URL and token of the app record. The models (`UserRecord`, `UserTripFields`, `ContactsCorrection`, and the rest) and the operations in `Generated/` are generated from the contracts; do not edit them.
- `UserApi.EnsureUserAsync()` (and `ContactsApi.EnsureContactsAsync()`): reads the app record, checks the process and `GET /health`, and starts the newest installed copy detached when none runs, waiting at most 10 s (the service launcher of `Minnex.Node.Client`). The client finds the hub again when it stopped or moved.
- `FactsSync`: the outbox, the background sync, and the local copy, on the app's own ADO.NET connection to its SQLite database. The package adds no SQLite provider; the app's own (for example Microsoft.Data.Sqlite) is used.

```csharp
using Minnex.User.Client;
using Microsoft.Data.Sqlite;

using var db = new SqliteConnection("Data Source=photos.db");
db.Open();
// The sync keeps its own connection to the same database, so its background loop never shares the app's connection.
await using var sync = new FactsSync(() => new SqliteConnection("Data Source=photos.db"), new FactsSyncOptions { App = "photos", AppVersion = "1.4.0", Hubs = [Hubs.User, Hubs.Contacts] });
sync.Start();

// The person renames a trip: the app's own row and the correction commit together.
using (var tx = db.BeginTransaction())
{
    // ... UPDATE photo_trips ... with tx
    sync.Save(Hubs.User, new JsonObject { ["op"] = "set", ["record"] = tripId, ["fields"] = new JsonObject { ["title"] = title } }, tx);
    tx.Commit();
}
sync.Wake();   // after the app's commit: the background sync could not see the correction before it

var local = sync.Record(Hubs.User, tripId);   // the person's value now, the hub's values for the rest
var status = sync.Status(Hubs.User);                 // waiting, held, refused, failures, last error, next try
```

The rules are those of minnex.core `contracts/facts.md` (The outbox, The change feed) and `contracts/user-records.md` (Reading back, Held corrections), the same as `@tjalve/minnex-user-client`, with the same tables in the app's database (`minnex_facts_outbox`, `minnex_facts_held`, `minnex_facts_local_id`, `minnex_facts_cursor`, `minnex_facts_copy`, and `minnex_facts_read_back`, which keeps a record to read back until the read is applied). The client records its migrations (scope `minnex-user-client`) in its own table `minnex_facts_migrations`, so it never touches the app's migration table, such as the `schema_migrations` of the Photos library database.

## Generate

The generator is in minnex.core, beside the contracts:

```sh
node <minnex.core>/packages/user-client/scripts/generate.mjs --csharp src/Minnex.User.Client/Generated
```

The tests read the contract fixtures from `tests/Minnex.User.Client.Tests/Fixtures/` (copied from minnex.core `contracts/fixtures/user/` and `contracts/fixtures/contacts/`) and write each one back: the same values, and the same bytes in the one fixture layout. `tools/UserOutboxProof` is a small app on this client for the proof run of minnex.core `packages/user-client/proof/proof.sh`; `user-outbox-proof fixtures <minnex.core>/contracts/fixtures` does the round trip on the contract's own files.
