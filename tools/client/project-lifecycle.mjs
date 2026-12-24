// project-lifecycle.mjs — project resolution, Unity Editor up/down, launch lock, and HotPatch daemon lifecycle.
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { spawn, spawnSync, execFileSync } from 'node:child_process';
import { debugSwallow } from '../debug-log.mjs';
import { reqCtx, callerEnv, isStdoutReserved } from '../reqctx.mjs';
import { unitylabHome, evictStale, pidAlive } from '../state-file.mjs';
import { spawnOutsideAsync } from '../spawn-outside.mjs';
import {
  sessionFor, noLabError, storeFor, currentSession, remapCtx, sessionDaemonSpec,
  registerProcess, checkEditorLimit, roleOf, labEntryOfLab,
  finalizeJunction,
} from '../lab.mjs';
import {
  withSharedTurn, markSharedTurnEnteredPlay, readSharedLease, readSharedQueue,
  releaseStaleShared, formatQueueReport, sharedSessionId, activeCompileErrors, classifyCompileErrors,
} from '../shared.mjs';
import { stopRefWatchers, isRefWatchersEnabled, canWatchRefProject, seedCompileRefs } from '../refcheck.mjs';
import { stopProjectImportWorkers, killVerified, hotPatchExpect, queryUnityProcesses } from '../orphan-workers.mjs';
import { httpJson } from './transport.mjs';
import {
  ROOT, INSTALLS, isRepoInstall, sleep, readJson, norm, realNorm, realDirKey,
  isUnityProject, findUp, dataDir, installDir, mppmClone, junctionEntry, getBridgeHooks,
} from './session-context.mjs';
import {
  bridgeInfoCache, aliveBridgePids, hasCap, isLegacyStatus, unityExe, roslynDirFor, unityProcesses,
  unityProcessesStrict, unityRunning, rememberProject,
} from './bridge-discovery.mjs';
import {
  call, callOnce, status, clearKeptPlay, unityBusyProbe, reclaimStopPlay,
} from './bridge-rpc.mjs';

export async function withEditorTurn(project, cmd, fn, { detail = null, enteredPlay = false } = {}) {
  if (storeFor(project)) return fn();
  return withSharedTurn(
    { dataDirFn: dataDir, project, cmd, detail, onReclaimPlay: () => reclaimStopPlay(project) },
    async () => {
      if (enteredPlay) markSharedTurnEnteredPlay(dataDir, project);
      return fn();
    }
  );
}

export async function sharedQueueStatus(project) {
  const holder = readSharedLease(dataDir, project);
  const queue = readSharedQueue(dataDir, project);
  const procs = unityProcesses(project);
  let unityBusy = null;
  let foreignCompile = null;
  if (procs.length > 0) {
    unityBusy = await unityBusyProbe(project).catch((e) => { debugSwallow('project-lifecycle.sharedQueueStatus.busy', e); return null; });
  }
  const errs = activeCompileErrors(dataDir, project, unityBusy?.peek?.lastStatus || null);
  if (errs.length) {
    const cls = classifyCompileErrors(dataDir, project, errs);
    if (cls.anyForeign) foreignCompile = cls;
  }
  const lines = formatQueueReport({ project, holder, queue, unityBusy, foreignCompile });
  return {
    ok: true,
    project,
    session: sharedSessionId(),
    holder,
    queue,
    unityBusy: unityBusy ? { busy: unityBusy.busy, kind: unityBusy.kind, summary: unityBusy.summary } : null,
    foreignCompile: foreignCompile?.summaryNote || null,
    text: lines.join('\n'),
  };
}

export async function sharedRelease(project, { force = false } = {}) {
  const r = releaseStaleShared(dataDir, project, { force });
  if (r.releasedLease?.enteredPlay) await reclaimStopPlay(project);
  return r;
}

export const NO_DOTNET = 'HotPatch needs a .NET runtime (6 or newer): none was found on PATH, and the Unity Editor of this project has no Editor/Data/NetCoreRuntime/dotnet.exe (Unity 6 Editors include one). Install the .NET runtime (x64) from https://dotnet.microsoft.com/download, or set UNITYLAB_DOTNET to a dotnet.exe.';

export function missingHotPatchMessage() {
  return isRepoInstall()
    ? 'could not build tools/hotpatch (needs the .NET SDK, 6 or newer, from https://dotnet.microsoft.com/download)'
    : 'HotPatch binary is missing or could not start (it runs on the .NET runtime inside the Unity 6 Editor, or on an installed .NET 6+ runtime)';
}

function dotnetRuntimes(exe) {
  const r = spawnSync(exe, ['--list-runtimes'], { encoding: 'utf8', timeout: 8000, windowsHide: true });
  if (r.error || r.status !== 0 || typeof r.stdout !== 'string') return null;
  return r.stdout.split(/\r?\n/).filter((l) => l.startsWith('Microsoft.NETCore.App ')).map((l) => l.split(/\s+/)[1]).filter(Boolean);
}
const majorOk = (vs) => (vs || []).some((v) => parseInt(v, 10) >= 6);

