// Proof run of Node's own speech against a running Node build (W2.2): /v1/audio/transcriptions on public speech with
// its reference text, /v1/audio/speech streamed with the time to the first sound, and Whisper listening to Kokoro.
//
// Needs: a Node started with MINNEX_HOME, MINNEX_APPS_DIR and MINNEX_PACKS_DIR in scratch folders, the packs of speech
// installed in that store, and WAV files with reference text.
//   node speech-proof.mjs --wavs <folder> --references <json of { "name.wav": "reference text" }> [--out <folder>]
import http from "node:http";
import fs from "node:fs";
import path from "node:path";

const flag = (name) => {
  const i = process.argv.indexOf(`--${name}`);
  return i > 0 ? process.argv[i + 1] : undefined;
};
const [wavs, referencesFile, out] = [flag("wavs"), flag("references"), flag("out")];
if (!wavs || !referencesFile || !process.env.MINNEX_APPS_DIR) {
  console.error("Set MINNEX_APPS_DIR and give --wavs and --references.");
  process.exit(2);
}
const references = JSON.parse(fs.readFileSync(referencesFile, "utf8"));
const socketPath = JSON.parse(fs.readFileSync(path.join(process.env.MINNEX_APPS_DIR, "node.json"), "utf8")).running.socket;
const headers = { "Minnex-App": "proof" };

function call(method, target, body, extra = {}, onData) {
  return new Promise((resolve, reject) => {
    const req = http.request({ socketPath, method, path: target, headers: { Host: "localhost", ...extra, ...(body ? { "Content-Length": body.length } : {}) } }, (res) => {
      const chunks = [];
      res.on("data", (c) => {
        chunks.push(c);
        onData?.(c);
      });
      res.on("end", () => resolve({ status: res.statusCode, headers: res.headers, buffer: Buffer.concat(chunks) }));
    });
    req.on("error", reject);
    if (body) req.write(body);
    req.end();
  });
}
const json = (method, target, value, extra = {}) => call(method, target, Buffer.from(JSON.stringify(value)), { "Content-Type": "application/json", ...extra });

let failures = 0;
function check(ok, text) {
  console.log(`${ok ? "ok  " : "FAIL"} ${text}`);
  if (!ok) failures++;
}

