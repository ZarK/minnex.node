// Proof run of the Minnex Node broker and scheduler (W1.18, W1.18a) against a running Node build.
// It finds Node through its app record (MINNEX_APPS_DIR/node.json), talks HTTP over the named pipe or Unix socket
// with node:http only, starts and stops openai-test-server.mjs as the backend at a URL, and prints every request,
// the wait reasons that /v1/queue shows, and the scheduler's measurements.
//
// Needs: a Node started with MINNEX_HOME, MINNEX_APPS_DIR and MINNEX_PACKS_DIR in scratch folders, the pack
// multilingual-e5-small installed in that store, and a public text file (one paragraph per blank-line block).
//   node proof.mjs --text <file> [--port 18080] [--image <png>] [--chat-model <id>] [--llmsnap-url <url>]
//   node proof.mjs --first-call          (right after a restart of Node: one chat at once, nothing else)
// --image sends real chats (plain, streamed, and with the image) to the local Ollama under the auto route.
// --llmsnap-url adds a llmsnap proxy on the network and only lists its models; without it that part is skipped.
// It refuses to run unless MINNEX_HOME, MINNEX_ARCHIVE_HOME and MINNEX_APPS_DIR are in the temp folder, because it
// replaces the routes and adds and removes backends of the Node it finds; --scratch confirms other scratch folders.
import http from "node:http";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { spawn, execFileSync } from "node:child_process";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const flag = (name, fallback) => {
  const i = process.argv.indexOf(`--${name}`);
  return i > 0 ? process.argv[i + 1] : fallback;
};
const scratchRoot = path.resolve(os.tmpdir()).toLowerCase();
for (const name of ["MINNEX_HOME", "MINNEX_ARCHIVE_HOME", "MINNEX_APPS_DIR"]) {
  const value = process.env[name];
  if (!value) { console.error(`${name} must name a scratch folder.`); process.exit(2); }
  if (!process.argv.includes("--scratch") && !path.resolve(value).toLowerCase().startsWith(scratchRoot)) {
    console.error(`${name} (${value}) is not in the temp folder ${os.tmpdir()}; give --scratch if it is a scratch folder.`);
    process.exit(2);
  }
}
const port = Number(flag("port", 18080));
const textFile = flag("text");
const outDir = flag("out", path.join(process.env.MINNEX_HOME ?? ".", "proof-out"));
fs.mkdirSync(outDir, { recursive: true });
const apiKey = `proof-key-${Date.now().toString(36)}`;
const t0 = Date.now();
const stamp = () => `${((Date.now() - t0) / 1000).toFixed(2).padStart(7)}s`;
const log = (...parts) => console.log(stamp(), ...parts);
const title = (text) => console.log(`\n=== ${text}`);

const record = JSON.parse(fs.readFileSync(path.join(process.env.MINNEX_APPS_DIR, "node.json"), "utf8"));
const socketPath = record.running.socket;
const agent = new http.Agent({ keepAlive: true, maxSockets: 64 });

function request(method, url, body, headers = {}, raw = false) {
  return new Promise((resolve, reject) => {
    const data = body === undefined ? null : Buffer.isBuffer(body) ? body : Buffer.from(JSON.stringify(body));
    const req = http.request({ socketPath, agent, method, path: url, headers: {
      Host: "localhost",
      ...(data && !headers["Content-Type"] ? { "Content-Type": "application/json" } : {}),
      ...(data ? { "Content-Length": data.length } : {}),
      ...headers,
    } }, (res) => {
      const chunks = [];
      res.on("data", (c) => chunks.push(c));
      res.on("end", () => {
        const buffer = Buffer.concat(chunks);
        const text = buffer.toString("utf8");
        let json = null;
        if (!raw && (res.headers["content-type"] ?? "").includes("json")) json = JSON.parse(text);
        resolve({ status: res.statusCode, headers: res.headers, json, text, buffer });
      });
    });
    req.on("error", reject);
    if (data) req.write(data);
    req.end();
  });
}
const get = (url, headers) => request("GET", url, undefined, headers);
const post = (url, body, headers) => request("POST", url, body, headers);
const put = (url, body) => request("PUT", url, body);
const del = (url) => request("DELETE", url);

