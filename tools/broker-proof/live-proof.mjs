// Proof run of Node's own live pipeline against a running Node build (W2.5): public speech goes in as an app sends it,
// Whisper reads the turn, a chat backend answers, and Kokoro speaks. It measures the time to the first sound, stops an
// answer by speaking at the real pace of a microphone, and sends a camera frame to vision chat.
//
// Needs: a Node started with MINNEX_HOME, MINNEX_APPS_DIR and MINNEX_PACKS_DIR in scratch folders, the packs of speech
// installed in that store, a chat server that takes images, and a WAV file of 16-bit mono with its reference text.
//   node live-proof.mjs --wavs <folder> --references <json of { "name.wav": "reference text" }> --chat-url <url> --chat-model <id> [--out <folder>]
import crypto from "node:crypto";
import http from "node:http";
import fs from "node:fs";
import path from "node:path";
import zlib from "node:zlib";
import { Frames } from "./frames.mjs";

const flag = (name) => {
  const i = process.argv.indexOf(`--${name}`);
  return i > 0 ? process.argv[i + 1] : undefined;
};
const [wavs, referencesFile, chatUrl, chatModel, out] = [flag("wavs"), flag("references"), flag("chat-url"), flag("chat-model"), flag("out")];
if (!wavs || !referencesFile || !chatUrl || !chatModel || !process.env.MINNEX_APPS_DIR) {
  console.error("Set MINNEX_APPS_DIR and give --wavs, --references, --chat-url and --chat-model.");
  process.exit(2);
}
const socketPath = JSON.parse(fs.readFileSync(path.join(process.env.MINNEX_APPS_DIR, "node.json"), "utf8")).running.socket;

let failures = 0;
function check(ok, text) {
  console.log(`${ok ? "ok  " : "FAIL"} ${text}`);
  if (!ok) failures++;
}

