// watch-trace.mjs — Unity Test Framework runner (runTests), PlayerLoop expression sampler (watchValues) & ephemeral method logpoints (traceMethod).
import fs from 'node:fs';
import { debugSwallow } from '../debug-log.mjs';
import { storeFor } from '../lab.mjs';
import { dialogText } from '../dialogs.mjs';
import { withSharedTurn, markSharedTurnEnteredPlay, classifyCompileErrors } from '../shared.mjs';
import { isClientDisconnected, emitProgress } from '../reqctx.mjs';
import { compileSummary } from './formatters.mjs';
import {
  missingHotPatchMessage, sleep, norm, reclaimStopPlay, settleFirst, call, dataDir, mppmClone, hasCap, status,
  unityRunning, unityDialogs, stallMs, peekUnity, withLogTail, waitEditorIdle, evalCompile, waitStatusOrBridge,
  hasKeptPlay, runCmd, hotPost, hotCtx, hotDaemon, getLastApplied, setLastApplied, clearLastApplied, awaitHotSnapshot,
  compile, autoRunning,
} from './core.mjs';

// ---------- test: Unity Test Framework ----------
// Unity bắt đầu lượt chạy rồi trả ngay { id, file }; kết quả ghi ra file khi xong (PlayMode test nạp lại domain giữa chừng nên
// không giữ kết nối). -> { ok, total, passed, failed, skipped, inconclusive, ms, failures: [{name, message, stack, output}], ... }
// Treo: chưa test nào bắt đầu sau startTimeoutMs (Test Runner mất cảnh test, hộp thoại...) thì bỏ chờ sớm; hết timeoutMs thì báo test
// đang chạy dở. Cả hai: hủy lượt (thoát Play, xóa dấu lượt đang chạy) để Editor dùng tiếp được.
export async function runTests(project, opts = {}) {
  if (!storeFor(project)) {
    return withSharedTurn(
      {
        dataDirFn: dataDir,
        project,
        cmd: 'test',
        detail: opts.filter || opts.mode || 'edit',
        onReclaimPlay: () => reclaimStopPlay(project),
      },
      async () => {
        if (opts.mode === 'play') markSharedTurnEnteredPlay(dataDir, project);
        return runTestsInner(project, opts);
      }
    );
  }
  return runTestsInner(project, opts);
}