let server = null;
function startServer() {
  server = spawn(process.execPath, [path.join(here, "openai-test-server.mjs"), "--port", String(port), "--delay-ms", "400", "--key", apiKey], { stdio: ["ignore", "pipe", "pipe"] });
  server.stdout.on("data", (d) => String(d).trimEnd().split("\n").forEach((line) => log(`  [test server] ${line}`)));
  server.stderr.on("data", (d) => log(`  [test server err] ${String(d).trimEnd()}`));
  return new Promise((resolve) => setTimeout(resolve, 600));
}
function stopServer() {
  return new Promise((resolve) => { server.once("exit", () => resolve()); server.kill(); });
}

// Watches /v1/queue and prints each change of an item's state or reason.
function watchQueue(label) {
  const seen = new Map();
  let stop = false;
  const done = (async () => {
    while (!stop) {
      const queue = (await get("/v1/queue")).json.items;
      for (const item of queue) {
        const key = `${item.state}|${item.wait?.reason ?? ""}|${item.wait?.reason === "backend-down" ? item.wait.retryAt : ""}`;
        if (seen.get(item.id) !== key) {
          seen.set(item.id, key);
          log(`  [queue ${label}] ${item.id} ${item.app} ${item.function} ${item.lane} ${item.state}${item.wait ? ` ${item.wait.reason} ahead=${item.wait.ahead ?? "-"}${item.wait.retryAt ? ` retryAt=${item.wait.retryAt}` : ""}: ${item.wait.detail}` : ""}`);
        }
      }
      await new Promise((r) => setTimeout(r, 150));
    }
  })();
  return async () => { stop = true; await done; };
}

const paragraphs = !textFile ? [] : fs.readFileSync(textFile, "utf8").replace(/\r/g, "").split(/\n\s*\n/).map((p) => p.replace(/\s+/g, " ").trim()).filter((p) => p.length > 40);
let next = 0;
const take = (n) => { const slice = paragraphs.slice(next, next + n); next += n; return slice; };
let textsSent = 0;
let vectorsBack = 0;
function count(res, texts) {
  textsSent += texts.length;
  vectorsBack += res.json?.result?.vectors?.length ?? res.json?.job?.result?.vectors?.length ?? 0;
}
const short = (r) => r ? `queuedMs=${r.queuedMs} runMs=${r.runMs} device=${r.device} engine=${r.engine} route=${r.route} lane=${r.lane} batchKey=${r.batchKey}` : "-";

if (process.argv.includes("--first-call")) {
  // Node was just started with its backends and registrations from before: one chat at once.
  const startedAt = Date.now();
  const first = await post("/v1/chat/completions", { model: "default", max_tokens: 400, messages: [{ role: "user", content: "Answer with one word: what colour is the sky on a clear day?" }] },
    { "Minnex-App": "notes", "Minnex-Function": "notes.answers", "Minnex-Lane": "interactive" });
  log(`first chat after start: ${first.status} in ${Date.now() - startedAt} ms: ${first.json?.choices?.[0]?.message?.content ?? first.text}`);
  log(`record: ${short(first.json?.minnex)} model=${first.json?.minnex?.models?.[0]?.id} fingerprint=${first.json?.minnex?.models?.[0]?.fingerprint}`);
  agent.destroy();
  process.exit(first.status === 200 ? 0 : 1);
}

title(`Node at ${record.running.socket ? "its pipe" : "?"} (pid ${record.running.pid}); ${paragraphs.length} paragraphs in ${path.basename(textFile)}`);
log("GET /health", JSON.stringify((await get("/health")).json));
const status0 = (await get("/v1/status")).json;
log("devices", JSON.stringify(status0.devices));