let systemDotnet;
export function dotnetFor(project) {
  const env = callerEnv('UNITYLAB_DOTNET');
  if (env && fs.existsSync(env)) return env;
  if (systemDotnet === undefined) systemDotnet = majorOk(dotnetRuntimes('dotnet'));
  if (systemDotnet) return 'dotnet';
  try {
    const exe = path.join(path.dirname(unityExe(project)), 'Data', 'NetCoreRuntime', 'dotnet.exe');
    if (fs.existsSync(exe)) return exe;
  } catch (e) {
    debugSwallow('project-lifecycle.dotnetFor', e);
  }
  return null;
}

export function diagnoseDotnetFailure(spawnErr, exe = 'dotnet') {
  if (spawnErr?.code === 'ENOENT') return NO_DOTNET;
  const found = dotnetRuntimes(exe);
  if (found === null) return NO_DOTNET;
  if (!majorOk(found)) return `HotPatch needs a .NET runtime 6 or newer; ${exe} has ${found.join(', ') || 'none'}. Install the .NET runtime (x64) from https://dotnet.microsoft.com/download, or set UNITYLAB_DOTNET to a dotnet.exe.`;
  return null;
}

function viaLab(p) {
  const s = sessionFor(p);
  if (s?.noLab) throw noLabError(s);
  return s ? s.lab : p;
}

export async function resolveProject(given) {
  if (given) {
    const p = norm(given);
    if (!isUnityProject(p)) throw new Error(`${p} is not a Unity project (missing ProjectSettings/ProjectVersion.txt or Assets/)`);
    return rememberProject(viaLab(p));
  }
  const envProj = callerEnv('UNITY_PROJECT');
  if (envProj) return resolveProject(envProj);
  const here = findUp(callerCwdFallback());
  if (here) return rememberProject(viaLab(here));
  const installed = Object.keys(readJson(INSTALLS, {})).filter((p) => fs.existsSync(p));
  const checked = await Promise.all(installed.map(async (p) => ((await status(p, 1500)) ? p : null)));
  const online = checked.filter(Boolean);
  if (online.length === 1) return rememberProject(online[0]);
  if (online.length > 1) throw new Error(`Several Editors are open, pick a project: ${online.join(' | ')}`);
  throw new Error(isRepoInstall()
    ? `Unknown project: pass a project, set UNITY_PROJECT, or open the Editor of a game with the bridge installed (${installed.join(' | ') || 'no game installed yet'})`
    : 'Unknown project: pass --game <project> (MCP: project), set UNITY_PROJECT, or run inside a Unity project folder with UnityLab imported');
}

function callerCwdFallback() {
  return reqCtx()?.cwd || process.cwd();
}

const isProcAlive = (pid) => pidAlive(Number(pid));

export function isUnityLockHeld(project) {
  const lockFile = path.join(realNorm(project), 'Temp', 'UnityLockfile');
  if (!fs.existsSync(lockFile)) return false;
  try {
    fs.unlinkSync(lockFile);
    return false;
  } catch (e) {
    return e?.code === 'EBUSY' || e?.code === 'EPERM' || e?.code === 'EACCES';
  }
}

export function kickBackgroundWarm(project) {
  if (reqCtx()?.writeStdout || isStdoutReserved() || process.argv[1]?.endsWith('mcp.mjs')) {
    void hotWarm(project);
    return;
  }
  try {
    const cli = path.join(ROOT, 'tools', 'unitylab.mjs');
    const c = spawn(process.execPath, [cli, 'warm', '--quiet', '--no-serve', '--game', project], {
      cwd: os.tmpdir(), detached: true, stdio: 'ignore', windowsHide: true,
    });
    c.on('error', (e) => debugSwallow('project-lifecycle.kickBackgroundWarm.proc', e));
    c.unref();
  } catch (e) {
    debugSwallow('project-lifecycle.kickBackgroundWarm', e);
  }
}

function launchLockFile(project) {
  return path.join(unitylabHome(), 'locks', `launch-${crypto.createHash('sha1').update(realDirKey(project)).digest('hex').slice(0, 16)}.lock`);
}

function tryLaunchLock(file) {
  const token = crypto.randomBytes(6).toString('hex');
  try {
    fs.mkdirSync(path.dirname(file), { recursive: true });
    const fd = fs.openSync(file, 'wx');
    try { fs.writeSync(fd, JSON.stringify({ pid: process.pid, at: Date.now(), token })); } finally { fs.closeSync(fd); }
    return { token };
  } catch (e) {
    if (e?.code !== 'EEXIST') return { token: null };
    let raw = null, h = null;
    try { raw = fs.readFileSync(file, 'utf8'); h = JSON.parse(raw); } catch (err) { debugSwallow('project-lifecycle.tryLaunchLock.read', err); }
    let age = 0;
    try { age = Date.now() - fs.statSync(file).mtimeMs; } catch (err) { debugSwallow('project-lifecycle.tryLaunchLock.stat', err); return null; }
    if ((h?.pid && !pidAlive(h.pid)) || (!h && age > 10000) || age > 7200000) evictStale(file, raw);
    return null;
  }
}

