// Offline unit tests for tools/worker.mjs (acquireWorkerLock / acquireWorkerLockAsync / stale eviction / junction safety)
// Run: node tools/tests/test-worker.mjs
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import {
  workerPath,
  workersRoot,
  listWorkers,
  createWorker,
  createWorkerAsync,
  workerRemove,
  sourceOf,
} from '../worker.mjs';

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

function makeProject() {
  const dir = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-worker-src-')));
  fs.mkdirSync(path.join(dir, 'Assets', 'Scripts'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'Packages'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'ProjectSettings'), { recursive: true });
  fs.writeFileSync(path.join(dir, 'Assets', 'Scripts', 'KeepMe.cs'), 'class KeepMe {}\n', 'utf8');
  fs.writeFileSync(path.join(dir, 'Packages', 'manifest.json'), '{"dependencies":{}}\n', 'utf8');
  fs.writeFileSync(path.join(dir, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n', 'utf8');
  return dir;
}

await runCase('createWorker evicts dead-PID stale lock and creates junction worker safely', async () => {
  const prevWorkers = process.env.UNITYLAB_WORKERS;
  const tmpWorkers = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-workers-root-')));
  process.env.UNITYLAB_WORKERS = tmpWorkers;
  const proj = makeProject();
  try {
    const wDir = workerPath(proj, 'w_stale');
    const lockFile = `${wDir}.lock`;
    fs.mkdirSync(path.dirname(lockFile), { recursive: true });
    // Dead PID lock
    fs.writeFileSync(lockFile, JSON.stringify({ pid: 99999999, at: Date.now() - 10000, token: 'dead-tok' }), 'utf8');

    const res = createWorker(proj, 'w_stale', { importFresh: true });
    assert.equal(res.created, true);
    assert.equal(res.library, 'import');
    assert.equal(fs.existsSync(lockFile), false, 'lock file should be released after createWorker');
    assert.equal(sourceOf(wDir).toLowerCase(), proj.toLowerCase());
    assert.equal(listWorkers(proj).length, 1);

    // Worker cannot create a nested worker
    assert.throws(() => createWorker(wDir, 'nested', { importFresh: true }), /itself a worker/i);

    // Invalid worker name rejected
    assert.throws(() => workerPath(proj, '../escape'), /invalid worker name/i);

    // Remove worker cleanly without deleting source Assets!
    const rm = await workerRemove(proj, 'w_stale');
    assert.equal(rm.ok, true, rm.note);
    assert.equal(fs.existsSync(path.join(proj, 'Assets', 'Scripts', 'KeepMe.cs')), true, 'source Assets deleted!');
    return 'dead-PID lock evicted + junction unlinked safely';
  } finally {
    if (prevWorkers === undefined) delete process.env.UNITYLAB_WORKERS;
    else process.env.UNITYLAB_WORKERS = prevWorkers;
    fs.rmSync(proj, { recursive: true, force: true });
    fs.rmSync(tmpWorkers, { recursive: true, force: true });
  }
});

await runCase('createWorkerAsync waits non-blocking on live lock, re-reads, and evicts corrupt stale lock', async () => {
  const prevWorkers = process.env.UNITYLAB_WORKERS;
  const tmpWorkers = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-workers-async-')));
  process.env.UNITYLAB_WORKERS = tmpWorkers;
  const proj = makeProject();
  try {
    // 1. Live PID lock held for 150ms -> event loop ticks while waiting
    const wDir1 = workerPath(proj, 'w_live');
    const lock1 = `${wDir1}.lock`;
    fs.mkdirSync(path.dirname(lock1), { recursive: true });
    fs.writeFileSync(lock1, JSON.stringify({ pid: process.pid, at: Date.now(), token: 'live-holder' }), 'utf8');

    let ticks = 0;
    const ticker = setInterval(() => { ticks++; }, 25);
    setTimeout(() => { try { fs.unlinkSync(lock1); } catch {} }, 140);

    const res1 = await createWorkerAsync(proj, 'w_live', { importFresh: true });
    clearInterval(ticker);
    assert.equal(res1.created, true);
    assert.ok(ticks >= 2, `event loop should not block while waiting async lock (ticks=${ticks})`);
    assert.equal(fs.existsSync(lock1), false);
    await workerRemove(proj, 'w_live');

    // 2. Corrupt lock older than 2s -> evicted immediately
    const wDir2 = workerPath(proj, 'w_corrupt');
    const lock2 = `${wDir2}.lock`;
    fs.writeFileSync(lock2, '{bad-json', 'utf8');
    const old = new Date(Date.now() - 5000);
    fs.utimesSync(lock2, old, old);

    const res2 = await createWorkerAsync(proj, 'w_corrupt', { importFresh: true });
    assert.equal(res2.created, true);
    assert.equal(fs.existsSync(lock2), false);
    await workerRemove(proj, 'w_corrupt');

    return `async lock non-blocking (ticks=${ticks}) + corrupt lock evicted`;
  } finally {
    if (prevWorkers === undefined) delete process.env.UNITYLAB_WORKERS;
    else process.env.UNITYLAB_WORKERS = prevWorkers;
    fs.rmSync(proj, { recursive: true, force: true });
    fs.rmSync(tmpWorkers, { recursive: true, force: true });
  }
});

const failed = results.filter((r) => !r.ok).length;
console.log(failed ? `✘ ${failed}/${results.length} worker tests failed` : `✔ ${results.length}/${results.length} worker tests passed`);
process.exitCode = failed ? 1 : 0;
