// bridge-discovery.mjs — Unity bridge connection caching, capabilities, process discovery, and stall diagnostics.
import fs from 'node:fs';
import path from 'node:path';
import { debugSwallow } from '../debug-log.mjs';
import { callerCwd, callerEnv, rememberResolved, getResolved } from '../reqctx.mjs';
import { pidAlive } from '../state-file.mjs';
import { listDialogs } from '../dialogs.mjs';
import { editorsForProject } from '../orphan-workers.mjs';
import {
  norm, realNorm, isUnityProject, findUp, dataDir, mppmClone, readJson, ProjectMap, junctionEntry,
} from './session-context.mjs';

export const bridgeInfoCache = new ProjectMap(); // project -> { dir, tokenFile, mtimeMs, tokenMtimeMs, info, token, tokenBuf }
export const aliveBridgePids = new ProjectMap(); // project -> pid

export function isBridgeKnownAlive(project) {
  const pid = aliveBridgePids.get(project);
  if (!pid || !pidAlive(pid)) {
    aliveBridgePids.delete(project);
    return false;
  }
  const { info: inf } = readBridgeConnection(project);
  if (!inf?.port || inf.processId !== pid) {
    aliveBridgePids.delete(project);
    return false;
  }
  return true;
}

export function isBridgePidAlive(project) {
  const { info } = readBridgeConnection(project);
  return !!(info?.port && info.processId > 0 && pidAlive(info.processId));
}

export function readBridgeConnection(project) {
  const clone = mppmClone(project);
  const dir = clone ? path.join(clone.main, 'Library', 'UnityLab', 'clones', clone.id) : dataDir(project);
  const infoPath = path.join(dir, 'bridge.json');
  const tokenFile = clone ? path.join(clone.main, 'Library', 'UnityLab', 'token.txt') : path.join(dir, 'token.txt');
  let infoMtime = 0, tokenMtime = 0;
  try {
    infoMtime = fs.statSync(infoPath).mtimeMs;
    tokenMtime = fs.statSync(tokenFile).mtimeMs;
  } catch (e) {
    if (e?.code !== 'ENOENT') debugSwallow('bridge-discovery.readBridgeConnection.stat', e);
    bridgeInfoCache.delete(project);
    return { dir, info: null, token: null };
  }
  const cached = bridgeInfoCache.get(project);
  if (cached && cached.dir === dir && cached.infoMtime === infoMtime && cached.tokenMtime === tokenMtime) {
    return cached;
  }
  const info = readJson(infoPath, null);
  let token = null;
  try {
    token = fs.readFileSync(tokenFile, 'utf8').trim();
  } catch (e) {
    if (e?.code !== 'ENOENT') debugSwallow('bridge-discovery.readBridgeConnection.token', e);
    token = null;
  }
  const entry = { dir, infoMtime, tokenMtime, info, token, tokenBuf: token ? Buffer.from(token, 'utf8') : null };
  if (info?.port && token) bridgeInfoCache.set(project, entry);
  else bridgeInfoCache.delete(project);
  return entry;
}

const bridgeCapsMem = new ProjectMap();

export function bridgeInstanceKey(project, dir = null, info = null) {
  if (dir && info) {
    if (!info.port) return { dir, key: null };
    return { dir, key: `${info.port}:${info.processId ?? ''}:${info.startedAtUtc ?? ''}` };
  }
  const conn = readBridgeConnection(project);
  const d = dir || conn.dir;
  const inf = info || conn.info || readJson(path.join(d, 'bridge.json'), null);
  if (!inf?.port) return { dir: d, key: null };
  return { dir: d, key: `${inf.port}:${inf.processId ?? ''}:${inf.startedAtUtc ?? ''}` };
}

export const isLegacyStatus = (s) => !!(s?.codeVersion && s.assembliesCompiled === undefined);

