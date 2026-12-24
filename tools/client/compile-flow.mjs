// compile-flow.mjs — compile, hot-reload orchestration, background compile settlement, eval, and hot snapshots.
import fs from 'node:fs';
import path from 'node:path';
import { AsyncLocalStorage } from 'node:async_hooks';
import { debugSwallow } from '../debug-log.mjs';
import { reqCtx, callerEnv, emitProgress } from '../reqctx.mjs';
import { rotateLogSync } from '../usage.mjs';
import { currentSession, labStore, tryApplyNow, readState, writeState } from '../lab.mjs';
import {
  withSharedTurn, recordSessionSources, markCompiledClean, saveCompileErrorsState,
  activeCompileErrors, classifyCompileErrors, emitSharedNotice,
} from '../shared.mjs';
import { checkCompileRefs } from '../refcheck.mjs';
import { getJournalSourceSig } from '../fs-journal.mjs';
import { resolveAnalyzeMode, normalizeAnalyzerWarnings, checkStrictBugs, recordAnalyzeUsage } from '../analyzers.mjs';
import { isNetDisconnect } from './transport.mjs';
import {
  plural, addedMethods, EVAL_QUOTE_HINT, repairShellQuotes, escapeLiteralNewlines, compileSummary,
  staleLive, lockedCopyOnly,
} from './formatters.mjs';
import {
  isRepoInstall, sleep, readJson, norm, dataDir, mppmClone, noEvalFlag, ProjectMap,
  autoWatchers, autoRunning, autoStatus, registerBridgeHooks, getBridgeHooks,
} from './session-context.mjs';
import {
  hasCap, isLegacyBridge, isLikelyLegacyBridge, stallMs, statusWaitMs,
  recentFullMs, reloadStallMs, formatStallReason, withLogTail,
} from './bridge-discovery.mjs';
import {
  call, callOnce, callOnceWatched, status, peekUnity, collectUnityDiag, explainBlocked,
  reclaimStopPlay, waitEditorIdle, waitBridge, createWaitTracker, peekFromWait,
  runCmd, note, evalStatus,
} from './bridge-rpc.mjs';
import {
  missingHotPatchMessage, hotPost, hotCtx, hotDaemon, forgetFastPort,
} from './project-lifecycle.mjs';

const FAST_EVAL_RE = /^(?:return\s+)?(?:(?:UnityEngine\.(?:SceneManagement\.)?|UnityEditor\.)?(?:Time\.(?:frameCount|time|unscaledTime|deltaTime|timeScale|realtimeSinceStartup)|Application\.(?:isPlaying|unityVersion|platform|targetFrameRate)|Screen\.(?:width|height|dpi|safeArea)|EditorApplication\.(?:isPlaying|isPaused|isCompiling)|SceneManager\.(?:GetActiveScene\(\)\.(?:name|path|buildIndex)|sceneCount)))\s*;?$/;

export async function evaluate(project, code, { timeoutMs = 120000 } = {}) {
  const t0 = Date.now();
  const clone = mppmClone(project);
  const mainProj = clone ? clone.main : project;
  const attachForeignNote = (obj) => {
    const knownSt = evalStatus.get(mainProj)?.s || null;
    const errs = activeCompileErrors(dataDir, mainProj, knownSt);
    if (!errs.length) return obj;
    const cls = classifyCompileErrors(dataDir, mainProj, errs);
    return cls.anyForeign ? { ...obj, foreignCompileNote: cls.summaryNote } : obj;
  };
  const trimmedCode = typeof code === 'string' ? code.trim() : '';
  const useDirectBin = !clone && hasCap(project, 'bin1');
  if (useDirectBin && FAST_EVAL_RE.test(trimmedCode)) {
    try {
      const fast = await call(project, 'evalfast', { body: { code: trimmedCode }, timeoutMs: Math.min(timeoutMs, 30000) });
      if (fast?.ok === false) return attachForeignNote({ ...fast, compileMs: 0, ms: Date.now() - t0 });
      if (fast?.fast === true) return attachForeignNote({ ...fast, compileMs: 0, ms: Date.now() - t0 });
    } catch (e) {
      debugSwallow('compile-flow.evaluate.fastFallback', e);
    }
  }
  let c;
  try {
    c = await evalCompile(mainProj, code, { run: useDirectBin });
  } catch (e) {
    return attachForeignNote({
      ok: false,
      ...(e?.stalled ? { stalled: true, diag: e.diag } : {}),
      ...(e?.paused ? { code: 'paused', paused: true } : {}),
      ...(e?.licenseError ? { code: 'license_invalid', licenseError: true } : {}),
      error: e.message,
      ms: Date.now() - t0,
    });
  }
  if (!c.ok) return attachForeignNote({ ...c, ms: Date.now() - t0 });
  if (c.ran && c.bridge) {
    return attachForeignNote({
      ...c.bridge,
      ...(c.repairNote ? { repairNote: c.repairNote, repairedCode: c.code } : {}),
      compileMs: c.compileMs,
      ms: Date.now() - t0,
    });
  }
  try {
    const res = await evalRun(project, c, { timeoutMs });
    return attachForeignNote({
      ...res,
      ...(c.repairNote ? { repairNote: c.repairNote, repairedCode: c.code } : {}),
      compileMs: c.compileMs,
      ms: Date.now() - t0,
    });
  } catch (e) {
    return attachForeignNote({
      ok: false,
      ...(e?.stalled ? { stalled: true, diag: e.diag } : {}),
      ...(e?.paused ? { code: 'paused', paused: true } : {}),
      ...(e?.licenseError ? { code: 'license_invalid', licenseError: true } : {}),
      ...(c.repairNote ? { repairNote: c.repairNote, repairedCode: c.code } : {}),
      error: e.message,
      compileMs: c.compileMs,
      ms: Date.now() - t0,
    });
  }
}

async function finishEvalErrors(port, key, code, errors, ms0 = 0) {
  const errs = errors || [];
  if (port && errs.some((e) => /\bCS1010\b|\bCS1039\b/.test(e))) {
    const nl = escapeLiteralNewlines(code);
    if (nl) {
      const r2 = await hotPost(port, 'eval', { domain: key, code: nl.code }).catch((e) => { debugSwallow('compile-flow.finishEvalErrors.nl', e); return null; });
      if (r2?.status === 'ok') {
        return {
          ok: true, dll: r2.dll, pdb: r2.pdb, type: r2.type, domain: key, compileMs: ms0 + (r2.ms || 0),
          code: nl.code, repairedFrom: code,
          repairNote: `note: ${nl.n} line break(s) inside C# string literals were turned back into \\n (a "\\n" in JSON / --steps reaches C# as a real line break; write "\\\\n" in JSON to be explicit)`,
        };
      }
    }
  }
  if (port && errs.some((e) => /\bCS1056\b/.test(e))) {
    const rep = repairShellQuotes(code);
    if (rep) {
      const r2 = await hotPost(port, 'eval', { domain: key, code: rep.code }).catch((e) => { debugSwallow('compile-flow.finishEvalErrors.quotes', e); return null; });
      if (r2?.status === 'ok') {
        return {
          ok: true,
          dll: r2.dll,
          pdb: r2.pdb,
          type: r2.type,
          domain: key,
          compileMs: ms0 + (r2.ms || 0),
          code: rep.code,
          repairedFrom: code,
          repairNote: rep.note,
        };
      }
    }
  }
  const needHint = errs.some((e) => /\bCS(1056|1010|1009)\b/.test(e));
  return { ok: false, errors: needHint ? [...errs, EVAL_QUOTE_HINT] : errs };
}

export async function evalCompile(project, code, { run = false } = {}) {
  const t0 = Date.now();
  await settleFirst(project, 'evalrun');
  const prev = evalStatus.get(project);
  if (prev && Date.now() - prev.at < 10000) {
    const fresh = status(project, statusWaitMs()).catch((e) => { debugSwallow('compile-flow.evalCompile.fresh', e); return null; });
    const key = prev.s.processId * 1000000 + prev.s.domain;
    let fastPort = 0;
    const rP = hotDaemon(project, { fast: true }).then((p) => { fastPort = p; return p ? hotPost(p, 'eval', { domain: key, code, ...(run ? { run: true } : {}) }) : null; })
      .catch((e) => { debugSwallow('compile-flow.evalCompile.fastPost', e); forgetFastPort(project); return null; });
    const s = await fresh;
    const r = await rP;
    const sameDomain = !!(s && !s.isCompiling && !s.isUpdating && s.processId === prev.s.processId && s.domain === prev.s.domain);
    if (r?.status === 'ran') {
      if (sameDomain) evalStatus.set(project, { s, at: Date.now() });
      else evalStatus.delete(project);
      return { ok: true, ran: true, bridge: r.bridge, domain: key, compileMs: r.compileMs ?? r.ms, code };
    }
    if (r?.status === 'error') {
      evalStatus.delete(project);
      return { ok: false, error: r.error || 'eval failed' };
    }
    if (sameDomain && r && r.status !== 'needctx' && r.status !== 'stale_domain') {
      evalStatus.set(project, { s, at: Date.now() });
      if (r.status === 'errors') return finishEvalErrors(fastPort, key, code, r.errors, r.ms);
      if (r.status === 'ok') return { ok: true, dll: r.dll, pdb: r.pdb, type: r.type, domain: key, compileMs: r.ms, code };
    }
    evalStatus.delete(project);
  }
  for (let attempt = 0; attempt < 3; attempt++) {
    const w0 = await waitEditorIdle(project, { t0, phase: 'eval-wait-idle' });
    if (!w0.ok) return { ok: false, stalled: true, error: withLogTail(w0.stallReason, w0.diag), diag: w0.diag };
    let sCur = w0.status;
    const port = await hotDaemon(project);
    if (!port) throw new Error(missingHotPatchMessage());
    let key = sCur.processId * 1000000 + sCur.domain;
    let r = await hotPost(port, 'eval', { domain: key, code, ...(run ? { run: true } : {}) });
    if (r.status === 'needctx') {
      const ctx = await hotCtx(project);
      const sAfter = await status(project, statusWaitMs()).catch((e) => { debugSwallow('compile-flow.evalCompile.sAfter', e); return null; });
      if (sAfter?.codeVersion && !sAfter.isCompiling && !sAfter.isUpdating) {
        sCur = sAfter;
        key = sCur.processId * 1000000 + sCur.domain;
      }
      r = await hotPost(port, 'eval', { domain: key, ctx, code, ...(run ? { run: true } : {}) });
    }
    if (r.status === 'stale_domain') {
      evalStatus.delete(project);
      continue;
    }
    if (r.status === 'errors') {
      evalStatus.set(project, { s: sCur, at: Date.now() });
      return finishEvalErrors(port, key, code, r.errors, r.ms);
    }
    if (r.status === 'ran') {
      evalStatus.set(project, { s: sCur, at: Date.now() });
      return { ok: true, ran: true, bridge: r.bridge, domain: key, compileMs: r.compileMs ?? r.ms, code };
    }
    if (r.status !== 'ok') return { ok: false, error: r.error || r.reason || r.status };
    evalStatus.set(project, { s: sCur, at: Date.now() });
    return { ok: true, dll: r.dll, pdb: r.pdb, type: r.type, domain: key, compileMs: r.ms, code };
  }
  return { ok: false, error: 'Unity reloaded domain repeatedly while running eval' };
}

export const evalRun = (project, c, { timeoutMs = 120000, quiet = false } = {}) =>
  call(project, 'evalrun', { body: { dll: c.dll, pdb: c.pdb, type: c.type, ...(quiet || !c.code ? {} : { code: c.code.slice(0, 2000) }) }, timeoutMs });

// ---------- last-applied tracking ----------
const lastApplied = new ProjectMap();
const appliedFile = (project) => path.join(dataDir(project), 'last-applied.json');
export function getLastApplied(project, key) {
  const mem = lastApplied.get(project);
  const f = appliedFile(project);
  if (mem?.pendingWrite) return mem.entry?.key === key ? mem.entry : null;
  let st = null;
  try { st = fs.statSync(f); } catch (e) { if (e?.code !== 'ENOENT') debugSwallow('compile-flow.getLastApplied.stat', e); st = null; }
  if (st) {
    if (mem && mem.diskBacked && mem.mtimeMs === st.mtimeMs && mem.size === st.size) {
      return mem.entry?.key === key ? mem.entry : null;
    }
    const disk = readJson(f, null);
    if (disk) {
      lastApplied.set(project, { entry: disk, diskBacked: true, mtimeMs: st.mtimeMs, size: st.size });
      return disk.key === key ? disk : null;
    }
  }
  if (mem && !mem.diskBacked) return mem.entry?.key === key ? mem.entry : null;
  lastApplied.delete(project);
  return null;
}
const lastAppliedQueue = new ProjectMap();
const lastAppliedGen = new ProjectMap();

