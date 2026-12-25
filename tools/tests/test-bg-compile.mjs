// test-bg-compile.mjs — kiểm thử không cần mở Unity cho luồng biên dịch nền (bg-compile.json) bằng bridge HTTP giả trên 127.0.0.1.
import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  ROOT,
  call,
  compile,
  compileSummary,
  dataDir,
  flushHotSnapshots,
  readJson,
  settleBackgroundCompile,
  sleep,
} from '../client.mjs';
import { reqStore } from '../reqctx.mjs';

const HOT_DLL = path.join(ROOT, 'tools', 'hotpatch', 'bin', 'HotPatch.dll');

function currentHotVersion() {
  try {
    return String(BigInt(Math.floor(fs.statSync(HOT_DLL).mtimeMs)) * 10000n + 621355968000000000n);
  } catch {
    return '639000000000000000';
  }
}

function fakeSigFor(projDir) {
  const cs = path.join(projDir, 'Assets', 'Scripts', 'FakeGame.cs');
  const mf = path.join(projDir, 'Packages', 'manifest.json');
  const stCs = fs.statSync(cs);
  const stMf = fs.statSync(mf);
  return [
    `Assets/Scripts/FakeGame.cs:${stCs.size}:${Math.floor(stCs.mtimeMs)}`,
    `Packages/manifest.json:${stMf.size}:${Math.floor(stMf.mtimeMs)}`,
  ].sort().join('\n');
}