title("Backends: discover on 127.0.0.1, then add the test server with a key");
log("POST /v1/backends/discover", JSON.stringify((await post("/v1/backends/discover")).json));
await startServer();
const added = await post("/v1/backends", { url: `http://127.0.0.1:${port}/v1`, type: "openai", label: "Test server", apiKey, concurrency: 2 });
log(`POST /v1/backends ${added.status}`, JSON.stringify(added.json));
const backendId = added.json.id;
const credentials = () => process.platform === "win32"
  ? execFileSync("cmdkey", ["/list"], { encoding: "utf8" }).split(String.fromCharCode(10)).filter((l) => l.includes("minnex-node/")).map((l) => l.trim())
  : [];
log("Windows Credential Manager entries of minnex-node:", JSON.stringify(credentials()));
log("settings.json has the key:", fs.readFileSync(path.join(process.env.MINNEX_HOME, "Node", "settings.json"), "utf8").includes(apiKey));
const nonLocal = await post("/v1/backends", { url: "http://192.0.2.10:8000/v1", type: "openai", label: "Documentation address" });
log(`POST /v1/backends (TEST-NET-1 address, unreachable) ${nonLocal.status} local=${nonLocal.json.local} state=${nonLocal.json.state} warning=${JSON.stringify(nonLocal.json.warning ?? null)}`);
await del(`/v1/backends/${nonLocal.json.id}`);
const nodeBackend = await post("/v1/backends", { url: "http://127.0.0.1:9/v1", type: "node" });
log(`POST /v1/backends type node ${nodeBackend.status}`, JSON.stringify(nodeBackend.json));

title("Two made-up apps register");
const e5 = "multilingual-e5-small";
const reg1 = await post("/v1/apps/register", { app: "ledger", version: "0.1.0", functions: [
  { name: "merchant-embeddings", capabilities: ["embed.text"], lane: "background", runsIn: "node", required: false, packs: [e5] },
] });
log(`register ledger ${reg1.status}`, JSON.stringify(reg1.json.functions.map((f) => [f.id, f.state, f.route.kind])));
const reg2 = await post("/v1/apps/register", { app: "notes", version: "0.1.0", functions: [
  { name: "search", capabilities: ["embed.text"], lane: "interactive", runsIn: "node", required: false, packs: [e5] },
  { name: "index", capabilities: ["embed.text"], lane: "background", runsIn: "node", required: false, packs: [e5] },
  { name: "related", capabilities: ["embed.text"], lane: "background", runsIn: "node", required: false, packs: [] },
  { name: "answers", capabilities: ["chat", "vision"], lane: "interactive", runsIn: "node", required: false, packs: [] },
  { name: "speak", capabilities: ["tts"], lane: "interactive", runsIn: "node", required: false, packs: [] },
  { name: "listen", capabilities: ["stt"], lane: "interactive", runsIn: "node", required: false, packs: [] },
] });
log(`register notes ${reg2.status}`, JSON.stringify(reg2.json.functions.map((f) => [f.id, f.state, f.route.kind])));

title("Routes: three notes functions go to the test server (decision 36); a node route is refused");
const routes = { default: { kind: "auto" }, functions: {
  "notes.related": { kind: "url", backend: backendId, model: "test-embed-small" },
  "notes.speak": { kind: "url", backend: backendId, model: "test-tts" },
  "notes.listen": { kind: "url", backend: backendId, model: "test-whisper" },
} };
log("PUT /v1/routes", (await put("/v1/routes", routes)).status);
const refused = await put("/v1/routes", { default: { kind: "node", backend: backendId }, functions: {} });
log(`PUT /v1/routes with a node route ${refused.status}`, JSON.stringify(refused.json));
log("GET /v1/routes", JSON.stringify((await get("/v1/routes")).json));
for (const f of (await get("/v1/functions")).json.items) log(`  function ${f.id}: ${f.state} route=${f.route.kind}${f.reason ? ` (${f.reason})` : ""}`);

