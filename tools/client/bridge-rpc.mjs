// bridge-rpc.mjs — Unity bridge RPC, wait/polling, status, diagnostics, and stop/cmd helpers (zero imports from lab.mjs).
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { debugSwallow } from '../debug-log.mjs';
import {
  reqCtx, callerEnv, callerPpid, callerSession, isClientDisconnected,
} from '../reqctx.mjs';
import { pidAlive } from '../state-file.mjs';
import { listDialogs, dialogText, isProgressDialog } from '../dialogs.mjs';
import { isNetDisconnect, httpJson, binRpcFallback, dropBinPool, binRpc } from './transport.mjs';
import {
  isRepoInstall, sleep, readJson, norm, realNorm, dataDir, workerInfo, ProjectMap,
  ensureDataDirOwner, shotPath, isNoWait, emitSharedNotice, sleepClientAware, getBridgeHooks,
} from './session-context.mjs';
import {
  bridgeInfoCache, aliveBridgePids, isBridgePidAlive, readBridgeConnection, isLegacyStatus,
  recordBridgeMode, getBridgeCaps, hasCap, isLegacyBridge, isLikelyLegacyBridge,
  unityProcesses, unityRunning, unityLogTail, unityLogStat, isActiveWorkLog, stallMs, lagLimitFor, diagMs, statusWaitMs,
  recentFullStats, compileStallMs, reloadStallMs, formatStallReason, withLogTail,
} from './bridge-discovery.mjs';

export const PROBE_CMDS = new Set(['status', 'peek', 'alive', 'wait', 'playlease']);
export const newRequestId = () => crypto.randomBytes(12).toString('hex');
export const idle = (s) => !s.isCompiling && !s.isUpdating;
export const evalStatus = new ProjectMap();

const LONG_SYNC_CMDS = new Set(['cmd:import', 'cmd:bind', 'cmd:shotscene', 'cmd:tmp', 'edit', 'hotctx']);

function ownBridgeCommand(cmd, body) {
  return cmd === 'cmd' ? 'cmd:' + (body && typeof body === 'object' ? body.cmd : '') : cmd;
}

function fallbackSessionId() {
  const h = getBridgeHooks().sharedSessionId;
  if (h) return h();
  const explicit = callerSession();
  return explicit && String(explicit).trim() ? String(explicit).trim() : `ppid-${callerPpid()}`;
}

function fallbackIsExplicitSession() {
  const h = getBridgeHooks().isExplicitSession;
  if (h) return h();
  const explicit = callerSession();
  return !!(explicit && String(explicit).trim());
}

export async function unityBusyProbe(project, peek = null) {
  const hook = getBridgeHooks().describeUnityBusy;
  if (hook) {
    return hook(project, { peekUnity, unityLogTail, listDialogs, dialogText, unityProcesses, peek });
  }
  const pk = peek || await peekUnity(project, 800);
  const st = pk.lastStatus || null;
  if (pk.portState === 'refused') return { busy: true, kind: 'domain-reload', summary: 'reloading domain or starting up', peek: pk, logTail: [] };
  if (st?.isCompiling) return { busy: true, kind: 'compiling', summary: 'compiling scripts', peek: pk, logTail: [] };
  if (st?.isUpdating) return { busy: true, kind: 'asset-import', summary: 'importing assets', peek: pk, logTail: [] };
  if (pk.currentCommand) return { busy: true, kind: 'command', summary: `running command "${pk.currentCommand}"`, peek: pk, logTail: [] };
  return { busy: false, kind: 'idle', summary: st?.isPlaying ? 'in Play mode (idle)' : 'idle', peek: pk, logTail: [] };
}

export async function callOnce(project, cmd, { method = 'GET', timeoutMs = 5000, body, signal, requestId } = {}) {
  const { dir, info, token, tokenBuf } = readBridgeConnection(project);
  if (!info || !token) {
    throw new Error(isRepoInstall()
      ? `The Editor of ${project} has never run the bridge (not installed, or Unity not opened yet)`
      : `The Editor of ${project} has never run the UnityLab bridge (import UnityLab.unitypackage via Assets > Import Package > Custom Package... in Unity, or open the project in Unity first)`);
  }
  const isProbe = PROBE_CMDS.has(cmd);
  const rid = isProbe ? null : (requestId || newRequestId());
  const retrySafe = isProbe || !!rid;
  const binPort = Number(info.binPort) || 0;
  const binKey = binPort > 0 ? `${info.port}:${binPort}` : '';
  const pidLive = !(info.processId > 0) || pidAlive(info.processId);
  if (binPort > 0 && info.processId > 0 && !pidLive) {
    dropBinPool(binPort);
    bridgeInfoCache.delete(project);
    aliveBridgePids.delete(project);
    const err = new Error(`Unity Editor (pid ${info.processId}) is no longer running`);
    err.code = 'ECONNREFUSED';
    throw err;
  }
  const canUseBin = pidLive && binPort > 0 && cmd !== 'wait' && cmd !== '__test_pause' && !binRpcFallback.has(binKey);
  let res;
  try {
    if (canUseBin) {
      let op = 4;
      let metaBuf = null;
      let b1Buf = null;
      if (cmd === 'status') {
        op = 3;
        if (body !== undefined) metaBuf = Buffer.from('1', 'ascii');
      } else if (cmd === 'peek' || cmd === 'alive') {
        op = 5;
      } else {
        metaBuf = Buffer.from(JSON.stringify(rid ? { cmd, reqId: rid } : { cmd }), 'utf8');
        if (body !== undefined) b1Buf = Buffer.from(JSON.stringify(body), 'utf8');
      }
      res = await binRpc(binPort, tokenBuf || Buffer.from(token, 'utf8'), op, metaBuf, b1Buf, { timeoutMs, signal, reqId: rid, idempotent: retrySafe });
      if (res.status === 400 && /unknown binary op/i.test(String(res.data?.message || res.data?.error || ''))) {
        binRpcFallback.add(binKey);
        res = await httpJson(info.port, cmd, {
          method: body !== undefined ? 'POST' : method,
          headers: { 'X-Bridge-Token': token, ...(rid ? { 'X-UnityLab-Request': rid } : {}), ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}) },
          body: body !== undefined ? JSON.stringify(body) : undefined,
          timeoutMs,
          signal,
          reqId: rid,
          idempotent: retrySafe,
        });
      }
    } else {
      res = await httpJson(info.port, cmd, {
        method: body !== undefined ? 'POST' : method,
        headers: { 'X-Bridge-Token': token, ...(rid ? { 'X-UnityLab-Request': rid } : {}), ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}) },
        body: body !== undefined ? JSON.stringify(body) : undefined,
        timeoutMs,
        signal,
        reqId: rid,
        idempotent: retrySafe,
      });
    }
  } catch (e) {
    if (binPort > 0) dropBinPool(binPort);
    bridgeInfoCache.delete(project);
    aliveBridgePids.delete(project);
    throw e;
  }
  const data = res.data;
  if (res.status < 200 || res.status >= 300) {
    if (res.status === 401 || res.status === 403) bridgeInfoCache.delete(project);
    const err = new Error(data.error || data.message || `HTTP ${res.status}`);
    if (res.status === 423 || data.code === 'paused' || data.paused === true) {
      err.paused = true;
      err.noRetry = true;
      err.code = 'paused';
    } else if (res.status === 403 && (data.code === 'license_invalid' || /UnityLab license/i.test(err.message))) {
      err.licenseError = true;
      err.noRetry = true;
      err.code = 'license_invalid';
    } else if (res.status === 503) {
      bridgeInfoCache.delete(project);
      aliveBridgePids.delete(project);
      err.reloading = true;
    }
    throw err;
  }
  if (info.processId) aliveBridgePids.set(project, info.processId);
  if (cmd === 'status' && data?.projectPath && realNorm(data.projectPath).toLowerCase() === realNorm(project).toLowerCase()) {
    data.projectPath = norm(project).replace(/\\/g, '/');
  }
  if (cmd === 'status' && data?.codeVersion) recordBridgeMode(project, isLegacyStatus(data) ? 'legacy' : 'modern', dir, info, data.caps);
  else if (cmd === 'wait' && data?.ok === true) recordBridgeMode(project, 'modern', dir, info, data.status?.caps || data.lastStatus?.caps || null);
  else if (cmd === 'peek' && data?.ok === true) recordBridgeMode(project, 'modern', dir, info, data.lastStatus?.caps || null);
  else if ((cmd === 'wait' || cmd === 'peek') && data?.ok === false) recordBridgeMode(project, 'legacy', dir, info);
  return data;
}

