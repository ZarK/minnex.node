import { createHash, randomBytes } from "node:crypto";
import fs from "node:fs";
import path from "node:path";

export const TARGETS = ["win-x64", "win-arm64", "osx-arm64", "osx-x64", "linux-x64", "linux-arm64"];
export const SERVICE_MANIFEST_FORMAT = "minnex.service/1";
export const SERVICES_FOLDER_FORMAT = "minnex.services-folder/1";
export const SERVICES_CLIENT_FORMAT = "minnex.services-client/1";
export const SERVICES_MARKER = "minnex-services.json";
export const SHA256_PATTERN = /^[0-9a-f]{64}$/;
export const SEMVER_PATTERN = /^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$/;

export function sha256File(file) {
  return createHash("sha256").update(fs.readFileSync(file)).digest("hex");
}

/** Copies a tree of regular files and directories. Any symlink or special file fails the operation. */
export function copyTreeNoLinks(from, to) {
  const stat = fs.lstatSync(from);
  if (stat.isSymbolicLink()) {
    throw new Error(`${from} is a link. A packaged service copy must contain no links.`);
  }
  if (stat.isDirectory()) {
    fs.mkdirSync(to, { recursive: true });
    for (const entry of fs.readdirSync(from)) {
      copyTreeNoLinks(path.join(from, entry), path.join(to, entry));
    }
    return;
  }
  if (!stat.isFile()) {
    throw new Error(`${from} is not a regular file or directory.`);
  }
  fs.mkdirSync(path.dirname(to), { recursive: true });
  fs.copyFileSync(from, to);
  fs.chmodSync(to, stat.mode & 0o777);
}

/** Walks a directory tree, failing on any symlink or non-file/non-directory entry, returning regular file paths. */
export function listFilesNoLinks(root) {
  const files = [];
  const walk = (dir) => {
    for (const entry of fs.readdirSync(dir)) {
      const full = path.join(dir, entry);
      const stat = fs.lstatSync(full);
      if (stat.isSymbolicLink()) {
        throw new Error(`${full} is a link. A packaged service copy must contain no links.`);
      }
      if (stat.isDirectory()) {
        walk(full);
      } else if (stat.isFile()) {
        files.push(full);
      } else {
        throw new Error(`${full} is not a regular file or directory.`);
      }
    }
  };
  walk(root);
  return files;
}

/** Reads and validates a service.json manifest inside a service payload directory. */
export function readServiceManifest(folder, expectedApp = "node", expectedVersion = null) {
  if (typeof folder !== "string" || folder.length === 0 || !fs.existsSync(folder)) {
    throw new Error(`Payload folder does not exist: '${folder ?? ""}'.`);
  }
  const folderStat = fs.lstatSync(folder);
  if (folderStat.isSymbolicLink() || !folderStat.isDirectory()) {
    throw new Error(`${folder} must be a real directory, not a link.`);
  }
  const manifestPath = path.join(folder, "service.json");
  if (!fs.existsSync(manifestPath)) {
    throw new Error(`${folder} has no service.json.`);
  }
  const manifestStat = fs.lstatSync(manifestPath);
  if (manifestStat.isSymbolicLink() || !manifestStat.isFile()) {
    throw new Error(`${manifestPath} must be a regular file, not a link.`);
  }
  let manifest;
  try {
    manifest = JSON.parse(fs.readFileSync(manifestPath, "utf8"));
  } catch (err) {
    throw new Error(`${manifestPath}: invalid JSON: ${err.message}`);
  }
  if (!manifest || typeof manifest !== "object" || Array.isArray(manifest)) {
    throw new Error(`${manifestPath}: manifest must be a JSON object.`);
  }
  if (manifest.format !== SERVICE_MANIFEST_FORMAT) {
    throw new Error(`${manifestPath}: format must be ${SERVICE_MANIFEST_FORMAT}.`);
  }
  if (manifest.app !== expectedApp) {
    throw new Error(`${manifestPath}: app must be ${expectedApp}, got ${manifest.app}.`);
  }
  if (typeof manifest.version !== "string" || !SEMVER_PATTERN.test(manifest.version)) {
    throw new Error(`${manifestPath}: version must be a semantic version, got ${manifest.version}.`);
  }
  if (expectedVersion !== null && manifest.version !== expectedVersion) {
    throw new Error(`${manifestPath}: version is ${manifest.version}, expected ${expectedVersion}.`);
  }
  const command = manifest.command;
  if (typeof command !== "string" || command.length === 0 || path.isAbsolute(command) || command.includes("\\") || command.includes(":")) {
    throw new Error(`${manifestPath}: command must be a relative path inside the service folder.`);
  }
  const resolvedFolder = path.resolve(folder);
  const resolvedCommand = path.resolve(resolvedFolder, command);
  const rel = path.relative(resolvedFolder, resolvedCommand);
  if (!rel || rel.startsWith("..") || path.isAbsolute(rel)) {
    throw new Error(`${manifestPath}: command ${command} escapes the service folder.`);
  }
  if (!fs.existsSync(resolvedCommand)) {
    throw new Error(`${manifestPath}: command ${command} does not exist.`);
  }
  const stat = fs.lstatSync(resolvedCommand);
  if (stat.isSymbolicLink() || !stat.isFile()) {
    throw new Error(`${manifestPath}: command ${command} must be a regular file.`);
  }
  const realFolder = fs.realpathSync(resolvedFolder);
  const realCommand = fs.realpathSync(resolvedCommand);
  const realRel = path.relative(realFolder, realCommand);
  if (!realRel || realRel.startsWith("..") || path.isAbsolute(realRel)) {
    throw new Error(`${manifestPath}: command ${command} escapes the service folder through a link.`);
  }
  if (!Array.isArray(manifest.args) || !manifest.args.every((arg) => typeof arg === "string")) {
    throw new Error(`${manifestPath}: args must be an array of strings.`);
  }
  return { format: manifest.format, app: manifest.app, version: manifest.version, command, args: [...manifest.args] };
}

