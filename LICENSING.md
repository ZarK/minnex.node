# Licensing

This repository holds code under two licenses.

| Part | License |
| --- | --- |
| Minnex Node, the service host (`src/Minnex.Node.Host`), the model runtime (`src/Minnex.Node.Runtime`, NuGet `Minnex.Node.Runtime`), their tests and the tools that are not listed below | GNU Affero General Public License v3.0 or later, in [LICENSE](LICENSE) |
| The library `Tjalve.Minnex.Storage` (`src/Minnex.Storage`), its tests in `tests/Minnex.Storage.Tests`, the sample in `samples/StorageProbe` and `tools/core-fixtures.mjs` | MIT, in [src/Minnex.Storage/LICENSE](src/Minnex.Storage/LICENSE) |
| The clients `Tjalve.Minnex.Node.Client` (`src/Minnex.Node.Client`) and `Tjalve.Minnex.User.Client` (`src/Minnex.User.Client`), their tests and `tools/UserOutboxProof` | MIT, in the `LICENSE` file of each client folder |

Minnex Node carries libvips (LGPL-3.0-or-later) as a separate native library beside the program, through the packages NetVips (MIT) and NetVips.Native. You may replace that library with your own build of the same interface. The installed copy holds the LGPL and GPL texts in `licenses/`, and the notices of libvips and the libraries in it.

Model packs are not part of this code. Each pack keeps the license of its publisher, which the person accepts before the download (`license` in each `minnex.pack/1` manifest).

Copyright (c) 2026 Tjalve Aarflot.