export const status = (project, timeoutMs = 3000) =>
  call(project, 'status', { timeoutMs }).then(
    (s) => (s?.codeVersion ? s : null),
    (e) => { debugSwallow('bridge-rpc.status', e); return null; },
  );

export async function peekUnity(project, timeoutMs = 1500) {
  if (isLikelyLegacyBridge(project)) {
    try {
      const s = await callOnce(project, 'status', { timeoutMs: Math.min(timeoutMs, 1000) });
      if (s?.codeVersion) {
        return {
          portState: 'answering', mainThreadLagMs: 0, stalledMs: 0, pendingCommands: s.pendingCommands ?? 0,
          currentCommand: null, processId: s.processId, domain: s.domain, lastStatus: s, legacyBridge: true,
        };
      }
      return { portState: 'busy', mainThreadLagMs: -1, stalledMs: -1, pendingCommands: -1, currentCommand: null, lastStatus: null, legacyBridge: true };
    } catch (e) {
      if (e?.paused || e?.licenseError || e?.noRetry) throw e;
      const msg = String(e?.cause?.message || e?.message || '');
      if (isNetDisconnect(e)) {
        return { portState: 'refused', mainThreadLagMs: -1, stalledMs: -1, pendingCommands: 0, currentCommand: null, lastStatus: null, legacyBridge: true };
      }
      if (e?.name === 'TimeoutError' || /timed out|timeout|hết thời gian chờ|Editor đang bận|status chưa sẵn/i.test(msg)) {
        return { portState: 'busy', mainThreadLagMs: -1, stalledMs: -1, pendingCommands: -1, currentCommand: null, lastStatus: null, legacyBridge: true };
      }
      return { portState: 'error', error: msg, mainThreadLagMs: -1, stalledMs: -1, pendingCommands: 0, currentCommand: null, lastStatus: null, legacyBridge: true };
    }
  }
  const caps = getBridgeCaps(project);
  try {
    const p = await callOnce(project, 'peek', { timeoutMs });
    if (p?.ok) {
      const lag = p.stalledMs ?? p.mainThreadLagMs ?? -1;
      return {
        portState: 'answering', mainThreadLagMs: lag, stalledMs: lag, pendingCommands: p.pendingCommands ?? 0,
        currentCommand: p.currentCommand || null, processId: p.processId, domain: p.domain,
        isPlaying: !!p.isPlaying, isUpdating: !!p.isUpdating,
        importActivityAgoMs: typeof p.importActivityAgoMs === 'number' ? p.importActivityAgoMs : -1,
        keptPlayLeaseMs: p.keptPlayLeaseMs ?? 0,
        lastStatus: p.lastStatus || null,
      };
    }
    recordBridgeMode(project, 'legacy');
    return { portState: 'answering', mainThreadLagMs: 0, stalledMs: 0, pendingCommands: 0, currentCommand: null, lastStatus: null, legacyBridge: true };
  } catch (e) {
    if (e?.paused || e?.licenseError || e?.noRetry) throw e;
    const msg = String(e?.cause?.message || e?.message || '');
    if (/unknown command 'peek'|không có lệnh 'peek'/i.test(msg)) {
      recordBridgeMode(project, 'legacy');
      return { portState: 'answering', mainThreadLagMs: 0, stalledMs: 0, pendingCommands: 0, currentCommand: null, lastStatus: null, legacyBridge: true };
    }
    if (isNetDisconnect(e)) return { portState: 'refused', mainThreadLagMs: -1, stalledMs: -1, pendingCommands: 0, currentCommand: null, lastStatus: null };
    if (e?.name === 'TimeoutError' || /timed out|timeout|hết thời gian chờ|Editor đang bận/i.test(msg)) {
      if (caps.mode !== 'modern') return { portState: 'busy', mainThreadLagMs: -1, stalledMs: -1, pendingCommands: -1, currentCommand: null, lastStatus: null, legacyBridge: true };
      return { portState: 'http-timeout', mainThreadLagMs: timeoutMs, stalledMs: timeoutMs, pendingCommands: -1, currentCommand: null, lastStatus: null };
    }
    return { portState: 'error', error: msg, mainThreadLagMs: -1, stalledMs: -1, pendingCommands: 0, currentCommand: null, lastStatus: null };
  }
}

export async function collectUnityDiag(project, { status: st = null, phase = 'wait', waitedMs = 0, peek = null, procs = undefined, dialogs: preDialogs = undefined } = {}) {
  const pk = peek || (st && isLegacyStatus(st)
    ? { portState: 'answering', mainThreadLagMs: 0, stalledMs: 0, pendingCommands: st.pendingCommands ?? 0, currentCommand: null, processId: st.processId, domain: st.domain, lastStatus: st, legacyBridge: true }
    : await peekUnity(project, 1200));
  const last = st || pk.lastStatus || null;
  let unityAlive;
  let pids = [];
  let procList = procs;
  if (procs !== undefined) {
    unityAlive = procs.length > 0;
    pids = procs.map((p) => p.pid);
  } else if (pk.portState === 'answering' && (last?.processId || pk.processId)) {
    unityAlive = true;
    pids = [last?.processId || pk.processId];
  } else {
    procList = unityProcesses(project);
    unityAlive = procList.length > 0;
    pids = procList.map((p) => p.pid);
  }
  let dialogs = Array.isArray(preDialogs) ? preDialogs : [];
  let progressDialogs = [];
  if (preDialogs === undefined && pids.length && last?.batchMode !== true && !(procList && procList.some((p) => /\s-batchmode\b/i.test(p.cmd)))) {
    try {
      const allDs = await listDialogs(pids, { includeProgress: true });
      dialogs = allDs.filter((d) => !isProgressDialog(d)).map(dialogText);
      progressDialogs = allDs.filter((d) => isProgressDialog(d)).map(dialogText);
    } catch (e) { debugSwallow('bridge-rpc.collectUnityDiag.dialogs', e); }
  }
  const batchHint = typeof last?.batchMode === 'boolean' ? last.batchMode : null;
  const logTail = unityLogTail(project, batchHint, 5, procList);
  const stats = recentFullStats(project);
  return {
    phase,
    waitedMs,
    portState: pk.portState,
    unityAlive,
    processId: last?.processId ?? pk.processId,
    mainThreadLagMs: pk.mainThreadLagMs >= 0 ? pk.mainThreadLagMs : undefined,
    currentCommand: pk.currentCommand || undefined,
    pendingCommands: pk.pendingCommands >= 0 ? pk.pendingCommands : last?.pendingCommands,
    isPlaying: last?.isPlaying,
    willChangePlaymode: last?.willChangePlaymode || undefined,
    isCompiling: last?.isCompiling,
    compileDeferred: last?.compileDeferred || undefined,
    isUpdating: !!(last?.isUpdating || pk.isUpdating),
    isFocused: last?.isFocused,
    batchMode: last?.batchMode,
    autoRefreshHeld: last?.autoRefreshHeld || undefined,
    domain: last?.domain ?? pk.domain,
    compileStarted: last?.compileStarted,
    assembliesCompiled: last?.assembliesCompiled,
    compileFinished: last?.compileFinished,
    compileRequested: last?.compileRequested,
    recentFullMs: stats.fullMs || undefined,
    recentReloadMs: stats.reloadMs || undefined,
    dialogs: dialogs.length ? dialogs : undefined,
    progressDialogs: progressDialogs.length ? progressDialogs : undefined,
    logTail: logTail.length ? logTail : undefined,
  };
}

