// Proof run of the live relay against a running Node build (W2.4): an app on the pipe of Node, a realtime server on
// loopback that follows the OpenAI Realtime events, audio both ways with the time that the relay adds, and background
// work that waits behind the session.
//
// Needs: a Node started with MINNEX_HOME, MINNEX_APPS_DIR and MINNEX_PACKS_DIR in scratch folders.
//   node realtime-proof.mjs
import crypto from "node:crypto";
import http from "node:http";
import fs from "node:fs";
import path from "node:path";
import { Frames } from "./frames.mjs";

if (!process.env.MINNEX_APPS_DIR) {
  console.error("Set MINNEX_APPS_DIR.");
  process.exit(2);
}
const socketPath = JSON.parse(fs.readFileSync(path.join(process.env.MINNEX_APPS_DIR, "node.json"), "utf8")).running.socket;

let failures = 0;
function check(ok, text) {
  console.log(`${ok ? "ok  " : "FAIL"} ${text}`);
  if (!ok) failures++;
}

function call(method, target, value, extra = {}) {
  const body = value ? Buffer.from(JSON.stringify(value)) : null;
  return new Promise((resolve, reject) => {
    const req = http.request({ socketPath, method, path: target, headers: { Host: "localhost", ...extra, ...(body ? { "Content-Type": "application/json", "Content-Length": body.length } : {}) } }, (res) => {
      const chunks = [];
      res.on("data", (c) => chunks.push(c));
      res.on("end", () => {
        const text = Buffer.concat(chunks).toString();
        resolve({ status: res.statusCode, text, json: text.startsWith("{") ? JSON.parse(text) : null });
      });
    });
    req.on("error", reject);
    if (body) req.write(body);
    req.end();
  });
}

// The realtime server: session.created, then for each response.create the events of a spoken answer.
const server = { events: [], authorization: null, query: null, closed: 0, embeddings: 0 };
const backend = http.createServer((req, res) => {
  if (req.url === "/v1/models") {
    res.setHeader("Content-Type", "application/json");
    return res.end(JSON.stringify({ object: "list", data: [{ id: "proof-realtime", object: "model" }, { id: "proof-embed", object: "model" }] }));
  }
  if (req.url === "/v1/embeddings") {
    server.embeddings++;
    res.setHeader("Content-Type", "application/json");
    return res.end(JSON.stringify({ object: "list", model: "proof-embed", data: [{ object: "embedding", index: 0, embedding: [1, 0] }] }));
  }
  res.statusCode = 404;
  res.end();
});
backend.on("upgrade", (req, socket, head) => {
  server.authorization = req.headers.authorization ?? null;
  server.query = new URL(req.url, "http://x").search;
  const accept = crypto.createHash("sha1").update(`${req.headers["sec-websocket-key"]}258EAFA5-E914-47DA-95CA-C5AB0DC85B11`).digest("base64");
  socket.write(`HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: ${accept}\r\n\r\n`);
  const ws = new Frames(socket, head, false);
  ws.onClose = () => server.closed++;
  ws.send({ type: "session.created", session: { model: "proof-realtime" } });
  ws.onMessage = (event) => {
    server.events.push(event.type);
    if (event.type === "session.update") ws.send({ type: "session.updated", session: event.session });
    if (event.type === "input_audio_buffer.append") ws.send({ type: "input_audio_buffer.speech_started", sent: event.sent });
    if (event.type === "response.create") {
      ws.send({ type: "response.created", response: { id: "r1" } });
      for (let i = 0; i < 20; i++) ws.send({ type: "response.output_audio.delta", response_id: "r1", delta: Buffer.alloc(4800).toString("base64") });
      ws.send({ type: "response.output_audio_transcript.delta", response_id: "r1", delta: "Hello" });
      ws.send({ type: "response.done", response: { id: "r1", status: "completed" } });
    }
  };
});
await new Promise((resolve) => backend.listen(0, "127.0.0.1", resolve));
const url = `http://127.0.0.1:${backend.address().port}/v1`;

function open(target) {
  const key = crypto.randomBytes(16).toString("base64");
  return new Promise((resolve, reject) => {
    const req = http.request({ socketPath, path: target, headers: { Host: "localhost", Connection: "Upgrade", Upgrade: "websocket", "Sec-WebSocket-Key": key, "Sec-WebSocket-Version": "13" } });
    req.on("upgrade", (_, socket, head) => resolve(new Frames(socket, head, true)));
    req.on("response", (res) => reject(new Error(`The upgrade was refused: ${res.statusCode}`)));
    req.on("error", reject);
    req.end();
  });
}

function nextEvent(ws, type) {
  return new Promise((resolve) => {
    ws.onMessage = (event) => {
      if (event.type === type) resolve(event);
    };
  });
}

const percentile = (values, p) => [...values].sort((a, b) => a - b)[Math.min(values.length - 1, Math.floor(values.length * p))];

await call("POST", "/v1/apps/register", {
  app: "proof", version: "1.0.0",
  functions: [
    { name: "live-voice", capabilities: ["realtime"], lane: "live", runsIn: "node", required: false, packs: [] },
    { name: "index", capabilities: ["embed.text"], lane: "background", runsIn: "node", required: false, packs: [] },
  ],
});