export async function acquireLaunchLock(project, { t0 = Date.now(), timeoutMs = 600000, ready = null, log } = {}) {
  const file = launchLockFile(project);
  let lock = tryLaunchLock(file);
  let waited = false;
  while (!lock) {
    if (!waited) log?.('another UnityLab command is starting Unity for this project: waiting for its bridge');
    waited = true;
    const s = ready ? await ready(800) : null;
    if (s) return { ready: s, waited, release() {} };
    if (Date.now() - t0 > timeoutMs) throw new Error('timed out waiting for Unity to open (another UnityLab command is starting it for this project)');
    await sleep(300);
    lock = tryLaunchLock(file);
  }
  const { token } = lock;
  return {
    ready: null,
    waited,
    release() {
      if (!token) return;
      try {
        if (JSON.parse(fs.readFileSync(file, 'utf8'))?.token === token) fs.unlinkSync(file);
      } catch (e) {
        if (e?.code !== 'ENOENT') debugSwallow('project-lifecycle.launchLock.release', e);
      }
    },
  };
}

function resolveIdleDownMin(project, explicitIdleMin) {
  const parse = (v) => {
    if (v === undefined || v === null || v === '') return null;
    const n = Number(v);
    return Number.isFinite(n) && n >= 0 ? Math.floor(n) : null;
  };
  const exp = parse(explicitIdleMin);
  if (exp !== null) return exp;
  const envVal = parse(callerEnv('UNITYLAB_IDLE_DOWN_MIN'));
  if (envVal !== null) return envVal;
  const role = roleOf(project);
  if (role === 'lab' || role === 'spare') return 0;
  return 15;
}

export async function unityUp(project, { timeoutMs = 600000, log, release = false, prewarmDaemon = true, backgroundWarm = true, idleMin } = {}) {
  const t0 = Date.now();
  const ready = async (ms = 1200) => {
    const s = await status(project, ms);
    return s && s.codeVersion && !s.isCompiling && !s.isUpdating ? s : null;
  };
  const bridgeJson = () => path.join(dataDir(project), 'bridge.json');
  const finishReady = (started, s) => {
    if (backgroundWarm && (!started || isLegacyStatus(s) || !fs.existsSync(path.join(dataDir(project), 'hotpatch.json')))) {
      kickBackgroundWarm(project);
    }
    if (isRefWatchersEnabled() && canWatchRefProject(project)) {
      setImmediate(() => seedCompileRefs(project, { dataDirFn: dataDir }));
    }
    return { started, status: s, ms: Date.now() - t0 };
  };

  const prevBr = readJson(bridgeJson(), null);
  let maybeOpen = isUnityLockHeld(project) || isProcAlive(prevBr?.processId) || !!mppmClone(project);
  if (maybeOpen) {
    const s0 = await ready(1500);
    if (s0) return finishReady(false, s0);
  }
  const sess = sessionFor(project);
  if (sess?.noLab) throw noLabError(sess);
  if (sess) throw new Error(`${project} is a worktree session: its commands run in the shared lab Editor ${sess.lab}, not in an Editor of its own`);
  if (!installDir(project)) {
    throw new Error(isRepoInstall()
      ? 'the bridge is not installed in this game: node tools/unitylab.mjs install --game <project>'
      : 'the bridge is not installed in this project: import UnityLab.unitypackage in Unity (Assets > Import Package > Custom Package...) first');
  }

  const launchLock = await acquireLaunchLock(project, { t0, timeoutMs, ready, log });
  if (launchLock.ready) return finishReady(false, launchLock.ready);
  if (launchLock.waited) maybeOpen = true;
  try {
    if (junctionEntry(project)) {
      const lockHeld = isUnityLockHeld(project);
      if (!lockHeld) {
        const ps = unityProcessesStrict(project);
        if (ps && ps.length === 0) await finalizeJunction(project);
      }
    }
    let launchedPid = 0;
    let childExited = false;
    let logFile = path.join(dataDir(project), 'unity-batch.log');
    const launch = async () => {
      checkEditorLimit(project, { log });
      const exe = unityExe(project);
      logFile = path.join(dataDir(project), 'unity-batch.log');
      fs.mkdirSync(path.dirname(logFile), { recursive: true });
      try { fs.rmSync(bridgeJson(), { force: true }); } catch (e) { debugSwallow('project-lifecycle.unityUp.rmBridge', e); }
      bridgeInfoCache.delete(project);
      aliveBridgePids.delete(project);
      const effectiveIdleMin = resolveIdleDownMin(project, idleMin);
      const child = await spawnOutsideAsync(exe, ['-batchmode', ...(release ? [] : ['-debugCodeOptimization']), '-projectPath', project, '-logFile', logFile], {
        cwd: os.tmpdir(),
        env: {
          ...process.env,
          UNITYLAB: '1',
          PSD_UI_BRIDGE: '1',
          UNITYLAB_IDLE_DOWN_MIN: String(effectiveIdleMin),
        },
      });
      launchedPid = child.pid || 0;
      childExited = false;
      if (child.child) { child.child.on('error', () => { childExited = true; }); child.child.on('exit', () => { childExited = true; }); }
      registerProcess({ pid: child.pid, project, role: roleOf(project), session: currentSession()?.id });
      if (prewarmDaemon) void hotDaemon(project, { build: false }).catch((e) => { debugSwallow('project-lifecycle.unityUp.prewarm', e); return null; });
      log?.(`starting headless Unity (PID ${child.pid})${effectiveIdleMin > 0 ? ` · auto-down after ${effectiveIdleMin}m idle` : ''}, log: ${logFile}`);
    };

    let launched = false;
    let existingPids = [];
    if (!maybeOpen && !isUnityLockHeld(project)) {
      await launch();
      launched = true;
    } else {
      const procs = unityProcessesStrict(project);
      if (procs !== null && procs.length === 0 && !isUnityLockHeld(project)) {
        await launch();
        launched = true;
      } else {
        existingPids = (procs || []).map((p) => p.pid);
        if (prewarmDaemon) void hotDaemon(project, { build: false }).catch((e) => { debugSwallow('project-lifecycle.unityUp.prewarmExisting', e); return null; });
        log?.(`Unity already has this project open${existingPids.length ? ` (PID ${existingPids.join(', ')})` : ''}, waiting for the bridge to answer`);
      }
    }

    let lastProcCheck = Date.now();
    while (Date.now() - t0 < timeoutMs) {
      await sleep(80);
      if (fs.existsSync(bridgeJson())) {
        const s = await ready(800);
        if (s) return finishReady(launched, s);
      }
      const needProcCheck = launched
        ? (childExited || !isProcAlive(launchedPid))
        : (existingPids.length > 0 ? (!existingPids.some(isProcAlive) || Date.now() - lastProcCheck >= 1500) : Date.now() - lastProcCheck >= 1500);
      if (needProcCheck) {
        lastProcCheck = Date.now();
        const curProcs = unityProcessesStrict(project);
        if (curProcs !== null && curProcs.length === 0 && !isUnityLockHeld(project)) {
          if (!launched) { await launch(); launched = true; continue; }
          const logLines = fs.existsSync(logFile) ? fs.readFileSync(logFile, 'utf8').split(/\r?\n/).map((l) => l.trim()).filter(Boolean) : [];
          const errLines = logLines.filter((l) => /error|exception|abort|license|exiting|another unity/i.test(l)).slice(-8);
          const tail = (errLines.length ? errLines : logLines.slice(-8)).join('\n');
          throw new Error('Unity exited before the bridge was ready (compile error on startup, license, project open on another machine...)' + (tail ? '\n' + tail : ''));
        }
      }
    }
    throw new Error('timed out waiting for Unity to open (the first import of a large project can take long: raise --timeout)');
  } finally {
    launchLock.release();
  }
}