export function setLastApplied(project, entry) {
  const f = appliedFile(project);
  const gen = (lastAppliedGen.get(project) || 0) + 1;
  lastAppliedGen.set(project, gen);
  const rec = { entry, diskBacked: true, pendingWrite: true, mtimeMs: 0, size: 0 };
  lastApplied.set(project, rec);
  const payload = JSON.stringify(entry);
  const tmp = `${f}.tmp-${process.pid}-${Date.now()}-${Math.random().toString(36).slice(2, 7)}`;
  const prev = lastAppliedQueue.get(project) || Promise.resolve();
  const next = prev.then(async () => {
    if (lastAppliedGen.get(project) !== gen || lastApplied.get(project) !== rec) return;
    try {
      await fs.promises.mkdir(path.dirname(f), { recursive: true });
      if (lastAppliedGen.get(project) !== gen || lastApplied.get(project) !== rec) return;
      await fs.promises.writeFile(tmp, payload);
      if (lastAppliedGen.get(project) !== gen || lastApplied.get(project) !== rec) {
        await fs.promises.unlink(tmp).catch((e) => debugSwallow('compile-flow.setLastApplied.unlink1', e));
        return;
      }
      try {
        await fs.promises.rename(tmp, f);
      } catch (renErr) {
        debugSwallow('compile-flow.setLastApplied.rename', renErr);
        if (lastAppliedGen.get(project) !== gen || lastApplied.get(project) !== rec) {
          await fs.promises.unlink(tmp).catch((e) => debugSwallow('compile-flow.setLastApplied.unlink2', e));
          return;
        }
        await fs.promises.writeFile(f, payload);
        await fs.promises.unlink(tmp).catch((e) => debugSwallow('compile-flow.setLastApplied.unlink3', e));
      }
      if (lastAppliedGen.get(project) !== gen || lastApplied.get(project) !== rec) {
        if (!lastApplied.has(project)) await fs.promises.unlink(f).catch((e) => debugSwallow('compile-flow.setLastApplied.unlink4', e));
        return;
      }
      const st = await fs.promises.stat(f);
      if (lastAppliedGen.get(project) === gen && lastApplied.get(project) === rec) {
        rec.pendingWrite = false;
        rec.mtimeMs = st.mtimeMs;
        rec.size = st.size;
      }
    } catch (e) {
      debugSwallow('compile-flow.setLastApplied', e);
      await fs.promises.unlink(tmp).catch((e2) => debugSwallow('compile-flow.setLastApplied.unlinkErr', e2));
      if (lastAppliedGen.get(project) === gen && lastApplied.get(project) === rec) {
        rec.pendingWrite = false;
        rec.diskBacked = false;
      }
    }
  });
  lastAppliedQueue.set(project, next);
}

export function clearLastApplied(project) {
  const gen = (lastAppliedGen.get(project) || 0) + 1;
  lastAppliedGen.set(project, gen);
  lastApplied.delete(project);
  const f = appliedFile(project);
  try { fs.rmSync(f, { force: true }); } catch (e) { debugSwallow('compile-flow.clearLastApplied.rm', e); }
  const prev = lastAppliedQueue.get(project) || Promise.resolve();
  const next = prev.then(async () => {
    if (lastAppliedGen.get(project) === gen && !lastApplied.has(project)) {
      await fs.promises.rm(f, { force: true }).catch((e) => debugSwallow('compile-flow.clearLastApplied.rmAsync', e));
    }
  });
  lastAppliedQueue.set(project, next);
}

const emptyMessagesSent = new ProjectMap();

async function hotCompile(project, s0, t0, { force = false, gate = null, auto = false, fastDaemon = true, touched = undefined, analyze = 'bug', strict = false, reenable = true, burstFallback = false } = {}) {
  if (s0.isCompiling || s0.isUpdating) return { note: 'Unity is compiling' };
  await awaitHotSnapshot(project);
  let port = await hotDaemon(project, { fast: auto || fastDaemon });
  if (!port) return { note: missingHotPatchMessage() };
  const key = s0.processId * 1000000 + s0.domain;
  const post = async (what, body) => {
    let r = await hotPost(port, what, { domain: key, ...body }).catch(async (e) => {
      if (auto) { forgetFastPort(project); throw e; }
      if (!fastDaemon) throw e;
      forgetFastPort(project);
      port = await hotDaemon(project);
      if (!port) throw e;
      return hotPost(port, what, { domain: key, ...body });
    });
    if (r.status === 'needctx') {
      const ctx = await hotCtx(project);
      if (ctx.ok === false) return { status: 'fallback', reason: 'hotctx failed: ' + ctx.error };
      r = await hotPost(port, what, { domain: key, ctx, ...body });
    }
    return r;
  };
  const tPost = Date.now();
  const last = getLastApplied(project, key);
  const appliedSeq = last ? last.seq : undefined;
  const appliedDaemon = last ? last.daemon : undefined;
  const reen = reenable !== false && callerEnv('UNITYLAB_REENABLE') !== '0';
  const canDirectPush = (hasCap(project, 'bin2', s0) || (hasCap(project, 'bin1', s0) && (!s0.messageDriver || emptyMessagesSent.get(project) === key || s0.hotMessages === 0 || s0.hotApplied === 0)))
    && !strict && !gate && !mppmClone(project);
  const touchedAbs = Array.isArray(touched)
    ? [...new Set(touched.map((t) => (path.isAbsolute(t) ? t : path.join(project, t))))]
    : undefined;
  const patchReqBody = { force, messages: s0.messageDriver === true, messageProxies: s0.messageProxies === true, appliedSeq, appliedDaemon, touched: touchedAbs,
    clientProject: norm(project), autoApply: autoWatchers.has(project) || undefined, noReenable: !reen || undefined, push: canDirectPush || undefined, burstFallback: burstFallback || undefined, analyze };
  let r = s0.hasCompileErrors ? { ...(await post('check', { clientProject: norm(project), analyze })), checked: true } : await post('patch', patchReqBody);
  if (r.status === 'same' && last) {
    const sameWarns = normalizeAnalyzerWarnings(r.analyzerWarnings ?? last.result.warnings);
    const sameNote = r.analyzeNote ?? last.result.analyzeNote;
    if (!auto && strict) {
      const sc = checkStrictBugs(sameWarns, true);
      if (sc.failed) {
        return {
          done: true,
          result: {
            ...last.result, ok: false, strictFailed: true, errors: sc.errors, warnings: sameWarns, compileWarnings: 0,
            ...(sameNote ? { analyzeNote: sameNote } : {}),
            ms: Date.now() - t0, same: false, phases: { before: tPost - t0, daemon: Date.now() - tPost }, timings: r.timings,
          },
        };
      }
    }
    const firstShow = !auto && last.shown === false;
    if (firstShow) setLastApplied(project, { ...last, shown: true });
    const prevWarns = last.result.hotWarnings || [];
    const hasAutoNote = prevWarns.some((w) => /applied .*when the file changed/.test(w));
    const hotWarnings = hasAutoNote && firstShow
      ? prevWarns
      : [...prevWarns, firstShow ? 'applied when the file changed' : 'already running: applied when the file changed / by the previous compile (no source change since)'];
    return { done: true, result: { ...last.result, ...(firstShow ? {} : { lifecycle: undefined }), warnings: sameWarns, compileWarnings: 0, ...(sameNote ? { analyzeNote: sameNote } : {}),
      ms: Date.now() - t0, same: true, ...(firstShow ? { unshownAuto: true } : {}),
      phases: { before: tPost - t0, daemon: Date.now() - tPost }, timings: r.timings, hotWarnings } };
  }
  if (s0.hasCompileErrors && r.status !== 'errors') return { note: 'Unity has compile errors: full compile to clear them', warnings: normalizeAnalyzerWarnings(r.analyzerWarnings), analyzeNote: r.analyzeNote };
  const phases = { before: tPost - t0, daemon: Date.now() - tPost };
  const warnings = normalizeAnalyzerWarnings(r.analyzerWarnings);
  const base = { hot: true, compiled: false, reloaded: false, warnings, compileWarnings: 0, ...(r.analyzeNote ? { analyzeNote: r.analyzeNote } : {}),
    files: r.files, methods: r.methods, lambdas: r.lambdas, results: r.results, timings: r.timings, phases, isPlaying: s0.isPlaying, codeVersion: s0.codeVersion };
  switch (r.status) {
    case 'nochange':
      clearLastApplied(project);
      if (s0.messageDriver && emptyMessagesSent.get(project) !== key)
        if ((await call(project, 'hotmessages', { body: { messages: [] }, timeoutMs: 30000 }).catch((e) => { debugSwallow('compile-flow.hotCompile.nochangeMsgs', e); return { ok: false }; })).ok !== false) emptyMessagesSent.set(project, key);
      return { done: true, result: { ...base, ok: true, errors: [], ms: Date.now() - t0 } };
    case 'errors':
      return { done: true, result: { ...base, ok: false, errors: r.errors, checked: !!r.checked, ms: Date.now() - t0 } };
    case 'patch': {
      if (!auto && strict) {
        const sc = checkStrictBugs(warnings, true);
        if (sc.failed) return { done: true, result: { ...base, ok: false, strictFailed: true, errors: sc.errors, ms: Date.now() - t0 } };
      }
      if (gate && !(await gate)) return { note: 'Editor state changed' };
      const tApply = Date.now();
      let a;
      let batchedMsgRes = null;
      let sentEmpty = false;
      let msgs = [];
      let failed = [];
      for (let inlineRound = 0; inlineRound <= 3; inlineRound++) {
        const patchBody = { patches: r.patches, seq: r.seq, daemon: r.daemon, newTypes: r.newTypes, ...(r.ephemeral ? { ephemeral: true } : {}), ...(r.burstBypass ? { burstBypass: true } : {}), ...(reen ? {} : { reenable: false }) };
        msgs = r.messages || [];
        sentEmpty = msgs.length === 0 && emptyMessagesSent.get(project) === key;
        const canBatchMsg = hasCap(project, 'batch', s0) && s0.messageDriver && !sentEmpty;
        batchedMsgRes = null;
        if (canBatchMsg) {
          const b = await call(project, 'batch', {
            body: { ops: [{ cmd: 'hotpatch', body: patchBody }, { cmd: 'hotmessages', body: { messages: msgs } }] },
            timeoutMs: 120000,
          });
          a = b.results?.[0] ?? b;
          batchedMsgRes = b.results?.[1] ?? null;
        } else {
          a = await call(project, 'hotpatch', { body: patchBody, timeoutMs: 120000 });
        }
        failed = (a.methods || []).filter((m) => !m.ok);
        const canRetryInline = inlineRound < 3 && a.inlinedCanRetry === true && failed.length > 0 && failed.every((m) => m.inlined && m.assembly && m.token);
        if (!canRetryInline) break;
        const inlinedTargets = failed.map((m) => ({ assembly: m.assembly, token: m.token, name: m.name }));
        r = await post('patch', { ...patchReqBody, push: undefined, appliedSeq: undefined, appliedDaemon: undefined, inlined: inlinedTargets });
        if (r.status === 'errors') return { done: true, result: { ...base, ok: false, errors: r.errors, checked: !!r.checked, ms: Date.now() - t0 } };
        if (r.status !== 'patch') {
          const cn = r.checkNote;
          const extra = !cn ? '' : /^(quick check failed|skipped)/.test(cn) ? ` · ${cn}` : ` · quick check found no errors (${cn})`;
          return { note: (r.reason || r.status) + extra, needsReload: !!r.needsReload, warnings: normalizeAnalyzerWarnings(r.analyzerWarnings), analyzeNote: r.analyzeNote };
        }
      }
      phases.apply = Date.now() - tApply;
      phases.unityApply = a.ms;
      if (a.ok === false && a.error) return { note: 'applying the patch failed: ' + a.error };
      if (a.stale) return { done: true, result: { ...base, ok: true, errors: [], patched: 0, restored: 0, hotWarnings: [a.message], ms: Date.now() - t0 } };
      if (failed.length) return { note: (failed.every((m) => m.inlined) ? '' : 'applying the patch failed: ') + failed.map((m) => `${m.name}: ${m.error}`).join(' | '), warnings, analyzeNote: r.analyzeNote };
      if (s0.messageDriver && !sentEmpty) {
        const tMsg = Date.now();
        const m = batchedMsgRes ?? await call(project, 'hotmessages', { body: { messages: msgs }, timeoutMs: 30000 }).catch((e) => ({ ok: false, error: e.message }));
        phases.messages = batchedMsgRes ? 0 : (Date.now() - tMsg);
        if (m.ok === false && msgs.length) return { note: 'new Unity messages: ' + (m.error || m.message), warnings, analyzeNote: r.analyzeNote };
        if (m.ok !== false && msgs.length === 0) emptyMessagesSent.set(project, key); else emptyMessagesSent.delete(project);
        for (const c of m.clones || []) if (c.ok === false) (a.clones ||= []).push({ ...c, error: 'new Unity messages: ' + (c.error || c.message || 'failed') });
      }
      const clones = a.clones?.length ? a.clones : undefined;
      const notes = [...(r.notes || [])];
      const bridgeLife = Array.isArray(a.lifecycle);
      const handled = new Set((a.lifecycle || []).filter((x) => x.action !== 'stale').map((x) => String(x.type).replace(/\+/g, '.')));
      if (bridgeLife) for (const m of r.results || []) if (m.lifecycle && handled.has(String(m.name).split('::')[0].replace(/\+/g, '.'))) delete m.lifecycle;
      if (s0.isPlaying && r.lifecycle?.length && !bridgeLife) notes.push(`${r.lifecycle.join(', ')}: Unity already called these on existing objects; the patch applies to objects created later / the next Play`);
      if (s0.isPlaying && r.coroutines?.length) notes.push(`${r.coroutines.join(', ')}: running coroutines / async keep the old code; the next call uses the new code`);
      const lifecycle = a.lifecycle?.length ? a.lifecycle : undefined;
      if (r.deferred?.length) {
        clearLastApplied(project);
        const cn = r.checkNote;
        const extra = !cn ? '' : /^(quick check failed|skipped)/.test(cn) ? ` · ${cn}` : ` · quick check found no errors (${cn})`;
        return {
          note: `partial hot patch; a full compile is needed for ${r.deferred.map((d) => d.what).join(", ")}` + extra,
          warnings, analyzeNote: r.analyzeNote,
          partial: { clones, patched: (a.methods || []).length, restored: a.restored || 0, methods: r.methods, lambdas: r.lambdas, results: r.results, deferred: r.deferred, hotWarnings: [...(a.warnings || []), ...notes], lifecycle },
        };
      }
      const hotWarns = [...(a.warnings || []), ...notes, ...(auto ? ['applied when the file changed'] : [])];
      const result = { ...base, ok: true, errors: [], patched: (a.methods || []).length, restored: a.restored || 0, hotWarnings: hotWarns, ms: Date.now() - t0, clones,
        newTypes: (r.newTypes || []).flatMap((n) => n.types || []), ...(lifecycle ? { lifecycle } : {}) };
      if (r.seq !== undefined && r.daemon) setLastApplied(project, { key, seq: r.seq, daemon: r.daemon, result, shown: !auto });
      return { done: true, result };
    }
    case 'applied': {
      if (!auto && strict) {
        const sc = checkStrictBugs(warnings, true);
        if (sc.failed) return { done: true, result: { ...base, ok: false, strictFailed: true, errors: sc.errors, ms: Date.now() - t0 } };
      }
      if (r.directPush && r.timings?.unityApply !== undefined) phases.unityApply = r.timings.unityApply;
      if (r.directPush && r.timings?.push !== undefined) phases.apply = r.timings.push;
      const clones = r.clones?.length ? r.clones : undefined;
      const notes = [...(r.notes || [])];
      const bridgeLife = Array.isArray(r.bridgeLifecycle);
      const handled = new Set((r.bridgeLifecycle || []).filter((x) => x.action !== 'stale').map((x) => String(x.type).replace(/\+/g, '.')));
      if (bridgeLife) for (const m of r.results || []) if (m.lifecycle && handled.has(String(m.name).split('::')[0].replace(/\+/g, '.'))) delete m.lifecycle;
      if (s0.isPlaying && r.lifecycle?.length && !bridgeLife) notes.push(`${r.lifecycle.join(', ')}: Unity already called these on existing objects; the patch applies to objects created later / the next Play`);
      if (s0.isPlaying && r.coroutines?.length) notes.push(`${r.coroutines.join(', ')}: running coroutines / async keep the old code; the next call uses the new code`);
      const lifecycle = r.bridgeLifecycle?.length ? r.bridgeLifecycle : undefined;
      const hotWarns = r.directPush
        ? [...notes, ...(auto ? ['applied when the file changed'] : [])]
        : [...notes, 'applied when the file changed'];
      const result = { ...base, ok: true, errors: [], patched: r.patched || 0, restored: r.restored || 0, ms: Date.now() - t0, clones,
        newTypes: (r.newTypes || []).flatMap((n) => (typeof n === 'string' ? [n] : (n.types || []))),
        hotWarnings: hotWarns, ...(lifecycle ? { lifecycle } : {}) };
      if (r.seq !== undefined && r.daemon) setLastApplied(project, { key, seq: r.seq, daemon: r.daemon, result, shown: !auto });
      if (s0.messageDriver) {
        if (!(r.messages?.length)) emptyMessagesSent.set(project, key); else emptyMessagesSent.delete(project);
      }
      return { done: true, result };
    }
    default: {
      const cn = r.checkNote;
      const extra = !cn ? '' : /^(quick check failed|skipped)/.test(cn) ? ` · ${cn}` : ` · quick check found no errors (${cn})`;
      return { note: (r.reason || r.status) + extra, needsReload: !!r.needsReload, warnings, analyzeNote: r.analyzeNote };
    }
  }
}

