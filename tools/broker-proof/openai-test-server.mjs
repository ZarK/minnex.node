// A small OpenAI-compatible model server for proving the Minnex Node broker and scheduler (W1.18, W1.18a).
// It is a real HTTP server on 127.0.0.1 that answers the subset of the OpenAI API that Node sends to backends:
// GET /v1/models, POST /v1/embeddings, POST /v1/chat/completions (with "stream": true), POST /v1/audio/speech
// (a real WAV file), POST /v1/audio/transcriptions and GET /v1/audio/voices. It keeps no model: embeddings are
// derived from a hash of each text, chat answers repeat the last user message, and a call with the food schema gets one fixed reading. Every call is logged with the time,
// the calls in flight and the Authorization header (shown as present or not), so a run shows Node's concurrency
// limit and key handling. Each call takes --delay-ms (default 400) so that limits are visible.
//
// --slots N answers GET /props with total_slots, as llama.cpp does. --readers N refuses a further chat call with 429.
// --refuse <field> refuses a body with that field with 400. --cut N ends the next N chat answers at the token limit.
// GET /stats gives the chat calls, the most at once, and the refused ones.
//
// node openai-test-server.mjs --port 18080 [--delay-ms 400] [--key <expected key>] [--slots N] [--readers N] [--refuse <field>] [--cut N]
import { createServer } from "node:http";
import { createHash } from "node:crypto";

const args = Object.fromEntries(process.argv.slice(2).reduce((pairs, arg, i, all) => {
  if (arg.startsWith("--")) pairs.push([arg.slice(2), all[i + 1]]);
  return pairs;
}, []));
const port = Number(args.port ?? 18080);
const delayMs = Number(args["delay-ms"] ?? 400);
const expectedKey = args.key ?? null;
const slots = args.slots ? Number(args.slots) : null;
const readers = args.readers ? Number(args.readers) : null;
let cuts = Number(args.cut ?? 0);
let inFlight = 0;
let maxInFlight = 0;
let chats = 0;
let chatsNow = 0;
let maxChat = 0;
let refused = 0;

const models = [
  { id: "test-embed-small", object: "model", created: 1761436800, owned_by: "openai-test-server" },
  { id: "test-chat-vision", object: "model", created: 1761436800, owned_by: "openai-test-server" },
  { id: "test-whisper", object: "model", created: 1761436800, owned_by: "openai-test-server" },
  { id: "test-tts", object: "model", created: 1761436800, owned_by: "openai-test-server" },
];

function log(message) {
  console.log(`${new Date().toISOString().slice(11, 23)} ${message}`);
}

function vector(text, dims = 16) {
  const digest = createHash("sha256").update(text, "utf8").digest();
  return Array.from({ length: dims }, (_, i) => (digest[i] - 128) / 128);
}

function wav(seconds = 0.5, rate = 24000) {
  const samples = Math.round(seconds * rate);
  const buffer = Buffer.alloc(44 + samples * 2);
  buffer.write("RIFF", 0); buffer.writeUInt32LE(36 + samples * 2, 4); buffer.write("WAVE", 8);
  buffer.write("fmt ", 12); buffer.writeUInt32LE(16, 16); buffer.writeUInt16LE(1, 20); buffer.writeUInt16LE(1, 22);
  buffer.writeUInt32LE(rate, 24); buffer.writeUInt32LE(rate * 2, 28); buffer.writeUInt16LE(2, 32); buffer.writeUInt16LE(16, 34);
  buffer.write("data", 36); buffer.writeUInt32LE(samples * 2, 40);
  for (let i = 0; i < samples; i++) buffer.writeInt16LE(Math.round(8000 * Math.sin(2 * Math.PI * 440 * i / rate)), 44 + i * 2);
  return buffer;
}

function send(res, status, body, type = "application/json") {
  const data = Buffer.isBuffer(body) ? body : Buffer.from(typeof body === "string" ? body : JSON.stringify(body));
  res.writeHead(status, { "content-type": type, "content-length": data.length });
  res.end(data);
}

const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

