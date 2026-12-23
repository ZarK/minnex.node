#!/usr/bin/env node
// Spike W1.7 (a): HTTP, server-sent events, and a WebSocket from Node.js to Minnex Node over the
// per-user named pipe (Windows) or Unix socket (macOS, Linux), with node:http only.
//
// Start Node with the spike endpoints, then run this script:
//   minnex-node --spike
//   node tools/transport-spike.mjs [--socket <pipe-or-path>] [--record <node.json>]
//
// Without --socket, the script reads running.socket (or running.url and running.tokenFile for
// --dev-loopback) from the app record <apps>/node.json. Exit code 0 when every check passes.

import { createHash, randomBytes } from 'node:crypto';
import { readFileSync } from 'node:fs';
import http from 'node:http';
import { homedir, platform } from 'node:os';
import { join } from 'node:path';

const args = process.argv.slice(2);
const flag = (name) => {
  const i = args.indexOf(name);
  return i >= 0 ? args[i + 1] : undefined;
};

function appsDir() {
  if (process.env.MINNEX_APPS_DIR) return process.env.MINNEX_APPS_DIR;
  const home = homedir();
  if (platform() === 'win32') return join(process.env.LOCALAPPDATA || join(home, 'AppData', 'Local'), 'Minnex', 'Apps');
  if (platform() === 'darwin') return join(home, 'Library', 'Application Support', 'Minnex', 'Apps');
  return join(process.env.XDG_DATA_HOME || join(home, '.local', 'share'), 'minnex', 'apps');
}

// The connection options for node:http: socketPath for the pipe or socket, host and port with a
// token for loopback.
function endpoint() {
  const socket = flag('--socket');
  if (socket) return { connect: { socketPath: socket }, headers: { Host: 'localhost' }, label: socket };
  const recordPath = flag('--record') ?? join(appsDir(), 'node.json');
  const record = JSON.parse(readFileSync(recordPath, 'utf8'));
  if (record.format !== 'minnex.app/1') throw new Error(`${recordPath}: unknown format ${record.format}`);
  if (!record.running) throw new Error(`${recordPath}: Minnex Node is stopped. Start it with --spike.`);
  if (record.running.socket) {
    return { connect: { socketPath: record.running.socket }, headers: { Host: 'localhost' }, label: record.running.socket };
  }
  const url = new URL(record.running.url);
  const token = readFileSync(record.running.tokenFile, 'utf8').trim();
  return {
    connect: { host: url.hostname, port: Number(url.port) },
    headers: { Host: url.host, Authorization: `Bearer ${token}` },
    label: record.running.url,
  };
}

let target;
try {
  target = endpoint();
} catch (error) {
  console.error(error.message);
  process.exit(2);
}
const agent = new http.Agent({ keepAlive: true, maxSockets: 4 });

function request(method, path, { body, headers = {}, agent: useAgent = agent } = {}) {
  return new Promise((resolve, reject) => {
    const req = http.request({ ...target.connect, agent: useAgent, method, path, headers: { ...target.headers, ...headers } }, (res) => {
      const chunks = [];
      res.on('data', (c) => chunks.push(c));
      res.on('end', () => resolve({ status: res.statusCode, headers: res.headers, body: Buffer.concat(chunks) }));
      res.on('error', reject);
    });
    req.on('error', reject);
    req.end(body);
  });
}

// Reads server-sent events until the stream ends. Returns [{ event, data }].
function readEvents(path) {
  return new Promise((resolve, reject) => {
    const started = performance.now();
    const req = http.get({ ...target.connect, agent, path, headers: { ...target.headers, Accept: 'text/event-stream' } }, (res) => {
      if (res.statusCode !== 200) return reject(new Error(`SSE status ${res.statusCode}`));
      res.setEncoding('utf8');
      const events = [];
      let buffer = '';
      res.on('data', (text) => {
        buffer += text;
        let end;
        while ((end = buffer.indexOf('\n\n')) >= 0) {
          const block = buffer.slice(0, end);
          buffer = buffer.slice(end + 2);
          const event = { event: 'message', data: '', atMs: Math.round(performance.now() - started) };
          for (const line of block.split('\n')) {
            if (line.startsWith('event: ')) event.event = line.slice(7);
            else if (line.startsWith('data: ')) event.data += line.slice(6);
          }
          events.push(event);
        }
      });
      res.on('end', () => resolve({ type: res.headers['content-type'], events }));
      res.on('error', reject);
    });
    req.on('error', reject);
  });
}