export function recordBridgeMode(project, mode, dir = null, info = null, caps = null) {
  const p = norm(project);
  const { dir: d, key } = bridgeInstanceKey(project, dir, info);
  const prev = bridgeCapsMem.get(p);
  const nextCaps = Array.isArray(caps) ? caps : (prev && prev.key === key && Array.isArray(prev.caps) ? prev.caps : undefined);
  const sameCaps = JSON.stringify(prev?.caps || null) === JSON.stringify(nextCaps || null);
  if (prev && prev.key === key && prev.mode === mode && sameCaps) return;
  const entry = { key, mode, ...(nextCaps ? { caps: nextCaps } : {}) };
  bridgeCapsMem.set(p, entry);
  if (key) {
    try {
      fs.mkdirSync(d, { recursive: true });
      fs.writeFileSync(path.join(d, 'bridge-caps.json'), JSON.stringify(entry));
    } catch (e) {
      debugSwallow('bridge-discovery.recordBridgeMode', e);
    }
  }
}

export function getBridgeCaps(project) {
  const p = norm(project);
  const { dir, key } = bridgeInstanceKey(project);
  let saved = bridgeCapsMem.get(p);
  if (!saved || (key && saved.key !== key)) {
    const disk = readJson(path.join(dir, 'bridge-caps.json'), null);
    if (disk?.mode) saved = disk;
  }
  if (!saved) return { mode: 'unknown', prevMode: null, caps: [] };
  if (key && saved.key === key) {
    bridgeCapsMem.set(p, saved);
    return { mode: saved.mode, prevMode: saved.mode, caps: Array.isArray(saved.caps) ? saved.caps : [] };
  }
  return { mode: 'unknown', prevMode: saved.mode || null, caps: [] };
}

export function hasCap(project, cap, s = null) {
  if (s && Array.isArray(s.caps)) return s.caps.includes(cap);
  const bc = getBridgeCaps(project);
  return bc.mode === 'modern' && bc.caps.includes(cap);
}

export function isLegacyBridge(project, s = null) {
  if (s?.codeVersion) return isLegacyStatus(s);
  return getBridgeCaps(project).mode === 'legacy';
}

export function isLikelyLegacyBridge(project, s = null) {
  if (s?.codeVersion) return isLegacyStatus(s);
  const caps = getBridgeCaps(project);
  return caps.mode === 'legacy' || (caps.mode === 'unknown' && caps.prevMode === 'legacy');
}

export function workingProject() {
  const envProj = callerEnv('UNITY_PROJECT');
  if (envProj) {
    const p = norm(envProj);
    return isUnityProject(p) ? p : null;
  }
  return findUp(callerCwd());
}

let lastProject = null;
export const lastResolvedProject = () => getResolved(lastProject);
export const rememberProject = (p) => { lastProject = p; return rememberResolved(p); };

export function unityExe(project) {
  const envExe = callerEnv('UNITY_EXE');
  if (envExe && fs.existsSync(envExe)) return envExe;
  const ver = fs.readFileSync(path.join(project, 'ProjectSettings', 'ProjectVersion.txt'), 'utf8').match(/m_EditorVersion:\s*(\S+)/)?.[1];
  const hub = path.join(process.env.APPDATA || '', 'UnityHub');
  const roots = [];
  const secondary = readJson(path.join(hub, 'secondaryInstallPath.json'), '');
  if (typeof secondary === 'string' && secondary) roots.push(secondary);
  roots.push('C:\\Program Files\\Unity\\Hub\\Editor');
  for (const r of roots) {
    const exe = path.join(r, ver, 'Editor', 'Unity.exe');
    if (fs.existsSync(exe)) return exe;
  }
  for (const e of readJson(path.join(hub, 'editors-v2.json'), {}).data || []) {
    if (e.version !== ver) continue;
    const loc = [].concat(e.location || [])[0];
    if (loc && fs.existsSync(loc)) return loc;
  }
  throw new Error(`Unity ${ver} not found (install it via Unity Hub, or set UNITY_EXE)`);
}

function hasRoslynDlls(dir) {
  return !!dir &&
    fs.existsSync(path.join(dir, 'Microsoft.CodeAnalysis.dll')) &&
    fs.existsSync(path.join(dir, 'Microsoft.CodeAnalysis.CSharp.dll'));
}