async function runTestsInner(project, { mode = 'edit', filter, names, category, assembly, fresh, autoCompile = true, strict = false, analyze = undefined, noAnalyze = false, timeoutMs = 600000, startTimeoutMs = 120000 } = {}) {
  const t0 = Date.now();
  // Nếu scenario trước dừng ở bước lỗi và giữ Play mở, thoát Play trước để autoCompile / Test Runner chạy sạch như cũ
  const sPre = await status(project, 3000);
  if (sPre?.isPlaying && hasKeptPlay(project, sPre)) await runCmd(project, 'stop').catch(() => {});
  let compiledStep = null;
  let compileWarnings = undefined;
  let foreignCompileNote = null;
  if (autoCompile !== false) {
    let cr;
    try { cr = await compile(project, { wait: true, ifChanged: true, strict, analyze, noAnalyze }); }
    catch (e) { return { ok: false, error: e.message }; }
    if (cr.foreignCompileNote) foreignCompileNote = cr.foreignCompileNote;
    if (cr.warnings?.length) compileWarnings = cr.warnings;
    if (!cr.ok) {
      const [head, ...rest] = compileSummary(cr);
      return {
        ok: false, error: head, errors: rest.map((l) => l.trimStart()),
        ...(compileWarnings ? { warnings: compileWarnings } : {}),
        ...(foreignCompileNote ? { foreignCompileNote } : {}),
      };
    }
    if (!cr.unchanged) compiledStep = compileSummary(cr).slice(0, 24).join('\n');
  }
  // vừa biên dịch xong Unity có thể còn nạp domain thêm lượt nữa (cổng tạm tắt): chờ rảnh, dừng sớm nếu Unity đứng yên / hiện hộp thoại
  const idle0 = await waitEditorIdle(project, { t0, phase: 'test-wait-idle' });
  if (!idle0.ok) return { ok: false, stalled: true, error: withLogTail(idle0.stallReason, idle0.diag) };
  const s = idle0.status;
  if (s.hasCompileErrors) {
    const cls = classifyCompileErrors(dataDir, project, s.compileErrors || []);
    if (cls.anyForeign) {
      return {
        ok: false,
        error: cls.allForeign ? `Unity has compile errors (not from your changes): ${cls.summaryNote}` : 'Unity has compile errors: fix them before running tests',
        errors: cls.annotatedErrors,
        foreignCompileNote: cls.summaryNote,
      };
    }
    return { ok: false, error: 'Unity has compile errors: fix them before running tests', errors: s.compileErrors || [] };
  }
  const r = await call(project, 'test', { body: { mode, filter, names, category, assembly, fresh: !!fresh }, timeoutMs: 120000 });
  if (r.ok === false) return r;
  const t1 = Date.now();
  const progressFile = r.file.replace(/\.json$/, '.progress.json');
  const readProgress = () => { try { return JSON.parse(fs.readFileSync(progressFile, 'utf8')); } catch { return null; } };
  const giveUp = async (error) => {
    const c = await call(project, 'test', { body: { cancel: true }, timeoutMs: 30000 }).catch(() => null);
    return { ok: false, error: error + (c?.stoppedPlay ? ' · cancelled the run and left Play' : ''), id: r.id };
  };
  let lastCheck = 0;
  let lastBlockerCheck = 0;
  let lastProgressFinished = -1;
  while (Date.now() - t0 < timeoutMs) {
    if (isClientDisconnected()) return giveUp('cancelled by client');
    if (Date.now() - lastCheck > 400 && !fs.existsSync(r.file)) {
      lastCheck = Date.now();
      const p = readProgress();
      if (p && typeof p.finished === 'number' && p.finished !== lastProgressFinished) {
        lastProgressFinished = p.finished;
        emitProgress(p.finished, p.total || undefined, p.current ? `running ${p.current} (${p.finished} finished)` : `${p.finished} test(s) finished`);
      }
      if (Date.now() - t1 > startTimeoutMs && (!p || (!p.current && !p.finished)))
        return giveUp(`no test started within ${Math.round(startTimeoutMs / 1000)} s (the test runner lost its scene, a dialog is open, or a [OneTimeSetUp] hangs)`);
      if (Date.now() - t1 > Math.min(6000, stallMs()) && Date.now() - lastBlockerCheck > 3000 && (!p || (!p.current && !p.finished))) {
        lastBlockerCheck = Date.now();
        const pk = await peekUnity(project, 1000);
        if (pk.portState === 'refused' && !unityRunning(project)) return { ok: false, error: 'Unity exited while starting tests (inspect Library/UnityLab/unity-batch.log)', id: r.id };
        if ((pk.mainThreadLagMs >= 2500 || pk.portState === 'busy') && s.batchMode !== true) {
          const ds = await unityDialogs(project);
          if (ds.length) return giveUp(`Unity is blocked by a dialog (${ds.map(dialogText).join(' · ')}) before tests could start: use unity_dialog or ask the user`);
        }
      }
    }
    if (fs.existsSync(r.file)) {
      let res = null;
      try { res = JSON.parse(fs.readFileSync(r.file, 'utf8')); } catch (e) { debugSwallow('watchTrace.readResult', e); }
      if (res) {
        // PlayMode: kết quả có trước khi Unity thoát Play và mở lại scene cũ: chờ xong bằng /wait v2 thay vì ngủ vòng 50 ms
        await waitStatusOrBridge(project, { wantNotPlaying: true }, (st) => !st.isPlaying && !st.isCompiling && !st.isUpdating, { timeoutMs: 12000, intervalMs: 50 }).catch(() => null);
        return {
          ...res,
          ...(compiledStep ? { compiled: compiledStep } : {}),
          ...(compileWarnings ? { warnings: compileWarnings } : {}),
          ...(foreignCompileNote ? { foreignCompileNote } : {}),
          mode: r.mode,
          wallMs: Date.now() - t0,
        };
      }
    }
    await sleep(50);
  }
  const p = readProgress();
  const where = p?.current ? ` · stuck in ${p.current} for ${Math.round((Date.now() - p.since) / 1000)} s` : '';
  return giveUp(`not done after ${Math.round(timeoutMs / 1000)} s (test hung, or Unity shows a dialog / was closed)${where}${p ? ` · ${p.finished} test(s) finished` : ''}`);
}

