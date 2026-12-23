#!/usr/bin/env node
// Packages Minnex Node as an installed copy of minnex.core contracts/surfaces.md (Installed copies) for one target, the
// payload that every Minnex app installer and standalone Minnex Node package carries:
//
//   <out>/minnex-node-<version>-<target>/
//     service.json             { format: minnex.service/1, app: node, version, command: minnex-node(.exe), args: [] }
//     minnex-node(.exe)         the self-contained single-file build of src/Minnex.Node.Host for the target
//     *.dll, *.dylib, *.so     the native libraries beside it (ONNX Runtime, its WebGPU plugin, and libvips)
//     licenses/                LICENSE and LICENSING.md of this repository, the LGPL and GPL texts, and the notices
//                              of libvips and ONNX Runtime
//   <out>/minnex-node-<version>-<target>.tar.gz   the same folder as one archive, with its SHA-256 printed and in
//                                                <out>/minnex-node-<version>-<target>.json
//
//   node tools/package.mjs --target win-x64 --out <folder>
//   node tools/package.mjs --target osx-x64 --out <folder> --osx-x64-ort <path> --osx-x64-ort-sha256 <sha256>
//
// Targets: the publish profiles, win-x64, win-arm64, osx-arm64, osx-x64, linux-x64 and linux-arm64. A macOS or Linux
// copy is made on macOS or Linux, so that the program keeps its executable mode. On its own OS and CPU the copy is
// started once with --version, with scratch folders, and must name the version of Directory.Build.props.
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { parseArgs } from "node:util";
import {
  copyTreeNoLinks,
  listFilesNoLinks,
  readServiceManifest,
  sha256File,
  stageOsxX64OnnxRuntime,
} from "./packaging/common.mjs";

const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const { values } = parseArgs({
  options: {
    target: { type: "string" },
    out: { type: "string" },
    "osx-x64-ort": { type: "string" },
    "osx-x64-ort-sha256": { type: "string" },
  },
});

const profiles = path.join(repo, "src", "Minnex.Node.Host", "Properties", "PublishProfiles");
const targets = fs
  .readdirSync(profiles)
  .filter((f) => f.endsWith(".pubxml"))
  .map((f) => f.slice(0, -".pubxml".length))
  .sort();

const target = values.target;
if (!target || !targets.includes(target)) fail(`Name a target: --target ${targets.join(" | ")}`);
if (!values.out) fail("Name the output folder: --out <folder>.");
const windows = target.startsWith("win-");
if (!windows && process.platform === "win32") {
  fail(`Make the ${target} copy on macOS or Linux, so that the program keeps its executable mode.`);
}

const props = fs.readFileSync(path.join(repo, "Directory.Build.props"), "utf8");
const version = /<Version>([^<]+)<\/Version>/.exec(props)?.[1];
if (!version) fail("Directory.Build.props names no <Version>.");

const out = path.resolve(values.out);
const name = `minnex-node-${version}-${target}`;
const folder = path.join(out, name);
if (fs.existsSync(folder)) fail(`${folder} exists already. Name an empty output folder.`);
fs.mkdirSync(out, { recursive: true });

function fail(message) {
  console.error(message);
  process.exit(1);
}

function run(command, args, options = {}) {
  const result = spawnSync(command, args, { stdio: "inherit", shell: false, ...options });
  if (result.error) fail(`${command} could not run: ${result.error.message}`);
  if (result.status !== 0) fail(`${command} ${args.join(" ")} failed with exit code ${result.status}.`);
}

// On Windows, the tar of the system (bsdtar); another tar on PATH may not read drive letters.
const systemRoot = process.env.SystemRoot ?? process.env.windir;
if (process.platform === "win32" && !systemRoot) fail("SystemRoot is not set, so the tar of Windows cannot be found.");
const tar = process.platform === "win32" ? path.join(systemRoot, "System32", "tar.exe") : "tar";