title("1. Batching across apps on a cold model, with the reason each call waits");
let unwatch = watchQueue("batching");
const batchCalls = [];
for (let i = 0; i < 3; i++) {
  const texts = take(8);
  batchCalls.push(post("/v1/run", { app: "ledger", function: "ledger.merchant-embeddings", batchKey: "ledger-import-1", input: { texts, type: "passage" } }).then((r) => (count(r, texts), r)));
}
for (let i = 0; i < 2; i++) {
  const texts = take(8);
  batchCalls.push(post("/v1/run", { app: "notes", function: "notes.index", batchKey: "notes-import-1", input: { texts, type: "passage" } }).then((r) => (count(r, texts), r)));
}
const batchResults = await Promise.all(batchCalls);
await unwatch();
for (const r of batchResults) log(`  run ${r.status} ${r.json.record?.app} vectors=${r.json.result?.vectors?.length} dims=${r.json.result?.dims} ${short(r.json.record)}`);
let status = (await get("/v1/status")).json;
const deviceStatus = () => status.scheduler.resources.filter((x) => x.kind === "device");
log("scheduler device stats", JSON.stringify(deviceStatus()));

title("2. The model card check: the scores of the card's four texts through Node");
const card = [
  "how much protein should a female eat",
  "南瓜的家常做法",
  "As a general guideline, the CDC's average requirement of protein for women ages 19 to 70 is 46 grams per day. But, as you can see from this chart, you'll need to increase that if you're expecting or training for a marathon. Check out the chart below to see how much protein you should be eating each day.",
  "1.清炒南瓜丝 原料:嫩南瓜半个 调料:葱、盐、白糖、鸡精 做法: 1、南瓜用刀薄薄的削去表面一层皮,用勺子刮去瓤 2、擦成细丝(没有擦菜板就用刀慢慢切成细丝) 3、锅烧热放油,入葱花煸出香味 4、入南瓜丝快速翻炒一分钟左右,放盐、一点白糖和鸡精调味出锅 2.香葱炒南瓜 原料:南瓜1只 调料:香葱、蒜末、橄榄油、盐 做法: 1、将南瓜去皮,切成片 2、油锅8成热后,将蒜末放入爆香 3、爆香后,将南瓜片放入,翻炒 4、在翻炒的同时,可以不时地往锅里加水,但不要太多 5、放入盐,炒匀 6、南瓜差不多软和绵了之后,就可以关火 7、撒入香葱,即可出锅",
];
const q = await post("/v1/run", { app: "notes", function: "notes.search", input: { texts: card.slice(0, 2), type: "query" } });
const p = await post("/v1/run", { app: "notes", function: "notes.search", input: { texts: card.slice(2), type: "passage" } });
const dot = (a, b) => a.reduce((s, x, i) => s + x * b[i], 0);
const scores = q.json.result.vectors.map((qv) => p.json.result.vectors.map((pv) => Math.round(dot(qv, pv) * 100 * 1e4) / 1e4));
log(`scores x100 ${JSON.stringify(scores)}; the card's code gives [[92.7281,75.9625],[74.3805,90.609]]`);
log(`  record ${JSON.stringify(q.json.record)}`);

