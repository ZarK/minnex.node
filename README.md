# Minnex Node

Local compute, model runtime, and pack store shared by every [Minnex](https://minnex.app) app on your machine.

Minnex Node runs local AI inference (embeddings, tagging, OCR, face & pet recognition, speech, and age estimation), downloads SHA-256-verified model and map packs, manages GPU/CPU scheduling across apps, and can optionally pool compute with other machines you pair on your local network. It stores no user library data.

For end-user documentation and downloads, see [minnex.app/node](https://minnex.app/node/).

## Download & Install

Standalone installers for **macOS**, **Windows**, and **Linux** are available on [minnex.app/download/#minnex-node](https://minnex.app/download/#minnex-node) (recommended, with step-by-step setup guidance) and on [GitHub Releases](https://github.com/ZarK/minnex.node/releases/latest).

> [!NOTE]
> **Windows SmartScreen warning:** macOS installers are signed and notarized with Apple Developer ID, while the Windows beta `.exe` installer does not have a paid Windows code-signing certificate yet. Because of that, Windows Defender SmartScreen flags it as an *"Unknown publisher"* — click **More info → Run anyway** to install (see [minnex.app/download/#minnex-node](https://minnex.app/download/#minnex-node) for step-by-step screenshots). Every release is built in GitHub Actions with `SHA256SUMS.txt` and verifiable build provenance (`gh attestation verify <installer> -R ZarK/minnex.node`).

---

## Architecture & Transport

One Minnex Node instance runs per user account, coordinated by a lock file (`<state>/node.lock`) and advertised through the app record (`<apps>/node.json`, schema `minnex.app/1`).

| Surface | Transport & Protocol | Access & Security |
| --- | --- | --- |
| **Local IPC (macOS & Linux)** | **HTTP/1.1** over a per-start Unix domain socket (`node-<pid>-<8 hex>.sock`, mode `0600`) | Local user account only; falls back to `$TMPDIR/minnex-node` / `$XDG_RUNTIME_DIR/minnex-node` (`0700`) if the path exceeds OS socket limits |
| **Local IPC (Windows)** | **HTTP/1.1** over a per-start named pipe (`\\.\pipe\minnex-node-<32 hex>`) | Current account ACL only, Network SID (`S-1-5-2`) denied, `PIPE_REJECT_REMOTE_CLIENTS` enabled |
| **Local Dashboard** | **HTTP/1.1** on `127.0.0.1:0` (on-demand via `minnex-node open` or tray icon) | Loopback only |
| **Network Gateway (opt-in)** | **HTTPS (TLS 1.3)** on an unprivileged local port | Disabled by default; paired Bearer tokens + optional leaf certificate SHA-256 pinning (custom cert, Tailscale HTTPS, or machine-local CA) |
| **Development (`--dev-loopback`)** | **HTTP/1.1** on `127.0.0.1:0` + per-start Bearer token (`<state>/token`) | Development only; disabled in normal operation |

**Why HTTP/1.1 for local IPC?** Over a local Unix socket or Windows named pipe, there is no network hop and no TLS negotiation needed. HTTP/1.1 keeps keep-alive, Server-Sent Events (SSE), and WebSocket streaming simple across .NET, Node.js, and Electron without ALPN overhead. Network traffic between paired devices uses TLS 1.3 HTTPS.

Node ignores ambient ASP.NET listener configuration (`ASPNETCORE_URLS`, `Kestrel__Endpoints__*`), stops automatically after 10 minutes of idle time (configurable via `settings.json` or `--idle-timeout-seconds`), and supports zero-drop upgrades via `POST /v1/drain`.

---

## Core Capabilities

- **Native ONNX Runtime Engine** — Runs `embed.text`, `embed.image`, `image.tags`, `ocr`, `faces`, `audio.transcriptions`, `audio.speech`, and live voice sessions locally on GPU or CPU.
- **Resource Scheduler & GPU Leases** — Shares compute fairly across Minnex apps and jobs while keeping interactive calls responsive (`POST /v1/leases`, `POST /v1/run`, `POST /v1/jobs`, OpenAI-compatible `/v1/models`, `/v1/chat/completions`, `/v1/embeddings`, `/v1/audio/*`).
- **SHA-256 Verified Pack Store** — Downloads AI models, offline maps, and place data on demand from their upstream publishers with resumable `.part` downloads, exact byte/SHA-256 verification, and explicit license acceptance (`minnex-node packs list | install | accept | remove | location | move`).
- **Optional Compute Pool & Backends** — Connect an existing local OpenAI-compatible server or pair another machine running Minnex Node over LAN HTTPS. API keys are stored in the OS credential store (macOS Keychain, Windows Credential Manager, Linux Secret Service), never in `settings.json`.
- **System Tray & Local Dashboard** — Native lightweight tray/menu-bar icon (no Electron dependency) with pause controls, pairing window, remote compute switch, and local dashboard.

---

## Repository Layout

| Path | License | Purpose |
| --- | --- | --- |
| `src/Minnex.Node.Host` | AGPL-3.0-or-later | Service host, transports, scheduler, broker, pack store, HTTPS gateway, tray, and dashboard |
| `src/Minnex.Node.Runtime` | AGPL-3.0-or-later | ONNX Runtime execution providers, model runners, and pack manifests ([README](src/Minnex.Node.Runtime/README.md)) |
| `src/Minnex.Storage` | MIT | .NET implementation of the `minnex.core` storage, folder-scan, and app-record contracts ([README](src/Minnex.Storage/README.md)) |
| `src/Minnex.Node.Client` | MIT | Generated C# Node API client, `EnsureNodeAsync`, and `EnsureAppAsync` ([README](src/Minnex.Node.Client/README.md)) |
| `src/Minnex.User.Client` | MIT | Generated C# client for Minnex User and Contacts with durable outbox sync ([README](src/Minnex.User.Client/README.md)) |

Shared contracts and OpenAPI specs live in [ZarK/minnex.core](https://github.com/ZarK/minnex.core) (`contracts/node-api.md`, `contracts/packs.md`, `openapi/node.v1.yaml`).

---

## Data & Pack Folders

Folders follow the [minnex.core storage contract](https://github.com/ZarK/minnex.core/blob/main/contracts/storage.md):

- **Settings & state:** `~/Minnex/Node` (override with `--data`, `MINNEX_NODE_HOME`, or `MINNEX_HOME`)
- **Pack store:**
  - **Windows:** `%LOCALAPPDATA%\Minnex\Packs`
  - **macOS:** `~/Library/Application Support/Minnex/Packs`
  - **Linux:** `$XDG_DATA_HOME/minnex/packs` (defaults to `~/.local/share/minnex/packs`)
  - Override with `MINNEX_PACKS_DIR` or move cleanly via `PUT /v1/packs/location` / `minnex-node packs move`.

---

## Build, Test & Package

Requires **.NET SDK 10.0.301** (pinned in `global.json`) and Node.js 22+ for packaging scripts.

```sh
dotnet build minnex.node.slnx
dotnet test minnex.node.slnx
dotnet run --project src/Minnex.Node.Host -- --help
```

Self-contained single-file builds (with native ONNX Runtime libraries beside `minnex-node`):

```sh
dotnet publish src/Minnex.Node.Host -p:PublishProfile=win-x64
dotnet publish src/Minnex.Node.Host -p:PublishProfile=osx-arm64
dotnet publish src/Minnex.Node.Host -p:PublishProfile=linux-x64
```

To build the versioned service bundle carried inside Minnex app installers (locked NuGet restore against `packages.lock.json`):

```sh
node tools/package.mjs --target <win-x64|win-arm64|osx-arm64|osx-x64|linux-x64|linux-arm64> --out <folder>
```

To run an isolated scratch instance without touching your active Node:

```sh
MINNEX_HOME=/tmp/minnex-test MINNEX_APPS_DIR=/tmp/minnex-test/apps \
  dotnet run --project src/Minnex.Node.Host -- --socket /tmp/minnex-test/node.sock
```

To verify `Minnex.Storage` contract fixtures against `minnex.core`:

```sh
node tools/core-fixtures.mjs check
dotnet test tests/Minnex.Storage.Tests
```

---

## License

- **Host & runtime** (`src/Minnex.Node.Host`, `src/Minnex.Node.Runtime`): GNU Affero General Public License v3.0 or later ([AGPL-3.0-or-later](LICENSE)).
- **Shared client & storage libraries** (`Minnex.Storage`, `Minnex.Node.Client`, `Minnex.User.Client`): MIT License.
- **Image decoding:** Uses NetVips (MIT) with `libvips` (LGPL-3.0-or-later) shipped as a separate dynamically linked native library.

See [LICENSING.md](LICENSING.md) for the full per-folder breakdown.

For commercial licensing inquiries (for organizations that cannot use AGPL-3.0 or commercial use of Minnex-trained models), contact [licensing@minnex.app](mailto:licensing@minnex.app).

---

## Privacy & Security

- Privacy policy: [PRIVACY.md](PRIVACY.md)
- Vulnerability reporting: [SECURITY.md](SECURITY.md)
