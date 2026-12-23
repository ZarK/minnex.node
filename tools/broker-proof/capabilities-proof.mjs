// Proof run of the Node capabilities of /v1/run against a running Node build (W2.1): embed.text, embed.image,
// image.tags, ocr and faces, with public pictures of the Minnex Photos test corpus. It checks each answer against the
// reference values of the runtime's tests and prints the model records.
//
// Needs: a Node started with MINNEX_HOME, MINNEX_APPS_DIR and MINNEX_PACKS_DIR in scratch folders, with the packs of
// the five capabilities installed in that store.
//   node capabilities-proof.mjs --testdata <minnex.photos>/testdata
import http from "node:http";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const flag = (name) => {
  const i = process.argv.indexOf(`--${name}`);
  return i > 0 ? process.argv[i + 1] : undefined;
};
const testData = flag("testdata");
if (!testData || !process.env.MINNEX_APPS_DIR) {
  console.error("Set MINNEX_APPS_DIR and give --testdata.");
  process.exit(2);
}
const references = path.join(here, "..", "..", "tests", "Minnex.Node.Runtime.Tests", "Fixtures", "references");
const readJson = (file) => JSON.parse(fs.readFileSync(file, "utf8"));
const socketPath = readJson(path.join(process.env.MINNEX_APPS_DIR, "node.json")).running.socket;

function call(method, url, body) {
  return new Promise((resolve, reject) => {
    const data = body === undefined ? null : Buffer.from(JSON.stringify(body));
    const req = http.request({ socketPath, method, path: url, headers: {
      Host: "localhost",
      ...(data ? { "Content-Type": "application/json", "Content-Length": data.length } : {}),
    } }, (res) => {
      const chunks = [];
      res.on("data", (c) => chunks.push(c));
      res.on("end", () => resolve({ status: res.statusCode, json: JSON.parse(Buffer.concat(chunks).toString("utf8") || "null") }));
    });
    req.on("error", reject);
    if (data) req.write(data);
    req.end();
  });
}

let failures = 0;
function check(ok, text) {
  console.log(`${ok ? "ok  " : "FAIL"} ${text}`);
  if (!ok) failures++;
}
const image = (file) => ({ base64: fs.readFileSync(file).toString("base64"), mediaType: "image/jpeg" });
const models = (record) => record.models.map((m) => `${m.id}@${m.version} ${m.sha256.slice(0, 12)}`).join(", ");
const cosine = (a, b) => a.reduce((sum, x, i) => sum + x * b[i], 0);

async function run(functionName, input) {
  const started = Date.now();
  const response = await call("POST", "/v1/run", { app: "proof", function: `proof.${functionName}`, input, deadlineMs: 120000 });
  if (response.status !== 200) {
    check(false, `${functionName}: ${response.status} ${JSON.stringify(response.json)}`);
    return null;
  }
  console.log(`\n=== ${functionName}: ${Date.now() - started} ms on ${response.json.record.device}; ${models(response.json.record)}`);
  check(response.json.record.models.every((m) => /^[0-9a-f]{64}$/.test(m.sha256)), "every model has its sha256");
  return response.json;
}

const functions = [
  ["text", "embed.text", ["multilingual-e5-small"]],
  ["image", "embed.image", ["siglip2-base-patch16-224"]],
  ["tags", "image.tags", ["siglip2-base-patch16-224"]],
  ["ocr", "ocr", ["pp-ocrv6-small-det", "pp-ocrv6-medium-rec", "pp-lcnet-x1-0-textline-ori"]],
  ["faces", "faces", ["yunet-2023mar", "auraface-glintr100"]],
];
const registered = await call("POST", "/v1/apps/register", {
  app: "proof", version: "1.0.0",
  functions: functions.map(([name, capability, packs]) => ({ name, capabilities: [capability], lane: "interactive", runsIn: "node", required: true, packs })),
});
for (const f of registered.json.functions) check(f.state === "ready", `${f.id} is ${f.state} ${f.reason ?? ""}`);