export async function unityDown(project, { ifHeadless = false } = {}) {
  if (currentSession() && labEntryOfLab(project)) return { ok: false, note: 'the lab Editor is shared by every worktree session: stop it with node tools/unitylab.mjs lab down' };
  const hooks = getBridgeHooks();
  const cleanupBeforeStop = async () => {
    hooks.stopAutoApply?.(project);
    stopRefWatchers(project);
    bridgeInfoCache.delete(project);
    aliveBridgePids.delete(project);
    clearKeptPlay(project);
    try { fs.rmSync(path.join(dataDir(project), 'bg-compile.json'), { force: true }); } catch (e) { debugSwallow('project-lifecycle.unityDown.rmBg', e); }
    if (hooks.awaitHotSnapshot) await Promise.race([hooks.awaitHotSnapshot(project), sleep(2000)]);
  };
  const juncBefore = junctionEntry(project);
  const realTarget = juncBefore?.realPath || null;
  const finishDown = async (res, { stoppedEditorPids = [], snapshot = null } = {}) => {
    if (!res.ok) return res;
    if (stoppedEditorPids.length > 0) {
      // Wait briefly until Windows releases Temp/UnityLockfile so an immediately following studio batch Unity can open the project.
      for (let i = 0; i < 50 && isUnityLockHeld(project); i++) await sleep(100);
    }
    const workerRes = stopProjectImportWorkers(project, { realPath: realTarget, stoppedEditorPids, snapshot });
    const hp = rememberHotToken(readJson(path.join(dataDir(project), 'hotpatch.json'), null));
    if (hp?.port && (!hp?.pid || isProcAlive(hp.pid))) {
      await hotPost(hp.port, 'quit', {}, 1500).catch((e) => debugSwallow('project-lifecycle.unityDown.hpQuit', e));
    }
    if (hp?.pid && isProcAlive(hp.pid)) {
      for (let i = 0; i < 15 && isProcAlive(hp.pid); i++) await sleep(40);
      if (isProcAlive(hp.pid)) {
        killVerified([hp], hotPatchExpect(dataDir(project)), { tree: false });
        for (let i = 0; i < 10 && isProcAlive(hp.pid); i++) await sleep(40);
      }
    }
    const fin = await finalizeJunction(project, {
      stoppedEditorPids,
      snapshot: workerRes.workers.length === 0 ? snapshot : null,
    }).catch((e) => ({ error: e.message }));
    const warnings = [];
    if (workerRes.stillAlive.length) {
      warnings.push(`orphan import worker could not be stopped (PID ${workerRes.stillAlive.join(', ')})`);
    }
    if (fin?.cleanupError) warnings.push(fin.cleanupError);
    const warnSuffix = warnings.length ? ` · warning: ${warnings.join('; ')}` : '';
    if (fin?.finalized) {
      return {
        ...res,
        finalized: true,
        finalizeMs: fin.ms,
        ...(fin.cleanupError ? { cleanupError: fin.cleanupError, holdingPids: fin.holdingPids } : {}),
        note: `${res.note} · finalized project folder (${fin.ms} ms)${warnSuffix}`,
      };
    }
    if (fin?.error) {
      return {
        ...res,
        finalizeError: fin.error,
        note: `${res.note} · warning: could not finalize junction (${fin.error})${warnSuffix}`,
      };
    }
    return warnSuffix ? { ...res, note: `${res.note}${warnSuffix}` } : res;
  };
  const killHeadless = async (procs, reason) => {
    if (!procs.every((p) => /\s-batchmode\b/i.test(p.cmd))) return null;
    const stoppedPids = procs.map((p) => p.pid);
    for (const p of procs) {
      try { execFileSync('taskkill', ['/PID', String(p.pid), '/T', '/F'], { stdio: 'ignore', windowsHide: true }); }
      catch (e) {
        debugSwallow('project-lifecycle.unityDown.taskkill', e);
        try { process.kill(p.pid); } catch (e2) { debugSwallow('project-lifecycle.unityDown.kill', e2); }
      }
    }
    for (let w = 0; w < 20 && stoppedPids.some(isProcAlive); w++) await sleep(50);
    let snap = queryUnityProcesses();
    let leftAfter = unityProcesses(project, snap);
    for (let i = 0; i < 20 && leftAfter.length > 0; i++) {
      await sleep(250);
      snap = queryUnityProcesses();
      leftAfter = unityProcesses(project, snap);
    }
    if (leftAfter.length) return { ok: false, note: `headless Unity could not be stopped (PID ${leftAfter.map((p) => p.pid).join(', ')})` };
    return finishDown({ ok: true, killed: true, note: `headless Unity closed (${reason})` }, { stoppedEditorPids: stoppedPids, snapshot: snap });
  };
  let s = await status(project, 4000);
  if (!s) {
    let snap = queryUnityProcesses();
    if (snap === null && isUnityLockHeld(project)) {
      return { ok: false, note: 'could not query Unity processes while bridge is not answering (project lock is still held)' };
    }
    const procs = unityProcesses(project, snap);
    if (procs.length === 0) {
      await cleanupBeforeStop();
      return finishDown({ ok: true, note: 'Editor not running' }, { snapshot: snap });
    }
    if (!procs.some((p) => /\s-batchmode\b/i.test(p.cmd))) {
      if (ifHeadless) return { ok: true, skipped: true, guiOpen: true, note: 'GUI Editor is open (left untouched; --if-headless)' };
      return { ok: false, note: "GUI Editor not answering: won't close the user's work" };
    }
    const initialPids = procs.map((p) => p.pid);
    let left = procs;
    for (let i = 0; i < 40 && !s && left.length > 0; i++) {
      await sleep(500);
      s = await status(project, 1500);
      if (!s && !left.some((p) => isProcAlive(p.pid))) {
        snap = queryUnityProcesses();
        left = unityProcesses(project, snap);
        for (const p of left) if (!initialPids.includes(p.pid)) initialPids.push(p.pid);
      }
    }
    if (!s) {
      await cleanupBeforeStop();
      if (!left.length) return finishDown({ ok: true, note: 'headless Unity has exited' }, { stoppedEditorPids: initialPids, snapshot: snap });
      const killed = await killHeadless(left, 'force-killed unresponsive batchmode process');
      return killed || { ok: false, note: `headless Unity not answering (PID ${left.map((p) => p.pid).join(', ')})` };
    }
  }
  if (!s.batchMode) {
    if (ifHeadless) return { ok: true, skipped: true, guiOpen: true, note: 'GUI Editor is open (left untouched; --if-headless)' };
    return { ok: false, note: "GUI Editor: won't close the user's work" };
  }
  await cleanupBeforeStop();
  const port = await hotDaemon(project, { start: false }).catch((e) => { debugSwallow('project-lifecycle.unityDown.hotDaemon', e); return null; });
  if (port) await hotPost(port, 'quit', {}, 3000).catch((e) => debugSwallow('project-lifecycle.unityDown.hpQuitPort', e));
  const sendQuit = async (curStatus) => {
    if (curStatus?.isPlaying) await callOnce(project, 'cmd', { body: { cmd: 'stop' }, timeoutMs: 5000 }).catch((e) => debugSwallow('project-lifecycle.unityDown.stop', e));
    await callOnce(project, 'quit', { body: {}, timeoutMs: 5000 }).catch((e) => debugSwallow('project-lifecycle.unityDown.quit', e));
  };
  const mainPid = Number(s.processId) > 0 ? Number(s.processId) : 0;
  const stoppedPids = mainPid ? [mainPid] : [];
  await sendQuit(s);
  const t0 = Date.now();
  let lastQuitMs = t0;
  while (mainPid && isProcAlive(mainPid) && Date.now() - t0 < 40000) {
    await sleep(80);
    if (Date.now() - lastQuitMs >= 3000) {
      lastQuitMs = Date.now();
      const cur = await status(project, 1500);
      if (cur) await sendQuit(cur);
    }
  }
  let snap = queryUnityProcesses();
  let left = unityProcesses(project, snap);
  for (const p of left) if (!stoppedPids.includes(p.pid)) stoppedPids.push(p.pid);
  for (let i = 1; left.length > 0 && Date.now() - t0 < 40000; i++) {
    await sleep(500);
    if (Date.now() - lastQuitMs >= 3000) {
      lastQuitMs = Date.now();
      const cur = await status(project, 1500);
      if (cur) await sendQuit(cur);
    }
    snap = queryUnityProcesses();
    left = unityProcesses(project, snap);
    for (const p of left) if (!stoppedPids.includes(p.pid)) stoppedPids.push(p.pid);
  }
  if (left.length) {
    const killed = await killHeadless(left, 'force-killed after quit timeout');
    if (killed) return killed;
    return { ok: false, note: `headless Unity still running after 40 s (PID ${left.map((p) => p.pid).join(', ')})` };
  }
  return finishDown({ ok: true, note: 'headless Unity closed' }, { stoppedEditorPids: stoppedPids, snapshot: snap });
}