/**
 * Stages and verifies the MIT-licensed osx-x64 libonnxruntime.dylib (CPU + Core ML) beside minnex-node
 * and copies ONNX Runtime's MIT license notices into licenses/.
 */
export function stageOsxX64OnnxRuntime({ folder, licensesDir, ortPath, expectedSha256, ortLicensePath, ortNoticesPath }) {
  if (!ortPath) {
    throw new Error(
      "osx-x64 packaging requires a SHA-256-verified libonnxruntime.dylib (x86_64, CPU + Core ML). "
      + "Build it with tools/packaging/build-osx-x64-onnxruntime.sh and pass --osx-x64-ort <path> and --osx-x64-ort-sha256 <sha256>."
    );
  }
  if (!expectedSha256 || !SHA256_PATTERN.test(expectedSha256)) {
    throw new Error(
      `osx-x64 libonnxruntime.dylib requires a 64-character lowercase hex SHA-256 pin; got '${expectedSha256 ?? ""}'.`
    );
  }
  if (!fs.existsSync(ortPath)) {
    throw new Error(`osx-x64 ONNX Runtime library not found: ${ortPath}`);
  }
  const stat = fs.lstatSync(ortPath);
  if (stat.isSymbolicLink() || !stat.isFile()) {
    throw new Error(`osx-x64 ONNX Runtime library must be a regular file, not a link: ${ortPath}`);
  }
  const actual = sha256File(ortPath);
  if (actual !== expectedSha256) {
    throw new Error(
      `osx-x64 libonnxruntime.dylib SHA-256 mismatch: got ${actual}, expected ${expectedSha256}.`
    );
  }

  const dest = path.join(folder, "libonnxruntime.dylib");
  fs.copyFileSync(ortPath, dest);
  fs.chmodSync(dest, 0o755);

  fs.mkdirSync(licensesDir, { recursive: true });
  if (ortLicensePath && fs.existsSync(ortLicensePath)) {
    fs.copyFileSync(ortLicensePath, path.join(licensesDir, "onnxruntime-LICENSE.txt"));
  }
  if (ortNoticesPath && fs.existsSync(ortNoticesPath)) {
    fs.copyFileSync(ortNoticesPath, path.join(licensesDir, "onnxruntime-ThirdPartyNotices.txt"));
  }

  return { path: dest, sha256: actual };
}

