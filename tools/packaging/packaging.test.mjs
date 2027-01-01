import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import {
  copyTreeNoLinks,
  installStandalonePayload,
  listFilesNoLinks,
  readServiceManifest,
  SERVICES_CLIENT_FORMAT,
  SERVICES_FOLDER_FORMAT,
  SERVICES_MARKER,
  stageOsxX64OnnxRuntime,
  TARGETS,
  uninstallStandalonePayload,
} from "./common.mjs";
import {
  assertNoGuiDependencies,
  buildArchPkgbuild,
  buildDebianControl,
  buildMacOsAppIconIcns,
  buildMacOsAppLauncher,
  buildMacOsInfoPlist,
  buildNsisScript,
  buildPosixLauncherScript,
  buildRpmSpec,
  buildStandalonePackages,
  opticalStrokeHalfWidth,
} from "../package-standalone.mjs";

const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", "..");
const standaloneCli = path.join(repo, "tools", "package-standalone.mjs");

function resolvePosixSh() {
  const candidates = ["sh", "/bin/sh"];
  if (process.platform === "win32" && process.env.ProgramFiles) {
    candidates.push(
      path.join(process.env.ProgramFiles, "Git", "bin", "sh.exe"),
      path.join(process.env.ProgramFiles, "Git", "usr", "bin", "sh.exe")
    );
  }
  for (const candidate of candidates) {
    if (path.isAbsolute(candidate) && !fs.existsSync(candidate)) {
      continue;
    }
    const probe = spawnSync(candidate, ["-c", "exit 0"], { encoding: "utf8" });
    if (probe.status === 0) {
      return candidate;
    }
  }
  return null;
}

function toPosixPath(shBin, hostPath) {
  if (process.platform !== "win32") {
    return hostPath;
  }
  const dir = fs.existsSync(hostPath) && fs.statSync(hostPath).isDirectory() ? hostPath : path.dirname(hostPath);
  const cyg = spawnSync(shBin, ["-c", 'cd "$1" && pwd', "sh", dir], { encoding: "utf8" });
  if (cyg.status === 0 && cyg.stdout.trim()) {
    const posixDir = cyg.stdout.trim();
    return dir === hostPath ? posixDir : `${posixDir}/${path.basename(hostPath)}`;
  }
  return hostPath.replace(/\\/g, "/");
}

function tarProgram() {
  if (process.platform !== "win32") return "tar";
  const root = process.env.SystemRoot ?? process.env.windir;
  if (!root) throw new Error("SystemRoot is not set.");
  return path.join(root, "System32", "tar.exe");
}

let cachedWin32ShimExe = null;

function getWin32ShimExe() {
  if (cachedWin32ShimExe && fs.existsSync(cachedWin32ShimExe)) {
    return cachedWin32ShimExe;
  }
  const windir = process.env.SystemRoot ?? process.env.windir;
  if (!windir) throw new Error("SystemRoot is not set.");
  const csc = path.join(windir, "Microsoft.NET", "Framework64", "v4.0.30319", "csc.exe");
  const shimDir = fs.mkdtempSync(path.join(os.tmpdir(), "minnex-win32-shim-"));
  const csFile = path.join(shimDir, "Shim.cs");
  const exeFile = path.join(shimDir, "shim.exe");
  const nodeLiteral = JSON.stringify(process.execPath);
  const csSource = `
using System;
using System.Diagnostics;
using System.IO;
using System.Text;

static class Program {
  static string QuoteArg(string arg) {
    if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\\t', '\\n', '\\v', '"' }) < 0) return arg;
    var sb = new StringBuilder();
    sb.Append('"');
    for (int i = 0; i < arg.Length; i++) {
      int bs = 0;
      while (i < arg.Length && arg[i] == '\\\\') { bs++; i++; }
      if (i == arg.Length) { sb.Append('\\\\', bs * 2); break; }
      if (arg[i] == '"') { sb.Append('\\\\', bs * 2 + 1); sb.Append('"'); }
      else { sb.Append('\\\\', bs); sb.Append(arg[i]); }
    }
    sb.Append('"');
    return sb.ToString();
  }
  static int Main(string[] args) {
    string self = Process.GetCurrentProcess().MainModule.FileName;
    string dir = Path.GetDirectoryName(self);
    string stem = Path.GetFileNameWithoutExtension(self);
    string script = Path.Combine(dir, stem + "-tool.mjs");
    var cmd = new StringBuilder();
    cmd.Append(QuoteArg(script));
    foreach (string a in args) { cmd.Append(' '); cmd.Append(QuoteArg(a)); }
    var psi = new ProcessStartInfo(${nodeLiteral}, cmd.ToString()) { UseShellExecute = false };
    using (var p = Process.Start(psi)) { p.WaitForExit(); return p.ExitCode; }
  }
}
`;
  fs.writeFileSync(csFile, csSource, "utf8");
  const compile = spawnSync(csc, ["/nologo", "/optimize+", `/out:${exeFile}`, csFile], { encoding: "utf8" });
  if (compile.status !== 0) {
    throw new Error(`csc.exe shim build failed: ${compile.stderr || compile.stdout}`);
  }
  cachedWin32ShimExe = exeFile;
  process.on("exit", () => {
    try {
      fs.rmSync(shimDir, { recursive: true, force: true });
    } catch {
      // Best-effort temp cleanup.
    }
  });
  return exeFile;
}

function writeCrossPlatformNodeTool(binDir, name, scriptBody) {
  const jsPath = path.join(binDir, `${name}-tool.mjs`);
  fs.writeFileSync(jsPath, scriptBody, "utf8");
  if (process.platform === "win32") {
    const exePath = path.join(binDir, `${name}.exe`);
    fs.copyFileSync(getWin32ShimExe(), exePath);
    return exePath;
  }
  const shPath = path.join(binDir, name);
  fs.writeFileSync(shPath, `#!/usr/bin/env sh\nexec "${process.execPath}" "${jsPath}" "$@"\n`, "utf8");
  fs.chmodSync(shPath, 0o755);
  return shPath;
}

/**
 * Tokenizes one active NSIS 3 script line using NSIS quote rules (", ', `), where
 * embedded quotes inside a quoted token must use $\", $\', or $\` rather than C-style \".
 */
function tokenizeNsisLine(rawLine, lineNumber) {
  const trimmed = rawLine.trim();
  if (!trimmed || trimmed.startsWith(";") || trimmed.startsWith("#")) {
    return [];
  }
  const tokens = [];
  let i = 0;
  while (i < trimmed.length) {
    while (i < trimmed.length && /\s/.test(trimmed[i])) i++;
    if (i >= trimmed.length || trimmed[i] === ";" || trimmed[i] === "#") break;
    const quote = trimmed[i] === '"' || trimmed[i] === "'" || trimmed[i] === "`" ? trimmed[i] : null;
    if (quote) {
      i++;
      let value = "";
      let closed = false;
      while (i < trimmed.length) {
        if (trimmed[i] === "$" && trimmed[i + 1] === "\\" && trimmed[i + 2] === quote) {
          value += quote;
          i += 3;
          continue;
        }
        if (trimmed[i] === quote) {
          i++;
          closed = true;
          if (i < trimmed.length && !/\s/.test(trimmed[i]) && trimmed[i] !== ";" && trimmed[i] !== "#") {
            throw new Error(`Line ${lineNumber}: unexpected character '${trimmed[i]}' immediately after closing quote (invalid C-style quote escape?).`);
          }
          break;
        }
        value += trimmed[i++];
      }
      if (!closed) {
        throw new Error(`Line ${lineNumber}: unterminated ${quote} string.`);
      }
      tokens.push(value);
    } else {
      let value = "";
      while (i < trimmed.length && !/\s/.test(trimmed[i])) {
        value += trimmed[i++];
      }
      tokens.push(value);
    }
  }
  return tokens;
}

function validateNsis3Script(nsiText) {
  const validPages = new Set(["license", "components", "directory", "instfiles", "uninstConfirm", "custom"]);
  const validUninstPages = new Set(["license", "components", "directory", "instfiles", "uninstConfirm", "custom"]);
  const exactArity = new Map([
    ["Name", 1],
    ["OutFile", 1],
    ["RequestExecutionLevel", 1],
    ["InstallDir", 1],
    ["WriteUninstaller", 1],
    ["WriteRegStr", 4],
    ["WriteRegDWORD", 4],
    ["DeleteRegKey", 2],
    ["FileOpen", 3],
    ["FileWrite", 2],
    ["FileClose", 1],
    ["CreateDirectory", 1],
    ["SetOutPath", 1],
  ]);

  let outFile = null;
  const lines = nsiText.split(/\r?\n/);
  for (let idx = 0; idx < lines.length; idx++) {
    const lineNumber = idx + 1;
    const tokens = tokenizeNsisLine(lines[idx], lineNumber);
    if (tokens.length === 0) continue;
    const [op, ...args] = tokens;
    if (op.endsWith(":")) continue;

    if (exactArity.has(op) && args.length !== exactArity.get(op)) {
      throw new Error(`Line ${lineNumber}: ${op} expects ${exactArity.get(op)} parameters, got ${args.length}.`);
    }
    if (op === "Page") {
      if (args.length < 1 || !validPages.has(args[0])) {
        throw new Error(`Line ${lineNumber}: invalid Page type '${args[0] ?? ""}'.`);
      }
    }
    if (op === "UninstPage") {
      if (args.length < 1 || !validUninstPages.has(args[0])) {
        throw new Error(`Line ${lineNumber}: invalid UninstPage type '${args[0] ?? ""}'.`);
      }
    }
    if (op === "OutFile") {
      outFile = args[0];
    }
  }
  if (!outFile) {
    throw new Error("NSIS script missing OutFile directive.");
  }
  return { outFile };
}