// ---------- hot snapshot & background compile ----------
const pendingSnapshots = new Map();
const snapKey = (project) => norm(project).toLowerCase();

async function rememberCompiledSources(project, sinceMs = 0, { build = 'existing' } = {}) {
  const port = await hotDaemon(project, { start: true, build, fast: true }).catch((e) => { debugSwallow('compile-flow.rememberCompiledSources.daemon', e); return null; });
  if (!port) return;
  await hotPost(port, 'remember', { sinceMs }, 5000).catch((e) => debugSwallow('compile-flow.rememberCompiledSources.post', e));
}

function scheduleHotSnapshot(project, opts = {}) {
  const k = snapKey(project);
  const prev = pendingSnapshots.get(k) || Promise.resolve(null);
  const t0 = Date.now();
  const p = prev.catch((e) => { debugSwallow('compile-flow.scheduleHotSnapshot.prev', e); return null; }).then(async () => {
    const error = await hotSnapshot(project, opts).catch((e) => e.message || String(e));
    if (error && opts.build !== 'existing') {
      note(project, { kind: 'warn', level: 'warn', title: 'Could not take hot reload baseline', detail: error });
    }
    return { error, ms: Date.now() - t0 };
  });
  const tracked = p.finally(() => {
    if (pendingSnapshots.get(k) === tracked) pendingSnapshots.delete(k);
  });
  pendingSnapshots.set(k, tracked);
  return tracked;
}

export async function awaitHotSnapshot(project) {
  const p = pendingSnapshots.get(snapKey(project));
  return p ? p.catch((e) => { debugSwallow('compile-flow.awaitHotSnapshot', e); return null; }) : null;
}

export async function flushHotSnapshots() {
  while (pendingSnapshots.size > 0) {
    await Promise.allSettled([...pendingSnapshots.values()]);
  }
}

async function hotSnapshot(project, { configOnly = false, deferred = false, build = true } = {}) {
  const port = await hotDaemon(project, { start: true, build }).catch((e) => { debugSwallow('compile-flow.hotSnapshot.daemon', e); return null; });
  if (!port) return 'HotPatch not running';
  let error = null;
  for (let i = 0; i < 3; i++) {
    if (i) await sleep(1000);
    const st = await status(project, 5000);
    if (!st || st.isCompiling || st.isUpdating) { error = 'Editor not idle'; continue; }
    const domain = st.processId * 1000000 + st.domain;
    let r = await hotPost(port, 'snapshot', { domain, configOnly, deferred }).catch((e) => ({ ok: false, error: e.message }));
    for (let k = 0; k < 18 && st.compileRequested !== undefined && r?.status === 'needctx' && r.sameUnity; k++) {
      await sleep(k < 5 ? 25 : 90);
      r = await hotPost(port, 'snapshot', { domain, configOnly, deferred }).catch((e) => ({ ok: false, error: e.message }));
    }
    if (r?.status === 'needctx') {
      const ctx = await hotCtx(project).catch((e) => ({ ok: false, error: e.message }));
      if (!ctx?.ok) { error = 'hotctx: ' + (ctx?.error || '?'); continue; }
      r = await hotPost(port, 'snapshot', { domain, ctx, configOnly, deferred }).catch((e) => ({ ok: false, error: e.message }));
    }
    if (r?.ok) return null;
    error = 'snapshot: ' + (r?.error || '?');
  }
  return error;
}

function compileTitle(r) {
  if (r.stalled) return 'Compile stalled';
  const fields = (r.methods || []).filter((m) => m.startsWith('+ field ')).length;
  if (!r.ok) return `Compile error${r.checked ? ' (quick check, Unity has not compiled)' : ''}: ${plural((r.errors || []).length, 'error')}`;
  if (r.hot) {
    const patched = r.patched || 0;
    const declN = (r.methods || []).filter((m) => m.startsWith('~ ')).length;
    const parts = [];
    if (patched > 0) parts.push(plural(patched, 'method'));
    if (addedMethods(r)) parts.push(plural(addedMethods(r), 'new method'));
    if (declN && !patched && !addedMethods(r)) parts.push(plural(declN, 'declaration'));
    if (fields) parts.push(plural(fields, 'new field'));
    if (parts.length) return `Hot-patched ${parts.join(', ')}${r.restored ? `, restored ${plural(r.restored, 'method')} to original` : ''}`;
    return r.restored ? `Restored ${plural(r.restored, 'method')} to original (code edited back)` : 'Compile: no code changes';
  }
  if (r.compileDeferred && !r.compiled) return 'Compile deferred until Play stops';
  return !r.compiled ? 'Compile: no code changes' : `Full compile${r.reloaded ? ', new code loaded' : ''}`;
}

function noteCompile(project, r) {
  try {
    const kind = r.stalled ? 'stalled' : !r.ok ? 'error' : r.hot ? (r.patched || r.restored || (r.methods || []).length ? 'hot' : 'nochange')
      : r.compiled ? 'full' : r.compileDeferred ? 'deferred' : 'nochange';
    const logPath = path.join(dataDir(project), 'compile-log.jsonl');
    const line = JSON.stringify({
      at: new Date().toISOString(), kind, ms: r.ms, compileMs: r.compileMs || undefined, reason: r.hotNote || undefined,
      methods: r.methods?.length || undefined, errors: r.stalled ? undefined : ((r.errors || []).length || undefined),
      playing: r.isPlaying || undefined, background: r.background || undefined,
      reloadMs: r.reload?.ms || undefined, snapshotMs: typeof r.snapshotMs === 'number' ? r.snapshotMs : undefined, waitedMs: r.waitedMs || undefined,
      stallReason: r.stallReason || undefined, diag: r.diag || undefined,
    }) + '\n';
    const dir = path.dirname(logPath);
    if (!fs.existsSync(dir)) fs.mkdirSync(dir, { recursive: true });
    rotateLogSync(logPath);
    fs.appendFileSync(logPath, line);
  } catch (e) {
    debugSwallow('compile-flow.noteCompile', e);
  }
  const detail = compileSummary(r).slice(1).map((l) => l.trim());
  const csWarnings = typeof r.compileWarnings === 'number' ? r.compileWarnings : (typeof r.warnings === 'number' ? r.warnings : 0);
  if (r.compileMs) detail.unshift(`Unity compile ${r.compileMs} ms${csWarnings ? ` · ${plural(csWarnings, 'warning')}` : ''}`);
  const changed = r.hot ? !!(r.patched || r.restored || (r.methods || []).length) : !!(r.compiled || r.compileDeferred);
  const fields = (r.methods || []).filter((m) => m.startsWith('+ field ')).length;
  const result = r.stalled ? 'failed' : !r.ok ? 'error' : r.hot ? 'hot' : r.compiled ? 'full' : 'nochange';
  note(project, {
    kind: 'compile', result, patched: r.patched || 0, fields, restored: r.restored || 0, errors: r.stalled ? 0 : (r.errors || []).length, checked: !!r.checked,
    reloaded: !!r.reloaded,
    level: !r.ok ? 'error' : r.timeout || r.snapshotError || r.compileDeferred ? 'warn' : 'ok', title: compileTitle(r), detail: detail.join('\n'), ms: r.ms, toast: !r.ok || changed,
  });
}

