// Kiểm không cần Unity cho B1 + B2:
// - B2: PID trong sổ bị dùng lại cho tiến trình khác (khác tên / khác thời điểm tạo / khác dòng lệnh) thì killVerified KHÔNG dừng; đúng thì dừng.
// - B1: thư mục spare đã giao cho project (file đánh dấu claimed) không bị removeManagedDirSync / pruneOrphanOpenSpares xóa; bản chép
//   không khớp thì copyMismatch báo.
// Chạy: node tools/tests/test-safety.mjs
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';

const home = fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-safety-'));
process.env.UNITYLAB_HOME = home; // sổ máy của test nằm riêng, không đụng %LOCALAPPDATA%\UnityLab thật
const ow = await import('../orphan-workers.mjs');
const { pruneOrphanOpenSpares } = await import('../newproject.mjs');
const { copyMismatch, checkEditorLimit } = await import('../lab.mjs');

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
const alive = (pid) => { try { process.kill(pid, 0); return true; } catch { return false; } };

try {
  await runCase('B2: fake process table: reused PID (other exe / newer start time / other project) is never killed', async () => {
    const table = [
      { pid: 41001, createdMs: 1000, exe: 'C:\\Program Files\\Google\\Chrome\\chrome.exe', name: 'chrome.exe', cmd: 'chrome.exe --type=renderer' },
      { pid: 41002, createdMs: 90000, exe: 'C:\\Unity\\Editor\\Unity.exe', name: 'Unity.exe', cmd: '"C:\\Unity\\Editor\\Unity.exe" -batchmode -projectPath C:\\Games\\A' },
      { pid: 41003, createdMs: 5000, exe: 'C:\\Unity\\Editor\\Unity.exe', name: 'Unity.exe', cmd: '"C:\\Unity\\Editor\\Unity.exe" -batchmode -projectPath C:\\Games\\Other' },
      { pid: 41004, createdMs: 7000, exe: 'C:\\Program Files\\dotnet\\dotnet.exe', name: 'dotnet.exe', cmd: 'dotnet C:\\x\\HotPatch.dll serve --project C:\\Games\\A --data C:\\Games\\A\\Library\\UnityLab' },
    ];
    ow.setProcessQueryHook((ids) => table.filter((p) => ids.includes(p.pid)));
    try {
      const v = (rec, exp) => ow.verifyProcessRecord(rec, exp, table);
      assert.equal(v({ pid: 41001 }, { name: 'Unity.exe', project: 'C:\\Games\\A' }).ok, false, 'chrome reusing a Unity PID');
      assert.equal(v({ pid: 41002, startTimeMs: 2000 }, { name: 'Unity.exe', project: 'C:\\Games\\A' }).ok, false, 'newer Unity on the same PID');
      assert.equal(v({ pid: 41003 }, { name: 'Unity.exe', project: 'C:\\Games\\A' }).ok, false, 'Unity of another project');
      assert.equal(v({ pid: 41002, startTimeMs: 90500 }, { name: 'Unity.exe', project: 'C:\\Games\\A' }).ok, true, 'the recorded Unity');
      assert.equal(v({ pid: 41004 }, ow.hotPatchExpect('C:\\Games\\A\\Library\\UnityLab')).ok, true, 'HotPatch daemon of A');
      assert.equal(v({ pid: 41004 }, ow.hotPatchExpect('C:\\Games\\B\\Library\\UnityLab')).ok, false, 'HotPatch daemon of another project');
      assert.equal(v({ pid: 41999 }, { name: 'Unity.exe' }).ok, false, 'exited process');
    } finally { ow.setProcessQueryHook(null); }
    return '7 cases';
  });

  await runCase('B2: real process: a live node child recorded as a Unity Editor is NOT killed; recorded as itself it is', async () => {
    const child = spawn(process.execPath, ['-e', 'setTimeout(() => {}, 60000)'], { stdio: 'ignore' });
    await sleep(300);
    try {
      const ident = ow.processIdentity(child.pid);
      assert.ok(ident.startTimeMs, 'could not read the process start time');
      const wrong = ow.killVerified([{ pid: child.pid, ...ident }], { name: 'Unity.exe', project: 'C:\\Games\\A' });
      assert.deepEqual(wrong.killed, []);
      await sleep(200);
      assert.ok(alive(child.pid), 'the node child was killed although it is not a Unity Editor');
      const stale = ow.killVerified([{ pid: child.pid, startTimeMs: ident.startTimeMs - 60000 }], { name: 'node.exe' });
      assert.deepEqual(stale.killed, [], 'killed a process whose start time does not match the record');
      const right = ow.killVerified([{ pid: child.pid, ...ident }], { name: 'node.exe' });
      assert.deepEqual(right.killed, [child.pid]);
      for (let i = 0; i < 30 && alive(child.pid); i++) await sleep(100);
      assert.equal(alive(child.pid), false, 'verified process was not stopped');
      return `pid ${child.pid}`;
    } finally { try { child.kill(); } catch { /* */ } }
  });

  await runCase('B1: a spare folder handed to a project is never deleted by removeManagedDirSync', async () => {
    const dir = path.join(home, 'spares', 'open-6000.3-claimed');
    fs.mkdirSync(path.join(dir, 'Assets'), { recursive: true });
    fs.writeFileSync(path.join(dir, 'Assets', 'Game.cs'), 'class Game {}');
    ow.writeOwnerMark(dir, { kind: 'open-spare', state: 'claimed', project: 'C:\\Games\\Renamed' });
    const r = ow.removeManagedDirSync(dir);
    assert.equal(r.ok, false);
    assert.ok(r.kept && /never deletes it/.test(r.error), r.error);
    assert.ok(fs.existsSync(path.join(dir, 'Assets', 'Game.cs')), 'claimed folder content was deleted');
    const stranded = ow.strandedClaimedSpares(path.join(home, 'spares'));
    assert.ok(stranded.some((s) => s.dir === dir), 'lab ps would not report the stranded folder');
    return 'kept + reported';
  });

  await runCase('B1: open-spares.json lost -> pruneOrphanOpenSpares removes an unclaimed open-* but keeps the claimed one', async () => {
    const spares = path.join(home, 'spares');
    const unclaimed = path.join(spares, 'open-6000.3-orphan');
    fs.mkdirSync(path.join(unclaimed, 'Assets'), { recursive: true });
    const res = pruneOrphanOpenSpares('6000.3');
    assert.ok(fs.existsSync(path.join(spares, 'open-6000.3-claimed', 'Assets', 'Game.cs')), 'claimed spare deleted by prune');
    assert.equal(fs.existsSync(unclaimed), false, 'unclaimed orphan spare was not cleaned');
    assert.ok((res.kept || []).some((k) => /claimed/.test(k.dir)), 'prune did not report the kept folder');
    return `removed ${res.removed.length}, kept ${res.kept.length}`;
  });

  await runCase('B1: copyMismatch finds a missing / truncated file and a changed ProjectSettings file', async () => {
    const src = path.join(home, 'cp-src'), dst = path.join(home, 'cp-dst');
    for (const d of [src, dst]) {
      fs.mkdirSync(path.join(d, 'Assets', 'Scripts'), { recursive: true });
      fs.mkdirSync(path.join(d, 'ProjectSettings'), { recursive: true });
      fs.mkdirSync(path.join(d, 'Packages'), { recursive: true });
      fs.writeFileSync(path.join(d, 'Assets', 'Scripts', 'A.cs'), 'class A {}');
      fs.writeFileSync(path.join(d, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n');
      fs.writeFileSync(path.join(d, 'Packages', 'manifest.json'), '{"dependencies":{}}');
    }
    assert.equal(copyMismatch(src, dst), null, 'identical copies reported as different');
    fs.writeFileSync(path.join(src, 'Assets', 'Scripts', 'B.cs'), 'class B {}');
    assert.match(copyMismatch(src, dst) || '', /B\.cs missing/);
    fs.writeFileSync(path.join(dst, 'Assets', 'Scripts', 'B.cs'), 'class');
    assert.match(copyMismatch(src, dst) || '', /different size/);
    fs.writeFileSync(path.join(dst, 'Assets', 'Scripts', 'B.cs'), 'class B {}');
    fs.writeFileSync(path.join(dst, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f2\n');
    assert.match(copyMismatch(src, dst) || '', /differs/);
    return '3 mismatches detected';
  });

  await runCase('editor limit: records whose PID now belongs to another process do not count (and are dropped)', async () => {
    const kids = [0, 1].map(() => spawn(process.execPath, ['-e', 'setTimeout(() => {}, 60000)'], { stdio: 'ignore' }));
    await sleep(300);
    const procsFile = path.join(home, 'processes.json');
    try {
      // hai bản ghi "Editor" mà PID là tiến trình node đang sống (như PID của Editor cũ được Windows cấp lại)
      fs.writeFileSync(procsFile, JSON.stringify(kids.map((k, i) => ({ pid: k.pid, project: `C:\\Games\\Old${i}`, role: 'editor', started: new Date().toISOString() }))));
      checkEditorLimit('C:\\Games\\New'); // ném lỗi "already runs 2 headless Editor(s)" nếu còn đếm
      const left = JSON.parse(fs.readFileSync(procsFile, 'utf8'));
      assert.equal(left.length, 0, 'stale records kept: ' + JSON.stringify(left));
    } finally { for (const k of kids) { try { k.kill(); } catch { /* */ } } }
    return '2 reused PIDs ignored';
  });

  await runCase('CLI server request (ctx.remote): UNITYLAB_* / UNITY_* only from the caller; callerEnv() returns the merged env', async () => {
    const { reqStore, callerEnv } = await import('../reqctx.mjs');
    process.env.UNITYLAB_TEST_LEAK = 'server-value';
    try {
      reqStore.run({ remote: true, env: { UNITYLAB_ANALYZE: '0' } }, () => {
        assert.equal(callerEnv('UNITYLAB_TEST_LEAK'), undefined, 'server env leaked into a remote request');
        assert.equal(callerEnv('UNITYLAB_ANALYZE'), '0');
        assert.equal(callerEnv('PATH'), process.env.PATH, 'non-UnityLab variables still come from the process');
        const all = callerEnv();
        assert.equal(all.UNITYLAB_ANALYZE, '0');
        assert.equal(all.UNITYLAB_TEST_LEAK, undefined);
      });
      reqStore.run({ env: process.env }, () => assert.equal(callerEnv('UNITYLAB_TEST_LEAK'), 'server-value')); // lệnh chạy trực tiếp
      assert.equal(callerEnv().UNITYLAB_TEST_LEAK, 'server-value');
    } finally { delete process.env.UNITYLAB_TEST_LEAK; }
  });

  await runCase('shared Editor turn: a live holder with a late heartbeat keeps the turn; a dead holder loses it', async () => {
    const { readSharedLease, STALE_LEASE_MS } = await import('../shared.mjs');
    const data = path.join(home, 'lease-proj');
    const file = path.join(data, 'shared', 'lease.json');
    fs.mkdirSync(path.dirname(file), { recursive: true });
    const old = new Date(Date.now() - 10000); // event loop của người giữ bị chặn 10 s
    fs.writeFileSync(file, JSON.stringify({ pid: process.pid, session: 'a', cmd: 'compile', since: Date.now() - 10000 }));
    fs.utimesSync(file, old, old);
    assert.equal(readSharedLease(() => data, 'P').stale, false, 'live holder lost the turn after a 10 s heartbeat gap');
    const veryOld = new Date(Date.now() - STALE_LEASE_MS - 1000);
    fs.utimesSync(file, veryOld, veryOld);
    assert.equal(readSharedLease(() => data, 'P').stale, true, 'heartbeat silent for longer than STALE_LEASE_MS must be stale');
    fs.writeFileSync(file, JSON.stringify({ pid: 2147483000, session: 'b', cmd: 'compile', since: Date.now() }));
    assert.equal(readSharedLease(() => data, 'P').stale, true, 'dead holder must be stale at once');
  });

  await runCase('spawnOutside: falls back to a plain spawn only when Windows surely did not start the process', async () => {
    const { interpretWmiResult, resolveExe } = await import('../spawn-outside.mjs');
    assert.deepEqual(interpretWmiResult('creating\r\n4242\r\n', null), { pid: 4242 });
    assert.deepEqual(interpretWmiResult('creating\r\nerror 9\r\n', null), { fallback: true }); // Create trả mã lỗi: chưa tạo
    assert.deepEqual(interpretWmiResult('', Object.assign(new Error('x'), { status: 1 })), { fallback: true }); // lỗi trước bước Create
    assert.deepEqual(interpretWmiResult('', Object.assign(new Error('x'), { code: 'ENOENT' })), { fallback: true });
    // đã tới bước Create rồi hết giờ / kết quả hỏng: không chắc -> báo lỗi, KHÔNG spawn thêm (hai Unity cho một project)
    assert.throws(() => interpretWmiResult('creating\r\n', Object.assign(new Error('t'), { code: 'ETIMEDOUT', killed: true })), /could not confirm/);
    assert.throws(() => interpretWmiResult('', Object.assign(new Error('t'), { killed: true, signal: 'SIGTERM' })), /could not confirm/);
    assert.throws(() => interpretWmiResult('creating\r\ngarbage', null), /could not confirm/);
    if (process.platform === 'win32') assert.match(resolveExe('node', { PATH: path.dirname(process.execPath), PATHEXT: '.EXE' }), /node\.exe$/i);
  });

  await runCase('dialogs: button / title text with quotes (also curly ‘ ’) cannot break or inject into the PowerShell script', async () => {
    if (process.platform !== 'win32') return 'skipped (Windows only)';
    const { runDialogScript, pressDialog } = await import('../dialogs.mjs');
    const marker = path.join(home, 'pwned.txt');
    const evil = `x’; Set-Content -LiteralPath '${marker}' -Value 1; ’ ' " \` $(Set-Content -LiteralPath '${marker}' -Value 2)`;
    const r = await runDialogScript([process.pid], evil, evil);
    assert.deepEqual(r, { dialogs: [], pressed: null });
    assert.equal(fs.existsSync(marker), false, 'text in the button name ran as PowerShell');
    assert.deepEqual(await pressDialog([process.pid], 'Don’t Save'), { ok: false, error: 'no dialog is open' });
    assert.ok(fs.readdirSync(path.join(home, 'cache')).some((n) => /^dialogs-.*\.dll$/.test(n)), 'the C# helper was not cached as a DLL');
  });
} finally {
  fs.rmSync(home, { recursive: true, force: true });
}

const failed = results.filter((r) => !r.ok);
console.log(failed.length ? `✘ ${failed.length}/${results.length} safety tests failed` : `✔ ${results.length}/${results.length} safety tests passed`);
process.exitCode = failed.length ? 1 : 0;
