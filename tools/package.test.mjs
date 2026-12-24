import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import {
  buildStandalonePackages,
} from "./package-standalone.mjs";
import {
  stageOsxX64OnnxRuntime,
} from "./packaging/common.mjs";
import "./packaging/packaging.test.mjs";

const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");
const scriptPath = path.join(repo, "tools", "packaging", "build-osx-x64-onnxruntime.sh");
const pinPath = path.join(repo, "tools", "packaging", "onnxruntime-osx-x64.json");

function makeTempDir(prefix = "minnex-ort-pkg-test-") {
  return fs.mkdtempSync(path.join(os.tmpdir(), prefix));
}

function validateOsxX64BuildScript(rawBytes, pin) {
  if (rawBytes.includes(0x0d)) {
    throw new Error("build-osx-x64-onnxruntime.sh contains CR (\\r) bytes; pure LF line endings are required.");
  }
  const text = rawBytes.toString("utf8");
  if (!text.startsWith("#!/usr/bin/env sh\n")) {
    throw new Error("build-osx-x64-onnxruntime.sh must start with '#!/usr/bin/env sh\\n'.");
  }
  if (!text.endsWith("\n")) {
    throw new Error("build-osx-x64-onnxruntime.sh must end with a trailing LF newline.");
  }

  const activeLines = text
    .split("\n")
    .filter((line) => !line.trimStart().startsWith("#"))
    .join("\n")
    .replace(/\\\n\s*/g, " ")
    .split("\n")
    .map((line) => line.trim())
    .filter(Boolean);

  if (!activeLines.includes("set -eu")) {
    throw new Error("build-osx-x64-onnxruntime.sh must enable 'set -eu'.");
  }
  if (!activeLines.includes(`PIN_COMMIT="${pin.upstreamCommit}"`)) {
    throw new Error(`PIN_COMMIT must match ${pin.upstreamCommit}.`);
  }
  if (!activeLines.includes(`ORT_VERSION="${pin.packageVersion}"`)) {
    throw new Error(`ORT_VERSION must match ${pin.packageVersion}.`);
  }

  const exportIndex = activeLines.indexOf("export CMAKE_POLICY_VERSION_MINIMUM=3.5");
  if (exportIndex === -1) {
    throw new Error("build-osx-x64-onnxruntime.sh must export CMAKE_POLICY_VERSION_MINIMUM=3.5.");
  }
  const buildIndex = activeLines.findIndex((line) => line.startsWith('"$SRC/build.sh" '));
  if (buildIndex === -1) {
    throw new Error('build-osx-x64-onnxruntime.sh must invoke "$SRC/build.sh".');
  }
  if (exportIndex > buildIndex) {
    throw new Error('export CMAKE_POLICY_VERSION_MINIMUM=3.5 must run before "$SRC/build.sh".');
  }

  const buildCommand = activeLines[buildIndex];
  for (const requiredFragment of [
    "--config Release",
    "--build_shared_lib",
    "--use_coreml",
    "--osx_arch x86_64",
    "--no_kleidiai",
    "--no_sve",
    "--cmake_extra_defines CMAKE_OSX_DEPLOYMENT_TARGET=13.0 CMAKE_POLICY_VERSION_MINIMUM=3.5",
    "--skip_tests",
    "--compile_no_warning_as_error",
    "--parallel",
  ]) {
    if (!buildCommand.includes(requiredFragment)) {
      throw new Error(`build.sh invocation must pass ${requiredFragment}.`);
    }
  }
}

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
  const cyg = spawnSync(shBin, ["-c", 'cd "$1" && pwd', "sh", hostPath], { encoding: "utf8" });
  if (cyg.status === 0 && cyg.stdout.trim()) {
    return cyg.stdout.trim();
  }
  return hostPath.replace(/\\/g, "/");
}

function writeExecutableLf(filePath, lines) {
  fs.writeFileSync(filePath, `${lines.join("\n")}\n`, { encoding: "utf8" });
  fs.chmodSync(filePath, 0o755);
}