function words(text) {
  return text.toLowerCase().replace(/[^\p{L}\p{N}' ]/gu, " ").split(/\s+/).filter(Boolean);
}

/** Word errors over reference words. */
function wordErrors(reference, heard) {
  const a = words(reference);
  const b = words(heard);
  let row = b.map((_, i) => i + 1);
  row.unshift(0);
  for (let i = 1; i <= a.length; i++) {
    const next = [i];
    for (let j = 1; j <= b.length; j++) next[j] = Math.min(row[j] + 1, next[j - 1] + 1, row[j - 1] + (a[i - 1] === b[j - 1] ? 0 : 1));
    row = next;
  }
  return { errors: row[b.length], total: a.length };
}

function transcribe(file, name, language, model = "default", fn = "proof.listen") {
  const boundary = "minnexproof";
  const fields = language ? `--${boundary}\r\nContent-Disposition: form-data; name="language"\r\n\r\n${language}\r\n` : "";
  const body = Buffer.concat([
    Buffer.from(`${fields}--${boundary}\r\nContent-Disposition: form-data; name="model"\r\n\r\n${model}\r\n--${boundary}\r\nContent-Disposition: form-data; name="file"; filename="${name}"\r\nContent-Type: audio/wav\r\n\r\n`),
    file,
    Buffer.from(`\r\n--${boundary}--\r\n`),
  ]);
  return call("POST", "/v1/audio/transcriptions", body, { ...headers, "Minnex-Function": fn, "Content-Type": `multipart/form-data; boundary=${boundary}` });
}

await json("POST", "/v1/apps/register", {
  app: "proof", version: "1.0.0",
  functions: [
    { name: "listen", capabilities: ["stt"], lane: "interactive", runsIn: "node", required: false, packs: ["whisper-large-v3-turbo", "silero-vad"] },
    { name: "listen-any", capabilities: ["stt"], lane: "interactive", runsIn: "node", required: false, packs: [] },
    { name: "speak", capabilities: ["tts"], lane: "interactive", runsIn: "node", required: false, packs: ["kokoro-82m"] },
  ],
});
const functions = JSON.parse((await call("GET", "/v1/functions")).buffer.toString()).items;
for (const f of functions.filter((x) => x.app === "proof")) check(f.state === "ready", `${f.id}: ${f.state} ${f.reason ?? ""}`);

console.log("\n##### Speech to text");
let errors = 0;
let total = 0;
for (const [name, reference] of Object.entries(references)) {
  const file = fs.readFileSync(path.join(wavs, name));
  const started = Date.now();
  const response = await transcribe(file, name);
  const answer = JSON.parse(response.buffer.toString());
  if (response.status !== 200) {
    check(false, `${name}: ${response.status} ${response.buffer.toString().slice(0, 200)}`);
    continue;
  }
  const score = wordErrors(reference, answer.text);
  errors += score.errors;
  total += score.total;
  const ms = Date.now() - started;
  console.log(`${name}: ${answer.duration.toFixed(1)} s of sound in ${(ms / 1000).toFixed(1)} s, ${answer.language}, ${score.errors} of ${score.total} words wrong\n  ${answer.text}`);
  check(answer.minnex?.models?.every((m) => /^[0-9a-f]{64}$/.test(m.sha256)), `the record names ${answer.minnex?.models?.map((m) => m.id).join(", ")}`);
}
console.log(`word error rate ${(100 * errors / Math.max(1, total)).toFixed(1)}% of ${total} words`);
check(total > 0 && errors / total < 0.1, "under 10%");

const silence = Buffer.alloc(44 + 32000);
silence.write("RIFF", 0); silence.writeUInt32LE(36 + 32000, 4); silence.write("WAVEfmt ", 8); silence.writeUInt32LE(16, 16); silence.writeUInt16LE(1, 20); silence.writeUInt16LE(1, 22);
silence.writeUInt32LE(16000, 24); silence.writeUInt32LE(32000, 28); silence.writeUInt16LE(2, 32); silence.writeUInt16LE(16, 34); silence.write("data", 36); silence.writeUInt32LE(32000, 40);
const quiet = JSON.parse((await transcribe(silence, "silence.wav", "en")).buffer.toString());
check(quiet.text === "", `a second of silence gives no words: "${quiet.text}"`);

console.log("\n##### Text to speech");
const sentences = [
  "The quick brown fox jumps over the lazy dog, and then it rests beside the river.",
  "Please remind me to call the dentist tomorrow morning at nine thirty.",
  "Minnex keeps your photos, messages and notes on your own computer.",
];
const voices = JSON.parse((await call("GET", "/v1/audio/voices", null, { ...headers, "Minnex-Function": "proof.speak" })).buffer.toString());
console.log(`voices: ${voices.voices.map((v) => v.id).join(", ")}`);
const firstSounds = [];
for (let run = 0; run < 3; run++) {
  const started = Date.now();
  let first = null;
  const response = await call("POST", "/v1/audio/speech", Buffer.from(JSON.stringify({ model: "default", input: sentences.join(" "), voice: "af_heart" })),
    { ...headers, "Minnex-Function": "proof.speak", "Content-Type": "application/json" }, (c) => {
      if (first === null && c.length > 44) first = Date.now() - started;
    });
  const seconds = (response.buffer.length - 44) / 2 / 24000;
  console.log(`run ${run + 1}: ${response.status}, ${seconds.toFixed(1)} s of sound in ${((Date.now() - started) / 1000).toFixed(1)} s, first sound after ${first} ms`);
  firstSounds.push(first);
  if (run === 2) {
    check(Boolean(response.headers["minnex-result"]), "the record comes in Minnex-Result");
    if (out) fs.writeFileSync(path.join(out, "kokoro.wav"), response.buffer);
    const heard = JSON.parse((await transcribe(response.buffer, "kokoro.wav", "en")).buffer.toString());
    const score = wordErrors(sentences.join(" "), heard.text);
    console.log(`Whisper hears: ${heard.text}`);
    check(score.errors / score.total < 0.15, `${score.errors} of ${score.total} words differ`);
  }
}
const warm = Math.min(...firstSounds.slice(1));
check(warm < 800, `first sound under 800 ms once the model is loaded: ${warm} ms`);

const models = JSON.parse((await call("GET", "/v1/models", null, headers)).buffer.toString()).data.map((m) => m.id);
check(models.includes("whisper-large-v3-turbo") && models.includes("kokoro-82m"), `/v1/models lists speech: ${models.join(", ")}`);

const [first] = Object.keys(references);
const small = await transcribe(fs.readFileSync(path.join(wavs, first)), first, "en", "whisper-small", "proof.listen-any");
const smallAnswer = JSON.parse(small.buffer.toString());
check(small.status === 200 && smallAnswer.minnex?.models?.some((m) => m.id === "whisper-small"), `a call can pin whisper-small: ${small.status} ${smallAnswer.text ?? small.buffer.toString().slice(0, 120)}`);

const noLanguage = await transcribe(silence, "silence.wav", "xx");
check(noLanguage.status === 400, `an unknown language: ${noLanguage.status} ${noLanguage.buffer.toString().slice(0, 120)}`);

const refused = await transcribe(Buffer.from("not sound"), "x.mp3");
check(refused.status === 400, `a file that is not WAV: ${refused.status} ${refused.buffer.toString().slice(0, 120)}`);

console.log(failures === 0 ? "\nAll checks passed." : `\n${failures} checks failed.`);
process.exit(failures === 0 ? 0 : 1);