export async function createFakeBridge(initial = {}) {
  const projDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ulab-bg-test-'));
  const labDir = path.join(projDir, 'Library', 'UnityLab');
  fs.mkdirSync(path.join(projDir, 'ProjectSettings'), { recursive: true });
  fs.mkdirSync(path.join(projDir, 'Assets', 'UnityLab'), { recursive: true });
  fs.mkdirSync(path.join(projDir, 'Assets', 'Scripts'), { recursive: true });
  fs.mkdirSync(path.join(projDir, 'Packages'), { recursive: true });
  fs.mkdirSync(labDir, { recursive: true });

  fs.writeFileSync(path.join(projDir, 'ProjectSettings', 'ProjectVersion.txt'), 'm_EditorVersion: 6000.3.25f1\n');
  fs.writeFileSync(path.join(projDir, 'Assets', 'UnityLab', '.keep'), '');
  fs.writeFileSync(path.join(projDir, 'Assets', 'Scripts', 'FakeGame.cs'), 'public class FakeGame { public int x = 1; }\n');
  fs.writeFileSync(path.join(projDir, 'Packages', 'manifest.json'), '{"dependencies":{}}\n');
  fs.writeFileSync(
    path.join(labDir, 'unity-batch.log'),
    '[ScriptCompilation] Requested script compilation because: Compiling scripts for player\n' +
    'Importing Assets/AddressableAssetsData/Windows/addressables_content_state.bin\n' +
    'Refresh completed in 0.05s\n'
  );

  const token = crypto.randomBytes(16).toString('hex');
  fs.writeFileSync(path.join(labDir, 'token.txt'), token);

  const state = {
    processId: 444444,
    legacy: false,
    codeVersion: '0.8.0',
    unityVersion: '6000.3.25f1',
    batchMode: false,
    isFocused: false,
    isCompiling: false,
    compileDeferred: false,
    isUpdating: false,
    isPlaying: false,
    willChangePlaymode: false,
    autoRefreshHeld: false,
    hasCompileErrors: false,
    compileErrors: [],
    compileWarnings: 0,
    domain: 86,
    compileStarted: 73,
    assembliesCompiled: 140,
    compileFinished: 73,
    compileRequested: 4,
    lastCompileMs: 420,
    pendingCommands: 0,
    currentCommand: null,
    // Điều khiển hành vi giả lập
    freezeMainThread: false,
    forcedLagMs: null,
    busyUntilMs: 0,
    busyCompileDelayMs: 450,
    dropCompileWhenBusy: false,
    dropNextCompileCount: 0,
    noCodeChange: false,
    holdCompileFinish: false,
    compileDurationMs: 80,
    nextCompileErrors: null,
    hotPatchResponse: { status: 'full', reason: 'added serialized field', checkNote: '4 ms' },
    ...initial,
  };

  const stats = {
    requests: [],
    resetChains: 0,
    compilePosts: 0,
    acceptedCompiles: 0,
    droppedCompiles: 0,
    snapshots: 0,
  };

  let pumpCount = 5;
  let lastPumpAt = Date.now();
  const sockets = new Set();
  const timers = new Set();
  const waiters = [];

  const addTimer = (fn, ms) => {
    const t = setTimeout(() => {
      timers.delete(t);
      fn();
    }, ms);
    t.unref();
    timers.add(t);
    return t;
  };

  const isBusyNow = () => state.freezeMainThread || Date.now() < state.busyUntilMs;

  const currentLagMs = () => {
    if (typeof state.forcedLagMs === 'number') return state.forcedLagMs;
    return Math.max(0, Date.now() - lastPumpAt);
  };

  const buildStatus = () => {
    const busy = Date.now() < state.busyUntilMs;
    const base = {
      ok: true,
      codeVersion: state.legacy ? '0.6.0' : state.codeVersion,
      packageVersion: 'assets',
      unityVersion: state.unityVersion,
      projectPath: projDir.replace(/\\/g, '/'),
      processId: state.processId,
      batchMode: state.batchMode,
      isCompiling: state.isCompiling,
      compileDeferred: state.compileDeferred,
      isUpdating: state.isUpdating || busy,
      isPlaying: state.isPlaying,
      hasCompileErrors: state.hasCompileErrors,
      compileErrors: state.compileErrors,
      compileWarnings: state.compileWarnings,
      domain: state.domain,
      compileStarted: state.compileStarted,
      compileFinished: state.compileFinished,
      isFocused: state.isFocused,
      willChangePlaymode: state.willChangePlaymode,
      autoRefreshHeld: state.autoRefreshHeld,
      hotApplied: 0,
      messageDriver: !state.legacy,
      messageProxies: !state.legacy,
      lastCompileMs: state.lastCompileMs,
      pendingCommands: state.pendingCommands,
      codeOptimization: 'Debug',
      playReady: state.isPlaying,
      isPaused: false,
      frame: 100,
      screen: '1080x1920',
      gameTime: 0,
      captureDeltaTime: 0,
      keptPlayLeaseMs: 0,
    };
    if (!state.legacy) {
      base.assembliesCompiled = state.assembliesCompiled;
      base.compileRequested = state.compileRequested;
    } else {
      delete base.compileDeferred;
    }
    return base;
  };

  const buildPeek = (extra = {}) => {
    const st = buildStatus();
    const lag = currentLagMs();
    return {
      ok: true,
      ...extra,
      processId: state.processId,
      domain: state.domain,
      stalledMs: lag,
      mainThreadLagMs: lag,
      pendingCommands: state.pendingCommands,
      currentCommand: state.currentCommand,
      isCompiling: st.isCompiling,
      compileDeferred: !!st.compileDeferred,
      isUpdating: st.isUpdating,
      isPlaying: st.isPlaying,
      keptPlayLeaseMs: 0,
      lastStatus: st,
    };
  };

  const replyJson = (res, code, obj) => {
    if (res.writableEnded || res.destroyed) return;
    const raw = Buffer.from(JSON.stringify(obj), 'utf8');
    res.writeHead(code, {
      'Content-Type': 'application/json; charset=utf-8',
      'Content-Length': raw.length,
    });
    res.end(raw);
  };

  const isWaiterReady = (w, st) => {
    if (isBusyNow() || state.pendingCommands > 0 || state.currentCommand) return false;
    if (w.sincePid > 0 && st.processId !== w.sincePid) {
      return pumpCount >= 1 && !st.isCompiling && !st.isUpdating;
    }
    if (w.wantIdle) {
      return pumpCount >= Math.max(1, w.startPump + (w.minPumps || 0)) && !st.isCompiling && !st.isUpdating;
    }
    if (w.sinceDomain >= 0) {
      if (st.domain !== w.sinceDomain) {
        return pumpCount >= 1 && !st.isCompiling && !st.isUpdating;
      }
      if (w.sinceRequested >= 0 && st.compileRequested <= w.sinceRequested) return false;
      if (st.isCompiling || st.isUpdating) {
        w.finishedIdleAt = 0;
        return false;
      }
      if (w.lastFinished !== st.compileFinished) {
        w.lastFinished = st.compileFinished;
        w.finishedIdleAt = 0;
      }
      const started = w.sinceStarted >= 0 && st.compileStarted > w.sinceStarted;
      const finished = w.sinceFinished >= 0 && st.compileFinished > w.sinceFinished;
      if (finished && st.compileErrors?.length > 0) return true;
      if (st.compileDeferred) return true;
      const holdMs = (finished && st.hasCompileErrors) ? 400 : (started || finished || w.expectCompile) ? 200 : (w.minIdleMs || 0);
      if (holdMs > 0) {
        const now = Date.now();
        if (!w.finishedIdleAt) w.finishedIdleAt = now;
        return now - w.finishedIdleAt >= holdMs && pumpCount - w.startPump >= Math.max(1, w.minPumps || 0);
      }
      return pumpCount - w.startPump >= Math.max(1, w.minPumps || 0);
    }
    return pumpCount - w.startPump >= Math.max(1, w.minPumps || 0);
  };

  const flushWaiters = () => {
    if (!waiters.length) return;
    const now = Date.now();
    const st = buildStatus();
    for (let i = waiters.length - 1; i >= 0; i--) {
      const w = waiters[i];
      if (w.res.writableEnded || w.res.destroyed) {
        waiters.splice(i, 1);
        continue;
      }
      if (!isBusyNow() && isWaiterReady(w, st)) {
        waiters.splice(i, 1);
        replyJson(w.res, 200, { ok: true, ready: true, status: st });
      } else if (now >= w.deadlineAt) {
        waiters.splice(i, 1);
        replyJson(w.res, 200, buildPeek({ timeout: true }));
      }
    }
  };

  const pumpInterval = setInterval(() => {
    if (!isBusyNow()) {
      pumpCount++;
      lastPumpAt = Date.now();
    }
    flushWaiters();
  }, 25);
  pumpInterval.unref();

  const finishHeldCompile = () => {
    if (!state.isCompiling) return;
    state.holdCompileFinish = false;
    state.assembliesCompiled++;
    state.compileFinished++;
    state.isCompiling = false;
    if (state.nextCompileErrors?.length) {
      state.hasCompileErrors = true;
      state.compileErrors = [...state.nextCompileErrors];
    } else {
      state.hasCompileErrors = false;
      state.compileErrors = [];
      state.domain++;
    }
    flushWaiters();
  };

  const triggerAcceptedCompile = () => {
    stats.acceptedCompiles++;
    if (!state.legacy) state.compileRequested++;
    if (state.noCodeChange) {
      flushWaiters();
      return;
    }
    if (state.isPlaying && state.compileDeferred) {
      flushWaiters();
      return;
    }
    state.isCompiling = true;
    state.compileStarted++;
    flushWaiters();
    if (state.holdCompileFinish) return;
    addTimer(finishHeldCompile, state.compileDurationMs);
  };

  const server = http.createServer((req, res) => {
    const chunks = [];
    req.on('data', (c) => chunks.push(c));
    req.on('end', () => {
      const cmd = (req.url || '/').replace(/^\/+/, '').split('?')[0];
      let body = {};
      try { body = chunks.length ? JSON.parse(Buffer.concat(chunks).toString('utf8')) : {}; } catch { /* */ }

      // Các endpoint giả lập daemon HotPatch (không dùng X-Bridge-Token, tránh spawn dotnet thật)
      if (cmd === 'ping') return replyJson(res, 200, { ok: true, version: currentHotVersion() });
      if (cmd === 'remember' || cmd === 'snapshot' || cmd === 'autoapply' || cmd === 'resetchain' || cmd === 'quit') {
        if (cmd === 'snapshot') stats.snapshots++;
        if (cmd === 'resetchain') stats.resetChains++;
        return replyJson(res, 200, { ok: true });
      }
      if (cmd === 'eval') {
        return replyJson(res, 200, state.hotEvalResponse || { status: 'ok', dll: 'AA==', pdb: '', type: 'LabCodeEval1' });
      }
      if (cmd === 'patch' || cmd === 'check') {
        return replyJson(res, 200, state.hotPatchResponse);
      }

      stats.requests.push({ method: req.method, cmd, at: Date.now() });
      if (req.headers['x-bridge-token'] !== token) {
        return replyJson(res, 401, { ok: false, message: 'invalid token' });
      }

      if (cmd === 'peek' || cmd === 'alive') {
        if (state.legacy) return replyJson(res, 200, { ok: false, message: "unknown command 'peek'" });
        return replyJson(res, 200, buildPeek());
      }
      if (cmd === 'wait') {
        if (state.legacy) return replyJson(res, 200, { ok: false, message: "unknown command 'wait'" });
        const timeoutMs = Math.max(50, Math.min(60000, Number(body?.timeoutMs) || 1500));
        const w = {
          res,
          deadlineAt: Date.now() + timeoutMs,
          startPump: pumpCount,
          finishedIdleAt: 0,
          lastFinished: -1,
          sincePid: Number(body?.sincePid ?? 0),
          sinceDomain: Number(body?.sinceDomain ?? -1),
          sinceStarted: Number(body?.sinceStarted ?? -1),
          sinceFinished: Number(body?.sinceFinished ?? -1),
          sinceRequested: Number(body?.sinceRequested ?? -1),
          minPumps: Math.max(0, Number(body?.minPumps ?? 0)),
          minIdleMs: Math.max(0, Number(body?.minIdleMs ?? 0)),
          wantIdle: !!body?.wantIdle,
          expectCompile: !!body?.expectCompile,
        };
        const st = buildStatus();
        if (!isBusyNow() && w.minPumps === 0 && (w.minIdleMs === 0 || (w.sinceDomain >= 0 && st.domain !== w.sinceDomain)) && isWaiterReady(w, st)) {
          return replyJson(res, 200, { ok: true, ready: true, status: st });
        }
        waiters.push(w);
        return;
      }
      if (cmd === 'status') {
        if (state.legacy && isBusyNow()) {
          addTimer(() => replyJson(res, 504, { ok: false, message: 'timed out: the Editor is busy' }), 1500);
          return;
        }
        return replyJson(res, 200, buildStatus());
      }
      if (cmd === 'note') {
        return replyJson(res, 200, { ok: true });
      }
      if (cmd === 'logs') {
        return replyJson(res, 200, { ok: true, entries: (state.compileErrors || []).map((m) => ({ type: 'compile-error', message: m })), next: 0, total: 0 });
      }
      if (cmd === 'compile') {
        stats.compilePosts++;
        if (state.freezeMainThread) {
          addTimer(() => replyJson(res, 504, { ok: false, message: 'timed out: the Editor is busy' }), 5000);
          return;
        }
        if (Date.now() < state.busyUntilMs) {
          addTimer(() => {
            if (state.dropCompileWhenBusy) {
              stats.droppedCompiles++;
              replyJson(res, 504, { ok: false, message: 'timed out: the Editor is busy' });
              return;
            }
            triggerAcceptedCompile();
            const st = buildStatus();
            replyJson(res, 200, {
              ok: true,
              packagesResolved: false,
              refreshMs: 5,
              domain: st.domain,
              compileStarted: st.compileStarted,
              compileFinished: st.compileFinished,
              isCompiling: st.isCompiling,
              compileDeferred: !!st.compileDeferred,
              isPlaying: st.isPlaying,
            });
          }, state.busyCompileDelayMs);
          return;
        }
        if (state.dropNextCompileCount > 0) {
          state.dropNextCompileCount--;
          stats.droppedCompiles++;
          const st = buildStatus();
          return replyJson(res, 200, {
            ok: true,
            packagesResolved: false,
            refreshMs: 1,
            domain: st.domain,
            compileStarted: st.compileStarted,
            compileFinished: st.compileFinished,
            isCompiling: false,
            compileDeferred: false,
            isPlaying: st.isPlaying,
          });
        }
        triggerAcceptedCompile();
        const st = buildStatus();
        return replyJson(res, 200, {
          ok: true,
          packagesResolved: false,
          refreshMs: 4,
          domain: st.domain,
          compileStarted: st.compileStarted,
          compileFinished: st.compileFinished,
          isCompiling: st.isCompiling,
          compileDeferred: !!st.compileDeferred,
          isPlaying: st.isPlaying,
        });
      }
      if (cmd === 'tree') {
        if (isBusyNow()) {
          addTimer(() => replyJson(res, 504, { ok: false, message: 'timed out: the Editor is busy' }), 5000);
          return;
        }
        return replyJson(res, 200, { ok: true, scene: 'Assets/Scenes/Main.unity', lines: ['Main Camera'], count: 1 });
      }
      if (cmd === 'evalrun' && state.evalRunResponse) {
        return replyJson(res, 200, state.evalRunResponse);
      }
      return replyJson(res, 200, { ok: true });
    });
  });

  server.on('connection', (sock) => {
    sockets.add(sock);
    sock.on('close', () => sockets.delete(sock));
  });

  await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
  const port = server.address().port;

  fs.writeFileSync(
    path.join(labDir, 'bridge.json'),
    JSON.stringify({
      port,
      processId: state.processId,
      codeVersion: state.legacy ? '0.6.0' : state.codeVersion,
      unityVersion: state.unityVersion,
      startedAtUtc: new Date().toISOString(),
    }, null, 2)
  );
  fs.writeFileSync(
    path.join(labDir, 'hotpatch.json'),
    JSON.stringify({ port, pid: process.pid, version: currentHotVersion() })
  );

  return {
    projDir,
    labDir,
    bgPath: path.join(labDir, 'bg-compile.json'),
    port,
    state,
    stats,
    triggerAcceptedCompile,
    finishHeldCompile,
    async close() {
      clearInterval(pumpInterval);
      for (const t of timers) clearTimeout(t);
      timers.clear();
      waiters.length = 0;
      await flushHotSnapshots().catch(() => {});
      for (const sock of sockets) {
        try { sock.destroy(); } catch { /* */ }
      }
      await new Promise((resolve) => server.close(() => resolve()));
      fs.rmSync(projDir, { recursive: true, force: true });
    },
  };
}

function withTestEnv(envOverrides, fn) {
  const notices = [];
  const env = {
    ...process.env,
    UNITYLAB_STALL_MS: '1500',
    UNITYLAB_DIAG_MS: '700',
    UNITYLAB_AUTOAPPLY: '0',
    ...envOverrides,
  };
  return reqStore.run({ mcp: true, notices, env }, () => fn(notices));
}