// ---------- watch: chuỗi giá trị biểu thức theo từng khung hình trong PlayerLoop (Core/Watch.cs) ----------

function buildWatchSnippet(exprs, until) {
  const total = exprs.length + (until ? 1 : 0);
  const parts = [`var __r = new object[${total}];`, `var __err = new bool[${total}];`];
  exprs.forEach((ex, i) => {
    parts.push(
      `try {\n#line 1 "expr[${i}]"\n__r[${i}] = (object)(${ex});\n#line default\n} catch (global::System.Exception __e) { __r[${i}] = __e; __err[${i}] = true; }`
    );
  });
  if (until) {
    const k = exprs.length;
    parts.push(
      `try {\n#line 1 "until"\n__r[${k}] = (bool)(${until});\n#line default\n} catch (global::System.Exception __e) { __r[${k}] = __e; __err[${k}] = true; }`
    );
  }
  parts.push('return new object[] { __r, __err };');
  return parts.join('\n');
}

function runWithProjectTurn(project, cmd, detail, fn) {
  if (storeFor(project)) return fn();
  return withSharedTurn(
    {
      dataDirFn: dataDir,
      project,
      cmd,
      detail: detail || null,
      onReclaimPlay: () => reclaimStopPlay(project),
    },
    fn
  );
}