export async function explainBlocked(project, message) {
  const procs = unityProcesses(project);
  if (procs.length === 0) return `${message} · Unity is not running for this project (start headless Unity with unity_up / CLI: up)`;
  let ds = [];
  try { ds = await listDialogs(procs.map((p) => p.pid)); } catch (e) { debugSwallow('bridge-rpc.explainBlocked.dialogs', e); }
  if (ds.length) {
    const diag = await collectUnityDiag(project, { phase: 'command', procs });
    return withLogTail(`${message} · Unity is showing a dialog ${ds.map(dialogText).join(' · ')}: ask the user, or press a button with unity_dialog {action: "press", button} (CLI: dialog --press <button>)`, diag);
  }
  const pk = await peekUnity(project, 1000);
  if (pk.mainThreadLagMs >= 2000 || pk.portState === 'refused') {
    const diag = await collectUnityDiag(project, { status: pk.lastStatus, phase: 'command', waitedMs: Math.max(0, pk.mainThreadLagMs), peek: pk, procs });
    return withLogTail(`${message} · ${formatStallReason(diag)}`, diag);
  }
  return message;
}

export async function callOnceWatched(project, cmd, opts = {}) {
  const probeCmd = cmd === 'status' || cmd === 'peek' || cmd === 'alive' || cmd === 'wait' || cmd === 'note' || cmd === 'playlease';
  if (probeCmd || (opts.timeoutMs ?? 5000) <= stallMs()) return callOnce(project, cmd, opts);
  const ac = new AbortController();
  let done = false;
  let timer = null;
  let wake = null;
  const sleepAbort = (ms) => new Promise((r) => { wake = r; timer = setTimeout(r, ms); });
  const t0 = Date.now();
  let closedSince = 0;
  let announcedUnityBusy = false;
  const wantNoWait = isNoWait();
  (async () => {
    await sleepAbort(wantNoWait ? 650 : Math.min(2000, Math.max(200, Math.floor(stallMs() * 0.45))));
    while (!done) {
      if (isLikelyLegacyBridge(project)) {
        await sleepAbort(Math.min(3000, Math.max(500, stallMs())));
        if (done) break;
        const waitedMs = Date.now() - t0;
        const procs = unityProcesses(project);
        if (!done && procs.length === 0) {
          const pk = { portState: 'refused', mainThreadLagMs: -1, stalledMs: -1, pendingCommands: -1, currentCommand: null, lastStatus: null, legacyBridge: true };
          const diag = await collectUnityDiag(project, { phase: cmd, waitedMs, peek: pk, procs });
          ac.abort(Object.assign(new Error(withLogTail(formatStallReason(diag), diag)), { stalled: true, diag }));
          break;
        }
        if (!done && waitedMs >= Math.min(6000, stallMs()) && !procs.some((p) => /\s-batchmode\b/i.test(p.cmd))) {
          const ds = await listDialogs(procs.map((p) => p.pid));
          if (!done && ds.length > 0) {
            const pk = { portState: 'busy', mainThreadLagMs: -1, stalledMs: -1, pendingCommands: -1, currentCommand: null, lastStatus: null, legacyBridge: true };
            const diag = await collectUnityDiag(project, { phase: cmd, waitedMs, peek: pk, procs });
            ac.abort(Object.assign(new Error(withLogTail(formatStallReason(diag), diag)), { stalled: true, diag }));
            break;
          }
        }
        continue;
      }
      const pk = await peekUnity(project, 1000);
      if (done) break;
      if (!announcedUnityBusy) {
        const ownCmd = ownBridgeCommand(cmd, opts.body);
        if (!done && pk.currentCommand && ownCmd && pk.currentCommand === ownCmd) {
          announcedUnityBusy = true;
        } else {
          const b = await unityBusyProbe(project, pk).catch((e) => { debugSwallow('bridge-rpc.callOnceWatched.busy', e); return null; });
          if (!done && b?.busy && b.kind === 'command' && b.peek?.currentCommand === ownCmd) {
            announcedUnityBusy = true;
          } else if (!done && b?.busy) {
            if (wantNoWait) {
              ac.abort(Object.assign(new Error(`Unity Editor is busy (--no-wait): ${b.summary}`), { busy: true }));
              break;
            }
            announcedUnityBusy = true;
            emitSharedNotice(`  waiting on Unity Editor: ${b.summary}`);
          }
        }
      }
      const now = Date.now();
      const waitedMs = now - t0;
      if (pk.portState === 'refused') {
        if (!closedSince) closedSince = now;
        if (now - closedSince >= Math.min(2500, stallMs())) {
          const procs = unityProcesses(project);
          if (!done && (procs.length === 0 || now - closedSince >= reloadStallMs(project))) {
            const diag = await collectUnityDiag(project, { status: pk.lastStatus, phase: cmd, waitedMs, peek: pk, procs });
            ac.abort(Object.assign(new Error(withLogTail(formatStallReason(diag), diag)), { stalled: true, diag }));
            break;
          }
        }
      } else {
        closedSince = 0;
        if (pk.lastStatus?.batchMode !== true && pk.mainThreadLagMs >= Math.min(2500, stallMs()) && waitedMs >= Math.min(5000, stallMs())) {
          const procs = unityProcesses(project);
          const ds = procs.length ? await listDialogs(procs.map((p) => p.pid)) : [];
          if (!done && ds.length > 0) {
            const diag = await collectUnityDiag(project, { status: pk.lastStatus, phase: cmd, waitedMs, peek: pk, procs });
            ac.abort(Object.assign(new Error(withLogTail(formatStallReason(diag), diag)), { stalled: true, diag }));
            break;
          }
        }
        const cmdLagLimit = (pk.isUpdating || (pk.importActivityAgoMs >= 0 && pk.importActivityAgoMs < 15000))
          ? Math.max(lagLimitFor(pk.currentCommand), compileStallMs(project))
          : lagLimitFor(pk.currentCommand);
        if (pk.mainThreadLagMs >= cmdLagLimit && waitedMs >= Math.min(2000, Math.floor(stallMs() * 0.5)) && !LONG_SYNC_CMDS.has(pk.currentCommand)) {
          const diag = await collectUnityDiag(project, { status: pk.lastStatus, phase: cmd, waitedMs, peek: pk });
          ac.abort(Object.assign(new Error(withLogTail(formatStallReason(diag), diag)), { stalled: true, diag }));
          break;
        }
      }
      await sleepAbort(Math.min(1200, Math.max(200, Math.floor(stallMs() * 0.3))));
    }
  })().catch((e) => debugSwallow('bridge-rpc.callOnceWatched.watcher', e));
  try {
    return await callOnce(project, cmd, { ...opts, signal: ac.signal });
  } finally {
    done = true;
    if (timer) clearTimeout(timer);
    wake?.();
  }
}

export async function workerGuard(project, cmd, body) {
  if (!['set', 'edit', 'cmd', 'settings', 'editor'].includes(cmd) || !body || typeof body !== 'object') return;
  const w = workerInfo(project);
  if (!w) return;
  let what = null;
  if (cmd === 'cmd') {
    if (['import', 'bind', 'tmp'].includes(body.cmd)) what = `cmd ${body.cmd}`;
  } else if (cmd === 'settings') {
    const writesSettings = ['addTag', 'removeTag', 'setLayer', 'addSortingLayer', 'collision', 'buildScenes', 'render', 'quality', 'graphics', 'time', 'player'].some((k) => body[k] !== undefined);
    if (writesSettings) what = 'settings (write)';
  } else if (cmd === 'editor') {
    if (String(body.action || '').toLowerCase() === 'saveall') what = 'editor saveAll';
  } else if (cmd === 'edit' && body.buildSettings) {
    what = 'edit (buildSettings)';
  } else if (body.save !== false) {
    const DISK_OPS = new Set(['createAsset', 'savePrefab', 'applyOverrides', 'setImport', 'moveAsset', 'renameAsset', 'copyAsset', 'deleteAsset', 'editAnimator', 'editClip', 'sliceSprite', 'editSpriteAtlas', 'createPrefabVariant', 'editTilemap']);
    const touchesAsset = body.asset || (cmd === 'edit' && (body.newScene || body.prefab || (body.ops || []).some((o) => o && (DISK_OPS.has(o.op) || o.asset))));
    if (touchesAsset || !(await status(project, 3000))?.isPlaying) what = cmd;
  }
  if (what) throw new Error(`${project} is a worker of ${w.source}: its Assets are the game's own files, so "${what}" would write into the game. ` +
    `Make the change in the main project (--game / project: ${w.source}); in a worker, change only in memory (save: false) or live objects during Play`);
}