// A minimal WebSocket client (RFC 6455) on the upgraded socket: masked frames out, unmasked in.
function openWebSocket(path) {
  return new Promise((resolve, reject) => {
    const key = randomBytes(16).toString('base64');
    const req = http.request({
      ...target.connect,
      agent: false,
      path,
      headers: { ...target.headers, Connection: 'Upgrade', Upgrade: 'websocket', 'Sec-WebSocket-Key': key, 'Sec-WebSocket-Version': '13' },
    });
    req.on('upgrade', (res, socket, head) => {
      const accept = createHash('sha1').update(key + '258EAFA5-E914-47DA-95CA-C5AB0DC85B11').digest('base64');
      if (res.headers['sec-websocket-accept'] !== accept) return reject(new Error('Wrong Sec-WebSocket-Accept'));
      resolve(new FrameSocket(socket, head));
    });
    req.on('response', (res) => reject(new Error(`WebSocket upgrade refused: ${res.statusCode}`)));
    req.on('error', reject);
    req.end();
  });
}

class FrameSocket {
  constructor(socket, head) {
    this.socket = socket;
    this.buffer = head ?? Buffer.alloc(0);
    this.waiting = [];
    this.closed = false;
    // On Windows, the pipe reports EPIPE when the server closes its end after the close frame.
    socket.on('error', (error) => {
      if (!this.closed) throw error;
    });
    socket.on('data', (data) => {
      this.buffer = Buffer.concat([this.buffer, data]);
      this.drain();
    });
  }

  send(opcode, payload) {
    const mask = randomBytes(4);
    const length = payload.length;
    const header = length < 126 ? Buffer.alloc(2) : length < 65536 ? Buffer.alloc(4) : Buffer.alloc(10);
    header[0] = 0x80 | opcode;
    if (length < 126) header[1] = 0x80 | length;
    else if (length < 65536) { header[1] = 0x80 | 126; header.writeUInt16BE(length, 2); }
    else { header[1] = 0x80 | 127; header.writeBigUInt64BE(BigInt(length), 2); }
    const masked = Buffer.alloc(length);
    for (let i = 0; i < length; i++) masked[i] = payload[i] ^ mask[i % 4];
    this.socket.write(Buffer.concat([header, mask, masked]));
  }

  receive() {
    return new Promise((resolve) => {
      this.waiting.push(resolve);
      this.drain();
    });
  }

  drain() {
    while (this.waiting.length > 0 && this.buffer.length >= 2) {
      let length = this.buffer[1] & 0x7f;
      let offset = 2;
      if (length === 126) { if (this.buffer.length < 4) return; length = this.buffer.readUInt16BE(2); offset = 4; }
      else if (length === 127) { if (this.buffer.length < 10) return; length = Number(this.buffer.readBigUInt64BE(2)); offset = 10; }
      if (this.buffer.length < offset + length) return;
      const frame = { fin: (this.buffer[0] & 0x80) !== 0, opcode: this.buffer[0] & 0x0f, payload: this.buffer.subarray(offset, offset + length) };
      this.buffer = this.buffer.subarray(offset + length);
      this.waiting.shift()(frame);
    }
  }

  async close() {
    this.send(0x8, Buffer.from([0x03, 0xe8]));
    const frame = await this.receive();
    this.closed = true;
    this.socket.end();
    return frame;
  }
}

const results = [];
async function check(name, run) {
  const started = performance.now();
  try {
    const detail = await run();
    results.push({ name, ok: true, ms: Math.round(performance.now() - started), detail });
  } catch (error) {
    results.push({ name, ok: false, ms: Math.round(performance.now() - started), detail: String(error?.message ?? error) });
  }
}

function assert(condition, message) {
  if (!condition) throw new Error(message);
}

console.log(`Minnex Node at ${target.label} (Node.js ${process.version}, ${platform()})`);

await check('GET /health', async () => {
  const res = await request('GET', '/health');
  const body = JSON.parse(res.body);
  assert(res.status === 200 && body.status === 'ok' && body.app === 'node', `got ${res.status} ${res.body}`);
  return body;
});

await check('GET /v1/status', async () => {
  const res = await request('GET', '/v1/status');
  const body = JSON.parse(res.body);
  assert(res.status === 200 && Array.isArray(body.devices) && body.lanes?.interactive, `got ${res.status} ${res.body}`);
  return { version: body.version, devices: body.devices.length, lanes: Object.keys(body.lanes) };
});

await check('GET /nope gives the error body', async () => {
  const res = await request('GET', '/nope');
  const body = JSON.parse(res.body);
  assert(res.status === 404 && body.error?.code === 'not_found', `got ${res.status} ${res.body}`);
  return body.error.code;
});

