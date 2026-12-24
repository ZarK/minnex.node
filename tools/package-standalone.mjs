#!/usr/bin/env node
// Builds standalone, Electron-free Minnex.Node installers and packages across all six targets
// (win-x64, win-arm64, osx-arm64, osx-x64, linux-x64, linux-arm64).
//
// Every standalone package installs the payload into the single stable Services/node/
// layout without Electron, GTK, or X11 dependencies, registers Services/clients/standalone.json,
// and coexists cleanly with Minnex desktop application installers.
//
// Usage:
//   node tools/package-standalone.mjs --target <target> --from <unpacked-payload-dir> --out <dir> [--format all|nsis|dmg|deb|rpm|arch|tar] [--stage-only]
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { parseArgs } from "node:util";
import { deflateSync } from "node:zlib";
import {
  copyTreeNoLinks,
  listFilesNoLinks,
  readServiceManifest,
  SEMVER_PATTERN,
  SERVICES_CLIENT_FORMAT,
  SERVICES_FOLDER_FORMAT,
  SERVICES_MARKER,
  SHA256_PATTERN,
  sha256File,
  TARGETS,
} from "./packaging/common.mjs";

const FORBIDDEN_GUI_DEPS = ["electron", "gtk", "libgtk", "libx11", "libxext", "libxcb", "wayland", "libnss3", "libasound"];

function assertSemver(version) {
  if (typeof version !== "string" || !SEMVER_PATTERN.test(version)) {
    throw new Error(`version must be a semantic version, got '${version ?? ""}'.`);
  }
}

export function buildSystemdUserUnit(version = null) {
  if (version !== null) assertSemver(version);
  return [
    "[Unit]",
    "Description=Minnex Node local AI and map compute service",
    "After=network-online.target",
    "",
    "[Service]",
    "Type=simple",
    "Environment=ORT_DISABLE_TELEMETRY=1",
    `ExecStartPre=/usr/bin/minnex-node-install --sync`,
    `ExecStart=/usr/lib/minnex-node/minnex-node`,
    "Restart=on-failure",
    "RestartSec=3",
    "",
    "[Install]",
    "WantedBy=default.target",
    "",
  ].join("\n");
}

export function buildFirewalldServiceXml() {
  return [
    '<?xml version="1.0" encoding="utf-8"?>',
    "<service>",
    "  <short>Minnex Node</short>",
    "  <description>Minnex Node HTTPS gateway for paired local-network devices.</description>",
    '  <port protocol="tcp" port="53120"/>',
    "</service>",
    "",
  ].join("\n");
}

export function buildPosixLauncherScript(version = null) {
  if (version !== null) assertSemver(version);
  return [
    "#!/usr/bin/env sh",
    "set -eu",
    `exec "/usr/lib/minnex-node/minnex-node" "$@"`,
    "",
  ].join("\n");
}

export function buildMacOsInfoPlist({ version }) {
  assertSemver(version);
  return [
    '<?xml version="1.0" encoding="UTF-8"?>',
    '<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">',
    '<plist version="1.0">',
    "<dict>",
    "  <key>CFBundleDevelopmentRegion</key>",
    "  <string>en</string>",
    "  <key>CFBundleDisplayName</key>",
    "  <string>Minnex Node</string>",
    "  <key>CFBundleExecutable</key>",
    "  <string>minnex-node</string>",
    "  <key>CFBundleIconFile</key>",
    "  <string>MinnexNode</string>",
    "  <key>CFBundleIdentifier</key>",
    "  <string>app.minnex.node</string>",
    "  <key>CFBundleInfoDictionaryVersion</key>",
    "  <string>6.0</string>",
    "  <key>CFBundleName</key>",
    "  <string>Minnex Node</string>",
    "  <key>CFBundlePackageType</key>",
    "  <string>APPL</string>",
    "  <key>CFBundleShortVersionString</key>",
    `  <string>${version}</string>`,
    "  <key>CFBundleVersion</key>",
    `  <string>${version}</string>`,
    "  <key>LSMinimumSystemVersion</key>",
    "  <string>13.0</string>",
    "  <key>LSUIElement</key>",
    "  <true/>",
    "  <key>NSBonjourServices</key>",
    "  <array>",
    "    <string>_minnex._tcp</string>",
    "  </array>",
    "  <key>NSHighResolutionCapable</key>",
    "  <true/>",
    "  <key>NSLocalNetworkUsageDescription</key>",
    "  <string>Minnex Node connects to paired computers on your home network to share local AI processing and serve your Minnex apps.</string>",
    "</dict>",
    "</plist>",
    "",
  ].join("\n");
}

export function buildMacOsAppLauncher(version) {
  assertSemver(version);
  return `#!/usr/bin/env sh
# Launches Minnex Node ${version} from Minnex Node.app without opening Terminal.
set -eu

VERSION="${version}"
MACOS_DIR="$(cd "$(dirname "$0")" && pwd)"
CONTENTS_DIR="$(cd "$MACOS_DIR/.." && pwd)"
APP_DIR="$CONTENTS_DIR/Resources/node"
SERVICES_DIR="\${MINNEX_SERVICES_DIR:-$HOME/Library/Application Support/Minnex/Services}"

NODE_BIN="$APP_DIR/minnex-node"

sync_services() {
  case "$SERVICES_DIR" in
    /*) ;;
    *) return 0 ;;
  esac
  if [ -L "$SERVICES_DIR" ]; then
    return 0
  fi

  MARKER="$SERVICES_DIR/${SERVICES_MARKER}"
  CLIENTS_DIR="$SERVICES_DIR/clients"
  CLIENT_FILE="$CLIENTS_DIR/standalone.json"
  NODE_DIR="$SERVICES_DIR/node"

  if [ -d "$SERVICES_DIR" ]; then
    if [ -n "$(ls -A "$SERVICES_DIR" 2>/dev/null)" ]; then
      if [ ! -f "$MARKER" ] || [ -L "$MARKER" ] || ! grep -q '"${SERVICES_FOLDER_FORMAT}"' "$MARKER"; then
        return 0
      fi
    fi
  else
    mkdir -p "$SERVICES_DIR" || return 0
  fi

  if [ ! -f "$MARKER" ]; then
    printf '{\\n  "format": "${SERVICES_FOLDER_FORMAT}"\\n}\\n' > "$MARKER" || return 0
  fi

  mkdir -p "$CLIENTS_DIR" || return 0
  NEED_SYNC=1
  if [ -f "$NODE_DIR/service.json" ] && grep -q '"version":[[:space:]]*"'"$VERSION"'"' "$NODE_DIR/service.json"; then
    NEED_SYNC=0
  fi
  if [ "$NEED_SYNC" -eq 1 ]; then
    PARTIAL="$SERVICES_DIR/.partial-node-$$"
    BACKUP="$SERVICES_DIR/.backup-node-$$"
    rm -rf "$PARTIAL" "$BACKUP"
    if cp -R "$APP_DIR" "$PARTIAL"; then
      chmod 0755 "$PARTIAL/minnex-node" 2>/dev/null || true
      if [ -d "$NODE_DIR" ]; then
        mv "$NODE_DIR" "$BACKUP" || { rm -rf "$PARTIAL"; return 0; }
      fi
      if mv "$PARTIAL" "$NODE_DIR"; then
        rm -rf "$BACKUP"
      else
        [ -d "$BACKUP" ] && mv "$BACKUP" "$NODE_DIR" 2>/dev/null || true
        rm -rf "$PARTIAL"
        return 0
      fi
    else
      rm -rf "$PARTIAL"
      return 0
    fi
  fi

  if [ -x "$NODE_DIR/minnex-node" ]; then
    # Keep the shared Services copy registered for CLI/coexistence, but always exec the
    # binary inside Minnex Node.app so macOS Sequoia attributes Local Network access and
    # the menu bar tray icon to Minnex Node.app (app.minnex.node).
    :
  fi

  UPDATED_AT="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
  TMP_CLIENT="$CLIENT_FILE.$$.tmp"
  cat > "$TMP_CLIENT" <<EOF
{
  "format": "${SERVICES_CLIENT_FORMAT}",
  "app": "standalone",
  "productName": "Minnex Node",
  "version": "$VERSION",
  "program": "$NODE_DIR/minnex-node",
  "services": {
    "node": "$VERSION"
  },
  "updatedAt": "$UPDATED_AT"
}
EOF
  mv "$TMP_CLIENT" "$CLIENT_FILE" || rm -f "$TMP_CLIENT"
}

sync_services

# Ignore macOS LaunchServices -psn_* arguments when double-clicked from Finder/Spotlight.
if [ "$#" -gt 0 ]; then
  case "$1" in
    -psn_*) shift ;;
  esac
fi

# Run Minnex Node directly inside Minnex Node.app with the menu bar tray enabled.
exec "$NODE_BIN" "$@"
`;
}