export async function callInner(project, cmd, opts, ls) {
  if (!PROBE_CMDS.has(cmd) && !opts.requestId) opts = { ...opts, requestId: newRequestId() };
  const hooks = getBridgeHooks();
  if (ls && hooks.beforeCall) await hooks.beforeCall(ls, cmd, opts);
  if (opts.body !== undefined) await workerGuard(project, cmd, opts.body);
  const probeCmd = cmd === 'status' || cmd === 'peek' || cmd === 'alive' || cmd === 'wait' || cmd === 'note' || cmd === 'playlease';
  if (isNoWait() && !probeCmd && !isLikelyLegacyBridge(project)) {
    const b = await unityBusyProbe(project).catch((e) => { debugSwallow('bridge-rpc.callInner.noWait', e); return null; });
    if (b?.busy && (b.kind !== 'command' || (b.peek?.mainThreadLagMs ?? 0) >= 600)) {
      throw Object.assign(new Error(`Unity Editor is busy (--no-wait): ${b.summary}`), { busy: true });
    }
  }
  if (hooks.settleFirst) await hooks.settleFirst(project, cmd, opts);
  try {
    return await callOnceWatched(project, cmd, opts);
  } catch (e) {
    if (e?.stalled || e?.busy || e?.paused || e?.licenseError || e?.noRetry) throw e;
    const isReloadDisconnect = isNetDisconnect;
    const refused = isReloadDisconnect(e);
    if (!refused && !probeCmd && (e?.name === 'TimeoutError' || /hết thời gian chờ|Editor đang bận|timed out|timeout|the Editor is busy/i.test(e?.message || ''))) {
      throw new Error(await explainBlocked(project, e.message));
    }
    if (!refused || probeCmd || opts.retry === false) throw e;
    if (isNoWait()) {
      const b = await unityBusyProbe(project).catch((e2) => { debugSwallow('bridge-rpc.callInner.noWaitRefused', e2); return null; });
      throw Object.assign(new Error(`Unity Editor is busy (--no-wait): ${b?.summary || 'bridge port refused (reloading domain or starting up)'}`), { busy: true });
    }
    const t0 = Date.now();
    let lastProcCheck = 0;
    let announcedRefused = false;
    const limit = isLikelyLegacyBridge(project) ? Math.max(60000, reloadStallMs(project)) : reloadStallMs(project);
    while (Date.now() - t0 < limit) {
      await sleep(Date.now() - t0 < 3000 ? 25 : 80);
      const s = await callOnce(project, 'status', { timeoutMs: 2500 }).catch((e2) => { debugSwallow('bridge-rpc.callInner.poll', e2); return null; });
      if (s?.codeVersion) {
        try { return await callOnceWatched(project, cmd, opts); }
        catch (e2) {
          if (isReloadDisconnect(e2)) continue;
          throw e2;
        }
      }
      if (!announcedRefused && Date.now() - t0 >= 1800) {
        announcedRefused = true;
        const b = await unityBusyProbe(project).catch((e2) => { debugSwallow('bridge-rpc.callInner.announce', e2); return null; });
        if (b?.busy) emitSharedNotice(`  waiting on Unity Editor: ${b.summary}`);
      }
      if (Date.now() - t0 >= 2000 && Date.now() - lastProcCheck >= 3000) {
        lastProcCheck = Date.now();
        if (!unityRunning(project)) throw new Error(`Unity is not running for ${project} (connection refused; start headless Unity with unity_up / CLI: up)`);
      }
    }
    const diag = await collectUnityDiag(project, {
      phase: cmd, waitedMs: Date.now() - t0,
      peek: { portState: 'refused', mainThreadLagMs: -1, stalledMs: -1, pendingCommands: 0, currentCommand: null, lastStatus: null },
    });
    throw Object.assign(new Error(withLogTail(`${e.message} · ${formatStallReason(diag)}`, diag)), { stalled: true, diag });
  }
}

export async function call(project, cmd, opts = {}) {
  ensureDataDirOwner(project);
  const hooks = getBridgeHooks();
  const ls = !opts.internal && hooks.storeFor ? hooks.storeFor(project) : null;
  if (!ls && !opts.internal && hooks.withSharedTurn && hooks.callNeedsExclusiveTurn?.(cmd, opts)) {
    const turnCmd = cmd === 'cmd' && opts.body?.cmd ? `cmd:${opts.body.cmd}` : cmd;
    return hooks.withSharedTurn(
      { dataDirFn: dataDir, project, cmd: turnCmd, onReclaimPlay: () => reclaimStopPlay(project) },
      async () => {
        if (cmd === 'cmd' && opts.body?.cmd === 'play' && hooks.markSharedTurnEnteredPlay) {
          hooks.markSharedTurnEnteredPlay(dataDir, project);
        }
        return callInner(project, cmd, opts, null);
      }
    );
  }
  return callInner(project, cmd, opts, ls);
}