export function roslynDirFor(project) {
  const envDir = callerEnv('UNITYLAB_ROSLYN_DIR');
  if (hasRoslynDlls(envDir)) return envDir;
  const fromExe = (exe) => {
    if (!exe) return null;
    const dataDir = path.join(path.dirname(exe), 'Data');
    for (const sub of ['DotNetSdkRoslyn', path.join('Tools', 'Roslyn')]) {
      const d = path.join(dataDir, sub);
      if (hasRoslynDlls(d)) return d;
    }
    return null;
  };
  if (project) {
    try {
      const hit = fromExe(unityExe(project));
      if (hit) return hit;
    } catch (e) { debugSwallow('bridge-discovery.roslynDirFor.project', e); }
  }
  const hub = path.join(process.env.APPDATA || '', 'UnityHub');
  const roots = [];
  const secondary = readJson(path.join(hub, 'secondaryInstallPath.json'), '');
  if (typeof secondary === 'string' && secondary) roots.push(secondary);
  roots.push('C:\\Program Files\\Unity\\Hub\\Editor');
  const candidates = [];
  for (const r of roots) {
    if (!fs.existsSync(r)) continue;
    try {
      for (const v of fs.readdirSync(r)) {
        const hit = fromExe(path.join(r, v, 'Editor', 'Unity.exe'));
        if (hit) candidates.push({ ver: v, dir: hit });
      }
    } catch (e) { debugSwallow('bridge-discovery.roslynDirFor.scan', e); }
  }
  for (const e of readJson(path.join(hub, 'editors-v2.json'), {}).data || []) {
    const loc = [].concat(e.location || [])[0];
    const hit = fromExe(loc);
    if (hit) candidates.push({ ver: String(e.version || ''), dir: hit });
  }
  candidates.sort((a, b) => {
    const a6 = a.ver.startsWith('6000.') ? 1 : 0;
    const b6 = b.ver.startsWith('6000.') ? 1 : 0;
    if (a6 !== b6) return b6 - a6;
    return b.ver.localeCompare(a.ver, undefined, { numeric: true });
  });
  return candidates[0]?.dir || null;
}

export function unityProcesses(project, snapshot = null) {
  const junc = junctionEntry(project);
  return editorsForProject(project, { realPath: junc?.realPath || null, snapshot }) || [];
}

export function unityProcessesStrict(project, snapshot = null) {
  const junc = junctionEntry(project);
  return editorsForProject(project, { realPath: junc?.realPath || null, snapshot, allowNull: true });
}

export const unityRunning = (project) => unityProcesses(project).length > 0;

export async function unityDialogs(project) {
  try {
    return await listDialogs(unityProcesses(project).map((p) => p.pid));
  } catch (e) {
    debugSwallow('bridge-discovery.unityDialogs', e);
    return [];
  }
}
export const unityPids = (project) => unityProcesses(project).map((p) => p.pid);

export const stallMs = () => Math.max(500, Number(callerEnv('UNITYLAB_STALL_MS')) || 20000);
const PLAY_ENTER_CMDS = new Set(['cmd:play', 'cmd:playshot']);
const playStallMs = () => Math.max(stallMs(), Number(callerEnv('UNITYLAB_PLAY_STALL_MS')) || (callerEnv('UNITYLAB_STALL_MS') ? 0 : 180000));
export const lagLimitFor = (cmd) => (PLAY_ENTER_CMDS.has(cmd) ? playStallMs() : stallMs());
export const diagMs = () => Math.max(200, Number(callerEnv('UNITYLAB_DIAG_MS')) || 10000);
export const statusWaitMs = () => Math.min(2000, Math.max(400, Math.floor(stallMs() * 0.45)));

