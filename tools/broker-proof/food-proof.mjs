// Proof run of food.recognize against a running Node build (W2.3): public food photos and one public photo without
// food, first with no route (the food check only, reading off), then with a URL route to an OpenAI-compatible server
// with a vision model. It prints each result with its record.
//
// Needs: a Node started with MINNEX_HOME, MINNEX_APPS_DIR and MINNEX_PACKS_DIR in scratch folders, the packs
// siglip2-base-patch16-224 and caloriek installed in that store, and a model server.
//   node food-proof.mjs --meals <folder of public food photos> --other <public photo without food>
//                       --url http://127.0.0.1:11434/v1 --model gemma4:31b-it-qat
import http from "node:http";
import fs from "node:fs";
import path from "node:path";

const flag = (name) => {
  const i = process.argv.indexOf(`--${name}`);
  return i > 0 ? process.argv[i + 1] : undefined;
};
const [mealsDir, other, url, model] = [flag("meals"), flag("other"), flag("url"), flag("model")];
if (!mealsDir || !other || !url || !model || !process.env.MINNEX_APPS_DIR) {
  console.error("Set MINNEX_APPS_DIR and give --meals, --other, --url and --model.");
  process.exit(2);
}
const socketPath = JSON.parse(fs.readFileSync(path.join(process.env.MINNEX_APPS_DIR, "node.json"), "utf8")).running.socket;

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
const image = (file) => ({ base64: fs.readFileSync(file).toString("base64"), mediaType: "image/jpeg" });
const delay = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

async function recognize(file) {
  const started = Date.now();
  const submitted = await call("POST", "/v1/jobs", {
    app: "proof", function: "proof.food-reading", batchKey: "proof", lane: "interactive",
    input: { images: [image(file)], takenAt: "2026-10-30T12:00:00Z" },
  });
  if (submitted.status !== 202) {
    check(false, `${path.basename(file)}: ${submitted.status} ${JSON.stringify(submitted.json)}`);
    return null;
  }
  while (true) {
    const { json } = await call("GET", `/v1/jobs/${submitted.json.job.id}`);
    if (json.job.state === "succeeded" || json.job.state === "failed") {
      if (json.job.state === "failed") check(false, `${path.basename(file)}: ${JSON.stringify(json.job.error)}`);
      else console.log(`\n=== ${path.basename(file)}: ${Date.now() - started} ms; ${JSON.stringify(json.job.result)}\n    route ${json.job.record.route}, models ${json.job.record.models.map((m) => m.id).join(", ")}`);
      await call("DELETE", `/v1/jobs/${submitted.json.job.id}`);
      return json.job.state === "succeeded" ? json.job : null;
    }
    await delay(200);
  }
}

await call("POST", "/v1/apps/register", {
  app: "proof", version: "1.0.0",
  functions: [{ name: "food-reading", capabilities: ["food.recognize"], lane: "background", runsIn: "node", required: false, packs: ["siglip2-base-patch16-224", "gemma-4-31b-it", "caloriek"] }],
});
await call("PUT", "/v1/routes", { default: { kind: "auto" }, functions: {} });
const backends = (await call("GET", "/v1/backends")).json;
for (const backend of backends.items.filter((b) => b.url === url)) await call("DELETE", `/v1/backends/${backend.id}`);

const meals = fs.readdirSync(mealsDir).filter((f) => f.endsWith(".jpg")).map((f) => path.join(mealsDir, f));

console.log("\n##### No route: the food check runs, reading is off");
const offJob = await recognize(meals[0]);
check(offJob?.result.food === true && offJob.result.reading === "off" && offJob.result.nutrients === null, "food found, reading off");
check(offJob?.record.models.length === 1, "the record lists only the food check");
const noFood = await recognize(other);
check(noFood?.result.food === false && noFood.result.reading === "skipped", "a photo without food: skipped");

console.log("\n##### URL route");
const added = await call("POST", "/v1/backends", { type: "openai", url, label: "Proof model server" });
check(added.status === 201, `backend added: ${added.status}`);
const route = await call("PUT", "/v1/routes", { default: { kind: "auto" }, functions: { "proof.food-reading": { kind: "url", backend: (added.json.backend ?? added.json).id, model } } });
check(route.status === 200, `route set: ${route.status} ${route.status === 200 ? "" : JSON.stringify(route.json)}`);
const fn = (await call("GET", "/v1/functions")).json.items.find((f) => f.id === "proof.food-reading");
console.log(`function: ${fn.state} ${fn.reason ?? ""}`);

for (const file of meals) {
  const job = await recognize(file);
  if (!job) continue;
  const n = job.result.nutrients;
  check(job.result.reading === "done" && job.result.food, `${path.basename(file)} read`);
  check(job.result.items.length > 0, `${job.result.items.length} items`);
  check(["kcal", "protein", "fat", "carbs"].every((k) => n[k].low <= n[k].value && n[k].value <= n[k].high), "each nutrient lies in its range");
  check(job.record.models.length === 3 && job.record.models[1].id === model && job.record.models[1].fingerprint && job.record.models[2].sha256, "the record lists the check, the reader with its fingerprint, and CalorieK");
}
const skipped = await recognize(other);
check(skipped?.result.reading === "skipped" && skipped.record.models.length === 1, "a photo without food never reaches the reader");

console.log(failures === 0 ? "\nAll checks passed." : `\n${failures} checks failed.`);
process.exit(failures === 0 ? 0 : 1);