const settleCtx = new AsyncLocalStorage();
const settleRuns = new Map();
const settleKey = (project) => norm(project).toLowerCase();
const isSettling = (project) => !!settleCtx.getStore()?.has(settleKey(project));
const bgFile = (project) => path.join(dataDir(project), 'bg-compile.json');
export const bgFileExists = (project) => fs.existsSync(bgFile(project));
const STALL_BG_NOTE = 'Unity is still running: this compile may still finish in the background once the Editor unblocks; the next command will detect it, run on the new code, and update the hot-reload baseline.';
const canContinueInBg = (diag) => !!(diag && diag.unityAlive !== false && !diag.isPlaying && !diag.compileDeferred);

export async function settleFirst(project, cmd, opts) {
  if (cmd === 'status' || cmd === 'peek' || cmd === 'alive' || cmd === 'wait' || cmd === 'note' || cmd === 'quit' || cmd === 'playlease' ||
      (cmd === 'cmd' && opts?.body?.cmd === 'stop') || (cmd === 'test' && opts?.body?.cancel) ||
      isSettling(project) || !fs.existsSync(bgFile(project))) return;
  const r = await settleBackgroundCompile(project);
  if (r && !r.ok && r.errors?.length && !r.stalled) saveCompileErrorsState(dataDir, project, r.errors);
  if (r && !r.ok && !['compile', 'hotctx', 'hotpatch', 'logs'].includes(cmd)) {
    if (r.stalled) {
      const noteText = r.note ? `\n  ${r.note}` : '';
      throw Object.assign(new Error(withLogTail(`the background full compile stalled: ${r.stallReason}`, r.diag) + noteText), { stalled: true, diag: r.diag });
    }
    const cls = classifyCompileErrors(dataDir, project, r.errors || []);
    if (cls.allForeign) {
      const ctx = reqCtx();
      if (!ctx?._shownForeignNote) {
        if (ctx) ctx._shownForeignNote = true;
        emitSharedNotice(`  note: ${cls.summaryNote}`);
      }
      return;
    }
    throw new Error(`the background full compile failed, so the Editor still runs the old code: ${(r.errors || []).slice(0, 10).join(' | ') || 'Unity did not finish'}. Fix the errors, then compile again`);
  }
}

async function savePendingBgCompile(project, baseStatus, { at = Date.now(), reason = 'full compile', diag = null, fromStall = false, queueCompile = false } = {}) {
  const sig = quickSourceSig(project);
  await rememberCompiledSources(project, at - 10000, { build: 'existing' });
  let needCompile = false;
  let compileAcked = false;
  if (queueCompile) {
    if (diag?.portState === 'answering') {
      try {
        const r = await callOnce(project, 'compile', { body: {}, timeoutMs: 300 });
        if (r?.ok === false) throw new Error(r.error || r.message || 'compile failed');
        compileAcked = true;
      } catch (e) {
        const isTransient = e?.name === 'TimeoutError' || isNetDisconnect(e);
        if (!isTransient) throw e;
        debugSwallow('compile-flow.savePendingBgCompile.transient', e);
      }
    }
    if (!compileAcked) needCompile = true;
  }
  const existing = readJson(bgFile(project), null);
  const base = existing || {
    at,
    processId: baseStatus?.processId ?? diag?.processId ?? -1,
    domain: baseStatus?.domain ?? diag?.domain ?? -1,
    compileStarted: baseStatus?.compileStarted ?? diag?.compileStarted ?? -1,
    compileFinished: baseStatus?.compileFinished ?? diag?.compileFinished ?? -1,
    compileRequested: baseStatus?.compileRequested ?? diag?.compileRequested ?? -1,
  };
  try {
    fs.mkdirSync(dataDir(project), { recursive: true });
    fs.writeFileSync(bgFile(project), JSON.stringify({
      ...base,
      sig,
      fromStall: !!(fromStall || existing?.fromStall),
      needCompile: !!(needCompile || (!compileAcked && existing?.needCompile)),
      compileAcked: !!(compileAcked || existing?.compileAcked),
      reason: reason || existing?.reason || 'full compile',
    }));
  } catch (e) {
    debugSwallow('compile-flow.savePendingBgCompile.write', e);
  }
}

export function settleBackgroundCompile(project) {
  const key = settleKey(project);
  const inside = settleCtx.getStore();
  if (inside?.has(key)) return Promise.resolve(null);
  const ls = labStore();
  const runKey = ls?.session ? `${key}|lab:${ls.session.data || ls.session.id || ''}` : key;
  let run = settleRuns.get(runKey);
  if (!run) {
    run = settleCtx.run(new Set([...(inside || []), key]), () => settleBackgroundCompileInner(project))
      .finally(() => { if (settleRuns.get(runKey) === run) settleRuns.delete(runKey); });
    settleRuns.set(runKey, run);
  }
  return run;
}

async function settleBackgroundCompileInner(project) {
  const f = bgFile(project);
  const m = readJson(f, null);
  if (!m) { fs.rmSync(f, { force: true }); return null; }
  {
    const t0 = Date.now();
    let waitStart = t0;
    let tracker = createWaitTracker(project, waitStart, m.compileStarted >= 0 ? { compileStarted: m.compileStarted } : null, 'background-compile');
    let s = null, idleCount = 0, reloaded = false, stalled = null, refusedStarted = 0;
    let resent = false, droppedMarker = false, recoveryNote = null, sentSig = m.sig || null;
    while (Date.now() - t0 < 600000) {
      const sliceMs = refusedStarted
        ? 0
        : !isLikelyLegacyBridge(project) && (resent || m.fromStall || m.needCompile || !m.compileAcked) && !(s && s.compileRequested > m.compileRequested)
          ? 250
          : undefined;
      const w = await waitBridge(project, {
        sincePid: m.processId > 0 ? m.processId : 0, sinceDomain: m.domain, sinceStarted: m.compileStarted,
        sinceFinished: m.compileFinished, sinceRequested: m.compileRequested, wantIdle: m.domain < 0, minPumps: 3,
        minIdleMs: resent ? 250 : 1000,
      }, sliceMs);
      if (w.ready && w.status?.codeVersion) {
        s = w.status;
        refusedStarted = 0;
        const reqReady = (m.compileRequested < 0 || s.compileRequested === undefined || s.compileRequested > m.compileRequested) &&
          !(s.compileRequested === undefined && s.pendingCommands > 0);
        if (m.processId > 0 && s.processId !== m.processId) break;
        if (m.domain < 0) {
          reloaded = true;
          if (!s.isCompiling && !s.isUpdating) break;
          idleCount = 0;
        } else if (s.domain !== m.domain) {
          reloaded = true;
          if (!s.isCompiling && !s.isUpdating) break;
          idleCount = 0;
        } else if (!w.legacy) {
          break;
        } else if (reqReady && !s.isCompiling && !s.isUpdating) {
          if (s.compileFinished > m.compileFinished && s.hasCompileErrors) break;
          idleCount++;
          if (idleCount >= (s.compileStarted > m.compileStarted || s.compileFinished > m.compileFinished ? 50 : 10)) break;
        } else {
          idleCount = 0;
        }
      } else if (w.reloading) {
        refusedStarted = Date.now();
        idleCount = 0;
        await sleep(20);
        continue;
      } else {
        idleCount = 0;
      }
      const pkHint = w.ready ? null : peekFromWait(w);
      const sCur = w.ready ? w.status : (w.timeout && (w.mainThreadLagMs ?? 0) < 250 ? w.lastStatus : null);
      if (sCur) s = sCur;
      const unackedWhileIdle = !!(
        s &&
        !w.legacy &&
        !isLegacyBridge(project, s) &&
        m.compileRequested >= 0 &&
        s.compileRequested !== undefined &&
        !(s.compileRequested > m.compileRequested) &&
        (m.processId <= 0 || s.processId === m.processId) &&
        (m.domain < 0 || s.domain === m.domain) &&
        !(m.compileStarted >= 0 && s.compileStarted > m.compileStarted) &&
        !s.isCompiling &&
        !s.isUpdating &&
        !s.isPlaying &&
        !s.willChangePlaymode &&
        (w.ready || (w.timeout && (w.mainThreadLagMs ?? 0) < 250)) &&
        (w.pendingCommands ?? s.pendingCommands ?? 0) === 0 &&
        !w.currentCommand
      );
      if (unackedWhileIdle) {
        if (!resent) {
          resent = true;
          sentSig = quickSourceSig(project) || sentSig;
          recoveryNote = m.fromStall || m.needCompile
            ? 'Unity never received the compile request sent while the Editor was busy; resent it'
            : 'Unity never received the background compile request; resent it';
          try {
            const cr = await callOnce(project, 'compile', { body: {}, timeoutMs: Math.min(5000, stallMs()) });
            if (cr && cr.ok === false) throw new Error(cr.error || cr.message || 'compile failed');
          } catch (e) {
            const isTransient = e?.name === 'TimeoutError' || isNetDisconnect(e);
            if (!isTransient) {
              try { fs.rmSync(f, { force: true }); } catch (rmErr) { debugSwallow('compile-flow.settleBg.rm', rmErr); }
              throw e;
            }
            debugSwallow('compile-flow.settleBg.resend.transient', e);
          }
          waitStart = Date.now();
          tracker = createWaitTracker(project, waitStart, s, 'background-compile');
          continue;
        }
        droppedMarker = true;
        recoveryNote = 'Unity never acknowledged the resent compile request while idle; cleared stale background-compile marker';
        break;
      }
      const c = await tracker.check(sCur, 'background-compile', pkHint);
      if (c?.legacyPlayDeferred) { s = c.status; break; }
      if (c?.stalled) { stalled = c; break; }
      if (s && m.compileRequested >= 0 && s.compileRequested !== undefined && !(s.compileRequested > m.compileRequested) && !s.isCompiling && !s.isUpdating) {
        if (w.legacy || isLegacyBridge(project, s)) {
          if (Date.now() - waitStart >= 30000) break;
        } else if (Date.now() - waitStart >= stallMs()) {
          const diag = await collectUnityDiag(project, { status: s, phase: 'background-compile', waitedMs: Date.now() - waitStart });
          stalled = { stalled: true, diag, stallReason: formatStallReason(diag) };
          break;
        }
      }
      if (w.refused) {
        if (!refusedStarted) refusedStarted = Date.now();
        await sleep(Date.now() - refusedStarted < 4000 ? 25 : 60);
      } else {
        refusedStarted = 0;
        if (!w.timeout) await sleep(30);
      }
    }
    const d = stalled?.diag;
    const realBlocker = !!(
      d && (
        d.portState === 'http-timeout' ||
        d.portState === 'busy' ||
        d.portState === 'refused' ||
        (d.mainThreadLagMs ?? 0) >= Math.min(2000, stallMs()) ||
        d.dialogs?.length ||
        d.isCompiling ||
        d.isUpdating ||
        d.willChangePlaymode ||
        (d.pendingCommands ?? 0) > 0 ||
        d.currentCommand
      )
    );
    const stallKey = stalled ? String(stalled.stallReason || '').replace(/\b\d+(\.\d+)?s\b/g, 'Xs') : null;
    const repeatedSameStall = !!(stallKey && m.lastStallKey && m.lastStallKey === stallKey && !realBlocker);
    const idleDiag = !!(
      d &&
      d.portState === 'answering' &&
      (d.mainThreadLagMs ?? 0) < Math.min(2000, stallMs()) &&
      !d.isCompiling &&
      !d.isUpdating &&
      !d.willChangePlaymode &&
      !d.dialogs?.length &&
      !(d.pendingCommands > 0) &&
      !d.currentCommand
    );
    const keepBg = canContinueInBg(d) && !idleDiag && !repeatedSameStall;
    if (keepBg) {
      await rememberCompiledSources(project, Date.now() - 10000, { build: 'existing' });
      try {
        const curSig = quickSourceSig(project);
        const still = readJson(f, null);
        if (!still || still.at !== m.at) throw new Error('bg-compile marker replaced');
        fs.writeFileSync(f, JSON.stringify({
          ...m,
          ...(curSig ? { sig: curSig } : {}),
          ...(stallKey && !realBlocker ? { lastStallKey: stallKey } : {}),
        }));
      } catch (e) {
        debugSwallow('compile-flow.settleBg.keepBg', e);
      }
    } else if (stalled) {
      fs.rmSync(f, { force: true });
    }
    if (stalled) {
      const r = {
        ok: false, stalled: true, stallReason: stalled.stallReason, diag: stalled.diag,
        background: true, compiled: false, reloaded: false, errors: [stalled.stallReason],
        ms: Date.now() - m.at, waitedMs: Date.now() - t0, compileMs: 0, warnings: [], compileWarnings: 0, hotNote: m.reason,
        isPlaying: stalled.diag?.isPlaying,
        ...(keepBg ? { note: STALL_BG_NOTE } : {}),
      };
      noteCompile(project, r);
      return r;
    }
    if (!resent && !droppedMarker && s && m.needCompile && !(m.compileRequested >= 0 && s.compileRequested > m.compileRequested) &&
        !s.isPlaying && (m.domain < 0 || (s.processId === m.processId && s.domain === m.domain)) && !s.isCompiling && !s.isUpdating) {
      const curSig = quickSourceSig(project);
      const lastSigFile = path.join(dataDir(project), 'last-compile-sig.txt');
      let sigDirty = true;
      try { sigDirty = !fs.existsSync(lastSigFile) || fs.readFileSync(lastSigFile, 'utf8') !== curSig; } catch (e) { debugSwallow('compile-flow.settleBg.sigDirty', e); }
      if (sigDirty) {
        fs.rmSync(f, { force: true });
        return await compileInner(project, { wait: true, hot: false });
      }
    }
    fs.rmSync(f, { force: true });
    const diag = await tracker.finishDiag(s, 'background-compile');
    if (s && m.processId > 0 && s.processId !== m.processId) reloaded = true;
    const didCompile = reloaded || (s && m.compileStarted >= 0 && s.compileStarted > m.compileStarted);
    const deferredInPlay = !!(s?.isPlaying && !didCompile && s?.compileDeferred);
    if (recoveryNote) emitSharedNotice(`  note: ${recoveryNote}`);
    const r = {
      ok: !!s && !s.hasCompileErrors, background: true, compiled: !!didCompile, reloaded, errors: s?.compileErrors || [],
      ms: Date.now() - m.at, waitedMs: Date.now() - t0, compileMs: didCompile ? (s?.lastCompileMs || 0) : 0,
      warnings: [], compileWarnings: s?.compileWarnings ?? 0, hotNote: m.reason,
      ...(deferredInPlay ? {
        compileDeferred: true, isPlaying: true,
        note: 'In Play mode: Unity compiles this when Play stops (Preferences › Script Changes While Playing); until then the old code runs. restartPlay (CLI --restart-play) stops Play, compiles and enters Play again (the game state is lost)',
      } : recoveryNote ? { note: recoveryNote } : {}),
      ...(droppedMarker ? { droppedMarker: true } : {}),
      ...(diag ? { diag } : {}),
    };
    if (didCompile) {
      clearLastApplied(project);
      evalStatus.delete(project);
      autoStatus.delete(project);
    }
    if (r.ok && didCompile) {
      markCompiledClean(dataDir, project);
      if (sentSig) {
        try {
          fs.mkdirSync(dataDir(project), { recursive: true });
          fs.writeFileSync(path.join(dataDir(project), 'last-compile-sig.txt'), sentSig);
        } catch (e) {
          debugSwallow('compile-flow.settleBg.writeSig', e);
        }
      }
      r.snapshotMs = 0;
      await rememberCompiledSources(project, m.at);
      scheduleHotSnapshot(project);
    } else if (!r.ok && r.errors?.length) {
      saveCompileErrorsState(dataDir, project, r.errors);
    }
    if (reloaded) r.reload = lastReloadProfile(project, { batchMode: s?.batchMode !== false, since: m.at }) || undefined;
    if (didCompile || !r.ok || diag) noteCompile(project, r);
    return r;
  }
}