// ---------- HotPatch daemon management ----------
const HOT_DIR = path.join(ROOT, 'tools', 'hotpatch');
function hotBinDir() {
  if (process.env.UNITYLAB_TEST_HOTPATCH_BIN) {
    return process.env.UNITYLAB_TEST_HOTPATCH_BIN;
  }
  return path.join(HOT_DIR, 'bin');
}
function hasTestHotpatchOverride() {
  return !!process.env.UNITYLAB_TEST_HOTPATCH_BIN;
}
const hotDllPath = () => path.join(hotBinDir(), 'HotPatch.dll');

function hotStale() {
  const dll = hotDllPath();
  if (!isRepoInstall() || hasTestHotpatchOverride()) return !fs.existsSync(dll);
  const srcFiles = fs.existsSync(HOT_DIR) ? fs.readdirSync(HOT_DIR).filter((f) => /\.(cs|csproj)$/.test(f)) : [];
  if (!srcFiles.length) return !fs.existsSync(dll);
  const srcTime = Math.max(...srcFiles.map((f) => fs.statSync(path.join(HOT_DIR, f)).mtimeMs));
  return !fs.existsSync(dll) || fs.statSync(dll).mtimeMs < srcTime;
}

function hotBuildIfNeeded() {
  if (!isRepoInstall() || hasTestHotpatchOverride()) return;
  if (hotStale()) {
    try {
      execFileSync('dotnet', ['build', '-c', 'Release', '-o', 'bin', '--nologo', '-v', 'q'], { cwd: HOT_DIR, stdio: 'pipe' });
    } catch (e) {
      if (e?.code === 'ENOENT') {
        throw new Error('Cannot build tools/hotpatch: "dotnet" (.NET 10 SDK) was not found on PATH. Download it from https://dotnet.microsoft.com/download/dotnet/10.0');
      }
      throw e;
    }
  }
}

