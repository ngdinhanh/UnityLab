// session-context.mjs — leaf session/project root, path, and hook-registry helpers (zero imports from lab.mjs or core.mjs).
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import {
  reqCtx, callerCwd, callerEnv, isClientDisconnected, onClientDisconnect, writeErr, isStdoutReserved,
} from '../reqctx.mjs';
import { unitylabHome } from '../state-file.mjs';
import { debugSwallow } from '../debug-log.mjs';

const HERE_DIR = path.dirname(fileURLToPath(import.meta.url));
export const ROOT = path.basename(HERE_DIR).toLowerCase() === 'client'
  ? path.resolve(HERE_DIR, '..', '..')
  : path.resolve(HERE_DIR, '..');
export const INSTALLS = path.join(ROOT, 'state', 'installs.json');

export const isRepoInstall = () =>
  fs.existsSync(path.join(ROOT, 'tools', 'hotpatch', 'HotPatch.csproj')) &&
  fs.existsSync(path.join(ROOT, 'unity-package', 'Editor', 'UnityLabVersion.cs'));

export const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

export function readJson(file, fallback) {
  try {
    return JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, ''));
  } catch (e) {
    if (e?.code !== 'ENOENT') debugSwallow('session-context.readJson', e);
    return fallback;
  }
}

export function norm(p) {
  return path.resolve(callerCwd(), p.replace(/^\\\\\?\\/, '')).replace(/[\\/]+$/, '');
}

export function realNorm(p) {
  const n = norm(p);
  try {
    return norm(fs.realpathSync.native(n));
  } catch (e) {
    if (e?.code !== 'ENOENT') debugSwallow('session-context.realNorm', e);
    return n;
  }
}

export function realDirKey(p) {
  let r;
  try {
    r = fs.realpathSync.native(path.resolve(p));
  } catch (e) {
    if (e?.code !== 'ENOENT') debugSwallow('session-context.realDirKey', e);
    r = path.resolve(p);
  }
  return r.replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase();
}

export function isUnityProject(dir) {
  return fs.existsSync(path.join(dir, 'ProjectSettings', 'ProjectVersion.txt')) &&
         fs.existsSync(path.join(dir, 'Assets'));
}

export function findUp(dir) {
  for (let d = norm(dir); ; d = path.dirname(d)) {
    if (isUnityProject(d)) return d;
    if (path.dirname(d) === d) return null;
  }
}

export const WORKER_FILE = 'UnityLabWorker.json';
export function workerInfo(project) {
  return readJson(path.join(project, WORKER_FILE), null);
}

// Library/UnityLab (from 0.6.0) or legacy Library/PsdUiBridge
export function dataDir(project) {
  const now = path.join(project, 'Library', 'UnityLab');
  const old = path.join(project, 'Library', 'PsdUiBridge');
  if (fs.existsSync(path.join(now, 'bridge.json')) || fs.existsSync(path.join(project, 'Assets', 'UnityLab'))) return now;
  return fs.existsSync(path.join(old, 'bridge.json')) ? old : now;
}

export function installDir(project) {
  for (const name of ['UnityLab', 'LabCode.PsdUiBridge']) {
    const d = path.join(project, 'Assets', name);
    if (fs.existsSync(d)) return d;
  }
  return null;
}

export function mppmClone(project) {
  const m = /^(.*)[\\/]Library[\\/]VP[\\/]([^\\/]+)[\\/]?$/i.exec(project || '');
  return m ? { main: m[1], id: m[2] } : null;
}

export function noEvalFlag(project) {
  const clone = mppmClone(project);
  return path.join(clone ? path.join(clone.main, 'Library', 'UnityLab') : dataDir(project), 'no-eval');
}

export const projKey = (p) => (typeof p === 'string' && p ? norm(p).toLowerCase() : p);
export class ProjectMap extends Map {
  get(k) { return super.get(projKey(k)); }
  set(k, v) { return super.set(projKey(k), v); }
  has(k) { return super.has(projKey(k)); }
  delete(k) { return super.delete(projKey(k)); }
}