export function lastReloadProfile(project, { batchMode = true, since = 0 } = {}) {
  let logProf = null;
  const file = batchMode ? path.join(dataDir(project), 'unity-batch.log') : path.join(process.env.LOCALAPPDATA || '', 'Unity', 'Editor', 'Editor.log');
  try {
    const st = fs.statSync(file);
    if (st.mtimeMs >= since - 1000) {
      const fd = fs.openSync(file, 'r');
      const len = Math.min(st.size, 256 * 1024);
      const buf = Buffer.alloc(len);
      fs.readSync(fd, buf, 0, len, st.size - len);
      fs.closeSync(fd);
      const text = buf.toString('utf8');
      const at = text.lastIndexOf('Domain Reload Profiling:');
      if (at >= 0) {
        const lines = text.slice(at).split(/\r?\n/);
        const ms = Number(/Domain Reload Profiling:\s*(\d+)ms/.exec(lines[0])?.[1]);
        const parts = [];
        for (const l of lines.slice(1, 60)) {
          const m = /^(\t+)([\w.]+) \((\d+)ms\)/.exec(l);
          if (!m) { if (parts.length) break; continue; }
          parts.push({ name: m[2], ms: Number(m[3]), depth: m[1].length });
        }
        const leaves = parts.filter((p, i) => !(parts[i + 1] && parts[i + 1].depth > p.depth));
        if (Number.isFinite(ms) && ms > 0) {
          logProf = { ms, top: leaves.sort((a, b) => b.ms - a.ms).slice(0, 4).filter((p) => p.ms >= 50).map((p) => `${p.name} ${p.ms}`) };
        }
      }
    }
  } catch (e) {
    if (e?.code !== 'ENOENT') debugSwallow('compile-flow.lastReloadProfile', e);
  }
  let bridgeProf = null;
  try {
    const pf = path.join(dataDir(project), 'last-reload-profile.json');
    const st = fs.statSync(pf);
    if (st.mtimeMs >= since - 2000) {
      const raw = JSON.parse(fs.readFileSync(pf, 'utf8'));
      if (raw && (!since || !raw.atUtcMs || raw.atUtcMs >= since - 2000)) bridgeProf = raw;
    }
  } catch (e) {
    if (e?.code !== 'ENOENT') debugSwallow('compile-flow.lastReloadProfile.bridge', e);
  }
  if (!logProf && !bridgeProf) return null;
  const ms = logProf?.ms || bridgeProf?.afterReloadMs || bridgeProf?.firstDelayMs || 0;
  const slowInit = (bridgeProf?.slowInitCallbacks || []).filter((x) => x && x.ms >= 15).slice(0, 5);
  const slowPost = (bridgeProf?.slowPostprocessors || []).filter((x) => x && x.ms >= 15).slice(0, 5);
  const initAssemblies = (bridgeProf?.initOnLoadAssemblies || []).slice(0, 5);
  return {
    ms,
    top: logProf?.top || [],
    ...(slowInit.length ? { slowInit } : {}),
    ...(slowPost.length ? { slowPost } : {}),
    ...(bridgeProf?.postprocessTotalMs >= 15 ? { postTotalMs: bridgeProf.postprocessTotalMs } : {}),
    ...(initAssemblies.length ? { initAssemblies } : {}),
  };
}

async function sessionCompile(project, s, opts = {}) {
  const { force = false, hot = true, requireHot = false, strict = false } = opts;
  const analyze = resolveAnalyzeMode(opts, callerEnv());
  const t0 = Date.now();
  const s0 = await status(project, 10000);
  if (!s0?.codeVersion) throw new Error(await explainBlocked(project, 'the lab Editor is not answering (node tools/unitylab.mjs lab status)'));
  const port = await hotDaemon(project);
  if (!port) throw new Error(missingHotPatchMessage());
  const key = s0.processId * 1000000 + s0.domain;
  const prev = readState(s);
  const held = prev.last?.status === 'patch' ? prev.last : null;
  const body = { domain: key, force, messages: s0.messageDriver === true, analyze, ...(held && !force ? { appliedSeq: held.seq, appliedDaemon: held.daemon } : {}) };
  let r = await hotPost(port, 'patch', body);
  if (r.status === 'needctx') r = await hotPost(port, 'patch', { ...body, ctx: await hotCtx(project) });
  const wasSame = r.status === 'same';
  const sameWarns = wasSame ? (r.analyzerWarnings ?? prev.last?.analyzerWarnings) : undefined;
  const sameNote = wasSame ? (r.analyzeNote ?? prev.last?.analyzeNote) : undefined;
  if (wasSame) r = { ...prev.last, analyzerWarnings: sameWarns, analyzeNote: sameNote };
  const tDaemon = Date.now();
  const warnings = normalizeAnalyzerWarnings(r.analyzerWarnings);
  const sc = checkStrictBugs(warnings, strict);
  if (!sc.failed) {
    const st = { ...prev, last: r, at: Date.now() };
    if (r.status === 'patch' || r.status === 'nochange') st.good = r.status === 'patch' ? r : null;
    writeState(s, st);
  }
  const base = { hot: true, lab: true, session: s.id, compiled: false, reloaded: false, warnings, compileWarnings: 0,
    ...(r.analyzeNote ? { analyzeNote: r.analyzeNote } : {}),
    files: r.files, methods: r.methods, timings: r.timings,
    phases: { daemon: tDaemon - t0 }, isPlaying: s0.isPlaying, codeVersion: s0.codeVersion, hotWarnings: [] };
  if (!hot) base.hotWarnings.push('a full compile does not run in the shared lab Editor (it would change the code of every session): hot-patched instead where possible');
  if (r.status === 'errors') return { ...base, ok: false, errors: r.errors, checked: !!r.checked, ms: Date.now() - t0 };
  if (sc.failed) return { ...base, ok: false, strictFailed: true, errors: sc.errors, ms: Date.now() - t0 };
  if (r.status === 'patch' || r.status === 'nochange') {
    const store = labStore();
    let applied = false;
    try { applied = await tryApplyNow(store); }
    catch (e) { base.hotWarnings.push(`patch ready, but loading it into the lab failed: ${e.message}`); }
    base.phases.apply = Date.now() - tDaemon;
    if (!applied && !base.hotWarnings.length) base.hotWarnings.push('the lab Editor is busy with another session: your patch loads when your next eval / scenario / test / play runs');
    base.hotWarnings.push(...(store?.notes.splice(0) || []));
    const patched = (r.patches || []).reduce((n, p) => n + (p.methods?.length || 0), 0);
    if (r.status === 'nochange' && !applied) return { ...base, ok: true, errors: [], unchanged: true, ms: Date.now() - t0 };
    return { ...base, ok: true, errors: [], patched, restored: 0, labApplied: applied, ...(wasSame ? { same: true, unchanged: true } : {}), ms: Date.now() - t0,
      newTypes: (r.newTypes || []).flatMap((n) => n.types || []), ...(r.status === 'nochange' ? { restoredToBase: true } : {}) };
  }
  const cn = r.checkNote ? ` · quick check found no errors (${r.checkNote})` : '';
  const reason = (r.reason || r.status) + cn;
  if (requireHot && s0.isPlaying) {
    return {
      ...base, hot: false, ok: false, needsFullCompile: true, hotNote: reason,
      errors: [`cannot hot-patch into the open Play session (${reason}): re-run the scenario from step 1 without --from`],
      ms: Date.now() - t0,
    };
  }
  return { ...base, hot: false, deferred: true, ok: true, errors: [], hotNote: reason, ms: Date.now() - t0 };
}

