# Minnex.Node.Client

The .NET client of Minnex Node (MIT). The package id is `Tjalve.Minnex.Node.Client`.

- `NodeApi`: every operation of the Node contract (`openapi/node.v1.yaml` in minnex.core) as a method, over the named pipe or Unix socket that the app record `node.json` names. The models and operations in `Generated/NodeApi.g.cs` are generated from the contract; do not edit them.
- `NodeApi.EnsureNodeAsync()`: the service launcher. It reads the app record, checks the process and `GET /health`, starts the newest installed copy when none runs (at most 10 s), and lets a newer copy take over while the older one drains (`POST /v1/drain`). The start is detached: on Windows through the shell, on macOS and Linux with `posix_spawn` in a new session, so the service leaves the caller's process group and terminal (Ctrl+C or a closed terminal does not stop it), its standard streams are `/dev/null`, and a copy that stops at its start is reported at once with its exit code.
- `AppLauncher.EnsureAppAsync("contacts")`: starts a headless Minnex tool on demand over its stdio MCP server and lists or calls its tools.

```csharp
using Minnex.Node.Client;

using var node = await NodeApi.EnsureNodeAsync();
var status = await node.GetStatusAsync();

await using var contacts = await AppLauncher.EnsureAppAsync("contacts");
var tools = await contacts.ListToolsAsync();
var people = await contacts.CallAsync("contacts.people.list", new() { ["q"] = "anna" });
```

The service launcher reads installed copies from the services folder: `<services>/<app>/service.json` (`minnex.service/1`). See "Service launcher" in minnex.core `contracts/surfaces.md`.

## Generate

The generator is in minnex.core, beside the contract:

```sh
node <minnex.core>/packages/node-client/scripts/generate.mjs --csharp src/Minnex.Node.Client/Generated/NodeApi.g.cs
```

The tests read the contract fixtures from `tests/Minnex.Node.Client.Tests/Fixtures/node/` (copied from minnex.core `contracts/fixtures/node/`) and write each one back without loss.