export function createWaitTracker(project, t0, initialStatus = null, initialPhase = 'wait') {
  const sig = (s) => s ? `${s.processId}:${s.domain}:${s.compileRequested ?? ''}:${s.compileStarted}:${s.assembliesCompiled ?? ''}:${s.compileFinished}:${s.hasCompileErrors ? 1 : 0}` : null;
  let lastStatus = initialStatus;
  let lastSig = sig(initialStatus);
  let progressAt = Date.now();
  let refusedSince = 0;
  let lastProcCheck = 0;
  let lastDialogCheck = 0;
  let capturedDiag = null;
  let lastLogStat = unityLogStat(project, typeof initialStatus?.batchMode === 'boolean' ? initialStatus.batchMode : null);
  let lastLogProgressAt = 0;
  let lastLogWorkAt = 0;
  let lastLogWorkCheckAt = 0;

  return {
    get diag() { return capturedDiag; },
    get lastStatus() { return lastStatus; },
    async finishDiag(s, phase = initialPhase) {
      const waitedMs = Date.now() - t0;
      if (waitedMs < diagMs()) return capturedDiag;
      capturedDiag = await collectUnityDiag(project, { status: s || lastStatus, phase, waitedMs });
      return capturedDiag;
    },
    async check(s, phase = initialPhase, peekHint = null) {
      const now = Date.now();
      const waitedMs = now - t0;
      const limit = stallMs();
      if (s && s.codeVersion) {
        if (refusedSince) { refusedSince = 0; progressAt = now; }
        const cur = sig(s);
        if (lastSig !== null && cur !== lastSig) progressAt = now;
        lastSig = cur;
        lastStatus = s;
        if (!capturedDiag && waitedMs >= diagMs()) {
          capturedDiag = await collectUnityDiag(project, { status: s, phase, waitedMs });
        }
        const idleWait = now - progressAt;
        if (s.isPlaying && !s.isUpdating && s.isCompiling && s.compileDeferred === undefined &&
            !(initialStatus && s.compileStarted > initialStatus.compileStarted) && idleWait >= Math.min(2000, limit)) {
          return { legacyPlayDeferred: true, status: { ...s, isCompiling: false, compileDeferred: true } };
        }
        if (isLegacyBridge(project, s)) return null;
        const activeCompile = (s.isCompiling && !s.compileDeferred) || s.isUpdating;
        const effLimit = activeCompile ? compileStallMs(project) : limit;
        if (idleWait >= effLimit) {
          const diag = await collectUnityDiag(project, { status: s, phase, waitedMs });
          capturedDiag = diag;
          return { stalled: true, diag, stallReason: formatStallReason(diag) };
        }
        return null;
      }
      if (isLikelyLegacyBridge(project, lastStatus) || peekHint?.legacyBridge) {
        const portState = peekHint?.portState || 'busy';
        const legacyPk = peekHint || { portState, mainThreadLagMs: -1, stalledMs: -1, pendingCommands: -1, currentCommand: null, lastStatus, legacyBridge: true };
        if (portState === 'refused') {
          if (!refusedSince) { refusedSince = now; progressAt = now; }
          const closedMs = now - refusedSince;
          if (closedMs >= Math.min(2200, limit) && now - lastProcCheck >= 2500) {
            lastProcCheck = now;
            const procs = unityProcesses(project);
            if (procs.length === 0) {
              const diag = await collectUnityDiag(project, { status: lastStatus, phase, waitedMs, peek: legacyPk, procs });
              capturedDiag = diag;
              return { stalled: true, diag, stallReason: formatStallReason(diag) };
            }
            if (closedMs >= Math.min(6000, limit) && lastStatus?.batchMode !== true && !procs.some((p) => /\s-batchmode\b/i.test(p.cmd))) {
              const ds = await listDialogs(procs.map((p) => p.pid));
              if (ds.length > 0) {
                const diag = await collectUnityDiag(project, { status: lastStatus, phase, waitedMs, peek: legacyPk, procs, dialogs: ds.map(dialogText) });
                capturedDiag = diag;
                return { stalled: true, diag, stallReason: formatStallReason(diag) };
              }
            }
          }
          return null;
        }
        if (refusedSince) { refusedSince = 0; progressAt = now; }
        const quietMs = now - progressAt;
        if (quietMs >= Math.min(2500, limit) && now - lastDialogCheck >= 2500) {
          lastDialogCheck = now;
          const procs = unityProcesses(project);
          if (procs.length === 0) {
            const diag = await collectUnityDiag(project, { status: lastStatus, phase, waitedMs, peek: { ...legacyPk, portState: 'refused' }, procs });
            capturedDiag = diag;
            return { stalled: true, diag, stallReason: formatStallReason(diag) };
          }
          if (quietMs >= Math.min(6000, limit) && lastStatus?.batchMode !== true && !procs.some((p) => /\s-batchmode\b/i.test(p.cmd))) {
            const ds = await listDialogs(procs.map((p) => p.pid));
            if (ds.length > 0) {
              const diag = await collectUnityDiag(project, { status: lastStatus, phase, waitedMs, peek: legacyPk, procs, dialogs: ds.map(dialogText) });
              capturedDiag = diag;
              return { stalled: true, diag, stallReason: formatStallReason(diag) };
            }
          }
        }
        return null;
      }
      const pk = peekHint || await peekUnity(project, 1200);
      if (pk.lastStatus) {
        const cur = sig(pk.lastStatus);
        if (lastSig !== null && cur !== lastSig) progressAt = now;
        lastSig = cur;
        lastStatus = pk.lastStatus;
      }
      if (!capturedDiag && waitedMs >= diagMs()) {
        capturedDiag = await collectUnityDiag(project, { status: lastStatus, phase, waitedMs, peek: pk });
      }
      if (pk.portState === 'refused') {
        if (!refusedSince) { refusedSince = now; progressAt = now; }
        const closedMs = now - refusedSince;
        if (closedMs >= Math.min(2200, limit) && now - lastProcCheck >= 2500) {
          lastProcCheck = now;
          const procs = unityProcesses(project);
          if (procs.length === 0) {
            const diag = await collectUnityDiag(project, { status: lastStatus, phase, waitedMs, peek: pk, procs });
            capturedDiag = diag;
            return { stalled: true, diag, stallReason: formatStallReason(diag) };
          }
        }
        if (closedMs >= reloadStallMs(project)) {
          const diag = await collectUnityDiag(project, { status: lastStatus, phase, waitedMs, peek: pk });
          capturedDiag = diag;
          return { stalled: true, diag, stallReason: formatStallReason(diag) };
        }
        return null;
      }
      if (refusedSince) { refusedSince = 0; progressAt = now; }
      const lag = Math.max(pk.mainThreadLagMs, now - progressAt);
      if (lag >= Math.min(6000, limit) && lastStatus?.batchMode !== true && now - lastDialogCheck >= 2500) {
        lastDialogCheck = now;
        const procs = unityProcesses(project);
        const ds = procs.length ? await listDialogs(procs.map((p) => p.pid)) : [];
        if (ds.length > 0) {
          const diag = await collectUnityDiag(project, { status: lastStatus, phase, waitedMs, peek: pk, procs, dialogs: ds.map(dialogText) });
          capturedDiag = diag;
          return { stalled: true, diag, stallReason: formatStallReason(diag) };
        }
      }
      const batchHint = typeof lastStatus?.batchMode === 'boolean' ? lastStatus.batchMode : null;
      const curLogStat = unityLogStat(project, batchHint);
      let logAdvancing = false;
      if (curLogStat) {
        if (lastLogStat && curLogStat.file === lastLogStat.file &&
            (curLogStat.size !== lastLogStat.size || curLogStat.mtimeMs > lastLogStat.mtimeMs)) {
          logAdvancing = true;
          lastLogProgressAt = now;
          progressAt = now;
        }
        lastLogStat = curLogStat;
      }
      const recentLogFile = !!(curLogStat && (now - curLogStat.mtimeMs) < 10000);
      if ((logAdvancing || recentLogFile) && now - lastLogWorkCheckAt >= 1500) {
        lastLogWorkCheckAt = now;
        const tail = unityLogTail(project, batchHint, 6);
        if (isActiveWorkLog(tail)) {
          lastLogWorkAt = now;
          if (logAdvancing) progressAt = now;
        }
      }
      const recentImportHook = typeof pk.importActivityAgoMs === 'number' && pk.importActivityAgoMs >= 0 && pk.importActivityAgoMs < 15000;
      if (recentImportHook && pk.importActivityAgoMs < 4000) progressAt = now;
      const activeImportProgressing = !!(recentImportHook || logAdvancing || (now - lastLogProgressAt < 10000 && (now - lastLogWorkAt) < 20000));
      const activeImport = !!(pk.isUpdating || activeImportProgressing || (recentLogFile && (now - lastLogWorkAt) < 15000));
      const activeWork = (lastStatus?.isCompiling && !lastStatus?.compileDeferred) || lastStatus?.isUpdating || activeImport;
      const cmdLimit = lagLimitFor(pk.currentCommand);
      const progLimit = Math.max(activeWork ? compileStallMs(project) : limit, cmdLimit);
      const lagLimit = activeWork ? progLimit : cmdLimit;
      // Nếu Unity đang chủ động import asset (log tăng đều / AssetPostprocessor đang chạy) thì không abort vì mainThreadLagMs tích lũy; chỉ stall nếu ngừng tiến triển quá progLimit
      const suppressLagAbort = !callerEnv('UNITYLAB_STALL_MS') && (
        activeImportProgressing || (recentLogFile && waitedMs < Math.min(3500, limit))
      );
      if ((!suppressLagAbort && pk.mainThreadLagMs >= lagLimit) || now - progressAt >= progLimit) {
        const diag = await collectUnityDiag(project, { status: lastStatus, phase, waitedMs, peek: pk });
        capturedDiag = diag;
        return { stalled: true, diag, stallReason: formatStallReason(diag) };
      }
      return null;
    },
  };
}

export async function legacyWaitBridge(project, body, sliceMs) {
  const delay = sliceMs ?? ((body?.minPumps ?? 1) > 0 ? 80 : 0);
  if (delay > 0) await sleep(delay);
  try {
    const s = await callOnce(project, 'status', { timeoutMs: statusWaitMs() });
    if (s?.codeVersion) return { ok: true, ready: true, status: s, legacy: true };
    return { ok: true, timeout: true, legacy: true };
  } catch (e) {
    if (e?.paused || e?.licenseError || e?.noRetry) throw e;
    const msg = String(e?.cause?.message || e?.message || '');
    if (isNetDisconnect(e) || /fetch failed/i.test(msg)) {
      return { ok: false, refused: true, legacy: true };
    }
    return { ok: true, timeout: true, legacy: true };
  }
}