function attachCompileRefs(r, fallbackProject, csDisk) {
  if (!r || r.skipped || r.skippedForeignErrors || r.paused) return r;
  try {
    const targetRoot = r.project || fallbackProject;
    const commitBaseline = r.ok !== false && !r.stalled && !r.needsFullCompile;
    const rc = checkCompileRefs(targetRoot, { dataDirFn: dataDir, csDisk, commitBaseline });
    if (rc?.warnings?.length) {
      r.refWarnings = rc.warnings;
      r.refIssues = rc.structured;
    }
    if (rc) r.refCheckMs = rc.ms;
  } catch (e) {
    debugSwallow('compile-flow.attachCompileRefs', e);
  }
  return r;
}

async function compileWithAnalyze(project, opts = {}, refCtx = null) {
  const sess = currentSession();
  if (sess && norm(project).toLowerCase() === norm(sess.lab).toLowerCase()) {
    const r = await sessionCompile(project, sess, opts);
    r.project = sess.root;
    if (!(r.same || (opts.ifChanged && r.unchanged))) {
      recordAnalyzeUsage(reqCtx(), r.warnings);
      noteCompile(project, r);
    }
    return r;
  }
  if (opts.auto) {
    let r;
    try {
      r = await compileInner(project, opts);
      r.project = project;
    } catch (e) {
      if (!e?.paused && !e?.licenseError) {
        note(project, { kind: 'compile', result: 'failed', level: 'error', title: 'Compile did not finish', detail: e.message, toast: true });
      }
      throw e;
    }
    if (r.skipped || r.alreadyNoted) return r;
    if (!(r.background && r.waitedMs === undefined)) noteCompile(project, r);
    return r;
  }
  return withSharedTurn(
    {
      dataDirFn: dataDir,
      project,
      cmd: 'compile',
      detail: opts.ifChanged ? 'auto-check' : (opts.hot === false ? 'full' : null),
      onReclaimPlay: () => reclaimStopPlay(project),
    },
    async () => {
      const touchedOpt = Array.isArray(opts.touched) && opts.touched.length ? opts.touched : null;
      const own = recordSessionSources(dataDir, project, { claimChanges: true, deferWrite: true, ...(touchedOpt ? { touchedFiles: touchedOpt } : {}) });
      if (refCtx) refCtx.csDisk = own.disk || null;
      const mergedTouched = [...new Set([...(touchedOpt || []), ...(own.claimed || []), ...(own.removed || [])])];
      const innerOpts = mergedTouched.length ? { ...opts, touched: mergedTouched } : opts;
      const tCall = Date.now();
      let r;
      try {
        r = await compileInner(project, innerOpts);
        r.project = project;
      } catch (e) {
        own.flush?.();
        if (e?.paused) {
          return {
            ok: false, code: 'paused', paused: true, compiled: false, reloaded: false,
            errors: [e.message], warnings: [], compileWarnings: 0, ms: Date.now() - tCall, project,
          };
        }
        if (!e?.licenseError) {
          note(project, { kind: 'compile', result: 'failed', level: 'error', title: 'Compile did not finish', detail: e.message, toast: true });
        }
        throw e;
      }
      if (r.ok && !r.background && !r.compileDeferred && !r.timeout) {
        const needsCleanMark = !((r.unchanged || r.same) && own.claimed.length === 0 && own.dirtyForSession.length === 0 && activeCompileErrors(dataDir, project).length === 0);
        if (needsCleanMark) markCompiledClean(dataDir, project, { knownDisk: r.hot ? own.disk : null, ...(touchedOpt ? { touchedFiles: touchedOpt } : {}), claimSession: own.session, claimFiles: own.claimed });
      } else if (!r.ok && r.errors?.length && !r.stalled && !r.needsFullCompile && !r.strictFailed) {
        own.flush?.();
        saveCompileErrorsState(dataDir, project, r.errors);
        const cls = classifyCompileErrors(dataDir, project, r.errors);
        if (cls.anyForeign) {
          r.foreignCompile = cls;
          r.foreignCompileNote = cls.summaryNote;
          r.errors = cls.annotatedErrors;
          if (opts.ifChanged && cls.allForeign && own.dirtyForSession.length === 0) {
            return { ...r, ok: true, unchanged: true, skippedForeignErrors: true, foreignCompileNote: cls.summaryNote };
          }
        }
      } else {
        own.flush?.();
      }
      if (!r.skipped && !r.alreadyNoted && !(r.same && !r.unshownAuto) && !(opts.ifChanged && r.unchanged)) {
        recordAnalyzeUsage(reqCtx(), r.warnings);
      }
      if (r.skipped || r.alreadyNoted || ((r.same || (opts.ifChanged && r.unchanged)) && !r.diag)) return r;
      if (!(r.background && r.waitedMs === undefined)) noteCompile(project, r);
      return r;
    }
  );
}

export async function compile(project, opts = {}) {
  const refCtx = { csDisk: null };
  const r = await compileWithAnalyze(project, opts, refCtx);
  if (r && r.assets) {
    const a = r.assets;
    if (a.ok === false || a.imported?.length || a.stale?.length || a.spine || (a.prefabs || []).some((p) => p.addedNodes || p.wiredFields)) r.unchanged = false;
  }
  return opts.auto ? r : attachCompileRefs(r, r?.project || project, refCtx.csDisk);
}

async function restartPlaySession(project) {
  const stop = await runCmd(project, 'stop', {});
  if (stop.ok === false) return { ok: false, errors: ['could not stop Play to re-run Awake / Start: ' + (stop.error || stop.text)] };
  const p = await runCmd(project, 'play', { current: true });
  const replayed = p.ok !== false;
  return {
    playRestarted: replayed,
    ...(replayed ? {} : { ok: false, errors: ['re-entering Play failed: ' + (p.error || p.text)] }),
    note: replayed ? 'Awake / Start of live objects changed, so Play was restarted to run them with the new code: the in-memory game state was reset; saved data (PlayerPrefs, save files) is kept'
      : 'Play was stopped to re-run Awake / Start, but entering Play again failed',
  };
}

async function verifyLoadedCode(project) {
  const t0 = Date.now();
  const w = await waitEditorIdle(project, { t0, phase: 'verify', maxMs: 60000 }).catch((e) => { debugSwallow('compile-flow.verifyLoadedCode.idle', e); return null; });
  if (!w?.ok) return { ok: false, why: 'the Editor did not become idle after entering Play' };
  const h = await hotCompile(project, w.status, t0, { analyze: 'none' }).catch((e) => ({ note: e.message }));
  if (h.done && h.result.ok) return { ok: true, hot: !!h.result.patched };
  if (/HotPatch|hot reload failed|not running|.NET/i.test(h.note || '') && !h.needsReload) return { ok: true, unknown: true };
  return { ok: false, why: h.note || (h.result?.errors || []).join(' | ') || 'source files differ from the loaded code' };
}