function makeTempDir(prefix = "minnex-pkg-test-") {
  return fs.mkdtempSync(path.join(os.tmpdir(), prefix));
}

function makeFakePayload(dir, target, version = "0.1.0") {
  const windows = target.startsWith("win-");
  const command = windows ? "minnex-node.exe" : "minnex-node";
  fs.mkdirSync(path.join(dir, "licenses"), { recursive: true });
  fs.writeFileSync(path.join(dir, command), "fake-binary");
  fs.writeFileSync(path.join(dir, "licenses", "LICENSE"), "AGPL-3.0-or-later\n");
  fs.writeFileSync(path.join(dir, "licenses", "LICENSING.md"), "Licensing\n");
  fs.writeFileSync(
    path.join(dir, "service.json"),
    `${JSON.stringify({ format: "minnex.service/1", app: "node", version, command, args: [] }, null, 2)}\n`
  );
  return { command, version };
}

test("all six publish profiles exist with self-contained single-file settings", () => {
  const profilesDir = path.join(repo, "src", "Minnex.Node.Host", "Properties", "PublishProfiles");
  const found = fs
    .readdirSync(profilesDir)
    .filter((f) => f.endsWith(".pubxml"))
    .map((f) => f.slice(0, -".pubxml".length))
    .sort();
  assert.deepEqual(found, [...TARGETS].sort());

  for (const target of TARGETS) {
    const xml = fs.readFileSync(path.join(profilesDir, `${target}.pubxml`), "utf8");
    assert.match(xml, new RegExp(`<RuntimeIdentifier>${target}</RuntimeIdentifier>`));
    assert.match(xml, /<SelfContained>true<\/SelfContained>/);
    assert.match(xml, /<PublishSingleFile>true<\/PublishSingleFile>/);
    assert.match(xml, /<IncludeNativeLibrariesForSelfExtract>false<\/IncludeNativeLibrariesForSelfExtract>/);
    assert.match(xml, /<DebugType>embedded<\/DebugType>/);
  }

  const csproj = fs.readFileSync(path.join(repo, "src", "Minnex.Node.Host", "Minnex.Node.Host.csproj"), "utf8");
  for (const target of TARGETS) {
    assert.ok(csproj.includes(target), `Minnex.Node.Host.csproj should include ${target}`);
  }
});