export async function watchValues(project, opts = {}) {
  const { exprs = [], frames, seconds, every = 1, until, pause = false, timeoutMs } = opts;
  const t0 = Date.now();
  const list = (Array.isArray(exprs) ? exprs : typeof exprs === 'string' ? [exprs] : [])
    .map((x) => String(x).trim())
    .filter(Boolean);
  const untilCode = typeof until === 'string' && until.trim() ? until.trim() : '';
  if (!list.length && !untilCode) {
    return { ok: false, error: 'watch requires at least one expression in exprs (or an until condition)', ms: 0 };
  }

  const detail = until || list[0] || null;
  const started = await runWithProjectTurn(project, 'watch', detail, async () => {
    const clone = mppmClone(project);
    let c;
    try {
      c = await evalCompile(clone ? clone.main : project, buildWatchSnippet(list, untilCode));
    } catch (e) {
      return {
        done: {
          ok: false,
          ...(e?.stalled ? { stalled: true, diag: e.diag } : {}),
          ...(e?.paused ? { code: 'paused', paused: true } : {}),
          ...(e?.licenseError ? { code: 'license_invalid', licenseError: true } : {}),
          error: e.message,
          ms: Date.now() - t0,
        },
      };
    }
    if (!c.ok) return { done: { ...c, ms: Date.now() - t0 } };

    const start = await call(project, 'watch', {
      body: {
        dll: c.dll,
        pdb: c.pdb,
        type: c.type,
        exprs: list,
        ...(frames !== undefined ? { frames: Number(frames) } : {}),
        ...(seconds !== undefined ? { seconds: Number(seconds) } : {}),
        every: Math.max(1, Number(every) || 1),
        hasUntil: !!untilCode,
        until: untilCode,
        pause: !!pause,
      },
      timeoutMs: 30000,
    });
    if (start.ok === false) return { done: { ...start, compileMs: c.compileMs, ms: Date.now() - t0 } };
    return { c };
  });
  if (started.done) return started.done;
  const { c } = started;

  const maxWait = timeoutMs || Math.max(30000, ((Number(seconds) || (Number(frames) ? Number(frames) / 10 : 15)) + 15) * 1000);
  const tPoll = Date.now();
  const useWait3 = hasCap(project, 'wait3');
  let delay = 15;
  for (;;) {
    if (isClientDisconnected()) {
      await call(project, 'watch', { body: { cancel: true }, timeoutMs: 5000 }).catch((e) => debugSwallow('watchTrace.watchCancel', e));
      return { ok: false, error: 'CLI client disconnected', compileMs: c.compileMs, ms: Date.now() - t0 };
    }
    if (useWait3) {
      const rem = Math.max(50, maxWait - (Date.now() - tPoll));
      const wr = await waitStatusOrBridge(project, { wantWatchDone: true }, null, { timeoutMs: rem, intervalMs: 30, abortOnDisconnect: true });
      if (wr?.disconnected || isClientDisconnected()) {
        await call(project, 'watch', { body: { cancel: true }, timeoutMs: 5000 }).catch((e) => debugSwallow('watchTrace.watchCancel', e));
        return { ok: false, error: 'CLI client disconnected', compileMs: c.compileMs, ms: Date.now() - t0 };
      }
    } else {
      await sleep(delay);
      delay = Math.min(50, Math.round(delay * 1.4));
      if (isClientDisconnected()) {
        await call(project, 'watch', { body: { cancel: true }, timeoutMs: 5000 }).catch((e) => debugSwallow('watchTrace.watchCancel', e));
        return { ok: false, error: 'CLI client disconnected', compileMs: c.compileMs, ms: Date.now() - t0 };
      }
    }
    const r = await call(project, 'watch', { body: { read: true }, timeoutMs: 30000 });
    if (r.ok === false || r.done) {
      return {
        ...r,
        ...(c.repairNote ? { repairNote: c.repairNote } : {}),
        compileMs: c.compileMs,
        ms: Date.now() - t0,
      };
    }
    if (Date.now() - tPoll > maxWait) {
      await call(project, 'watch', { body: { cancel: true }, timeoutMs: 5000 }).catch((e) => debugSwallow('watchTrace.watchCancel', e));
      return {
        ok: false,
        error: `watch timed out after ${Math.round(maxWait / 1000)} s (${r.frames ?? 0}/${r.wantFrames || '?'} frames, ${r.elapsedSeconds ?? 0}s; is Time.timeScale 0 or Editor blocked?)`,
        compileMs: c.compileMs,
        ms: Date.now() - t0,
      };
    }
    if (useWait3) await sleep(15);
  }
}

// ---------- trace: logpoint hàm tạm thời không sửa đĩa qua đường vá nóng (tools/hotpatch TracePatch.cs + Core/Trace.cs) ----------

let traceSeq = 0;