await check('200 x GET /health on keep-alive', async () => {
  const times = [];
  for (let i = 0; i < 200; i++) {
    const started = performance.now();
    const res = await request('GET', '/health');
    assert(res.status === 200, `status ${res.status}`);
    times.push(performance.now() - started);
  }
  times.sort((a, b) => a - b);
  return { p50Ms: +times[100].toFixed(3), p95Ms: +times[190].toFixed(3), maxMs: +times[199].toFixed(3) };
});

await check('POST 32 MiB body', async () => {
  const body = randomBytes(32 * 1024 * 1024);
  const started = performance.now();
  const res = await request('POST', '/spike/body', { body, headers: { 'Content-Type': 'application/octet-stream' } });
  const seconds = (performance.now() - started) / 1000;
  const result = JSON.parse(res.body);
  assert(res.status === 200 && result.bytes === body.length, `got ${res.status} ${res.body}`);
  assert(result.sha256 === createHash('sha256').update(body).digest('hex'), 'SHA-256 differs');
  return { mibPerSecond: Math.round(32 / seconds) };
});

await check('SSE /spike/sse (5 events, 100 ms apart)', async () => {
  const { type, events } = await readEvents('/spike/sse?count=5&intervalMs=100');
  assert(type?.startsWith('text/event-stream'), `content type ${type}`);
  const ticks = events.filter((e) => e.event === 'tick');
  assert(ticks.length === 5 && events.at(-1).event === 'done', `events ${JSON.stringify(events)}`);
  assert(ticks.map((e) => JSON.parse(e.data).n).join() === '1,2,3,4,5', 'ticks out of order');
  // Each event arrives when it is sent, not at the end: the stream is not buffered.
  const gaps = ticks.slice(1).map((e, i) => e.atMs - ticks[i].atMs);
  assert(gaps.every((gap) => gap >= 50), `events arrived together: gaps ${gaps}`);
  return { events: events.length, arrivalMs: ticks.map((e) => e.atMs) };
});

await check('WebSocket /spike/echo', async () => {
  const ws = await openWebSocket('/spike/echo');
  ws.send(0x1, Buffer.from('hello over the pipe'));
  const text = await ws.receive();
  assert(text.opcode === 0x1 && text.payload.toString() === 'hello over the pipe', `text echo ${text.payload}`);
  const binary = randomBytes(256 * 1024);
  ws.send(0x2, binary);
  const parts = [];
  for (;;) {
    const frame = await ws.receive();
    parts.push(frame.payload);
    if (frame.fin) break;
  }
  assert(Buffer.concat(parts).equals(binary), 'binary echo differs');
  const times = [];
  for (let i = 0; i < 100; i++) {
    const started = performance.now();
    ws.send(0x1, Buffer.from(`ping ${i}`));
    await ws.receive();
    times.push(performance.now() - started);
  }
  times.sort((a, b) => a - b);
  const close = await ws.close();
  assert(close.opcode === 0x8, 'no close frame');
  return { binaryBytes: binary.length, frames: parts.length, roundTripP50Ms: +times[50].toFixed(3) };
});

// The built-in fetch and WebSocket of Node.js (undici) take no socketPath, but they take a
// dispatcher. Node.js does not export its undici Agent; the script takes the class from the global
// dispatcher, which is not a public API. A client library depends on the undici package instead.
if (target.connect.socketPath) {
  await check('built-in fetch and WebSocket with an undici Agent', async () => {
    await fetch('http://127.0.0.1:9').catch(() => {}); // makes Node.js create its global dispatcher
    const Agent = globalThis[Symbol.for('undici.globalDispatcher.1')]?.constructor;
    if (!Agent) return 'skipped: no global undici dispatcher in this Node.js';
    const dispatcher = new Agent({ connect: { socketPath: target.connect.socketPath } });
    const health = await fetch('http://localhost/health', { dispatcher });
    assert(health.status === 200, `fetch status ${health.status}`);
    const ws = new WebSocket('ws://localhost/spike/echo', { dispatcher });
    await new Promise((resolve, reject) => { ws.onopen = resolve; ws.onerror = () => reject(new Error('WebSocket error')); });
    const echoed = new Promise((resolve) => { ws.onmessage = (e) => resolve(e.data); });
    ws.send('built-in');
    assert((await echoed) === 'built-in', 'built-in WebSocket echo differs');
    ws.close();
    await dispatcher.close();
    return { fetch: health.status, webSocket: 'echoed' };
  });
}

agent.destroy();
for (const r of results) console.log(`${r.ok ? 'ok  ' : 'FAIL'} ${r.name} (${r.ms} ms) ${JSON.stringify(r.detail)}`);
const failed = results.filter((r) => !r.ok).length;
console.log(failed === 0 ? `All ${results.length} checks passed.` : `${failed} of ${results.length} checks failed.`);
process.exit(failed === 0 ? 0 : 1);
