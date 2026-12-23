// Spike W1.7 (a) in Electron: runs tools/transport-spike.mjs against a running Minnex Node, first in a
// utility process (utilityProcess.fork, the place for Node.js work in an Electron app), then in the
// main process itself, and exits with 0 when both pass. Electron's own net module (the Chromium
// network stack) is checked too: it has no way to reach a pipe or socket.
//
//   minnex-node --spike
//   electron tools/electron-transport            (Linux without a display: add --ozone-platform=headless)
//
// The spike finds Node through the app record, as tools/transport-spike.mjs does (MINNEX_APPS_DIR).

import { app, net, utilityProcess } from 'electron';
import { fileURLToPath } from 'node:url';

const spikeUrl = new URL('../transport-spike.mjs', import.meta.url);
const spike = fileURLToPath(spikeUrl);
const say = (text) => process.stdout.write(`${text}\n`);

app.on('window-all-closed', () => {}); // no windows: keep running until the checks end

// Not a top-level await on app.whenReady(): Electron emits 'ready' only after the main module has been
// evaluated, so awaiting it at the top level never returns.
app.whenReady().then(run).catch((error) => {
  say(String(error?.stack ?? error));
  app.exit(1);
});

async function run() {
  say(`Electron ${process.versions.electron}, Chromium ${process.versions.chrome}, Node.js ${process.versions.node}, ${process.platform}-${process.arch}`);

  // Electron's net module takes a URL only; a request to http://localhost goes to TCP, not to Node.
  const netResult = await net.fetch('http://localhost/health').then((r) => `status ${r.status}`, (e) => `refused (${e.message})`);
  say(`net.fetch has no socket option; http://localhost/health: ${netResult}`);

  say('== utility process');
  // The output is piped and passed on: 'inherit' shows nothing on Windows, where electron.exe has no console.
  const child = utilityProcess.fork(spike, [], { stdio: 'pipe', serviceName: 'minnex-node-transport-spike' });
  child.stdout.on('data', (data) => process.stdout.write(data));
  child.stderr.on('data', (data) => process.stderr.write(data));
  const childCode = await new Promise((resolve) => child.once('exit', resolve));
  say(`utility process exit ${childCode}`);

  say('== main process');
  // The spike ends with process.exit(code); in the main process that ends the app with that code,
  // or with 1 when the utility process failed.
  const exit = process.exit.bind(process);
  process.exit = (code) => exit(childCode === 0 ? code : 1);
  await import(spikeUrl.href);
}