function assertValidServicesMarker(servicesDir) {
  const markerPath = path.join(servicesDir, SERVICES_MARKER);
  if (!fs.existsSync(markerPath)) {
    return false;
  }
  const stat = fs.lstatSync(markerPath);
  if (stat.isSymbolicLink() || !stat.isFile()) {
    throw new Error(`${markerPath} is not a regular file.`);
  }
  let parsed;
  try {
    parsed = JSON.parse(fs.readFileSync(markerPath, "utf8"));
  } catch (err) {
    throw new Error(`${markerPath} is not valid JSON: ${err.message}`);
  }
  if (parsed?.format !== SERVICES_FOLDER_FORMAT) {
    throw new Error(`${markerPath} has format '${parsed?.format}', expected '${SERVICES_FOLDER_FORMAT}'.`);
  }
  return true;
}

function writeAtomicJson(filePath, data) {
  fs.mkdirSync(path.dirname(filePath), { recursive: true });
  const temp = `${filePath}.${process.pid}-${randomBytes(4).toString("hex")}.tmp`;
  fs.writeFileSync(temp, `${JSON.stringify(data, null, 2)}\n`, "utf8");
  fs.renameSync(temp, filePath);
}

const SERVICES_LOCK = "services.lock";

function withServicesLock(servicesDir, action) {
  const lockPath = path.join(servicesDir, SERVICES_LOCK);
  const token = `${process.pid}-${randomBytes(4).toString("hex")}`;
  const payload = `${JSON.stringify({ pid: process.pid, token, startedAt: new Date().toISOString() })}\n`;
  let acquired = false;
  for (let attempt = 0; attempt < 20; attempt++) {
    try {
      fs.writeFileSync(lockPath, payload, { flag: "wx", encoding: "utf8" });
      acquired = true;
      break;
    } catch (err) {
      if (err?.code !== "EEXIST") throw err;
      try {
        const stat = fs.statSync(lockPath);
        if (Date.now() - stat.mtimeMs > 60_000) {
          fs.unlinkSync(lockPath);
          continue;
        }
      } catch {
        continue;
      }
      Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 50);
    }
  }
  if (!acquired) {
    throw new Error(`Could not acquire ${lockPath}: another installer is modifying ${servicesDir}.`);
  }
  try {
    return action();
  } finally {
    try {
      const current = JSON.parse(fs.readFileSync(lockPath, "utf8"));
      if (current?.token === token) fs.unlinkSync(lockPath);
    } catch {
      // Lock file already removed.
    }
  }
}

/**
 * Installs a validated Minnex.Node payload into the single stable <servicesDir>/node/ directory and registers
 * <servicesDir>/clients/standalone.json, coexisting cleanly with desktop application clients.
 */
