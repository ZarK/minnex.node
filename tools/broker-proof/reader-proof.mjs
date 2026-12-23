// Proof run of food.recognize with whatever reader the user runs (decision 59), against a running Node build with the
// real food check and CalorieK. It starts openai-test-server.mjs as servers of different shapes on this computer: 1, 2
// and 4 readers that report their slots, 2 readers that report nothing and refuse a third call, two servers for one
// function, a server that stops, a server that refuses the optional fields, and replies cut off at the token limit.
// No model runs: each server answers one fixed reading. It prints how many calls ran at once.
//
// Needs: a Node started with MINNEX_HOME, MINNEX_APPS_DIR and MINNEX_PACKS_DIR in scratch folders, the packs
// siglip2-base-patch16-224 and caloriek installed in that store, and a public food photo.
//   node reader-proof.mjs --meal <public food photo> [--port 18100]
import http from "node:http";
import fs from "node:fs";
import path from "node:path";
import { spawn } from "node:child_process";
import { fileURLToPath } from "node:url";

const here = path.dirname(fileURLToPath(import.meta.url));
const flag = (name, fallback) => {
  const i = process.argv.indexOf(`--${name}`);
  return i > 0 ? process.argv[i + 1] : fallback;
};
const meal = flag("meal");
if (!meal || !process.env.MINNEX_APPS_DIR) {
  console.error("Set MINNEX_APPS_DIR and give --meal.");
  process.exit(2);
}
const socketPath = JSON.parse(fs.readFileSync(path.join(process.env.MINNEX_APPS_DIR, "node.json"), "utf8")).running.socket;
const delay = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const image = { base64: fs.readFileSync(meal).toString("base64"), mediaType: "image/jpeg" };