const server = createServer(async (req, res) => {
  const chunks = [];
  for await (const chunk of req) chunks.push(chunk);
  const raw = Buffer.concat(chunks);
  const auth = req.headers.authorization ? "key present" : "no key";
  if (expectedKey && req.headers.authorization !== `Bearer ${expectedKey}`) {
    log(`${req.method} ${req.url} 401 (${auth})`);
    return send(res, 401, { error: { message: "wrong or missing API key" } });
  }
  if (req.method === "GET" && req.url === "/v1/models") {
    log(`GET /v1/models 200 (${auth})`);
    return send(res, 200, { object: "list", data: models });
  }
  if (req.method === "GET" && req.url === "/stats") return send(res, 200, { chats, maxChat, refused });
  if (req.method === "GET" && req.url === "/props") return slots ? send(res, 200, { total_slots: slots }) : send(res, 404, { error: { message: "no props" } });
  const chat = req.method === "POST" && req.url === "/v1/chat/completions";
  if (chat && readers && chatsNow >= readers) {
    refused++;
    return send(res, 429, { error: { message: "no free reader" } });
  }
  if (chat && args.refuse && JSON.parse(raw.toString("utf8"))[args.refuse] !== undefined) {
    return send(res, 400, { error: { message: `unknown field ${args.refuse}` } });
  }
  if (chat) {
    chats++;
    chatsNow++;
    maxChat = Math.max(maxChat, chatsNow);
  }
  inFlight++;
  maxInFlight = Math.max(maxInFlight, inFlight);
  log(`${req.method} ${req.url} start, in flight ${inFlight} (max ${maxInFlight}) (${auth})`);
  try {
    await sleep(delayMs);
    if (req.method === "POST" && req.url === "/v1/embeddings") {
      const body = JSON.parse(raw.toString("utf8"));
      const input = Array.isArray(body.input) ? body.input : [body.input];
      return send(res, 200, {
        object: "list", model: body.model,
        data: input.map((text, index) => ({ object: "embedding", index, embedding: vector(String(text)) })),
        usage: { prompt_tokens: input.length, total_tokens: input.length },
      });
    }
    if (req.method === "POST" && req.url === "/v1/chat/completions") {
      const body = JSON.parse(raw.toString("utf8"));
      const last = [...body.messages].reverse().find((m) => m.role === "user");
      const parts = Array.isArray(last?.content) ? last.content : [{ type: "text", text: String(last?.content ?? "") }];
      const images = parts.filter((p) => p.type === "image_url").length;
      const text = parts.filter((p) => p.type === "text").map((p) => p.text).join(" ");
      // A call that asks for the food schema gets one fixed food reading, so food.recognize can run without a model.
      const answer = body.response_format?.json_schema?.name === "food"
        ? JSON.stringify({ items: [{ name: "Test portion", grams: 300, kcal: 450, protein_g: 20, carbohydrate_g: 50, fat_g: 15 }], total: { kcal: 450, protein_g: 20, carbohydrate_g: 50, fat_g: 15 } })
        : `You said: ${text}${images ? ` (with ${images} image${images > 1 ? "s" : ""})` : ""}`;
      if (body.stream) {
        res.writeHead(200, { "content-type": "text/event-stream" });
        for (const word of answer.split(/(?<= )/)) {
          res.write(`data: ${JSON.stringify({ id: "chatcmpl-test", object: "chat.completion.chunk", model: body.model, choices: [{ index: 0, delta: { content: word } }] })}\n\n`);
          await sleep(30);
        }
        res.write(`data: ${JSON.stringify({ id: "chatcmpl-test", object: "chat.completion.chunk", model: body.model, choices: [{ index: 0, delta: {}, finish_reason: "stop" }] })}\n\n`);
        res.end("data: [DONE]\n\n");
        return;
      }
      return send(res, 200, { id: "chatcmpl-test", object: "chat.completion", model: body.model, choices: [{ index: 0, message: { role: "assistant", content: answer }, finish_reason: cuts-- > 0 ? "length" : "stop" }] });
    }
    if (req.method === "POST" && req.url === "/v1/audio/speech") {
      return send(res, 200, wav(), "audio/wav");
    }
    if (req.method === "POST" && req.url === "/v1/audio/transcriptions") {
      const boundary = /boundary="?([^";]+)"?/.exec(req.headers["content-type"] ?? "")?.[1];
      const text = raw.toString("latin1");
      const parts = boundary ? text.split(`--${boundary}`) : [];
      const part = (name) => parts.find((p) => new RegExp(`name="?${name}"?[;\r]`).test(p));
      const body = (p) => p ? p.slice(p.indexOf(String.fromCharCode(13, 10, 13, 10)) + 4, p.length - 2) : "";
      const model = body(part("model"));
      const bytes = body(part("file")).length;
      return send(res, 200, { text: `A WAV file of ${bytes} bytes reached ${model}.` });
    }
    if (req.method === "GET" && req.url === "/v1/audio/voices") {
      return send(res, 200, { voices: [{ id: "test-voice", name: "Test voice", language: "en" }] });
    }
    return send(res, 404, { error: { message: `no route ${req.method} ${req.url}` } });
  } finally {
    if (chat) chatsNow--;
    inFlight--;
    log(`${req.method} ${req.url} end`);
  }
});

server.listen(port, "127.0.0.1", () => log(`openai-test-server listens on http://127.0.0.1:${port}/v1 (delay ${delayMs} ms)`));