title("3. A person waits during library-wide work, and a small new import goes before the rest of the library");
unwatch = watchQueue("priority");
const libraryJobs = [];
for (let i = 0; i < 30; i++) {
  const texts = take(32);
  textsSent += texts.length;
  libraryJobs.push((await post("/v1/jobs", { app: "ledger", function: "ledger.merchant-embeddings", batchKey: "ledger-library", input: { texts, type: "passage" } })).json.job.id);
}
log(`queued ${libraryJobs.length} ledger jobs of 32 paragraphs (batch key ledger-library)`);
await new Promise((r) => setTimeout(r, 1500));
const importTexts = take(8);
textsSent += importTexts.length;
const importJob = (await post("/v1/jobs", { app: "notes", function: "notes.index", batchKey: "notes-import-2", input: { texts: importTexts, type: "passage" } })).json.job.id;
log(`queued notes job ${importJob} (8 paragraphs, batch key notes-import-2)`);
const searchStart = Date.now();
const search = await post("/v1/run", { app: "notes", function: "notes.search", lane: "interactive", input: { texts: ["Which ball did Mr. Darcy refuse to dance at?"], type: "query" } });
count(search, [1]);
log(`interactive search answered in ${Date.now() - searchStart} ms: ${short(search.json.record)}`);
const allJobs = [...libraryJobs, importJob];
while ((await get("/v1/jobs?state=waiting")).json.items.length + (await get("/v1/jobs?state=running")).json.items.length > 0) await new Promise((r) => setTimeout(r, 200));
await unwatch();
const finished = [];
for (const id of allJobs) {
  const job = (await get(`/v1/jobs/${id}`)).json.job;
  vectorsBack += job.result?.vectors?.length ?? 0;
  finished.push(job);
}
finished.sort((a, b) => a.finishedAt.localeCompare(b.finishedAt));
const order = finished.map((j) => (j.app === "notes" ? "NOTES" : "l")).join("");
log(`finish order (l = ledger library job, NOTES = the small import): ${order}`);
const importPosition = finished.findIndex((j) => j.id === importJob);
log(`the import finished as job ${importPosition + 1} of ${finished.length}; ${finished.length - importPosition - 1} library jobs finished after it`);
status = (await get("/v1/status")).json;
log("scheduler device stats", JSON.stringify(deviceStatus()));
log("interactive latency", JSON.stringify(status.scheduler.interactive));

title("4. The URL route: the backend's limit and the slot kept for a person");
unwatch = watchQueue("url");
const urlCalls = [];
for (let i = 0; i < 4; i++) {
  const texts = take(4);
  urlCalls.push(post("/v1/run", { app: "notes", function: "notes.related", input: { texts, type: "passage" } }).then((r) => (count(r, texts), r)));
}
await new Promise((r) => setTimeout(r, 300));
const chatHeaders = { "Minnex-App": "notes", "Minnex-Function": "notes.answers" };
const chatStart = Date.now();
const chat = await post("/v1/chat/completions", { model: "default", messages: [{ role: "user", content: "Is the import done?" }] }, chatHeaders);
log(`interactive chat beside the background calls: ${chat.status} in ${Date.now() - chatStart} ms: ${JSON.stringify(chat.json.choices?.[0]?.message)} ${short(chat.json.minnex)}`);
const urlResults = await Promise.all(urlCalls);
await unwatch();
for (const r of urlResults) log(`  run ${r.status} vectors=${r.json.result?.vectors?.length} ${short(r.json.record)} backend=${r.json.record?.backend?.id} fingerprint=${r.json.record?.models?.[0]?.fingerprint?.slice(0, 16)}...`);