export async function runBgCompileTests({ log = false } = {}) {
  const results = [];
  const runCase = async (name, fn) => {
    const t0 = Date.now();
    try {
      const detail = await fn();
      const ms = Date.now() - t0;
      results.push({ name, ok: true, ms, detail: detail || '' });
      if (log) console.log(`  ✔ ${name} (${ms} ms)${detail ? ' — ' + detail : ''}`);
    } catch (e) {
      const ms = Date.now() - t0;
      results.push({ name, ok: false, ms, error: e.message });
      if (log) console.log(`  ✘ ${name} (${ms} ms) — ${e.message.split('\n')[0]}`);
    }
  };

  // Ca 1a: Đúng file đánh dấu 16/11 (fromStall: true, needCompile: false, compileRequested: 4), Editor rảnh -> gửi lại compile 1 lần và tự gỡ
  await runCase('1a. 16/11 stale marker auto-resends compile and clears within 1 wait window', async () => {
    const fb = await createFakeBridge({
      processId: 444444,
      batchMode: false,
      isFocused: false,
      domain: 86,
      compileStarted: 73,
      compileFinished: 73,
      compileRequested: 4,
    });
    try {
      fs.writeFileSync(fb.bgPath, JSON.stringify({
        at: Date.now() - 30000,
        processId: 444444,
        domain: 86,
        compileStarted: 73,
        compileFinished: 73,
        compileRequested: 4,
        fromStall: true,
        needCompile: false,
        reason: 'compile requested while Editor was busy',
        sig: fakeSigFor(fb.projDir),
      }));
      return await withTestEnv({ UNITYLAB_STALL_MS: '1500' }, async (notices) => {
        const t0 = Date.now();
        const r = await call(fb.projDir, 'tree', { body: {} });
        const elapsed = Date.now() - t0;
        assert.equal(r.ok, true);
        assert.equal(fs.existsSync(fb.bgPath), false, 'bg-compile.json must be removed');
        assert.equal(fb.stats.compilePosts, 1, `expected 1 resent /compile, got ${fb.stats.compilePosts}`);
        assert.equal(fb.state.domain, 87, 'domain should advance after resent compile');
        assert.ok(elapsed < 1600, `should recover within ~1 stall window, took ${elapsed} ms`);
        assert.ok(
          notices.some((n) => /never received.*compile|resent/i.test(n)),
          `expected resend notice, got: ${JSON.stringify(notices)}`
        );
        return `${elapsed} ms, domain 86->${fb.state.domain}`;
      });
    } finally {
      await fb.close();
    }
  });

  // Ca 1b: Đúng file đánh dấu 16/11 nhưng gửi lại compile mà bộ đếm vẫn không tăng -> bỏ file đánh dấu, cho lệnh chạy bình thường + ghi chú ngắn, không báo kẹt
  await runCase('1b. 16/11 marker drops cleanly with note if resent compile still does not increment counter', async () => {
    const fb = await createFakeBridge({
      processId: 444444,
      batchMode: false,
      isFocused: false,
      domain: 86,
      compileStarted: 73,
      compileFinished: 73,
      compileRequested: 4,
      dropNextCompileCount: 99,
    });
    try {
      fs.writeFileSync(fb.bgPath, JSON.stringify({
        at: Date.now() - 30000,
        processId: 444444,
        domain: 86,
        compileStarted: 73,
        compileFinished: 73,
        compileRequested: 4,
        fromStall: true,
        needCompile: false,
        reason: 'compile requested while Editor was busy',
        sig: fakeSigFor(fb.projDir),
      }));
      return await withTestEnv({ UNITYLAB_STALL_MS: '1500' }, async (notices) => {
        const r1 = await call(fb.projDir, 'tree', { body: {} });
        assert.equal(r1.ok, true);
        assert.equal(fs.existsSync(fb.bgPath), false, 'bg-compile.json must be dropped so next command never stalls');
        assert.equal(fb.stats.compilePosts, 1, `expected exactly 1 resend attempt, got ${fb.stats.compilePosts}`);
        assert.ok(notices.length >= 1, `expected short English note in notices, got: ${JSON.stringify(notices)}`);

        // Lệnh thứ hai chạy ngay không chờ và không gửi lại compile
        const t2 = Date.now();
        const r2 = await call(fb.projDir, 'tree', { body: {} });
        assert.equal(r2.ok, true);
        assert.equal(fb.stats.compilePosts, 1);
        assert.ok(Date.now() - t2 < 150, 'second command must run immediately');
        return `dropped after 1 resend, note="${notices[notices.length - 1]}"`;
      });
    } finally {
      await fb.close();
    }
  });

  // Ca 2: Lệnh compile bị rơi lúc Editor bận (b -> a): savePendingBgCompile không coi timeout 300ms là đã gửi; lệnh kế tiếp gửi lại và chạy được
  await runCase('2. compile dropped while Editor busy (b -> a): timeout sets needCompile and next command recovers', async () => {
    const now = Date.now();
    const fb = await createFakeBridge({
      processId: 444444,
      batchMode: true,
      domain: 86,
      compileStarted: 73,
      compileFinished: 73,
      compileRequested: 4,
      busyUntilMs: now + 2100,
      busyCompileDelayMs: 450,
      dropCompileWhenBusy: true,
    });
    try {
      return await withTestEnv({ UNITYLAB_STALL_MS: '1100' }, async () => {
        fs.writeFileSync(path.join(fb.projDir, 'Assets', 'Scripts', 'FakeGame.cs'), 'public class FakeGame { public long x = 2; }\n');
        const rBusy = await compile(fb.projDir, { hot: false, wait: true });
        assert.equal(rBusy.ok, false);
        assert.equal(rBusy.stalled, true);
        assert.equal(fs.existsSync(fb.bgPath), true, 'bg-compile.json should be written on busy stall');
        const saved = readJson(fb.bgPath, null);
        assert.equal(saved?.needCompile, true, `300ms timeout must NOT mark compile as sent (got ${JSON.stringify(saved)})`);
        assert.equal(fb.state.compileRequested, 4, 'dropped busy compile did not increment compileRequested');

        // Chờ Editor hết bận rồi gọi lệnh kế tiếp: phải tự gửi lại compile, biên dịch xong và xóa bg-compile.json
        while (Date.now() < fb.state.busyUntilMs + 60) await sleep(30);
        const rNext = await call(fb.projDir, 'tree', { body: {} });
        assert.equal(rNext.ok, true);
        assert.equal(fs.existsSync(fb.bgPath), false, 'bg-compile.json should be cleaned after recovery');
        assert.equal(fb.state.compileRequested, 5, 'next command must resend /compile once Editor is idle');
        assert.equal(fb.state.domain, 87, 'domain should reload to 87');

        // Thử thêm khi lệnh kế tiếp là chính compile() sau một lần bận khác
        fb.state.busyUntilMs = Date.now() + 2100;
        fs.writeFileSync(path.join(fb.projDir, 'Assets', 'Scripts', 'FakeGame.cs'), 'public class FakeGame { public long x = 3; }\n');
        const rBusy2 = await compile(fb.projDir, { hot: false, wait: true });
        assert.equal(rBusy2.stalled, true);
        while (Date.now() < fb.state.busyUntilMs + 60) await sleep(30);
        const rCompNext = await compile(fb.projDir, { hot: false, wait: true });
        assert.equal(rCompNext.ok, true, `follow-up compile must recover instead of stalling: ${JSON.stringify(rCompNext)}`);
        assert.equal(fs.existsSync(fb.bgPath), false);
        assert.equal(fb.state.domain, 88);
        return `needCompile=${saved.needCompile}, domain 86->87->${fb.state.domain}`;
      });
    } finally {
      await fb.close();
    }
  });

  // Ca 2b: Hết giờ 300 ms nên needCompile=true nhưng bridge giả thực tế đã nhận lệnh và biên dịch ra lỗi (domain không đổi):
  // lệnh kế tiếp phải trả đúng lỗi biên dịch đó và chỉ có đúng 1 POST /compile (không biên dịch đủ thêm lần hai vô ích)
  await runCase('2b. 300ms timeout when bridge accepted compile with error reports error with only 1 POST /compile', async () => {
    const now = Date.now();
    const fb = await createFakeBridge({
      processId: 444444,
      batchMode: true,
      domain: 86,
      compileStarted: 73,
      compileFinished: 73,
      compileRequested: 4,
      busyUntilMs: now + 1700,
      busyCompileDelayMs: 450,
      dropCompileWhenBusy: false,
      nextCompileErrors: ['Assembly-CSharp: Assets/Scripts/FakeGame.cs(1,36): error CS1002: ; expected'],
    });
    try {
      return await withTestEnv({ UNITYLAB_STALL_MS: '900', UNITYLAB_COMPILE_STALL_MS: '900' }, async () => {
        fs.writeFileSync(path.join(fb.projDir, 'Assets', 'Scripts', 'FakeGame.cs'), 'public class FakeGame { public int broken }\n');
        const rBusy = await compile(fb.projDir, { hot: false, wait: true });
        assert.equal(rBusy.ok, false);
        assert.equal(rBusy.stalled, true);
        const saved = readJson(fb.bgPath, null);
        assert.equal(saved?.needCompile, true, '300ms timeout sets needCompile: true');
        assert.equal(fb.stats.compilePosts, 1, 'initial savePendingBgCompile sent 1 POST /compile');

        // Chờ bridge giả chạy xong lượt compile đã nhận (bộ đếm compileRequested lên 5, domain giữ nguyên 86 do lỗi CS1002)
        while (Date.now() < fb.state.busyUntilMs + 60 || fb.state.isCompiling || fb.state.compileFinished <= 73) await sleep(25);
        assert.equal(fb.state.compileRequested, 5, 'bridge actually accepted and ran the delayed compile');
        assert.equal(fb.state.domain, 86, 'domain did not reload due to compile error');

        await assert.rejects(
          () => call(fb.projDir, 'tree', { body: {} }),
          /the background full compile failed[\s\S]*CS1002/
        );
        assert.equal(fs.existsSync(fb.bgPath), false, 'bg-compile.json must be cleaned after reporting error');
        assert.equal(fb.stats.compilePosts, 1, `must not re-compile when compileRequested already advanced (got ${fb.stats.compilePosts})`);
        return `compilePosts=${fb.stats.compilePosts}, CS1002 reported`;
      });
    } finally {
      await fb.close();
    }
  });

  // Ca 3a: Kẹt thật (d: luồng chính bị giữ lâu, lỗi biên dịch thật) vẫn phải báo lỗi như cũ
  await runCase('3a. real stalls (frozen main thread, compile error) still fail as before', async () => {
    const fbFrozen = await createFakeBridge({
      processId: 444444,
      batchMode: true,
      domain: 86,
      compileStarted: 73,
      compileFinished: 73,
      compileRequested: 4,
      freezeMainThread: true,
      forcedLagMs: 4200,
    });
    try {
      fs.writeFileSync(fbFrozen.bgPath, JSON.stringify({
        at: Date.now() - 5000,
        processId: 444444,
        domain: 86,
        compileStarted: 73,
        compileFinished: 73,
        compileRequested: 4,
        fromStall: true,
        needCompile: true,
        reason: 'full compile',
        sig: fakeSigFor(fbFrozen.projDir),
      }));
      await withTestEnv({ UNITYLAB_STALL_MS: '900' }, async () => {
        await assert.rejects(
          () => call(fbFrozen.projDir, 'tree', { body: {} }),
          (err) => /the background full compile stalled/i.test(err.message) && /main thread has not ticked/i.test(err.message)
        );
      });
    } finally {
      await fbFrozen.close();
    }

    const fbErr = await createFakeBridge({
      processId: 444444,
      batchMode: true,
      nextCompileErrors: ['Assembly-CSharp: Assets/Scripts/FakeGame.cs(1,15): error CS1002: ; expected'],
    });
    try {
      await withTestEnv({ UNITYLAB_STALL_MS: '1500' }, async () => {
        fs.writeFileSync(path.join(fbErr.projDir, 'Assets', 'Scripts', 'FakeGame.cs'), 'public class FakeGame { public int broken }\n');
        const rc = await compile(fbErr.projDir);
        assert.equal(rc.ok, true);
        assert.equal(rc.background, true);
        await assert.rejects(
          () => call(fbErr.projDir, 'tree', { body: {} }),
          /the background full compile failed[\s\S]*CS1002/
        );
        assert.equal(fs.existsSync(fbErr.bgPath), false);
      });
    } finally {
      await fbErr.close();
    }
    return 'frozen main thread + compile error verified';
  });

  // Ca 3b: Editor GUI không focus nhưng luồng chính vẫn đập và không Play / không compiling (vd. isUpdating kẹt) -> báo kẹt nhưng KHÔNG gắn nhầm "window unfocused"
  await runCase('3b. stall reason omits false "window unfocused" when Edit-mode main thread is ticking', async () => {
    const fbUpdating = await createFakeBridge({
      processId: 444444,
      batchMode: false,
      isFocused: false,
      isUpdating: true,
      forcedLagMs: 10,
    });
    try {
      await withTestEnv({ UNITYLAB_STALL_MS: '900', UNITYLAB_COMPILE_STALL_MS: '900' }, async () => {
        const r = await compile(fbUpdating.projDir, { hot: false, wait: true });
        assert.equal(r.ok, false);
        assert.equal(r.stalled, true);
        assert.match(r.stallReason, /isUpdating: importing assets/);
        assert.doesNotMatch(r.stallReason, /window unfocused/, `must not blame window unfocused when main thread is ticking in Edit mode: ${r.stallReason}`);
      });
    } finally {
      await fbUpdating.close();
    }

    // Ngược lại: đang Play trên Editor GUI mất focus (PlayerLoop có thể đứng khi runInBackground tắt) thì vẫn báo "window unfocused"
    const fbPlayUnfocused = await createFakeBridge({
      processId: 444444,
      batchMode: false,
      isFocused: false,
      isPlaying: true,
      isUpdating: true,
      forcedLagMs: 10,
    });
    try {
      await withTestEnv({ UNITYLAB_STALL_MS: '900', UNITYLAB_COMPILE_STALL_MS: '900' }, async () => {
        const r = await compile(fbPlayUnfocused.projDir, { hot: false, wait: true });
        assert.equal(r.ok, false);
        assert.equal(r.stalled, true);
        assert.match(r.stallReason, /window unfocused/);
      });
    } finally {
      await fbPlayUnfocused.close();
    }
    return 'omitted in Edit-mode tick, kept when relevant (Play)';
  });

  // Ca 3c: Kẹt thật (luồng chính đứng): hai lệnh liên tiếp đều báo kẹt và bg-compile.json vẫn còn sau lệnh thứ hai;
  // khi luồng chính chạy lại và bridge giả biên dịch xong, lệnh kế tiếp ra compiled: true, chụp mốc vá nóng và xóa file
  await runCase('3c. frozen main thread keeps bg-compile.json across 2 consecutive stalls, then settles with compiled: true', async () => {
    const fb = await createFakeBridge({
      processId: 444444,
      batchMode: true,
      domain: 86,
      compileStarted: 73,
      compileFinished: 73,
      compileRequested: 4,
      holdCompileFinish: true,
    });
    try {
      return await withTestEnv({ UNITYLAB_STALL_MS: '750', UNITYLAB_COMPILE_STALL_MS: '750' }, async () => {
        // 1) Biên dịch nền đang dở thì luồng chính đứng: 2 lệnh call('tree') liên tiếp đều báo kẹt và giữ nguyên file
        fs.writeFileSync(path.join(fb.projDir, 'Assets', 'Scripts', 'FakeGame.cs'), 'public class FakeGame { public long x = 77; }\n');
        const rc = await compile(fb.projDir);
        assert.equal(rc.ok, true);
        assert.equal(rc.background, true);
        assert.equal(fs.existsSync(fb.bgPath), true);

        fb.state.freezeMainThread = true;
        fb.state.forcedLagMs = 4200;

        await assert.rejects(
          () => call(fb.projDir, 'tree', { body: {} }),
          (err) => /the background full compile stalled/i.test(err.message) && /main thread has not ticked/i.test(err.message)
        );
        assert.equal(fs.existsSync(fb.bgPath), true, 'bg-compile.json must remain after 1st real stall');

        await assert.rejects(
          () => call(fb.projDir, 'tree', { body: {} }),
          (err) => /the background full compile stalled/i.test(err.message) && /main thread has not ticked/i.test(err.message)
        );
        assert.equal(fs.existsSync(fb.bgPath), true, 'bg-compile.json must still remain after 2nd consecutive real stall');

        // Cho luồng chính chạy lại và bridge giả biên dịch xong
        fb.state.freezeMainThread = false;
        fb.state.forcedLagMs = null;
        fb.finishHeldCompile();
        assert.equal(fb.state.domain, 87);

        const settled = await settleBackgroundCompile(fb.projDir);
        await flushHotSnapshots();
        assert.equal(settled.ok, true);
        assert.equal(settled.compiled, true);
        assert.equal(settled.reloaded, true);
        assert.equal(fs.existsSync(fb.bgPath), false, 'bg-compile.json must be removed once settled');
        assert.ok(fb.stats.snapshots >= 1, 'hot-reload baseline snapshot must be scheduled after background compile');

        // 2) Tương tự với dấu fromStall: 2 lệnh compile() liên tiếp báo kẹt lúc luồng chính đứng và vẫn giữ file; mở khóa xong compile() kế tiếp ra compiled: true
        fs.writeFileSync(path.join(fb.projDir, 'Assets', 'Scripts', 'FakeGame.cs'), 'public class FakeGame { public long x = 78; }\n');
        fb.state.freezeMainThread = true;
        fb.state.forcedLagMs = 4200;
        const rInit = await compile(fb.projDir, { hot: false, wait: true });
        assert.equal(rInit.stalled, true);
        assert.equal(fs.existsSync(fb.bgPath), true);

        const rStall1 = await compile(fb.projDir);
        assert.equal(rStall1.stalled, true);
        assert.equal(fs.existsSync(fb.bgPath), true);

        const rStall2 = await compile(fb.projDir);
        assert.equal(rStall2.stalled, true);
        assert.equal(fs.existsSync(fb.bgPath), true, 'bg-compile.json must still exist after 2nd stalled compile()');

        fb.state.freezeMainThread = false;
        fb.state.forcedLagMs = null;
        fb.triggerAcceptedCompile();
        while (fb.state.isCompiling || fb.state.domain < 88) await sleep(20);

        const rNext = await compile(fb.projDir);
        assert.equal(rNext.ok, true);
        assert.equal(rNext.compiled, true, `expected compiled: true, got ${JSON.stringify(rNext)}`);
        assert.equal(fs.existsSync(fb.bgPath), false, 'bg-compile.json must be deleted after follow-up compile');
        return `kept across 2 stalls, domain 86->87->${fb.state.domain}, snapshots=${fb.stats.snapshots}`;
      });
    } finally {
      await fb.close();
    }
  });

  // Ca 4: Đường biên dịch nền bình thường (c): vẫn compiled: true, bg-compile.json bị xóa sau khi xong
  await runCase('3d. entering Play (cmd:play) on a cold large game: main thread blocked past the normal stall limit is not reported as stuck', async () => {
    // large project: lần vào Play đầu sau khi mở Unity nạp scene đồng bộ 83 s; trước đây báo "main thread has not ticked" ở giây 20
    const raceMs = 3000;
    const waitOutcome = (p) => Promise.race([
      p.then(() => 'resolved', (e) => (/main thread has not ticked/i.test(e?.message || '') ? 'stalled' : 'other: ' + e?.message)),
      sleep(raceMs).then(() => 'still waiting'),
    ]);
    const run = async (currentCommand) => {
      const fb = await createFakeBridge({ processId: 555555, batchMode: true, freezeMainThread: true, forcedLagMs: 4200, currentCommand });
      try {
        return await withTestEnv({ UNITYLAB_STALL_MS: '900', UNITYLAB_PLAY_STALL_MS: '8000' }, async () => {
          const p = call(fb.projDir, 'tree', { body: {}, timeoutMs: 20000 });
          p.catch(() => {});
          return await waitOutcome(p);
        });
      } finally {
        await fb.close();
      }
    };
    const playOutcome = await run('cmd:play');
    assert.equal(playOutcome, 'still waiting', `cmd:play must use the longer Play stall limit, got: ${playOutcome}`);
    const otherOutcome = await run('cmd:tree');
    assert.equal(otherOutcome, 'stalled', `other commands must still stall at UNITYLAB_STALL_MS, got: ${otherOutcome}`);
    return 'cmd:play waits past 900 ms (limit 8000 ms), cmd:tree stalls at 900 ms';
  });

  await runCase('4. normal background compile (c): returns compiled: true and cleans up bg-compile.json', async () => {
    const fb = await createFakeBridge({
      processId: 444444,
      batchMode: true,
      domain: 86,
      compileStarted: 73,
      compileFinished: 73,
      compileRequested: 4,
      compileDurationMs: 90,
    });
    try {
      return await withTestEnv({ UNITYLAB_STALL_MS: '1500' }, async () => {
        fs.writeFileSync(path.join(fb.projDir, 'Assets', 'Scripts', 'FakeGame.cs'), 'public class FakeGame { public long x = 99; }\n');
        const rc = await compile(fb.projDir);
        assert.equal(rc.ok, true);
        assert.equal(rc.background, true);
        assert.equal(rc.compiled, true);
        assert.equal(fs.existsSync(fb.bgPath), true, 'bg-compile.json must exist while background compile is in flight');

        const settled = await settleBackgroundCompile(fb.projDir);
        assert.equal(settled.ok, true);
        assert.equal(settled.compiled, true);
        assert.equal(settled.reloaded, true);
        assert.equal(fs.existsSync(fb.bgPath), false, 'bg-compile.json must be deleted after settle');
        assert.equal(fb.state.domain, 87);
        assert.match(compileSummary(settled)[0], /background full compile done, new code loaded/);
        return `domain 86->${fb.state.domain}`;
      });
    } finally {
      await fb.close();
    }
  });

  // Ca 5: Bridge cũ (e) không có compileRequested / /wait / /peek -> hành vi như trước khi sửa
  await runCase('5. legacy bridge 0.6.0 (e) without compileRequested settles via status polling as before', async () => {
    const fb = await createFakeBridge({
      processId: 444444,
      legacy: true,
      batchMode: true,
      domain: 10,
      compileStarted: 5,
      compileFinished: 5,
      compileDurationMs: 120,
    });
    try {
      return await withTestEnv({ UNITYLAB_STALL_MS: '1500' }, async () => {
        // Kích hoạt biên dịch nền trước khi ghi bg-compile.json (mô phỏng đúng callOnce POST /compile ở nền trên bridge 0.6.0)
        const token = fs.readFileSync(path.join(fb.labDir, 'token.txt'), 'utf8').trim();
        await new Promise((resolve) => {
          const req = http.request(
            { host: '127.0.0.1', port: fb.port, path: '/compile', method: 'POST', headers: { 'X-Bridge-Token': token, 'Content-Type': 'application/json', 'Content-Length': 2 } },
            (res) => { res.resume(); res.on('end', resolve); }
          );
          req.on('error', resolve);
          req.end('{}');
        });
        fs.writeFileSync(fb.bgPath, JSON.stringify({
          at: Date.now(),
          processId: 444444,
          domain: 10,
          compileStarted: 5,
          compileFinished: 5,
          compileRequested: -1,
          reason: 'legacy bg test',
          sig: fakeSigFor(fb.projDir),
        }));
        const r = await call(fb.projDir, 'tree', { body: {} });
        assert.equal(r.ok, true);
        assert.equal(fb.state.domain, 11);
        assert.equal(fs.existsSync(fb.bgPath), false, 'legacy bg-compile.json must be removed');
        return `legacy domain 10->${fb.state.domain}`;
      });
    } finally {
      await fb.close();
    }
  });

  // Ca 6: Đường thường (không có bg-compile.json) không thêm bất kỳ lượt chờ hay lệnh HTTP phụ nào
  await runCase('6. fast path without bg-compile.json sends zero extra HTTP requests and zero delay', async () => {
    const fb = await createFakeBridge({ processId: 444444, batchMode: true });
    try {
      return await withTestEnv({ UNITYLAB_STALL_MS: '1500' }, async () => {
        assert.equal(fs.existsSync(fb.bgPath), false);
        fb.stats.requests.length = 0;
        const t0 = Date.now();
        const r = await call(fb.projDir, 'tree', { body: {} });
        const ms = Date.now() - t0;
        assert.equal(r.ok, true);
        assert.deepEqual(
          fb.stats.requests.map((x) => `${x.method} /${x.cmd}`),
          ['POST /tree'],
          `unexpected extra HTTP calls: ${JSON.stringify(fb.stats.requests)}`
        );
        assert.ok(ms < 100, `fast path should not wait, took ${ms} ms`);
        return `1 HTTP request (POST /tree), ${ms} ms`;
      });
    } finally {
      await fb.close();
    }
  });

  // Ca 7 (REVIEW-4 F2 + F5 + Nhỏ 1): Khóa _chain.json (FileShare.None) ở một lượt vá rồi mở khóa -> lượt kế tiếp vẫn vá nóng và _chain.json khớp bộ nhớ;
  // sửa thân nhiều lần khi đã có slot không ghi lại _chain.json (F5); asset bị khóa đọc lỗi thì từ chối kèm tên file (Nhỏ 1)
  await runCase('7. F2/F5/Nho1: locked _chain.json recovers on next patch, body edits skip _chain.json write, and locked asset refuses with file path', async () => {
    if (process.platform !== 'win32') return; // uses PowerShell FileShare.None Windows lock
    const work = fs.mkdtempSync(path.join(os.tmpdir(), 'ulab-f2-test-'));
    const buildDir = path.join(work, '_build');
    const projDir = path.join(work, 'proj');
    const labDir = path.join(projDir, 'Library', 'UnityLab');
    const scriptsDir = path.join(projDir, 'Assets', 'Scripts');
    fs.mkdirSync(path.join(buildDir, 'eng'), { recursive: true });
    fs.mkdirSync(path.join(buildDir, 'asm'), { recursive: true });
    fs.mkdirSync(labDir, { recursive: true });
    fs.mkdirSync(scriptsDir, { recursive: true });
    fs.mkdirSync(path.join(projDir, 'Packages'), { recursive: true });
    fs.writeFileSync(path.join(projDir, 'Packages', 'manifest.json'), '{"dependencies":{}}\n');

    let daemonProc = null;
    const lockProcs = [];
    const lockExclusive = async (targetFile) => {
      fs.mkdirSync(path.dirname(targetFile), { recursive: true });
      if (!fs.existsSync(targetFile)) fs.writeFileSync(targetFile, '{"lastSeq":1,"lastOrder":1,"activeSlots":{},"revertAdapters":{}}');
      const ps = spawn('powershell', [
        '-NoProfile', '-NonInteractive', '-Command',
        `$s = [System.IO.File]::Open('${targetFile.replace(/'/g, "''")}', [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None); [Console]::Out.WriteLine('LOCKED'); [Console]::Out.Flush(); [Console]::In.ReadLine() | Out-Null; $s.Dispose()`,
      ], { stdio: ['pipe', 'pipe', 'pipe'] });
      lockProcs.push(ps);
      await new Promise((resolve, reject) => {
        let out = '';
        const timer = setTimeout(() => reject(new Error('timeout waiting for FileShare.None lock on ' + targetFile)), 8000);
        ps.stdout.on('data', (chunk) => {
          out += chunk.toString();
          if (out.includes('LOCKED')) { clearTimeout(timer); resolve(); }
        });
        ps.on('exit', (code) => { clearTimeout(timer); reject(new Error('lock helper exited early: ' + code)); });
      });
      return async () => {
        if (ps.exitCode !== null) return;
        const done = new Promise((r) => ps.once('exit', r));
        try { ps.stdin.write('ok\n'); ps.stdin.end(); } catch {}
        await done;
      };
    };

    try {
      const heroFile = path.join(scriptsDir, 'Hero.cs');
      const baseSrc = `namespace F2Test {\n  public class Hero : UnityEngine.MonoBehaviour {\n    public int hp = 10;\n    public void Act() { hp += 1; }\n    public void UnusedCb() { hp += 2; }\n  }\n}\n`;
      fs.writeFileSync(heroFile, baseSrc);

      fs.writeFileSync(path.join(buildDir, 'eng', 'UnityStub.csproj'),
        '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>netstandard2.1</TargetFramework><AssemblyName>UnityEngine.CoreModule</AssemblyName><Optimize>false</Optimize><DebugType>portable</DebugType></PropertyGroup></Project>');
      fs.writeFileSync(path.join(buildDir, 'eng', 'Stub.cs'),
        'namespace UnityEngine { public class Object {} public class Component : Object {} public class Behaviour : Component {} public class MonoBehaviour : Behaviour {} }\n');
      execFileSync('dotnet', ['build', path.join(buildDir, 'eng', 'UnityStub.csproj'), '-c', 'Debug', '-o', path.join(buildDir, 'out'), '--nologo', '-v', 'q']);

      const engDll = path.join(buildDir, 'out', 'UnityEngine.CoreModule.dll');
      fs.writeFileSync(path.join(buildDir, 'asm', 'GameAsm.csproj'),
        `<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>netstandard2.1</TargetFramework><AssemblyName>Assembly-CSharp</AssemblyName><Optimize>false</Optimize><DebugType>portable</DebugType><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup><ItemGroup><Compile Include="${heroFile}" /><Reference Include="UnityEngine.CoreModule"><HintPath>${engDll}</HintPath></Reference></ItemGroup></Project>`);
      const scriptAsmDir = path.join(projDir, 'Library', 'ScriptAssemblies');
      fs.mkdirSync(scriptAsmDir, { recursive: true });
      execFileSync('dotnet', ['build', path.join(buildDir, 'asm', 'GameAsm.csproj'), '-c', 'Debug', '-o', scriptAsmDir, '--nologo', '-v', 'q']);

      const outDll = path.join(scriptAsmDir, 'Assembly-CSharp.dll');
      const stamp = String(BigInt(Math.floor(fs.statSync(outDll).mtimeMs)) * 10000n + 621355968000000000n);
      const b64Refs = execFileSync('powershell', [
        '-NoProfile', '-Command',
        '$rtDir = [System.IO.Path]::GetDirectoryName([object].Assembly.Location); $arr = @(Get-ChildItem "$rtDir\\*.dll" | Where-Object { $_.Name -match "^(System\\.|netstandard|mscorlib)" } | Select-Object -ExpandProperty FullName); [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(($arr | ConvertTo-Json -Compress)))',
      ]).toString().trim();
      const sysRefs = JSON.parse(Buffer.from(b64Refs, 'base64').toString('utf8'));
      const refs = [...(Array.isArray(sysRefs) ? sysRefs : [sysRefs]), engDll];

      const domainKey = 999000001;
      const ctx = {
        project: projDir.replace(/\\/g, '/'),
        domain: 1,
        codeOptimization: 'Debug',
        supported: true,
        applied: 0,
        sgHotReload: false,
        inlineCheck: true,
        hotFields: true,
        newTypes: true,
        hotRef: true,
        crossAsm: true,
        assemblies: [{
          name: 'Assembly-CSharp',
          output: outDll.replace(/\\/g, '/'),
          sources: [heroFile.replace(/\\/g, '/')],
          defines: [],
          references: refs.map((r) => r.replace(/\\/g, '/')),
          unsafe: false,
          langVersion: '9.0',
          stamp,
          args: [],
          responseFiles: [],
          loaded: true,
        }],
      };

      daemonProc = spawn('dotnet', [HOT_DLL, 'serve', '--project', projDir, '--data', labDir], { stdio: 'ignore' });
      const hpJson = path.join(labDir, 'hotpatch.json');
      let port = 0;
      let hpToken = ''; // B10: daemon đòi token cho mọi lệnh trừ ping / warm
      for (let i = 0; i < 100; i++) {
        if (fs.existsSync(hpJson)) {
          try { const st = JSON.parse(fs.readFileSync(hpJson, 'utf8')); port = st.port; hpToken = st.token || ''; if (port > 0) break; } catch {}
        }
        await sleep(50);
      }
      assert.ok(port > 0, 'HotPatch daemon did not start');

      const post = async (ep, body) => {
        const res = await fetch(`http://127.0.0.1:${port}/${ep}`, {
          method: 'POST',
          headers: { 'Content-Type': 'application/json', 'X-HotPatch-Token': hpToken },
          body: JSON.stringify(body),
        });
        return res.json();
      };

      await post('snapshot', { domain: domainKey, ctx });
      // Làm nóng bộ đếm NextGen (nạp _chain.json ban đầu trước khi giả lập trình quét virus khóa file ở lúc ghi CommitChainResult)
      fs.writeFileSync(heroFile, baseSrc.replace('hp += 1;', 'hp += 5;'));
      const pWarm = await post('patch', { domain: domainKey });
      assert.equal(pWarm.status, 'patch', `warmup body patch failed: ${JSON.stringify(pWarm)}`);

      // (1) F2: khóa _chain.json bằng FileShare.None trong lượt vá 1 (đổi void Act() -> int Act() sinh slot nối thế hệ)
      const chainFile = path.join(labDir, 'hotpatch-base', '_chain.json');
      const unlockChain = await lockExclusive(chainFile);
      fs.writeFileSync(heroFile, baseSrc.replace('public void Act() { hp += 1; }', 'public int Act() { hp += 10; return hp; }'));
      const p1 = await post('patch', { domain: domainKey });
      assert.equal(p1.status, 'patch', `patch 1 while _chain.json locked should still succeed in memory, got: ${JSON.stringify(p1)}`);

      // Khi vẫn đang khóa mà đổi khai báo tiếp thì thử ghi lại thất bại -> từ chối an toàn
      fs.writeFileSync(heroFile, baseSrc.replace('public void Act() { hp += 1; }', 'public int Act() { hp += 10; return hp; }\n    public int Bonus() => 7;'));
      const pLocked2 = await post('patch', { domain: domainKey });
      assert.equal(pLocked2.status, 'fallback', 'expected fallback while _chain.json remains locked on subsequent decl patch');
      assert.match(pLocked2.reason || '', /could not save hot-patch chain state/i);

      // Mở khóa _chain.json -> lượt vá kế tiếp tự thử ghi lại thành công, xóa cờ lỗi, vá nóng và lưu khớp bộ nhớ!
      await unlockChain();
      const p2 = await post('patch', { domain: domainKey });
      assert.equal(p2.status, 'patch', `after unlocking _chain.json, next patch must hot-patch, got: ${JSON.stringify(p2)}`);
      const diskChain = JSON.parse(fs.readFileSync(chainFile, 'utf8'));
      const asmSlotKey = `Assembly-CSharp|${stamp}`;
      const slotMethods = (diskChain.activeSlots?.[asmSlotKey] || []).map((s) => s.methodName).sort();
      assert.deepEqual(slotMethods, ['Act', 'Bonus'], `_chain.json on disk must match in-memory slots, got: ${JSON.stringify(diskChain)}`);

      // (2) F5: sửa thân liên tiếp 5 lần khi đã có slot nối thế hệ -> _chain.json KHÔNG bị ghi lại
      const mtimeBeforeBodyEdits = fs.statSync(chainFile).mtimeMs;
      await sleep(30);
      for (let i = 0; i < 5; i++) {
        fs.writeFileSync(heroFile, baseSrc.replace(
          'public void Act() { hp += 1; }',
          `public int Act() { hp += ${20 + i}; return hp; }\n    public int Bonus() => ${100 + i};`,
        ));
        const pb = await post('patch', { domain: domainKey });
        assert.equal(pb.status, 'patch', `body edit ${i} failed: ${JSON.stringify(pb)}`);
      }
      const mtimeAfterBodyEdits = fs.statSync(chainFile).mtimeMs;
      assert.equal(mtimeAfterBodyEdits, mtimeBeforeBodyEdits, 'F5: _chain.json must not be rewritten when slot definitions and Escaped flags are unchanged');

      // (3) Nhỏ 1: khóa một asset .prefab bằng FileShare.None khi xóa hàm trên MonoBehaviour -> phải từ chối kèm tên file bị khóa
      const lockedPrefab = path.join(projDir, 'Assets', 'LockedSceneUI.prefab');
      fs.writeFileSync(lockedPrefab, '%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!1 &1\nGameObject:\n  m_Name: UI\n');
      const unlockPrefab = await lockExclusive(lockedPrefab);
      fs.writeFileSync(heroFile, baseSrc.replace(
        'public void Act() { hp += 1; }\n    public void UnusedCb() { hp += 2; }',
        'public int Act() { hp += 50; return hp; }\n    public int Bonus() => 200;',
      ));
      const pLockedAsset = await post('patch', { domain: domainKey, noPartial: true });
      assert.equal(pLockedAsset.status, 'fallback', `locked asset must refuse hot patch, got: ${JSON.stringify(pLockedAsset)}`);
      assert.match(pLockedAsset.reason || '', /Assets\/LockedSceneUI\.prefab could not be read/i);
      await unlockPrefab();
      const pUnlockedAsset = await post('patch', { domain: domainKey });
      assert.equal(pUnlockedAsset.status, 'patch', `after unlocking prefab, patch should succeed, got: ${JSON.stringify(pUnlockedAsset)}`);

      await post('quit', {}).catch(() => {});
      return 'F2 lock recovery ok, F5 0 chain writes across 5 edits, Nho1 locked asset refused cleanly';
    } finally {
      for (const p of lockProcs) { try { p.kill(); } catch {} }
      if (daemonProc) { try { daemonProc.kill(); } catch {} }
      await sleep(150);
      fs.rmSync(work, { recursive: true, force: true });
    }
  });

  // Ca 8 (REVIEW-5 G1 + Nhỏ 2 + Nhỏ 3 + Nhỏ 4 + Nhỏ 6):
  // - Nhỏ 3: khi _chain.json bị khóa, kết quả vá có ghi chú cảnh báo và các lượt sửa thân kế tiếp lùi dần (>= 5 s, không sleep 15 ms mỗi lượt)
  // - Nhỏ 2 + G1: cả hai lần ghi lỗi, bản vá vẫn lưu phía Unity rồi daemon khởi động lại -> phát hiện lệch chainOrder/lastOrder như lỗi đọc,
  //   đổi domain (Play reload) hay gọi /resetchain đều KHÔNG xóa lỗi đọc đó; chỉ snapshot biên dịch đủ mới xóa
  // - Nhỏ 4: hoàn tác thân hàm thường về V0 khi chỉ có chainSaveDirty (không slot, không adapter, không lỗi đọc) vẫn hoàn tác nóng
  // - Nhỏ 6: đường NeedsReload khi evalrun trả lỗi báo ngay ok: false kèm lý do thay vì nuốt lỗi chờ hết giờ
  await runCase('8. REVIEW-5: Nho2 startup order mismatch & G1 read-error persistence, Nho3 retry backoff+note, Nho4 body V0 hot revert, Nho6 evalrun error surfaced', async () => {
    if (process.platform !== 'win32') return; // uses PowerShell FileShare.None Windows lock
    const work = fs.mkdtempSync(path.join(os.tmpdir(), 'ulab-r5-test-'));
    const buildDir = path.join(work, '_build');
    const projDir = path.join(work, 'proj');
    const labDir = path.join(projDir, 'Library', 'UnityLab');
    const scriptsDir = path.join(projDir, 'Assets', 'Scripts');
    fs.mkdirSync(path.join(buildDir, 'eng'), { recursive: true });
    fs.mkdirSync(path.join(buildDir, 'asm'), { recursive: true });
    fs.mkdirSync(labDir, { recursive: true });
    fs.mkdirSync(scriptsDir, { recursive: true });
    fs.mkdirSync(path.join(projDir, 'Packages'), { recursive: true });
    fs.writeFileSync(path.join(projDir, 'Packages', 'manifest.json'), '{"dependencies":{}}\n');

    let daemonProc = null;
    const lockProcs = [];
    const lockExclusive = async (targetFile) => {
      fs.mkdirSync(path.dirname(targetFile), { recursive: true });
      if (!fs.existsSync(targetFile)) fs.writeFileSync(targetFile, '{"lastSeq":1,"lastOrder":1,"chainOrder":0,"activeSlots":{},"revertAdapters":{}}');
      const ps = spawn('powershell', [
        '-NoProfile', '-NonInteractive', '-Command',
        `$s = [System.IO.File]::Open('${targetFile.replace(/'/g, "''")}', [System.IO.FileMode]::Open, [System.IO.FileAccess]::ReadWrite, [System.IO.FileShare]::None); [Console]::Out.WriteLine('LOCKED'); [Console]::Out.Flush(); [Console]::In.ReadLine() | Out-Null; $s.Dispose()`,
      ], { stdio: ['pipe', 'pipe', 'pipe'] });
      lockProcs.push(ps);
      await new Promise((resolve, reject) => {
        let out = '';
        const timer = setTimeout(() => reject(new Error('timeout waiting for FileShare.None lock on ' + targetFile)), 8000);
        ps.stdout.on('data', (chunk) => {
          out += chunk.toString();
          if (out.includes('LOCKED')) { clearTimeout(timer); resolve(); }
        });
        ps.on('exit', (code) => { clearTimeout(timer); reject(new Error('lock helper exited early: ' + code)); });
      });
      return async () => {
        if (ps.exitCode !== null) return;
        const done = new Promise((r) => ps.once('exit', r));
        try { ps.stdin.write('ok\n'); ps.stdin.end(); } catch {}
        await done;
      };
    };

    const startDaemon = async (extraArgs = []) => {
      const hpJson = path.join(labDir, 'hotpatch.json');
      try { fs.rmSync(hpJson, { force: true }); } catch {}
      const proc = spawn('dotnet', [HOT_DLL, 'serve', '--project', projDir, '--data', labDir, ...extraArgs], { stdio: 'ignore' });
      let port = 0;
      let hpToken = ''; // B10: daemon đòi token cho mọi lệnh trừ ping / warm
      for (let i = 0; i < 100; i++) {
        if (fs.existsSync(hpJson)) {
          try { const st = JSON.parse(fs.readFileSync(hpJson, 'utf8')); port = st.port; hpToken = st.token || ''; if (port > 0) break; } catch {}
        }
        await sleep(50);
      }
      assert.ok(port > 0, 'HotPatch daemon did not start');
      return {
        proc,
        port,
        post: async (ep, body) => {
          const res = await fetch(`http://127.0.0.1:${port}/${ep}`, {
            method: 'POST',
            headers: { 'Content-Type': 'application/json', 'X-HotPatch-Token': hpToken },
            body: JSON.stringify(body),
          });
          return res.json();
        },
      };
    };

    try {
      const heroFile = path.join(scriptsDir, 'Hero.cs');
      const baseSrc = `namespace R5Test {\n  public class Hero : UnityEngine.MonoBehaviour {\n    public int hp = 10;\n    public void Act() { hp += 1; }\n  }\n}\n`;
      fs.writeFileSync(heroFile, baseSrc);

      fs.writeFileSync(path.join(buildDir, 'eng', 'UnityStub.csproj'),
        '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>netstandard2.1</TargetFramework><AssemblyName>UnityEngine.CoreModule</AssemblyName><Optimize>false</Optimize><DebugType>portable</DebugType></PropertyGroup></Project>');
      fs.writeFileSync(path.join(buildDir, 'eng', 'Stub.cs'),
        'namespace UnityEngine { public class Object {} public class Component : Object {} public class Behaviour : Component {} public class MonoBehaviour : Behaviour {} }\n');
      execFileSync('dotnet', ['build', path.join(buildDir, 'eng', 'UnityStub.csproj'), '-c', 'Debug', '-o', path.join(buildDir, 'out'), '--nologo', '-v', 'q']);

      const engDll = path.join(buildDir, 'out', 'UnityEngine.CoreModule.dll');
      fs.writeFileSync(path.join(buildDir, 'asm', 'GameAsm.csproj'),
        `<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>netstandard2.1</TargetFramework><AssemblyName>Assembly-CSharp</AssemblyName><Optimize>false</Optimize><DebugType>portable</DebugType><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup><ItemGroup><Compile Include="${heroFile}" /><Reference Include="UnityEngine.CoreModule"><HintPath>${engDll}</HintPath></Reference></ItemGroup></Project>`);
      const scriptAsmDir = path.join(projDir, 'Library', 'ScriptAssemblies');
      fs.mkdirSync(scriptAsmDir, { recursive: true });
      execFileSync('dotnet', ['build', path.join(buildDir, 'asm', 'GameAsm.csproj'), '-c', 'Debug', '-o', scriptAsmDir, '--nologo', '-v', 'q']);

      const outDll = path.join(scriptAsmDir, 'Assembly-CSharp.dll');
      const stamp = String(BigInt(Math.floor(fs.statSync(outDll).mtimeMs)) * 10000n + 621355968000000000n);
      const b64Refs = execFileSync('powershell', [
        '-NoProfile', '-Command',
        '$rtDir = [System.IO.Path]::GetDirectoryName([object].Assembly.Location); $arr = @(Get-ChildItem "$rtDir\\*.dll" | Where-Object { $_.Name -match "^(System\\.|netstandard|mscorlib)" } | Select-Object -ExpandProperty FullName); [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(($arr | ConvertTo-Json -Compress)))',
      ]).toString().trim();
      const sysRefs = JSON.parse(Buffer.from(b64Refs, 'base64').toString('utf8'));
      const refs = [...(Array.isArray(sysRefs) ? sysRefs : [sysRefs]), engDll];

      const makeCtx = (domain, applied = 0) => ({
        project: projDir.replace(/\\/g, '/'),
        domain,
        codeOptimization: 'Debug',
        supported: true,
        applied,
        sgHotReload: false,
        inlineCheck: true,
        hotFields: true,
        newTypes: true,
        hotRef: true,
        crossAsm: true,
        assemblies: [{
          name: 'Assembly-CSharp',
          output: outDll.replace(/\\/g, '/'),
          sources: [heroFile.replace(/\\/g, '/')],
          defines: [],
          references: refs.map((r) => r.replace(/\\/g, '/')),
          unsafe: false,
          langVersion: '9.0',
          stamp,
          args: [],
          responseFiles: [],
          loaded: true,
        }],
      });

      const d1 = await startDaemon();
      daemonProc = d1.proc;
      const dom1 = 888000001;
      await d1.post('snapshot', { domain: dom1, ctx: makeCtx(1, 0) });

      // (1) Nhỏ 4: khóa _chain.json trước lượt vá đầu tiên để NextGen/NextPatchOrder đặt chainSaveDirty=true khi CHƯA có slot/adapter nào;
      // sửa thân hàm thường rồi hoàn tác về baseSrc -> phải hoàn tác nóng (status='patch', needsReload=false), KHÔNG đòi nạp lại domain!
      const chainFile = path.join(labDir, 'hotpatch-base', '_chain.json');
      let unlockChain = await lockExclusive(chainFile);
      fs.writeFileSync(heroFile, baseSrc.replace('hp += 1;', 'hp += 9;'));
      const pBody = await d1.post('patch', { domain: dom1 });
      assert.equal(pBody.status, 'patch', `body patch while _chain.json locked failed: ${JSON.stringify(pBody)}`);
      assert.ok((pBody.notes || []).some((n) => /could not save hot-patch chain state/i.test(n)),
        `Nho3: expected chain save warning note on body patch, got notes=${JSON.stringify(pBody.notes)}`);

      // Sửa thân hàm thuần 3 lần liên tiếp trong cửa sổ backoff < 5 s: vẫn nóng, có ghi chú cảnh báo, không tốn sleep lặp
      for (let i = 0; i < 3; i++) {
        fs.writeFileSync(heroFile, baseSrc.replace('hp += 1;', `hp += ${30 + i};`));
        const pb = await d1.post('patch', { domain: dom1 });
        assert.equal(pb.status, 'patch', `body backoff edit ${i} failed: ${JSON.stringify(pb)}`);
        assert.ok((pb.notes || []).some((n) => /could not save hot-patch chain state/i.test(n)));
      }

      fs.writeFileSync(heroFile, baseSrc);
      const pBodyRevert = await d1.post('patch', { domain: dom1, ctx: makeCtx(1, 1) });
      assert.equal(pBodyRevert.status, 'patch', `Nho4: reverting body-only patch with chainSaveDirty must stay hot, got: ${JSON.stringify(pBodyRevert)}`);
      assert.equal(!!pBodyRevert.needsReload, false, 'Nho4: needsReload must be false on body-only V0 revert');
      await unlockChain();

      // Cho phép lưu sạch _chain.json qua snapshot trước khi khóa lại để kiểm Nhỏ 3 + Nhỏ 2
      await d1.post('snapshot', { domain: dom1, ctx: makeCtx(1, 0) });

      // (2) Nhỏ 3 + Nhỏ 2: khóa _chain.json, chạy vá đổi khai báo (cả 2 lần ghi lỗi), kiểm ghi chú cảnh báo,
      // lưu bản vá vào Library/UnityLab/hotpatch như Unity làm, rồi kill daemon & khởi động lại -> phát hiện lệch chainOrder ngay lúc mở!
      unlockChain = await lockExclusive(chainFile);
      fs.writeFileSync(heroFile, baseSrc.replace('public void Act() { hp += 1; }', 'public int Act() { hp += 10; return hp; }'));
      const pDeclLocked = await d1.post('patch', { domain: dom1, ctx: makeCtx(1, 0) });
      assert.equal(pDeclLocked.status, 'patch', `decl patch 1 should succeed in memory: ${JSON.stringify(pDeclLocked)}`);
      assert.ok((pDeclLocked.notes || []).some((n) => /could not save hot-patch chain state/i.test(n)),
        `Nho3: expected warning note when _chain.json write fails, got: ${JSON.stringify(pDeclLocked.notes)}`);

      // Giả lập Unity đã áp và lưu bản vá mới nhất vào Library/UnityLab/hotpatch/Assembly-CSharp.json trước khi daemon chết đột ngột
      const savedHpDir = path.join(labDir, 'hotpatch');
      fs.mkdirSync(savedHpDir, { recursive: true });
      fs.writeFileSync(path.join(savedHpDir, 'Assembly-CSharp.json'), JSON.stringify(pDeclLocked.patches[0]));

      try { d1.proc.kill(); } catch {}
      for (let i = 0; i < 40; i++) {
        if (d1.proc.exitCode !== null) break;
        await sleep(50);
      }
      await unlockChain();

      // Daemon mới khởi động: _chain.json trên đĩa vẫn ở chainOrder=0 trong khi Assembly-CSharp.json của Unity có -c<N>-<N> -> báo lỗi đọc!
      const d2 = await startDaemon();
      daemonProc = d2.proc;
      fs.writeFileSync(heroFile, baseSrc.replace('public void Act() { hp += 1; }', 'public int Act() { hp += 99; return hp; }\n    public int Extra() => 1;'));
      const pAfterRestart = await d2.post('patch', { domain: dom1, ctx: makeCtx(1, 1) });
      assert.equal(pAfterRestart.status, 'fallback', `Nho2: expected fallback after restart with stale _chain.json, got: ${JSON.stringify(pAfterRestart)}`);
      assert.match(pAfterRestart.reason || '', /out of sync with Unity's applied hot patch/i);

      // G1: nạp lại domain khi vào Play (domain 2, stamp giữ nguyên, applied=1) hoặc gọi /resetchain đều KHÔNG được xóa lỗi đọc _chain.json!
      const dom2 = 888000002;
      const pAfterPlayReload = await d2.post('patch', { domain: dom2, ctx: makeCtx(2, 1) });
      assert.equal(pAfterPlayReload.status, 'fallback', 'G1: Play domain reload must NOT clear chainReadError');
      assert.match(pAfterPlayReload.reason || '', /out of sync with Unity's applied hot patch/i);

      await d2.post('resetchain', {});
      const pAfterReset = await d2.post('patch', { domain: dom2, ctx: makeCtx(2, 1) });
      assert.equal(pAfterReset.status, 'fallback', 'G1: /resetchain must NOT clear chainReadError');

      // Chỉ khi biên dịch đủ thật sự (xóa bản vá lưu đĩa + snapshot với applied=0) thì mới xóa chainReadError
      fs.rmSync(savedHpDir, { recursive: true, force: true });
      fs.writeFileSync(heroFile, baseSrc);
      await d2.post('snapshot', { domain: 888000003, ctx: makeCtx(3, 0) });
      fs.writeFileSync(heroFile, baseSrc.replace('public void Act() { hp += 1; }', 'public int Act() { hp += 7; return hp; }'));
      const pRecovered = await d2.post('patch', { domain: 888000003 });
      assert.equal(pRecovered.status, 'patch', `expected recovery after clean full-compile snapshot, got: ${JSON.stringify(pRecovered)}`);
      await d2.post('quit', {}).catch(() => {});
      for (let i = 0; i < 40 && d2.proc.exitCode === null; i++) await sleep(50);

      // REVIEW-6 (2): ở lab, thư mục bản vá lưu là của chung; bản vá của phiên KHÁC (tag khác) có chain cao hơn không được làm phiên này báo lệch.
      // Đối chứng: cùng file nhưng mang tag của chính phiên thì phải báo lệch (bộ lọc thật sự phân biệt).
      fs.mkdirSync(savedHpDir, { recursive: true });
      const savedTpl = { ...pDeclLocked.patches[0] };
      const asmName = savedTpl.assembly || 'Assembly-CSharp';
      const writeSaved = (id) => fs.writeFileSync(path.join(savedHpDir, asmName + '.json'), JSON.stringify({ ...savedTpl, id }));
      const declEdit = (n) => baseSrc.replace('public void Act() { hp += 1; }', `public int Act() { hp += ${n}; return hp; }
    public int Extra${n}() => ${n};`);
      writeSaved(`OTHERSESSION_${asmName}-c999999-999999`);
      const d3 = await startDaemon(['--tag', 'MINE_']);
      daemonProc = d3.proc;
      fs.writeFileSync(heroFile, declEdit(41));
      const pForeign = await d3.post('patch', { domain: 888000004, ctx: makeCtx(3, 1) });
      assert.ok(!/out of sync with Unity's applied hot patch/i.test(pForeign.reason || ''),
        `lab: another session's saved patch must not mark this session out of sync, got: ${JSON.stringify(pForeign)}`);
      await d3.post('quit', {}).catch(() => {});
      for (let i = 0; i < 40 && d3.proc.exitCode === null; i++) await sleep(50);
      writeSaved(`MINE_${asmName}-c999999-999999`);
      const d4 = await startDaemon(['--tag', 'MINE_']);
      daemonProc = d4.proc;
      fs.writeFileSync(heroFile, declEdit(42));
      const pOwn = await d4.post('patch', { domain: 888000004, ctx: makeCtx(3, 1) });
      assert.equal(pOwn.status, 'fallback', `lab: this session's own newer saved patch must still be detected, got: ${JSON.stringify(pOwn)}`);
      assert.match(pOwn.reason || '', /out of sync with Unity's applied hot patch/i);
      await d4.post('quit', {}).catch(() => {});
    } finally {
      for (const p of lockProcs) { try { p.kill(); } catch {} }
      if (daemonProc) { try { daemonProc.kill(); } catch {} }
      await sleep(150);
      fs.rmSync(work, { recursive: true, force: true });
    }

    // (3) Nhỏ 6 + G3 trên fake bridge: NeedsReload lúc Play trả ok: false ngay, và ở Edit mode khi evalrun báo lỗi thì báo ngay thay vì treo chờ hết giờ
    const fb = await createFakeBridge({
      isPlaying: true,
      noCodeChange: true,
      hotPatchResponse: { status: 'fallback', reason: 'reverted Spawn (return type bool -> baseline void)', needsReload: true },
      evalRunResponse: { ok: false, error: 'eval is disabled for this project (Library/UnityLab/no-eval)' },
    });
    try {
      // G3: đang Play không có restartPlay -> trả ngay ok: false với thông báo rõ
      const rPlay = await compile(fb.projDir, { timeoutMs: 5000 });
      assert.equal(rPlay.ok, false, 'G3: NeedsReload in Play must return ok: false');
      assert.equal(rPlay.needsReload, true);
      assert.ok((rPlay.errors || []).some((e) => /reverting this needs a domain reload: stop Play/i.test(e)),
        `G3: expected clear Play revert error, got: ${JSON.stringify(rPlay)}`);

      // Nhỏ 6: ở Edit mode, /evalrun trả ok: false -> phải báo lỗi ngay < 2 s thay vì nuốt lỗi chờ tới timeoutMs!
      fb.state.isPlaying = false;
      const tEdit0 = Date.now();
      const rEditFail = await compile(fb.projDir, { timeoutMs: 8000 });
      const elapsed = Date.now() - tEdit0;
      assert.equal(rEditFail.ok, false, 'Nho6: evalrun failure must return ok: false');
      assert.ok(elapsed < 4000, `Nho6: expected immediate error without waiting for timeout, took ${elapsed} ms`);
      assert.ok((rEditFail.errors || []).some((e) => /could not trigger domain reload after revert.*eval is disabled/i.test(e)),
        `Nho6: expected reload trigger error message, got: ${JSON.stringify(rEditFail)}`);
      // REVIEW-6 (1): nạp lại domain không thành thì daemon phải giữ chain state (không /resetchain), để lần compile sau vẫn đòi reload
      assert.equal(fb.stats.resetChains, 0, 'REVIEW-6: /resetchain must not be sent when the domain reload was not triggered');

      // REVIEW-6 (1): có Library/UnityLab/no-eval thì từ chối trước khi xóa bản vá (không gửi hotpatch rỗng)
      const noEvalDir = path.join(fb.projDir, 'Library', 'UnityLab');
      fs.mkdirSync(noEvalDir, { recursive: true });
      fs.writeFileSync(path.join(noEvalDir, 'no-eval'), '');
      const hpBefore = fb.stats.requests.filter((q) => q.cmd === 'hotpatch').length;
      const rNoEval = await compile(fb.projDir, { timeoutMs: 8000 });
      assert.equal(rNoEval.ok, false, 'REVIEW-6: no-eval revert must return ok: false');
      assert.ok((rNoEval.errors || []).some((e) => /eval is disabled for this project/i.test(e)), `REVIEW-6: expected no-eval reason, got: ${JSON.stringify(rNoEval)}`);
      assert.equal(fb.stats.requests.filter((q) => q.cmd === 'hotpatch').length, hpBefore, 'REVIEW-6: no-eval must not clear the live patches first');
      assert.equal(fb.stats.resetChains, 0, 'REVIEW-6: no-eval must not reset chain state');
      fs.rmSync(path.join(noEvalDir, 'no-eval'), { force: true });
    } finally {
      await fb.close();
    }
    return 'Nho2/G1 mismatch & persistence ok, Nho3 backoff+note ok, Nho4 hot V0 body revert ok, G3/Nho6 Play & evalrun errors surfaced';
  });

  const failed = results.filter((r) => !r.ok);
  return { ok: failed.length === 0, total: results.length, passed: results.length - failed.length, failed: failed.length, results };
}

const isDirectRun = process.argv[1] && path.resolve(process.argv[1]).toLowerCase() === path.resolve(fileURLToPath(import.meta.url)).toLowerCase();
if (isDirectRun) {
  const res = await runBgCompileTests({ log: true });
  if (!res.ok) {
    console.error(`✘ ${res.failed}/${res.total} bg-compile tests failed`);
    process.exitCode = 1;
  } else {
    console.log(`✔ ${res.passed}/${res.total} bg-compile tests passed`);
  }
}
