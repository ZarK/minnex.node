#!/usr/bin/env node
// The minnex.core contract fixtures that Tjalve.Minnex.Storage must pass, pinned to one minnex.core commit.
//
//   node tools/core-fixtures.mjs sync --core <minnex.core checkout> --commit <commit>
//   node tools/core-fixtures.mjs check
//
// sync copies contracts/fixtures/{storage,folder-scan,surfaces} as they are at <commit> (git show, so the checkout's
// working tree does not matter) into tests/Minnex.Storage.Tests/CoreFixtures and writes PIN.json with the commit and
// the SHA-256 of every file. check compares the files with PIN.json. The test suite makes the same check, so a fixture
// that was edited by hand fails the tests.

import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { mkdirSync, readFileSync, writeFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const GROUPS = ['storage', 'folder-scan', 'surfaces'];
const here = dirname(fileURLToPath(import.meta.url));
const target = join(here, '..', 'tests', 'Minnex.Storage.Tests', 'CoreFixtures');
const pinFile = join(target, 'PIN.json');

const args = process.argv.slice(2);
const flag = (name) => {
  const i = args.indexOf(name);
  return i >= 0 ? args[i + 1] : undefined;
};
const sha256 = (bytes) => createHash('sha256').update(bytes).digest('hex');

function git(core, ...gitArgs) {
  return execFileSync('git', ['-C', core, ...gitArgs], { maxBuffer: 64 * 1024 * 1024 });
}

function sync() {
  const core = flag('--core');
  const commit = flag('--commit');
  if (!core || !commit) {
    console.error('Usage: node tools/core-fixtures.mjs sync --core <minnex.core checkout> --commit <commit>');
    process.exit(2);
  }
  const full = git(core, 'rev-parse', '--verify', `${commit}^{commit}`).toString().trim();
  const files = {};
  for (const group of GROUPS) {
    const names = git(core, 'ls-tree', '--name-only', full, `contracts/fixtures/${group}/`)
      .toString()
      .split('\n')
      .filter((n) => n.endsWith('.json'));
    for (const name of names) {
      const bytes = git(core, 'show', `${full}:${name}`);
      const relative = `${group}/${name.slice(`contracts/fixtures/${group}/`.length)}`;
      mkdirSync(join(target, group), { recursive: true });
      writeFileSync(join(target, relative), bytes);
      files[relative] = sha256(bytes);
    }
  }
  const pin = { repository: 'ZarK/minnex.core', commit: full, source: 'contracts/fixtures', files };
  writeFileSync(pinFile, JSON.stringify(pin, null, 2) + '\n');
  console.log(`Pinned ${Object.keys(files).length} fixture files at minnex.core ${full}.`);
}

function check() {
  const pin = JSON.parse(readFileSync(pinFile, 'utf8'));
  let bad = 0;
  for (const [relative, hash] of Object.entries(pin.files)) {
    let actual;
    try {
      actual = sha256(readFileSync(join(target, relative)));
    } catch {
      actual = 'missing';
    }
    if (actual !== hash) {
      console.error(`${relative}: ${actual === 'missing' ? 'missing' : 'changed since the pin'}`);
      bad++;
    }
  }
  console.log(`${Object.keys(pin.files).length - bad} of ${Object.keys(pin.files).length} fixture files match minnex.core ${pin.commit}.`);
  process.exit(bad === 0 ? 0 : 1);
}

if (args[0] === 'sync') sync();
else if (args[0] === 'check') check();
else {
  console.error('Usage: node tools/core-fixtures.mjs sync --core <dir> --commit <commit> | check');
  process.exit(2);
}
