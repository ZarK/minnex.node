# Tjalve.Minnex.Storage

Where Minnex apps keep their files, how they list a folder without downloading anything, and how they find and call
each other. A .NET implementation of three minnex.core contracts, for the .NET parts of Minnex (Minnex Node, the Photos
engine):

- **Storage** (`contracts/storage.md`): the folders of each app (`MinnexStorage.Paths`, `CurrentPaths`), the
  precedence of flag, `MINNEX_<APP>_HOME`, `MINNEX_HOME` and `locations.json`, the kind of place a
  folder is in (`DescribeLocation`: sync client, network share, removable drive, MSIX), the location warnings with a
  size estimate, the missing-data-folder rule (`OpenDataFolder`), one instance per app and data folder
  (`AcquireAppLock`), cache markers, Electron folders and `~/Minnex/README.txt`.
- **Folder scan** (`contracts/folder-scan.md`): `FolderLister.ListAsync` lists a folder breadth first without opening
  a file, finds online-only files (Windows attributes, macOS dataless flags, iCloud stubs) and never follows links;
  `FolderScanner.ScanAsync` compares the listing with a journal (unchanged, new, changed, moved, missing);
  `ImportPlanner.Plan` says what an import would download, by provider, and the confirmation text.
- **App records** (`contracts/surfaces.md`): `AppRecord.Read` reads `<apps>/<app>.json` (`minnex.app/1`);
  `MinnexAppDiscovery.DiscoverAsync` applies the reader rules; `MinnexAppDiscovery.ConnectAsync` gives a small client
  that calls `/health`, capabilities and `POST /api/v1/<id>` over HTTP with the Bearer token, or over Minnex Node's
  named pipe or Unix socket.

It passes the contract fixtures of minnex.core at a pinned commit. It has no package dependencies and no native code
of its own: it calls the OS through P/Invoke (kernel32 on Windows, libc on Linux and macOS).

```csharp
using Tjalve.Minnex.Storage;
using Tjalve.Minnex.Storage.Surfaces;

var paths = MinnexStorage.CurrentPaths("photos");
using var node = await MinnexAppDiscovery.ConnectAsync("node");
var health = await node.HealthAsync(); // { "status": "ok", "app": "node", "version": "..." }
```

MIT license.

## Where it differs from the reference implementation

The reference implementation is the TypeScript of `@tjalve/minnex-storage`, `@tjalve/minnex-folders` and
`@tjalve/minnex-surfaces`. Both pass the same fixtures; these are the differences that the fixtures do not cover:

- **Windows listing.** It calls `GetFileInformationByHandleEx` itself instead of through a Windows PowerShell helper.
  The calls, ids and attributes are the same.
- **macOS listing.** The file flags come with the `stat` call, so a dataless file is found without running
  `/usr/bin/stat`.
- **POSIX names that are not UTF-8.** .NET gives such a name with U+FFFD. A name with U+FFFD that cannot be found on
  the disk counts as not valid Unicode (`name-not-unicode`).
- **Upper case of name keys.** `ToUpperInvariant` maps one character to one character; JavaScript's `toUpperCase`
  maps `ß` to `SS`. Keys are not stored, so journals stay compatible, but two names that differ only in `ß` and `SS`
  collide in the reference implementation and not here.
- **App discovery.** As in the reference implementation, a record with a socket (Minnex Node) is checked by its process;
  `MinnexAppClient.HealthAsync` calls its `/health`.
