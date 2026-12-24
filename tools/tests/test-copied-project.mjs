// Kiểm không cần Unity cho B18: project bị chép nguyên thư mục (kể cả Library/UnityLab) không dùng daemon vá nóng, lượt giữ Editor
// dùng chung hay mốc vá nóng của project gốc.
// Chạy: node tools/tests/test-copied-project.mjs
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import assert from 'node:assert/strict';
import { hotDaemon, hotPost, ensureDataDirOwner, dataDir } from '../client.mjs';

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

const made = []; // mọi project giả: xóa hết ở cuối (sau khi tắt daemon đang giữ file trong đó)
function fakeProject(tag) {
  const dir = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), `unitylab-${tag}-`)));
  made.push(dir);
  fs.mkdirSync(path.join(dir, 'Assets', 'UnityLab'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'ProjectSettings'));
  fs.writeFileSync(path.join(dir, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n');
  fs.mkdirSync(path.join(dir, 'Library', 'UnityLab'), { recursive: true });
  return dir;
}

const orig = fakeProject('orig');
const copy = fakeProject('copy');
const ports = [];
try {
  await runCase('client does not reuse the hot-patch daemon of the project it was copied from', async () => {
    const pOrig = await hotDaemon(orig);
    assert.ok(pOrig, 'could not start a daemon for the original project');
    ports.push(pOrig);
    // bản chép mang theo hotpatch.json của project gốc
    fs.copyFileSync(path.join(dataDir(orig), 'hotpatch.json'), path.join(dataDir(copy), 'hotpatch.json'));
    const reused = await hotDaemon(copy, { start: false });
    assert.equal(reused, null, 'copied project reused the original daemon on port ' + reused);
    const pCopy = await hotDaemon(copy);
    assert.ok(pCopy && pCopy !== pOrig, 'copied project did not get its own daemon');
    ports.push(pCopy);
    const ping = await hotPost(pCopy, 'ping', {});
    assert.equal(path.resolve(ping.project).toLowerCase(), path.resolve(copy).toLowerCase());
    const pingOrig = await hotPost(pOrig, 'ping', {}).catch(() => null);
    assert.ok(pingOrig?.ok, 'the original daemon must keep running');
    return `orig ${pOrig}, copy ${pCopy}`;
  });

  await runCase('a junction to the same folder (new project from an open spare) is the same project: keeps daemon and data', async () => {
    const link = orig + '-junction';
    fs.symlinkSync(orig, link, 'junction');
    try {
      const d = dataDir(orig);
      fs.writeFileSync(path.join(d, 'project-path.txt'), orig + '\n');
      fs.mkdirSync(path.join(d, 'shared'), { recursive: true });
      fs.writeFileSync(path.join(d, 'shared', 'lease.json'), '{}');
      ensureDataDirOwner(link);
      assert.ok(fs.existsSync(path.join(d, 'shared', 'lease.json')), 'junction project wiped the shared lease of its own folder');
      assert.ok(fs.existsSync(path.join(d, 'hotpatch.json')), 'junction project removed the daemon pointer of its own folder');
      const p = await hotDaemon(link, { start: false });
      assert.equal(p, ports[0], 'junction project must reuse the daemon of the folder it points to');
      return `reused port ${p}`;
    } finally {
      fs.rmSync(link, { recursive: false, force: true });
    }
  });

  await runCase('daemon clears hot-patch baselines recorded for another project path', async () => {
    const copy2 = fakeProject('copy2');
    const base = path.join(dataDir(copy2), 'hotpatch-base');
    fs.mkdirSync(base, { recursive: true });
    fs.writeFileSync(path.join(base, '_project.txt'), orig + '\n');
    fs.writeFileSync(path.join(base, 'Assembly-CSharp.json'), '{"stale": true}');
    fs.writeFileSync(path.join(base, '_chain.json'), '{"lastSeq":1,"lastOrder":1,"chainOrder":0,"activeSlots":{},"revertAdapters":{}}');
    const p = await hotDaemon(copy2);
    assert.ok(p, 'daemon did not start');
    ports.push(p);
    assert.equal(fs.existsSync(path.join(base, 'Assembly-CSharp.json')), false, 'stale baseline kept');
    assert.equal(fs.existsSync(path.join(base, '_chain.json')), false, 'stale chain state kept');
    assert.equal(fs.readFileSync(path.join(base, '_project.txt'), 'utf8').trim().toLowerCase(), path.resolve(copy2).toLowerCase());
    return 'baselines + chain state removed';
  });

  await runCase('first command in a copied project drops the shared-turn lease, background-compile marker and daemon pointer', async () => {
    const copy3 = fakeProject('copy3');
    const d = dataDir(copy3);
    fs.writeFileSync(path.join(d, 'project-path.txt'), orig + '\n');
    fs.mkdirSync(path.join(d, 'shared', 'queue'), { recursive: true });
    fs.writeFileSync(path.join(d, 'shared', 'lease.json'), JSON.stringify({ holder: 'other-session', pid: process.pid }));
    fs.writeFileSync(path.join(d, 'bg-compile.json'), '{}');
    fs.writeFileSync(path.join(d, 'hotpatch.json'), '{"port": 1}');
    fs.mkdirSync(path.join(d, 'hotpatch'), { recursive: true });
    fs.writeFileSync(path.join(d, 'hotpatch', 'Assembly-CSharp.json'), '{}');
    ensureDataDirOwner(copy3);
    for (const n of ['shared', 'bg-compile.json', 'hotpatch.json']) assert.equal(fs.existsSync(path.join(d, n)), false, n + ' kept');
    assert.ok(fs.existsSync(path.join(d, 'hotpatch', 'Assembly-CSharp.json')), 'saved hot patches must be kept');
    const slash = (s) => s.replace(/\\/g, '/').toLowerCase();
    assert.equal(slash(fs.readFileSync(path.join(d, 'project-path.txt'), 'utf8').trim()), slash(path.resolve(copy3)));
    // cùng đường dẫn thì không đụng gì
    fs.mkdirSync(path.join(d, 'shared'), { recursive: true });
    fs.writeFileSync(path.join(d, 'shared', 'lease.json'), '{}');
    ensureDataDirOwner(copy3);
    assert.ok(fs.existsSync(path.join(d, 'shared', 'lease.json')), 'same project must keep its lease');
    fs.rmSync(copy3, { recursive: true, force: true });
    return 'stale state removed, saved patches kept';
  });
} finally {
  for (const p of ports) await hotPost(p, 'quit', {}, 2000).catch(() => {});
  await sleep(500);
  for (const d of made) { try { fs.rmSync(d, { recursive: true, force: true }); } catch { /* daemon chưa nhả file */ } }
}

const failed = results.filter((r) => !r.ok);
console.log(failed.length ? `✘ ${failed.length}/${results.length} copied-project tests failed` : `✔ ${results.length}/${results.length} copied-project tests passed`);
process.exitCode = failed.length ? 1 : 0;