// The routes of an earlier run stay in the settings of Node.
await call("PUT", "/v1/routes", { default: { kind: "auto" }, functions: {} });
const refused = await call("POST", "/v1/sessions/prepare", { app: "proof", function: "proof.live-voice", modalities: ["audio"] });
check(refused.status === 503, `without a route: ${refused.status} ${refused.json?.error?.hint ?? ""}`);

const added = await call("POST", "/v1/backends", { url, type: "openai", label: "Proof server", apiKey: "proof-key" });
const routed = await call("PUT", "/v1/routes", {
  default: { kind: "auto" },
  functions: {
    "proof.live-voice": { kind: "url", backend: added.json.id, model: "proof-realtime" },
    "proof.index": { kind: "url", backend: added.json.id, model: "proof-embed" },
  },
});
check(routed.status === 200, `the routes: ${routed.status}`);
const capability = (await call("GET", "/v1/capabilities")).json.items.find((c) => c.name === "realtime");
check(capability.state === "ready", `realtime is ${capability.state} with ${capability.models?.map((m) => m.id).join(", ")}`);

const prepared = await call("POST", "/v1/sessions/prepare", { app: "proof", function: "proof.live-voice", modalities: ["audio"], instructions: "Be brief.", voice: "marin" });
check(prepared.status === 201 && prepared.json.session.pipeline === "relay", `prepared: ${JSON.stringify(prepared.json?.session)}`);

const created = (async () => {
  const ws = await open(prepared.json.session.url);
  const first = nextEvent(ws, "session.created");
  return { ws, first };
})();
const { ws, first } = await created;
await first;
check(server.authorization === "Bearer proof-key", "the key of the backend reaches it");
check(server.query === "?model=proof-realtime", `the model of the route: ${server.query}`);

const updated = await nextEvent(ws, "session.updated");
check(updated.session.instructions === "Be brief." && updated.session.audio.output.voice === "marin", "the prepared instructions and voice go first");

// 100 ms of audio at 24 kHz, 16-bit, in base64, as an app sends it: the time there and back through Node.
const chunk = Buffer.alloc(4800).toString("base64");
const times = [];
for (let i = 0; i < 300; i++) {
  const started = performance.now();
  const back = nextEvent(ws, "input_audio_buffer.speech_started");
  ws.send({ type: "input_audio_buffer.append", audio: chunk, sent: i });
  await back;
  times.push(performance.now() - started);
}
console.log(`300 audio events there and back: median ${percentile(times, 0.5).toFixed(2)} ms, 99% ${percentile(times, 0.99).toFixed(2)} ms`);
check(percentile(times, 0.99) < 50, "under 50 ms for 99% of the events");

let audio = 0;
const done = new Promise((resolve) => {
  ws.onMessage = (event) => {
    if (event.type === "response.output_audio.delta") audio += Buffer.from(event.delta, "base64").length;
    if (event.type === "response.done") resolve(event);
  };
});
ws.send({ type: "response.create" });
await done;
check(audio === 20 * 4800, `the answer's audio arrived whole: ${audio} bytes`);

const status = (await call("GET", "/v1/status")).json;
check(status.sessions === 1, `status counts the session: ${status.sessions}`);

const index = call("POST", "/v1/embeddings", { model: "default", input: ["a text"] }, { "Minnex-App": "proof", "Minnex-Function": "proof.index" });
let waiting;
for (let i = 0; i < 50 && waiting?.wait?.reason !== "live-session"; i++) {
  await new Promise((resolve) => setTimeout(resolve, 50));
  waiting = (await call("GET", "/v1/queue")).json.items.find((item) => item.function === "proof.index");
}
check(waiting?.wait?.reason === "live-session", `background work waits: ${waiting?.wait?.detail}`);
check(server.embeddings === 0, "it has not reached the backend");
const queued = (await call("GET", "/v1/queue")).json.items.find((item) => item.type === "session");
check(queued?.lane === "live", `the queue lists the session: ${queued?.id}`);

const closed = new Promise((resolve) => {
  ws.onClose = resolve;
});
ws.close();
await closed;
const answered = await index;
check(answered.status === 200 && server.embeddings === 1, `after the session it runs: ${answered.status}`);
for (let i = 0; i < 50 && server.closed === 0; i++) await new Promise((resolve) => setTimeout(resolve, 20));
check(server.closed === 1, "the backend's socket closes");
check((await call("GET", "/v1/status")).json.sessions === 0, "status shows no session");

const again = await open(prepared.json.session.url).catch((e) => e);
check(again instanceof Error && again.message.includes("404"), `a session opens once: ${again.message}`);

await call("PUT", "/v1/routes", { default: { kind: "auto" }, functions: {} });
await call("DELETE", `/v1/backends/${added.json.id}`);
backend.close();
console.log(failures === 0 ? "\nAll checks passed." : `\n${failures} checks failed.`);
process.exit(failures === 0 ? 0 : 1);