function call(method, target, body) {
  return new Promise((resolve, reject) => {
    const data = body === undefined ? null : Buffer.from(JSON.stringify(body));
    const req = http.request({ socketPath, method, path: target, headers: {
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

let nextPort = Number(flag("port", 18100));
async function server(...options) {
  const port = nextPort++;
  const child = spawn(process.execPath, [path.join(here, "openai-test-server.mjs"), "--port", String(port), "--delay-ms", "300", ...options], { stdio: "ignore" });
  const url = `http://127.0.0.1:${port}`;
  for (let i = 0; i < 100; i++) {
    if (await fetch(`${url}/v1/models`).then((r) => r.ok, () => false)) break;
    await delay(50);
  }
  return { url: `${url}/v1`, child, stats: () => fetch(`${url}/stats`).then((r) => r.json()) };
}

async function add(reader, label) {
  const added = await call("POST", "/v1/backends", { type: "openai", url: reader.url, label });
  return (added.json.backend ?? added.json).id;
}

async function route(target) {
  const put = await call("PUT", "/v1/routes", { default: { kind: "auto" }, functions: { "proof.food-reading": { kind: "url", ...target } } });
  if (put.status !== 200) throw new Error(JSON.stringify(put.json));
}

async function clear(ids, readers) {
  await call("PUT", "/v1/routes", { default: { kind: "auto" }, functions: {} });
  for (const id of ids) await call("DELETE", `/v1/backends/${id}`);
  for (const reader of readers) reader.child.kill();
}

async function meals(count) {
  const started = Date.now();
  const submitted = await Promise.all(Array.from({ length: count }, () =>
    call("POST", "/v1/jobs", { app: "proof", function: "proof.food-reading", batchKey: "proof", input: { images: [image] } })));
  const jobs = [];
  for (const { json } of submitted) {
    while (true) {
      const { json: seen } = await call("GET", `/v1/jobs/${json.job.id}`);
      if (seen.job.state === "succeeded" || seen.job.state === "failed") {
        jobs.push(seen.job);
        await call("DELETE", `/v1/jobs/${json.job.id}`);
        break;
      }
      await delay(100);
    }
  }
  return { jobs, ms: Date.now() - started };
}
const done = (jobs) => jobs.filter((j) => j.state === "succeeded" && j.result.reading === "done").length;

await call("POST", "/v1/apps/register", {
  app: "proof", version: "1.0.0",
  functions: [{ name: "food-reading", capabilities: ["food.recognize"], lane: "background", runsIn: "node", required: false, packs: ["siglip2-base-patch16-224", "caloriek"] }],
});

for (const slots of [1, 2, 4]) {
  console.log(`\n##### ${slots} readers, reported by the server`);
  const reader = await server("--slots", String(slots));
  const id = await add(reader, `${slots} readers`);
  await route({ backend: id, model: "any-name" });
  const { jobs, ms } = await meals(8);
  const stats = await reader.stats();
  check(done(jobs) === 8, `8 meals read in ${ms} ms`);
  check(stats.maxChat === slots, `${stats.maxChat} calls at once`);
  await clear([id], [reader]);
}

console.log("\n##### 2 readers that report nothing and refuse a third call");
{
  const reader = await server("--readers", "2");
  const id = await add(reader, "Silent server");
  await route({ backend: id, model: "any-name" });
  const { jobs, ms } = await meals(10);
  const stats = await reader.stats();
  const view = (await call("GET", "/v1/backends")).json.items.find((b) => b.id === id);
  check(done(jobs) === 10, `10 meals read in ${ms} ms, none failed`);
  check(stats.maxChat === 2, `at most ${stats.maxChat} calls ran, ${stats.refused} refused`);
  console.log(`     concurrency ${view.concurrency} (${view.concurrencyFrom})`);
  await clear([id], [reader]);
}

console.log("\n##### The user's limit on the route, below the server");
{
  const reader = await server("--slots", "4");
  const id = await add(reader, "Shared server");
  await route({ backend: id, model: "any-name", concurrency: 1 });
  const { jobs } = await meals(3);
  const stats = await reader.stats();
  check(done(jobs) === 3 && stats.maxChat === 1, `3 meals, ${stats.maxChat} call at once`);
  await clear([id], [reader]);
}

console.log("\n##### Two servers for one function, then one stops");
{
  const [first, second] = [await server("--slots", "1"), await server("--slots", "2")];
  const ids = [await add(first, "First"), await add(second, "Second")];
  await route({ backend: ids[0], model: "name-here", also: [{ backend: ids[1], model: "name-there" }] });
  const { jobs } = await meals(9);
  const used = (id) => jobs.filter((j) => j.record.backend.id === id).length;
  check(done(jobs) === 9 && used(ids[0]) > 0 && used(ids[1]) > 0, `9 meals: ${used(ids[0])} at the first, ${used(ids[1])} at the second`);
  check(jobs.every((j) => j.record.models[1].id === (j.record.backend.id === ids[0] ? "name-here" : "name-there")), "each record names the model of its server");
  first.child.kill();
  await delay(300);
  const after = await meals(4);
  check(done(after.jobs) === 4, `the first server stopped: 4 more meals read in ${after.ms} ms`);
  await clear(ids, [second]);
}

console.log("\n##### A server that refuses the optional fields");
for (const field of ["chat_template_kwargs", "reasoning_effort", "response_format"]) {
  const reader = await server("--refuse", field);
  const id = await add(reader, `No ${field}`);
  await route({ backend: id, model: "any-name" });
  const { jobs } = await meals(1);
  check(done(jobs) === 1, `refuses ${field}: read, ${(await reader.stats()).chats} calls`);
  await clear([id], [reader]);
}

console.log("\n##### Replies cut off at the token limit");
{
  const reader = await server("--cut", "1");
  const id = await add(reader, "Cut once");
  await route({ backend: id, model: "any-name" });
  const { jobs } = await meals(1);
  check(done(jobs) === 1, `cut once: asked again and read, ${(await reader.stats()).chats} calls`);
  await clear([id], [reader]);
  const always = await server("--cut", "99");
  const other = await add(always, "Cut always");
  await route({ backend: other, model: "any-name" });
  const failed = (await meals(1)).jobs[0];
  check(failed.state === "failed" && failed.result === null, `always cut: ${failed.error?.error?.code}, ${failed.error?.error?.message}`);
  await clear([other], [always]);
}

console.log(failures === 0 ? "\nAll checks passed." : `\n${failures} checks failed.`);
process.exit(failures === 0 ? 0 : 1);