title("5. The OpenAI-compatible endpoints");
const models = await get("/v1/models", { "Minnex-App": "notes" });
log("GET /v1/models", JSON.stringify(models.json.data.map((m) => [m.id, m.owned_by, m.minnex.engine, m.minnex.capabilities])));
const stream = await post("/v1/chat/completions", { model: "default", stream: true, messages: [{ role: "user", content: [{ type: "text", text: "What is in this photo?" }, { type: "image_url", image_url: { url: "data:image/png;base64,iVBORw0KGgo=" } }] }] }, chatHeaders);
const events = stream.text.split("\n\n").filter(Boolean);
log(`stream ${stream.status} ${stream.headers["content-type"]}: ${events.length} events; text "${events.filter((e) => e !== "data: [DONE]").map((e) => JSON.parse(e.slice(6)).choices?.[0]?.delta?.content ?? "").join("")}"`);
log(`  last chunk minnex: ${JSON.stringify(JSON.parse(events[events.length - 2].slice(6)).minnex)}`);
log(`  final event: ${events[events.length - 1]}`);
const embeddings = await post("/v1/embeddings", { model: "default", input: ["a coffee shop in Oslo"], input_type: "query" }, { "Minnex-App": "notes", "Minnex-Function": "notes.search" });
log(`POST /v1/embeddings (native) ${embeddings.status} dims=${embeddings.json.data?.[0]?.embedding?.length} model=${embeddings.json.model} minnex.engine=${embeddings.json.minnex?.engine}`);
const speech = await request("POST", "/v1/audio/speech", { model: "default", input: "The import is done.", voice: "test-voice" }, { "Minnex-App": "notes", "Minnex-Function": "notes.speak" }, true);
const wavPath = path.join(outDir, "speech.wav");
fs.writeFileSync(wavPath, speech.buffer);
const resultHeader = JSON.parse(Buffer.from(speech.headers["minnex-result"].replace(/-/g, "+").replace(/_/g, "/"), "base64").toString("utf8"));
log(`POST /v1/audio/speech ${speech.status} ${speech.headers["content-type"]} ${speech.buffer.length} bytes (${speech.buffer.subarray(0, 4).toString()}...${speech.buffer.subarray(8, 12).toString()}) -> ${wavPath}; Minnex-Result ${short(resultHeader)}`);
const boundary = "----minnexproof";
const form = Buffer.concat([
  Buffer.from(`--${boundary}\r\nContent-Disposition: form-data; name="model"\r\n\r\ndefault\r\n--${boundary}\r\nContent-Disposition: form-data; name="file"; filename="speech.wav"\r\nContent-Type: audio/wav\r\n\r\n`),
  speech.buffer,
  Buffer.from(`\r\n--${boundary}--\r\n`),
]);
const heard = await request("POST", "/v1/audio/transcriptions", form, { "Minnex-App": "notes", "Minnex-Function": "notes.listen", "Content-Type": `multipart/form-data; boundary=${boundary}` });
log(`POST /v1/audio/transcriptions ${heard.status} text=${JSON.stringify(heard.json.text)} minnex.route=${heard.json.minnex?.route}`);
log(`GET /v1/audio/voices ${JSON.stringify((await get("/v1/audio/voices", { "Minnex-App": "notes", "Minnex-Function": "notes.speak" })).json)}`);
const mismatch = await post("/v1/audio/speech", { model: "another-model", input: "x" }, { "Minnex-App": "notes", "Minnex-Function": "notes.speak" });
log(`speech with another model ${mismatch.status} ${JSON.stringify(mismatch.json)}`);

title("6. The backend goes down and comes back");
await stopServer();
log("test server stopped");
const downTexts = take(4);
textsSent += downTexts.length;
const downJob = (await post("/v1/jobs", { app: "notes", function: "notes.related", input: { texts: downTexts, type: "passage" } })).json.job.id;
log(`queued background job ${downJob} on the URL route`);
const timeline = [];
const sse = new Promise((resolve) => {
  const req = http.request({ socketPath, method: "GET", path: `/v1/jobs/${downJob}/events`, headers: { Host: "localhost" } }, (res) => {
    let buffer = "";
    res.on("data", (chunk) => {
      buffer += chunk;
      let index;
      while ((index = buffer.indexOf("\n\n")) >= 0) {
        const event = buffer.slice(0, index);
        buffer = buffer.slice(index + 2);
        const data = JSON.parse(event.split("\n").find((l) => l.startsWith("data: ")).slice(6)).job;
        const line = `[job events] ${data.state}${data.wait ? ` ${data.wait.reason}${data.wait.retryAt ? ` retryAt=${data.wait.retryAt}` : ""}: ${data.wait.detail}` : ""}${data.record ? ` ${short(data.record)}` : ""}`;
        timeline.push(line);
        log(`  ${line}`);
      }
    });
    res.on("end", resolve);
  });
  req.end();
});
await new Promise((r) => setTimeout(r, 1500));
const backendsDown = (await get("/v1/backends")).json.items.find((b) => b.id === backendId);
log(`GET /v1/backends: state=${backendsDown.state} downSince=${backendsDown.downSince} retryAt=${backendsDown.retryAt}`);
const chatDown = await post("/v1/chat/completions", { model: "default", messages: [{ role: "user", content: "Hello?" }] }, chatHeaders);
log(`interactive chat while down: ${chatDown.status} ${JSON.stringify(chatDown.json)}`);
const runDownStart = Date.now();
const runDown = await post("/v1/run", { app: "notes", function: "notes.related", deadlineMs: 3000, input: { texts: ["one"], type: "passage" } });
log(`run with deadlineMs 3000 while down: ${runDown.status} after ${Date.now() - runDownStart} ms ${JSON.stringify(runDown.json)}`);
await new Promise((r) => setTimeout(r, 6000));
log("test server starts again");
await startServer();
await sse;
const downResult = (await get(`/v1/jobs/${downJob}`)).json.job;
vectorsBack += downResult.result?.vectors?.length ?? 0;
log(`job ${downJob} ${downResult.state}, vectors=${downResult.result?.vectors?.length}, queued ${Math.round((Date.parse(downResult.startedAt) - Date.parse(downResult.createdAt)) / 1000)} s`);
log(`GET /v1/backends: state=${(await get("/v1/backends")).json.items.find((b) => b.id === backendId).state}`);

