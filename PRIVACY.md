# Privacy

## Local-First Operation

Minnex Node runs locally on your computer over OS-permissioned named pipes (Windows) or Unix domain sockets (macOS and Linux). It keeps no personal catalog data and includes no analytics, telemetry, or tracking.

## Explicit Opt-In Network Features

Network requests occur only when you explicitly turn on or trigger a feature:

- **Model and map pack downloads:** Downloaded directly to your local pack store when you install a pack via `minnex-node packs install` or a Minnex application's settings.
- **User-configured external backends:** Forwarded only to endpoints that you explicitly add and enable.
- **Paired local network gateway (off by default):** Listens on your private network only if you explicitly enable and pair devices over TLS.