const RENAME_SLEEP_BUF = new Int32Array(new SharedArrayBuffer(4));

function hotRunCopy() {
  const binDir = hotBinDir();
  const dll = path.join(binDir, 'HotPatch.dll');
  // Packaged installs run HotPatch from %TEMP% so the dotnet process never holds file/folder locks inside %LOCALAPPDATA%\UnityLab
  const runRoot = hasTestHotpatchOverride()
    ? path.join(path.dirname(binDir), 'hotpatch-run')
    : isRepoInstall()
      ? path.join(HOT_DIR, 'run')
      : path.join(os.tmpdir(), 'unitylab-hotpatch-run', crypto.createHash('sha1').update(binDir.toLowerCase()).digest('hex').slice(0, 10));
  const name = String(Math.floor(fs.statSync(dll).mtimeMs));
  const dir = path.join(runRoot, name);
  if (!fs.existsSync(path.join(dir, 'HotPatch.dll'))) {
    fs.mkdirSync(runRoot, { recursive: true });
    const tmp = `${dir}.tmp-${process.pid}-${crypto.randomBytes(3).toString('hex')}`;
    fs.cpSync(binDir, tmp, { recursive: true, preserveTimestamps: true });
    const renameRetry = (from, to) => {
      for (let i = 0; ; i++) {
        try { fs.renameSync(from, to); return true; } catch (e) {
          if (i >= 8 || !['EPERM', 'EBUSY', 'EACCES'].includes(e?.code) || fs.existsSync(path.join(to, 'HotPatch.dll'))) return false;
          Atomics.wait(RENAME_SLEEP_BUF, 0, 0, 50 * (i + 1));
        }
      }
    };
    if (!renameRetry(tmp, dir)) {
      if (!fs.existsSync(path.join(dir, 'HotPatch.dll'))) {
        try { fs.rmSync(dir, { recursive: true, force: true }); } catch (e) { debugSwallow('project-lifecycle.hotRunCopy.rmDir', e); }
        if (!renameRetry(tmp, dir) && !fs.existsSync(path.join(dir, 'HotPatch.dll'))) {
          try { fs.cpSync(binDir, dir, { recursive: true, preserveTimestamps: true }); }
          catch (e) {
            debugSwallow('project-lifecycle.hotRunCopy.cpFallback', e);
            try { fs.rmSync(dir, { recursive: true, force: true }); } catch (e2) { debugSwallow('project-lifecycle.hotRunCopy.rmBroken', e2); }
          }
        }
      }
      try { fs.rmSync(tmp, { recursive: true, force: true }); } catch (e) { debugSwallow('project-lifecycle.hotRunCopy.rmTmp', e); }
    }
    if (!fs.existsSync(path.join(dir, 'HotPatch.dll'))) throw new Error(`could not prepare the HotPatch run folder ${dir}`);
  }
  for (const d of fs.existsSync(runRoot) ? fs.readdirSync(runRoot) : []) {
    if (d === name) continue;
    const full = path.join(runRoot, d);
    if (/\.tmp-/.test(d)) {
      let age = 0;
      try { age = Date.now() - fs.statSync(full).mtimeMs; } catch (e) { debugSwallow('project-lifecycle.hotRunCopy.statTmp', e); continue; }
      if (age < 600000) continue;
    }
    const del = /\.del-/.test(d) ? full : `${full}.del-${process.pid}`;
    try {
      if (del !== full) fs.renameSync(full, del);
      fs.rmSync(del, { recursive: true, force: true });
    } catch (e) {
      debugSwallow('project-lifecycle.hotRunCopy.pruneOld', e);
    }
  }
  return path.join(dir, 'HotPatch.dll');
}