async function compileInner(project, opts = {}) {
  const { timeoutMs = 300000, hot: hotOpt = true, force = false, wait = false, auto = false, ifChanged = false, restartPlay = false, requireHot = false, touched = undefined, strict = false, forceReload = false, reenable = true } = opts;
  const hot = hotOpt && callerEnv('UNITYLAB_HOT') !== '0';
  const analyze = resolveAnalyzeMode(opts, callerEnv());
  const t0 = Date.now();
  if (auto) {
    if (fs.existsSync(bgFile(project))) return { ok: false, skipped: 'background compile pending' };
    const usable = (s) => s && s.codeVersion && !s.isCompiling && !s.isUpdating && !s.hasCompileErrors && s.domain !== undefined;
    const prev = autoStatus.get(project);
    const same = (a, b) => a.processId === b.processId && a.domain === b.domain && a.messageDriver === b.messageDriver && a.isPlaying === b.isPlaying;
    let s = null;
    let h;
    if (prev) {
      const fresh = status(project, 3000).catch((e) => { debugSwallow('compile-flow.compileInner.autoStatus', e); return null; });
      h = await hotCompile(project, prev, t0, { auto: true, touched, analyze, gate: fresh.then((x) => usable(x) && same(x, prev)) }).catch((e) => ({ note: e.message }));
      s = await fresh;
      if (!usable(s)) { autoStatus.delete(project); return { ok: false, skipped: 'Editor busy' }; }
      if (h.note === 'Editor state changed' || !same(s, prev)) h = null;
    }
    if (!h) {
      s ??= await status(project, 3000);
      if (!usable(s)) { autoStatus.delete(project); return { ok: false, skipped: 'Editor busy' }; }
      h = await hotCompile(project, s, t0, { auto: true, touched, analyze }).catch((e) => ({ note: e.message }));
    }
    autoStatus.set(project, s);
    if (!h.done) return { ok: false, skipped: h.note };
    if (h.result.ok === false) return { ok: false, skipped: 'errors (the next compile reports them)' };
    return { ...h.result, auto: true };
  }
  if (autoRunning.has(project)) await autoRunning.get(project);
  let bgMeta = readJson(bgFile(project), null);
  if (bgMeta && restartPlay && (await status(project, 2000))?.isPlaying) {
    try { fs.rmSync(bgFile(project), { force: true }); } catch (e) { debugSwallow('compile-flow.compileInner.rmBg', e); }
    bgMeta = null;
  }
  const bg = bgMeta ? await settleBackgroundCompile(project) : null;
  if (bg?.stalled) return { ...bg, alreadyNoted: true };
  if (bg && !bg.ok) {
    if (ifChanged && bgMeta?.sig && bgMeta.sig === quickSourceSig(project)) return { ...bg, alreadyNoted: true };
  }
  if (bg?.ok && bg.compiled && bgMeta?.fromStall && bgMeta?.sig && bgMeta.sig === quickSourceSig(project)) {
    return { ...bg, ms: Date.now() - t0, totalMs: bg.ms, alreadyNoted: true };
  }
  emitProgress(1, 3, 'checking Unity Editor state');
  const w0 = await waitEditorIdle(project, { t0, phase: 'pre-compile', maxMs: Math.min(timeoutMs, Math.max(120000, recentFullMs(project) ? recentFullMs(project) * 3 + reloadStallMs(project) : 120000)) });
  if (!w0.ok) {
    const keepBg = canContinueInBg(w0.diag);
    if (keepBg) {
      await savePendingBgCompile(project, w0.lastStatus, {
        at: t0, reason: 'compile requested while Editor was busy', diag: w0.diag, fromStall: true,
        queueCompile: !w0.diag?.isCompiling && !w0.lastStatus?.isPlaying,
      });
    }
    return {
      ok: false, stalled: true, stallReason: w0.stallReason, diag: w0.diag,
      compiled: false, reloaded: false, errors: [w0.stallReason], warnings: [], compileWarnings: 0,
      ms: Date.now() - t0, compileMs: 0, isPlaying: w0.lastStatus?.isPlaying, codeVersion: w0.lastStatus?.codeVersion,
      ...(keepBg ? { note: STALL_BG_NOTE } : {}),
    };
  }
  const s0 = w0.status;
  let assetRes = null;
  if (s0.assetsDirty > 0 || opts.assetPaths?.length) {
    assetRes = await call(project, 'assetsync', { body: { paths: opts.assetPaths || [] }, timeoutMs: 120000 }).catch((e) => ({ ok: false, error: e.message }));
  }
  const withAssets = (obj) => (assetRes && obj && !obj.assets ? { ...obj, assets: assetRes } : obj);
  const assetStale = (assetRes?.stale || []).filter((x) => x.live > 0);
  if (s0.domain === undefined) {
    throw new Error(isRepoInstall()
      ? `The bridge in the Editor is outdated (${s0.codeVersion}) and has no compile command: run sync / publish`
      : `The bridge in the Editor is outdated (${s0.codeVersion}) and has no compile command: import the newer UnityLab.unitypackage in Unity`);
  }
  let hotNote = null;
  let needsReload = !!forceReload;
  let partial = null;
  let fallbackWarnings = [];
  let fallbackAnalyzeNote = undefined;
  if (hot) {
    emitProgress(2, 3, 'analyzing & hot-patching C#');
    try {
      const h = await hotCompile(project, s0, t0, { force, fastDaemon: !force, touched, analyze, strict, reenable, burstFallback: !!opts.burstFallback });
      if (h.done) {
        const res = h.result;
        if (w0.diag) res.diag = w0.diag;
        const unchanged = res.ok && !res.unshownAuto && !!(res.same || (!res.patched && !res.restored && !(res.methods || []).length && !(res.newTypes || []).length));
        if (res.ok && restartPlay && s0.isPlaying && (staleLive(res).length || assetStale.length)) {
          const rp = await restartPlaySession(project);
          return withAssets({ ...res, ...rp, ms: Date.now() - t0 });
        }
        return withAssets(unchanged ? { ...res, unchanged: true } : res);
      }
      hotNote = h.note;
      needsReload = needsReload || !!h.needsReload;
      partial = h.partial || null;
      fallbackWarnings = h.warnings || [];
      fallbackAnalyzeNote = h.analyzeNote;
    } catch (e) {
      if (e?.paused || e?.licenseError) throw e;
      if (!isRepoInstall() && /requires the \.NET 10 Runtime|was not found on PATH/i.test(e?.message || '')) throw e;
      hotNote = 'hot reload failed: ' + e.message;
    }
  }
  if (strict && fallbackWarnings.length) {
    const sc = checkStrictBugs(fallbackWarnings, true);
    if (sc.failed) {
      return withAssets({
        ok: false, hot: false, strictFailed: true, compiled: false, reloaded: false,
        errors: sc.errors, warnings: fallbackWarnings, compileWarnings: 0,
        ...(fallbackAnalyzeNote ? { analyzeNote: fallbackAnalyzeNote } : {}),
        ms: Date.now() - t0, compileMs: 0, isPlaying: s0.isPlaying, codeVersion: s0.codeVersion,
        ...(partial ? { partial } : {}), ...(w0.diag ? { diag: w0.diag } : {}),
      });
    }
  }
  if (requireHot && s0.isPlaying) {
    const reason = hotNote || 'code changes require a full Unity compile';
    return withAssets({
      ok: false, hot: false, compiled: false, reloaded: false, needsFullCompile: true, hotNote: reason,
      errors: [`cannot hot-patch into the open Play session (${reason}): re-run the scenario from step 1 without --from so Unity can exit Play and do a full compile`],
      warnings: fallbackWarnings, compileWarnings: 0,
      ...(fallbackAnalyzeNote ? { analyzeNote: fallbackAnalyzeNote } : {}),
      ms: Date.now() - t0, compileMs: 0, isPlaying: true, codeVersion: s0.codeVersion,
      ...(partial ? { partial } : {}),
    });
  }
  if (needsReload && s0.isPlaying && !restartPlay) {
    const reason = hotNote || 'reverting hot-patched code needs a domain reload';
    return withAssets({
      ok: false, hot: false, compiled: false, reloaded: false, needsFullCompile: true, needsReload: true, hotNote: reason,
      errors: ['reverting this needs a domain reload: stop Play, then compile again (or pass --restart-play)'],
      warnings: fallbackWarnings, compileWarnings: 0,
      ...(fallbackAnalyzeNote ? { analyzeNote: fallbackAnalyzeNote } : {}),
      ms: Date.now() - t0, compileMs: 0, isPlaying: true, codeVersion: s0.codeVersion,
      ...(partial ? { partial } : {}),
    });
  }
  if (!wait && !needsReload && hot && hotNote && /quick check found no errors/.test(hotNote) && !s0.isPlaying && !s0.hasCompileErrors && s0.compileRequested !== undefined) {
    emitProgress(3, 3, 'triggering background full compile');
    await savePendingBgCompile(project, s0, { at: t0, reason: hotNote, fromStall: false, queueCompile: false });
    try {
      const cr = await callOnce(project, 'compile', { body: {}, timeoutMs: 300 });
      if (cr && cr.ok === false) throw new Error(cr.error || cr.message || 'compile failed');
    } catch (e) {
      const isTransient = e?.name === 'TimeoutError' || isNetDisconnect(e);
      if (!isTransient) {
        try { fs.rmSync(bgFile(project), { force: true }); } catch (rmErr) { debugSwallow('compile-flow.bgCompile.rm', rmErr); }
        throw e;
      }
      debugSwallow('compile-flow.bgCompile.transient', e);
    }
    return withAssets({ ok: true, background: true, compiled: true, reloaded: false, errors: [], warnings: fallbackWarnings, compileWarnings: 0,
      ...(fallbackAnalyzeNote ? { analyzeNote: fallbackAnalyzeNote } : {}),
      ms: Date.now() - t0, expectMs: recentFullMs(project),
      hotNote, isPlaying: false, codeVersion: s0.codeVersion, partial: partial || undefined, ...(w0.diag ? { diag: w0.diag } : {}) });
  }
  if (s0.isPlaying && restartPlay) {
    const stop = await runCmd(project, 'stop', {});
    if (stop.ok === false) throw new Error('could not stop Play to recompile: ' + (stop.error || stop.text));
    const inner = await compileInner(project, { timeoutMs, hot: false, wait: true, analyze: 'none', forceReload: needsReload });
    let replayed = false;
    let verify = null;
    if (inner.ok) {
      const p = await runCmd(project, 'play', { current: true });
      replayed = p.ok !== false;
      if (replayed && hot) verify = await verifyLoadedCode(project);
    }
    const stale = verify && !verify.ok;
    return withAssets({
      ...inner, warnings: fallbackWarnings, ...(fallbackAnalyzeNote ? { analyzeNote: fallbackAnalyzeNote } : {}),
      unchanged: undefined, compiled: !!(inner.compiled || inner.reloaded || verify?.ok),
      ms: Date.now() - t0, hotNote, partial: partial || undefined, playRestarted: replayed,
      ...(verify ? { codeVerified: verify.ok } : {}),
      ...(stale ? { ok: false, errors: [...(inner.errors || []), `Play was restarted, but Unity is still running OLD code: ${verify.why}. Stop Play, run compile --no-hot --wait, then play`] } : {}),
      note: inner.ok ? (replayed ? `Play was stopped, the code compiled and Play entered again${verify?.ok ? ' (checked: the running code matches the source files)' : ''}: the in-memory game state (objects, statics, positions) was reset; saved data (PlayerPrefs, save files) is kept`
        : 'Play was stopped and the code compiled, but entering Play again failed')
        : 'Play was stopped to compile, and the compile failed: fix the errors, then enter Play again',
    });
  }
  emitProgress(3, 3, 'running Unity full compile');
  const ls = labStore();
  if (ls) await getBridgeHooks().beforeCall?.(ls, 'compile', {});
  const legacy0 = isLegacyBridge(project, s0);
  let r = null;
  if (legacy0) {
    try {
      r = await callOnceWatched(project, 'compile', { body: {}, timeoutMs });
    } catch (e) {
      if (e?.stalled) {
        const stallReason = formatStallReason(e.diag);
        const keepBg = canContinueInBg(e.diag);
        if (keepBg) {
          await savePendingBgCompile(project, s0, { at: t0, reason: hotNote || 'full compile', diag: e.diag, fromStall: true, queueCompile: false });
        }
        return withAssets({
          ok: false, stalled: true, stallReason, diag: e.diag, compiled: false, reloaded: false,
          errors: [stallReason], warnings: fallbackWarnings, compileWarnings: 0, ms: Date.now() - t0, compileMs: 0,
          isPlaying: s0.isPlaying, codeVersion: s0.codeVersion,
          ...(hotNote ? { hotNote } : {}), ...(partial ? { partial } : {}), ...(keepBg ? { note: STALL_BG_NOTE } : {}),
        });
      }
      const msg = String(e?.cause?.message || e?.message || '');
      const netDrop = isNetDisconnect(e) || (e?.name !== 'TimeoutError' && !/timed out|timeout|hết thời gian chờ/i.test(msg) && /fetch failed|aborted|socket/i.test(msg));
      if (!netDrop) throw e;
    }
  } else {
    try {
      r = await callOnce(project, 'compile', { body: opts.__recompile ? { recompile: true } : {}, timeoutMs: Math.min(timeoutMs, stallMs()) });
    } catch (e) {
      const msg = String(e?.cause?.message || e?.message || '');
      const netDrop = isNetDisconnect(e) || (e?.name !== 'TimeoutError' && !/timed out|timeout/i.test(msg) && /fetch failed|socket/i.test(msg));
      if (!netDrop) {
        if (e?.name === 'TimeoutError' || /timed out|timeout/i.test(msg)) {
          const pk = await peekUnity(project, 1200);
          const moved = pk.portState === 'refused' || (pk.lastStatus && (pk.lastStatus.domain !== s0.domain || pk.lastStatus.compileStarted > s0.compileStarted));
          if (!moved) {
            const diag = await collectUnityDiag(project, { status: pk.lastStatus || s0, phase: 'compile-request', waitedMs: Date.now() - t0, peek: pk });
            const stallReason = formatStallReason(diag);
            const keepBg = canContinueInBg(diag);
            if (keepBg) {
              await savePendingBgCompile(project, pk.lastStatus || s0, { at: t0, reason: hotNote || 'full compile', diag, fromStall: true, queueCompile: false });
            }
            return withAssets({
              ok: false, stalled: true, stallReason, diag, compiled: false, reloaded: false,
              errors: [stallReason], warnings: fallbackWarnings, compileWarnings: 0, ms: Date.now() - t0, compileMs: 0,
              isPlaying: (pk.lastStatus || s0).isPlaying, codeVersion: (pk.lastStatus || s0).codeVersion,
              ...(hotNote ? { hotNote } : {}), ...(partial ? { partial } : {}), ...(keepBg ? { note: STALL_BG_NOTE } : {}),
            });
          }
        } else {
          throw e;
        }
      }
    }
  }
  if (r && r.ok === false) throw new Error(r.error);
  let reloadPort = null;
  if (needsReload && !s0.isPlaying && !r?.isCompiling && !r?.packagesResolved && !r?.compileDeferred
      && (r?.domain === undefined || r.domain === s0.domain) && (r?.compileStarted === undefined || r.compileStarted === s0.compileStarted)) {
    const failReload = (why) => withAssets({
      ok: false, hot: false, compiled: false, reloaded: false, needsReload: true,
      errors: [`could not trigger domain reload after revert: ${why}`],
      warnings: fallbackWarnings, compileWarnings: 0,
      ...(fallbackAnalyzeNote ? { analyzeNote: fallbackAnalyzeNote } : {}),
      ...(hotNote ? { hotNote } : {}), ...(partial ? { partial } : {}),
      ms: Date.now() - t0, compileMs: 0, isPlaying: s0.isPlaying, codeVersion: s0.codeVersion,
    });
    let port = null;
    try {
      port = await hotDaemon(project);
    } catch (e) {
      return failReload(e?.message || String(e));
    }
    if (!port) return failReload(missingHotPatchMessage());
    if (fs.existsSync(noEvalFlag(project))) return failReload('eval is disabled for this project (Library/UnityLab/no-eval); stop and restart Unity to load the reverted code');
    const domKey = s0.processId * 1000000 + s0.domain;
    const reloadCode = 'UnityEditor.Compilation.CompilationPipeline.RequestScriptCompilation(); return 1;';
    let ec;
    try {
      ec = await hotPost(port, 'eval', { domain: domKey, code: reloadCode });
      if (ec?.status === 'needctx') {
        const ctx = await hotCtx(project);
        if (!ctx || ctx.ok === false) return failReload('hotctx failed: ' + (ctx?.error || 'unknown error'));
        ec = await hotPost(port, 'eval', { domain: domKey, ctx, code: reloadCode });
      }
    } catch (e) {
      return failReload('daemon eval failed: ' + (e?.message || String(e)));
    }
    if (ec?.status !== 'ok') {
      const errDetail = (ec?.errors || []).join(' | ') || ec?.error || ec?.status || 'compile failed';
      return failReload('compiling RequestScriptCompilation() failed: ' + errDetail);
    }
    await callOnce(project, 'hotpatch', { body: { patches: [] }, timeoutMs: 15000 }).catch((e) => debugSwallow('compile-flow.reload.clearPatch', e));
    if (s0.messageDriver) await callOnce(project, 'hotmessages', { body: { messages: [] }, timeoutMs: 10000 }).catch((e) => debugSwallow('compile-flow.reload.clearMsg', e));
    clearLastApplied(project);
    try { fs.rmSync(path.join(dataDir(project), 'hotpatch'), { recursive: true, force: true }); } catch (e) { debugSwallow('compile-flow.reload.rmDir', e); }
    try {
      const er = await callOnce(project, 'evalrun', { body: { dll: ec.dll, pdb: ec.pdb, type: ec.type }, timeoutMs: 15000 });
      if (er && er.ok === false) return failReload(er.error || 'evalrun returned ok: false');
    } catch (e) {
      const msg = String(e?.cause?.message || e?.message || '');
      const netDrop = isNetDisconnect(e) || (e?.name !== 'TimeoutError' && !/timed out|timeout/i.test(msg) && /fetch failed|socket/i.test(msg));
      if (!netDrop) return failReload('evalrun failed: ' + msg);
    }
    reloadPort = port;
  }

  let idleCount = 0;
  let idleSince = 0;
  let last = s0;
  let reloaded = false;
  let refusedStarted = 0;
  const sigFile = path.join(dataDir(project), 'last-compile-sig.txt');
  let curSig = null;
  let noHotDirty = false;
  if (!hot && !r?.isCompiling && !r?.packagesResolved) {
    curSig = quickSourceSig(project);
    try { noHotDirty = !fs.existsSync(sigFile) || fs.readFileSync(sigFile, 'utf8') !== curSig; } catch (e) { debugSwallow('compile-flow.noHotDirty', e); noHotDirty = true; }
  }
  const expectCompile = !!(r?.isCompiling || r?.packagesResolved || hotNote || needsReload || opts.__recompile);
  const minIdleMs = expectCompile ? 0 : (noHotDirty ? 750 : 0);
  const tracker = createWaitTracker(project, t0, s0, 'compile-wait');
  if (r?.compileDeferred && !r?.isCompiling && r.domain === s0.domain && r.compileStarted === s0.compileStarted) {
    const sNow = await status(project, statusWaitMs());
    last = sNow || { ...s0, compileDeferred: true, isCompiling: false };
  } else {
    while (Date.now() - t0 < timeoutMs) {
      const w = await waitBridge(project, {
        sincePid: s0.processId, sinceDomain: s0.domain, sinceStarted: s0.compileStarted,
        sinceFinished: s0.compileFinished, expectCompile, minPumps: 2, minIdleMs,
      }, refusedStarted ? 0 : undefined);
      if (w.ready && w.status?.codeVersion) {
        const s = w.status;
        last = s;
        refusedStarted = 0;
        if (s.processId !== s0.processId || s.domain !== s0.domain) {
          reloaded = true;
          if (!s.isCompiling && !s.isUpdating) break;
          idleCount = 0;
          idleSince = 0;
        } else if (!w.legacy) {
          if (!needsReload || s.isPlaying || s.compileDeferred || s.hasCompileErrors) break;
        } else if (!s.isCompiling && !s.isUpdating) {
          const started = s.compileStarted > s0.compileStarted;
          const finished = s.compileFinished > s0.compileFinished;
          if (finished && s.hasCompileErrors) break;
          if (!idleSince) idleSince = Date.now();
          idleCount++;
          const idleElapsed = Date.now() - idleSince;
          if (started || finished || r?.isCompiling || r?.packagesResolved) {
            if (idleCount >= 40 && idleElapsed >= 5000) break;
          } else if (expectCompile || noHotDirty) {
            if (idleCount >= 8 && idleElapsed >= 800) break;
          } else if (idleCount >= 3 && idleElapsed >= 250) {
            break;
          }
        } else {
          idleCount = 0;
          idleSince = 0;
        }
      } else if (w.reloading) {
        refusedStarted = Date.now();
        idleCount = 0;
        idleSince = 0;
        await sleep(20);
        continue;
      } else {
        idleCount = 0;
        idleSince = 0;
      }
      const pkHint = w.ready ? null : peekFromWait(w);
      const sCur = w.ready ? w.status : (w.timeout && (w.mainThreadLagMs ?? 0) < 250 ? w.lastStatus : null);
      if (sCur) last = sCur;
      const c = await tracker.check(sCur, 'compile-wait', pkHint);
      if (c?.legacyPlayDeferred) { last = c.status; break; }
      if (c?.stalled) {
        const keepBg = canContinueInBg(c.diag);
        if (keepBg) {
          await savePendingBgCompile(project, s0, { at: t0, reason: hotNote || 'full compile', diag: c.diag, fromStall: true, queueCompile: false });
        }
        return withAssets({
          ok: false, stalled: true, stallReason: c.stallReason, diag: c.diag, compiled: false, reloaded: false,
          errors: [c.stallReason], warnings: fallbackWarnings, compileWarnings: 0, ms: Date.now() - t0, compileMs: 0,
          isPlaying: last?.isPlaying, codeVersion: last?.codeVersion,
          ...(hotNote ? { hotNote } : {}), ...(partial ? { partial } : {}), ...(keepBg ? { note: STALL_BG_NOTE } : {}),
        });
      }
      if (w.refused) {
        if (!refusedStarted) refusedStarted = Date.now();
        await sleep(Date.now() - refusedStarted < 4000 ? 25 : 60);
      } else {
        refusedStarted = 0;
        if (!w.timeout) await sleep(30);
      }
    }
  }
  const s = last;
  const diag = (await tracker.finishDiag(s, 'compile-wait')) || w0.diag;
  const result = {
    ok: !s.hasCompileErrors,
    compiled: s.compileStarted > s0.compileStarted || reloaded,
    reloaded,
    errors: s.compileErrors || [],
    warnings: !s.hasCompileErrors ? fallbackWarnings : [],
    compileWarnings: s.compileWarnings ?? 0,
    ...(fallbackAnalyzeNote ? { analyzeNote: fallbackAnalyzeNote } : {}),
    ms: Date.now() - t0,
    compileMs: s.compileFinished > s0.compileFinished || reloaded ? s.lastCompileMs : 0,
    isPlaying: s.isPlaying,
    codeVersion: s.codeVersion,
    ...(diag ? { diag } : {}),
  };
  if (Date.now() - t0 >= timeoutMs) result.timeout = true;
  if (result.compiled || result.reloaded) clearLastApplied(project);
  if (reloaded) result.reload = lastReloadProfile(project, { batchMode: s.batchMode !== false, since: t0 }) || undefined;
  if (reloadPort) {
    if (reloaded) await hotPost(reloadPort, 'resetchain', {}).catch((e) => debugSwallow('compile-flow.resetchain', e));
    else if (result.ok) {
      result.ok = false;
      result.needsReload = true;
      result.errors = [...result.errors, 'requested a domain reload after the revert, but Unity did not reload; the previous hot patch may still be running: compile again, or restart Unity'];
    }
  }
  if (s.hasCompileErrors && !result.errors.length) {
    const logs = await call(project, 'logs', { body: { types: 'compile-error', limit: 50 }, timeoutMs: 10000 }).catch((e) => { debugSwallow('compile-flow.compileErrorsFallback', e); return null; });
    result.errors = (logs?.entries || []).map((e) => e.message);
  }
  if (!result.ok && !opts.__recompile && !legacy0 && !s.isPlaying && lockedCopyOnly(result.errors)) {
    await sleep(1000);
    const again = await compileInner(project, { ...opts, hot: false, wait: true, __recompile: true, timeoutMs: Math.max(30000, timeoutMs - (Date.now() - t0)) });
    const retried = `Unity could not overwrite a compiled DLL (another process held the file), so it compiled again${again.ok ? '' : ' and that failed too'}`;
    return withAssets({ ...again, ms: Date.now() - t0, ...(hotNote ? { hotNote } : {}), ...(partial ? { partial } : {}), retried });
  }
  if (s.isPlaying && !result.compiled) {
    result.compileDeferred = !!s.compileDeferred;
    result.note = s.compileDeferred
      ? `In Play mode: Unity compiles this when Play stops (Preferences › Script Changes While Playing); until then ${partial ? 'only the hot-patched part above runs the new code' : 'the old code runs'}. restartPlay (CLI --restart-play) stops Play, compiles and enters Play again (the game state is lost)`
      : 'In Play mode: Unity may defer compiling until Play exits (Preferences › Script Changes While Playing)';
    // Khi chạy --no-hot trong lúc đang Play, Unity hoãn biên dịch (hasCompileErrors vẫn false vì Roslyn chưa chạy).
    // Nếu HotPatch daemon đang sẵn chạy thì chạy /check nhanh để không báo nhầm ok: true khi file vẫn đang có lỗi C#.
    if (!hot && result.ok && result.compileDeferred) {
      const chkPort = await hotDaemon(project, { start: false, build: false }).catch((e) => { debugSwallow('compile-flow.deferredCheck.daemon', e); return null; });
      if (chkPort && s.processId && s.domain !== undefined) {
        const key = s.processId * 1000000 + s.domain;
        const chk = await hotPost(chkPort, 'check', { domain: key, clientProject: norm(project), analyze: 'none' }).catch((e) => { debugSwallow('compile-flow.deferredCheck.post', e); return null; });
        if (chk?.status === 'errors' && chk.errors?.length) {
          result.ok = false;
          result.checked = true;
          result.errors = chk.errors;
          result.note = 'In Play mode: Unity deferred compilation, and quick check still found compile error(s) — fix them, then stop Play or pass --restart-play / restartPlay: true to compile in Unity';
        }
      }
    }
  }
  if (hotNote) result.hotNote = hotNote;
  if (partial) result.partial = partial;
  if (result.ok && !result.compiled && !result.reloaded && !partial && !result.compileDeferred && !result.timeout) result.unchanged = true;
  if (!hot && result.ok && !result.compiled && !result.reloaded && !result.compileDeferred && !result.timeout) {
    const applied = s.hotApplied ?? (await call(project, 'hotctx', { body: {}, timeoutMs: 60000 }).catch((e) => { debugSwallow('compile-flow.noHotCheckApplied', e); return null; }))?.applied;
    if (applied > 0) {
      const h = await hotCompile(project, s, t0).catch((e) => { debugSwallow('compile-flow.noHotRestore', e); return null; });
      if (h?.done) return withAssets(h.result);
      if (h?.needsReload) return withAssets(await compileInner(project, { ...opts, hot: false, forceReload: true }));
    }
  }
  if (result.ok && !result.timeout) {
    if (!result.compileDeferred) {
      try {
        fs.mkdirSync(dataDir(project), { recursive: true });
        fs.writeFileSync(sigFile, curSig ?? quickSourceSig(project));
      } catch (e) {
        debugSwallow('compile-flow.writeSig', e);
      }
    }
    if (result.compiled || result.reloaded) {
      evalStatus.delete(project);
      result.snapshotMs = 0;
      await rememberCompiledSources(project, t0, { build: hot || 'existing' });
    }
    scheduleHotSnapshot(project, { configOnly: !result.compiled && !result.reloaded, deferred: !!s.isPlaying, build: hot || 'existing' });
  }
  return withAssets(result);
}