test("build-osx-x64-onnxruntime.sh has pure LF endings, CMake 4 policy export, and Apple Silicon cross-compile flags", () => {
  const pin = JSON.parse(fs.readFileSync(pinPath, "utf8"));
  const rawBytes = fs.readFileSync(scriptPath);
  validateOsxX64BuildScript(rawBytes, pin);

  // Negative contract checks ensure missing flags, missing export, or CRLF bytes fail validation.
  const validText = rawBytes.toString("utf8");
  assert.throws(
    () => validateOsxX64BuildScript(Buffer.from(validText.replace(/\n/g, "\r\n"), "utf8"), pin),
    /pure LF line endings/
  );
  assert.throws(
    () =>
      validateOsxX64BuildScript(
        Buffer.from(validText.replace("export CMAKE_POLICY_VERSION_MINIMUM=3.5", "CMAKE_POLICY_VERSION_MINIMUM=3.5"), "utf8"),
        pin
      ),
    /must export CMAKE_POLICY_VERSION_MINIMUM=3.5/
  );
  assert.throws(
    () => validateOsxX64BuildScript(Buffer.from(validText.replaceAll("--no_kleidiai", ""), "utf8"), pin),
    /must pass --no_kleidiai/
  );
  assert.throws(
    () => validateOsxX64BuildScript(Buffer.from(validText.replaceAll("--no_sve", ""), "utf8"), pin),
    /must pass --no_sve/
  );
  assert.throws(
    () =>
      validateOsxX64BuildScript(
        Buffer.from(
          validText.replace(
            "--cmake_extra_defines CMAKE_OSX_DEPLOYMENT_TARGET=13.0 CMAKE_POLICY_VERSION_MINIMUM=3.5",
            "--cmake_extra_defines CMAKE_OSX_DEPLOYMENT_TARGET=13.0"
          ),
          "utf8"
        ),
        pin
      ),
    /must pass --cmake_extra_defines CMAKE_OSX_DEPLOYMENT_TARGET=13\.0 CMAKE_POLICY_VERSION_MINIMUM=3\.5/
  );
});