const hotTokens = new Map();
export function rememberHotToken(st) {
  if (st?.port && st.token) hotTokens.set(Number(st.port), st.token);
  return st;
}

const IDEMPOTENT_HOT_OPS = new Set(['ping', 'warm', 'check', 'sym', 'xref', 'unitymap', 'impact', 'audit', 'remember', 'resetchain', 'autoapply', 'quit']);

export async function hotPost(port, op, body, timeoutMs = 60000) {
  const headers = { 'Content-Type': 'application/json' };
  const token = hotTokens.get(Number(port));
  if (token) headers['X-HotPatch-Token'] = token;
  const res = await httpJson(port, op, {
    method: 'POST',
    headers,
    body: JSON.stringify(body ?? {}),
    timeoutMs,
    idempotent: IDEMPOTENT_HOT_OPS.has(op),
  });
  if (res.status < 200 || res.status >= 300) {
    const err = new Error(res.data.error || `HotPatch HTTP ${res.status}`);
    if (res.status === 403 || res.data.code === 'license_invalid') {
      err.licenseError = true;
      err.noRetry = true;
      err.code = 'license_invalid';
    }
    throw err;
  }
  return res.data;
}

const hotStarting = new Map();

export function daemonSpec(project) {
  const s = currentSession();
  if (s && norm(project).toLowerCase() === norm(s.lab).toLowerCase()) return sessionDaemonSpec(s);
  return { key: norm(project).toLowerCase(), stateFile: path.join(dataDir(project), 'hotpatch.json'), args: ['--project', project, '--data', dataDir(project)] };
}

export async function hotCtx(project, opts = {}) {
  const body = hasCap(project, 'ctxDelta') ? { compact: true } : {};
  const ctx = await call(project, 'hotctx', { body, timeoutMs: 60000, ...opts });
  const s = currentSession();
  return s && norm(project).toLowerCase() === norm(s.lab).toLowerCase() ? remapCtx(ctx, s) : ctx;
}

const fastPorts = new Map();
export async function hotDaemon(project, { start = true, build = true, fast = false } = {}) {
  const fk = daemonSpec(project).key;
  const cached = fast && fastPorts.get(fk);
  if (cached && Date.now() - cached.at < 10000) return cached.port;
  const port = await hotDaemonResolve(project, { start, build });
  if (port) fastPorts.set(fk, { port, at: Date.now() }); else fastPorts.delete(fk);
  return port;
}

export function forgetFastPort(project) { fastPorts.delete(daemonSpec(project).key); }