// The SDK's own packages (Microsoft.NET.ILLink.Tasks) are in packages.lock.json, so only the SDK of global.json can
// publish in locked mode. It is checked first, so that another SDK is named instead of a lock file error.
const sdk = JSON.parse(fs.readFileSync(path.join(repo, "global.json"), "utf8")).sdk.version;
const used = spawnSync("dotnet", ["--version"], { cwd: repo, encoding: "utf8" }).stdout?.trim();
if (used !== sdk) fail(`The .NET SDK in use is ${used ?? "missing"}, not ${sdk} from global.json. Put the ${sdk} SDK first on PATH.`);

// Resolve osx-x64 ONNX Runtime pin before spending time on dotnet publish so missing pins fail fast.
const osxX64Pin = JSON.parse(fs.readFileSync(path.join(repo, "tools", "packaging", "onnxruntime-osx-x64.json"), "utf8"));
const osxX64OrtPath = values["osx-x64-ort"] ?? process.env.MINNEX_OSX_X64_ONNXRUNTIME ?? null;
const osxX64OrtSha256 = values["osx-x64-ort-sha256"] ?? process.env.MINNEX_OSX_X64_ONNXRUNTIME_SHA256 ?? osxX64Pin.sha256 ?? null;
if (target === "osx-x64" && (!osxX64OrtPath || !osxX64OrtSha256)) {
  fail(
    "osx-x64 requires a SHA-256-verified libonnxruntime.dylib (x86_64, CPU + Core ML). "
    + "Provide --osx-x64-ort <path> and --osx-x64-ort-sha256 <64-hex> (or set MINNEX_OSX_X64_ONNXRUNTIME / MINNEX_OSX_X64_ONNXRUNTIME_SHA256)."
  );
}

// 1. The self-contained build, into a fresh work folder next to the output.
const work = path.join(out, `.work-${name}`);
if (fs.existsSync(work)) fail(`${work} exists already. Name an empty output folder.`);
const publish = path.join(work, "publish");