const QUICK_SIG_SKIP_DIRS = new Set(['Library', 'Temp', 'Logs', 'obj', '.git']);

export function quickSourceSig(project) {
  const cached = getJournalSourceSig(project);
  if (cached !== null) return cached;
  const parts = [];
  const walk = (dir, rel) => {
    let entries;
    try { entries = fs.readdirSync(dir, { withFileTypes: true }); } catch (e) { if (e?.code !== 'ENOENT') debugSwallow('compile-flow.quickSig.readdir', e); return; }
    for (const e of entries) {
      const n = e.name;
      if (n.startsWith('.') || n.endsWith('~')) continue;
      const full = path.join(dir, n);
      const r = rel ? `${rel}/${n}` : n;
      if (e.isDirectory()) {
        if (QUICK_SIG_SKIP_DIRS.has(n)) continue;
        walk(full, r);
      } else if (/\.(cs|asmdef|asmref|rsp)$/i.test(n)) {
        try { const st = fs.statSync(full); parts.push(`${r}:${st.size}:${Math.floor(st.mtimeMs)}`); } catch (err) { debugSwallow('compile-flow.quickSig.stat', err); }
      }
    }
  };
  walk(path.join(project, 'Assets'), 'Assets');
  walk(path.join(project, 'Packages'), 'Packages');
  const mf = path.join(project, 'Packages', 'manifest.json');
  try { const st = fs.statSync(mf); parts.push(`Packages/manifest.json:${st.size}:${Math.floor(st.mtimeMs)}`); } catch (e) { if (e?.code !== 'ENOENT') debugSwallow('compile-flow.quickSig.mf', e); }
  parts.sort();
  return parts.join('\n');
}

registerBridgeHooks({
  settleFirst,
  bgFileExists,
  awaitHotSnapshot,
});