test("build-osx-x64-onnxruntime.sh passes sh -n syntax validation and stages verified osx-x64 artifacts end to end", (t) => {
  const shBin = resolvePosixSh();
  if (!shBin) {
    if (process.platform !== "win32") {
      assert.fail("POSIX sh is required on Unix hosts.");
    }
    t.skip("POSIX sh is not installed on this Windows host.");
    return;
  }

  // 1. Positive and negative POSIX sh -n syntax checks.
  const syntaxCheck = spawnSync(shBin, ["-n", "tools/packaging/build-osx-x64-onnxruntime.sh"], {
    cwd: repo,
    encoding: "utf8",
  });
  assert.equal(
    syntaxCheck.status,
    0,
    `sh -n failed: ${syntaxCheck.stderr || syntaxCheck.stdout}`
  );

  const tmp = makeTempDir();
  try {
    const brokenScript = path.join(tmp, "broken.sh");
    fs.writeFileSync(brokenScript, '#!/usr/bin/env sh\nif [ -z "$OUT" ]; then\n  echo missing fi\n', "utf8");
    const brokenCheck = spawnSync(shBin, ["-n", brokenScript], { cwd: tmp, encoding: "utf8" });
    assert.notEqual(brokenCheck.status, 0, "sh -n must reject invalid shell syntax");

    // 2. End-to-end production script execution with a stubbed macOS build toolchain.
    const pin = JSON.parse(fs.readFileSync(pinPath, "utf8"));
    const binDir = path.join(tmp, "bin");
    const captureDir = path.join(tmp, "capture");
    const fakeSourceDir = path.join(tmp, "fake-ort-source");
    const buildOutDir = path.join(tmp, "ort-out");
    fs.mkdirSync(binDir, { recursive: true });
    fs.mkdirSync(captureDir, { recursive: true });
    fs.mkdirSync(fakeSourceDir, { recursive: true });

    const capturePosix = toPosixPath(shBin, captureDir);
    const dylibPayload = "fake-mach-o-x86_64-onnxruntime-1.30.0";
    const expectedSha256 = createHash("sha256").update(`${dylibPayload}\n`, "utf8").digest("hex");

    writeExecutableLf(path.join(binDir, "uname"), [
      "#!/usr/bin/env sh",
      'echo "${FAKE_UNAME_S:-Darwin}"',
    ]);
    writeExecutableLf(path.join(binDir, "cmake"), ["#!/usr/bin/env sh", "exit 0"]);
    writeExecutableLf(path.join(binDir, "python3"), ["#!/usr/bin/env sh", "exit 0"]);
    writeExecutableLf(path.join(binDir, "lipo"), [
      "#!/usr/bin/env sh",
      'echo "Non-fat file: $2 is architecture: ${FAKE_LIPO_ARCH:-x86_64}"',
    ]);
    writeExecutableLf(path.join(binDir, "install_name_tool"), [
      "#!/usr/bin/env sh",
      `printf '%s\\n' "$@" > "${capturePosix}/install_name_tool.args"`,
    ]);
    writeExecutableLf(path.join(binDir, "shasum"), [
      "#!/usr/bin/env sh",
      'node -e \'const crypto = require("node:crypto"), fs = require("node:fs"); const f = process.argv[1]; console.log(crypto.createHash("sha256").update(fs.readFileSync(f)).digest("hex") + "  " + f);\' "$3"',
    ]);
    writeExecutableLf(path.join(binDir, "git"), [
      "#!/usr/bin/env sh",
      "set -eu",
      'if [ "${1:-}" = "clone" ]; then',
      '  DEST="$4"',
      '  mkdir -p "$DEST"',
      '  cat > "$DEST/LICENSE" <<\'EOF\'',
      "MIT License",
      "EOF",
      '  cat > "$DEST/ThirdPartyNotices.txt" <<\'EOF\'',
      "ONNX Runtime Third Party Notices",
      "EOF",
      '  cat > "$DEST/build.sh" <<\'SCRIPT\'',
      "#!/usr/bin/env sh",
      "set -eu",
      'SRC_ROOT="$(cd "$(dirname "$0")" && pwd)"',
      `printf '%s' "\${CMAKE_POLICY_VERSION_MINIMUM:-}" > "${capturePosix}/cmake_policy_env"`,
      `printf '%s\\n' "$@" > "${capturePosix}/build_sh.args"`,
      'mkdir -p "$SRC_ROOT/build/MacOS/Release"',
      `printf '%s\\n' "${dylibPayload}" > "$SRC_ROOT/build/MacOS/Release/libonnxruntime.1.30.0.dylib"`,
      "SCRIPT",
      '  chmod 0755 "$DEST/build.sh"',
      "  exit 0",
      "fi",
      'if [ "${1:-}" = "-C" ] && [ "${3:-}" = "checkout" ]; then',
      "  exit 0",
      "fi",
      'if [ "${1:-}" = "-C" ] && [ "${3:-}" = "rev-parse" ]; then',
      `  echo "\${FAKE_GIT_COMMIT:-${pin.upstreamCommit}}"`,
      "  exit 0",
      "fi",
      'echo "Unexpected git invocation: $*" >&2',
      "exit 1",
    ]);

    const binPosix = toPosixPath(shBin, binDir);
    const outPosix = toPosixPath(shBin, buildOutDir);
    const srcPosix = toPosixPath(shBin, fakeSourceDir);
    const tmpPosix = toPosixPath(shBin, tmp);

    const runScript = (args, extraEnv = {}) =>
      spawnSync(
        shBin,
        ["-c", 'PATH="$1:$PATH"; export PATH; shift; exec sh tools/packaging/build-osx-x64-onnxruntime.sh "$@"', "sh", binPosix, ...args],
        {
          cwd: repo,
          encoding: "utf8",
          env: {
            ...process.env,
            TMPDIR: tmpPosix,
            ...extraEnv,
          },
        }
      );

    // Negative production-path executions: argument validation, host check, and architecture check.
    const missingOut = runScript([]);
    assert.equal(missingOut.status, 2);
    assert.match(missingOut.stderr, /Usage:/);

    const unknownArg = runScript(["--bogus"]);
    assert.equal(unknownArg.status, 2);
    assert.match(unknownArg.stderr, /Unknown argument/);

    const wrongHost = runScript(["--out", `${outPosix}-linux`, "--source", srcPosix], { FAKE_UNAME_S: "Linux" });
    assert.equal(wrongHost.status, 1);
    assert.match(wrongHost.stderr, /requires macOS/);

    const wrongArch = runScript(["--out", `${outPosix}-arm64`, "--source", srcPosix], { FAKE_LIPO_ARCH: "arm64" });
    assert.equal(wrongArch.status, 1);
    assert.match(wrongArch.stderr, /Built dylib is not x86_64/);

    // Positive production-path execution.
    const okRun = runScript(["--out", outPosix, "--source", srcPosix]);
    assert.equal(okRun.status, 0, `build-osx-x64-onnxruntime.sh failed: ${okRun.stderr || okRun.stdout}`);

    const exportedPolicy = fs.readFileSync(path.join(captureDir, "cmake_policy_env"), "utf8");
    assert.equal(exportedPolicy, "3.5", "build.sh must receive exported CMAKE_POLICY_VERSION_MINIMUM=3.5");

    const buildArgs = fs
      .readFileSync(path.join(captureDir, "build_sh.args"), "utf8")
      .trim()
      .split("\n");
    assert.deepEqual(buildArgs, [
      "--config",
      "Release",
      "--build_shared_lib",
      "--use_coreml",
      "--osx_arch",
      "x86_64",
      "--no_kleidiai",
      "--no_sve",
      "--cmake_extra_defines",
      "CMAKE_OSX_DEPLOYMENT_TARGET=13.0",
      "CMAKE_POLICY_VERSION_MINIMUM=3.5",
      "--skip_tests",
      "--compile_no_warning_as_error",
      "--parallel",
    ]);

    const installNameArgs = fs
      .readFileSync(path.join(captureDir, "install_name_tool.args"), "utf8")
      .trim()
      .split("\n");
    assert.equal(installNameArgs[0], "-id");
    assert.equal(installNameArgs[1], "@rpath/libonnxruntime.dylib");

    const builtDylib = path.join(buildOutDir, "libonnxruntime.dylib");
    const builtLicense = path.join(buildOutDir, "onnxruntime-LICENSE.txt");
    const builtNotices = path.join(buildOutDir, "onnxruntime-ThirdPartyNotices.txt");
    const builtMeta = JSON.parse(fs.readFileSync(path.join(buildOutDir, "libonnxruntime.dylib.json"), "utf8"));
    assert.equal(builtMeta.format, "minnex.onnxruntime-osx-x64/1");
    assert.equal(builtMeta.packageVersion, pin.packageVersion);
    assert.equal(builtMeta.upstreamCommit, pin.upstreamCommit);
    assert.equal(builtMeta.target, "osx-x64");
    assert.equal(builtMeta.sha256, expectedSha256);
    assert.deepEqual(builtMeta.providers, ["CPUExecutionProvider", "CoreMLExecutionProvider"]);
    assert.equal(
      fs.readFileSync(path.join(buildOutDir, "libonnxruntime.dylib.sha256"), "utf8"),
      `${expectedSha256}  libonnxruntime.dylib\n`
    );

    // 3. Stage the built artifacts into an osx-x64 standalone package surface to verify shipped parity.
    const payloadDir = path.join(tmp, "payload-osx-x64");
    const licensesDir = path.join(payloadDir, "licenses");
    fs.mkdirSync(licensesDir, { recursive: true });
    fs.writeFileSync(path.join(payloadDir, "minnex-node"), "fake-osx-x64-host");
    fs.writeFileSync(path.join(licensesDir, "LICENSE"), "AGPL-3.0-or-later\n");
    fs.writeFileSync(path.join(licensesDir, "LICENSING.md"), "Licensing\n");
    fs.writeFileSync(
      path.join(payloadDir, "service.json"),
      `${JSON.stringify({ format: "minnex.service/1", app: "node", version: "0.1.0", command: "minnex-node", args: [] }, null, 2)}\n`
    );

    stageOsxX64OnnxRuntime({
      folder: payloadDir,
      licensesDir,
      ortPath: builtDylib,
      expectedSha256: builtMeta.sha256,
      ortLicensePath: builtLicense,
      ortNoticesPath: builtNotices,
    });

    const stagedOut = path.join(tmp, "standalone-osx-x64");
    const standalone = buildStandalonePackages({
      target: "osx-x64",
      from: payloadDir,
      out: stagedOut,
      format: "dmg",
      stageOnly: true,
    });
    const dmg = standalone.results[0];
    const bundledNodeDir = path.join(dmg.dmgRoot, "Minnex Node.app", "Contents", "MacOS");
    const bundledResourcesDir = path.join(dmg.dmgRoot, "Minnex Node.app", "Contents", "Resources");
    assert.ok(fs.existsSync(path.join(bundledNodeDir, "libonnxruntime.dylib")));
    assert.equal(fs.existsSync(path.join(bundledNodeDir, "licenses")), false);
    assert.ok(fs.existsSync(path.join(bundledResourcesDir, "licenses", "onnxruntime-LICENSE.txt")));
    assert.ok(fs.existsSync(path.join(bundledResourcesDir, "licenses", "onnxruntime-ThirdPartyNotices.txt")));

    // Negative parity check: omitting the built dylib fails staging.
    assert.throws(
      () =>
        stageOsxX64OnnxRuntime({
          folder: path.join(tmp, "missing-out"),
          licensesDir: path.join(tmp, "missing-out", "licenses"),
          ortPath: path.join(buildOutDir, "missing-libonnxruntime.dylib"),
          expectedSha256: builtMeta.sha256,
        }),
      /not found/
    );
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});