try {
  // Locked mode: every package, the native packages of the target included, must match packages.lock.json with its
  // content hash. A restore that would change a lock file fails instead.
  const lockFiles = () =>
    spawnSync("git", ["-C", repo, "status", "--porcelain", "--", "*packages.lock.json"], { encoding: "utf8" }).stdout ?? "";
  const locksBefore = lockFiles();
  run("dotnet", [
    "publish",
    path.join(repo, "src", "Minnex.Node.Host"),
    `-p:PublishProfile=${target}`,
    `-p:PublishDir=${publish}${path.sep}`,
    "-p:RestoreLockedMode=true",
    "--nologo",
  ]);
  if (lockFiles() !== locksBefore) {
    fail("The publish changed a packages.lock.json. Restore it from git and update the lock files on purpose.");
  }
  const command = windows ? "minnex-node.exe" : "minnex-node";
  if (!fs.existsSync(path.join(publish, command))) fail(`The build has no ${command}.`);

  // 2. The installed copy: the build without debug symbol files, the licenses, and service.json.
  fs.mkdirSync(folder);
  for (const entry of fs.readdirSync(publish)) {
    // Debug symbols and import libraries (.lib) are for building against the program, not for running it.
    if ([".pdb", ".dbg", ".dSYM", ".lib"].some((ext) => entry.endsWith(ext))) continue;
    copyTreeNoLinks(path.join(publish, entry), path.join(folder, entry));
  }
  if (!windows) fs.chmodSync(path.join(folder, command), 0o755);

  const licensesDir = path.join(folder, "licenses");
  fs.mkdirSync(licensesDir);
  for (const file of ["LICENSE", "LICENSING.md"]) {
    fs.copyFileSync(path.join(repo, file), path.join(licensesDir, file));
  }
  for (const file of ["LGPL-3.0.txt", "GPL-3.0.txt"]) {
    fs.copyFileSync(path.join(repo, "licenses", file), path.join(licensesDir, file));
  }

  // libvips (LGPL-3.0-or-later) and ONNX Runtime (MIT) notices from the locked NuGet packages.
  const hostLock = JSON.parse(fs.readFileSync(path.join(repo, "src", "Minnex.Node.Host", "packages.lock.json"), "utf8"));
  const deps = Object.values(hostLock.dependencies)[0];
  const vipsVersion = deps["NetVips.Native"].resolved;
  const ortVersion = deps["Microsoft.ML.OnnxRuntime"].resolved;
  const nugetPackages = process.env.NUGET_PACKAGES ?? path.join(os.homedir(), ".nuget", "packages");

  fs.copyFileSync(
    path.join(nugetPackages, `netvips.native.${target}`, vipsVersion, "THIRD-PARTY-NOTICES.md"),
    path.join(licensesDir, "libvips-THIRD-PARTY-NOTICES.md")
  );
  const ortLicensePath = path.join(nugetPackages, "microsoft.ml.onnxruntime", ortVersion, "LICENSE");
  const ortNoticesPath = path.join(nugetPackages, "microsoft.ml.onnxruntime", ortVersion, "ThirdPartyNotices.txt");
  if (fs.existsSync(ortLicensePath)) {
    fs.copyFileSync(ortLicensePath, path.join(licensesDir, "onnxruntime-LICENSE.txt"));
  }
  if (fs.existsSync(ortNoticesPath)) {
    fs.copyFileSync(ortNoticesPath, path.join(licensesDir, "onnxruntime-ThirdPartyNotices.txt"));
  }

  if (target === "osx-x64") {
    const staged = stageOsxX64OnnxRuntime({
      folder,
      licensesDir,
      ortPath: osxX64OrtPath,
      expectedSha256: osxX64OrtSha256,
      ortLicensePath,
      ortNoticesPath,
    });
    console.log(`Staged osx-x64 libonnxruntime.dylib (SHA-256 ${staged.sha256})`);
  }

  const service = { format: "minnex.service/1", app: "node", version, command, args: [] };
  fs.writeFileSync(path.join(folder, "service.json"), JSON.stringify(service, null, 2) + "\n");
  readServiceManifest(folder, "node", version);

  // 3. Check: the copy runs and names its version. A copy for another OS or CPU is checked on it.
  const host = `${process.platform === "darwin" ? "osx" : process.platform === "win32" ? "win" : process.platform}-${process.arch}`;
  if (host === target) {
    const check = path.join(work, "check");
    const env = {
      ...process.env,
      MINNEX_HOME: path.join(check, "home"),
      MINNEX_APPS_DIR: path.join(check, "apps"),
      MINNEX_ARCHIVE_HOME: path.join(check, "archive"),
      MINNEX_SERVICES_DIR: path.join(check, "services"),
      MINNEX_PACKS_DIR: path.join(check, "packs"),
      MINNEX_LOCAL_ROOT: path.join(check, "local"),
      LOCALAPPDATA: path.join(check, "localappdata"),
      XDG_STATE_HOME: path.join(check, "state"),
      HOME: path.join(check, "userhome"),
      USERPROFILE: path.join(check, "userhome"),
    };
    delete env.MINNEX_NODE_HOME;
    const said = spawnSync(path.join(folder, command), ["--version"], { cwd: folder, encoding: "utf8", env });
    if (said.status !== 0) fail(`The packaged copy does not run: ${said.error?.message ?? (said.stderr || said.stdout)}`);
    if (said.stdout.trim() !== version) fail(`The packaged copy says version ${said.stdout.trim()}, not ${version}.`);
    console.log(`The packaged copy runs: minnex-node ${version} for ${target}`);
  } else {
    console.log(`This computer is ${host}, so the ${target} copy is not started here. Check it on ${target}.`);
  }

  // 4. One link-free archive of the folder, with its SHA-256.
  const files = listFilesNoLinks(folder);
  const tarball = path.join(out, `${name}.tar.gz`);
  run(tar, ["-czf", tarball, "-C", out, name]);
  const digest = sha256File(tarball);
  const record = {
    app: "node",
    version,
    target,
    archive: path.basename(tarball),
    sha256: digest,
    files: files.length,
    bytes: files.reduce((n, f) => n + fs.statSync(f).size, 0),
  };
  fs.writeFileSync(path.join(out, `${name}.json`), JSON.stringify(record, null, 2) + "\n");
  console.log(`Packaged ${folder}`);
  console.log(`${path.basename(tarball)}  SHA-256 ${digest}  (${record.files} files, ${(record.bytes / 1048576).toFixed(1)} MB unpacked)`);
} finally {
  fs.rmSync(work, { recursive: true, force: true });
}
