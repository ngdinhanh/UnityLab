// Offline unit tests for tools/fs-journal.mjs
// Run: node tools/tests/test-fs-journal.mjs
import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {
  enableFsJournal,
  stopFsJournal,
  stopFsJournals,
  getJournalCsFiles,
  getJournalSourceSig,
} from '../fs-journal.mjs';

const results = [];
async function runCase(name, fn) {
  try {
    const detail = await fn();
    results.push({ ok: true });
    console.log(`  ✔ ${name}${detail ? ' · ' + detail : ''}`);
  } catch (e) {
    results.push({ ok: false });
    console.log(`  ✘ ${name} · ${e.stack || e.message}`);
  }
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

class FakeFSWatcher extends EventEmitter {
  constructor(dir, opts, listener) {
    super();
    this.dir = dir;
    this.opts = opts;
    this.listener = typeof opts === 'function' ? opts : listener;
    this.closed = false;
  }
  trigger(ev, name) {
    if (!this.closed && this.listener) this.listener(ev, name);
  }
  close() {
    this.closed = true;
  }
  unref() {}
}

function makeProject() {
  const dir = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-fsj-')));
  fs.mkdirSync(path.join(dir, 'Assets', 'Scripts'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'Packages'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'ProjectSettings'), { recursive: true });
  fs.writeFileSync(path.join(dir, 'Packages', 'manifest.json'), '{"dependencies":{}}\n', 'utf8');
  fs.writeFileSync(path.join(dir, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n', 'utf8');
  return dir;
}

await runCase('watcher error triggers exponential backoff and auto-recovers on next access', async () => {
  if (process.platform !== 'win32') return 'skipped (win32 journal)';
  const proj = makeProject();
  const origWatch = fs.watch;
  const created = [];
  fs.watch = (dir, opts, listener) => {
    const w = new FakeFSWatcher(dir, opts, listener);
    created.push(w);
    return w;
  };
  try {
    enableFsJournal(true);
    fs.writeFileSync(path.join(proj, 'Assets', 'Scripts', 'Alpha.cs'), 'class Alpha {}\n', 'utf8');

    const f1 = getJournalCsFiles(proj);
    assert.ok(f1 && f1['Assets/Scripts/Alpha.cs'], 'initial walk missed Alpha.cs');
    assert.equal(created.length, 2, 'expected Assets + Packages watchers');
    const assetsWatcher = created[0];

    // Simulate watcher error (e.g. buffer overflow / EPERM)
    assetsWatcher.emit('error', Object.assign(new Error('EPERM: watch failed'), { code: 'EPERM' }));
    assert.equal(assetsWatcher.closed, true, 'dead watcher should be closed on error');

    // Immediately before 250ms backoff elapses: returns null (backoff active)
    const duringBackoff = getJournalCsFiles(proj);
    assert.equal(duringBackoff, null, 'expected null while waiting for backoff window');

    // Write a new file while watcher is detached
    fs.writeFileSync(path.join(proj, 'Assets', 'Scripts', 'Beta.cs'), 'class Beta {}\n', 'utf8');

    // Wait past 250ms backoff -> next access re-attaches watchers and re-walks
    await sleep(300);
    const recovered = getJournalCsFiles(proj);
    assert.ok(recovered, 'expected journal to auto-recover after backoff');
    assert.ok(recovered['Assets/Scripts/Alpha.cs'], 'missing Alpha.cs after recovery');
    assert.ok(recovered['Assets/Scripts/Beta.cs'], 'missing Beta.cs added during detached window');
    assert.equal(created.length, 4, 'expected 2 new watchers attached on recovery');
    return 'recovered after 250ms backoff with 2 new watchers';
  } finally {
    stopFsJournal(proj);
    enableFsJournal(false);
    fs.watch = origWatch;
    fs.rmSync(proj, { recursive: true, force: true });
  }
});

await runCase('IDE atomic save transient ENOENT/EPERM debounces without losing tracked files', async () => {
  if (process.platform !== 'win32') return 'skipped (win32 journal)';
  const proj = makeProject();
  const origWatch = fs.watch;
  const origStatSync = fs.statSync;
  const created = [];
  fs.watch = (dir, opts, listener) => {
    const w = new FakeFSWatcher(dir, opts, listener);
    created.push(w);
    return w;
  };
  try {
    enableFsJournal(true);
    const playerCs = path.join(proj, 'Assets', 'Scripts', 'Player.cs');
    fs.writeFileSync(playerCs, 'class Player { int v = 1; }\n', 'utf8');

    const f1 = getJournalCsFiles(proj);
    assert.ok(f1['Assets/Scripts/Player.cs'], 'initial Player.cs missing');
    const assetsWatcher = created[0];

    // Simulate IDE atomic save: fs.statSync throws transient EPERM on the rename event, then succeeds after 15ms
    let injectEperm = true;
    fs.statSync = function (p, ...rest) {
      if (injectEperm && String(p).toLowerCase().endsWith('player.cs')) {
        const err = new Error('EPERM: transient atomic save');
        err.code = 'EPERM';
        throw err;
      }
      return origStatSync.call(this, p, ...rest);
    };

    assetsWatcher.trigger('rename', 'Scripts\\Player.cs');
    // Immediately allow stat to succeed again and update file content
    injectEperm = false;
    fs.writeFileSync(playerCs, 'class Player { int v = 2; }\n', 'utf8');

    // Wait past the 40ms debounce timer -> verifyPendingDelete finds the file intact and updates it!
    await sleep(80);
    const f2 = getJournalCsFiles(proj);
    assert.ok(f2['Assets/Scripts/Player.cs'], 'Player.cs was lost due to transient EPERM during atomic save!');

    // Also test transient ENOENT resolved synchronously on getJournalCsFiles before 40ms timer fires
    fs.rmSync(playerCs);
    assetsWatcher.trigger('rename', 'Scripts\\Player.cs');
    // Re-create immediately before calling getJournalCsFiles
    fs.writeFileSync(playerCs, 'class Player { int v = 3; }\n', 'utf8');
    const f3 = getJournalCsFiles(proj);
    assert.ok(f3['Assets/Scripts/Player.cs'], 'Player.cs lost on transient ENOENT flush');
    const sig = getJournalSourceSig(proj);
    assert.ok(sig.includes('Assets/Scripts/Player.cs:'), 'source sig missing Player.cs');

    // Genuine deletion after debounce removes the file cleanly
    fs.rmSync(playerCs);
    assetsWatcher.trigger('rename', 'Scripts\\Player.cs');
    await sleep(80);
    const f4 = getJournalCsFiles(proj);
    assert.equal(f4['Assets/Scripts/Player.cs'], undefined, 'genuinely deleted Player.cs should be removed');
    return 'EPERM + ENOENT debounced & genuine delete removed';
  } finally {
    fs.statSync = origStatSync;
    stopFsJournals();
    enableFsJournal(false);
    fs.watch = origWatch;
    fs.rmSync(proj, { recursive: true, force: true });
  }
});

const failed = results.filter((r) => !r.ok).length;
console.log(failed ? `✘ ${failed}/${results.length} fs-journal tests failed` : `✔ ${results.length}/${results.length} fs-journal tests passed`);
process.exitCode = failed ? 1 : 0;