export async function waitBridge(project, body, sliceMs) {
  const caps = getBridgeCaps(project);
  if (caps.mode === 'legacy' || (caps.mode === 'unknown' && caps.prevMode === 'legacy')) {
    return legacyWaitBridge(project, body, sliceMs);
  }
  const timeoutMs = sliceMs ?? Math.min(1000, Math.max(250, Math.floor(stallMs() * 0.35)));
  try {
    const r = await callOnce(project, 'wait', { body: { ...body, timeoutMs }, timeoutMs: timeoutMs + 1500 });
    if (r?.ok) return r;
    recordBridgeMode(project, 'legacy');
    return legacyWaitBridge(project, body, sliceMs);
  } catch (e) {
    if (e?.paused || e?.licenseError || e?.noRetry) throw e;
    const msg = String(e?.cause?.message || e?.message || '');
    if (/unknown command 'wait'|không có lệnh 'wait'/i.test(msg)) {
      recordBridgeMode(project, 'legacy');
      return legacyWaitBridge(project, body, sliceMs);
    }
    if (isNetDisconnect(e) || /fetch failed/i.test(msg)) {
      return { ok: false, refused: true };
    }
    if (e?.name === 'TimeoutError' || /timed out|timeout|hết thời gian chờ|Editor đang bận/i.test(msg)) {
      if (caps.mode !== 'modern') return { ok: true, timeout: true, legacy: true };
      return { ok: false, httpTimeout: true, timeoutMs };
    }
    debugSwallow('bridge-rpc.waitBridge', e);
  }
  return { ok: false };
}

export function peekFromWait(w) {
  if (w?.refused) return { portState: 'refused', mainThreadLagMs: -1, stalledMs: -1, pendingCommands: 0, currentCommand: null, lastStatus: null, ...(w.legacy ? { legacyBridge: true } : {}) };
  if (w?.legacy && w?.timeout) return { portState: 'busy', mainThreadLagMs: -1, stalledMs: -1, pendingCommands: -1, currentCommand: null, lastStatus: null, legacyBridge: true };
  if (w?.httpTimeout) return { portState: 'http-timeout', mainThreadLagMs: w.timeoutMs || 1500, stalledMs: w.timeoutMs || 1500, pendingCommands: -1, currentCommand: null, lastStatus: null };
  if (w?.timeout && typeof w.mainThreadLagMs === 'number') {
    return {
      portState: 'answering', mainThreadLagMs: w.mainThreadLagMs, stalledMs: w.stalledMs ?? w.mainThreadLagMs,
      pendingCommands: w.pendingCommands ?? 0, currentCommand: w.currentCommand || null,
      processId: w.processId, domain: w.domain,
      isUpdating: !!w.isUpdating,
      importActivityAgoMs: typeof w.importActivityAgoMs === 'number' ? w.importActivityAgoMs : -1,
      lastStatus: w.lastStatus || null,
    };
  }
  return null;
}

export async function waitEditorIdle(project, { t0 = Date.now(), phase = 'wait-idle', maxMs } = {}) {
  const ceilMs = maxMs ?? Math.max(120000, compileStallMs(project) + reloadStallMs(project));
  const conn0 = readBridgeConnection(project);
  if (Number(conn0.info?.binPort) > 0 && hasCap(project, 'rpc1') && isBridgePidAlive(project)) {
    const sBin = await callOnce(project, 'status', { body: { freshIdle: true }, timeoutMs: Math.min(2000, stallMs()) })
      .catch((e) => { if (e?.paused || e?.licenseError || e?.noRetry) throw e; debugSwallow('bridge-rpc.waitEditorIdle.bin', e); return null; });
    if (sBin?.codeVersion && !sBin.paused && !sBin.isCompiling && !sBin.isUpdating) {
      if (Date.now() - t0 >= diagMs()) {
        const diag = await collectUnityDiag(project, { status: sBin, phase, waitedMs: Date.now() - t0 });
        return { ok: true, status: sBin, diag };
      }
      return { ok: true, status: sBin, diag: null };
    }
  }
  const wFast = await waitBridge(project, { wantIdle: true, minPumps: 0 });
  const sFast = wFast.ready && wFast.status?.codeVersion ? wFast.status : null;
  if (sFast && !sFast.isCompiling && !sFast.isUpdating) {
    if (Date.now() - t0 >= diagMs()) {
      const diag = await collectUnityDiag(project, { status: sFast, phase, waitedMs: Date.now() - t0 });
      return { ok: true, status: sFast, diag };
    }
    return { ok: true, status: sFast, diag: null };
  }
  if (isNoWait()) {
    const b = await unityBusyProbe(project).catch((e) => { debugSwallow('bridge-rpc.waitEditorIdle.noWait', e); return null; });
    return { ok: false, stalled: true, noWait: true, stallReason: `Unity Editor is busy (--no-wait): ${b?.summary || 'compiling or importing assets'}`, diag: null, lastStatus: sFast };
  }
  const tracker = createWaitTracker(project, t0, sFast, phase);
  const c0 = await tracker.check(sFast, phase, wFast.ready ? null : peekFromWait(wFast));
  if (c0?.legacyPlayDeferred) return { ok: true, status: c0.status, diag: tracker.diag };
  if (c0?.stalled) return { ok: false, stalled: true, stallReason: c0.stallReason, diag: c0.diag, lastStatus: tracker.lastStatus };
  let refusedStarted = wFast.refused || wFast.reloading ? Date.now() : 0;
  let announcedBusy = false;
  while (Date.now() - t0 < ceilMs) {
    const w = await waitBridge(project, { wantIdle: true, minPumps: 1 }, refusedStarted ? 0 : undefined);
    if (w.ready && w.status?.codeVersion && !w.status.isCompiling && !w.status.isUpdating) {
      await tracker.finishDiag(w.status, phase);
      return { ok: true, status: w.status, diag: tracker.diag };
    }
    if (w.reloading) { refusedStarted = Date.now(); await sleep(20); continue; }
    const pkHint = peekFromWait(w);
    if (!announcedBusy && Date.now() - t0 >= 1800 && !isLikelyLegacyBridge(project)) {
      announcedBusy = true;
      const b = await unityBusyProbe(project, pkHint).catch((e) => { debugSwallow('bridge-rpc.waitEditorIdle.announce', e); return null; });
      if (b?.busy) emitSharedNotice(`  waiting on Unity Editor: ${b.summary}`);
    }
    const sCur = w.ready ? w.status : (w.timeout && (w.mainThreadLagMs ?? 0) < 250 ? w.lastStatus : null);
    const c = await tracker.check(sCur, phase, pkHint);
    if (c?.legacyPlayDeferred) {
      await tracker.finishDiag(c.status, phase);
      return { ok: true, status: c.status, diag: tracker.diag };
    }
    if (c?.stalled) return { ok: false, stalled: true, stallReason: c.stallReason, diag: c.diag, lastStatus: tracker.lastStatus };
    if (w.refused) {
      if (!refusedStarted) refusedStarted = Date.now();
      await sleep(Date.now() - refusedStarted < 4000 ? 25 : 60);
    } else {
      refusedStarted = 0;
      if (!w.timeout) await sleep(30);
    }
  }
  const diag = await collectUnityDiag(project, { status: tracker.lastStatus, phase, waitedMs: Date.now() - t0 });
  const stallReason = formatStallReason(diag);
  return { ok: false, stalled: true, stallReason, diag, lastStatus: tracker.lastStatus };
}