export async function traceMethod(
  project,
  { method, frames, seconds, calls, args = true, expr, max = 50, ttlMs, timeoutMs } = {}
) {
  const t0 = Date.now();
  const methodSpec = String(method || '').trim();
  if (!methodSpec) {
    return {
      ok: false,
      error: 'trace requires a method name (e.g. "Namespace.Type.Method" or "Type.Method")',
      ms: 0,
    };
  }

  let setup = null;
  const setupOut = await runWithProjectTurn(project, 'trace', methodSpec, async () => {
    if (autoRunning.has(project)) await autoRunning.get(project);
    await settleFirst(project, 'trace');
    await awaitHotSnapshot(project);

    const w0 = await waitEditorIdle(project, { t0, phase: 'trace-wait-idle', maxMs: 60000 });
    if (!w0.ok) {
      return {
        done: {
          ok: false,
          stalled: true,
          error: withLogTail(w0.stallReason, w0.diag),
          diag: w0.diag,
          ms: Date.now() - t0,
        },
      };
    }
    const s0 = w0.status;
    if (s0.hasCompileErrors) {
      return {
        done: {
          ok: false,
          error: 'Unity has compile errors: fix them before tracing a method',
          errors: s0.compileErrors || [],
          ms: Date.now() - t0,
        },
      };
    }
    if ((Number(frames) > 0 || Number(seconds) > 0) && !s0.isPlaying) {
      return {
        done: {
          ok: false,
          error: 'trace with frames or seconds requires Play mode (in EditMode, pass calls: N)',
          ms: Date.now() - t0,
        },
      };
    }

    const daemonProj = mppmClone(project)?.main || project;
    const port = await hotDaemon(daemonProj);
    if (!port) {
      return { done: { ok: false, error: missingHotPatchMessage(), ms: Date.now() - t0 } };
    }
    const key = s0.processId * 1000000 + s0.domain;
    const prevLast = getLastApplied(project, key);
    const traceId = (((Date.now() & 0x7ffff) * 1000 + (++traceSeq % 1000)) | 1) >>> 0 & 0x7fffffff;
    const exprCode = typeof expr === 'string' && expr.trim() ? expr.trim() : '';

    const postDaemon = async (op, body) => {
      const reqBody = {
        domain: key,
        clientProject: norm(daemonProj),
        messages: s0.messageDriver === true,
        messageProxies: s0.messageProxies === true,
        ...body,
      };
      let r = await hotPost(port, op, reqBody, 60000);
      if (r.status === 'needctx') {
        const ctx = await hotCtx(daemonProj);
        if (ctx.ok === false) return { status: 'unsupported', reason: 'hotctx failed: ' + ctx.error };
        r = await hotPost(port, op, { ...reqBody, ctx }, 60000);
      }
      return r;
    };

    const tPatch0 = Date.now();
    let tr;
    try {
      tr = await postDaemon('trace', {
        method: methodSpec,
        traceId,
        captureArgs: args !== false,
        expr: exprCode,
        ...(frames !== undefined ? { frames: Number(frames) } : {}),
        ...(seconds !== undefined ? { seconds: Number(seconds) } : {}),
        ...(calls !== undefined ? { calls: Number(calls) } : {}),
        ...(ttlMs !== undefined ? { ttlMs: Number(ttlMs) } : {}),
      });
    } catch (e) {
      return { done: { ok: false, error: e.message, ms: Date.now() - t0 } };
    }
    if (tr.status !== 'patch') {
      return {
        done: {
          ok: false,
          error: tr.reason || (tr.errors?.length ? 'trace compile error' : tr.status || 'trace failed'),
          ...(tr.errors?.length ? { errors: tr.errors } : {}),
          ms: Date.now() - t0,
        },
      };
    }

    let patchMs = Date.now() - tPatch0;
    setup = { s0, daemonProj, port, key, prevLast, traceId, tr, postDaemon, patchMs };

    let earlyErr = null;
    try {
      const applyRes = await call(project, 'hotpatch', {
        body: {
          patches: tr.patches,
          seq: tr.seq,
          daemon: tr.daemon,
          newTypes: tr.newTypes,
          ephemeral: true,
        },
        timeoutMs: 60000,
      });
      patchMs = Date.now() - tPatch0;
      setup.patchMs = patchMs;
      if (applyRes.ok === false && applyRes.error) {
        earlyErr = { ok: false, error: `applying trace patch failed: ${applyRes.error}`, ms: Date.now() - t0 };
      } else {
        const failed = (applyRes.methods || []).filter((m) => !m.ok);
        if (failed.length) {
          const reasons = failed.map((m) => {
            const err = m.inlined
              ? String(m.error || '').replace(/:\s*needs a full compile$/i, ' (switch Editor to Debug mode to trace short inlined methods)')
              : m.error;
            return `${m.name}: ${err}`;
          });
          earlyErr = {
            ok: false,
            error: `cannot trace ${tr.resolvedMethod || methodSpec}: ${reasons.join(' | ')}`,
            ms: Date.now() - t0,
          };
        } else {
          const startRes = await call(project, 'trace', {
            body: {
              action: 'start',
              id: traceId,
              method: tr.resolvedMethod || methodSpec,
              ...(frames !== undefined ? { frames: Number(frames) } : {}),
              ...(seconds !== undefined ? { seconds: Number(seconds) } : {}),
              ...(calls !== undefined ? { calls: Number(calls) } : {}),
              ...(tr.leaseMs ? { ttlMs: Number(tr.leaseMs) } : {}),
              max: Math.max(1, Number(max) || 50),
              hasArgs: args !== false,
              hasExpr: !!exprCode,
              expr: exprCode,
            },
            timeoutMs: 30000,
          });
          if (startRes.ok === false) {
            earlyErr = { ...startRes, patchMs, ms: Date.now() - t0 };
          }
        }
      }
    } catch (e) {
      await untraceCleanup(setup).catch((ce) => debugSwallow('watchTrace.setupCleanup', ce));
      throw e;
    }
    if (earlyErr) {
      await untraceCleanup(setup).catch((ce) => debugSwallow('watchTrace.earlyCleanup', ce));
      return { done: earlyErr };
    }
    return { started: true, setup };
  });

  if (setupOut.done) return setupOut.done;
  const ctx = setupOut.setup;
  const { s0, daemonProj, port, key, prevLast, traceId, tr, postDaemon, patchMs } = ctx;

  async function untraceCleanup(c) {
    let restored = false;
    await call(project, 'trace', { body: { action: 'stop', id: c.traceId }, timeoutMs: 5000 }).catch((e) => debugSwallow('watchTrace.traceStop', e));
    try {
      const curNow = await status(project, 3000).catch((e) => { debugSwallow('watchTrace.untraceStatus', e); return null; });
      if (curNow && curNow.domain !== undefined && (curNow.processId !== c.s0.processId || curNow.domain !== c.s0.domain)) {
        const newKey = curNow.processId * 1000000 + curNow.domain;
        await hotPost(c.port, 'untrace', { domain: newKey, clientProject: norm(c.daemonProj), traceId: c.traceId }, 5000).catch((e) => debugSwallow('watchTrace.untraceNewDomain', e));
        clearLastApplied(project);
        restored = true;
      } else {
        const un = await c.postDaemon('untrace', { traceId: c.traceId });
        if (un?.status === 'stale') {
          // Phiên trace này đã quá hạn và một phiên mới đang hoạt động: không ghi đè
        } else if (un?.status === 'nochange') {
          clearLastApplied(project);
          restored = true;
        } else if (un?.status === 'patch' || un?.status === 'fallback' || un?.status === 'errors') {
          await runWithProjectTurn(project, 'trace', methodSpec, async () => {
            if (un.status === 'patch') {
              const ua = await call(project, 'hotpatch', {
                body: {
                  patches: un.patches,
                  seq: un.seq,
                  daemon: un.daemon,
                  newTypes: un.newTypes,
                },
                timeoutMs: 60000,
              });
              restored = ua?.ok !== false;
              const diskSame = !!(c.tr.diskFp && un.diskFp && c.tr.diskFp === un.diskFp);
              if ((un.patches || []).length === 0) {
                clearLastApplied(project);
              } else if (diskSame && c.prevLast && un.seq !== undefined && un.daemon) {
                setLastApplied(project, { ...c.prevLast, seq: un.seq, daemon: un.daemon });
              } else if (un.seq !== undefined && un.daemon) {
                const patchedCount = (un.patches || []).reduce((n, p) => n + (p.methods?.length || 0), 0);
                setLastApplied(project, {
                  key: c.key,
                  seq: un.seq,
                  daemon: un.daemon,
                  result: {
                    hot: true,
                    compiled: false,
                    reloaded: false,
                    ok: true,
                    errors: [],
                    warnings: 0,
                    files: un.files,
                    methods: un.methods,
                    results: un.results,
                    patched: patchedCount,
                    restored: 0,
                  },
                  shown: false,
                });
              }
            } else if (un.status === 'fallback') {
              clearLastApplied(project);
              const curSt = curNow || await status(project, 3000);
              if (curSt && !curSt.isPlaying) {
                const fc = await compile(project, { hot: false, wait: true }).catch((e) => { debugSwallow('watchTrace.untraceFallbackCompile', e); return null; });
                restored = !!fc?.ok;
              } else {
                if (!c.prevLast) {
                  await call(project, 'hotpatch', { body: { patches: [], ephemeral: true }, timeoutMs: 30000 }).catch((e) => debugSwallow('watchTrace.untraceClearHotpatch', e));
                }
                await compile(project, { wait: true }).catch((e) => debugSwallow('watchTrace.untracePlayCompile', e));
                restored = true;
              }
            } else if (un.status === 'errors') {
              clearLastApplied(project);
              if (!c.prevLast) {
                await call(project, 'hotpatch', { body: { patches: [], ephemeral: true }, timeoutMs: 30000 }).catch((e) => debugSwallow('watchTrace.untraceErrClearHotpatch', e));
              }
            }
          });
        }
      }
    } catch (e) {
      debugSwallow('watchTrace.untraceCleanup', e);
    }
    return restored;
  }

  let readRes = null;
  let restored = false;
  let untraceMs = 0;

  try {
    const hasFrameWindow = Number(frames) > 0 || Number(seconds) > 0 || (calls === undefined && s0.isPlaying);
    const maxWait =
      timeoutMs ||
      (hasFrameWindow
        ? Math.max(30000, ((Number(seconds) || (Number(frames) ? Number(frames) / 10 : 10)) + 15) * 1000)
        : 15000);
    const tPoll = Date.now();
    const useWait3 = hasCap(project, 'wait3');
    let delay = 15;
    for (;;) {
      if (isClientDisconnected()) {
        readRes = { ok: false, error: 'CLI client disconnected' };
        break;
      }
      if (useWait3) {
        const rem = Math.max(50, maxWait - (Date.now() - tPoll));
        const wr = await waitStatusOrBridge(project, { wantTraceDone: true }, null, { timeoutMs: rem, intervalMs: 30, abortOnDisconnect: true });
        if (wr?.disconnected || isClientDisconnected()) {
          readRes = { ok: false, error: 'CLI client disconnected' };
          break;
        }
      } else {
        await sleep(delay);
        delay = Math.min(50, Math.round(delay * 1.4));
        if (isClientDisconnected()) {
          readRes = { ok: false, error: 'CLI client disconnected' };
          break;
        }
      }
      const r = await call(project, 'trace', { body: { action: 'read' }, timeoutMs: 30000 });
      if (r.ok === false || r.done) {
        readRes = r;
        break;
      }
      if (Date.now() - tPoll > maxWait) {
        if (!hasFrameWindow) {
          const forced = await call(project, 'trace', { body: { action: 'read', forceDone: true }, timeoutMs: 10000 });
          readRes = { ...forced, timedOut: true };
          break;
        }
        readRes = {
          ok: false,
          error: `trace timed out after ${Math.round(maxWait / 1000)} s (${r.frames ?? 0}/${r.wantFrames || '?'} frames, ${r.totalCalls ?? 0} call(s); is Time.timeScale 0 or Editor blocked?)`,
        };
        break;
      }
      if (useWait3) await sleep(15);
    }
  } finally {
    const tUn0 = Date.now();
    restored = await untraceCleanup(ctx);
    untraceMs = Date.now() - tUn0;
  }

  if (!readRes || readRes.ok === false) {
    return { ...(readRes || { ok: false, error: 'trace failed' }), restored, patchMs, untraceMs, ms: Date.now() - t0 };
  }
  return {
    ...readRes,
    file: tr.file,
    restored,
    patchMs,
    untraceMs,
    ms: Date.now() - t0,
  };
}
