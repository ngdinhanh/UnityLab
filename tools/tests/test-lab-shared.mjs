// Offline unit tests for tools/lab.mjs, tools/shared.mjs, and tools/spawn-outside.mjs
// Run: node tools/tests/test-lab-shared.mjs
import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import {
  copyMismatch, finalizeJunction, writeOpenSpares, updateOpenSpares,
  leaseInfo, queueInfo, holdLab, letGoLab, readCurrent, writeState,
  applySession, writeBack,
} from '../lab.mjs';
import {
  callNeedsExclusiveTurn, extractErrorFile, classifyCompileErrors, recordSessionSources,
} from '../shared.mjs';
import { interpretFastBreakawayResult, dedupeEnv } from '../spawn-outside.mjs';
import { dataDir } from '../client/core.mjs';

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

function makeUnityProject(dir) {
  fs.mkdirSync(path.join(dir, 'Assets', 'Scripts'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'Packages'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'ProjectSettings'), { recursive: true });
  fs.mkdirSync(path.join(dir, 'Library', 'UnityLab', 'lab'), { recursive: true });
  fs.writeFileSync(path.join(dir, 'Packages', 'manifest.json'), '{"dependencies":{}}\n', 'utf8');
  fs.writeFileSync(path.join(dir, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n', 'utf8');
}

function gitCmd(cwd, args) {
  return execFileSync('git', ['-C', cwd, ...args], {
    encoding: 'utf8',
    env: {
      ...process.env,
      GIT_AUTHOR_NAME: 'Test',
      GIT_AUTHOR_EMAIL: 'test@example.com',
      GIT_COMMITTER_NAME: 'Test',
      GIT_COMMITTER_EMAIL: 'test@example.com',
    },
    windowsHide: true,
  }).trim();
}

await runCase('lab.mjs: root-exact copyMismatch & robocopy exclusion semantics preserve Assets/Library', async () => {
  const tmp = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-robocopy-')));
  const src = path.join(tmp, 'src');
  const dst = path.join(tmp, 'dst');
  try {
    makeUnityProject(src);
    makeUnityProject(dst);
    // Root Library/Temp/Logs differ or are absent in dst (excluded at root)
    fs.writeFileSync(path.join(src, 'Library', 'BigCache.bin'), 'cache-bytes', 'utf8');
    fs.mkdirSync(path.join(src, 'Temp'), { recursive: true });
    fs.writeFileSync(path.join(src, 'Temp', 'scratch.tmp'), 'tmp', 'utf8');
    // Assets/Library MUST NOT be excluded!
    fs.mkdirSync(path.join(src, 'Assets', 'Library'), { recursive: true });
    fs.writeFileSync(path.join(src, 'Assets', 'Library', 'keep.asset'), 'important', 'utf8');

    const bad = copyMismatch(src, dst);
    assert.ok(bad && /Assets[\\/]Library[\\/]keep\.asset/i.test(bad), `expected Assets/Library mismatch, got: ${bad}`);

    fs.mkdirSync(path.join(dst, 'Assets', 'Library'), { recursive: true });
    fs.writeFileSync(path.join(dst, 'Assets', 'Library', 'keep.asset'), 'important', 'utf8');
    assert.equal(copyMismatch(src, dst), null, 'root Library/Temp must be ignored when Assets/Library matches');

    // Verify finalizeJunction cross-dir fallback (via junction registered in open-spares) skips only root Library/Temp/Logs/obj/.git
    const realSpare = path.join(tmp, 'spare-real');
    const juncDest = path.join(tmp, 'proj-junction');
    makeUnityProject(realSpare);
    fs.mkdirSync(path.join(realSpare, 'Assets', 'Library'), { recursive: true });
    fs.writeFileSync(path.join(realSpare, 'Assets', 'Library', 'sub.txt'), 'ok', 'utf8');
    fs.writeFileSync(path.join(realSpare, 'Library', 'UnityLab', 'bridge.json'), '{}', 'utf8');
    fs.symlinkSync(realSpare, juncDest, 'junction');
    const jKey = juncDest.toLowerCase();
    updateOpenSpares((st) => {
      st.junctions[jKey] = { project: juncDest, realPath: realSpare };
    });
    try {
      const fin = await finalizeJunction(juncDest);
      assert.equal(fin.finalized, true);
      assert.equal(fs.readFileSync(path.join(juncDest, 'Assets', 'Library', 'sub.txt'), 'utf8'), 'ok');
      assert.equal(fs.existsSync(path.join(juncDest, 'Library', 'UnityLab', 'bridge.json')), false, 'runtime bridge.json should be cleaned');
    } finally {
      updateOpenSpares((st) => { delete st.junctions[jKey]; });
    }
    return 'Assets/Library preserved + finalizeJunction verified';
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
  }
});

await runCase('lab.mjs: writeBack preserves overlay hashes/removed & dirty=false and cleans temp CODE', async () => {
  const tmp = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-wb-')));
  const lab = path.join(tmp, 'lab');
  const wt = path.join(tmp, 'wt');
  try {
    makeUnityProject(lab);
    fs.writeFileSync(path.join(lab, 'Assets', 'Base.txt'), 'v1\n', 'utf8');
    fs.writeFileSync(path.join(lab, 'Assets', 'Scripts', 'Base.cs'), 'class Base { int a = 1; }\n', 'utf8');
    gitCmd(lab, ['init']);
    gitCmd(lab, ['add', 'Assets', 'Packages', 'ProjectSettings']);
    gitCmd(lab, ['commit', '-m', 'init']);
    const baseSha = gitCmd(lab, ['rev-parse', 'HEAD']);
    gitCmd(lab, ['worktree', 'add', '-b', 'feat', wt]);

    // Session has an existing overlay file Assets/SessionOnly.txt
    fs.writeFileSync(path.join(wt, 'Assets', 'SessionOnly.txt'), 'mine\n', 'utf8');
    fs.writeFileSync(path.join(lab, 'Assets', 'SessionOnly.txt'), 'mine\n', 'utf8');

    const sDir = path.join(lab, 'Library', 'UnityLab', 'lab');
    fs.mkdirSync(sDir, { recursive: true });
    fs.writeFileSync(path.join(sDir, 'current.json'), JSON.stringify({
      session: 'sess1',
      dirty: false,
      overlay: { key: 'k0', files: 1, hashes: { 'Assets/SessionOnly.txt': 'keep-me' }, removed: [] },
    }), 'utf8');

    // Unity writes an asset, a temp .cs file (not in base), and modifies base .cs in lab
    fs.writeFileSync(path.join(lab, 'Assets', 'SavedFromLab.mat'), 'matdata\n', 'utf8');
    fs.writeFileSync(path.join(lab, 'Assets', 'Scripts', 'TempEval.cs'), 'class TempEval {}\n', 'utf8');
    fs.writeFileSync(path.join(lab, 'Assets', 'Scripts', 'Base.cs'), 'class Base { int a = 999; }\n', 'utf8');

    const store = {
      session: {
        id: 'sess1',
        root: wt,
        top: wt,
        lab,
        entry: { labTop: lab, sub: '', base: baseSha, lab },
      },
      changed: new Set(['Assets/SavedFromLab.mat', 'Assets/Scripts/TempEval.cs', 'Assets/Scripts/Base.cs']),
      notes: [],
      lastWatchEventAt: Date.now() - 50,
    };
    await writeBack(store);

    assert.equal(fs.readFileSync(path.join(wt, 'Assets', 'SavedFromLab.mat'), 'utf8'), 'matdata\n');
    assert.equal(fs.existsSync(path.join(lab, 'Assets', 'Scripts', 'TempEval.cs')), false, 'temp non-base CODE must be removed from lab');
    assert.equal(fs.readFileSync(path.join(lab, 'Assets', 'Scripts', 'Base.cs'), 'utf8').replace(/\r\n/g, '\n'), 'class Base { int a = 1; }\n', 'base CODE must be restored in lab');

    const cur = readCurrent(lab);
    assert.equal(cur.dirty, false, 'dirty=false must be preserved by writeBack');
    assert.equal(cur.overlay.hashes['Assets/SessionOnly.txt'], 'keep-me', 'existing overlay hash must be preserved');
    assert.ok(cur.overlay.hashes['Assets/SavedFromLab.mat'], 'written asset must have updated overlay hash');
    assert.ok(Array.isArray(cur.overlay.removed));
    return 'delta hashes preserved, dirty=false kept, temp CODE cleaned';
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
  }
});

await runCase('lab.mjs: dead-PID lease eviction & !cur.dirty MCP overlay skip', async () => {
  const tmp = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-lease-')));
  const lab = path.join(tmp, 'lab');
  const wt = path.join(tmp, 'wt');
  let refreshCount = 0;
  let hotpatchCount = 0;
  const server = http.createServer((req, res) => {
    const u = (req.url || '').split('?')[0];
    req.on('data', () => {});
    req.on('end', () => {
      res.setHeader('Content-Type', 'application/json');
      if (u === '/status') {
        res.end(JSON.stringify({ ok: true, processId: process.pid, domain: 1, codeVersion: '1.0.2', isCompiling: false, isUpdating: false, isPlaying: false }));
      } else if (u === '/refresh') {
        refreshCount++;
        res.end(JSON.stringify({ ok: true }));
      } else if (u === '/hotpatch') {
        hotpatchCount++;
        res.end(JSON.stringify({ ok: true, methods: [] }));
      } else {
        res.end(JSON.stringify({ ok: true }));
      }
    });
  });
  await new Promise((r) => server.listen(0, '127.0.0.1', r));
  try {
    makeUnityProject(lab);
    gitCmd(lab, ['init']);
    gitCmd(lab, ['add', 'Packages', 'ProjectSettings']);
    gitCmd(lab, ['commit', '-m', 'init']);
    const baseSha = gitCmd(lab, ['rev-parse', 'HEAD']);
    gitCmd(lab, ['worktree', 'add', '-b', 'feat-lease', wt]);
    fs.writeFileSync(path.join(lab, 'Library', 'UnityLab', 'bridge.json'), JSON.stringify({ port: server.address().port, processId: process.pid, codeVersion: '1.0.2' }), 'utf8');
    fs.writeFileSync(path.join(lab, 'Library', 'UnityLab', 'token.txt'), 'tok\n', 'utf8');

    const ldir = path.join(lab, 'Library', 'UnityLab', 'lab');
    const qdir = path.join(ldir, 'queue');
    fs.mkdirSync(qdir, { recursive: true });
    // Dead PID in lease.json & dead PID ticket in queue
    const deadPid = 9999999;
    fs.writeFileSync(path.join(ldir, 'lease.json'), JSON.stringify({ session: 'dead-sess', pid: deadPid, since: Date.now() }), 'utf8');
    fs.writeFileSync(path.join(qdir, `000000000000001-${deadPid}-dead-abc`), JSON.stringify({ pid: deadPid }), 'utf8');

    const info = leaseInfo(lab);
    assert.equal(info.alive, false);
    assert.equal(info.stale, true);
    assert.deepEqual(queueInfo(lab), [], 'dead-PID ticket must be filtered from queueInfo');

    const sData = path.join(tmp, 'sdata');
    fs.mkdirSync(sData, { recursive: true });
    const entry = { lab, labTop: lab, sub: '', base: baseSha };
    const sess = { id: 's-live', root: wt, top: wt, lab, entry, data: sData, watching: true, overlayDirty: false };
    writeState(sess, {});

    // holdLab should evict dead-PID lease immediately
    const holdStore = await holdLab(entry, 'test-hold');
    try {
      const liveLease = leaseInfo(lab);
      assert.equal(liveLease.pid, process.pid, 'holdLab should have evicted dead-PID lease and acquired it');

      const appStore = { ...holdStore, session: sess };
      // !cur.dirty MCP fast path: matching session + !cur.dirty + watching + !overlayDirty -> skips refresh!
      const labDomain = process.pid * 1000000 + 1;
      fs.writeFileSync(path.join(ldir, 'current.json'), JSON.stringify({
        session: 's-live', patchKey: 'none', labDomain, dirty: false,
        overlay: { key: 'empty', files: 0, hashes: {}, removed: [] },
      }), 'utf8');
      await applySession(appStore);
      assert.equal(refreshCount, 0, '!cur.dirty + watching + !overlayDirty must skip /refresh');
      assert.equal(hotpatchCount, 0, 'matching patchKey & labDomain must skip /hotpatch');

      // Now dirty=true -> must restore/refresh!
      appStore.applied = null;
      fs.writeFileSync(path.join(ldir, 'current.json'), JSON.stringify({
        session: 's-live', patchKey: 'none', labDomain, dirty: true,
        overlay: { key: 'k1', files: 1, hashes: {}, removed: [] },
      }), 'utf8');
      await applySession(appStore);
      assert.ok(refreshCount >= 1, 'dirty=true must trigger restoreLab + /refresh');
    } finally {
      await letGoLab(holdStore);
    }
    return 'dead-PID lease evicted + !cur.dirty MCP skip + dirty=true refresh verified';
  } finally {
    server.closeAllConnections?.();
    await new Promise((r) => server.close(r));
    fs.rmSync(tmp, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
  }
});

await runCase('shared.mjs: callNeedsExclusiveTurn, Windows case-insensitive extractErrorFile/classify, and custom .asmdef detection', async () => {
  // 1. callNeedsExclusiveTurn (opts.body wrapper)
  assert.equal(callNeedsExclusiveTurn('edit', { body: { save: false } }), true, 'edit always mutates scene/prefab -> exclusive');
  assert.equal(callNeedsExclusiveTurn('edit', { body: { save: true } }), true);
  assert.equal(callNeedsExclusiveTurn('set', { body: { save: false } }), true, 'set always mutates scene/prefab -> exclusive');
  assert.equal(callNeedsExclusiveTurn('recorder', { body: { clear: true } }), true, 'recorder --clear needs exclusive turn');
  assert.equal(callNeedsExclusiveTurn('recorder', { body: { frames: 20 } }), false, 'recorder read-only does not need exclusive turn');
  assert.equal(callNeedsExclusiveTurn('watch', { body: { cancel: true } }), false, 'watch cancel exempt');
  assert.equal(callNeedsExclusiveTurn('watch', { body: { read: true } }), false, 'watch read exempt');
  assert.equal(callNeedsExclusiveTurn('watch', { body: { watch: ['Player'] } }), true);
  assert.equal(callNeedsExclusiveTurn('trace', { body: { action: 'stop' } }), false, 'trace stop exempt');
  assert.equal(callNeedsExclusiveTurn('trace', { body: { action: 'read' } }), false, 'trace read exempt');
  assert.equal(callNeedsExclusiveTurn('trace', { body: { method: 'Foo.Bar' } }), true);
  assert.equal(callNeedsExclusiveTurn('profile', { body: { read: true } }), false, 'profile read exempt');
  assert.equal(callNeedsExclusiveTurn('profile', { body: { frames: 60 } }), true);
  assert.equal(callNeedsExclusiveTurn('status', {}), false);
  assert.equal(callNeedsExclusiveTurn('cmd', { body: { cmd: 'play' } }), true);
  assert.equal(callNeedsExclusiveTurn('cmd', { body: { cmd: 'logs' } }), false);

  // 2. Windows case-insensitive extractErrorFile & classifyCompileErrors
  const rel = extractErrorFile('c:\\GAME\\Proj\\assets\\scripts\\Player.cs(14,2): error CS1002: ; expected', 'C:\\Game\\Proj');
  assert.equal(rel, 'assets/scripts/Player.cs');

  const tmp = fs.realpathSync.native(fs.mkdtempSync(path.join(os.tmpdir(), 'unitylab-shared-')));
  try {
    makeUnityProject(tmp);
    const ddFn = dataDir;
    const shDir = path.join(ddFn(tmp), 'shared');
    fs.mkdirSync(shDir, { recursive: true });
    // Stored owner has PascalCase key; error line has lowercase on Windows
    fs.writeFileSync(path.join(shDir, 'cs-mtimes.json'), JSON.stringify({
      files: { 'Assets/Scripts/Other.cs': { owner: 'sess-other', mtimeMs: 1, size: 1 } },
    }), 'utf8');
    const cls = classifyCompileErrors(
      ddFn, tmp,
      [process.platform === 'win32'
        ? `${tmp.toLowerCase()}\\assets\\scripts\\other.cs(1,1): error CS0103: nope`
        : `${tmp}/Assets/Scripts/Other.cs(1,1): error CS0103: nope`],
      'sess-mine'
    );
    assert.equal(cls.anyForeign, true);
    assert.equal(cls.allForeign, true);
    assert.match(cls.summaryNote || '', /sess-other/);

    // 3. Custom .asmdef detection via syncScriptOwners -> newestScriptAssemblyMtime -> collectProjectAssemblyDlls
    // When Assembly-CSharp.dll is OLDER than Hero.cs, only custom MyCustomGame.dll (via MyCustomGame.asmdef) advances compiledMtimeMs!
    const asmDir = path.join(tmp, 'Library', 'ScriptAssemblies');
    fs.mkdirSync(asmDir, { recursive: true });
    const tOld = new Date(Date.now() - 20000);
    const tMid = new Date(Date.now() - 10000);
    const tNew = new Date(Date.now() - 2000);
    const acDll = path.join(asmDir, 'Assembly-CSharp.dll');
    const customDll = path.join(asmDir, 'MyCustomGame.dll');
    const heroCs = path.join(tmp, 'Assets', 'Scripts', 'Hero.cs');
    fs.writeFileSync(acDll, 'old', 'utf8');
    fs.utimesSync(acDll, tOld, tOld);
    fs.writeFileSync(path.join(tmp, 'Assets', 'Scripts', 'MyCustomGame.asmdef'), JSON.stringify({ name: 'MyCustomGame' }), 'utf8');
    fs.writeFileSync(heroCs, 'class Hero {}\n', 'utf8');
    fs.utimesSync(heroCs, tMid, tMid);
    fs.writeFileSync(customDll, 'new', 'utf8');
    fs.utimesSync(customDll, tNew, tNew);
    // Reset owners file and verify with vs without custom .asmdef:
    // Without .asmdef, only Assembly-CSharp.dll (tOld < tMid) is checked -> Hero.cs is considered edited/dirty!
    fs.rmSync(path.join(shDir, 'cs-mtimes.json'), { force: true });
    fs.writeFileSync(path.join(tmp, 'Assets', 'Scripts', 'MyCustomGame.asmdef'), JSON.stringify({ name: 'MyCustomGame' }), 'utf8');
    const syncWithAsmdef = recordSessionSources(ddFn, tmp, { session: 'sess-asm', claimChanges: true });
    syncWithAsmdef.flush?.();
    assert.deepEqual(syncWithAsmdef.dirtyForSession, [], 'custom .asmdef DLL newer than Hero.cs must keep Hero clean');
    assert.deepEqual(syncWithAsmdef.claimed, []);

    fs.rmSync(path.join(shDir, 'cs-mtimes.json'), { force: true });
    fs.rmSync(path.join(tmp, 'Assets', 'Scripts', 'MyCustomGame.asmdef'), { force: true });
    const syncWithoutAsmdef = recordSessionSources(ddFn, tmp, { session: 'sess-noasm', claimChanges: true });
    syncWithoutAsmdef.flush?.();
    assert.deepEqual(syncWithoutAsmdef.dirtyForSession, ['Assets/Scripts/Hero.cs'], 'without custom .asmdef, Assembly-CSharp.dll (older) marks Hero.cs dirty');
    return 'turn gating, case-insensitive owners, and custom .asmdef DLLs verified';
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true, maxRetries: 10, retryDelay: 50 });
  }
});

await runCase('spawn-outside.mjs: interpretFastBreakawayResult & dedupeEnv', async () => {
  assert.equal(interpretFastBreakawayResult('43210\r\n', null, 0), 43210);
  assert.equal(interpretFastBreakawayResult('0\n', null, 0), 0);
  assert.equal(interpretFastBreakawayResult('fallback\n', null, 0), 0);
  assert.equal(interpretFastBreakawayResult('', { code: 'ENOENT' }, null), 0);
  assert.equal(interpretFastBreakawayResult('', { code: 'EACCES' }, null), 0);
  assert.equal(interpretFastBreakawayResult('', null, 1), 0);
  assert.throws(() => interpretFastBreakawayResult('', { code: 'ETIMEDOUT' }, null), /timed out|breakaway/i);
  assert.throws(() => interpretFastBreakawayResult('not-a-pid', null, 0), /unreadable fast-breakaway result/i);

  const d = dedupeEnv({ Path: 'C:\\Old', PATH: 'C:\\New', Foo: '1', foo: '2', BAR: 'ok' });
  assert.deepEqual(Object.keys(d).sort(), ['BAR', 'PATH', 'foo'].sort());
  assert.equal(d.PATH, 'C:\\New');
  assert.equal(d.foo, '2');
  assert.equal(d.BAR, 'ok');
  return 'breakaway results & case-insensitive env dedupe verified';
});

const failed = results.filter((r) => !r.ok).length;
console.log(failed ? `✘ ${failed}/${results.length} lab-shared tests failed` : `✔ ${results.length}/${results.length} lab-shared tests passed`);
process.exitCode = failed ? 1 : 0;