export async function waitStatus(project, pred, { timeoutMs = 120000, intervalMs = 100, abortOnDisconnect = false } = {}) {
  const t0 = Date.now();
  let s = null;
  let nullSince = 0;
  let lastBlockerCheck = 0;
  while (Date.now() - t0 < timeoutMs) {
    if (abortOnDisconnect && isClientDisconnected()) {
      return { ok: false, status: s, ms: Date.now() - t0, disconnected: true, error: 'CLI client disconnected' };
    }
    s = await status(project, statusWaitMs());
    if (s && pred(s)) return { ok: true, status: s, ms: Date.now() - t0 };
    const now = Date.now();
    if (s) {
      nullSince = 0;
    } else {
      if (!nullSince) nullSince = now;
      const deadWait = now - nullSince;
      if (deadWait >= Math.min(2500, stallMs()) && now - lastBlockerCheck >= 3000) {
        lastBlockerCheck = now;
        const pk = await peekUnity(project, 1000);
        if (pk.portState === 'refused') {
          const procs = unityProcesses(project);
          if (procs.length === 0) {
            const diag = await collectUnityDiag(project, { status: pk.lastStatus, phase: 'wait-status', waitedMs: now - t0, peek: pk, procs });
            return { ok: false, status: null, ms: now - t0, error: withLogTail(formatStallReason(diag), diag) };
          }
        } else if ((pk.mainThreadLagMs >= Math.min(2500, stallMs()) || pk.portState === 'busy') && pk.lastStatus?.batchMode !== true && deadWait >= Math.min(6000, stallMs())) {
          const procs = unityProcesses(project);
          const ds = procs.length && !procs.some((p) => /\s-batchmode\b/i.test(p.cmd)) ? await listDialogs(procs.map((p) => p.pid)) : [];
          if (ds.length > 0) {
            const diag = await collectUnityDiag(project, { status: pk.lastStatus, phase: 'wait-status', waitedMs: now - t0, peek: pk, procs });
            return { ok: false, status: pk.lastStatus, ms: now - t0, error: withLogTail(formatStallReason(diag), diag) };
          }
        }
      }
    }
    await (abortOnDisconnect ? sleepClientAware(intervalMs) : sleep(intervalMs));
  }
  return { ok: false, status: s, ms: Date.now() - t0 };
}

export async function waitStatusOrBridge(project, waitBody, pred, { timeoutMs = 120000, intervalMs = 100, abortOnDisconnect = false } = {}) {
  if (!hasCap(project, 'wait2')) {
    if (!pred) return { ok: false, status: null, ms: 0 };
    return waitStatus(project, pred, { timeoutMs, intervalMs, abortOnDisconnect });
  }
  const t0 = Date.now();
  let lastSt = null;
  let nullSince = 0;
  let lastBlockerCheck = 0;
  while (Date.now() - t0 < timeoutMs) {
    if (abortOnDisconnect && isClientDisconnected()) {
      return { ok: false, status: lastSt, ms: Date.now() - t0, disconnected: true, error: 'CLI client disconnected' };
    }
    const rem = Math.max(50, timeoutMs - (Date.now() - t0));
    const slice = Math.min(1500, rem);
    const w = await waitBridge(project, waitBody, slice);
    if (w?.legacy) {
      if (!pred) return { ok: false, status: null, ms: Date.now() - t0 };
      return waitStatus(project, pred, { timeoutMs: Math.max(100, timeoutMs - (Date.now() - t0)), intervalMs, abortOnDisconnect });
    }
    if (w?.ready && w.status?.codeVersion) {
      lastSt = w.status;
      nullSince = 0;
      if (!pred || pred(w.status)) return { ok: true, status: w.status, ms: Date.now() - t0 };
      await (abortOnDisconnect ? sleepClientAware(Math.min(30, intervalMs)) : sleep(Math.min(30, intervalMs)));
      continue;
    }
    if (w?.lastStatus?.codeVersion) {
      lastSt = w.lastStatus;
      nullSince = 0;
      if (pred && pred(w.lastStatus)) return { ok: true, status: w.lastStatus, ms: Date.now() - t0 };
    }
    const now = Date.now();
    if (w?.reloading || w?.refused) {
      if (!nullSince) nullSince = now;
      if (w.refused && now - nullSince >= Math.min(2500, stallMs()) && now - lastBlockerCheck >= 3000) {
        lastBlockerCheck = now;
        const procs = unityProcesses(project);
        if (procs.length === 0) {
          const pk = await peekUnity(project, 1000);
          const diag = await collectUnityDiag(project, { status: pk.lastStatus || lastSt, phase: 'wait-status', waitedMs: now - t0, peek: pk, procs });
          return { ok: false, status: null, ms: now - t0, error: withLogTail(formatStallReason(diag), diag) };
        }
      }
      await (abortOnDisconnect ? sleepClientAware(40) : sleep(40));
    } else if (w?.timeout) {
      if ((w.mainThreadLagMs >= Math.min(2500, stallMs())) && lastSt?.batchMode !== true && now - lastBlockerCheck >= 3000) {
        lastBlockerCheck = now;
        const procs = unityProcesses(project);
        const ds = procs.length && !procs.some((p) => /\s-batchmode\b/i.test(p.cmd)) ? await listDialogs(procs.map((p) => p.pid)) : [];
        if (ds.length > 0) {
          const pk = peekFromWait(w) || await peekUnity(project, 1000);
          const diag = await collectUnityDiag(project, { status: lastSt, phase: 'wait-status', waitedMs: now - t0, peek: pk, procs });
          return { ok: false, status: lastSt, ms: now - t0, error: withLogTail(formatStallReason(diag), diag) };
        }
      }
    } else {
      await (abortOnDisconnect ? sleepClientAware(Math.min(50, intervalMs)) : sleep(Math.min(50, intervalMs)));
    }
  }
  return { ok: false, status: lastSt, ms: Date.now() - t0 };
}

export async function waitPlaying(project, { frames = 2, timeoutMs = 120000, held = false } = {}) {
  const t0 = Date.now();
  const w = await waitStatusOrBridge(project, { wantPlayReady: true, wantHeld: !!held }, (s) => s.isPlaying && idle(s) && s.playReady !== false && (!held || s.held), { timeoutMs });
  if (w.ok && held) return { ok: true, ms: Date.now() - t0, frame: w.status.frame, processId: w.status.processId, held: true, gameTime: w.status.gameTime };
  if (!w.ok) return { ok: false, ms: Date.now() - t0, error: w.error || (`not in Play after ${Math.round(timeoutMs / 1000)} s` + (w.status?.hasCompileErrors ? ' (there are compile errors)' : '')) };
  if (w.status.frame === undefined) { await sleep(500); return { ok: true, ms: Date.now() - t0, processId: w.status.processId }; }
  const f0 = w.status.frame;
  const frameWait = w.status.isPaused ? 5000 : Math.max(90000, timeoutMs - (Date.now() - t0));
  const f = await waitStatusOrBridge(project, { minFrame: f0 + frames }, (s) => s.isPlaying && s.frame >= f0 + frames, { timeoutMs: frameWait, intervalMs: 50 });
  if (!f.ok) return { ok: false, ms: Date.now() - t0, error: f.error || `entered Play but frames are not advancing (${f0} -> ${f.status?.frame}; paused?)` };
  return { ok: true, ms: Date.now() - t0, frame: f.status.frame, processId: f.status.processId };
}

const activeSessionSuffix = () => {
  const s = getBridgeHooks().currentSession?.();
  return s ? '-' + s.id : '';
};
const keptPlayFile = (project) => path.join(dataDir(project), `scenario-kept-play${activeSessionSuffix()}.json`);
const playOwnerFile = (project) => path.join(dataDir(project), `play-owner${activeSessionSuffix()}.json`);

function currentPlayOwnerFields(s, kind = 'play', extra = {}) {
  return {
    pid: s?.processId || 0,
    at: Date.now(),
    kind,
    session: fallbackSessionId(),
    explicitSession: fallbackIsExplicitSession(),
    ppid: callerPpid(),
    ...extra,
  };
}

export function clearPlayOwner(project) {
  try { fs.rmSync(playOwnerFile(project), { force: true }); } catch (e) { debugSwallow('bridge-rpc.clearPlayOwner', e); }
}

export function markPlayOwner(project, s, extra = {}) {
  try {
    fs.mkdirSync(dataDir(project), { recursive: true });
    fs.writeFileSync(playOwnerFile(project), JSON.stringify(currentPlayOwnerFields(s, 'play', extra)));
  } catch (e) {
    debugSwallow('bridge-rpc.markPlayOwner', e);
  }
}

export function getPlayOwner(project, s) {
  const m = readJson(playOwnerFile(project), null);
  if (!m) return null;
  if (m.pid && s?.processId && m.pid !== s.processId) { clearPlayOwner(project); return null; }
  return m;
}