title("7. Removing the backend");
const inUse = await del(`/v1/backends/${backendId}`);
log(`DELETE while routed ${inUse.status} ${JSON.stringify(inUse.json)}`);
await put("/v1/routes", { default: { kind: "auto" }, functions: {} });
log(`DELETE after the routes change ${(await del(`/v1/backends/${backendId}`)).status}`);
log("Windows Credential Manager entries of minnex-node:", JSON.stringify(credentials()));
await stopServer();

title("8. Real model servers: Ollama on this computer (embeddings through /v1/run and /v1/embeddings), a llmsnap proxy (list only, with --llmsnap-url)");
const discovered = (await post("/v1/backends/discover")).json.items;
const ollamaUrl = discovered.find((d) => d.url.includes(":11434/"))?.url;
if (ollamaUrl) {
  const ollama = (await post("/v1/backends", { url: ollamaUrl, type: "openai", label: "Ollama" })).json;
  log(`Ollama backend ${ollama.id} local=${ollama.local} state=${ollama.state}; embedding models: ${ollama.models.filter((m) => m.capabilities.includes("embed.text")).map((m) => m.id).join(", ")}`);
  await put("/v1/routes", { default: { kind: "auto" }, functions: { "notes.related": { kind: "url", backend: ollama.id, model: "nomic-embed-text:v1.5" } } });
  const texts = take(2);
  const real = await post("/v1/run", { app: "notes", function: "notes.related", lane: "interactive", input: { texts, type: "passage" } });
  count(real, texts);
  log(`run via Ollama ${real.status} vectors=${real.json.result?.vectors?.length} dims=${real.json.result?.dims} norm=${Math.sqrt(real.json.result.vectors[0].reduce((s, x) => s + x * x, 0)).toFixed(4)} ${short(real.json.record)} model=${real.json.record?.models?.[0]?.id}`);
  // The OpenAI embeddings endpoint on the same url route.
  const facadeTexts = take(2);
  const facade = await post("/v1/embeddings", { model: "default", input: facadeTexts }, { "Minnex-App": "notes", "Minnex-Function": "notes.related", "Minnex-Lane": "interactive" });
  textsSent += facadeTexts.length;
  vectorsBack += facade.json?.data?.length ?? 0;
  log(`POST /v1/embeddings via Ollama ${facade.status} vectors=${facade.json?.data?.length} dims=${facade.json?.data?.[0]?.embedding?.length} model=${facade.json?.model} ${short(facade.json?.minnex)}`);
  await put("/v1/routes", { default: { kind: "auto" }, functions: {} });

  const image = flag("image");
  if (image) {
    title("9. Real chats through Ollama under the auto route: plain, streamed, and with an image");
    const chatModel = flag("chat-model", "default");
    const fingerprint = (await get("/v1/functions")).json.items.find((f) => f.id === "notes.answers")?.models?.[0];
    log(`notes.answers under auto: ${JSON.stringify(fingerprint)}`);
    const headers = { "Minnex-App": "notes", "Minnex-Function": "notes.answers", "Minnex-Lane": "interactive" };
    let started = Date.now();
    const plain = await post("/v1/chat/completions", { model: chatModel, max_tokens: 400, messages: [{ role: "user", content: "In one short sentence: who wrote Pride and Prejudice?" }] }, headers);
    log(`plain chat ${plain.status} in ${Date.now() - started} ms: ${JSON.stringify(plain.json?.choices?.[0]?.message?.content ?? plain.text)}`);
    log(`  record: ${short(plain.json?.minnex)} backend=${plain.json?.minnex?.backend?.id} model=${plain.json?.minnex?.models?.[0]?.id} fingerprint=${plain.json?.minnex?.models?.[0]?.fingerprint}`);

    started = Date.now();
    const streamed = await post("/v1/chat/completions", { model: chatModel, stream: true, max_tokens: 400, messages: [{ role: "user", content: "Count from one to five in words, separated by commas." }] }, headers);
    const events = streamed.text.split("\n\n").filter(Boolean);
    const chunks = events.filter((e) => e.startsWith("data: {")).map((e) => JSON.parse(e.slice(6)));
    const said = chunks.map((c) => c.choices?.[0]?.delta?.content ?? "").join("");
    log(`streamed chat ${streamed.status} ${streamed.headers["content-type"]} in ${Date.now() - started} ms: ${events.length} events, text ${JSON.stringify(said)}`);
    log(`  last event: ${events[events.length - 1]}; minnex only in the last chunk: ${chunks.slice(0, -1).every((c) => !c.minnex) && !!chunks[chunks.length - 1]?.minnex}`);
    log(`  record: ${short(chunks[chunks.length - 1]?.minnex)} model=${chunks[chunks.length - 1]?.minnex?.models?.[0]?.id}`);

    const png = fs.readFileSync(image);
    started = Date.now();
    const vision = await post("/v1/chat/completions", { model: chatModel, max_tokens: 600, stream: true, messages: [{ role: "user", content: [
      { type: "text", text: "Describe the shapes, their colours, and any text in this image, in one or two sentences." },
      { type: "image_url", image_url: { url: `data:image/png;base64,${png.toString("base64")}` } },
    ] }] }, headers);
    const visionChunks = vision.text.split("\n\n").filter((e) => e.startsWith("data: {")).map((e) => JSON.parse(e.slice(6)));
    log(`vision chat (streamed, ${path.basename(image)}, ${png.length} bytes) ${vision.status} in ${Date.now() - started} ms: ${JSON.stringify(visionChunks.map((c) => c.choices?.[0]?.delta?.content ?? "").join(""))}`);
    log(`  record: ${short(visionChunks[visionChunks.length - 1]?.minnex)} model=${visionChunks[visionChunks.length - 1]?.minnex?.models?.[0]?.id}`);
  }
  if (process.argv.includes("--keep-ollama")) log(`Ollama backend ${ollama.id} stays for the restart check`);
  else log(`DELETE Ollama backend ${(await del(`/v1/backends/${ollama.id}`)).status}`);
}
const llmsnapUrl = flag("llmsnap-url");
if (llmsnapUrl) {
  const llmsnap = (await post("/v1/backends", { url: llmsnapUrl, type: "openai", label: "llmsnap" })).json;
  log(`llmsnap backend local=${llmsnap.local} state=${llmsnap.state} models=${llmsnap.models.length}: ${llmsnap.models.slice(0, 8).map((m) => `${m.id}[${m.capabilities}]`).join(" ")}${llmsnap.models.length > 8 ? " ..." : ""}`);
  log(`DELETE llmsnap backend ${(await del(`/v1/backends/${llmsnap.id}`)).status}`);
} else log("No --llmsnap-url: the llmsnap listing is skipped.");

title("Accounting and the scheduler's measurements");
log(`texts sent ${textsSent}, vectors returned ${vectorsBack} (the run with the deadline sent 1 text and failed on purpose; the card check is apart: 4 texts, 4 vectors)`);
status = (await get("/v1/status")).json;
log("GET /v1/status lanes", JSON.stringify(status.lanes));
log("GET /v1/status scheduler", JSON.stringify(status.scheduler, null, 1));
fs.writeFileSync(path.join(outDir, "status.json"), JSON.stringify(status, null, 2));
agent.destroy();