const text = await run("text", { texts: ["A dog on the beach", "Ein Hund am Strand", "The tax report for 2024"], type: "passage" });
if (text) {
  const [dog, hund, tax] = text.result.vectors;
  check(text.result.dims === 384 && dog.length === 384, "384 values");
  check(cosine(dog, hund) > cosine(dog, tax), `the same meaning in two languages is closer: ${cosine(dog, hund).toFixed(3)} > ${cosine(dog, tax).toFixed(3)}`);
}

const textPictures = readJson(path.join(references, "text-reading-references.json")).pictures;
const facePictures = readJson(path.join(references, "face-references.json")).pictures.filter((p) => p.faces.length > 0 && !p.tier);
const reading = textPictures.find((p) => p.lines.length >= 2);
const crowd = facePictures.find((p) => p.faces.length >= 2);
const readingFile = path.join(testData, reading.path);
const crowdFile = path.join(testData, "corpora", crowd.source);

const vectors = await run("image", { images: [image(crowdFile), image(readingFile), image(crowdFile)] });
if (vectors) {
  const [first, other, again] = vectors.result.vectors;
  check(vectors.result.dims === 768 && first.length === 768, "768 values for each image");
  check(cosine(first, again) > 0.9999, `the same picture gives the same vector: ${cosine(first, again).toFixed(6)}`);
  check(cosine(first, other) < 0.9, `another picture gives another vector: ${cosine(first, other).toFixed(3)}`);
}

const tags = await run("tags", { images: [image(crowdFile)] });
if (tags) {
  console.log(tags.result.results[0].tags.map((t) => `${t.label} ${t.score}`).join("; "));
  check(tags.result.results[0].tags.length > 0, "tags with the built-in labels");
}
const chosen = await run("tags", { images: [image(crowdFile)], labels: ["a person", "a bowl of soup"] });
if (chosen) {
  console.log(JSON.stringify(chosen.result.results[0].tags));
  check(chosen.result.results[0].tags.length === 2, "one tag for each label of the call");
}

const ocr = await run("ocr", { images: [image(readingFile)] });
if (ocr) {
  const result = ocr.result.results[0];
  console.log(result.lines.map((l) => `${l.text} [${l.box}] ${l.score}`).join("\n"));
  const expected = reading.lines.filter((l) => l.score >= 0.7).map((l) => l.text);
  const found = expected.filter((line) => result.text.includes(line));
  check(found.length === expected.length, `${found.length} of ${expected.length} reference lines read in ${path.basename(readingFile)}`);
}

const faces = await run("faces", { images: [image(crowdFile)] });
if (faces) {
  const found = faces.result.results[0].faces;
  check(found.length === crowd.faces.length, `${found.length} of ${crowd.faces.length} reference faces in ${path.basename(crowdFile)}`);
  check(found.every((f) => f.vector.length === 512 && f.landmarks.length === 5), "each face has 5 landmarks and 512 values");
  const box = crowd.faces[0].rect;
  const near = found.some((f) => f.box.every((v, i) => Math.abs(v - box[i]) < 2));
  check(near, `the first reference face at [${box}] is found at the same place`);
}

const refused = await call("POST", "/v1/run", { app: "proof", function: "proof.image", input: { images: [{ base64: "bm90IGEgcGljdHVyZQ==", mediaType: "image/jpeg" }] } });
check(refused.status === 400 && refused.json.error?.code === "invalid_input", `a file that is no picture: ${refused.status} ${refused.json.error?.code}`);

const capabilities = await call("GET", "/v1/capabilities");
for (const name of ["embed.text", "embed.image", "image.tags", "ocr", "faces"])
  check(capabilities.json.items.find((c) => c.name === name)?.state === "ready", `${name} is ready in /v1/capabilities`);

console.log(failures === 0 ? "\nAll checks passed." : `\n${failures} checks failed.`);
process.exit(failures === 0 ? 0 : 1);