export function clearKeptPlay(project) {
  try { fs.rmSync(keptPlayFile(project), { force: true }); } catch (e) { debugSwallow('bridge-rpc.clearKeptPlay', e); }
}

export function markKeptPlay(project, s, idleMs = 0, extra = {}) {
  try {
    fs.mkdirSync(dataDir(project), { recursive: true });
    fs.writeFileSync(
      keptPlayFile(project),
      JSON.stringify(currentPlayOwnerFields(s, 'kept-play', { ...(idleMs > 0 ? { idleMs } : {}), ...extra }))
    );
  } catch (e) {
    debugSwallow('bridge-rpc.markKeptPlay', e);
  }
}

export function getKeptPlay(project, s) {
  const m = readJson(keptPlayFile(project), null);
  if (!m) return null;
  if (m.pid && s?.processId && m.pid !== s.processId) { clearKeptPlay(project); return null; }
  return m;
}

export function hasKeptPlay(project, s) {
  return !!getKeptPlay(project, s);
}

export function getActivePlayOwner(project, s) {
  return getKeptPlay(project, s) || getPlayOwner(project, s);
}

export function isSamePlayOwnerSession(owner) {
  if (!owner || !owner.session) return true;
  if (owner.explicitSession || fallbackIsExplicitSession()) {
    return owner.session === fallbackSessionId();
  }
  const curPpid = callerPpid();
  if (owner.ppid && curPpid && owner.ppid === curPpid) return true;
  if (owner.ppid && !pidAlive(owner.ppid)) return true;
  return owner.session === fallbackSessionId();
}

export function resolveKeepPlayMinutes(keepMinutes) {
  const raw = keepMinutes !== undefined && keepMinutes !== null && keepMinutes !== ''
    ? keepMinutes
    : callerEnv('UNITYLAB_KEEP_PLAY_MINUTES');
  if (raw === undefined || raw === null || raw === '') return 10;
  const n = Number(raw);
  if (!Number.isFinite(n) || n < 0) {
    throw new Error(`keepMinutes must be a non-negative number of minutes (got ${raw})`);
  }
  return n;
}

export async function setKeptPlayLease(project, ttlMs) {
  if (isLikelyLegacyBridge(project)) return false;
  try {
    const r = await call(project, 'playlease', { body: { ttlMs }, timeoutMs: 3000, retry: false });
    return r?.ok === true;
  } catch (e) {
    debugSwallow('bridge-rpc.setKeptPlayLease', e);
    return false;
  }
}

export async function reclaimStopPlay(project) {
  const s = await status(project, 2000).catch((e) => { debugSwallow('bridge-rpc.reclaimStopPlay.status', e); return null; });
  clearKeptPlay(project);
  clearPlayOwner(project);
  if (!s?.isPlaying) return;
  await callOnce(project, 'cmd', { body: { cmd: 'stop' }, timeoutMs: 10000 }).catch((e) => { debugSwallow('bridge-rpc.reclaimStopPlay.stop', e); return null; });
  await waitStatusOrBridge(project, { wantNotPlaying: true }, (st) => !st.isPlaying && idle(st), { timeoutMs: 15000 }).catch((e) => { debugSwallow('bridge-rpc.reclaimStopPlay.wait', e); return null; });
}

export async function waitForPngFile(file, maxWaitMs = 5000) {
  if (!file) return -1;
  const isPng = /\.png$/i.test(file);
  const pngIend = Buffer.from([0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE, 0x42, 0x60, 0x82]);
  const tailBuf = Buffer.allocUnsafe(12);
  let size = -1;
  const tries = Math.max(1, Math.ceil(maxWaitMs / 50));
  for (let i = 0; i < tries; i++) {
    let now = -1;
    try { now = fs.statSync(file).size; } catch (e) { if (e?.code !== 'ENOENT') debugSwallow('bridge-rpc.waitForPngFile.stat', e); now = -1; }
    if (now >= 33 && isPng) {
      let fd;
      try {
        fd = fs.openSync(file, 'r');
        const n = fs.readSync(fd, tailBuf, 0, 12, now - 12);
        if (n === 12 && tailBuf.equals(pngIend)) return now;
      } catch (e) {
        debugSwallow('bridge-rpc.waitForPngFile.read', e);
      } finally {
        if (fd !== undefined) {
          try { fs.closeSync(fd); } catch (e) { debugSwallow('bridge-rpc.waitForPngFile.close', e); }
        }
      }
    }
    if (now > 0 && now === size) return now;
    size = now;
    await sleep(50);
  }
  return size;
}

export async function runCmd(project, cmd, args = {}, { timeoutMs = 610000, wait = true, frames = 2 } = {}) {
  const t0 = Date.now();
  if (cmd === 'playshot' && !args.out) args = { ...args, out: shotPath(project) };
  const r = await call(project, 'cmd', { body: { ...args, cmd }, timeoutMs });
  if (r.ok !== false && cmd === 'stop') { clearKeptPlay(project); clearPlayOwner(project); }
  if (r.ok === false || !wait) return r;
  if (cmd === 'play') {
    const w = await waitPlaying(project, { frames, held: r.holdArmed === true });
    if (!w.ok) return { ...r, ok: false, error: w.error, waitMs: w.ms };
    markPlayOwner(project, { processId: w.processId || 0 });
    const kept = (r.staticsNotReset || []).map((x) => x.split(' (')[0]);
    const more = r.staticsNotResetMore || 0;
    const note = kept.length ? ` · ${kept.length + more} type(s) keep statics from the last Play: ${kept.slice(0, 5).join(', ')}${kept.length + more > 5 ? '…' : ''} (fresh: true to reload)` : '';
    const heldNote = w.held ? ` · held at frame ${w.frame} (fixed ${args.fixed} fps${args.seed !== undefined ? `, seed ${args.seed}` : ''}): the game advances only in wait / input steps` : '';
    return { ...r, text: `${r.text} · fully in Play after ${Date.now() - t0} ms${heldNote}${note}`, waitMs: w.ms, held: !!w.held };
  }
  if (cmd === 'gamesize' && r.w) {
    const want = `${r.w}x${r.h}`;
    const w = await waitStatusOrBridge(project, { wantScreen: want }, (s) => s.screen === undefined || s.screen === want, { timeoutMs: 5000, intervalMs: 30 });
    const now = w.status?.screen;
    return now && now !== want ? { ...r, ok: false, error: `Screen is still ${now} after 5 s (asked ${want})` } : { ...r, text: `${r.text} · Screen ${now || want} after ${Date.now() - t0} ms` };
  }
  if (cmd === 'stop') {
    const w = await waitStatusOrBridge(project, { wantNotPlaying: true }, (s) => !s.isPlaying && idle(s), { timeoutMs: 120000 });
    return w.ok ? { ...r, text: `${r.text} · ${Date.now() - t0} ms` } : { ...r, ok: false, error: w.error || 'still in Play after 120 s' };
  }
  if (cmd === 'playshot' || cmd === 'shotscene') {
    const file = r.shot || r.file || r.out || args.out;
    if (r.written === true && file) {
      let sz = -1;
      try { sz = fs.statSync(file).size; } catch (e) { if (e?.code !== 'ENOENT') debugSwallow('bridge-rpc.runCmd.stat', e); sz = -1; }
      if (sz > 0) return { ...r, shot: file, text: `${r.text ? r.text + ' · ' : ''}image ${file}${r.w ? ` (${r.w}x${r.h}${r.mode ? ', ' + r.mode : ''})` : ''}` };
    }
    const size = await waitForPngFile(file, 5000);
    if (!(size > 0)) return { ...r, ok: false, error: `no image ${file} after 5 s (Game view not rendering? try render: true)` };
    return { ...r, shot: file, text: `${r.text ? r.text + ' · ' : ''}image ${file}${r.w ? ` (${r.w}x${r.h}${r.mode ? ', ' + r.mode : ''})` : ''}` };
  }
  return r;
}

export function note(project, body) {
  call(project, 'note', { body, timeoutMs: 5000, retry: false }).catch((e) => debugSwallow('bridge-rpc.note', e));
}
