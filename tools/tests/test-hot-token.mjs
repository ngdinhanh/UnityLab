// Kiểm không cần Unity cho B10: cổng daemon vá nóng đòi token (ghi trong hotpatch.json) cho mọi lệnh trừ ping / warm.
// Chạy: node tools/tests/test-hot-token.mjs
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import assert from 'node:assert/strict';
import { hotDaemon, hotPost, dataDir } from '../client.mjs';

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
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-token-'));
fs.mkdirSync(path.join(dir, 'Assets', 'UnityLab'), { recursive: true });
fs.mkdirSync(path.join(dir, 'ProjectSettings'));
fs.writeFileSync(path.join(dir, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n');
fs.mkdirSync(path.join(dir, 'Library', 'UnityLab'), { recursive: true });

// gọi thẳng, không qua hotPost (hotPost tự gắn token)
async function raw(port, op, headers = {}) {
  const res = await fetch(`http://127.0.0.1:${port}/${op}`, { method: 'POST', headers: { 'Content-Type': 'application/json', ...headers }, body: '{}' });
  return { status: res.status, data: await res.json().catch(() => ({})) };
}

let port = null;
try {
  await runCase('daemon writes a token into hotpatch.json', async () => {
    port = await hotDaemon(dir);
    assert.ok(port, 'could not start a daemon');
    const st = JSON.parse(fs.readFileSync(path.join(dataDir(dir), 'hotpatch.json'), 'utf8'));
    assert.match(st.token ?? '', /^[0-9a-f]{32}$/, 'token: ' + st.token);
    return 'port ' + port;
  });
  await runCase('requests without the token are refused (401), ping is not', async () => {
    assert.equal((await raw(port, 'ping')).status, 200);
    for (const op of ['resetchain', 'autoapply', 'quit']) {
      const r = await raw(port, op);
      assert.equal(r.status, 401, `${op} without token: HTTP ${r.status}`);
      assert.equal(r.data.code, 'hotpatch_token');
      const w = await raw(port, op, { 'X-HotPatch-Token': '0'.repeat(32) });
      assert.equal(w.status, 401, `${op} with a wrong token: HTTP ${w.status}`);
    }
    assert.equal((await raw(port, 'ping')).status, 200, 'daemon must still run after refused quit');
    return 'resetchain, autoapply, quit';
  });
  await runCase('hotPost sends the token from hotpatch.json', async () => {
    const r = await hotPost(port, 'resetchain', {}, 5000);
    assert.notEqual(r.ok, false, JSON.stringify(r));
  });
} finally {
  if (port) await hotPost(port, 'quit', {}, 2000).catch(() => {});
  await sleep(500);
  fs.rmSync(dir, { recursive: true, force: true });
}

const failed = results.filter((r) => !r.ok);
console.log(failed.length ? `✘ ${failed.length}/${results.length} hot-token tests failed` : `✔ ${results.length}/${results.length} hot-token tests passed`);
process.exitCode = failed.length ? 1 : 0;