const fullStatsCache = new Map();
export function recentFullStats(project) {
  const file = path.join(dataDir(project), 'compile-log.jsonl');
  try {
    const st = fs.statSync(file);
    const cacheKey = `${st.size}:${Math.floor(st.mtimeMs)}`;
    const cached = fullStatsCache.get(file);
    if (cached && cached.key === cacheKey) return cached.val;
    const len = Math.min(st.size, 64 * 1024);
    const buf = Buffer.alloc(len);
    const fd = fs.openSync(file, 'r');
    try { fs.readSync(fd, buf, 0, len, st.size - len); } finally { fs.closeSync(fd); }
    let text = buf.toString('utf8');
    if (len < st.size) {
      const nl = text.indexOf('\n');
      if (nl >= 0) text = text.slice(nl + 1);
    }
    const fulls = [];
    for (const l of text.split(/\r?\n/)) {
      if (!l) continue;
      try {
        const e = JSON.parse(l);
        if (e.kind === 'full' && e.ms > 0) fulls.push(e);
      } catch (err) {
        debugSwallow('bridge-discovery.recentFullStats.line', err);
      }
    }
    const recent = fulls.slice(-7);
    const med = (arr) => {
      if (!arr.length) return null;
      const s = [...arr].sort((a, b) => a - b);
      return s[(s.length - 1) >> 1];
    };
    const val = {
      count: recent.length,
      fullMs: med(recent.map((e) => e.ms)),
      reloadMs: med(recent.map((e) => e.reloadMs).filter((x) => x > 0)),
    };
    fullStatsCache.set(file, { key: cacheKey, val });
    return val;
  } catch (e) {
    if (e?.code !== 'ENOENT') debugSwallow('bridge-discovery.recentFullStats', e);
    return { count: 0, fullMs: null, reloadMs: null };
  }
}

export function recentFullMs(project) {
  return recentFullStats(project).fullMs;
}

export function stallThresholds(project) {
  const hardMs = stallMs();
  if (callerEnv('UNITYLAB_STALL_MS')) {
    return { hardMs, compileMs: hardMs, reloadMs: hardMs, historyCount: 0, medianFullMs: null, medianReloadMs: null };
  }
  const st = recentFullStats(project);
  if (!st.fullMs) {
    return {
      hardMs,
      compileMs: Math.max(hardMs, Number(callerEnv('UNITYLAB_COMPILE_STALL_MS')) || 60000),
      reloadMs: Math.max(hardMs, Number(callerEnv('UNITYLAB_RELOAD_STALL_MS')) || 60000),
      historyCount: 0,
      medianFullMs: null,
      medianReloadMs: null,
    };
  }
  const compileMs = Number(callerEnv('UNITYLAB_COMPILE_STALL_MS')) || Math.min(180000, Math.max(20000, Math.round(st.fullMs * 3)));
  const reloadMs = Number(callerEnv('UNITYLAB_RELOAD_STALL_MS')) ||
    Math.min(180000, Math.max(20000, Math.round((st.reloadMs || st.fullMs) * 3), Math.round(st.fullMs * 2.5)));
  return { hardMs, compileMs, reloadMs, historyCount: st.count, medianFullMs: st.fullMs, medianReloadMs: st.reloadMs };
}

export const compileStallMs = (project) => stallThresholds(project).compileMs;
export const reloadStallMs = (project) => stallThresholds(project).reloadMs;

const NOISY_LOG_LINE = new RegExp([
  '^##utp:',
  '^\\(Filename: .* Line: -?\\d+\\)$',
  '^[-=*]{5,}$',
  '^\\[Licensing::',
  '^Curl error \\d+:',
  '^\\[UnityConnectServicesConfig\\]',
  '^\\[Subsystems\\] Discovering',
  '^(Total AssetImport time:|Asset Import parameters|RefreshInfo:|Memory Statistics:|\\[ALLOC_)',
  '^(UnityEngine|UnityEditor|System|Mono|UnityLab|PsAssistant\\.UI\\.Editor|EvalSnippet_|LabCodeEval)[\\w.<>`/+]*:[\\w.<>`]+\\s*\\(',
  '^A\\.[A-Za-z]{1,2}(?:/(?:<>c[\\w`]*|[A-Za-z]{1,2}))?:(?:[A-Za-z]{1,2}|<[^>]+>\\w*)\\s*\\(',
].join('|'));