test("stageOsxX64OnnxRuntime verifies exact SHA-256 and copies MIT notices", () => {
  const tmp = makeTempDir();
  try {
    const dylibSrc = path.join(tmp, "source-libonnxruntime.dylib");
    const content = Buffer.from("mach-o-x86_64-ort-placeholder");
    fs.writeFileSync(dylibSrc, content);
    const sha256 = createHash("sha256").update(content).digest("hex");
    const licenseSrc = path.join(tmp, "LICENSE");
    const noticesSrc = path.join(tmp, "ThirdPartyNotices.txt");
    fs.writeFileSync(licenseSrc, "MIT License\n");
    fs.writeFileSync(noticesSrc, "Third party notices\n");

    const folder = path.join(tmp, "out");
    const licensesDir = path.join(folder, "licenses");
    fs.mkdirSync(folder, { recursive: true });

    const staged = stageOsxX64OnnxRuntime({
      folder,
      licensesDir,
      ortPath: dylibSrc,
      expectedSha256: sha256,
      ortLicensePath: licenseSrc,
      ortNoticesPath: noticesSrc,
    });
    assert.equal(staged.sha256, sha256);
    assert.ok(fs.existsSync(path.join(folder, "libonnxruntime.dylib")));
    assert.equal(fs.readFileSync(path.join(licensesDir, "onnxruntime-LICENSE.txt"), "utf8"), "MIT License\n");
    assert.equal(fs.readFileSync(path.join(licensesDir, "onnxruntime-ThirdPartyNotices.txt"), "utf8"), "Third party notices\n");

    // Negative cases: missing path, missing/bad pin, mismatched digest.
    assert.throws(() => stageOsxX64OnnxRuntime({ folder, licensesDir, ortPath: null, expectedSha256: sha256 }), /requires a SHA-256-verified/);
    assert.throws(() => stageOsxX64OnnxRuntime({ folder, licensesDir, ortPath: dylibSrc, expectedSha256: "" }), /64-character lowercase hex/);
    assert.throws(() => stageOsxX64OnnxRuntime({ folder, licensesDir, ortPath: dylibSrc, expectedSha256: "0".repeat(64) }), /SHA-256 mismatch/);
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test("readServiceManifest and copyTreeNoLinks reject traversal and invalid manifests", () => {
  const tmp = makeTempDir();
  try {
    const dir = path.join(tmp, "bad");
    fs.mkdirSync(dir, { recursive: true });
    fs.writeFileSync(path.join(tmp, "escape.exe"), "x");
    fs.writeFileSync(
      path.join(dir, "service.json"),
      JSON.stringify({ format: "minnex.service/1", app: "node", version: "0.1.0", command: "../escape.exe", args: [] })
    );
    assert.throws(() => readServiceManifest(dir, "node", "0.1.0"), /escapes the service folder/);

    fs.writeFileSync(
      path.join(dir, "service.json"),
      JSON.stringify({ format: "minnex.service/1", app: "node", version: "0.1.0", command: "/bin/sh", args: [] })
    );
    assert.throws(() => readServiceManifest(dir, "node", "0.1.0"), /relative path/);

    const winDriveCmd = `${"C"}:${"\\"}System32${"\\"}cmd.exe`;
    fs.writeFileSync(
      path.join(dir, "service.json"),
      JSON.stringify({ format: "minnex.service/1", app: "node", version: "0.1.0", command: winDriveCmd, args: [] })
    );
    assert.throws(() => readServiceManifest(dir, "node", "0.1.0"), /relative path/);

    // Malformed payloads must fail loudly rather than manufacturing empty arrays or defaults.
    const validCmd = "minnex-node";
    fs.writeFileSync(path.join(dir, validCmd), "ok");
    fs.writeFileSync(
      path.join(dir, "service.json"),
      JSON.stringify({ format: "minnex.service/1", app: "node", version: "0.1.0", command: validCmd })
    );
    assert.throws(() => readServiceManifest(dir, "node", "0.1.0"), /args must be an array of strings/);

    fs.writeFileSync(
      path.join(dir, "service.json"),
      JSON.stringify({ format: "minnex.service/1", app: "node", version: "0.1.0", command: validCmd, args: [42] })
    );
    assert.throws(() => readServiceManifest(dir, "node", "0.1.0"), /args must be an array of strings/);

    fs.writeFileSync(
      path.join(dir, "service.json"),
      JSON.stringify({ format: "minnex.service/1", app: "node", version: "0.1.0-β", command: validCmd, args: [] })
    );
    assert.throws(() => readServiceManifest(dir, "node"), /semantic version/);

    fs.writeFileSync(path.join(dir, "service.json"), "{truncated");
    assert.throws(() => readServiceManifest(dir, "node"), /invalid JSON/);

    // Directory junction / symlink escape rejection before copying or staging.
    const outsideDir = path.join(tmp, "outside");
    fs.mkdirSync(outsideDir, { recursive: true });
    fs.writeFileSync(path.join(outsideDir, "minnex-node"), "outside-bin");

    const juncPayload = path.join(tmp, "junction-payload");
    fs.mkdirSync(juncPayload, { recursive: true });
    let junctionCreated = false;
    try {
      fs.symlinkSync(
        outsideDir,
        path.join(juncPayload, "sub"),
        process.platform === "win32" ? "junction" : "dir"
      );
      junctionCreated = true;
    } catch {
      // Restricted sandbox disallowing directory links.
    }
    if (junctionCreated) {
      fs.writeFileSync(
        path.join(juncPayload, "service.json"),
        JSON.stringify({ format: "minnex.service/1", app: "node", version: "0.1.0", command: "sub/minnex-node", args: [] })
      );
      assert.throws(() => readServiceManifest(juncPayload, "node", "0.1.0"), /escapes the service folder|is a link/);
      assert.throws(() => copyTreeNoLinks(juncPayload, path.join(tmp, "copied-junc")), /is a link/);
      assert.throws(() => listFilesNoLinks(juncPayload), /is a link/);
    }

    // Symlink rejection when OS allows creating symlinks.
    const symDir = path.join(tmp, "sym");
    fs.mkdirSync(symDir, { recursive: true });
    fs.writeFileSync(path.join(symDir, "real.txt"), "ok");
    let linked = false;
    try {
      fs.symlinkSync(path.join(symDir, "real.txt"), path.join(symDir, "link.txt"));
      linked = true;
    } catch {
      // Unprivileged Windows environments without Developer Mode cannot create file symlinks.
    }
    if (linked) {
      assert.throws(() => copyTreeNoLinks(symDir, path.join(tmp, "copied")), /is a link/);
      assert.throws(() => listFilesNoLinks(symDir), /is a link/);
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test("installStandalonePayload and uninstallStandalonePayload coexist cleanly with desktop apps", () => {
  const tmp = makeTempDir();
  try {
    const payload = path.join(tmp, "payload");
    makeFakePayload(payload, "win-x64", "0.1.0");
    const servicesDir = path.join(tmp, "Services");

    // 1. Fresh install writes marker, stable Services/node payload, and standalone client record.
    const installed = installStandalonePayload({ payloadDir: payload, servicesDir, version: "0.1.0" });
    assert.equal(installed.installed, true);
    assert.equal(installed.serviceDir, path.join(servicesDir, "node"));
    assert.equal(
      JSON.parse(fs.readFileSync(path.join(servicesDir, SERVICES_MARKER), "utf8")).format,
      SERVICES_FOLDER_FORMAT
    );
    const client = JSON.parse(fs.readFileSync(path.join(servicesDir, "clients", "standalone.json"), "utf8"));
    assert.equal(client.format, SERVICES_CLIENT_FORMAT);
    assert.equal(client.app, "standalone");
    assert.equal(client.services.node, "0.1.0");
    assert.equal(client.program, path.join(servicesDir, "node", "minnex-node.exe"));
    assert.ok(fs.existsSync(client.program));

    // Upgrade swaps Services/node in place without creating version subfolders.
    const payloadV2 = path.join(tmp, "payload-v2");
    makeFakePayload(payloadV2, "win-x64", "0.2.0");
    const upgraded = installStandalonePayload({ payloadDir: payloadV2, servicesDir, version: "0.2.0" });
    assert.equal(upgraded.installed, true);
    assert.equal(readServiceManifest(path.join(servicesDir, "node"), "node").version, "0.2.0");
    assert.equal(fs.existsSync(path.join(servicesDir, "node", "0.1.0")), false);
    assert.equal(fs.existsSync(path.join(servicesDir, "node", "0.2.0")), false);

    // 2. Coexistence: register a live desktop app client (photos.json).
    const photosProgram = path.join(tmp, "Minnex.Photos.exe");
    fs.writeFileSync(photosProgram, "desktop-app");
    fs.writeFileSync(
      path.join(servicesDir, "clients", "photos.json"),
      JSON.stringify({
        format: SERVICES_CLIENT_FORMAT,
        app: "photos",
        productName: "Minnex Photos",
        version: "0.2.0",
        program: photosProgram,
        services: { node: "0.2.0" },
        updatedAt: "2026-12-15T00:00:00Z",
      })
    );

    // Uninstalling standalone while photos is present removes standalone.json but keeps Services/node.
    const partialUninstall = uninstallStandalonePayload({ servicesDir, version: "0.2.0" });
    assert.equal(partialUninstall.removedClient, true);
    assert.equal(partialUninstall.removedService, false);
    assert.deepEqual(partialUninstall.remainingClients, ["photos"]);
    assert.ok(fs.existsSync(path.join(servicesDir, "node", "service.json")));

    // 3. Reinstall standalone, remove photos program, then uninstall standalone -> removes Services/node.
    installStandalonePayload({ payloadDir: payloadV2, servicesDir, version: "0.2.0" });
    fs.unlinkSync(photosProgram);
    const fullUninstall = uninstallStandalonePayload({ servicesDir, version: "0.2.0" });
    assert.equal(fullUninstall.removedClient, true);
    assert.equal(fullUninstall.removedService, true);
    assert.deepEqual(fullUninstall.remainingClients, []);
    assert.equal(fs.existsSync(path.join(servicesDir, "node")), false);

    // 4. Negative cases: foreign non-empty folder without marker, forged marker, relative path.
    const foreign = path.join(tmp, "Foreign");
    fs.mkdirSync(foreign, { recursive: true });
    fs.writeFileSync(path.join(foreign, "user-file.txt"), "keep me");
    assert.throws(() => installStandalonePayload({ payloadDir: payload, servicesDir: foreign }), /lacks|no minnex-services\.json/);

    const forged = path.join(tmp, "Forged");
    fs.mkdirSync(forged, { recursive: true });
    fs.writeFileSync(path.join(forged, SERVICES_MARKER), JSON.stringify({ format: "forged/1" }));
    assert.throws(() => installStandalonePayload({ payloadDir: payload, servicesDir: forged }), /expected 'minnex\.services-folder\/1'/);

    assert.throws(() => installStandalonePayload({ payloadDir: payload, servicesDir: "relative/services" }), /must be an absolute path/);
    assert.throws(() => uninstallStandalonePayload({ servicesDir, version: "../.." }), /semantic version/);
    assert.equal(fs.existsSync(path.join(servicesDir, "services.lock")), false);
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test("buildStandalonePackages stages Electron-free packages for all six targets and rejects unsupported targets", () => {
  const tmp = makeTempDir();
  try {
    for (const target of TARGETS) {
      const payload = path.join(tmp, `payload-${target}`);
      makeFakePayload(payload, target, "0.1.0");
      const out = path.join(tmp, `out-${target}`);
      const res = buildStandalonePackages({ target, from: payload, out, format: "all", stageOnly: true });
      assert.equal(res.target, target);
      assert.equal(res.version, "0.1.0");

      if (target.startsWith("win-")) {
        const nsis = res.results.find((r) => r.format === "nsis");
        assert.ok(nsis);
        const cfg = JSON.parse(fs.readFileSync(nsis.configPath, "utf8"));
        assert.equal(cfg.perMachine, false);
        assert.equal(cfg.allowElevation, false);
        assert.equal(cfg.requestExecutionLevel, "user");
        assert.equal(cfg.installDir, "%LOCALAPPDATA%\\Minnex\\Services\\node");
        assert.equal(cfg.clientMarker, "%LOCALAPPDATA%\\Minnex\\Services\\clients\\standalone.json");
        const nsi = fs.readFileSync(nsis.nsiPath, "utf8");
        assert.match(nsi, /RequestExecutionLevel user/);
        assert.match(nsi, /^UninstPage uninstConfirm$/m);
        assert.doesNotMatch(nsi, /^UninstPage confirm$/m);
        assert.ok(
          nsi.includes('"UninstallString" "$\\"$INSTDIR\\uninstall-standalone.exe$\\""'),
          "NSIS UninstallString must escape embedded double quotes with $\\\""
        );
        assert.ok(
          !nsi.includes('"\\"$INSTDIR'),
          "NSIS UninstallString must not use C-style \\\" quote escaping"
        );
        validateNsis3Script(nsi);
        assert.doesNotMatch(nsi, /HKLM/);
        assert.match(nsi, /InstallDir "\$LOCALAPPDATA\\Minnex\\Services\\node"/);
        assert.doesNotMatch(nsi, /\$LOCALAPPDATA\\Minnex\\Services\\node\\0\.1\.0/);
        assert.match(nsi, /WriteUninstaller "\$INSTDIR\.partial\\uninstall-standalone\.exe"\r?\n\s+SetOutPath "\$0"\r?\n\s+nsExec::Exec.*taskkill\.exe.*minnex-node\.exe/);
        assert.match(nsi, /Rename "\$INSTDIR\.partial" "\$INSTDIR"/);
        assert.doesNotMatch(nsi, /Programs\\Minnex\\Services/);
        assert.match(nsi, /minnex\.services-folder\/1/);
        assert.match(nsi, /minnex\.services-client\/1/);
        assert.match(nsi, /EscapeJsonPath/);
        assert.match(nsi, /\$LOCALAPPDATA\\Minnex\\bin\\minnex-node\.cmd/);
        assert.match(nsi, /@echo off\$\\r\$\\n"\$INSTDIR\\minnex-node\.exe" %\*\$\\r\$\\n/);
        assert.match(nsi, /\$INSTDIR\\minnex-node-launch\.vbs/);
        assert.match(nsi, /CreateObject\("WScript\.Shell"\)\.Run """\$INSTDIR\\minnex-node\.exe"" open", 0, False/);
        assert.match(nsi, /CreateShortcut "\$SMPROGRAMS\\Minnex Node\.lnk" "\$SYSDIR\\wscript\.exe"/);
        assert.match(nsi, /Delete "\$SMPROGRAMS\\Minnex Node\.lnk"/);
        assert.match(nsi, /Delete "\$INSTDIR\\minnex-node-launch\.vbs"/);
        assert.match(nsi, /Function AddToUserPath/);
        assert.match(nsi, /ClearErrors/);
        assert.match(nsi, /IfErrors 0 check_existing/);
        assert.match(nsi, /advapi32::RegGetValueW/);
        assert.match(nsi, /IfErrors done_remove/);
        assert.match(nsi, /Function un\.RemoveFromUserPath/);
        assert.match(nsi, /WriteRegExpandStr HKCU "Environment" "Path"/);
        assert.match(nsi, /SendMessageTimeout\(p 0xffff, i 0x001A, p 0, t "Environment"/);
        assert.match(nsi, /Delete "\$LOCALAPPDATA\\Minnex\\bin\\minnex-node\.cmd"/);
        assert.match(nsi, /RMDir "\$LOCALAPPDATA\\Minnex\\bin"/);
      } else if (target.startsWith("osx-")) {
        const dmg = res.results.find((r) => r.format === "dmg");
        assert.ok(dmg);
        const dmgEntries = fs.readdirSync(dmg.dmgRoot).sort();
        const expectedEntries = dmg.applicationsSymlinkCreated ? ["Applications", "Minnex Node.app"] : ["Minnex Node.app"];
        assert.deepEqual(dmgEntries, expectedEntries);
        assert.equal(fs.existsSync(path.join(dmg.dmgRoot, "Install Minnex Node.command")), false);
        assert.equal(fs.existsSync(path.join(dmg.dmgRoot, "README.txt")), false);
        assert.equal(fs.existsSync(path.join(dmg.dmgRoot, "Minnex.Node")), false);
        const plist = fs.readFileSync(dmg.infoPlistPath, "utf8");
        assert.match(plist, /<key>CFBundleIdentifier<\/key>\s*<string>app\.minnex\.node<\/string>/);
        assert.match(plist, /<key>CFBundleExecutable<\/key>\s*<string>minnex-node<\/string>/);
        assert.match(plist, /<key>LSUIElement<\/key>\s*<true\/>/);
        assert.match(plist, /<key>NSLocalNetworkUsageDescription<\/key>\s*<string>Minnex Node connects to paired computers on your home network/);
        assert.match(plist, /<key>NSBonjourServices<\/key>\s*<array>\s*<string>_minnex\._tcp<\/string>\s*<\/array>/);
        assert.ok(fs.existsSync(path.join(dmg.appBundleDir, "Contents", "MacOS", "minnex-node")));
        assert.equal(fs.existsSync(path.join(dmg.appBundleDir, "Contents", "MacOS", "service.json")), false);
        assert.equal(fs.existsSync(path.join(dmg.appBundleDir, "Contents", "MacOS", "licenses")), false);
        assert.ok(fs.existsSync(path.join(dmg.appBundleDir, "Contents", "Resources", "service.json")));
        assert.ok(fs.existsSync(path.join(dmg.appBundleDir, "Contents", "Resources", "licenses", "LICENSE")));
        assert.equal(fs.existsSync(path.join(dmg.appBundleDir, "Contents", "MacOS", "minnex-node-app")), false);
        assert.ok(fs.existsSync(dmg.iconPath));
      } else {
        const formats = res.results.map((r) => r.format).sort();
        assert.deepEqual(formats, ["arch", "deb", "rpm", "tar"]);
        const expectedLauncher = buildPosixLauncherScript("0.1.0");

        const deb = res.results.find((r) => r.format === "deb");
        const control = fs.readFileSync(path.join(deb.stageDir, "DEBIAN", "control"), "utf8");
        assertNoGuiDependencies(control, "deb control");
        assert.ok(fs.existsSync(path.join(deb.stageDir, "usr", "lib", "systemd", "user", "minnex-node.service")));
        const debLauncher = fs.readFileSync(path.join(deb.stageDir, "usr", "bin", "minnex-node"), "utf8");
        assert.equal(debLauncher, expectedLauncher);
        assertNoGuiDependencies(debLauncher, "deb usr/bin/minnex-node");

        const rpm = res.results.find((r) => r.format === "rpm");
        const spec = fs.readFileSync(rpm.specPath, "utf8");
        assertNoGuiDependencies(spec, "rpm spec");
        assert.doesNotMatch(spec, /^BuildArch:/m);
        assert.match(spec, /^\/usr\/bin\/minnex-node$/m);
        assert.match(spec, /^\/usr\/bin\/minnex-node-install$/m);
        assert.equal(rpm.rpmTarget, target === "linux-arm64" ? "aarch64-linux" : "x86_64-linux");
        assert.ok(fs.existsSync(path.join(rpm.stageDir, "root", "usr", "lib", "systemd", "user", "minnex-node.service")));
        assert.ok(fs.existsSync(path.join(rpm.stageDir, "root", "usr", "lib", "firewalld", "services", "minnex-node.xml")));
        const rpmLauncher = fs.readFileSync(path.join(rpm.stageDir, "root", "usr", "bin", "minnex-node"), "utf8");
        assert.equal(rpmLauncher, expectedLauncher);
        assertNoGuiDependencies(rpmLauncher, "rpm usr/bin/minnex-node");

        const archPkg = res.results.find((r) => r.format === "arch");
        const pkgbuild = fs.readFileSync(archPkg.pkgbuildPath, "utf8");
        assertNoGuiDependencies(pkgbuild, "PKGBUILD");
        assert.match(pkgbuild, /pkgname=minnex-node-bin/);
        assert.match(pkgbuild, /sha256sums_(x86_64|aarch64)=\('[0-9a-f]{64}'\)/);
        assert.match(pkgbuild, /\$pkgdir\/usr\/bin\/minnex-node/);
        const archLauncher = fs.readFileSync(path.join(archPkg.stageDir, "pkg", "usr", "bin", "minnex-node"), "utf8");
        assert.equal(archLauncher, expectedLauncher);
        assertNoGuiDependencies(archLauncher, "arch usr/bin/minnex-node");
      }
    }

    // Negative cases: unsupported target, unsupported format, GUI dependency guard.
    const validPayload = path.join(tmp, "payload-win-x64");
    assert.throws(
      () => buildStandalonePackages({ target: "freebsd-x64", from: validPayload, out: path.join(tmp, "bad1"), stageOnly: true }),
      /Unsupported target/
    );
    assert.throws(
      () => buildStandalonePackages({ target: "win-x64", from: validPayload, out: path.join(tmp, "bad2"), format: "rpm", stageOnly: true }),
      /Unsupported format/
    );
    assert.throws(() => assertNoGuiDependencies("Depends: electron, libgtk-3-0", "test"), /forbidden GUI dependency/);
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test("Directory.Build.props declares a semantic release version and stages matching service manifests and archive names", () => {
  const props = fs.readFileSync(path.join(repo, "Directory.Build.props"), "utf8");
  const repoVersion = /<Version>([^<]+)<\/Version>/.exec(props)?.[1];
  assert.match(repoVersion ?? "", /^\d+\.\d+\.\d+$/);
  const escapedVersion = repoVersion.replace(/\./g, "\\.");

  const tmp = makeTempDir();
  try {
    // Negative parity check: a stale 0.1.0 payload is rejected when verified against Directory.Build.props version.
    const stalePayload = path.join(tmp, "stale-0.1.0");
    makeFakePayload(stalePayload, "win-x64", "0.1.0");
    assert.throws(
      () => readServiceManifest(stalePayload, "node", repoVersion),
      new RegExp(`version is 0\\.1\\.0, expected ${escapedVersion}`)
    );

    const winPayload = path.join(tmp, "payload-win-x64");
    makeFakePayload(winPayload, "win-x64", repoVersion);
    assert.equal(readServiceManifest(winPayload, "node", repoVersion).version, repoVersion);
    const winRes = buildStandalonePackages({
      target: "win-x64",
      from: winPayload,
      out: path.join(tmp, "out-win-x64"),
      format: "nsis",
      stageOnly: true,
    });
    assert.equal(winRes.version, repoVersion);
    assert.equal(path.basename(winRes.results[0].plannedArtifact), `Minnex.Node-${repoVersion}-windows-x64.exe`);
    const winCfg = JSON.parse(fs.readFileSync(winRes.results[0].configPath, "utf8"));
    assert.equal(winCfg.installDir, "%LOCALAPPDATA%\\Minnex\\Services\\node");

    const osxPayload = path.join(tmp, "payload-osx-arm64");
    makeFakePayload(osxPayload, "osx-arm64", repoVersion);
    const osxRes = buildStandalonePackages({
      target: "osx-arm64",
      from: osxPayload,
      out: path.join(tmp, "out-osx-arm64"),
      format: "dmg",
      stageOnly: true,
    });
    assert.equal(osxRes.version, repoVersion);
    assert.equal(path.basename(osxRes.results[0].plannedArtifact), `Minnex.Node-${repoVersion}-macos-arm64.dmg`);
    const osxPlist = fs.readFileSync(osxRes.results[0].infoPlistPath, "utf8");
    assert.match(osxPlist, new RegExp(`<key>CFBundleShortVersionString</key>\\s*<string>${escapedVersion}</string>`));
    assert.match(osxPlist, new RegExp(`<key>CFBundleVersion</key>\\s*<string>${escapedVersion}</string>`));
    assert.equal(fs.existsSync(path.join(osxRes.results[0].dmgRoot, "README.txt")), false);
    assert.equal(fs.existsSync(path.join(osxRes.results[0].dmgRoot, "Install Minnex Node.command")), false);

    const linuxPayload = path.join(tmp, `minnex-node-${repoVersion}-linux-x64`);
    makeFakePayload(linuxPayload, "linux-x64", repoVersion);
    const linuxRes = buildStandalonePackages({
      target: "linux-x64",
      from: linuxPayload,
      out: path.join(tmp, "out-linux-x64"),
      format: "all",
      stageOnly: true,
    });
    assert.equal(linuxRes.version, repoVersion);
    const tarPkg = linuxRes.results.find((r) => r.format === "tar");
    assert.equal(path.basename(tarPkg.plannedArtifact), `minnex-node-${repoVersion}-linux-x64-standalone.tar.gz`);
    const archPkg = linuxRes.results.find((r) => r.format === "arch");
    const pkgbuild = fs.readFileSync(archPkg.pkgbuildPath, "utf8");
    assert.match(pkgbuild, new RegExp(`pkgver=${escapedVersion}`));
    assert.match(pkgbuild, new RegExp(`source_x86_64=\\("minnex-node-${escapedVersion}-linux-x64\\.tar\\.gz"\\)`));
    const debPkg = linuxRes.results.find((r) => r.format === "deb");
    assert.match(fs.readFileSync(path.join(debPkg.stageDir, "DEBIAN", "control"), "utf8"), new RegExp(`Version: ${escapedVersion}`));
    assert.match(
      fs.readFileSync(path.join(debPkg.stageDir, "usr", "lib", "systemd", "user", "minnex-node.service"), "utf8"),
      /ExecStart=\/usr\/lib\/minnex-node\/minnex-node/
    );
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test("buildNsisScript emits NSIS 3 UninstPage uninstConfirm and $\\\" escaping, rejects invalid syntax, and compiles win-x64 and win-arm64 installers", () => {
  const tmp = makeTempDir("minnex-nsis-test-");
  try {
    for (const arch of ["x64", "arm64"]) {
      const nsi = buildNsisScript({
        version: "0.8.0",
        arch,
        payloadDir: path.join(tmp, `payload-${arch}`),
        outExe: path.join(tmp, `Minnex.Node-0.8.0-windows-${arch}.exe`),
      });
      assert.match(nsi, /^UninstPage uninstConfirm$/m);
      assert.ok(nsi.includes('"UninstallString" "$\\"$INSTDIR\\uninstall-standalone.exe$\\""'));
      validateNsis3Script(nsi);

      // Negative counterexamples: the two pre-fix syntax errors must fail NSIS 3 validation.
      const brokenPage = nsi.replace("UninstPage uninstConfirm", "UninstPage confirm");
      assert.throws(() => validateNsis3Script(brokenPage), /invalid UninstPage type 'confirm'/);

      const brokenQuotes = nsi.replace(
        '"$\\"$INSTDIR\\uninstall-standalone.exe$\\""',
        '"\\"$INSTDIR\\uninstall-standalone.exe\\""'
      );
      assert.throws(
        () => validateNsis3Script(brokenQuotes),
        /WriteRegStr expects 4 parameters, got 5|unexpected character/
      );
    }

    // Strict input shape checks on buildNsisScript.
    assert.throws(
      () => buildNsisScript({ version: "0.8.0\nAbort", arch: "x64", payloadDir: "/stage/a", outExe: "/stage/b.exe" }),
      /semantic version/
    );
    assert.throws(
      () => buildNsisScript({ version: "0.8.0", arch: "mips64", payloadDir: "/stage/a", outExe: "/stage/b.exe" }),
      /Unsupported Windows architecture/
    );
    assert.throws(
      () => buildNsisScript({ version: "0.8.0", arch: "x64", payloadDir: '/stage/bad"quote', outExe: "/stage/b.exe" }),
      /without quotes/
    );
    assert.throws(
      () => buildNsisScript({ version: "0.8.0", arch: "x64", payloadDir: "/stage/a", outExe: "/stage/$INSTDIR/b.exe" }),
      /without quotes, newlines, or '\$'/
    );

    // Production CLI execution (without --stage-only) for win-x64 and win-arm64.
    // 1. Run against real makensis when installed on PATH.
    const realMakensisProbe = spawnSync("makensis", ["-VERSION"], { encoding: "utf8" });
    if (realMakensisProbe.status === 0) {
      for (const target of ["win-x64", "win-arm64"]) {
        const payload = path.join(tmp, `real-payload-${target}`);
        const outDir = path.join(tmp, `real-out-${target}`);
        makeFakePayload(payload, target, "0.8.0");
        const cliRes = spawnSync(
          process.execPath,
          [standaloneCli, "--target", target, "--from", payload, "--out", outDir],
          { cwd: repo, encoding: "utf8" }
        );
        assert.equal(cliRes.status, 0, `makensis CLI failed for ${target}: ${cliRes.stderr || cliRes.stdout}`);
        const parsed = JSON.parse(cliRes.stdout.slice(cliRes.stdout.indexOf("{")));
        assert.equal(parsed.results.length, 1);
        const exeBytes = fs.readFileSync(parsed.results[0].artifact);
        assert.equal(exeBytes[0], 0x4d); // 'M'
        assert.equal(exeBytes[1], 0x5a); // 'Z'
      }
    }

    // 2. Always run the full non-staged CLI path against an NSIS 3 validating makensis oracle on PATH.
    const fakeBin = path.join(tmp, "nsis-oracle-bin");
    fs.mkdirSync(fakeBin, { recursive: true });
    writeCrossPlatformNodeTool(
      fakeBin,
      "makensis",
      `
import fs from "node:fs";
const nsiPath = process.argv[2];
if (!nsiPath || !fs.existsSync(nsiPath)) {
  console.error("Missing .nsi file");
  process.exit(1);
}
const text = fs.readFileSync(nsiPath, "utf8");
const validUninst = new Set(["license", "components", "directory", "instfiles", "uninstConfirm", "custom"]);
const arity = new Map([["WriteRegStr", 4], ["WriteRegDWORD", 4], ["OutFile", 1], ["Name", 1]]);
let outFile = null;
const lines = text.split(/\\r?\\n/);
for (let lineIndex = 0; lineIndex < lines.length; lineIndex++) {
  const t = lines[lineIndex].trim();
  if (!t || t.startsWith(";")) continue;
  const tokens = [];
  let i = 0;
  while (i < t.length) {
    while (i < t.length && /\\s/.test(t[i])) i++;
    if (i >= t.length || t[i] === ";") break;
    const q = (t[i] === '"' || t[i] === "'" || t[i] === "\`") ? t[i] : null;
    if (q) {
      i++;
      let v = "";
      let closed = false;
      while (i < t.length) {
        if (t[i] === "$" && t[i + 1] === "\\\\" && t[i + 2] === q) { v += q; i += 3; continue; }
        if (t[i] === q) {
          i++;
          closed = true;
          if (i < t.length && !/\\s/.test(t[i]) && t[i] !== ";") {
            // NSIS splits adjacent unseparated text or fails token count; keep scanning next token
          }
          break;
        }
        v += t[i++];
      }
      if (!closed) { console.error("Line " + (lineIndex + 1) + ": unterminated quote"); process.exit(1); }
      tokens.push(v);
    } else {
      let v = "";
      while (i < t.length && !/\\s/.test(t[i])) v += t[i++];
      tokens.push(v);
    }
  }
  const [op, ...args] = tokens;
  if (!op || op.endsWith(":")) continue;
  if (op === "UninstPage" && !validUninst.has(args[0])) {
    console.error("Error in script on line " + (lineIndex + 1) + ": invalid UninstPage " + args[0]);
    process.exit(1);
  }
  if (arity.has(op) && args.length !== arity.get(op)) {
    console.error(op + " expects " + arity.get(op) + " parameters, got " + args.length + ".");
    process.exit(1);
  }
  if (op === "OutFile") outFile = args[0];
}
if (!outFile) { console.error("Missing OutFile"); process.exit(1); }
const hostOutFile = process.platform === "win32" ? outFile : outFile.replace(/\\\\/g, "/");
fs.writeFileSync(hostOutFile, Buffer.from([0x4d, 0x5a, 0x90, 0x00]));
`
    );

    const oracleEnv = { ...process.env, PATH: `${fakeBin}${path.delimiter}${process.env.PATH ?? ""}` };
    for (const target of ["win-x64", "win-arm64"]) {
      const payload = path.join(tmp, `oracle-payload-${target}`);
      const outDir = path.join(tmp, `oracle-out-${target}`);
      makeFakePayload(payload, target, "0.8.0");
      const cliRes = spawnSync(
        process.execPath,
        [standaloneCli, "--target", target, "--from", payload, "--out", outDir],
        { cwd: repo, encoding: "utf8", env: oracleEnv }
      );
      assert.equal(cliRes.status, 0, `Oracle makensis CLI failed for ${target}: ${cliRes.stderr || cliRes.stdout}`);
      const parsed = JSON.parse(cliRes.stdout);
      assert.equal(parsed.target, target);
      assert.equal(parsed.results[0].format, "nsis");
      assert.ok(fs.existsSync(parsed.results[0].artifact));
      assert.match(parsed.results[0].sha256, /^[0-9a-f]{64}$/);
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test("cross-arch rpmbuild succeeds for linux-x64 and linux-arm64 on an x86_64 host and rejects missing --target or unpackaged files", () => {
  const tmp = makeTempDir("minnex-rpm-test-");
  try {
    // 1. Direct spec contract checks + input validation negative cases.
    const x64Spec = buildRpmSpec({ version: "0.8.0", rpmArch: "x86_64", stageRoot: "/tmp/stage-x64" });
    const arm64Spec = buildRpmSpec({ version: "0.8.0", rpmArch: "aarch64", stageRoot: "/tmp/stage-arm64" });
    for (const spec of [x64Spec, arm64Spec]) {
      assert.doesNotMatch(spec, /^BuildArch:/m);
      assert.match(spec, /^\/usr\/lib\/minnex-node$/m);
      assert.match(spec, /^\/usr\/bin\/minnex-node$/m);
      assert.match(spec, /^\/usr\/bin\/minnex-node-install$/m);
      assert.match(spec, /^\/usr\/lib\/systemd\/user\/minnex-node\.service$/m);
      assert.match(spec, /^\/usr\/lib\/firewalld\/services\/minnex-node\.xml$/m);
      assertNoGuiDependencies(spec, "rpm spec");
    }
    assert.throws(() => buildRpmSpec({ version: "0.8.0", rpmArch: "riscv64", stageRoot: "/tmp/s" }), /Unsupported RPM architecture/);
    assert.throws(() => buildRpmSpec({ version: "0.8.0", rpmArch: "x86_64", stageRoot: '/tmp/"inject' }), /without shell quote/);
    assert.throws(() => buildDebianControl({ version: "0.8.0", debArch: "i386", installedSizeKb: 10 }), /Unsupported Debian architecture/);
    assert.throws(() => buildDebianControl({ version: "0.8.0", debArch: "amd64", installedSizeKb: 0 }), /positive integer/);

    // 2. When real rpmbuild is installed on Linux, run real rpmbuild for both linux-x64 and linux-arm64.
    if (process.platform === "linux") {
      const realRpmProbe = spawnSync("rpmbuild", ["--version"], { encoding: "utf8" });
      if (realRpmProbe.status === 0) {
        for (const target of ["linux-x64", "linux-arm64"]) {
          const payload = path.join(tmp, `real-rpm-payload-${target}`);
          const outDir = path.join(tmp, `real-rpm-out-${target}`);
          makeFakePayload(payload, target, "0.8.0");
          const cliRes = spawnSync(
            process.execPath,
            [standaloneCli, "--target", target, "--from", payload, "--out", outDir, "--format", "rpm"],
            { cwd: repo, encoding: "utf8" }
          );
          assert.equal(cliRes.status, 0, `Real rpmbuild failed for ${target}: ${cliRes.stderr || cliRes.stdout}`);
          const parsed = JSON.parse(cliRes.stdout.slice(cliRes.stdout.indexOf("{")));
          assert.ok(fs.existsSync(parsed.results[0].artifact));
        }
      }
    }

    // 3. Always run full non-staged CLI path for linux-x64 and linux-arm64 against an x86_64 host rpmbuild oracle.
    const fakeBin = path.join(tmp, "rpm-oracle-bin");
    fs.mkdirSync(fakeBin, { recursive: true });
    const rpmOraclePath = writeCrossPlatformNodeTool(
      fakeBin,
      "rpmbuild",
      `
import fs from "node:fs";
import path from "node:path";

const hostArch = process.env.FAKE_RPM_HOST_ARCH || "x86_64";
const args = process.argv.slice(2);
let targetTriple = null;
let topDir = null;
let specPath = null;
let hasBb = false;

for (let i = 0; i < args.length; i++) {
  if (args[i] === "-bb") hasBb = true;
  else if (args[i] === "--target") targetTriple = args[++i];
  else if (args[i] === "--define") {
    const def = args[++i] || "";
    if (def.startsWith("_topdir ")) topDir = def.slice("_topdir ".length);
  } else if (!args[i].startsWith("-")) {
    specPath = args[i];
  }
}

if (!hasBb || !topDir || !specPath || !fs.existsSync(specPath)) {
  console.error("Invalid rpmbuild invocation: " + args.join(" "));
  process.exit(2);
}

const spec = fs.readFileSync(specPath, "utf8");
const buildArchMatch = /^BuildArch:\\s*(\\S+)/m.exec(spec);
const effectiveArch = targetTriple ? targetTriple.split("-")[0] : (buildArchMatch ? buildArchMatch[1] : hostArch);

if (buildArchMatch && buildArchMatch[1] !== hostArch) {
  console.error("error: No compatible architectures found for build");
  process.exit(1);
}
if (!targetTriple && effectiveArch !== hostArch) {
  console.error("error: No compatible architectures found for build");
  process.exit(1);
}
if (targetTriple && !/^(x86_64|aarch64)-linux$/.test(targetTriple)) {
  console.error("error: Unsupported target platform: " + targetTriple);
  process.exit(1);
}

const name = /^Name:\\s*(\\S+)/m.exec(spec)?.[1];
const version = /^Version:\\s*(\\S+)/m.exec(spec)?.[1];
const release = /^Release:\\s*(\\S+)/m.exec(spec)?.[1];
const cpMatch = /cp -a "([^"]+)\\/\\." "%\\{buildroot\\}\\/"/.exec(spec);
if (!name || !version || !release || !cpMatch) {
  console.error("Spec missing required headers or %install copy step");
  process.exit(1);
}

const stageRoot = cpMatch[1];
const filesIndex = spec.indexOf("\\n%files\\n");
if (filesIndex === -1) {
  console.error("Spec missing %files section");
  process.exit(1);
}
const declaredEntries = spec
  .slice(filesIndex + "\\n%files\\n".length)
  .split(/\\r?\\n/)
  .map((l) => l.trim())
  .filter((l) => l && !l.startsWith("#"));

// Verify every declared %files entry exists in stageRoot.
for (const entry of declaredEntries) {
  const rel = entry.replace(/^\\/+/, "");
  const full = path.join(stageRoot, ...rel.split("/"));
  if (!fs.existsSync(full)) {
    console.error("RPM build error: File not found: " + entry);
    process.exit(1);
  }
}

// Verify no unpackaged file exists in stageRoot (mirrors rpmbuild check-files).
const walk = (dir, prefix = "") => {
  const out = [];
  for (const item of fs.readdirSync(dir)) {
    const full = path.join(dir, item);
    const relPosix = prefix ? prefix + "/" + item : "/" + item;
    if (fs.statSync(full).isDirectory()) out.push(...walk(full, relPosix));
    else out.push(relPosix);
  }
  return out;
};
for (const actualFile of walk(stageRoot)) {
  const covered = declaredEntries.some((decl) => actualFile === decl || actualFile.startsWith(decl + "/"));
  if (!covered) {
    console.error("RPM build error: Installed (but unpackaged) file(s) found: " + actualFile);
    process.exit(1);
  }
}

const outRpmDir = path.join(topDir, "RPMS", effectiveArch);
fs.mkdirSync(outRpmDir, { recursive: true });
const rpmFile = path.join(outRpmDir, \`\${name}-\${version}-\${release}.\${effectiveArch}.rpm\`);
fs.writeFileSync(rpmFile, JSON.stringify({ name, version, release, arch: effectiveArch, files: declaredEntries }));
`
    );

    const oracleEnv = {
      ...process.env,
      FAKE_RPM_HOST_ARCH: "x86_64",
      PATH: `${fakeBin}${path.delimiter}${process.env.PATH ?? ""}`,
    };

    for (const [target, expectedArch] of [
      ["linux-x64", "x86_64"],
      ["linux-arm64", "aarch64"],
    ]) {
      const payload = path.join(tmp, `payload-${target}`);
      const outDir = path.join(tmp, `out-${target}`);
      makeFakePayload(payload, target, "0.8.0");
      const cliRes = spawnSync(
        process.execPath,
        [standaloneCli, "--target", target, "--from", payload, "--out", outDir, "--format", "rpm"],
        { cwd: repo, encoding: "utf8", env: oracleEnv }
      );
      assert.equal(cliRes.status, 0, `Cross-arch rpmbuild CLI failed for ${target}: ${cliRes.stderr || cliRes.stdout}`);
      const parsed = JSON.parse(cliRes.stdout);
      assert.equal(parsed.results[0].rpmTarget, `${expectedArch}-linux`);
      assert.equal(path.basename(parsed.results[0].artifact), `minnex-node-0.8.0-1.${expectedArch}.rpm`);
      const rpmRecord = JSON.parse(fs.readFileSync(parsed.results[0].artifact, "utf8"));
      assert.equal(rpmRecord.arch, expectedArch);
      assert.ok(rpmRecord.files.includes("/usr/bin/minnex-node"));
    }

    // Negative counterexamples against the x86_64 rpmbuild oracle:
    // (a) Old host-blocking BuildArch: aarch64 without --target fails with "No compatible architectures found for build".
    const badStage = path.join(tmp, "bad-rpm-stage");
    const badRoot = path.join(badStage, "root");
    fs.mkdirSync(path.join(badRoot, "usr", "bin"), { recursive: true });
    const legacySpecPath = path.join(badStage, "legacy.spec");
    fs.writeFileSync(legacySpecPath, `${arm64Spec.replace("Name:           minnex-node", "Name:           minnex-node\nBuildArch:      aarch64")}`, "utf8");
    const legacyRun = spawnSync(
      rpmOraclePath,
      ["-bb", "--define", `_topdir ${path.join(badStage, "top")}`, legacySpecPath],
      { encoding: "utf8", env: oracleEnv }
    );
    assert.notEqual(legacyRun.status, 0);
    assert.match(legacyRun.stderr, /No compatible architectures found for build/);

    // (b) Omitting /usr/bin/minnex-node from %files while present in stageRoot fails unpackaged-file parity check.
    const stagedArm64Root = path.join(tmp, "out-linux-arm64", "rpm-linux-arm64", "root");
    const missingFileSpecPath = path.join(badStage, "missing-files-entry.spec");
    const validArm64Spec = buildRpmSpec({ version: "0.8.0", rpmArch: "aarch64", stageRoot: stagedArm64Root });
    fs.writeFileSync(
      missingFileSpecPath,
      validArm64Spec.replace("/usr/bin/minnex-node\n", ""),
      "utf8"
    );
    const unpackagedRun = spawnSync(
      rpmOraclePath,
      ["-bb", "--target", "aarch64-linux", "--define", `_topdir ${path.join(badStage, "top2")}`, missingFileSpecPath],
      { encoding: "utf8", env: oracleEnv }
    );
    assert.notEqual(unpackagedRun.status, 0);
    assert.match(unpackagedRun.stderr, /Installed \(but unpackaged\) file\(s\) found: \/usr\/bin\/minnex-node/);
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test("Linux deb, rpm, and pkg.tar.zst packages ship executable /usr/bin/minnex-node on PATH with zero GUI dependencies", () => {
  const tmp = makeTempDir("minnex-linux-path-test-");
  try {
    // 1. Build real .pkg.tar.zst and stubbed/real .deb archives via production CLI (stageOnly: false) and inspect entries.
    const fakeBin = path.join(tmp, "deb-oracle-bin");
    fs.mkdirSync(fakeBin, { recursive: true });
    writeCrossPlatformNodeTool(
      fakeBin,
      "dpkg-deb",
      `
import fs from "node:fs";
import path from "node:path";
const args = process.argv.slice(2);
const buildIdx = args.indexOf("--build");
if (buildIdx === -1 || args.length < buildIdx + 3) {
  console.error("Invalid dpkg-deb args");
  process.exit(2);
}
const stageDir = args[buildIdx + 1];
const outDeb = args[buildIdx + 2];
const control = fs.readFileSync(path.join(stageDir, "DEBIAN", "control"), "utf8");
const launcherPath = path.join(stageDir, "usr", "bin", "minnex-node");
if (!fs.existsSync(launcherPath)) {
  console.error("Missing /usr/bin/minnex-node in deb stage");
  process.exit(1);
}
fs.writeFileSync(outDeb, JSON.stringify({ control, hasUsrBinMinnexNode: true }));
`
    );

    const env = { ...process.env, PATH: `${fakeBin}${path.delimiter}${process.env.PATH ?? ""}` };
    const tar = tarProgram();
    const zstdProbe = spawnSync(tar, ["--zstd", "-cf", path.join(tmp, "probe.tar.zst"), "-T", os.devNull], { encoding: "utf8" });
    const supportsZstd = zstdProbe.status === 0;

    for (const target of ["linux-x64", "linux-arm64"]) {
      const payload = path.join(tmp, `minnex-node-0.8.0-${target}`);
      const outDir = path.join(tmp, `out-${target}`);
      makeFakePayload(payload, target, "0.8.0");

      const debCli = spawnSync(
        process.execPath,
        [standaloneCli, "--target", target, "--from", payload, "--out", outDir, "--format", "deb"],
        { cwd: repo, encoding: "utf8", env }
      );
      assert.equal(debCli.status, 0, `deb CLI failed for ${target}: ${debCli.stderr || debCli.stdout}`);
      const debOut = JSON.parse(debCli.stdout);
      const debArchive = JSON.parse(fs.readFileSync(debOut.results[0].artifact, "utf8"));
      assert.equal(debArchive.hasUsrBinMinnexNode, true);
      assertNoGuiDependencies(debArchive.control, "built deb control");

      if (supportsZstd) {
        const archCli = spawnSync(
          process.execPath,
          [standaloneCli, "--target", target, "--from", payload, "--out", outDir, "--format", "arch"],
          { cwd: repo, encoding: "utf8", env }
        );
        assert.equal(archCli.status, 0, `arch CLI failed for ${target}: ${archCli.stderr || archCli.stdout}`);
        const archOut = JSON.parse(archCli.stdout);
        const listRes = spawnSync(tar, ["-tf", archOut.results[0].artifact], { encoding: "utf8" });
        assert.equal(listRes.status, 0, listRes.stderr);
        const entries = listRes.stdout.split(/\r?\n/).map((l) => l.trim().replace(/^\.\//, "")).filter(Boolean);
        assert.ok(entries.includes(".PKGINFO"), ".pkg.tar.zst must include .PKGINFO");
        assert.ok(entries.includes("usr/bin/minnex-node"), ".pkg.tar.zst must include usr/bin/minnex-node on PATH");
        assert.ok(entries.includes("usr/bin/minnex-node-install"), ".pkg.tar.zst must include usr/bin/minnex-node-install");
        assert.ok(entries.includes("usr/lib/minnex-node/minnex-node"), ".pkg.tar.zst must include stable minnex-node binary");
      }
    }

    // 2. Negative parity check: verify launcher rejects non-semver input and GUI dependency guard catches X11/GTK/Electron.
    assert.throws(() => buildPosixLauncherScript("../evil"), /semantic version/);
    assert.throws(() => buildArchPkgbuild({ version: "0.8.0", arch: "x64", tarballName: "../evil.tar.gz", tarballSha256: "a".repeat(64) }), /Invalid Arch tarball/);
    for (const forbiddenPkg of ["electron", "libgtk-4-1", "libx11-6", "wayland"]) {
      assert.throws(() => assertNoGuiDependencies(`Depends: glibc, ${forbiddenPkg}`, "Linux package"), /forbidden GUI dependency/);
    }

    // 3. Execute /usr/bin/minnex-node via PATH and PKGBUILD package() in real POSIX sh when available.
    const shBin = resolvePosixSh();
    if (shBin) {
      const debLauncherPath = path.join(tmp, "out-linux-x64", "deb-linux-x64", "usr", "bin", "minnex-node");
      const rawLauncher = fs.readFileSync(debLauncherPath);
      assert.equal(rawLauncher.includes(0x0d), false, "/usr/bin/minnex-node must use LF line endings");

      const syntaxRes = spawnSync(shBin, ["-n", debLauncherPath], { encoding: "utf8" });
      assert.equal(syntaxRes.status, 0, syntaxRes.stderr);

      // Execute PKGBUILD package() in POSIX sh to verify shipped parity between PKGBUILD and staged .pkg.tar.zst.
      const pkgbuildText = buildArchPkgbuild({
        version: "0.8.0",
        arch: "x64",
        tarballName: "minnex-node-0.8.0-linux-x64.tar.gz",
        tarballSha256: "b".repeat(64),
      });
      const makepkgSandbox = path.join(tmp, "makepkg-sandbox");
      const srcdir = path.join(makepkgSandbox, "src");
      const pkgdir = path.join(makepkgSandbox, "pkg");
      fs.mkdirSync(path.join(srcdir, "minnex-node-0.8.0-linux-x64", "licenses"), { recursive: true });
      fs.mkdirSync(pkgdir, { recursive: true });
      fs.writeFileSync(path.join(srcdir, "minnex-node-0.8.0-linux-x64", "minnex-node"), "#!/usr/bin/env sh\nexit 0\n", "utf8");
      fs.writeFileSync(path.join(srcdir, "minnex-node-0.8.0-linux-x64", "licenses", "LICENSE"), "AGPL-3.0-or-later\n", "utf8");
      fs.writeFileSync(path.join(srcdir, "minnex-node-install"), "#!/usr/bin/env sh\nexit 0\n", "utf8");
      fs.writeFileSync(path.join(srcdir, "minnex-node.service"), "[Unit]\n", "utf8");
      const pkgbuildScript = path.join(makepkgSandbox, "run-pkgbuild.sh");
      fs.writeFileSync(
        pkgbuildScript,
        `${pkgbuildText}\nsrcdir="$1"\npkgdir="$2"\npackage\n`,
        "utf8"
      );
      const runPkg = spawnSync(shBin, [pkgbuildScript, srcdir, pkgdir], { encoding: "utf8" });
      assert.equal(runPkg.status, 0, `PKGBUILD package() failed: ${runPkg.stderr || runPkg.stdout}`);
      assert.equal(
        fs.readFileSync(path.join(pkgdir, "usr", "bin", "minnex-node"), "utf8"),
        buildPosixLauncherScript("0.8.0"),
        "PKGBUILD package() must install identical /usr/bin/minnex-node launcher"
      );

      // Verify invoking `minnex-node` from PATH forwards arguments intact to the stable payload binary.
      const fakeRoot = path.join(tmp, "fake-fs");
      const fakeUsrBin = path.join(fakeRoot, "usr", "bin");
      const fakeLibDir = path.join(fakeRoot, "usr", "lib", "minnex-node");
      fs.mkdirSync(fakeUsrBin, { recursive: true });
      fs.mkdirSync(fakeLibDir, { recursive: true });
      const targetBin = path.join(fakeLibDir, "minnex-node");
      fs.writeFileSync(targetBin, '#!/usr/bin/env sh\nprintf "%s|" "$@"\n', "utf8");
      fs.chmodSync(targetBin, 0o755);

      const targetBinPosix = toPosixPath(shBin, targetBin);
      const fakeUsrBinPosix = toPosixPath(shBin, fakeUsrBin);
      const relocatedLauncher = fs
        .readFileSync(debLauncherPath, "utf8")
        .replace("/usr/lib/minnex-node/minnex-node", targetBinPosix);
      fs.writeFileSync(path.join(fakeUsrBin, "minnex-node"), relocatedLauncher, "utf8");
      fs.chmodSync(path.join(fakeUsrBin, "minnex-node"), 0o755);

      const execRes = spawnSync(
        shBin,
        ["-c", 'PATH="$1:$PATH"; export PATH; minnex-node pair --allow-compute --computer-name "Studio Node"', "sh", fakeUsrBinPosix],
        { encoding: "utf8" }
      );
      assert.equal(execRes.status, 0, execRes.stderr);
      assert.equal(execRes.stdout, "pair|--allow-compute|--computer-name|Studio Node|");
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test("macOS DMG packages Minnex Node.app bundle with Info.plist, icon, Applications symlink, and working launcher", () => {
  const tmp = makeTempDir("minnex-macos-app-test-");
  try {
    // 1. Validate direct helpers and negative semver guards.
    assert.throws(() => buildMacOsInfoPlist({ version: "not-semver" }), /semantic version/);
    assert.throws(() => buildMacOsAppLauncher("../evil"), /semantic version/);

    assert.equal(opticalStrokeHalfWidth(16), 0.95);
    assert.equal(opticalStrokeHalfWidth(32), 0.95);
    assert.equal(opticalStrokeHalfWidth(64), 0.8);
    assert.equal(opticalStrokeHalfWidth(128), 0.65);
    assert.equal(opticalStrokeHalfWidth(512), 0.65);

    const icns = buildMacOsAppIconIcns();
    assert.equal(icns.subarray(0, 4).toString("ascii"), "icns");
    assert.equal(icns.readUInt32BE(4), icns.length);
    const pngSig = Buffer.from([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]);
    const slots = [];
    let cursor = 8;
    while (cursor < icns.length) {
      const type = icns.subarray(cursor, cursor + 4).toString("ascii");
      const len = icns.readUInt32BE(cursor + 4);
      assert.deepEqual(icns.subarray(cursor + 8, cursor + 16), pngSig, `slot ${type} must contain a PNG`);
      const width = icns.readUInt32BE(cursor + 24);
      const height = icns.readUInt32BE(cursor + 28);
      slots.push([type, width, height]);
      cursor += len;
    }
    assert.equal(cursor, icns.length);
    assert.deepEqual(slots, [
      ["icp4", 16, 16],
      ["icp5", 32, 32],
      ["icp6", 64, 64],
      ["ic07", 128, 128],
      ["ic11", 64, 64],
      ["ic12", 128, 128],
      ["ic08", 256, 256],
      ["ic13", 512, 512],
      ["ic09", 512, 512],
    ]);

    // 2. Stage both osx-arm64 and osx-x64 and verify bundle layout.
    for (const target of ["osx-arm64", "osx-x64"]) {
      const payload = path.join(tmp, `payload-${target}`);
      makeFakePayload(payload, target, "0.8.0");
      fs.writeFileSync(path.join(payload, "libonnxruntime.dylib"), "fake-dylib");
      const outDir = path.join(tmp, `out-${target}`);

      const res = buildStandalonePackages({ target, from: payload, out: outDir, format: "dmg", stageOnly: true });
      const dmg = res.results[0];
      assert.equal(dmg.format, "dmg");
      assert.equal(path.basename(dmg.plannedArtifact), `Minnex.Node-0.8.0-macos-${target.split("-")[1]}.dmg`);

      const rootEntries = fs.readdirSync(dmg.dmgRoot).sort();
      if (process.platform !== "win32" || dmg.applicationsSymlinkCreated) {
        assert.deepEqual(rootEntries, ["Applications", "Minnex Node.app"]);
        assert.equal(fs.lstatSync(dmg.applicationsLinkPath).isSymbolicLink(), true);
        assert.equal(fs.readlinkSync(dmg.applicationsLinkPath), "/Applications");
      } else {
        assert.deepEqual(rootEntries, ["Minnex Node.app"]);
      }

      assert.equal(fs.existsSync(path.join(dmg.dmgRoot, "Install Minnex Node.command")), false);
      assert.equal(fs.existsSync(path.join(dmg.dmgRoot, "README.txt")), false);
      assert.equal(fs.existsSync(path.join(dmg.dmgRoot, "Minnex.Node")), false);

      const plist = fs.readFileSync(dmg.infoPlistPath, "utf8");
      assert.match(plist, /<key>CFBundleIdentifier<\/key>\s*<string>app\.minnex\.node<\/string>/);
      assert.match(plist, /<key>CFBundleName<\/key>\s*<string>Minnex Node<\/string>/);
      assert.match(plist, /<key>CFBundleDisplayName<\/key>\s*<string>Minnex Node<\/string>/);
      assert.match(plist, /<key>CFBundleExecutable<\/key>\s*<string>minnex-node<\/string>/);
      assert.match(plist, /<key>CFBundlePackageType<\/key>\s*<string>APPL<\/string>/);
      assert.match(plist, /<key>CFBundleShortVersionString<\/key>\s*<string>0\.8\.0<\/string>/);
      assert.match(plist, /<key>CFBundleVersion<\/key>\s*<string>0\.8\.0<\/string>/);
      assert.match(plist, /<key>LSMinimumSystemVersion<\/key>\s*<string>13\.0<\/string>/);
      assert.match(plist, /<key>LSUIElement<\/key>\s*<true\/>/);
      assert.match(plist, /<key>CFBundleIconFile<\/key>\s*<string>MinnexNode<\/string>/);
      assert.match(plist, /<key>NSLocalNetworkUsageDescription<\/key>\s*<string>Minnex Node connects to paired computers on your home network/);
      assert.match(plist, /<key>NSBonjourServices<\/key>\s*<array>\s*<string>_minnex\._tcp<\/string>\s*<\/array>/);

      const macosDir = path.join(dmg.appBundleDir, "Contents", "MacOS");
      const resourcesDir = path.join(dmg.appBundleDir, "Contents", "Resources");
      assert.ok(fs.existsSync(path.join(macosDir, "minnex-node")));
      assert.ok(fs.existsSync(path.join(macosDir, "libonnxruntime.dylib")));
      assert.equal(fs.existsSync(path.join(macosDir, "service.json")), false);
      assert.equal(fs.existsSync(path.join(macosDir, "licenses")), false);
      assert.ok(fs.existsSync(path.join(resourcesDir, "service.json")));
      assert.ok(fs.existsSync(path.join(resourcesDir, "licenses", "LICENSE")));
      assert.equal(fs.existsSync(path.join(macosDir, "minnex-node-app")), false);
      assert.deepEqual(fs.readFileSync(dmg.iconPath), icns);
    }

    // 3. Validate buildMacOsAppLauncher helper keeps execution inside the bundle even after syncing Services.
    const shBin = resolvePosixSh();
    if (shBin) {
      const stagedBundle = path.join(tmp, "out-osx-arm64", "dmg-osx-arm64", "root", "Minnex Node.app");
      const helperLauncher = path.join(tmp, "helper-minnex-node-app");
      const helperContents = path.join(stagedBundle, "Contents");
      const helperResourcesNode = path.join(helperContents, "Resources", "node");
      fs.mkdirSync(helperResourcesNode, { recursive: true });
      const bundledNodeBin = path.join(helperResourcesNode, "minnex-node");
      fs.writeFileSync(bundledNodeBin, '#!/usr/bin/env sh\nprintf "%s|%s\\n" "$0" "$*"\n', "utf8");
      fs.chmodSync(bundledNodeBin, 0o755);
      const helperPath = path.join(helperContents, "MacOS", "minnex-node-app-test");
      const launcherContent = buildMacOsAppLauncher("0.8.0");
      assert.equal(launcherContent.includes("\r"), false, "minnex-node-app must use pure LF endings");
      fs.writeFileSync(helperPath, launcherContent, "utf8");
      fs.chmodSync(helperPath, 0o755);

      const syntaxRes = spawnSync(shBin, ["-n", helperPath], { encoding: "utf8" });
      assert.equal(syntaxRes.status, 0, syntaxRes.stderr);

      const servicesDir = path.join(tmp, "Services");
      const servicesPosix = toPosixPath(shBin, tmp) + "/Services";
      const runRes = spawnSync(shBin, [helperPath, "-psn_0_12345"], {
        encoding: "utf8",
        env: { ...process.env, MINNEX_SERVICES_DIR: servicesPosix },
      });
      assert.equal(runRes.status, 0, `minnex-node-app failed: ${runRes.stderr || runRes.stdout}`);
      assert.match(runRes.stdout, /Contents\/Resources\/node\/minnex-node\|\r?\n$/);
      assert.equal(fs.existsSync(path.join(servicesDir, SERVICES_MARKER)), true);
      assert.equal(fs.existsSync(path.join(servicesDir, "node", "minnex-node")), true);
      assert.equal(fs.existsSync(path.join(servicesDir, "node", "0.8.0")), false);
      assert.equal(fs.existsSync(path.join(servicesDir, "clients", "standalone.json")), true);
      const standaloneClient = JSON.parse(fs.readFileSync(path.join(servicesDir, "clients", "standalone.json"), "utf8"));
      assert.match(standaloneClient.program, /\/Services\/node\/minnex-node$/);
      assert.ok(helperLauncher);
    }
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});

test("macOS app bundle stages libMinnexApplePqc.dylib into Contents/MacOS alongside minnex-node for codesign", () => {
  const tmp = makeTempDir("minnex-apple-pqc-dmg-");
  try {
    for (const target of ["osx-arm64", "osx-x64"]) {
      const payload = path.join(tmp, `payload-${target}`);
      makeFakePayload(payload, target, "0.9.1");
      fs.writeFileSync(path.join(payload, "libMinnexApplePqc.dylib"), "fake-apple-pqc-macho");
      const out = path.join(tmp, `out-${target}`);
      const res = buildStandalonePackages({ target, from: payload, out, format: "dmg", stageOnly: true });
      const dmg = res.results[0];
      assert.ok(fs.existsSync(path.join(dmg.appBundleDir, "Contents", "MacOS", "minnex-node")));
      assert.ok(fs.existsSync(path.join(dmg.appBundleDir, "Contents", "MacOS", "libMinnexApplePqc.dylib")));
      assert.equal(fs.existsSync(path.join(dmg.appBundleDir, "Contents", "Resources", "libMinnexApplePqc.dylib")), false);
    }

    const releaseYml = fs.readFileSync(path.join(repo, ".github", "workflows", "release.yml"), "utf8");
    assert.match(releaseYml, /signMachOInDirectory\(`\$\{appDir\}\/Contents\/MacOS`/);
    assert.match(releaseYml, /codesign --verify --strict --verbose=2 "\$\{app_bundle\}\/Contents\/MacOS\/libMinnexApplePqc\.dylib"/);
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});