async function hotDaemonResolve(project, { start, build }) {
  if (start && !build && hotStale()) return null;
  if (!start) return hotDaemonOnce(project, { start, build: false });
  const key = daemonSpec(project).key + (build === true ? '' : '|existing');
  if (!hotStarting.has(key)) hotStarting.set(key, hotDaemonOnce(project, { start, build: build === true }).finally(() => hotStarting.delete(key)));
  return hotStarting.get(key);
}

async function hotDaemonOnce(project, { start, build }) {
  const spec = daemonSpec(project);
  const stateFile = spec.stateFile;
  const dllTicks = () => BigInt(Math.floor(fs.statSync(hotDllPath()).mtimeMs)) * 10000n + 621355968000000000n;
  const versionDiff = (v) => (/^-?\d+$/.test(String(v ?? '').trim()) ? BigInt(String(v).trim()) - dllTicks() : null);
  const alive = async (st) => {
    if (!st?.port) return null;
    rememberHotToken(st);
    let ping = null;
    for (let i = 0; i < 4 && !ping?.ok; i++) {
      ping = await hotPost(st.port, 'ping', {}, 3000).catch((e) => { debugSwallow('project-lifecycle.hotDaemon.ping', e); return null; });
      if (!ping?.ok && !(st.pid && pidAlive(st.pid))) break;
    }
    if (!ping?.ok) return null;
    const wantProject = spec.args[spec.args.indexOf('--project') + 1];
    if (ping.project && wantProject && realDirKey(ping.project) !== realDirKey(wantProject)) return null;
    const diff = versionDiff(ping.version);
    if (diff === null || diff > 20000n || diff < -20000n) {
      await hotPost(st.port, 'quit', {}, 2000).catch((e) => debugSwallow('project-lifecycle.hotDaemon.quitOld', e));
      return null;
    }
    return st.port;
  };
  if (start && build) hotBuildIfNeeded();
  if (!fs.existsSync(hotDllPath())) return null;
  const port = await alive(readJson(stateFile, null));
  if (port || !start) return port;
  const t0 = Date.now();
  fs.mkdirSync(path.dirname(stateFile), { recursive: true });
  const dotnet = dotnetFor(project);
  if (!dotnet) throw new Error(NO_DOTNET);
  let exited = null;
  let spawnErr = null;
  const brInfo = readJson(path.join(dataDir(project), 'bridge.json'), null);
  const unityPidArg = brInfo?.processId > 0 && pidAlive(brInfo.processId) ? ['--unity-pid', String(brInfo.processId)] : [];
  const roslynDir = roslynDirFor(project);
  const roslynArg = roslynDir ? ['--roslyn-dir', roslynDir] : [];
  const spawnCwd = os.tmpdir();
  let launched;
  try {
    launched = await spawnOutsideAsync(dotnet, [hotRunCopy(), 'serve', ...spec.args, ...unityPidArg, ...roslynArg],
      { cwd: spawnCwd, env: { ...process.env, DOTNET_TC_CallCountingDelayMs: process.env.DOTNET_TC_CallCountingDelayMs ?? '0' } });
  } catch (e) {
    throw new Error(`HotPatch could not start: ${e.message}`);
  }
  const child = launched.child || null;
  if (child) {
    child.on('error', (err) => { spawnErr = err; });
    child.on('exit', (code) => { exited = { code, at: Date.now() }; });
  }
  const watchOutsideExit = () => { if (!child && !exited && launched.pid && !pidAlive(launched.pid)) exited = { code: null, at: Date.now() }; };
  while (!spawnErr && Date.now() - t0 < 60000 && !(exited && Date.now() - exited.at > 3000)) {
    await sleep(60);
    if (spawnErr) break;
    watchOutsideExit();
    const st = readJson(stateFile, null);
    if (st?.port) { const p = await alive(st); if (p) return p; }
  }
  if (spawnErr) throw new Error(diagnoseDotnetFailure(spawnErr, dotnet) || `HotPatch could not start ${dotnet}: ${spawnErr.message || spawnErr}`);
  if (exited && exited.code !== 0) {
    const diag = diagnoseDotnetFailure(null, dotnet);
    if (diag) throw new Error(diag);
  }
  throw new Error(`HotPatch failed to start within ${Math.round((Date.now() - t0) / 1000)} s` +
    (exited ? ` (process exited, code ${exited.code})` : ' (process still running but not answering)'));
}

export async function hotWarm(project) {
  try {
    const port = await hotDaemon(project, { build: false });
    if (!port) return false;
    const s = await status(project, 5000);
    if (!s || s.isCompiling || s.isUpdating || s.domain === undefined) return false;
    const key = s.processId * 1000000 + s.domain;
    const clientProject = norm(project);
    let r = await hotPost(port, 'warm', { domain: key, clientProject }, 5000);
    if (r.status === 'needctx') {
      const ctx = await hotCtx(project, { retry: false });
      if (ctx.ok === false) return false;
      r = await hotPost(port, 'warm', { domain: key, ctx, clientProject }, 60000);
    }
    return r.status === 'ok';
  } catch (e) {
    debugSwallow('project-lifecycle.hotWarm', e);
    return false;
  }
}