export function resolveUnityLogFile(project, batchMode = null, procs = undefined) {
  const batchLog = path.join(dataDir(project), 'unity-batch.log');
  const editorLog = path.join(process.env.LOCALAPPDATA || '', 'Unity', 'Editor', 'Editor.log');
  let isBatch = batchMode;
  if (typeof isBatch !== 'boolean' && procs?.length) {
    isBatch = procs.some((p) => /\s-batchmode\b/i.test(p.cmd));
  }
  if (isBatch === true) return { file: batchLog, isEditorLog: false };
  if (isBatch === false) return { file: editorLog, isEditorLog: true };
  let bTime = 0, eTime = 0;
  try { bTime = fs.statSync(batchLog).mtimeMs; } catch (e) { if (e?.code !== 'ENOENT') debugSwallow('bridge-discovery.unityLogTail.statBatch', e); }
  try { eTime = fs.statSync(editorLog).mtimeMs; } catch (e) { if (e?.code !== 'ENOENT') debugSwallow('bridge-discovery.unityLogTail.statEditor', e); }
  return bTime >= eTime && bTime > 0 ? { file: batchLog, isEditorLog: false } : { file: editorLog, isEditorLog: true };
}

export function unityLogStat(project, batchMode = null, procs = undefined) {
  const { file, isEditorLog } = resolveUnityLogFile(project, batchMode, procs);
  try {
    const st = fs.statSync(file);
    if (isEditorLog && Date.now() - st.mtimeMs > 6 * 3600 * 1000) return null;
    return { file, size: st.size, mtimeMs: st.mtimeMs };
  } catch (e) {
    if (e?.code !== 'ENOENT') debugSwallow('bridge-discovery.unityLogStat', e);
    return null;
  }
}

const ACTIVE_WORK_LOG_RE = /(?:Start importing |Asset Pipeline Refresh|Updating Assets|Compiling shader|ScriptAssemblies|bee_backend|Building Player|BuildPlayer|BuildPipeline|Stripping assemblies|Packaging assets|Domain Reload|Reloading assemblies|Refreshing native plugins)/i;

export function isActiveWorkLog(lines) {
  if (!Array.isArray(lines) || !lines.length) return false;
  return lines.some((l) => ACTIVE_WORK_LOG_RE.test(String(l || '')));
}

