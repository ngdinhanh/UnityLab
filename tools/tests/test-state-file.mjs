// Kiểm không cần Unity cho B3: hai tiến trình Node cùng cộng 1.000 lần vào một trường qua updateJson -> đúng 2.000;
// khóa của tiến trình đã chết được gỡ; không còn file .tmp / .lock sót lại.
// Chạy: node tools/tests/test-state-file.mjs
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { updateJson, readJsonFile, evictStale, pidAlive } from '../state-file.mjs';

const SELF = fileURLToPath(import.meta.url);
if (process.argv[2] === '--worker') {
  const [, , , file, n] = process.argv;
  for (let i = 0; i < Number(n); i++) updateJson(file, (d) => { d.count = (d.count || 0) + 1; d.by = d.by || {}; d.by[process.pid] = (d.by[process.pid] || 0) + 1; });
  process.exit(0);
}

const results = [];
async function runCase(name, fn) {
  try {
    const detail = await fn();
    results.push({ ok: true });
    console.log(`  ✔ ${name}${detail ? ' · ' + detail : ''}`);
  } catch (e) {
    results.push({ ok: false });
    console.log(`  ✘ ${name} · ${e.message}`);
  }
}
// chạy n tiến trình, mỗi tiến trình cộng k lần; -> stderr gộp (cảnh báo "could not lock" = đã ghi không khóa)
const runWorkers = (file, procs, k) => Promise.all(Array.from({ length: procs }, () => new Promise((res, rej) => {
  const c = spawn(process.execPath, [SELF, '--worker', file, String(k)], { stdio: ['ignore', 'inherit', 'pipe'] });
  let err = '';
  c.stderr.on('data', (d) => { err += d; });
  c.on('exit', (code) => (code === 0 ? res(err) : rej(new Error('worker exit ' + code + ' ' + err.slice(0, 300)))));
}))).then((errs) => errs.join(''));

const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-state-'));
try {
  await runCase('two processes x 1,000 updateJson increments = 2,000 (no lost update)', async () => {
    const file = path.join(dir, 'counter.json');
    const t0 = Date.now();
    const err = await runWorkers(file, 2, 1000);
    const d = readJsonFile(file, null);
    assert.equal(d?.count, 2000, 'count = ' + d?.count + (err ? ' · worker stderr: ' + err.slice(0, 300) : ''));
    assert.equal(Object.values(d.by).reduce((a, b) => a + b, 0), 2000);
    const left = fs.readdirSync(dir).filter((n) => /\.(tmp|lock|stale)$/.test(n));
    assert.deepEqual(left, [], 'leftover files: ' + left.join(', '));
    return `${Date.now() - t0} ms`;
  });

  await runCase('lock left by a dead process is taken over', async () => {
    const file = path.join(dir, 'stale.json');
    fs.writeFileSync(file + '.lock', JSON.stringify({ pid: 2147483000, at: Date.now() }));
    const t0 = Date.now();
    updateJson(file, (d) => { d.ok = true; });
    assert.equal(readJsonFile(file, null)?.ok, true);
    assert.ok(Date.now() - t0 < 2000, 'took too long to take over a dead lock');
    assert.equal(fs.existsSync(file + '.lock'), false);
  });

  await runCase('fn returning a new object replaces the file; corrupt file falls back', async () => {
    const file = path.join(dir, 'replace.json');
    fs.writeFileSync(file, '{ not json');
    updateJson(file, (d) => ({ list: [...(Array.isArray(d.list) ? d.list : []), 1] }), { list: [] });
    assert.deepEqual(readJsonFile(file, null), { list: [1] });
  });

  await runCase('three processes x 150 increments = 450 (no lost update, fair under contention)', async () => {
    const file = path.join(dir, 'counter3.json');
    const err = await runWorkers(file, 3, 150);
    const d = readJsonFile(file, null);
    assert.equal(d?.count, 450, 'count = ' + d?.count + (err ? ' · worker stderr: ' + err.slice(0, 300) : ''));
  });

  await runCase('evicting a stale lock never removes a fresh lock that replaced it in between', async () => {
    const lock = path.join(dir, 'race.json.lock');
    const stale = JSON.stringify({ pid: 2147483000, at: 1, token: 'old' });
    const fresh = JSON.stringify({ pid: process.pid, at: Date.now(), token: 'new' });
    fs.writeFileSync(lock, fresh); // tiến trình khác đã gỡ khóa cũ và tạo khóa mới sau lúc ta đọc
    assert.equal(evictStale(lock, stale), false);
    assert.equal(fs.readFileSync(lock, 'utf8'), fresh, 'the fresh lock was removed or changed');
    assert.equal(evictStale(lock, fresh), true, 'the lock we actually saw must be evicted');
    assert.equal(fs.existsSync(lock), false);
    assert.deepEqual(fs.readdirSync(dir).filter((n) => n.endsWith('.stale')), []);
  });

  await runCase('lock held by a live process past the wait: updates anyway and warns on stderr', async () => {
    const file = path.join(dir, 'held.json');
    fs.writeFileSync(file + '.lock', JSON.stringify({ pid: process.pid, at: Date.now(), token: 'held' }));
    const r = spawnSync(process.execPath, [SELF, '--worker', file, '1'], { encoding: 'utf8', env: { ...process.env, UNITYLAB_LOCK_WAIT_MS: '300' } });
    assert.equal(r.status, 0, r.stderr);
    assert.match(r.stderr, /could not lock .*held\.json/);
    assert.equal(readJsonFile(file, null)?.count, 1);
    assert.equal(fs.existsSync(file + '.lock'), true, 'someone else\'s live lock must be left alone');
    fs.rmSync(file + '.lock', { force: true });
  });

  await runCase('pidAlive: own process alive, nonsense / dead PIDs not', async () => {
    assert.equal(pidAlive(process.pid), true);
    assert.equal(pidAlive(0), false);
    assert.equal(pidAlive('123'), false);
    assert.equal(pidAlive(2147483000), false);
  });
} finally {
  fs.rmSync(dir, { recursive: true, force: true });
}
const failed = results.filter((r) => !r.ok);
console.log(failed.length ? `✘ ${failed.length}/${results.length} state-file tests failed` : `✔ ${results.length}/${results.length} state-file tests passed`);
process.exitCode = failed.length ? 1 : 0;