let cachedMacOsIconIcns = null;

function buildMinnexMarkStroke() {
  const points = [];
  const line = (x, y) => points.push([x, y]);
  const curve = (x0, y0, x1, y1, x2, y2, x3, y3) => {
    for (let i = 1; i <= 16; i++) {
      const t = i / 16;
      const m = 1 - t;
      points.push([
        m * m * m * x0 + 3 * m * m * t * x1 + 3 * m * t * t * x2 + t * t * t * x3,
        m * m * m * y0 + 3 * m * m * t * y1 + 3 * m * t * t * y2 + t * t * t * y3,
      ]);
    }
  };
  line(5, 19.5);
  line(5, 7.2);
  curve(5, 7.2, 5, 5.4, 6.2, 4.6, 7.4, 6);
  line(13.6, 14);
  curve(13.6, 14, 14.6, 15.5, 14.05, 17, 12, 17);
  curve(12, 17, 9.95, 17, 9.4, 15.5, 10.4, 14);
  line(16.6, 6);
  curve(16.6, 6, 17.8, 4.6, 19, 5.4, 19, 7.2);
  line(19, 16);
  return points;
}

function crc32(buffer) {
  let crc = 0xffffffff;
  for (let i = 0; i < buffer.length; i++) {
    crc ^= buffer[i];
    for (let k = 0; k < 8; k++) {
      crc = (crc & 1) !== 0 ? (crc >>> 1) ^ 0xedb88320 : crc >>> 1;
    }
  }
  return (crc ^ 0xffffffff) >>> 0;
}

function pngChunk(type, data) {
  const chunk = Buffer.allocUnsafe(12 + data.length);
  chunk.writeUInt32BE(data.length, 0);
  chunk.write(type, 4, 4, "ascii");
  data.copy(chunk, 8);
  chunk.writeUInt32BE(crc32(chunk.subarray(4, 8 + data.length)), 8 + data.length);
  return chunk;
}

export function opticalStrokeHalfWidth(size) {
  return size <= 32 ? 0.95 : size <= 64 ? 0.8 : 0.65;
}

function renderMinnexMarkPng(size, stroke) {
  const samples = size <= 64 ? 4 : 2;
  // Optical stroke half-width in 24-unit coordinate space across icon size tiers:
  // <=32: 0.95 (1.9 full), <=64: 0.8 (1.6 full), >64: 0.65 (1.3 full).
  const halfWidth = opticalStrokeHalfWidth(size);
  const dotRadius = 1.05;
  const radius = 0.2266;
  const raw = Buffer.allocUnsafe(size * (size * 4 + 1));
  let offset = 0;

  for (let py = 0; py < size; py++) {
    raw[offset++] = 0;
    for (let px = 0; px < size; px++) {
      let a = 0;
      let r = 0;
      let g = 0;
      let b = 0;
      for (let sy = 0; sy < samples; sy++) {
        const v = (py + (sy + 0.5) / samples) / size;
        const gy = v * 24;
        const ay = Math.abs(v - 0.5) - (0.5 - radius);
        for (let sx = 0; sx < samples; sx++) {
          const u = (px + (sx + 0.5) / samples) / size;
          const ax = Math.abs(u - 0.5) - (0.5 - radius);
          const inSquare =
            ax <= 0 || ay <= 0
              ? Math.abs(u - 0.5) <= 0.5 && Math.abs(v - 0.5) <= 0.5
              : ax * ax + ay * ay <= radius * radius;
          if (!inSquare) continue;

          const gx = u * 24;
          const ddx = gx - 19;
          const ddy = gy - 18.155;
          let cr = 0xf7;
          let cg = 0xf2;
          let cb = 0xe4;
          if (ddx * ddx + ddy * ddy <= dotRadius * dotRadius) {
            cr = 0xa9;
            cg = 0x76;
            cb = 0x1b;
          } else {
            let best = Infinity;
            for (let i = 1; i < stroke.length; i++) {
              const [x1, y1] = stroke[i - 1];
              const [x2, y2] = stroke[i];
              const dx = x2 - x1;
              const dy = y2 - y1;
              const len2 = dx * dx + dy * dy;
              const t = len2 === 0 ? 0 : Math.max(0, Math.min(1, ((gx - x1) * dx + (gy - y1) * dy) / len2));
              const cx = x1 + t * dx - gx;
              const cy = y1 + t * dy - gy;
              const dist2 = cx * cx + cy * cy;
              if (dist2 < best) best = dist2;
            }
            if (best <= halfWidth * halfWidth) {
              cr = 0x2a;
              cg = 0x21;
              cb = 0x18;
            }
          }
          a += 1;
          r += cr;
          g += cg;
          b += cb;
        }
      }
      if (a === 0) {
        raw[offset++] = 0;
        raw[offset++] = 0;
        raw[offset++] = 0;
        raw[offset++] = 0;
      } else {
        raw[offset++] = Math.round(r / a);
        raw[offset++] = Math.round(g / a);
        raw[offset++] = Math.round(b / a);
        raw[offset++] = Math.round((a / (samples * samples)) * 255);
      }
    }
  }

  const ihdr = Buffer.allocUnsafe(13);
  ihdr.writeUInt32BE(size, 0);
  ihdr.writeUInt32BE(size, 4);
  ihdr[8] = 8;
  ihdr[9] = 6;
  ihdr[10] = 0;
  ihdr[11] = 0;
  ihdr[12] = 0;

  return Buffer.concat([
    Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
    pngChunk("IHDR", ihdr),
    pngChunk("IDAT", deflateSync(raw, { level: 6 })),
    pngChunk("IEND", Buffer.alloc(0)),
  ]);
}