function call(method, target, value) {
  const body = value ? Buffer.from(JSON.stringify(value)) : null;
  return new Promise((resolve, reject) => {
    const req = http.request({ socketPath, method, path: target, headers: { Host: "localhost", ...(body ? { "Content-Type": "application/json", "Content-Length": body.length } : {}) } }, (res) => {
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

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

function words(text) {
  return text.toLowerCase().replace(/[^\p{L}\p{N}' ]/gu, " ").split(/\s+/).filter(Boolean);
}

/** Word errors over reference words. */
function wordErrorRate(reference, heard) {
  const a = words(reference);
  const b = words(heard);
  let row = [0, ...b.map((_, i) => i + 1)];
  for (let i = 1; i <= a.length; i++) {
    const next = [i];
    for (let j = 1; j <= b.length; j++) next[j] = Math.min(row[j] + 1, next[j - 1] + 1, row[j - 1] + (a[i - 1] === b[j - 1] ? 0 : 1));
    row = next;
  }
  return row[b.length] / Math.max(1, a.length);
}

/** The samples of a 16-bit mono WAV file at 24 kHz, as 16-bit PCM. */
function pcm24k(file) {
  const rate = file.readUInt32LE(24);
  let at = 12;
  while (file.toString("latin1", at, at + 4) !== "data") at += 8 + file.readUInt32LE(at + 4);
  const data = file.subarray(at + 8, Math.min(file.length, at + 8 + file.readUInt32LE(at + 4)));
  const count = Math.floor((data.length / 2) * (24000 / rate));
  const result = Buffer.alloc(count * 2);
  for (let i = 0; i < count; i++) {
    const position = (i * rate) / 24000;
    const low = Math.floor(position);
    const high = Math.min(low + 1, data.length / 2 - 1);
    const part = position - low;
    result.writeInt16LE(Math.round(data.readInt16LE(low * 2) * (1 - part) + data.readInt16LE(high * 2) * part), i * 2);
  }
  return result;
}

const loudness = (pcm) => {
  let most = 0;
  for (let i = 0; i + 1 < pcm.length; i += 2) most = Math.max(most, Math.abs(pcm.readInt16LE(i)));
  return most / 32768;
};

/** A solid colour as a PNG in a data URL: a camera frame that anyone can make again. */
function framePng(red, green, blue) {
  const size = 96;
  const row = Buffer.alloc(1 + size * 3);
  for (let x = 0; x < size; x++) row.set([red, green, blue], 1 + x * 3);
  const crcTable = Array.from({ length: 256 }, (_, n) => {
    let c = n;
    for (let k = 0; k < 8; k++) c = c & 1 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
    return c >>> 0;
  });
  const crc = (bytes) => {
    let c = 0xffffffff;
    for (const b of bytes) c = crcTable[(c ^ b) & 255] ^ (c >>> 8);
    return (c ^ 0xffffffff) >>> 0;
  };
  const chunk = (type, data) => {
    const body = Buffer.concat([Buffer.from(type, "latin1"), data]);
    const length = Buffer.alloc(4);
    length.writeUInt32BE(data.length);
    const sum = Buffer.alloc(4);
    sum.writeUInt32BE(crc(body));
    return Buffer.concat([length, body, sum]);
  };
  const header = Buffer.alloc(13);
  header.writeUInt32BE(size, 0);
  header.writeUInt32BE(size, 4);
  header.set([8, 2, 0, 0, 0], 8);
  const png = Buffer.concat([Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]), chunk("IHDR", header), chunk("IDAT", zlib.deflateSync(Buffer.concat(Array(size).fill(row)))), chunk("IEND", Buffer.alloc(0))]);
  return `data:image/png;base64,${png.toString("base64")}`;
}

await call("POST", "/v1/apps/register", {
  app: "proof", version: "1.0.0",
  functions: [
    { name: "live-voice", capabilities: ["realtime"], lane: "live", runsIn: "node", required: false, packs: ["whisper-large-v3-turbo", "silero-vad", "kokoro-82m"] },
    { name: "chat", capabilities: ["chat", "vision"], lane: "interactive", runsIn: "node", required: false, packs: [] },
  ],
});
await call("PUT", "/v1/routes", { default: { kind: "auto" }, functions: {} });
const added = await call("POST", "/v1/backends", { url: chatUrl, type: "openai", label: "Proof chat" });
// The backend of an earlier run stays in the settings of Node.
const backendId = added.json?.id ?? (await call("GET", "/v1/backends")).json.items.find((b) => b.url === chatUrl.replace(/\/$/, ""))?.id;
const routed = await call("PUT", "/v1/routes", { default: { kind: "auto" }, functions: { "proof.chat": { kind: "url", backend: backendId, model: chatModel } } });
check(routed.status === 200, `the chat route: ${routed.status}`);
const capability = (await call("GET", "/v1/capabilities")).json.items.find((c) => c.name === "realtime");
check(capability.state === "ready" && capability.engine === "onnx", `realtime is ${capability.state} on ${capability.engine}`);

const prepared = await call("POST", "/v1/sessions/prepare", { app: "proof", function: "proof.live-voice", modalities: ["audio", "image"], instructions: "Answer in one short sentence, in plain words." });
check(prepared.status === 201 && prepared.json.session.pipeline === "node", `prepared: ${prepared.text.slice(0, 200)}`);

const ws = await open(prepared.json.session.url);
const log = [];
const waiters = [];
ws.onMessage = (event) => {
  event.at = performance.now();
  log.push(event);
  for (const waiter of [...waiters]) {
    if (event.type === waiter.type) {
      waiters.splice(waiters.indexOf(waiter), 1);
      waiter.resolve(event);
    }
  }
  if (event.type === "error") console.log(`     error: ${event.error.code}: ${event.error.message}`);
};
const next = (type, ms = 240_000) => {
  const found = log.find((event) => event.type === type && !event.seen);
  if (found) {
    found.seen = true;
    return Promise.resolve(found);
  }
  return Promise.race([
    new Promise((resolve) => waiters.push({ type, resolve: (event) => { event.seen = true; resolve(event); } })),
    sleep(ms).then(() => { throw new Error(`No ${type} after ${ms} ms.`); }),
  ]);
};
const append = (pcm) => ws.send({ type: "input_audio_buffer.append", audio: pcm.toString("base64") });

await next("session.created");
// The session loads its models when it opens; a person takes this long to start speaking.
await sleep(5000);
console.log("\n##### A turn of public speech");
const [name, reference] = Object.entries(JSON.parse(fs.readFileSync(referencesFile, "utf8")))[0];
const speech = pcm24k(fs.readFileSync(path.join(wavs, name)));
// As fast as a file goes: the turn finder counts the sound, not the clock.
for (let at = 0; at < speech.length; at += 4800) append(speech.subarray(at, at + 4800));
for (let i = 0; i < 12; i++) append(Buffer.alloc(4800));
await next("input_audio_buffer.speech_started");
const stopped = await next("input_audio_buffer.speech_stopped");
const heard = await next("conversation.item.input_audio_transcription.completed");
const rate = wordErrorRate(reference, heard.transcript);
console.log(`Whisper heard (${(heard.at - stopped.at).toFixed(0)} ms): ${heard.transcript}`);
check(rate < 0.1, `word error rate ${(100 * rate).toFixed(1)}%`);
const firstAudio = await next("response.output_audio.delta");
const done = await next("response.done");
check(done.response.status === "completed", `the answer: ${done.response.status}`);
const firstText = log.find((event) => event.type === "response.output_audio_transcript.delta");
const answer = log.filter((event) => event.type === "response.output_audio_transcript.delta").map((event) => event.delta).join("");
const pcm = Buffer.concat(log.filter((event) => event.type === "response.output_audio.delta").map((event) => Buffer.from(event.delta, "base64")));
console.log(`Answer: ${answer}`);
console.log(`end of turn to words ${(heard.at - stopped.at).toFixed(0)} ms; words to first text ${(firstText.at - heard.at).toFixed(0)} ms; first text to first sound ${(firstAudio.at - firstText.at).toFixed(0)} ms; ${(pcm.length / 48000).toFixed(1)} s of sound`);
check(pcm.length > 24000, "the answer has sound");
if (out) fs.writeFileSync(path.join(out, "live-answer.pcm"), pcm);

console.log("\n##### Warm: a typed question, first text to first sound");
ws.send({ type: "conversation.item.create", item: { type: "message", role: "user", content: [{ type: "input_text", text: "Say a friendly greeting." }] } });
ws.send({ type: "response.create" });
const secondStart = log.length;
await next("response.done");
const second = log.slice(secondStart);
const secondText = second.find((event) => event.type === "response.output_audio_transcript.delta");
const secondSound = second.find((event) => event.type === "response.output_audio.delta");
const warm = secondSound.at - secondText.at;
check(warm < 1500, `first text to first sound ${warm.toFixed(0)} ms`);

console.log("\n##### Barge-in at the pace of a microphone");
ws.send({ type: "conversation.item.create", item: { type: "message", role: "user", content: [{ type: "input_text", text: "Tell a long story about a lighthouse keeper, in at least ten sentences." }] } });
ws.send({ type: "response.create" });
await next("response.output_audio.delta");
const before = log.length;
let firstVoice = null;
let started = null;
for (let at = 0; at < speech.length && !started; at += 2400) {
  const chunk = speech.subarray(at, at + 2400);
  if (firstVoice === null && loudness(chunk) > 0.05) firstVoice = performance.now();
  append(chunk);
  await sleep(50);
  started = log.slice(before).find((event) => event.type === "input_audio_buffer.speech_started");
}
const cancelled = await next("response.done");
check(cancelled.response.status === "cancelled", `the answer: ${cancelled.response.status}`);
check(started.at - firstVoice < 200, `voice to speech_started ${(started.at - firstVoice).toFixed(0)} ms`);
check(cancelled.at - started.at < 200, `speech_started to the end of the answer ${(cancelled.at - started.at).toFixed(0)} ms`);
const after = log.filter((event) => event.type === "response.output_audio.delta" && event.at > started.at).length;
check(after <= 1, `sound events after speech_started: ${after}`);

ws.send({ type: "input_audio_buffer.clear" });
await sleep(200);

console.log("\n##### A camera frame");
ws.send({ type: "session.update", session: { audio: { input: { turn_detection: null } } } });
ws.send({ type: "conversation.item.create", item: { type: "message", role: "user", content: [{ type: "input_text", text: "What colour fills this picture? Say one word." }, { type: "input_image", image_url: framePng(220, 20, 20) }] } });
ws.send({ type: "response.create" });
const start = log.length;
await next("response.done");
const seen = log.slice(start).filter((event) => event.type === "response.output_audio_transcript.delta").map((event) => event.delta).join("");
check(/red/i.test(seen), `the chat sees the frame: ${seen}`);

const status = (await call("GET", "/v1/status")).json;
check(status.sessions === 1 && status.lanes.live.running >= 1, `status: ${status.sessions} session in the live lane`);
const closed = new Promise((resolve) => {
  ws.onClose = resolve;
});
ws.close();
await closed;
await sleep(300);
check((await call("GET", "/v1/status")).json.sessions === 0, "status shows no session");

await call("PUT", "/v1/routes", { default: { kind: "auto" }, functions: {} });
await call("DELETE", `/v1/backends/${backendId}`);
console.log(failures === 0 ? "\nAll checks passed." : `\n${failures} checks failed.`);
process.exit(failures === 0 ? 0 : 1);