const ownerChecked = new Set();
export function ensureDataDirOwner(project) {
  if (!project) return;
  const key = norm(project).toLowerCase();
  if (ownerChecked.has(key)) return;
  ownerChecked.add(key);
  try {
    const dir = dataDir(project);
    if (!fs.existsSync(dir)) return;
    const file = path.join(dir, 'project-path.txt');
    const here = norm(path.resolve(project));
    let prev = null;
    try {
      prev = fs.readFileSync(file, 'utf8').trim();
    } catch (e) {
      if (e?.code !== 'ENOENT') debugSwallow('session-context.ensureDataDirOwner.read', e);
    }
    if (prev && (prev.toLowerCase() === here.toLowerCase() || realDirKey(prev) === realDirKey(here))) return;
    if (prev) {
      for (const name of ['shared', 'bg-compile.json', 'hotpatch.json', 'last-compile-sig.txt']) {
        try {
          fs.rmSync(path.join(dir, name), { recursive: true, force: true });
        } catch (e) {
          debugSwallow('session-context.ensureDataDirOwner.rm', e);
        }
      }
    }
    fs.writeFileSync(file, here + '\n');
  } catch (e) {
    debugSwallow('session-context.ensureDataDirOwner', e);
  }
}

export const shotDir = (project) => path.join(dataDir(project), 'shots');
let shotSeq = 0;
export const shotPath = (project) => path.join(shotDir(project), `${Date.now()}-${++shotSeq}.png`);
export const DEFAULT_KEEP_PLAY_MINUTES = 10;

export function readOpenSpares() {
  const d = readJson(path.join(unitylabHome(), 'open-spares.json'), {});
  return {
    idle: d?.idle && typeof d.idle === 'object' ? d.idle : {},
    junctions: d?.junctions && typeof d.junctions === 'object' ? d.junctions : {},
  };
}

export function junctionEntry(project) {
  if (!project) return null;
  const dest = norm(project);
  const key = dest.toLowerCase();
  const st = readOpenSpares();
  if (st.junctions[key]) return st.junctions[key];
  try {
    if (fs.lstatSync(dest).isSymbolicLink()) {
      const real = realNorm(dest);
      const spRoot = norm(path.join(unitylabHome(), 'spares')).toLowerCase() + path.sep;
      if (real.toLowerCase().startsWith(spRoot)) return { project: dest, realPath: real };
    }
  } catch (e) {
    if (e?.code !== 'ENOENT') debugSwallow('session-context.junctionEntry', e);
  }
  return null;
}

export function isNoWait() {
  return !!(reqCtx()?.noWait || callerEnv('UNITYLAB_NO_WAIT') === '1');
}

export function emitSharedNotice(line) {
  const ctx = reqCtx();
  if (ctx?.mcp) {
    const clean = String(line).trim();
    if (typeof ctx.onNotice === 'function') {
      try {
        ctx.onNotice(clean);
      } catch (e) {
        debugSwallow('session-context.emitSharedNotice.onNotice', e);
      }
    }
    if (Array.isArray(ctx.notices)) ctx.notices.push(clean);
    return;
  }
  if (ctx?.raw || ctx?.quiet || (!ctx && isStdoutReserved())) writeErr(line + '\n');
  else console.log(line);
}

export function sleepClientAware(ms) {
  if (ms <= 0 || isClientDisconnected()) return Promise.resolve();
  return new Promise((resolve) => {
    let settled = false;
    let off = () => {};
    const finish = () => {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      off();
      resolve();
    };
    const timer = setTimeout(finish, ms);
    off = onClientDisconnect(finish);
  });
}

// Shared maps for auto-apply HMR coordination between compile-flow and asset-flow
export const autoWatchers = new ProjectMap();
export const autoRunning = new ProjectMap();
export const autoStatus = new ProjectMap();

// Late-bound hooks populated by lab/shared/compile-flow/asset-flow/core so lower layers never import upper layers.
const bridgeHooks = {
  storeFor: null,
  beforeCall: null,
  sessionFor: null,
  noLabError: null,
  currentSession: null,
  labStore: null,
  tryApplyNow: null,
  readState: null,
  writeState: null,
  remapCtx: null,
  sessionDaemonSpec: null,
  registerProcess: null,
  checkEditorLimit: null,
  roleOf: null,
  labEntryOfLab: null,
  finalizeJunction: null,
  withSharedTurn: null,
  markSharedTurnEnteredPlay: null,
  callNeedsExclusiveTurn: null,
  describeUnityBusy: null,
  recordSessionSources: null,
  markCompiledClean: null,
  saveCompileErrorsState: null,
  activeCompileErrors: null,
  classifyCompileErrors: null,
  sharedSessionId: null,
  isExplicitSession: null,
  settleFirst: null,
  bgFileExists: null,
  stopAutoApply: null,
  awaitHotSnapshot: null,
};

export function registerBridgeHooks(hooks) {
  if (!hooks || typeof hooks !== 'object') return;
  for (const [k, v] of Object.entries(hooks)) {
    if (typeof v === 'function') bridgeHooks[k] = v;
  }
}

export function getBridgeHooks() {
  return bridgeHooks;
}