export function installStandalonePayload({ payloadDir, servicesDir, version = null, now = () => new Date().toISOString() }) {
  if (!servicesDir || !path.isAbsolute(servicesDir)) {
    throw new Error(`servicesDir must be an absolute path: '${servicesDir ?? ""}'.`);
  }
  const manifest = readServiceManifest(payloadDir, "node", version);
  listFilesNoLinks(payloadDir);

  if (fs.existsSync(servicesDir)) {
    const stat = fs.lstatSync(servicesDir);
    if (stat.isSymbolicLink() || !stat.isDirectory()) {
      throw new Error(`Services path must be a real directory: ${servicesDir}`);
    }
    const entries = fs.readdirSync(servicesDir);
    if (entries.length > 0 && !assertValidServicesMarker(servicesDir)) {
      throw new Error(
        `Refusing to install into ${servicesDir}: folder is not empty and has no ${SERVICES_MARKER} marker.`
      );
    }
    if (entries.length === 0) {
      writeAtomicJson(path.join(servicesDir, SERVICES_MARKER), { format: SERVICES_FOLDER_FORMAT });
    }
  } else {
    fs.mkdirSync(servicesDir, { recursive: true });
    writeAtomicJson(path.join(servicesDir, SERVICES_MARKER), { format: SERVICES_FOLDER_FORMAT });
  }

  return withServicesLock(servicesDir, () => {
    const serviceDir = path.join(servicesDir, "node");
    let installed = false;
    let sameVersionInstalled = false;
    if (fs.existsSync(serviceDir)) {
      try {
        const existing = readServiceManifest(serviceDir, "node");
        sameVersionInstalled = existing.version === manifest.version;
      } catch {
        sameVersionInstalled = false;
      }
    }
    if (!sameVersionInstalled) {
      const partial = path.join(servicesDir, `.partial-node-${manifest.version}-${randomBytes(4).toString("hex")}`);
      const backup = path.join(servicesDir, `.backup-node-${randomBytes(4).toString("hex")}`);
      let movedOld = false;
      try {
        copyTreeNoLinks(payloadDir, partial);
        readServiceManifest(partial, "node", manifest.version);
        if (fs.existsSync(serviceDir)) {
          fs.renameSync(serviceDir, backup);
          movedOld = true;
        }
        fs.renameSync(partial, serviceDir);
        if (movedOld) {
          fs.rmSync(backup, { recursive: true, force: true });
        }
        installed = true;
      } catch (err) {
        if (movedOld && !fs.existsSync(serviceDir) && fs.existsSync(backup)) {
          try {
            fs.renameSync(backup, serviceDir);
          } catch {
            // Keep original error.
          }
        }
        fs.rmSync(partial, { recursive: true, force: true });
        throw err;
      }
    }

    const program = path.join(serviceDir, manifest.command);
    const clientFile = path.join(servicesDir, "clients", "standalone.json");
    const clientRecord = {
      format: SERVICES_CLIENT_FORMAT,
      app: "standalone",
      productName: "Minnex Node",
      version: manifest.version,
      program,
      services: { node: manifest.version },
      updatedAt: now(),
    };
    writeAtomicJson(clientFile, clientRecord);

    return { serviceDir, clientFile, program, installed, version: manifest.version };
  });
}

/**
 * Uninstalls the standalone Minnex.Node client registration. Removes <servicesDir>/node/
 * only when no other live client remains under <servicesDir>/clients/.
 */
export function uninstallStandalonePayload({ servicesDir, version = null }) {
  if (!servicesDir || !path.isAbsolute(servicesDir)) {
    throw new Error(`servicesDir must be an absolute path: '${servicesDir ?? ""}'.`);
  }
  if (version !== null && (typeof version !== "string" || !SEMVER_PATTERN.test(version))) {
    throw new Error(`version must be a semantic version: '${version ?? ""}'.`);
  }
  if (!fs.existsSync(servicesDir)) {
    return { removedClient: false, removedService: false, remainingClients: [] };
  }
  if (!assertValidServicesMarker(servicesDir)) {
    throw new Error(
      `Refusing to modify ${servicesDir}: missing valid ${SERVICES_MARKER} marker.`
    );
  }

  return withServicesLock(servicesDir, () => {
    const clientsDir = path.join(servicesDir, "clients");
    const standaloneFile = path.join(clientsDir, "standalone.json");
    let removedClient = false;
    if (fs.existsSync(standaloneFile)) {
      fs.unlinkSync(standaloneFile);
      removedClient = true;
    }

    const remainingClients = [];
    if (fs.existsSync(clientsDir)) {
      for (const entry of fs.readdirSync(clientsDir)) {
        if (!entry.endsWith(".json")) continue;
        const full = path.join(clientsDir, entry);
        try {
          const parsed = JSON.parse(fs.readFileSync(full, "utf8"));
          if (parsed?.format === SERVICES_CLIENT_FORMAT && typeof parsed.program === "string" && fs.existsSync(parsed.program)) {
            remainingClients.push(parsed.app ?? entry);
          } else if (parsed?.format === SERVICES_CLIENT_FORMAT) {
            fs.unlinkSync(full);
          }
        } catch {
          // Leave unknown files alone; they belong to another writer.
        }
      }
    }

    let removedService = false;
    if (remainingClients.length === 0) {
      const nodeRoot = path.join(servicesDir, "node");
      if (fs.existsSync(nodeRoot)) {
        fs.rmSync(nodeRoot, { recursive: true, force: true });
        removedService = true;
      }
      if (fs.existsSync(clientsDir) && fs.readdirSync(clientsDir).length === 0) {
        fs.rmdirSync(clientsDir);
      }
    }

    return { removedClient, removedService, remainingClients };
  });
}