export function buildMacOsAppIconIcns() {
  if (cachedMacOsIconIcns) return cachedMacOsIconIcns;
  const stroke = buildMinnexMarkStroke();
  const png16 = renderMinnexMarkPng(16, stroke);
  const png32 = renderMinnexMarkPng(32, stroke);
  const png64 = renderMinnexMarkPng(64, stroke);
  const png128 = renderMinnexMarkPng(128, stroke);
  const png256 = renderMinnexMarkPng(256, stroke);
  const png512 = renderMinnexMarkPng(512, stroke);
  const entries = [
    ["icp4", png16],
    ["icp5", png32],
    ["icp6", png64],
    ["ic07", png128],
    ["ic11", png64],
    ["ic12", png128],
    ["ic08", png256],
    ["ic13", png512],
    ["ic09", png512],
  ].map(([type, png]) => {
    const entry = Buffer.allocUnsafe(8 + png.length);
    entry.write(type, 0, 4, "ascii");
    entry.writeUInt32BE(8 + png.length, 4);
    png.copy(entry, 8);
    return entry;
  });

  const totalSize = 8 + entries.reduce((sum, e) => sum + e.length, 0);
  const header = Buffer.allocUnsafe(8);
  header.write("icns", 0, 4, "ascii");
  header.writeUInt32BE(totalSize, 4);
  cachedMacOsIconIcns = Buffer.concat([header, ...entries]);
  return cachedMacOsIconIcns;
}

export function buildPosixInstallScript({ version, platform, sourceDirExpression }) {
  assertSemver(version);
  if (platform !== "darwin" && platform !== "linux") {
    throw new Error(`Unsupported POSIX platform '${platform ?? ""}'.`);
  }
  if (typeof sourceDirExpression !== "string" || sourceDirExpression.length === 0 || /[\r\n]/.test(sourceDirExpression)) {
    throw new Error("sourceDirExpression must be a non-empty single-line shell expression.");
  }
  const defaultServices =
    platform === "darwin"
      ? '"$HOME/Library/Application Support/Minnex/Services"'
      : '"${XDG_DATA_HOME:-$HOME/.local/share}/minnex/services"';

  return `#!/usr/bin/env sh
# Installs or removes standalone Minnex Node ${version} in the shared Services layout.
set -eu

VERSION="${version}"
SOURCE_DIR=${sourceDirExpression}
ACTION="install"
SERVICES_OVERRIDE=""

while [ "$#" -gt 0 ]; do
  case "$1" in
    --sync|--install)
      ACTION="install"
      shift
      ;;
    --uninstall)
      ACTION="uninstall"
      shift
      ;;
    --services-dir)
      SERVICES_OVERRIDE="\${2:-}"
      shift 2
      ;;
    *)
      echo "Unknown option: $1" >&2
      exit 2
      ;;
  esac
done

SERVICES_DIR="\${SERVICES_OVERRIDE:-\${MINNEX_SERVICES_DIR:-${defaultServices}}}"
case "$SERVICES_DIR" in
  /*) ;;
  *)
    echo "Services directory must be an absolute path: $SERVICES_DIR" >&2
    exit 1
    ;;
esac

MARKER="$SERVICES_DIR/${SERVICES_MARKER}"
CLIENTS_DIR="$SERVICES_DIR/clients"
CLIENT_FILE="$CLIENTS_DIR/standalone.json"
NODE_DIR="$SERVICES_DIR/node"

check_marker() {
  if [ ! -f "$MARKER" ] || [ -L "$MARKER" ]; then
    return 1
  fi
  grep -q '"${SERVICES_FOLDER_FORMAT}"' "$MARKER"
}

if [ "$ACTION" = "uninstall" ]; then
  if [ ! -d "$SERVICES_DIR" ]; then
    exit 0
  fi
  if ! check_marker; then
    echo "Refusing to modify $SERVICES_DIR: missing valid ${SERVICES_MARKER} marker." >&2
    exit 1
  fi
  rm -f "$CLIENT_FILE"
  HAS_OTHER=0
  if [ -d "$CLIENTS_DIR" ]; then
    for entry in "$CLIENTS_DIR"/*.json; do
      [ -f "$entry" ] || continue
      HAS_OTHER=1
      break
    done
  fi
  if [ "$HAS_OTHER" -eq 0 ]; then
    rm -rf "$NODE_DIR"
    rmdir "$CLIENTS_DIR" 2>/dev/null || true
  fi
  exit 0
fi

if [ -L "$SERVICES_DIR" ]; then
  echo "Refusing to install into symlinked Services path: $SERVICES_DIR" >&2
  exit 1
fi

if [ -d "$SERVICES_DIR" ]; then
  if [ -n "$(ls -A "$SERVICES_DIR" 2>/dev/null)" ] && ! check_marker; then
    echo "Refusing to install into $SERVICES_DIR: directory is not empty and lacks ${SERVICES_MARKER}." >&2
    exit 1
  fi
else
  mkdir -p "$SERVICES_DIR"
fi

if [ ! -f "$MARKER" ]; then
  printf '{\\n  "format": "${SERVICES_FOLDER_FORMAT}"\\n}\\n' > "$MARKER"
fi

mkdir -p "$CLIENTS_DIR"
NEED_SYNC=1
if [ -f "$NODE_DIR/service.json" ] && grep -q '"version":[[:space:]]*"'"$VERSION"'"' "$NODE_DIR/service.json"; then
  NEED_SYNC=0
fi
if [ "$NEED_SYNC" -eq 1 ]; then
  PARTIAL="$SERVICES_DIR/.partial-node-$$"
  BACKUP="$SERVICES_DIR/.backup-node-$$"
  rm -rf "$PARTIAL" "$BACKUP"
  cp -R "$SOURCE_DIR" "$PARTIAL"
  chmod 0755 "$PARTIAL/minnex-node"
  if [ -d "$NODE_DIR" ]; then
    mv "$NODE_DIR" "$BACKUP"
  fi
  if mv "$PARTIAL" "$NODE_DIR"; then
    rm -rf "$BACKUP"
  else
    [ -d "$BACKUP" ] && mv "$BACKUP" "$NODE_DIR" || true
    rm -rf "$PARTIAL"
    exit 1
  fi
fi

UPDATED_AT="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
TMP_CLIENT="$CLIENT_FILE.$$.tmp"
cat > "$TMP_CLIENT" <<EOF
{
  "format": "${SERVICES_CLIENT_FORMAT}",
  "app": "standalone",
  "productName": "Minnex Node",
  "version": "$VERSION",
  "program": "$NODE_DIR/minnex-node",
  "services": {
    "node": "$VERSION"
  },
  "updatedAt": "$UPDATED_AT"
}
EOF
mv "$TMP_CLIENT" "$CLIENT_FILE"
`;
}