export function unityLogTail(project, batchMode = null, maxLines = 5, procs = undefined) {
  const { file, isEditorLog } = resolveUnityLogFile(project, batchMode, procs);
  try {
    const st = fs.statSync(file);
    if (isEditorLog && Date.now() - st.mtimeMs > 6 * 3600 * 1000) return [];
    const fd = fs.openSync(file, 'r');
    const len = Math.min(st.size, 64 * 1024);
    const buf = Buffer.alloc(len);
    try { fs.readSync(fd, buf, 0, len, st.size - len); } finally { fs.closeSync(fd); }
    let rawLines = buf.toString('utf8').split(/\r?\n/);
    if (len < st.size && rawLines.length > 1) rawLines = rawLines.slice(1);
    const meaningful = [];
    const fallback = [];
    for (const raw of rawLines) {
      const trimmed = raw.trim();
      if (!trimmed || /^##utp:/.test(trimmed)) continue;
      if (!fallback.length || fallback[fallback.length - 1] !== trimmed) fallback.push(trimmed);
      if (raw.startsWith('\t') || NOISY_LOG_LINE.test(trimmed)) continue;
      if (!meaningful.length || meaningful[meaningful.length - 1] !== trimmed) meaningful.push(trimmed);
    }
    const chosen = meaningful.length ? meaningful : fallback;
    return chosen.slice(-maxLines).map((l) => l.slice(0, 200));
  } catch (e) {
    if (e?.code !== 'ENOENT') debugSwallow('bridge-discovery.unityLogTail', e);
    return [];
  }
}

export function formatStallReason(diag) {
  const sec = Math.round((diag.waitedMs || 0) / 100) / 10;
  if (diag.unityAlive === false) {
    return `Unity is no longer running for this project (exited or crashed after ${sec}s during ${diag.phase}): start headless Unity with unity_up (CLI: up) or inspect Library/UnityLab/unity-batch.log`;
  }
  if (diag.dialogs?.length) {
    return `Unity's main thread is blocked by a modal dialog (${diag.dialogs.join(' · ')}) after ${sec}s: press a button with unity_dialog {action: "press", button: "<label>"} (CLI: dialog --press <label>), or ask the user`;
  }
  if (diag.isPlaying && (diag.compileDeferred || (diag.isCompiling && diag.compileDeferred === undefined))) {
    return 'Unity is in Play mode and deferring script compilation until Play stops ("Recompile After Finished Playing"): stop Play first or call unity_compile with restartPlay: true (CLI: compile --restart-play; game state is lost)';
  }
  if (diag.willChangePlaymode) {
    return `Unity has been stuck entering or exiting Play mode for ${sec}s: check for a blocking loop in Awake/OnEnable/OnDisable, check unity_dialog, or restart headless Unity`;
  }
  if (diag.portState === 'refused') {
    const typ = diag.recentReloadMs ? ` (typical reload ~${Math.round(diag.recentReloadMs / 100) / 10}s)` : '';
    return `Unity's bridge port stayed closed for ${sec}s during domain reload${typ} (Unity process is alive): an [InitializeOnLoad] callback or native plugin may be hanging, or check unity_dialog / Editor log`;
  }
  const buildLine = (diag.logTail || []).slice().reverse().find((l) => /Building Player|BuildPlayer|BuildPipeline|Compiling shader variants|Stripping assemblies|Packaging assets/i.test(l));
  const importLine = (diag.logTail || []).slice().reverse().find((l) => /Start importing /i.test(l));
  const unfocusedRelevant = diag.isFocused === false && diag.batchMode === false &&
    !!(diag.isPlaying || diag.isCompiling || (diag.mainThreadLagMs ?? 0) >= Math.min(2000, stallMs()));
  const tags = [
    diag.progressDialogs?.length && `progress: ${diag.progressDialogs.join(' · ')}`,
    buildLine && `building player: ${buildLine.slice(0, 100)}`,
    diag.currentCommand && `running ${diag.currentCommand}`,
    diag.isUpdating ? 'isUpdating: importing assets' : (importLine ? 'importing assets' : null),
    diag.isCompiling && 'isCompiling',
    diag.isCompiling && diag.recentFullMs && `typical full compile ~${Math.round(diag.recentFullMs / 100) / 10}s`,
    diag.isPlaying && 'isPlaying',
    diag.autoRefreshHeld && 'autoRefreshHeld',
    unfocusedRelevant && 'window unfocused',
    diag.pendingCommands > 0 && `${diag.pendingCommands} queued command(s)`,
  ].filter(Boolean).join(', ');
  if ((diag.mainThreadLagMs ?? 0) >= Math.min(2000, stallMs()) || diag.portState === 'http-timeout') {
    const lagSec = Math.round((diag.mainThreadLagMs || diag.waitedMs || 0) / 100) / 10;
    return `Unity's main thread has not ticked for ${lagSec}s during ${diag.phase}${tags ? ` (${tags})` : ''}: check open dialogs with unity_dialog, wait if a heavy asset import is running, or inspect/focus the Unity Editor`;
  }
  return `Unity made no progress for ${sec}s during ${diag.phase}${tags ? ` (${tags})` : ''}: ${diag.isPlaying ? 'stop Play mode or pass restartPlay: true' : unfocusedRelevant ? 'check Console errors (unity_logs), open dialogs (unity_dialog), or focus the Editor' : 'check Console errors (unity_logs) or open dialogs (unity_dialog)'}`;
}

export function withLogTail(text, diag) {
  if (!diag?.logTail?.length || !text || text.includes('Unity log tail:')) return text;
  return `${text}\n  Unity log tail:\n${diag.logTail.map((l) => '    | ' + l).join('\n')}`;
}