export function buildNsisScript({ version, arch, payloadDir, outExe }) {
  assertSemver(version);
  if (arch !== "x64" && arch !== "arm64") {
    throw new Error(`Unsupported Windows architecture '${arch ?? ""}'.`);
  }
  if (typeof payloadDir !== "string" || payloadDir.length === 0 || /["\r\n$]/.test(payloadDir)) {
    throw new Error("payloadDir must be a non-empty path without quotes, newlines, or '$'.");
  }
  if (typeof outExe !== "string" || outExe.length === 0 || /["\r\n$]/.test(outExe)) {
    throw new Error("outExe must be a non-empty path without quotes, newlines, or '$'.");
  }
  const winArch = arch;
  const escapedPayload = payloadDir.replace(/\//g, "\\");
  const escapedOut = outExe.replace(/\//g, "\\");
  return [
    `; Standalone per-user NSIS installer for Minnex Node ${version} (${winArch})`,
    `; perMachine: false, allowElevation: false, zero Electron/GUI runtime dependencies.`,
    "Unicode true",
    `Name "Minnex Node ${version}"`,
    `OutFile "${escapedOut}"`,
    "RequestExecutionLevel user",
    "InstallDir \"$LOCALAPPDATA\\Minnex\\Services\\node\"",
    "SetCompressor /SOLID lzma",
    "",
    "!include \"LogicLib.nsh\"",
    "",
    "Page directory",
    "Page instfiles",
    "UninstPage uninstConfirm",
    "UninstPage instfiles",
    "",
    "Function EscapeJsonPath",
    "  Exch $R0",
    "  Push $R1",
    "  Push $R2",
    "  Push $R3",
    "  StrCpy $R1 \"\"",
    "  StrLen $R2 $R0",
    "  loop:",
    "    IntCmp $R2 0 done done",
    "    StrCpy $R3 $R0 1",
    "    StrCpy $R0 $R0 \"\" 1",
    "    IntOp $R2 $R2 - 1",
    "    StrCmp $R3 \"\\\" 0 copy",
    "      StrCpy $R1 \"$R1\\\\\"",
    "      Goto loop",
    "    copy:",
    "      StrCpy $R1 \"$R1$R3\"",
    "      Goto loop",
    "  done:",
    "  StrCpy $R0 $R1",
    "  Pop $R3",
    "  Pop $R2",
    "  Pop $R1",
    "  Exch $R0",
    "FunctionEnd",
    "",
    "Function AddToUserPath",
    "  Exch $R0 ; dir to add",
    "  Push $R1",
    "  Push $R2",
    "  Push $R3",
    "  Push $R4",
    "  Push $R5",
    "  Push $7",
    "  Push $8",
    "  ClearErrors",
    "  ReadRegStr $R1 HKCU \"Environment\" \"Path\"",
    "  IfErrors 0 check_existing",
    "    ; Distinguish missing value (ERROR_FILE_NOT_FOUND=2) from long (>NSIS_MAX_STRLEN) or unreadable Path.",
    "    System::Call 'advapi32::RegGetValueW(p 0x80000001, t \"Environment\", t \"Path\", i 0xFFFF, *i 0, p 0, *i .r7) i .r8'",
    "    IntCmp $8 2 0 already_present already_present",
    "    WriteRegExpandStr HKCU \"Environment\" \"Path\" \"$R0\"",
    "    Goto broadcast",
    "  check_existing:",
    "    StrCmp $R1 \"\" 0 scan_start",
    "      WriteRegExpandStr HKCU \"Environment\" \"Path\" \"$R0\"",
    "      Goto broadcast",
    "  scan_start:",
    "    StrCpy $R2 \"$R1;\"",
    "    StrCpy $R3 \"\"",
    "    StrLen $R4 $R2",
    "    scan_loop:",
    "      IntCmp $R4 0 not_found not_found",
    "      StrCpy $R5 $R2 1",
    "      StrCpy $R2 $R2 \"\" 1",
    "      IntOp $R4 $R4 - 1",
    "      StrCmp $R5 \";\" 0 append_char",
    "        StrCmp $R3 $R0 already_present",
    "        StrCpy $R3 \"\"",
    "        Goto scan_loop",
    "      append_char:",
    "        StrCpy $R3 \"$R3$R5\"",
    "        Goto scan_loop",
    "    not_found:",
    "      StrCpy $R5 $R1 1 -1",
    "      StrCmp $R5 \";\" 0 need_sep",
    "        StrCpy $R2 \"$R1$R0\"",
    "        Goto write_path",
    "      need_sep:",
    "        StrCpy $R2 \"$R1;$R0\"",
    "      write_path:",
    "        WriteRegExpandStr HKCU \"Environment\" \"Path\" \"$R2\"",
    "  broadcast:",
    "    System::Call 'USER32::SendMessageTimeout(p 0xffff, i 0x001A, p 0, t \"Environment\", i 0x0002, i 5000, p 0)'",
    "  already_present:",
    "  Pop $8",
    "  Pop $7",
    "  Pop $R5",
    "  Pop $R4",
    "  Pop $R3",
    "  Pop $R2",
    "  Pop $R1",
    "  Pop $R0",
    "FunctionEnd",
    "",
    "Function un.RemoveFromUserPath",
    "  Exch $R0 ; dir to remove",
    "  Push $R1",
    "  Push $R2",
    "  Push $R3",
    "  Push $R4",
    "  Push $R5",
    "  Push $R6",
    "  ClearErrors",
    "  ReadRegStr $R1 HKCU \"Environment\" \"Path\"",
    "  IfErrors done_remove",
    "  StrCmp $R1 \"\" done_remove",
    "  StrCpy $R2 \"$R1;\"",
    "  StrCpy $R3 \"\" ; current entry",
    "  StrCpy $R4 \"\" ; rebuilt path",
    "  StrCpy $R6 \"0\" ; changed flag",
    "  StrLen $R5 $R2",
    "  rem_loop:",
    "    IntCmp $R5 0 rem_finish rem_finish",
    "    Push $R1",
    "    StrCpy $R1 $R2 1",
    "    StrCpy $R2 $R2 \"\" 1",
    "    IntOp $R5 $R5 - 1",
    "    StrCmp $R1 \";\" 0 rem_append_char",
    "      Pop $R1",
    "      StrCmp $R3 \"\" rem_loop",
    "      StrCmp $R3 $R0 0 keep_entry",
    "        StrCpy $R6 \"1\"",
    "        StrCpy $R3 \"\"",
    "        Goto rem_loop",
    "      keep_entry:",
    "        StrCmp $R4 \"\" 0 add_sep",
    "          StrCpy $R4 \"$R3\"",
    "          Goto reset_entry",
    "        add_sep:",
    "          StrCpy $R4 \"$R4;$R3\"",
    "        reset_entry:",
    "          StrCpy $R3 \"\"",
    "          Goto rem_loop",
    "    rem_append_char:",
    "      StrCpy $R3 \"$R3$R1\"",
    "      Pop $R1",
    "      Goto rem_loop",
    "  rem_finish:",
    "    StrCmp $R6 \"1\" 0 done_remove",
    "    WriteRegExpandStr HKCU \"Environment\" \"Path\" \"$R4\"",
    "    System::Call 'USER32::SendMessageTimeout(p 0xffff, i 0x001A, p 0, t \"Environment\", i 0x0002, i 5000, p 0)'",
    "  done_remove:",
    "  Pop $R6",
    "  Pop $R5",
    "  Pop $R4",
    "  Pop $R3",
    "  Pop $R2",
    "  Pop $R1",
    "  Pop $R0",
    "FunctionEnd",
    "",
    "Section \"Install\"",
    "  StrCpy $0 \"$LOCALAPPDATA\\Minnex\\Services\"",
    "  CreateDirectory \"$0\"",
    "  IfFileExists \"$0\\minnex-services.json\" marker_ok",
    "    ; Refuse non-empty foreign folder without minnex-services.json marker.",
    "    FindFirst $1 $2 \"$0\\*.*\"",
    "    check_empty:",
    "      StrCmp $2 \"\" create_marker",
    "      StrCmp $2 \".\" next_entry",
    "      StrCmp $2 \"..\" next_entry",
    "      FindClose $1",
    "      Abort \"Refusing to install into $0: folder is not empty and lacks minnex-services.json.\"",
    "    next_entry:",
    "      FindNext $1 $2",
    "      Goto check_empty",
    "    create_marker:",
    "      FindClose $1",
    "      FileOpen $3 \"$0\\minnex-services.json\" w",
    `      FileWrite $3 '{"format":"${SERVICES_FOLDER_FORMAT}"}$\\r$\\n'`,
    "      FileClose $3",
    "  marker_ok:",
    "  ; Stage into sibling folder, release CWD, stop any running minnex-node.exe, and atomically swap into $INSTDIR.",
    "  SetOutPath \"$0\"",
    "  RMDir /r \"$INSTDIR.partial\"",
    "  SetOutPath \"$INSTDIR.partial\"",
    `  File /r "${escapedPayload}\\*.*"`,
    "  WriteUninstaller \"$INSTDIR.partial\\uninstall-standalone.exe\"",
    "  SetOutPath \"$0\"",
    "  nsExec::Exec '\"$SYSDIR\\taskkill.exe\" /IM minnex-node.exe /T /F'",
    "  Sleep 250",
    "  RMDir /r \"$INSTDIR.old\"",
    "  IfFileExists \"$INSTDIR\\*.*\" 0 swap_in",
    "    Rename \"$INSTDIR\" \"$INSTDIR.old\"",
    "  swap_in:",
    "  Rename \"$INSTDIR.partial\" \"$INSTDIR\"",
    "  RMDir /r \"$INSTDIR.old\"",
    "  SetOutPath \"$INSTDIR\"",
    "  CreateDirectory \"$0\\clients\"",
    "  Push \"$INSTDIR\\minnex-node.exe\"",
    "  Call EscapeJsonPath",
    "  Pop $5",
    "  FileOpen $4 \"$0\\clients\\standalone.json\" w",
    `  FileWrite $4 '{"format":"${SERVICES_CLIENT_FORMAT}","app":"standalone","productName":"Minnex Node","version":"${version}","program":"$5","services":{"node":"${version}"}}$\\r$\\n'`,
    "  FileClose $4",
    "  WriteRegStr HKCU \"Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\MinnexNodeStandalone\" \"DisplayName\" \"Minnex Node\"",
    `  WriteRegStr HKCU "Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\MinnexNodeStandalone" "DisplayVersion" "${version}"`,
    "  WriteRegStr HKCU \"Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\MinnexNodeStandalone\" \"Publisher\" \"Minnex\"",
    "  WriteRegStr HKCU \"Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\MinnexNodeStandalone\" \"InstallLocation\" \"$INSTDIR\"",
    "  WriteRegStr HKCU \"Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\MinnexNodeStandalone\" \"UninstallString\" \"$\\\"$INSTDIR\\uninstall-standalone.exe$\\\"\"",
    "  WriteRegDWORD HKCU \"Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\MinnexNodeStandalone\" \"NoModify\" 1",
    "  WriteRegDWORD HKCU \"Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\MinnexNodeStandalone\" \"NoRepair\" 1",
    "  CreateDirectory \"$LOCALAPPDATA\\Minnex\\bin\"",
    "  FileOpen $6 \"$LOCALAPPDATA\\Minnex\\bin\\minnex-node.cmd\" w",
    "  FileWrite $6 '@echo off$\\r$\\n\"$INSTDIR\\minnex-node.exe\" %*$\\r$\\n'",
    "  FileClose $6",
    "  FileOpen $7 \"$INSTDIR\\minnex-node-launch.vbs\" w",
    "  FileWrite $7 'CreateObject(\"WScript.Shell\").Run \"\"\"$INSTDIR\\minnex-node.exe\"\" open\", 0, False$\\r$\\n'",
    "  FileClose $7",
    "  CreateShortcut \"$SMPROGRAMS\\Minnex Node.lnk\" \"$SYSDIR\\wscript.exe\" '//B //NoLogo \"$INSTDIR\\minnex-node-launch.vbs\"' \"$INSTDIR\\minnex-node.exe\" 0",
    "  Push \"$LOCALAPPDATA\\Minnex\\bin\"",
    "  Call AddToUserPath",
    "SectionEnd",
    "",
    "Section \"Uninstall\"",
    "  StrCpy $0 \"$LOCALAPPDATA\\Minnex\\Services\"",
    "  Delete \"$0\\clients\\standalone.json\"",
    "  DeleteRegKey HKCU \"Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\MinnexNodeStandalone\"",
    "  Delete \"$SMPROGRAMS\\Minnex Node.lnk\"",
    "  Delete \"$INSTDIR\\minnex-node-launch.vbs\"",
    "  ; Keep Services\\node if any other Minnex desktop app client remains.",
    "  FindFirst $1 $2 \"$0\\clients\\*.json\"",
    "  StrCmp $2 \"\" remove_node",
    "  FindClose $1",
    "  Goto done_uninstall",
    "  remove_node:",
    "    FindClose $1",
    "    SetOutPath \"$0\"",
    "    nsExec::Exec '\"$SYSDIR\\taskkill.exe\" /IM minnex-node.exe /T /F'",
    "    Sleep 250",
    "    Delete \"$LOCALAPPDATA\\Minnex\\bin\\minnex-node.cmd\"",
    "    Push \"$LOCALAPPDATA\\Minnex\\bin\"",
    "    Call un.RemoveFromUserPath",
    "    RMDir \"$LOCALAPPDATA\\Minnex\\bin\"",
    "    RMDir /r \"$INSTDIR\"",
    "  done_uninstall:",
    "SectionEnd",
    "",
  ].join("\r\n");
}

export function buildDebianControl({ version, debArch, installedSizeKb }) {
  assertSemver(version);
  if (debArch !== "amd64" && debArch !== "arm64") {
    throw new Error(`Unsupported Debian architecture '${debArch ?? ""}'.`);
  }
  if (!Number.isInteger(installedSizeKb) || installedSizeKb < 1) {
    throw new Error(`installedSizeKb must be a positive integer, got '${installedSizeKb ?? ""}'.`);
  }
  return [
    "Package: minnex-node",
    `Version: ${version}`,
    `Architecture: ${debArch}`,
    "Maintainer: Tjalve Aarflot <tjalve.github@proton.me>",
    "Section: utils",
    "Priority: optional",
    `Installed-Size: ${installedSizeKb}`,
    "Depends: libc6, libstdc++6, libgcc-s1",
    "Description: Minnex Node local AI and map compute service",
    " Standalone headless Minnex Node runtime installing into the shared Minnex",
    " Services layout.",
    "",
  ].join("\n");
}

export function buildRpmSpec({ version, rpmArch, stageRoot }) {
  assertSemver(version);
  if (rpmArch !== "x86_64" && rpmArch !== "aarch64") {
    throw new Error(`Unsupported RPM architecture '${rpmArch ?? ""}'.`);
  }
  if (typeof stageRoot !== "string" || stageRoot.length === 0 || /["\r\n`$]/.test(stageRoot)) {
    throw new Error("stageRoot must be a non-empty path without shell quote or expansion characters.");
  }
  return [
    `# Target architecture: ${rpmArch}-linux (invoked via rpmbuild --target ${rpmArch}-linux)`,
    "Name:           minnex-node",
    `Version:        ${version}`,
    "Release:        1",
    "Summary:        Minnex Node local AI and map compute service",
    "License:        AGPL-3.0-or-later",
    "Requires:       glibc, libstdc++, libgcc",
    "%global debug_package %{nil}",
    "%define _build_id_links none",
    "%define __strip /bin/true",
    "",
    "%description",
    "Standalone headless Minnex Node runtime installing into the shared Minnex",
    "Services layout with systemd user unit and firewalld service definition.",
    "",
    "%install",
    "mkdir -p %{buildroot}",
    `cp -a "${stageRoot}/." "%{buildroot}/"`,
    `chmod 0755 "%{buildroot}/usr/bin/minnex-node" "%{buildroot}/usr/bin/minnex-node-install" "%{buildroot}/usr/lib/minnex-node/minnex-node"`,
    "",
    "%files",
    `/usr/lib/minnex-node`,
    "/usr/bin/minnex-node",
    "/usr/bin/minnex-node-install",
    "/usr/lib/systemd/user/minnex-node.service",
    "/usr/lib/firewalld/services/minnex-node.xml",
    "",
  ].join("\n");
}

export function buildArchPkgbuild({ version, arch, tarballName, tarballSha256 }) {
  assertSemver(version);
  if (arch !== "x64" && arch !== "arm64") {
    throw new Error(`Unsupported Arch Linux architecture '${arch ?? ""}'.`);
  }
  if (typeof tarballName !== "string" || !/^[A-Za-z0-9._-]+$/.test(tarballName)) {
    throw new Error(`Invalid Arch tarball filename '${tarballName ?? ""}'.`);
  }
  if (typeof tarballSha256 !== "string" || !SHA256_PATTERN.test(tarballSha256)) {
    throw new Error(`tarballSha256 must be a 64-character lowercase hex digest, got '${tarballSha256 ?? ""}'.`);
  }
  const archName = arch === "arm64" ? "aarch64" : "x86_64";
  const target = `linux-${arch}`;
  return [
    "# Maintainer: Tjalve Aarflot <tjalve.github@proton.me>",
    "pkgname=minnex-node-bin",
    `pkgver=${version}`,
    "pkgrel=1",
    "pkgdesc='Minnex Node standalone headless AI and map compute service'",
    `arch=('${archName}')`,
    "license=('AGPL-3.0-or-later')",
    "depends=('glibc' 'gcc-libs')",
    `provides=('minnex-node')`,
    `conflicts=('minnex-node')`,
    `source_${archName}=("${tarballName}")`,
    `sha256sums_${archName}=('${tarballSha256}')`,
    "options=('!strip')",
    "",
    "package() {",
    `  install -dm755 "$pkgdir/usr/lib/minnex-node"`,
    `  cp -a "$srcdir/minnex-node-$pkgver-${target}/." "$pkgdir/usr/lib/minnex-node/"`,
    `  chmod 0755 "$pkgdir/usr/lib/minnex-node/minnex-node"`,
    `  install -dm755 "$pkgdir/usr/bin"`,
    `  printf '#!/usr/bin/env sh\\nset -eu\\nexec "/usr/lib/minnex-node/minnex-node" "$@"\\n' > "$pkgdir/usr/bin/minnex-node"`,
    `  chmod 0755 "$pkgdir/usr/bin/minnex-node"`,
    `  install -Dm755 "$srcdir/minnex-node-install" "$pkgdir/usr/bin/minnex-node-install"`,
    `  install -Dm644 "$srcdir/minnex-node.service" "$pkgdir/usr/lib/systemd/user/minnex-node.service"`,
    `  install -Dm644 "$srcdir/minnex-node-$pkgver-${target}/licenses/LICENSE" "$pkgdir/usr/share/licenses/$pkgname/LICENSE"`,
    "}",
    "",
  ].join("\n");
}

export function buildArchPkginfo({ version, arch, installedSizeBytes }) {
  assertSemver(version);
  if (arch !== "x64" && arch !== "arm64") {
    throw new Error(`Unsupported Arch Linux architecture '${arch ?? ""}'.`);
  }
  if (!Number.isInteger(installedSizeBytes) || installedSizeBytes < 0) {
    throw new Error(`installedSizeBytes must be a non-negative integer, got '${installedSizeBytes ?? ""}'.`);
  }
  const archName = arch === "arm64" ? "aarch64" : "x86_64";
  return [
    "pkgname = minnex-node-bin",
    "pkgbase = minnex-node-bin",
    `pkgver = ${version}-1`,
    "pkgdesc = Minnex Node standalone headless AI and map compute service",
    "packager = Tjalve Aarflot <tjalve.github@proton.me>",
    `size = ${installedSizeBytes}`,
    `arch = ${archName}`,
    "license = AGPL-3.0-or-later",
    "depend = glibc",
    "depend = gcc-libs",
    "",
  ].join("\n");
}

export function assertNoGuiDependencies(text, label) {
  const lower = text.toLowerCase();
  for (const forbidden of FORBIDDEN_GUI_DEPS) {
    const regex = new RegExp(`(^|[^a-z0-9])${forbidden}([^a-z0-9]|$)`);
    if (regex.test(lower)) {
      throw new Error(`${label} contains forbidden GUI dependency '${forbidden}'.`);
    }
  }
}

function runTool(command, args, options = {}) {
  const result = spawnSync(command, args, { stdio: "inherit", shell: false, ...options });
  if (result.error) {
    throw new Error(`${command} could not run: ${result.error.message}`);
  }
  if (result.status !== 0) {
    throw new Error(`${command} ${args.join(" ")} failed with exit code ${result.status}.`);
  }
}

function tarProgram() {
  if (process.platform !== "win32") return "tar";
  const root = process.env.SystemRoot ?? process.env.windir;
  if (!root) throw new Error("SystemRoot is not set, so Windows tar.exe cannot be found.");
  return path.join(root, "System32", "tar.exe");
}

export function buildStandalonePackages({ target, from, out, format = "all", stageOnly = false }) {
  if (!TARGETS.includes(target)) {
    throw new Error(`Unsupported target '${target}'. Supported targets: ${TARGETS.join(", ")}.`);
  }
  const [osName, arch] = target.split("-");
  const payloadDir = path.resolve(from);
  const outDir = path.resolve(out);
  const manifest = readServiceManifest(payloadDir, "node");
  const version = manifest.version;
  const payloadFiles = listFilesNoLinks(payloadDir);
  const payloadBytes = payloadFiles.reduce((sum, f) => sum + fs.statSync(f).size, 0);
  const installedSizeKb = Math.max(1, Math.ceil(payloadBytes / 1024));

  fs.mkdirSync(outDir, { recursive: true });
  const results = [];

  if (osName === "win") {
    if (format !== "all" && format !== "nsis") {
      throw new Error(`Unsupported format '${format}' for ${target}. Use 'all' or 'nsis'.`);
    }
    const stageDir = path.join(outDir, `nsis-${target}`);
    const stagedPayload = path.join(stageDir, "payload");
    fs.rmSync(stageDir, { recursive: true, force: true });
    copyTreeNoLinks(payloadDir, stagedPayload);

    const exeName = `Minnex.Node-${version}-windows-${arch}.exe`;
    const exePath = path.join(outDir, exeName);
    const nsiPath = path.join(stageDir, "minnex-node.nsi");
    const nsiText = buildNsisScript({ version, arch, payloadDir: stagedPayload, outExe: exePath });
    fs.writeFileSync(nsiPath, nsiText, "utf8");

    const nsisConfig = {
      format: "minnex.standalone-nsis/1",
      target,
      version,
      artifact: exeName,
      perMachine: false,
      allowElevation: false,
      requestExecutionLevel: "user",
      installDir: "%LOCALAPPDATA%\\Minnex\\Services\\node",
      clientMarker: "%LOCALAPPDATA%\\Minnex\\Services\\clients\\standalone.json",
      dependencies: [],
    };
    const configPath = path.join(stageDir, "nsis-config.json");
    fs.writeFileSync(configPath, `${JSON.stringify(nsisConfig, null, 2)}\n`, "utf8");

    if (!stageOnly) {
      runTool("makensis", [nsiPath]);
      results.push({ format: "nsis", artifact: exePath, sha256: sha256File(exePath), stageDir, configPath });
    } else {
      results.push({ format: "nsis", staged: true, nsiPath, configPath, stageDir, plannedArtifact: exePath });
    }
  } else if (osName === "osx") {
    if (format !== "all" && format !== "dmg") {
      throw new Error(`Unsupported format '${format}' for ${target}. Use 'all' or 'dmg'.`);
    }
    const stageDir = path.join(outDir, `dmg-${target}`);
    const dmgRoot = path.join(stageDir, "root");
    const appBundleDir = path.join(dmgRoot, "Minnex Node.app");
    const contentsDir = path.join(appBundleDir, "Contents");
    const macosDir = path.join(contentsDir, "MacOS");
    const resourcesDir = path.join(contentsDir, "Resources");
    fs.rmSync(stageDir, { recursive: true, force: true });
    fs.mkdirSync(macosDir, { recursive: true });
    fs.mkdirSync(resourcesDir, { recursive: true });
    // Ship the real minnex-node binary and sibling dylibs directly in Contents/MacOS/ so macOS Sequoia
    // attributes Local Network permission and the menu bar tray icon straight to Minnex Node.app, while
    // keeping non-code files (service.json, licenses/) in Contents/Resources/ per Apple bundle signing rules.
    const isBundleCodeEntry = (name, stat) =>
      !stat.isDirectory()
      && (name === manifest.command
        || name.endsWith(".dylib")
        || name.includes(".dylib.")
        || name.endsWith(".so")
        || name.endsWith(".node"));
    for (const entry of fs.readdirSync(payloadDir)) {
      const src = path.join(payloadDir, entry);
      const st = fs.lstatSync(src);
      const destDir = isBundleCodeEntry(entry, st) ? macosDir : resourcesDir;
      copyTreeNoLinks(src, path.join(destDir, entry));
    }
    const executablePath = path.join(macosDir, manifest.command);
    fs.chmodSync(executablePath, 0o755);

    const infoPlistPath = path.join(contentsDir, "Info.plist");
    fs.writeFileSync(infoPlistPath, buildMacOsInfoPlist({ version }), "utf8");

    const iconPath = path.join(resourcesDir, "MinnexNode.icns");
    fs.writeFileSync(iconPath, buildMacOsAppIconIcns());

    const applicationsLinkPath = path.join(dmgRoot, "Applications");
    let applicationsSymlinkCreated = false;
    try {
      fs.symlinkSync("/Applications", applicationsLinkPath);
      applicationsSymlinkCreated = true;
    } catch (err) {
      if (process.platform === "win32" && stageOnly && (err.code === "EPERM" || err.code === "EACCES")) {
        applicationsSymlinkCreated = false;
      } else {
        throw err;
      }
    }

    const dmgName = `Minnex.Node-${version}-macos-${arch}.dmg`;
    const dmgPath = path.join(outDir, dmgName);
    if (!stageOnly) {
      runTool("hdiutil", ["create", "-volname", `Minnex Node ${version}`, "-srcfolder", dmgRoot, "-ov", "-format", "UDZO", dmgPath]);
      results.push({
        format: "dmg",
        artifact: dmgPath,
        sha256: sha256File(dmgPath),
        stageDir,
        appBundleDir,
        infoPlistPath,
        executablePath,
        launcherPath: executablePath,
        iconPath,
        applicationsLinkPath,
      });
    } else {
      results.push({
        format: "dmg",
        staged: true,
        appBundleDir,
        infoPlistPath,
        executablePath,
        launcherPath: executablePath,
        iconPath,
        applicationsLinkPath,
        applicationsSymlinkCreated,
        dmgRoot,
        stageDir,
        plannedArtifact: dmgPath,
      });
    }
  } else if (osName === "linux") {
    const allowed = ["all", "deb", "rpm", "arch", "tar"];
    if (!allowed.includes(format)) {
      throw new Error(`Unsupported format '${format}' for ${target}. Use one of: ${allowed.join(", ")}.`);
    }
    const want = (kind) => format === "all" || format === kind;
    const systemdUnit = buildSystemdUserUnit(version);
    const launcherScript = buildPosixLauncherScript(version);
    const installScript = buildPosixInstallScript({
      version,
      platform: "linux",
      sourceDirExpression: '"/usr/lib/minnex-node"',
    });
    assertNoGuiDependencies(systemdUnit, "minnex-node.service");
    assertNoGuiDependencies(launcherScript, "usr/bin/minnex-node");
    assertNoGuiDependencies(installScript, "usr/bin/minnex-node-install");
    const linuxWrapperBytes =
      Buffer.byteLength(systemdUnit, "utf8")
      + Buffer.byteLength(launcherScript, "utf8")
      + Buffer.byteLength(installScript, "utf8");
    const linuxInstalledBytes = payloadBytes + linuxWrapperBytes;
    const linuxInstalledSizeKb = Math.max(1, Math.ceil(linuxInstalledBytes / 1024));

    if (want("tar")) {
      const tarStage = path.join(outDir, `tar-${target}`);
      const folderName = `minnex-node-${version}-${target}`;
      const tarRoot = path.join(tarStage, folderName);
      fs.rmSync(tarStage, { recursive: true, force: true });
      copyTreeNoLinks(payloadDir, tarRoot);
      const tarInstaller = buildPosixInstallScript({
        version,
        platform: "linux",
        sourceDirExpression: '"$(cd "$(dirname "$0")" && pwd)"',
      });
      fs.writeFileSync(path.join(tarRoot, "install.sh"), tarInstaller, "utf8");
      fs.chmodSync(path.join(tarRoot, "install.sh"), 0o755);

      const tarball = path.join(outDir, `${folderName}-standalone.tar.gz`);
      if (!stageOnly) {
        runTool(tarProgram(), ["-czf", tarball, "-C", tarStage, folderName]);
        results.push({ format: "tar", artifact: tarball, sha256: sha256File(tarball), stageDir: tarStage });
      } else {
        results.push({ format: "tar", staged: true, stageDir: tarStage, plannedArtifact: tarball });
      }
    }

    if (want("deb")) {
      const debArch = arch === "arm64" ? "arm64" : "amd64";
      const debStage = path.join(outDir, `deb-${target}`);
      fs.rmSync(debStage, { recursive: true, force: true });
      copyTreeNoLinks(payloadDir, path.join(debStage, "usr", "lib", "minnex-node"));
      fs.chmodSync(path.join(debStage, "usr", "lib", "minnex-node", manifest.command), 0o755);
      fs.mkdirSync(path.join(debStage, "usr", "bin"), { recursive: true });
      fs.writeFileSync(path.join(debStage, "usr", "bin", "minnex-node"), launcherScript, "utf8");
      fs.chmodSync(path.join(debStage, "usr", "bin", "minnex-node"), 0o755);
      fs.writeFileSync(path.join(debStage, "usr", "bin", "minnex-node-install"), installScript, "utf8");
      fs.chmodSync(path.join(debStage, "usr", "bin", "minnex-node-install"), 0o755);
      fs.mkdirSync(path.join(debStage, "usr", "lib", "systemd", "user"), { recursive: true });
      fs.writeFileSync(path.join(debStage, "usr", "lib", "systemd", "user", "minnex-node.service"), systemdUnit, "utf8");

      const debianDir = path.join(debStage, "DEBIAN");
      fs.mkdirSync(debianDir, { recursive: true });
      const control = buildDebianControl({ version, debArch, installedSizeKb: linuxInstalledSizeKb });
      assertNoGuiDependencies(control, "DEBIAN/control");
      fs.writeFileSync(path.join(debianDir, "control"), control, "utf8");
      const postinst = "#!/usr/bin/env sh\nset -eu\nexit 0\n";
      fs.writeFileSync(path.join(debianDir, "postinst"), postinst, "utf8");
      fs.chmodSync(path.join(debianDir, "postinst"), 0o755);

      const debPath = path.join(outDir, `minnex-node_${version}_${debArch}.deb`);
      if (!stageOnly) {
        runTool("dpkg-deb", ["--root-owner-group", "--build", debStage, debPath]);
        results.push({ format: "deb", artifact: debPath, sha256: sha256File(debPath), stageDir: debStage });
      } else {
        results.push({ format: "deb", staged: true, stageDir: debStage, plannedArtifact: debPath });
      }
    }

    if (want("rpm")) {
      const rpmArch = arch === "arm64" ? "aarch64" : "x86_64";
      const rpmTarget = `${rpmArch}-linux`;
      const rpmStage = path.join(outDir, `rpm-${target}`);
      const rpmRoot = path.join(rpmStage, "root");
      fs.rmSync(rpmStage, { recursive: true, force: true });
      copyTreeNoLinks(payloadDir, path.join(rpmRoot, "usr", "lib", "minnex-node"));
      fs.chmodSync(path.join(rpmRoot, "usr", "lib", "minnex-node", manifest.command), 0o755);
      fs.mkdirSync(path.join(rpmRoot, "usr", "bin"), { recursive: true });
      fs.writeFileSync(path.join(rpmRoot, "usr", "bin", "minnex-node"), launcherScript, "utf8");
      fs.chmodSync(path.join(rpmRoot, "usr", "bin", "minnex-node"), 0o755);
      fs.writeFileSync(path.join(rpmRoot, "usr", "bin", "minnex-node-install"), installScript, "utf8");
      fs.chmodSync(path.join(rpmRoot, "usr", "bin", "minnex-node-install"), 0o755);
      fs.mkdirSync(path.join(rpmRoot, "usr", "lib", "systemd", "user"), { recursive: true });
      fs.writeFileSync(path.join(rpmRoot, "usr", "lib", "systemd", "user", "minnex-node.service"), systemdUnit, "utf8");
      fs.mkdirSync(path.join(rpmRoot, "usr", "lib", "firewalld", "services"), { recursive: true });
      fs.writeFileSync(path.join(rpmRoot, "usr", "lib", "firewalld", "services", "minnex-node.xml"), buildFirewalldServiceXml(), "utf8");

      const spec = buildRpmSpec({ version, rpmArch, stageRoot: rpmRoot });
      assertNoGuiDependencies(spec, "minnex-node.spec");
      const specPath = path.join(rpmStage, "minnex-node.spec");
      fs.writeFileSync(specPath, spec, "utf8");

      const rpmPath = path.join(outDir, `minnex-node-${version}-1.${rpmArch}.rpm`);
      if (!stageOnly) {
        const rpmTop = path.join(rpmStage, "rpmbuild");
        fs.mkdirSync(rpmTop, { recursive: true });
        runTool("rpmbuild", ["-bb", "--target", rpmTarget, "--define", `_topdir ${rpmTop}`, specPath]);
        const built = path.join(rpmTop, "RPMS", rpmArch, path.basename(rpmPath));
        fs.copyFileSync(built, rpmPath);
        results.push({ format: "rpm", artifact: rpmPath, sha256: sha256File(rpmPath), stageDir: rpmStage, specPath, rpmTarget });
      } else {
        results.push({ format: "rpm", staged: true, stageDir: rpmStage, specPath, rpmTarget, plannedArtifact: rpmPath });
      }
    }

    if (want("arch")) {
      const archName = arch === "arm64" ? "aarch64" : "x86_64";
      const archStage = path.join(outDir, `arch-${target}`);
      const pkgRoot = path.join(archStage, "pkg");
      fs.rmSync(archStage, { recursive: true, force: true });
      copyTreeNoLinks(payloadDir, path.join(pkgRoot, "usr", "lib", "minnex-node"));
      fs.chmodSync(path.join(pkgRoot, "usr", "lib", "minnex-node", manifest.command), 0o755);
      fs.mkdirSync(path.join(pkgRoot, "usr", "bin"), { recursive: true });
      fs.writeFileSync(path.join(pkgRoot, "usr", "bin", "minnex-node"), launcherScript, "utf8");
      fs.chmodSync(path.join(pkgRoot, "usr", "bin", "minnex-node"), 0o755);
      fs.writeFileSync(path.join(pkgRoot, "usr", "bin", "minnex-node-install"), installScript, "utf8");
      fs.chmodSync(path.join(pkgRoot, "usr", "bin", "minnex-node-install"), 0o755);
      fs.mkdirSync(path.join(pkgRoot, "usr", "lib", "systemd", "user"), { recursive: true });
      fs.writeFileSync(path.join(pkgRoot, "usr", "lib", "systemd", "user", "minnex-node.service"), systemdUnit, "utf8");

      const pkgInfo = buildArchPkginfo({ version, arch, installedSizeBytes: linuxInstalledBytes });
      assertNoGuiDependencies(pkgInfo, ".PKGINFO");
      fs.writeFileSync(path.join(pkgRoot, ".PKGINFO"), pkgInfo, "utf8");

      const tarballName = `minnex-node-${version}-${target}.tar.gz`;
      const siblingTarball = path.join(path.dirname(payloadDir), tarballName);
      let tarballSha256;
      if (fs.existsSync(siblingTarball)) {
        tarballSha256 = sha256File(siblingTarball);
      } else {
        const tempTar = path.join(archStage, tarballName);
        runTool(tarProgram(), ["-czf", tempTar, "-C", path.dirname(payloadDir), path.basename(payloadDir)]);
        tarballSha256 = sha256File(tempTar);
      }
      const pkgbuild = buildArchPkgbuild({ version, arch, tarballName, tarballSha256 });
      assertNoGuiDependencies(pkgbuild, "PKGBUILD");
      const pkgbuildPath = path.join(outDir, `PKGBUILD-${target}`);
      fs.writeFileSync(pkgbuildPath, pkgbuild, "utf8");

      const pkgPath = path.join(outDir, `minnex-node-bin-${version}-1-${archName}.pkg.tar.zst`);
      if (!stageOnly) {
        runTool(tarProgram(), ["--zstd", "-cf", pkgPath, "-C", pkgRoot, ".PKGINFO", "usr"]);
        results.push({ format: "arch", artifact: pkgPath, sha256: sha256File(pkgPath), pkgbuildPath, stageDir: archStage });
      } else {
        results.push({ format: "arch", staged: true, pkgbuildPath, stageDir: archStage, plannedArtifact: pkgPath });
      }
    }
  }

  return { target, version, results };
}

const isMain = process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url);
if (isMain) {
  const { values } = parseArgs({
    options: {
      target: { type: "string" },
      from: { type: "string" },
      out: { type: "string" },
      format: { type: "string", default: "all" },
      "stage-only": { type: "boolean", default: false },
    },
  });
  if (!values.target || !values.from || !values.out) {
    console.error(
      "Usage: node tools/package-standalone.mjs --target <target> --from <payload-dir> --out <out-dir> [--format all|nsis|dmg|deb|rpm|arch|tar] [--stage-only]"
    );
    process.exit(2);
  }
  try {
    const output = buildStandalonePackages({
      target: values.target,
      from: values.from,
      out: values.out,
      format: values.format,
      stageOnly: values["stage-only"],
    });
    console.log(JSON.stringify(output, null, 2));
  } catch (err) {
    console.error(err.message);
    process.exit(1);
  }
}
