// Kiểm tra dây nối hỏng ở mức file (không cần mở Unity) ngay trong lượt compile:
//   1. File .cs bị xóa hoặc đổi tên làm mất / đổi GUID trong .meta trong khi scene / prefab / asset còn giữ GUID cũ.
//   2. Lớp MonoBehaviour / ScriptableObject khai báo tên khác tên file .cs (Unity không gắn / serialize được).
//   3. Field serialize (public hoặc [SerializeField], không static/const/readonly/[NonSerialized]) bị xóa hoặc đổi tên mà thiếu
//      [FormerlySerializedAs("oldName")] trong khi scene / prefab / asset còn lưu dữ liệu dưới tên cũ.
//
// Tốc độ mục tiêu (BRIEF.md):
//   - Lượt compile bình thường (không xóa / đổi tên script, lớp, field serialize): <= 2 ms (tận dụng csDisk đã quét sẵn của compile
//     hoặc fs.watch trong tiến trình giữ sống, chỉ phân tích lại đúng file .cs vừa sửa).
//   - Lượt có xóa script / đổi tên field serialize: <= 150 ms trên project cỡ large project (~1.000 script, ~5.000 file YAML) nhờ
//     chỉ mục GUID lưu trong Library/UnityLab/refcheck-yaml.json cập nhật theo mtime thư mục + fs.watch.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { debugSwallow } from './debug-log.mjs';

const SKIP_DIRS = new Set(['UnityLab', 'LabCode.PsdUiBridge', 'Library', 'Temp', 'Logs', 'obj', '.git', 'Builds', 'Build']);
const YAML_EXT = /\.(unity|prefab|asset|controller|playable|preset)$/i;
const MAX_YAML_CACHE = 256;
const GUID_RE = /\bguid:\s*([0-9a-f]{32})\b/g;
const META_GUID_RE = /^guid:\s*([0-9a-f]{32})\b/m;

// Các lớp nền của Unity mà lớp con được Unity serialize thành MonoBehaviour / ScriptableObject
const UNITY_RUNTIME_BASES = new Set([
  'MonoBehaviour', 'UnityEngine.MonoBehaviour',
  'ScriptableObject', 'UnityEngine.ScriptableObject',
  'NetworkBehaviour', 'Unity.Netcode.NetworkBehaviour', 'Mirror.NetworkBehaviour', 'MonoBehaviourPun', 'MonoBehaviourPunCallbacks',
  'UIBehaviour', 'UnityEngine.EventSystems.UIBehaviour',
  'Selectable', 'UnityEngine.UI.Selectable', 'Button', 'UnityEngine.UI.Button', 'Toggle', 'UnityEngine.UI.Toggle',
  'Graphic', 'MaskableGraphic', 'StateMachineBehaviour', 'UnityEngine.StateMachineBehaviour',
  'PlayableAsset', 'PlayableBehaviour', 'VolumeComponent',
  'CinemachineComponentBase', 'CinemachineExtension',
  'SerializedMonoBehaviour', 'SerializedScriptableObject',
]);

// Lớp chỉ dùng cho Editor: không bắt buộc tên lớp trùng tên file như runtime MonoBehaviour / ScriptableObject
const UNITY_EDITOR_BASES = new Set([
  'Editor', 'UnityEditor.Editor',
  'EditorWindow', 'UnityEditor.EditorWindow',
  'ScriptableWizard', 'UnityEditor.ScriptableWizard',
  'ScriptedImporter', 'AssetPostprocessor', 'PropertyDrawer', 'DecoratorDrawer',
]);

const memState = new Map(); // normProj -> { scripts, dirStamps, watched }
const memYaml = new Map();  // normProj -> { files, dirs, scenes, byGuid, watchedSinceLoad }
const watchers = new Map(); // normProj -> { ws, dirtyCs: Set, dirtyYaml: Set, ready: bool, junctionFallback: bool, hadError: bool }
const pendingWrites = new Map(); // normProj -> { timer, file, data }
const saveGen = new Map(); // normFileLower -> monotonic generation
const saveQueue = new Map(); // normFileLower -> serialized async write promise
const SCRIPT_CACHE_VERSION = 2;

const stripWinLongPrefix = (raw) => {
  const s = String(raw || '');
  if (s.startsWith('\\\\?\\UNC\\') || s.startsWith('//?/UNC/')) return '\\\\' + s.slice(8);
  if (s.startsWith('\\\\?\\') || s.startsWith('//?/')) return s.slice(4);
  return s;
};

const normSlash = (p) => {
  const s = path.resolve(stripWinLongPrefix(p)).replace(/\\/g, '/').replace(/\/+$/, '');
  return process.platform === 'win32' ? s.replace(/^[a-z]:/, (m) => m.toUpperCase()) : s;
};

function isUnderSlashDir(targetLower, dirLower) {
  if (!targetLower || !dirLower) return false;
  const d = dirLower.replace(/\/+$/, '');
  return targetLower === d || targetLower.startsWith(d + '/');
}

function realSlashLower(absPath) {
  try {
    return stripWinLongPrefix(fs.realpathSync.native(stripWinLongPrefix(absPath)))
      .replace(/\\/g, '/')
      .replace(/\/+$/, '')
      .toLowerCase();
  } catch {
    return normSlash(absPath).toLowerCase();
  }
}

// Chỉ bật fs.watch trong tiến trình sống lâu (cliserve / MCP); CLI chạy trực tiếp dùng đường mtime, không mở handle watch.
let watchersEnabled = false;
export const DEFAULT_WATCH_FUSE_MAX_PER_SEC = 2000;
let watchFuseMaxPerSec = Number(process.env.UNITYLAB_WATCH_FUSE_PER_SEC) > 0
  ? Number(process.env.UNITYLAB_WATCH_FUSE_PER_SEC)
  : DEFAULT_WATCH_FUSE_MAX_PER_SEC;
let healthTimer = null;
const HEALTH_POLL_MS = 1000;
const CALLBACK_EXIST_CHECK_MS = 200;
const unwatchableCache = new Map(); // normProj -> { reason, at }
const UNWATCHABLE_TTL_MS = 5000;
const stopWatcherHooks = new Set();

export function onStopWatchers(fn) {
  if (typeof fn === 'function') stopWatcherHooks.add(fn);
}

export function enableRefWatchers(on = true, { maxEventsPerSec } = {}) {
  watchersEnabled = !!on;
  if (Number(maxEventsPerSec) > 0) watchFuseMaxPerSec = Number(maxEventsPerSec);
  if (!watchersEnabled) stopRefWatchers();
  return watchersEnabled;
}

export function isRefWatchersEnabled() {
  return watchersEnabled;
}

function defaultDataDir(project) {
  const now = path.join(project, 'Library', 'UnityLab');
  const old = path.join(project, 'Library', 'PsdUiBridge');
  if (fs.existsSync(path.join(now, 'bridge.json')) || !fs.existsSync(path.join(old, 'bridge.json'))) return now;
  return old;
}

function readJsonSafe(file, fallback = null) {
  try { return JSON.parse(fs.readFileSync(file, 'utf8').replace(/^\uFEFF/, '')); }
  catch { return fallback; }
}

const saveKeyOf = (file) => normSlash(file).toLowerCase();
function bumpSaveGen(file) {
  const k = saveKeyOf(file);
  const g = (saveGen.get(k) || 0) + 1;
  saveGen.set(k, g);
  return { k, g };
}

function writeJsonSafe(file, data) {
  // Tăng generation và hủy ghi nền trễ của cùng file để bản ghi nền cũ không đè bản ghi đồng bộ mới hơn
  const { k: fKey } = bumpSaveGen(file);
  for (const [k, p] of pendingWrites.entries()) {
    if (saveKeyOf(p.file) === fKey) {
      clearTimeout(p.timer);
      pendingWrites.delete(k);
    }
  }
  try {
    fs.mkdirSync(path.dirname(file), { recursive: true });
    const tmp = `${file}.tmp-${process.pid}-${Date.now()}-${Math.random().toString(36).slice(2, 7)}`;
    const json = JSON.stringify(data);
    fs.writeFileSync(tmp, json);
    try { fs.renameSync(tmp, file); }
    catch { fs.writeFileSync(file, json); try { fs.unlinkSync(tmp); } catch (e) { debugSwallow('refcheck:unlink-tmp', e); } }
    if (data && typeof data === 'object') {
      try { data._fileMtime = Math.floor(fs.statSync(file).mtimeMs); } catch (e) { debugSwallow('refcheck:stat-cache', e); }
    }
  } catch (e) { debugSwallow('refcheck:write-cache', e); }
}

function scheduleJsonSave(projNorm, file, data) {
  const prev = pendingWrites.get(projNorm);
  if (prev?.timer) clearTimeout(prev.timer);
  const { k: fKey, g: gen } = bumpSaveGen(file);
  const timer = setTimeout(() => {
    pendingWrites.delete(projNorm);
    if (saveGen.get(fKey) !== gen || !fs.existsSync(projNorm)) return;
    const prevQ = saveQueue.get(fKey) || Promise.resolve();
    const nextQ = prevQ.then(async () => {
      if (saveGen.get(fKey) !== gen || !fs.existsSync(projNorm)) return;
      const json = JSON.stringify(data);
      const tmp = `${file}.tmp-${process.pid}-${Date.now()}-${Math.random().toString(36).slice(2, 7)}-bg`;
      try {
        await fs.promises.mkdir(path.dirname(file), { recursive: true });
        if (saveGen.get(fKey) !== gen || !fs.existsSync(projNorm)) return;
        await fs.promises.writeFile(tmp, json);
        if (saveGen.get(fKey) !== gen || !fs.existsSync(projNorm)) {
          await fs.promises.unlink(tmp).catch((e) => debugSwallow('refcheck:unlink-stale-tmp', e));
          return;
        }
        try {
          await fs.promises.rename(tmp, file);
        } catch {
          if (saveGen.get(fKey) !== gen || !fs.existsSync(projNorm)) {
            await fs.promises.unlink(tmp).catch((e) => debugSwallow('refcheck:unlink-stale-tmp', e));
            return;
          }
          await fs.promises.writeFile(file, json);
          await fs.promises.unlink(tmp).catch((e) => debugSwallow('refcheck:unlink-fallback-tmp', e));
        }
        if (saveGen.get(fKey) !== gen) return;
        const st = await fs.promises.stat(file);
        if (saveGen.get(fKey) === gen && data && typeof data === 'object' && memState.get(projNorm) === data) {
          data._fileMtime = Math.floor(st.mtimeMs);
        }
      } catch (err) {
        debugSwallow('refcheck:save-async', err);
        await fs.promises.unlink(tmp).catch((e) => debugSwallow('refcheck:unlink-err-tmp', e));
      }
    });
    saveQueue.set(fKey, nextQ);
  }, 25);
  timer.unref?.();
  pendingWrites.set(projNorm, { timer, file, data });
}

function isReparsePath(absPath) {
  try {
    const clean = stripWinLongPrefix(absPath);
    if (fs.lstatSync(clean).isSymbolicLink()) return true;
    const real = stripWinLongPrefix(fs.realpathSync.native(clean)).replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase();
    const resolved = path.resolve(clean).replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase();
    return real !== resolved;
  } catch {
    return false;
  }
}

function unityLabHomesLower() {
  const out = new Set();
  if (process.env.UNITYLAB_HOME) out.add(normSlash(process.env.UNITYLAB_HOME).toLowerCase());
  const localApp = process.env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local');
  if (localApp) out.add(normSlash(path.join(localApp, 'UnityLab')).toLowerCase());
  return [...out];
}

// Phát hiện worktree phụ của git mà không cần gọi git.exe: trong linked worktree, .git là file "gitdir: <path>"
function findLinkedGitCommonLower(startDir) {
  let cur = path.resolve(stripWinLongPrefix(startDir));
  for (let depth = 0; depth < 8; depth++) {
    const dotGit = path.join(cur, '.git');
    try {
      const st = fs.lstatSync(dotGit);
      if (st.isFile()) {
        const txt = fs.readFileSync(dotGit, 'utf8');
        const m = /^gitdir:\s*(.+)$/m.exec(txt);
        if (!m) return null;
        const gitDir = path.resolve(cur, m[1].trim());
        const commonFile = path.join(gitDir, 'commondir');
        const commonRel = fs.existsSync(commonFile) ? fs.readFileSync(commonFile, 'utf8').trim() : '../..';
        return normSlash(path.resolve(gitDir, commonRel)).toLowerCase();
      }
      if (st.isDirectory()) return null;
    } catch (e) { debugSwallow('refcheck:git-common', e); }
    const parent = path.dirname(cur);
    if (parent === cur) break;
    cur = parent;
  }
  return null;
}

// Lý do không được mở fs.watch trên project (spares, templates, worker, lab, junction chưa chốt về đường dẫn thật...)
export function unwatchableRefReason(project) {
  if (!project) return 'empty-project';
  const projNorm = normSlash(project);
  const now = Date.now();
  const cached = unwatchableCache.get(projNorm);
  if (cached && now - cached.at < UNWATCHABLE_TTL_MS && fs.existsSync(projNorm) === (cached.reason !== 'missing')) {
    return cached.reason;
  }
  const res = computeUnwatchableRefReason(projNorm);
  if (unwatchableCache.size > 64) unwatchableCache.clear();
  unwatchableCache.set(projNorm, { reason: res, at: now });
  return res;
}

function computeUnwatchableRefReason(projNorm) {
  if (!fs.existsSync(projNorm)) return 'missing';
  if (isReparsePath(projNorm)) return 'reparse-root';

  const projLower = projNorm.toLowerCase();
  const realLower = realSlashLower(projNorm);
  const homes = unityLabHomesLower();

  for (const h of homes) {
    if (isUnderSlashDir(projLower, `${h}/spares`) || isUnderSlashDir(realLower, `${h}/spares`)) return 'spares';
    if (isUnderSlashDir(projLower, `${h}/templates`) || isUnderSlashDir(realLower, `${h}/templates`)) return 'templates';
    if (isUnderSlashDir(projLower, `${h}/workers`) || isUnderSlashDir(realLower, `${h}/workers`)) return 'worker';
  }
  if (process.env.UNITYLAB_WORKERS) {
    const wRoot = normSlash(process.env.UNITYLAB_WORKERS).toLowerCase();
    if (isUnderSlashDir(projLower, wRoot) || isUnderSlashDir(realLower, wRoot)) return 'worker';
  }

  if (fs.existsSync(path.join(projNorm, 'UnityLabWorker.json'))) return 'worker';
  if (fs.existsSync(path.join(projNorm, 'Library', 'UnityLab', 'spare-warming.flag'))) return 'spares';
  if (fs.existsSync(path.join(projNorm, 'Library', 'UnityLab', 'template-meta.json'))) return 'templates';
  if (fs.existsSync(path.join(projNorm, 'Library', 'UnityLab', 'lab'))) return 'lab';

  for (const sub of ['Assets', 'Packages']) {
    const subAbs = path.join(projNorm, sub);
    if (fs.existsSync(subAbs) && isReparsePath(subAbs)) return 'reparse-sub';
  }

  for (const h of homes) {
    const openSpares = readJsonSafe(path.join(h, 'open-spares.json'), null);
    if (openSpares && typeof openSpares === 'object') {
      for (const idle of Object.values(openSpares.idle || {})) {
        if (!idle?.realPath) continue;
        const rp = normSlash(idle.realPath).toLowerCase();
        if (projLower === rp || realLower === rp) return 'open-spare';
      }
      for (const j of Object.values(openSpares.junctions || {})) {
        const jp = j?.project ? normSlash(j.project).toLowerCase() : '';
        const rp = j?.realPath ? normSlash(j.realPath).toLowerCase() : '';
        if ((jp && (projLower === jp || realLower === jp)) || (rp && (projLower === rp || realLower === rp))) {
          return 'open-spare';
        }
      }
    }

    const labs = readJsonSafe(path.join(h, 'labs.json'), null);
    if (labs && typeof labs === 'object') {
      const entries = Object.values(labs);
      if (entries.length > 0) {
        for (const e of entries) {
          const labLower = e?.lab ? normSlash(e.lab).toLowerCase() : '';
          const labTopLower = e?.labTop ? normSlash(e.labTop).toLowerCase() : '';
          if ((labLower && (projLower === labLower || realLower === labLower)) ||
              (labTopLower && (isUnderSlashDir(projLower, labTopLower) || isUnderSlashDir(realLower, labTopLower)))) {
            return 'lab';
          }
        }
        const linkedCommon = findLinkedGitCommonLower(projNorm);
        if (linkedCommon) {
          for (const e of entries) {
            const ec = e?.common ? normSlash(e.common).toLowerCase() : '';
            if (ec && ec === linkedCommon) return 'lab-session';
          }
        }
      }
    }
  }

  return null;
}

export function canWatchRefProject(project) {
  return unwatchableRefReason(project) === null;
}

function hasActiveWatchers() {
  for (const w of watchers.values()) {
    if (w.ready && w.ws.length > 0) return true;
  }
  return false;
}

function syncHealthTimer() {
  if (hasActiveWatchers()) {
    if (!healthTimer) {
      healthTimer = setInterval(() => {
        for (const w of watchers.values()) {
          if (!w.ready || w.ws.length === 0) continue;
          if (!w.checkAlive()) w.drop('missing-or-reparse');
        }
        if (!hasActiveWatchers() && healthTimer) {
          clearInterval(healthTimer);
          healthTimer = null;
        }
      }, HEALTH_POLL_MS);
      healthTimer.unref?.();
    }
  } else if (healthTimer) {
    clearInterval(healthTimer);
    healthTimer = null;
  }
}

// Theo dõi thay đổi file bằng fs.watch CHỈ trong tiến trình giữ sống (cliserve / MCP) và CHỈ trên project thật.
// Khi thư mục gốc bị xóa / đổi tên / tráo thành junction, callback nhận rename gốc hoặc rel rỗng, hoặc quá ngưỡng sự kiện/giây (cầu chì),
// đóng ngay mọi handle fs.watch và lùi vĩnh viễn về đường kiểm mtime thư mục để không bao giờ kẹt vòng lặp ReadDirectoryChangesW.
function ensureWatcher(projNorm) {
  if (!watchersEnabled) {
    return {
      ws: [],
      subs: [],
      dirtyCs: new Set(),
      dirtyYaml: new Set(),
      ready: false,
      disabled: true,
      junctionFallback: false,
      hadError: false,
      fuseTripped: false,
      closedReason: null,
      excludedReason: 'disabled',
    };
  }

  let w = watchers.get(projNorm);
  if (w) {
    if (w.ready && w.ws.length > 0 && (!w.checkAlive() || unwatchableRefReason(projNorm))) {
      w.drop('missing-or-reparse');
      return w;
    }
    if (!w.ready && w.excludedReason && !w.closedReason && !w.fuseTripped && !w.hadError && !unwatchableRefReason(projNorm)) {
      watchers.delete(projNorm);
    } else {
      return w;
    }
  }

  const excluded = unwatchableRefReason(projNorm);
  w = {
    projNorm,
    realRootLower: realSlashLower(projNorm),
    ws: [],
    subs: [],
    dirtyCs: new Set(),
    dirtyYaml: new Set(),
    ready: false,
    disabled: false,
    junctionFallback: false,
    hadError: false,
    fuseTripped: false,
    fuseLogged: false,
    closedReason: null,
    excludedReason: excluded,
    windowStartMs: 0,
    windowEvents: 0,
    lastRootCheckMs: performance.now(),
    checkAlive: () => true,
    drop: () => {},
  };

  const dropWatchers = (reason = 'closed', isErr = false) => {
    w.ready = false;
    if (isErr) w.hadError = true;
    if (!w.closedReason) w.closedReason = reason;
    w.dirtyCs.clear();
    w.dirtyYaml.clear();
    const prevWs = w.ws;
    w.ws = [];
    for (const x of prevWs) { try { x.close(); } catch (e) { debugSwallow('refcheck:close-watcher', e); } }
    const ms = memState.get(projNorm);
    if (ms) ms.watched = false;
    const my = memYaml.get(projNorm);
    if (my) my.watchedSinceLoad = false;
    syncHealthTimer();
  };
  w.drop = dropWatchers;

  if (excluded) {
    w.junctionFallback =
      excluded === 'reparse-root' ||
      excluded === 'reparse-sub' ||
      excluded === 'worker' ||
      excluded === 'open-spare';
    watchers.set(projNorm, w);
    return w;
  }

  w.checkAlive = () => {
    if (!fs.existsSync(projNorm) || isReparsePath(projNorm)) return false;
    for (const s of w.subs) {
      try {
        if (!fs.existsSync(s.abs) || isReparsePath(s.abs)) return false;
        if (s.initIno) {
          const st = fs.statSync(s.abs, { bigint: true });
          if (st.ino && st.ino !== s.initIno) return false;
        }
      } catch {
        return false;
      }
    }
    return true;
  };

  const projLower = projNorm.toLowerCase();
  const projBaseLower = path.basename(projNorm).toLowerCase();

  for (const sub of ['Assets', 'Packages']) {
    const abs = path.join(projNorm, sub);
    if (!fs.existsSync(abs)) continue;
    if (isReparsePath(abs)) {
      w.junctionFallback = true;
      w.excludedReason = 'reparse-sub';
      dropWatchers('reparse-sub', false);
      watchers.set(projNorm, w);
      return w;
    }
    let initIno = 0n;
    try {
      initIno = fs.statSync(abs, { bigint: true }).ino || 0n;
    } catch {
      dropWatchers('stat-error', true);
      watchers.set(projNorm, w);
      return w;
    }
    const absSlashLower = abs.replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase();
    const subLower = sub.toLowerCase();
    try {
      const watcher = fs.watch(abs, { recursive: true }, (eventType, rawRel) => {
        if (!w.ready) return;

        const nowMs = performance.now();
        if (nowMs - w.windowStartMs >= 1000) {
          w.windowStartMs = nowMs;
          w.windowEvents = 1;
        } else {
          w.windowEvents++;
          if (w.windowEvents > watchFuseMaxPerSec) {
            w.fuseTripped = true;
            dropWatchers('rate-limit', true);
            if (!w.fuseLogged) {
              w.fuseLogged = true;
              console.error(`[refcheck] Closed fs.watch on ${projNorm} after exceeding ${watchFuseMaxPerSec} events/s; falling back to mtime.`);
            }
            return;
          }
        }

        if (!rawRel) {
          dropWatchers('empty-rel');
          return;
        }

        const rawStr = String(rawRel);
        const hasLongPrefix = rawStr.startsWith('\\\\?\\') || rawStr.startsWith('//?/');
        const relClean = stripWinLongPrefix(rawStr).replace(/\\/g, '/').replace(/\/+$/, '');
        const relLower = relClean.toLowerCase();
        if (
          !relClean ||
          hasLongPrefix ||
          relClean === '.' ||
          relClean === '..' ||
          relClean.startsWith('../') ||
          relClean.startsWith('/') ||
          /^[a-z]:($|\/)/i.test(relClean) ||
          (eventType === 'rename' && (relLower === absSlashLower || relLower === projLower))
        ) {
          dropWatchers('root-rename');
          return;
        }

        const suspiciousRootName = eventType === 'rename' && (relLower === subLower || relLower === projBaseLower);
        if (suspiciousRootName || nowMs - w.lastRootCheckMs >= CALLBACK_EXIST_CHECK_MS) {
          w.lastRootCheckMs = nowMs;
          if (!w.checkAlive()) {
            dropWatchers('missing-root');
            return;
          }
        }

        const fullRel = `${sub}/${relClean}`;
        if (fullRel.endsWith('.cs') || fullRel.endsWith('.cs.meta')) {
          w.dirtyCs.add(fullRel.endsWith('.meta') ? fullRel.slice(0, -5) : fullRel);
        } else if (YAML_EXT.test(fullRel)) {
          w.dirtyYaml.add(fullRel);
        } else if (eventType === 'rename' && !/\.(meta|png|jpe?g|tga|psd|wav|mp3|ogg|fbx|obj|mat|anim|controller|shader|cginc|hlsl|json|txt|xml|bytes|dll|ttf|otf)$/i.test(fullRel)) {
          // Đổi tên / di chuyển cả thư mục: bỏ cờ watched để lượt tới quét mtime thư mục nhận đủ .cs / YAML bên trong
          let maybeDir = false;
          try {
            const absTarget = `${projNorm}/${fullRel}`;
            maybeDir = !fs.existsSync(absTarget) || fs.statSync(absTarget).isDirectory();
          } catch { maybeDir = true; }
          if (maybeDir) {
            const ms = memState.get(projNorm);
            if (ms) ms.watched = false;
            const my = memYaml.get(projNorm);
            if (my) my.watchedSinceLoad = false;
          }
        }
      });
      watcher.on('error', () => dropWatchers('watch-error', true));
      watcher.unref?.();
      w.subs.push({ sub, abs, initIno });
      w.ws.push(watcher);
    } catch {
      dropWatchers('open-error', true);
      watchers.set(projNorm, w);
      return w;
    }
  }
  w.ready = w.ws.length > 0;
  watchers.set(projNorm, w);
  syncHealthTimer();
  return w;
}

export function inspectRefWatcher(project) {
  const key = normSlash(project);
  const w = watchers.get(key);
  return {
    enabled: watchersEnabled,
    tracked: !!w,
    ready: !!w?.ready,
    watcherCount: w ? w.ws.length : 0,
    junctionFallback: !!w?.junctionFallback,
    hadError: !!w?.hadError,
    fuseTripped: !!w?.fuseTripped,
    closedReason: w?.closedReason || null,
    excludedReason: w?.excludedReason || (watchersEnabled ? null : 'disabled'),
  };
}

function matchesProjectTarget(entryKey, entryRealLower, targetLower, targetRealLower) {
  const kLower = entryKey.toLowerCase();
  if (isUnderSlashDir(kLower, targetLower) || isUnderSlashDir(kLower, targetRealLower)) return true;
  if (entryRealLower && (isUnderSlashDir(entryRealLower, targetLower) || isUnderSlashDir(entryRealLower, targetRealLower))) return true;
  return false;
}

export function stopRefWatchers(project) {
  for (const fn of stopWatcherHooks) {
    try { fn(project); } catch (e) { debugSwallow('refcheck:stop-hook', e); }
  }
  const targetLower = project ? normSlash(project).toLowerCase() : null;
  const targetRealLower = project ? realSlashLower(project) : null;
  for (const [fKey, g] of saveGen.entries()) {
    if (!targetLower || isUnderSlashDir(fKey, targetLower) || isUnderSlashDir(fKey, targetRealLower)) {
      saveGen.set(fKey, g + 1);
    }
  }
  for (const [k, p] of pendingWrites.entries()) {
    if (targetLower && !matchesProjectTarget(k, null, targetLower, targetRealLower)) continue;
    clearTimeout(p.timer);
    pendingWrites.delete(k);
    if (fs.existsSync(k)) writeJsonSafe(p.file, p.data);
  }
  for (const [k, w] of watchers.entries()) {
    if (targetLower && !matchesProjectTarget(k, w.realRootLower, targetLower, targetRealLower)) continue;
    w.ready = false;
    const prevWs = w.ws;
    w.ws = [];
    for (const x of prevWs) { try { x.close(); } catch (e) { debugSwallow('refcheck:stop-close-watcher', e); } }
    if (targetLower) {
      memState.delete(k);
      memYaml.delete(k);
    } else {
      const ms = memState.get(k);
      if (ms) ms.watched = false;
      const my = memYaml.get(k);
      if (my) my.watchedSinceLoad = false;
    }
    unwatchableCache.delete(k);
    watchers.delete(k);
  }
  if (!targetLower) unwatchableCache.clear();
  syncHealthTimer();
}

try {
  process.once('exit', () => {
    try { stopRefWatchers(); } catch (e) { debugSwallow('refcheck:exit-stop', e); }
  });
} catch (e) { debugSwallow('refcheck:exit-hook', e); }

// ---------- Bộ phân tích C# gọn nhẹ (token hóa 1 lượt, hỗ trợ #if/#else, chuỗi raw / nội suy lồng {...}, partial, nested, [field: SerializeField]) ----------

function skipInterpolationHole(src, j, n) {
  let depth = 1, pDepth = 0, sDepth = 0, ternary = 0;
  while (j < n && depth > 0) {
    const c = src.charCodeAt(j);
    if (c <= 32 || c === 0xFEFF) { j++; continue; }
    if (c === 47 /* / */ && j + 1 < n) {
      const nx = src.charCodeAt(j + 1);
      if (nx === 47) { j += 2; while (j < n && src.charCodeAt(j) !== 10) j++; continue; }
      if (nx === 42) {
        j += 2;
        while (j + 1 < n && !(src.charCodeAt(j) === 42 && src.charCodeAt(j + 1) === 47)) j++;
        j = Math.min(n, j + 2);
        continue;
      }
    }
    if (c === 34 || c === 36 || c === 64) {
      const sub = consumeStringLiteral(src, j, n);
      if (sub) { j = sub.nextIdx; continue; }
    }
    if (c === 39 /* ' */) {
      j++;
      while (j < n) {
        if (src.charCodeAt(j) === 92) { j += 2; continue; }
        if (src.charCodeAt(j) === 39) { j++; break; }
        j++;
      }
      continue;
    }
    if (c === 40 /* ( */) { pDepth++; j++; continue; }
    if (c === 41 /* ) */) { pDepth = Math.max(0, pDepth - 1); j++; continue; }
    if (c === 91 /* [ */) { sDepth++; j++; continue; }
    if (c === 93 /* ] */) { sDepth = Math.max(0, sDepth - 1); j++; continue; }
    if (c === 63 /* ? */ && depth === 1 && pDepth === 0 && sDepth === 0) {
      const nx = src.charCodeAt(j + 1);
      if (nx !== 63 && nx !== 46) ternary++;
      j++;
      continue;
    }
    if (c === 58 /* : */ && depth === 1 && pDepth === 0 && sDepth === 0) {
      if (ternary > 0) { ternary--; j++; continue; }
      // Đặc tả định dạng (:0.00, :yyyy//MM/dd) chạy thẳng tới dấu '}' đóng lỗ nội suy
      j++;
      while (j < n) {
        if (src.charCodeAt(j) === 125 /* } */) {
          if (src.charCodeAt(j + 1) === 125) { j += 2; continue; }
          return j + 1;
        }
        j++;
      }
      return n;
    }
    if (c === 123 /* { */) { depth++; j++; continue; }
    if (c === 125 /* } */) {
      depth--;
      j++;
      if (depth === 0) return j;
      continue;
    }
    j++;
  }
  return j;
}

function consumeStringLiteral(src, i, n) {
  let p = i;
  let dollars = 0;
  let verbatim = false;
  while (p < n) {
    const c = src.charCodeAt(p);
    if (c === 36 /* $ */) { dollars++; p++; }
    else if (c === 64 /* @ */ && !verbatim) { verbatim = true; p++; }
    else break;
  }
  if (p >= n || src.charCodeAt(p) !== 34 /* " */) return null;

  let q = 0;
  while (p + q < n && src.charCodeAt(p + q) === 34) q++;

  // Raw string literal C# 11+: """...""", """"..."""", $"""...""", $$"""...""" (không có '@')
  if (!verbatim && q >= 3) {
    let j = p + q;
    while (j < n) {
      if (src.charCodeAt(j) === 34) {
        let run = 0;
        while (j + run < n && src.charCodeAt(j + run) === 34) run++;
        if (run >= q) {
          const val = dollars === 0 ? src.slice(p + q, j + (run - q)) : '';
          return { val, nextIdx: j + run };
        }
        j += run;
      } else {
        j++;
      }
    }
    return { val: '', nextIdx: n };
  }

  // Chuỗi thường "...", nguyên văn @"...", và nội suy $"..." / $@"..." / @$"..."
  const interpolated = dollars > 0;
  let j = p + 1;
  let val = '';
  while (j < n) {
    const c = src.charCodeAt(j);
    if (!verbatim && c === 92 /* \ */) {
      val += src[j + 1] || '';
      j += 2;
      continue;
    }
    if (interpolated && c === 123 /* { */) {
      if (src.charCodeAt(j + 1) === 123) { val += '{'; j += 2; continue; }
      j = skipInterpolationHole(src, j + 1, n);
      continue;
    }
    if (interpolated && c === 125 /* } */ && src.charCodeAt(j + 1) === 125) {
      val += '}';
      j += 2;
      continue;
    }
    if (c === 34 /* " */) {
      if (verbatim && src.charCodeAt(j + 1) === 34) { val += '"'; j += 2; continue; }
      j++;
      break;
    }
    if (!verbatim && (c === 10 || c === 13)) { j++; break; }
    val += src[j++];
  }
  return { val, nextIdx: j };
}

export function tokenizeCSharp(src) {
  const tokens = [];
  const n = src.length;
  let i = 0;
  while (i < n) {
    const ch = src.charCodeAt(i);
    // Khoảng trắng
    if (ch <= 32 || ch === 0xFEFF) { i++; continue; }
    // Chỉ thị tiền xử lý (#if / #elif / #else / #endif ghi nhận để cân bằng ngoặc nhọn giữa các nhánh; còn lại bỏ hết dòng)
    if (ch === 35 /* # */) {
      let k = i + 1;
      while (k < n && (src.charCodeAt(k) === 32 || src.charCodeAt(k) === 9)) k++;
      let wEnd = k;
      while (wEnd < n) {
        const c = src.charCodeAt(wEnd);
        if (c >= 97 && c <= 122) wEnd++;
        else break;
      }
      const dir = src.slice(k, wEnd);
      if (dir === 'if' || dir === 'elif' || dir === 'else' || dir === 'endif') {
        tokens.push({ k: 'pp', v: dir });
      }
      while (i < n && src.charCodeAt(i) !== 10) i++;
      continue;
    }
    // Chú thích // hoặc /* */
    if (ch === 47 /* / */ && i + 1 < n) {
      const next = src.charCodeAt(i + 1);
      if (next === 47 /* / */) {
        i += 2;
        while (i < n && src.charCodeAt(i) !== 10) i++;
        continue;
      }
      if (next === 42 /* * */) {
        i += 2;
        while (i + 1 < n && !(src.charCodeAt(i) === 42 && src.charCodeAt(i + 1) === 47)) i++;
        i = Math.min(n, i + 2);
        continue;
      }
    }
    // Mọi dạng chuỗi C#: "...", @"...", $"...", $@"...", @$"...", """...""", $$"""..."""
    if (ch === 34 || ch === 36 || ch === 64) {
      const strTok = consumeStringLiteral(src, i, n);
      if (strTok) {
        tokens.push({ k: 'str', v: strTok.val });
        i = strTok.nextIdx;
        continue;
      }
    }
    // Ký tự '...'
    if (ch === 39 /* ' */) {
      let j = i + 1;
      while (j < n) {
        if (src.charCodeAt(j) === 92) { j += 2; continue; }
        if (src.charCodeAt(j) === 39) { j++; break; }
        j++;
      }
      tokens.push({ k: 'chr', v: '' });
      i = j;
      continue;
    }
    // Định danh (@ident hoặc ident)
    if (ch === 64 /* @ */ || (ch >= 65 && ch <= 90) || (ch >= 97 && ch <= 122) || ch === 95 || ch > 127) {
      let j = ch === 64 ? i + 1 : i;
      while (j < n) {
        const c = src.charCodeAt(j);
        if ((c >= 65 && c <= 90) || (c >= 97 && c <= 122) || (c >= 48 && c <= 57) || c === 95 || c > 127) j++;
        else break;
      }
      const raw = src.slice(ch === 64 ? i + 1 : i, j);
      if (raw) tokens.push({ k: 'id', v: raw });
      i = j;
      continue;
    }
    // Số
    if (ch >= 48 && ch <= 57) {
      let j = i + 1;
      while (j < n) {
        const c = src.charCodeAt(j);
        if ((c >= 48 && c <= 57) || (c >= 65 && c <= 90) || (c >= 97 && c <= 122) || c === 46 || c === 95) j++;
        else break;
      }
      tokens.push({ k: 'num', v: src.slice(i, j) });
      i = j;
      continue;
    }
    // Dấu câu đơn cần thiết
    const sym = src[i];
    if (sym === '=' && src[i + 1] === '>') { tokens.push({ k: 'p', v: '=>' }); i += 2; continue; }
    tokens.push({ k: 'p', v: sym });
    i++;
  }
  return tokens;
}

// Đọc danh sách attribute [...] đứng trước một khai báo thành viên / lớp (giữ nguyên target như 'field' cho [field: SerializeField])
function parseAttributeBlock(tokens, startIdx) {
  // tokens[startIdx] === '['
  const attrs = []; // { name, firstStr, target }
  let i = startIdx + 1;
  let depth = 1;
  let sectionTarget = null;
  while (i < tokens.length && tokens[i].k === 'pp') i++;
  if (tokens[i]?.k === 'id' && tokens[i + 1]?.v === ':') {
    sectionTarget = tokens[i].v;
    i += 2;
    if (sectionTarget === 'return' || sectionTarget === 'assembly' || sectionTarget === 'module') {
      while (i < tokens.length && depth > 0) {
        if (tokens[i].v === '[') depth++;
        else if (tokens[i].v === ']') depth--;
        i++;
      }
      return { attrs: [], nextIdx: i };
    }
  }
  while (i < tokens.length && depth > 0) {
    while (i < tokens.length && tokens[i].k === 'pp') i++;
    let itemTarget = sectionTarget;
    if (tokens[i]?.k === 'id' && tokens[i + 1]?.v === ':') {
      itemTarget = tokens[i].v;
      i += 2;
    }
    // Đọc tên attribute (có thể có dấu chấm: UnityEngine.Serialization.FormerlySerializedAs)
    let attrName = '';
    while (i < tokens.length && (tokens[i].k === 'id' || tokens[i].v === '.')) {
      attrName += tokens[i].v;
      i++;
    }
    let firstStr = null;
    if (tokens[i]?.v === '(') {
      let pDepth = 1;
      i++;
      while (i < tokens.length && pDepth > 0) {
        if (tokens[i].v === '(') pDepth++;
        else if (tokens[i].v === ')') pDepth--;
        else if (pDepth === 1 && firstStr === null && tokens[i].k === 'str') firstStr = tokens[i].v;
        i++;
      }
    }
    if (attrName) {
      const shortName = attrName.split('.').pop();
      attrs.push({
        name: shortName.endsWith('Attribute') ? shortName.slice(0, -9) : shortName,
        firstStr,
        target: itemTarget,
      });
    }
    while (i < tokens.length && depth > 0) {
      if (tokens[i].v === ',') { i++; break; }
      if (tokens[i].v === '[') depth++;
      else if (tokens[i].v === ']') { depth--; i++; if (depth === 0) break; }
      else i++;
    }
  }
  return { attrs, nextIdx: i };
}

const MODIFIERS = new Set([
  'public', 'private', 'protected', 'internal', 'static', 'readonly', 'const', 'volatile',
  'virtual', 'override', 'abstract', 'sealed', 'new', 'extern', 'unsafe', 'async', 'partial', 'required',
]);

const NON_FIELD_STARTERS = new Set([
  'void', 'event', 'delegate', 'operator', 'implicit', 'explicit', 'class', 'struct', 'interface', 'enum', 'record', 'namespace', 'using',
]);

export function parseCSharpScript(src, fileBase) {
  const tokens = tokenizeCSharp(src);
  const classes = [];
  const topDecls = []; // các khai báo kiểu mức gốc theo thứ tự xuất hiện (class/struct/interface/record, bỏ enum & delegate như MonoScript của Unity 6000.3)
  const classStack = []; // { cls, braceDepth }
  const nsStack = [];    // { ns, braceDepth }
  const ppStack = [];    // { braceDepth, classStack, nsStack } cho #if / #elif / #else / #endif
  let fileScopedNs = '';
  let braceDepth = 0;
  let pendingAttrs = [];
  let pendingMods = new Set();

  const currentNs = () => [fileScopedNs, ...nsStack.map((x) => x.ns)].filter(Boolean).join('.');

  let i = 0;
  while (i < tokens.length) {
    const tk = tokens[i];

    // Cân bằng ngoặc nhọn và ngăn xếp lớp qua các nhánh #if / #elif / #else / #endif
    if (tk.k === 'pp') {
      if (tk.v === 'if') {
        ppStack.push({
          braceDepth,
          classStack: classStack.slice(),
          nsStack: nsStack.slice(),
          pendingAttrs: pendingAttrs.slice(),
          pendingMods: new Set(pendingMods),
        });
      } else if (tk.v === 'elif' || tk.v === 'else') {
        if (ppStack.length > 0) {
          const top = ppStack[ppStack.length - 1];
          braceDepth = top.braceDepth;
          classStack.length = 0;
          classStack.push(...top.classStack);
          nsStack.length = 0;
          nsStack.push(...top.nsStack);
          pendingAttrs = top.pendingAttrs.slice();
          pendingMods.clear();
          for (const m of top.pendingMods) pendingMods.add(m);
        } else {
          pendingAttrs = [];
          pendingMods.clear();
        }
      } else if (tk.v === 'endif') {
        if (ppStack.length > 0) ppStack.pop();
        // Giữ pendingAttrs/pendingMods qua #endif để [SerializeField]\n#if UNITY_EDITOR\n[Tooltip("x")]\n#endif\nint hp; không bị mất [SerializeField]
      }
      i++;
      continue;
    }

    const topClass = classStack.length ? classStack[classStack.length - 1] : null;
    const atTypeOrRootLevel = !topClass || braceDepth === topClass.braceDepth;

    if (tk.v === '{') {
      braceDepth++;
      pendingAttrs = [];
      pendingMods.clear();
      i++;
      continue;
    }
    if (tk.v === '}') {
      braceDepth = Math.max(0, braceDepth - 1);
      while (classStack.length && braceDepth < classStack[classStack.length - 1].braceDepth) {
        classStack.pop();
      }
      while (nsStack.length && braceDepth < nsStack[nsStack.length - 1].braceDepth) {
        nsStack.pop();
      }
      pendingAttrs = [];
      pendingMods.clear();
      i++;
      continue;
    }
    if (tk.v === ';') {
      pendingAttrs = [];
      pendingMods.clear();
      i++;
      continue;
    }

    if (!atTypeOrRootLevel) {
      // Đang ở bên trong thân hàm / property / biểu thức khởi tạo
      i++;
      continue;
    }

    // Khai báo namespace (cả block `namespace A.B { ... }` lẫn file-scoped `namespace A.B;`)
    if (!topClass && tk.k === 'id' && tk.v === 'namespace') {
      i++;
      let nsName = '';
      while (i < tokens.length && (tokens[i].k === 'id' || tokens[i].v === '.' || tokens[i].v === ':')) {
        nsName += tokens[i].v;
        i++;
      }
      pendingAttrs = [];
      pendingMods.clear();
      if (tokens[i]?.v === ';') {
        if (nsName) fileScopedNs = fileScopedNs ? `${fileScopedNs}.${nsName}` : nsName;
        i++;
        continue;
      }
      if (tokens[i]?.v === '{') {
        braceDepth++;
        i++;
        if (nsName) nsStack.push({ ns: nsName, braceDepth });
        continue;
      }
      continue;
    }

    // Attribute [...] ở mức lớp hoặc thành viên của lớp
    if (tk.v === '[') {
      const { attrs, nextIdx } = parseAttributeBlock(tokens, i);
      pendingAttrs.push(...attrs);
      i = nextIdx;
      continue;
    }

    if (tk.k === 'id' && MODIFIERS.has(tk.v)) {
      pendingMods.add(tk.v);
      i++;
      continue;
    }

    // Khai báo class / struct / interface / enum / record
    if (tk.k === 'id' && (tk.v === 'class' || tk.v === 'struct' || tk.v === 'interface' || tk.v === 'enum' || tk.v === 'record')) {
      let kind = tk.v;
      const typeAttrs = pendingAttrs.slice();
      const mods = new Set(pendingMods);
      pendingAttrs = [];
      pendingMods.clear();
      i++;
      // Hỗ trợ `record class Foo` / `record struct Foo`
      if (kind === 'record' && tokens[i]?.k === 'id' && (tokens[i].v === 'class' || tokens[i].v === 'struct')) {
        kind = tokens[i].v;
        i++;
      } else if (kind === 'record') {
        kind = 'class';
      }
      const nameTk = tokens[i];
      if (!nameTk || nameTk.k !== 'id') continue;
      const typeName = nameTk.v;
      i++;
      let isGeneric = false;
      if (tokens[i]?.v === '<') {
        isGeneric = true;
        let gDepth = 1;
        i++;
        while (i < tokens.length && gDepth > 0) {
          if (tokens[i].v === '<') gDepth++;
          else if (tokens[i].v === '>') gDepth--;
          i++;
        }
      }
      // Primary constructor cho class / struct / record: `class Foo(int x) : Base`
      if (tokens[i]?.v === '(') {
        let pDepth = 1;
        i++;
        while (i < tokens.length && pDepth > 0) {
          if (tokens[i].v === '(') pDepth++;
          else if (tokens[i].v === ')') pDepth--;
          i++;
        }
      }
      const readBaseList = () => {
        while (i < tokens.length && tokens[i].v !== '{' && tokens[i].v !== ';') {
          if (tokens[i].k === 'pp' || (tokens[i].k === 'id' && tokens[i].v === 'where')) break;
          let bName = '';
          if (tokens[i]?.k === 'id') {
            bName = tokens[i].v;
            i++;
            if (bName === 'global' && tokens[i]?.v === ':' && tokens[i + 1]?.v === ':' && tokens[i + 2]?.k === 'id') {
              bName = tokens[i + 2].v;
              i += 3;
            }
            while (i + 1 < tokens.length && tokens[i].v === '.' && tokens[i + 1].k === 'id') {
              bName += '.' + tokens[i + 1].v;
              i += 2;
            }
          }
          if (tokens[i]?.v === '<') {
            let gDepth = 1;
            i++;
            while (i < tokens.length && gDepth > 0) {
              if (tokens[i].v === '<') gDepth++;
              else if (tokens[i].v === '>') gDepth--;
              i++;
            }
          }
          if (tokens[i]?.v === '(') {
            let pDepth = 1;
            i++;
            while (i < tokens.length && pDepth > 0) {
              if (tokens[i].v === '(') pDepth++;
              else if (tokens[i].v === ')') pDepth--;
              i++;
            }
          }
          if (bName && !bases.includes(bName)) bases.push(bName);
          if (tokens[i]?.v === ',') i++;
          else break;
        }
      };

      const bases = [];
      if (tokens[i]?.v === ':') {
        i++;
        readBaseList();
      }

      const nested = classStack.length > 0;
      const outerNames = classStack.filter((x) => x.cls).map((x) => x.cls.name);
      const ns = [currentNs(), ...outerNames].filter(Boolean).join('.');

      if (!nested && kind !== 'enum') {
        if (!topDecls.some((d) => d.name === typeName && d.ns === ns && d.kind === kind && d.isGeneric === isGeneric)) {
          topDecls.push({
            kind,
            name: typeName,
            ns,
            isGeneric,
            isAbstract: mods.has('abstract'),
            isStatic: mods.has('static'),
            isPartial: mods.has('partial'),
          });
        }
      }

      // Nhảy tới '{' hoặc ';' (duy trì ppStack, bỏ qua ràng buộc `where T : ...`, chỉ gom thêm kế thừa ở nhánh #elif/#else header lớp)
      let inWhere = false;
      while (i < tokens.length && tokens[i].v !== '{' && tokens[i].v !== ';') {
        if (tokens[i].k === 'pp') {
          if (tokens[i].v === 'if') {
            ppStack.push({
              braceDepth,
              classStack: classStack.slice(),
              nsStack: nsStack.slice(),
              pendingAttrs: pendingAttrs.slice(),
              pendingMods: new Set(pendingMods),
            });
          }
          else if (tokens[i].v === 'endif' && ppStack.length > 0) ppStack.pop();
          inWhere = false;
          i++;
          continue;
        }
        if (tokens[i].k === 'id' && tokens[i].v === 'where') {
          inWhere = true;
          i++;
          continue;
        }
        if (!inWhere && tokens[i].v === ':') {
          i++;
          readBaseList();
          continue;
        }
        i++;
      }
      const isSerializableType = typeAttrs.some((a) => a.name === 'Serializable');
      const upsertClass = () => {
        let cls = classes.find((c) => c.name === typeName && c.ns === ns && c.nested === nested && c.isGeneric === isGeneric);
        if (!cls) {
          cls = {
            kind,
            name: typeName,
            ns,
            bases: [...bases],
            isSerializable: isSerializableType,
            isAbstract: mods.has('abstract'),
            isStatic: mods.has('static'),
            isPrivate: mods.has('private'),
            isPartial: mods.has('partial'),
            isGeneric,
            nested,
            fields: {},
          };
          classes.push(cls);
        } else {
          for (const b of bases) if (!cls.bases.includes(b)) cls.bases.push(b);
          if (isSerializableType) cls.isSerializable = true;
          if (mods.has('partial')) cls.isPartial = true;
          if (mods.has('abstract')) cls.isAbstract = true;
          if (mods.has('static')) cls.isStatic = true;
          if (mods.has('private')) cls.isPrivate = true;
        }
        return cls;
      };

      if (tokens[i]?.v === '{') {
        braceDepth++;
        i++;
        if (kind === 'class' || kind === 'struct') {
          const cls = upsertClass();
          classStack.push({ cls, braceDepth });
        } else {
          // interface / enum: đẩy khung giả để bỏ qua nội dung bên trong (vẫn cân bằng ngoặc cho lớp bao ngoài)
          classStack.push({ cls: null, braceDepth });
        }
      } else if (tokens[i]?.v === ';') {
        if (kind === 'class' || kind === 'struct') upsertClass();
        i++;
      }
      continue;
    }

    // Nếu đang đứng ở mức thành viên của một class / struct thực sự -> kiểm tra khai báo field hoặc auto-property [field: SerializeField]
    if (topClass && topClass.cls && braceDepth === topClass.braceDepth) {
      if (tk.k === 'id' && !NON_FIELD_STARTERS.has(tk.v)) {
        const parsed = tryParseMemberField(tokens, i, pendingMods, pendingAttrs);
        pendingAttrs = [];
        pendingMods.clear();
        if (parsed) {
          for (const f of parsed.fields) {
            topClass.cls.fields[f.name] = { type: f.type, formerly: f.formerly, ...(f.serRef ? { serRef: true } : {}) };
          }
          i = parsed.nextIdx;
          continue;
        }
      }
      // Không phải field (hàm, constructor, property có thân, indexer...): nhảy tới hết khai báo thành viên này
      pendingAttrs = [];
      pendingMods.clear();
      i = skipMemberAtDepth(tokens, i);
      continue;
    }

    i++;
  }

  return { fileBase, classes, topDecls };
}

// Kiểm tra xem `{ ... }` ngay sau tên thành viên có phải auto-property (`{ get; private set; } = ...;`) hay không
function tryMatchAutoPropertyBody(tokens, braceIdx) {
  if (tokens[braceIdx]?.v !== '{') return -1;
  let k = braceIdx + 1;
  let sawAccessor = false;
  while (k < tokens.length && tokens[k].v !== '}') {
    const t = tokens[k];
    if (t.k === 'pp') { k++; continue; }
    if (t.v === '[') { k = parseAttributeBlock(tokens, k).nextIdx; continue; }
    if (t.k === 'id' && (t.v === 'public' || t.v === 'private' || t.v === 'protected' || t.v === 'internal')) {
      k++;
      continue;
    }
    if (t.k === 'id' && (t.v === 'get' || t.v === 'set' || t.v === 'init')) {
      if (tokens[k + 1]?.v !== ';') return -1; // property có thân hàm `get { ... }` hoặc `get => ...` không sinh k__BackingField
      sawAccessor = true;
      k += 2;
      continue;
    }
    return -1;
  }
  if (k >= tokens.length || tokens[k].v !== '}' || !sawAccessor) return -1;
  k++; // qua '}'
  if (tokens[k]?.v === '=') {
    k++;
    let b = 0, p = 0, s = 0;
    while (k < tokens.length) {
      const v = tokens[k].v;
      if (b === 0 && p === 0 && s === 0 && v === ';') { k++; return k; }
      if (v === '{') b++; else if (v === '}') b = Math.max(0, b - 1);
      else if (v === '(') p++; else if (v === ')') p = Math.max(0, p - 1);
      else if (v === '[') s++; else if (v === ']') s = Math.max(0, s - 1);
      k++;
    }
    return -1;
  }
  return k;
}

function tryParseMemberField(tokens, startIdx, mods, attrs) {
  let i = startIdx;
  // Đọc kiểu dữ liệu (VD: GameObject, List<Sprite>, UnityEngine.UI.Image[], Dictionary<int, Item>, float?)
  let typeStr = '';
  if (tokens[i]?.k !== 'id') return null;
  // Constructor: ClassName(...) -> theo sau ngay bằng '('
  if (tokens[i + 1]?.v === '(' || tokens[i + 1]?.v === '~') return null;

  while (i < tokens.length) {
    const t = tokens[i];
    if (t.k === 'id' || t.v === '.') {
      typeStr += t.v;
      i++;
      if (tokens[i]?.v !== '.') {
        // Generic <...>
        if (tokens[i]?.v === '<') {
          let gDepth = 1;
          typeStr += '<';
          i++;
          while (i < tokens.length && gDepth > 0) {
            if (tokens[i].v === '<') gDepth++;
            else if (tokens[i].v === '>') gDepth--;
            typeStr += tokens[i].v;
            i++;
          }
        }
        // Nullable ? hoặc mảng []
        while (tokens[i]?.v === '?' || tokens[i]?.v === '[') {
          if (tokens[i].v === '?') { typeStr += '?'; i++; }
          else {
            typeStr += '[';
            i++;
            while (i < tokens.length && tokens[i].v !== ']') { typeStr += tokens[i].v; i++; }
            if (tokens[i]?.v === ']') { typeStr += ']'; i++; }
          }
        }
        break;
      }
    } else break;
  }

  if (!typeStr || tokens[i]?.k !== 'id') return null;

  // Auto-property có [field: SerializeField] -> Unity serialize backing field dưới khóa `<PropName>k__BackingField` trong YAML
  if (tokens[i + 1]?.v === '{') {
    const propName = tokens[i].v;
    const autoEnd = tryMatchAutoPropertyBody(tokens, i + 1);
    if (autoEnd > 0) {
      const propSerRef = attrs.some((a) => a.target === 'field' && a.name === 'SerializeReference');
      const propSerialized =
        !mods.has('static') &&
        !attrs.some((a) => a.target === 'field' && a.name === 'NonSerialized') &&
        attrs.some((a) => a.target === 'field' && (a.name === 'SerializeField' || a.name === 'SerializeReference'));
      const propFormerly = attrs
        .filter((a) => (!a.target || a.target === 'field') && a.name === 'FormerlySerializedAs' && a.firstStr)
        .map((a) => a.firstStr);
      const propFields = propSerialized
        ? [{ name: `<${propName}>k__BackingField`, type: typeStr, formerly: propFormerly, serRef: propSerRef }]
        : [];
      return { fields: propFields, nextIdx: autoEnd };
    }
    return null;
  }

  // Kiểm tra điều kiện serialize của Unity cho field thường
  const isFieldAttr = (a) => !a.target || a.target === 'field';
  const isNonSerialized =
    mods.has('static') || mods.has('const') || mods.has('readonly') ||
    attrs.some((a) => isFieldAttr(a) && a.name === 'NonSerialized');
  const hasSerRef = attrs.some((a) => isFieldAttr(a) && a.name === 'SerializeReference');
  const hasSerializeField = attrs.some((a) => isFieldAttr(a) && (a.name === 'SerializeField' || a.name === 'SerializeReference'));
  const isSerialized = !isNonSerialized && (mods.has('public') || hasSerializeField);
  const formerly = attrs.filter((a) => isFieldAttr(a) && a.name === 'FormerlySerializedAs' && a.firstStr).map((a) => a.firstStr);

  const fields = [];
  while (i < tokens.length) {
    while (i < tokens.length && tokens[i].k === 'pp') i++;
    if (tokens[i]?.k !== 'id') return null;
    const fieldName = tokens[i].v;
    const afterName = tokens[i + 1]?.v;
    // Hàm (Foo()), property (Foo { get; } hoặc Foo => ...), hoặc explicit interface (IFoo.Bar)
    if (afterName === '(' || afterName === '{' || afterName === '=>' || afterName === '.' || afterName === '<') return null;
    if (afterName !== ';' && afterName !== '=' && afterName !== ',') return null;
    i++; // qua fieldName

    if (isSerialized) {
      fields.push({ name: fieldName, type: typeStr, formerly, serRef: hasSerRef });
    }

    if (tokens[i]?.v === '=') {
      i++;
      // Bỏ qua biểu thức khởi tạo (có thể chứa {...}, (...), [...]) tới ',' hoặc ';' ở mức ngoặc 0
      let b = 0, p = 0, s = 0;
      while (i < tokens.length) {
        const v = tokens[i].v;
        if (b === 0 && p === 0 && s === 0 && (v === ',' || v === ';')) break;
        if (v === '{') b++; else if (v === '}') b = Math.max(0, b - 1);
        else if (v === '(') p++; else if (v === ')') p = Math.max(0, p - 1);
        else if (v === '[') s++; else if (v === ']') s = Math.max(0, s - 1);
        i++;
      }
    }

    if (tokens[i]?.v === ',') { i++; continue; }
    if (tokens[i]?.v === ';') { i++; return { fields, nextIdx: i }; }
    return null;
  }
  return null;
}

function skipMemberAtDepth(tokens, startIdx) {
  let i = startIdx;
  let b = 0, p = 0;
  const ppB = [];
  while (i < tokens.length) {
    const tk = tokens[i];
    if (tk.k === 'pp') {
      if (tk.v === 'if') ppB.push(b);
      else if ((tk.v === 'elif' || tk.v === 'else') && ppB.length > 0) b = ppB[ppB.length - 1];
      else if (tk.v === 'endif' && ppB.length > 0) ppB.pop();
      i++;
      continue;
    }
    const v = tk.v;
    if (v === '(') p++;
    else if (v === ')') p = Math.max(0, p - 1);
    else if (v === '{') {
      b++;
      i++;
      while (i < tokens.length && b > 0) {
        const inner = tokens[i];
        if (inner.k === 'pp') {
          if (inner.v === 'if') ppB.push(b);
          else if ((inner.v === 'elif' || inner.v === 'else') && ppB.length > 0) b = ppB[ppB.length - 1];
          else if (inner.v === 'endif' && ppB.length > 0) ppB.pop();
          i++;
          continue;
        }
        if (inner.v === '{') b++;
        else if (inner.v === '}') b--;
        i++;
      }
      // Sau khối '}' của hàm hoặc property: nếu là property có '= init;' thì ăn tiếp tới ';'
      if (tokens[i]?.v === '=') {
        while (i < tokens.length && tokens[i].v !== ';') i++;
        if (tokens[i]?.v === ';') i++;
      }
      return i;
    } else if (b === 0 && p === 0 && v === ';') {
      return i + 1;
    }
    i++;
  }
  return i;
}

// ---------- Giải quyết kế thừa & partial giữa các lớp trong project để biết lớp nào là MonoBehaviour / ScriptableObject ----------

export function boundDeclOfScript(sc) {
  const decls = sc?.topDecls;
  if (Array.isArray(decls)) {
    if (decls.length === 0) return null;
    const exact = decls.find((d) => d.name === sc.fileBase && !d.isGeneric);
    return exact || decls[0];
  }
  // Phòng hờ dữ liệu cũ không có topDecls
  const topClasses = (sc?.classes || []).filter((c) => !c.nested);
  if (topClasses.length === 0) return null;
  const exact = topClasses.find((c) => c.name === sc.fileBase && !c.isGeneric);
  const picked = exact || topClasses[0];
  return { kind: 'class', name: picked.name, ns: picked.ns || '', isGeneric: !!picked.isGeneric };
}

export function classifyProjectClasses(scriptsMap) {
  const bySimple = new Map(); // className -> [clsRecord]
  const partialGroups = new Map(); // "ns|name" -> [clsRecord]
  const all = [];

  for (const [relPath, sc] of Object.entries(scriptsMap)) {
    const boundDecl = boundDeclOfScript(sc);
    for (const cls of sc.classes || []) {
      const rec = {
        ...cls,
        ns: cls.ns || '',
        bases: [...(cls.bases || [])],
        fields: { ...(cls.fields || {}) },
        relPath,
        guid: sc.guid,
        fileBase: sc.fileBase,
        boundDecl,
        isUnityRuntime: false,
        isUnityEditor: false,
      };
      all.push(rec);
      if (!bySimple.has(cls.name)) bySimple.set(cls.name, []);
      bySimple.get(cls.name).push(rec);
      if (rec.isPartial && !rec.nested) {
        const pKey = `${rec.ns}|${rec.name}`;
        if (!partialGroups.has(pKey)) partialGroups.set(pKey, []);
        partialGroups.get(pKey).push(rec);
      }
    }
  }

  // Hợp nhất các mảnh partial của cùng một lớp trên nhiều file .cs (gộp danh sách kế thừa, các field serialize và GUID script)
  for (const [pKey, parts] of partialGroups.entries()) {
    if (parts.length < 2) continue;
    const unionBases = [...new Set(parts.flatMap((p) => p.bases || []))];
    const unionFields = Object.assign({}, ...parts.map((p) => p.fields || {}));
    const allGuids = [...new Set(parts.map((p) => p.guid).filter(Boolean))];
    const anyAbstract = parts.some((p) => p.isAbstract);
    const anyStatic = parts.some((p) => p.isStatic);
    for (const p of parts) {
      p.bases = unionBases;
      p.partialMergedFields = unionFields;
      p.partialGuids = allGuids;
      p.partialGroupKey = pKey;
      p.isAbstract = anyAbstract;
      p.isStatic = anyStatic;
    }
  }

  const pickParents = (rec, b) => {
    const shortB = b.split('.').pop();
    const list = bySimple.get(shortB);
    if (!list || list.length === 0) return null;
    if (b.includes('.')) {
      const qualMatches = list.filter((p) => `${p.ns ? p.ns + '.' : ''}${p.name}` === b || `${p.ns ? p.ns + '.' : ''}${p.name}`.endsWith('.' + b));
      if (qualMatches.length > 0) return qualMatches;
    }
    const sameNs = list.filter((p) => p.ns === rec.ns);
    return sameNs.length > 0 ? sameNs : list;
  };

  for (const rec of all) {
    for (const b of rec.bases || []) {
      const shortB = b.split('.').pop();
      if (UNITY_EDITOR_BASES.has(b) || UNITY_EDITOR_BASES.has(shortB)) rec.isUnityEditor = true;
      else if (UNITY_RUNTIME_BASES.has(b) || UNITY_RUNTIME_BASES.has(shortB)) rec.isUnityRuntime = true;
    }
  }

  // Lan truyền kế thừa bắc cầu (VD: BossEnemy : EnemyBase -> MonoBehaviour)
  let changed = true;
  let guard = 0;
  while (changed && guard++ < 8) {
    changed = false;
    for (const rec of all) {
      if (rec.isUnityRuntime || rec.isUnityEditor) continue;
      for (const b of rec.bases || []) {
        const parents = pickParents(rec, b);
        if (!parents) continue;
        if (parents.some((p) => p.isUnityEditor)) { rec.isUnityEditor = true; changed = true; break; }
        if (parents.some((p) => p.isUnityRuntime)) { rec.isUnityRuntime = true; changed = true; break; }
      }
    }
  }

  // Gộp cả các field serialize kế thừa từ lớp cha trong project (và từ các mảnh partial cùng lớp)
  const effectiveFields = (rec, visited = new Set()) => {
    const visitKey = rec.partialGroupKey || `${rec.relPath}|${rec.ns}|${rec.name}`;
    if (visited.has(visitKey)) return {};
    visited.add(visitKey);
    const merged = {};
    for (const b of rec.bases || []) {
      const parent = (pickParents(rec, b) || [])[0];
      if (parent) Object.assign(merged, effectiveFields(parent, visited));
    }
    Object.assign(merged, rec.partialMergedFields || rec.fields || {});
    return merged;
  };

  const perFile = new Map();
  for (const rec of all) {
    rec.allFields = (rec.isUnityRuntime || rec.isUnityEditor) ? effectiveFields(rec) : (rec.partialMergedFields || rec.fields || {});
    rec.isUnitySerializedData = false;
    rec.isSerializeReferenceData = false;
    rec.holderGuids = new Set();
    if (!perFile.has(rec.relPath)) perFile.set(rec.relPath, []);
    perFile.get(rec.relPath).push(rec);
  }

  // Duyệt lồng nhau qua struct / [Serializable] class / [SerializeReference] từ MonoBehaviour & ScriptableObject
  const extractFieldTypeCandidates = (typeStr) => {
    if (!typeStr) return [];
    const s = String(typeStr).replace(/\?/g, '').replace(/\[[^\]]*\]/g, '').trim();
    const out = [];
    const gm = /^([^<]+)<(.+)>$/.exec(s);
    if (gm) {
      out.push(gm[1].trim());
      let depth = 0, cur = '';
      for (const ch of gm[2]) {
        if (ch === '<') { depth++; cur += ch; }
        else if (ch === '>') { depth--; cur += ch; }
        else if (ch === ',' && depth === 0) { if (cur.trim()) out.push(...extractFieldTypeCandidates(cur)); cur = ''; }
        else cur += ch;
      }
      if (cur.trim()) out.push(...extractFieldTypeCandidates(cur));
    } else if (s) {
      out.push(s);
    }
    return out;
  };

  const PRIMITIVE_TYPES = new Set([
    'int', 'uint', 'long', 'ulong', 'short', 'ushort', 'byte', 'sbyte', 'float', 'double', 'decimal', 'bool', 'string', 'char', 'object',
    'Vector2', 'Vector3', 'Vector4', 'Vector2Int', 'Vector3Int', 'Quaternion', 'Color', 'Color32', 'Rect', 'RectInt', 'Bounds', 'BoundsInt',
    'AnimationCurve', 'Gradient', 'LayerMask', 'Matrix4x4', 'GameObject', 'Transform', 'RectTransform', 'ScriptableObject', 'MonoBehaviour',
    'Object', 'UnityEngine.Object', 'Sprite', 'Texture', 'Texture2D', 'Material', 'Shader', 'Mesh', 'AudioClip', 'Font', 'List', 'Dictionary',
  ]);

  const byBaseShort = new Map();
  for (const rec of all) {
    if (rec.isUnityRuntime || rec.isUnityEditor || rec.isStatic) continue;
    for (const b of rec.bases || []) {
      const sb = b.split('.').pop();
      if (!byBaseShort.has(sb)) byBaseShort.set(sb, []);
      byBaseShort.get(sb).push(rec);
    }
  }

  const pickTypeTargets = (ownerRec, cand, isSerRef) => {
    const shortC = cand.split('.').pop();
    if (PRIMITIVE_TYPES.has(cand) || PRIMITIVE_TYPES.has(shortC)) return [];
    const hits = [];
    const directList = bySimple.get(shortC) || [];
    const nestedNs = `${ownerRec.ns ? ownerRec.ns + '.' : ''}${ownerRec.name}`;
    for (const p of directList) {
      if (p.isUnityRuntime || p.isUnityEditor || p.isStatic) continue;
      if (cand.includes('.')) {
        const full = `${p.ns ? p.ns + '.' : ''}${p.name}`;
        if (full !== cand && !full.endsWith('.' + cand)) continue;
      } else if (p.ns && p.ns !== ownerRec.ns && p.ns !== nestedNs) {
        continue;
      }
      if (isSerRef || p.kind === 'struct' || p.isSerializable) hits.push(p);
    }
    if (isSerRef) {
      for (const p of byBaseShort.get(shortC) || []) {
        if (p.isAbstract) continue;
        if (cand.includes('.')) {
          const okBase = (p.bases || []).some((b) => b === cand || b.endsWith('.' + cand));
          if (!okBase) continue;
        }
        hits.push(p);
      }
    }
    return hits;
  };

  for (const rootRec of all) {
    if (!rootRec.isUnityRuntime && !rootRec.isUnityEditor) continue;
    const rootGuids = rootRec.partialGuids?.length ? rootRec.partialGuids : (rootRec.guid ? [rootRec.guid] : []);
    if (!rootGuids.length) continue;
    const queue = [{ rec: rootRec, viaSerRef: false }];
    const seenKeys = new Set([`${rootRec.relPath}|${rootRec.ns}|${rootRec.name}`]);
    let guard = 0;
    while (queue.length > 0 && guard++ < 256) {
      const { rec, viaSerRef } = queue.shift();
      const fMap = rec.allFields || rec.fields || {};
      for (const f of Object.values(fMap)) {
        const isSerRef = !!(viaSerRef || f?.serRef);
        for (const cand of extractFieldTypeCandidates(f?.type)) {
          for (const tgt of pickTypeTargets(rec, cand, isSerRef)) {
            tgt.isUnitySerializedData = true;
            if (isSerRef) tgt.isSerializeReferenceData = true;
            for (const g of rootGuids) tgt.holderGuids.add(g);
            const tKey = `${tgt.relPath}|${tgt.ns}|${tgt.name}`;
            if (!seenKeys.has(tKey)) {
              seenKeys.add(tKey);
              queue.push({ rec: tgt, viaSerRef: isSerRef });
            }
          }
        }
      }
    }
  }
  for (const rec of all) {
    rec.holderGuids = [...rec.holderGuids];
  }
  return perFile;
}

// ---------- Quét danh sách .cs & khôi phục mốc cũ từ hotpatch-base nếu lần đầu chạy ----------

function scanCsDiskFallback(projNorm) {
  const out = {};
  const walk = (absDir, relPrefix) => {
    let entries;
    try { entries = fs.readdirSync(absDir, { withFileTypes: true }); } catch { return; }
    for (const e of entries) {
      if (e.name[0] === '.') continue;
      if (e.isDirectory()) {
        if (!SKIP_DIRS.has(e.name)) walk(`${absDir}/${e.name}`, `${relPrefix}/${e.name}`);
      } else if (e.isFile() && e.name.endsWith('.cs')) {
        try {
          const st = fs.statSync(`${absDir}/${e.name}`);
          out[`${relPrefix}/${e.name}`] = { mtimeMs: Math.floor(st.mtimeMs), size: st.size };
        } catch (err) { debugSwallow('refcheck:stat-cs-fallback', err); }
      }
    }
  };
  walk(`${projNorm}/Assets`, 'Assets');
  walk(`${projNorm}/Packages`, 'Packages');
  return out;
}

function readMetaInfo(projNorm, relCs) {
  const metaAbs = `${projNorm}/${relCs}.meta`;
  try {
    const st = fs.statSync(metaAbs);
    const head = fs.readFileSync(metaAbs, 'utf8');
    const m = META_GUID_RE.exec(head);
    return { guid: m ? m[1] : '', metaMtimeMs: Math.floor(st.mtimeMs), metaSize: st.size };
  } catch {
    return { guid: '', metaMtimeMs: 0, metaSize: 0 };
  }
}

// Nếu refcheck-scripts.json chưa tồn tại lần đầu (agent sửa code ngay trước lần compile đầu tiên), lấy nội dung .cs cũ từ hotpatch-base
function loadHotpatchBaselineScripts(projNorm, dDir) {
  const baseDir = path.join(dDir, 'hotpatch-base');
  if (!fs.existsSync(baseDir)) return null;
  const scripts = {};
  const rootPrefix = projNorm.endsWith('/') ? projNorm : projNorm + '/';
  let files;
  try { files = fs.readdirSync(baseDir).filter((f) => f.endsWith('.json')); } catch { return null; }
  for (const f of files) {
    const data = readJsonSafe(path.join(baseDir, f), null);
    if (!data?.Files || typeof data.Files !== 'object') continue;
    for (const [rawPath, entry] of Object.entries(data.Files)) {
      if (typeof entry?.Text !== 'string') continue;
      const normP = rawPath.replace(/\\/g, '/');
      let rel = null;
      if (normP.toLowerCase().startsWith(rootPrefix.toLowerCase())) {
        rel = normP.slice(rootPrefix.length);
      } else {
        const ai = normP.indexOf('/Assets/');
        if (ai >= 0) rel = normP.slice(ai + 1);
      }
      if (!rel || !rel.endsWith('.cs')) continue;
      if (rel.startsWith('Assets/UnityLab/') || rel.startsWith('Assets/LabCode.PsdUiBridge/')) continue;
      const fileBase = path.basename(rel, '.cs');
      const parsed = parseCSharpScript(entry.Text, fileBase);
      const meta = readMetaInfo(projNorm, rel);
      scripts[rel] = {
        mtimeMs: 0,
        size: entry.Text.length,
        guid: meta.guid,
        metaMtimeMs: meta.metaMtimeMs,
        metaSize: meta.metaSize,
        fileBase,
        classes: parsed.classes,
        topDecls: parsed.topDecls,
      };
    }
  }
  return Object.keys(scripts).length > 0 ? { version: SCRIPT_CACHE_VERSION, scripts, dirStamps: {} } : null;
}

function collectScriptDirStamps(projNorm, scriptPaths) {
  const dirs = new Set();
  for (const rel of scriptPaths) dirs.add(path.posix.dirname(rel));
  const stamps = {};
  for (const d of dirs) {
    try { stamps[d] = Math.floor(fs.statSync(`${projNorm}/${d}`).mtimeMs); } catch (e) { debugSwallow('refcheck:stat-dir', e); }
  }
  return stamps;
}

// ---------- Chỉ mục YAML tăng dần (Library/UnityLab/refcheck-yaml.json) ----------

function extractGuidsFromYaml(text) {
  const set = new Set();
  GUID_RE.lastIndex = 0;
  let m;
  while ((m = GUID_RE.exec(text))) set.add(m[1]);
  return [...set];
}

function loadOrUpdateYamlIndex(projNorm, dDir, watchState, targetGuids = []) {
  const cacheFile = path.join(dDir, 'refcheck-yaml.json');
  let mem = memYaml.get(projNorm);
  if (!mem) {
    const disk = readJsonSafe(cacheFile, null);
    if (disk && disk.version === 1 && disk.files && disk.dirs) {
      const byGuid = new Map();
      for (const [rel, info] of Object.entries(disk.files)) {
        for (const g of info.g) {
          let s = byGuid.get(g);
          if (!s) { s = new Set(); byGuid.set(g, s); }
          s.add(rel);
        }
      }
      const byDir = new Map();
      for (const rel of Object.keys(disk.files)) {
        const d = path.posix.dirname(rel);
        let ds = byDir.get(d);
        if (!ds) { ds = new Set(); byDir.set(d, ds); }
        ds.add(rel);
      }
      mem = { files: disk.files, dirs: disk.dirs, scenes: new Set(disk.scenes || []), byGuid, byDir };
      memYaml.set(projNorm, mem);
    }
  }

  if (mem && !mem.byDir) {
    mem.byDir = new Map();
    for (const rel of Object.keys(mem.files)) {
      const d = path.posix.dirname(rel);
      let ds = mem.byDir.get(d);
      if (!ds) { ds = new Set(); mem.byDir.set(d, ds); }
      ds.add(rel);
    }
  }

  const setFileEntry = (rel, mtimeMs, size, guids) => {
    const prev = mem.files[rel];
    if (prev) {
      for (const g of prev.g) mem.byGuid.get(g)?.delete(rel);
    }
    mem.files[rel] = { m: mtimeMs, s: size, g: guids };
    const dirKey = path.posix.dirname(rel);
    let ds = mem.byDir.get(dirKey);
    if (!ds) { ds = new Set(); mem.byDir.set(dirKey, ds); }
    ds.add(rel);
    if (rel.endsWith('.unity')) mem.scenes.add(rel);
    for (const g of guids) {
      let s = mem.byGuid.get(g);
      if (!s) { s = new Set(); mem.byGuid.set(g, s); }
      s.add(rel);
    }
  };

  const removeFileEntry = (rel) => {
    const prev = mem.files[rel];
    if (!prev) return false;
    for (const g of prev.g) mem.byGuid.get(g)?.delete(rel);
    const dirKey = path.posix.dirname(rel);
    const ds = mem.byDir.get(dirKey);
    if (ds) { ds.delete(rel); if (ds.size === 0) mem.byDir.delete(dirKey); }
    delete mem.files[rel];
    mem.scenes.delete(rel);
    return true;
  };

  const headBuf = Buffer.allocUnsafe(512);
  const refreshOneYaml = (rel) => {
    const abs = `${projNorm}/${rel}`;
    let st;
    try { st = fs.statSync(abs); }
    catch { return removeFileEntry(rel); }
    const m = Math.floor(st.mtimeMs), s = st.size;
    const prev = mem.files[rel];
    if (prev && prev.m === m && prev.s === s) return false;
    if (s === 0) {
      setFileEntry(rel, m, s, []);
      return true;
    }
    // Kiểm 512 byte đầu: bỏ qua file nhị phân (.asset nhị phân lớn: Mesh / NavMesh / LightingData) thay vì đọc hết vào chuỗi UTF-8
    let fd;
    let headLen = 0;
    try {
      fd = fs.openSync(abs, 'r');
      headLen = fs.readSync(fd, headBuf, 0, Math.min(512, s), 0);
    } catch { return false; }
    finally { if (fd !== undefined) { try { fs.closeSync(fd); } catch {} } }
    if (headLen < 5 || headBuf[0] !== 0x25 || headBuf[1] !== 0x59 || headBuf[2] !== 0x41 || headBuf[3] !== 0x4D || headBuf[4] !== 0x4C) {
      // Không bắt đầu bằng "%YAML": kiểm thêm NUL byte trong 512 byte đầu
      if (headBuf.subarray(0, headLen).includes(0)) {
        setFileEntry(rel, m, s, []);
        return true;
      }
    }
    let text = '';
    try { text = fs.readFileSync(abs, 'utf8'); } catch { return false; }
    setFileEntry(rel, m, s, extractGuidsFromYaml(text));
    return true;
  };

  // Chưa có chỉ mục lần đầu: quét đầy đủ 1 lần rồi ghi vào Library/UnityLab/refcheck-yaml.json
  if (!mem) {
    mem = { files: {}, dirs: {}, scenes: new Set(), byGuid: new Map(), byDir: new Map() };
    const walk = (absDir, relDir) => {
      let entries;
      try {
        const dst = fs.statSync(absDir);
        mem.dirs[relDir] = Math.floor(dst.mtimeMs);
        entries = fs.readdirSync(absDir, { withFileTypes: true });
      } catch { return; }
      for (const e of entries) {
        if (e.name[0] === '.') continue;
        const childAbs = `${absDir}/${e.name}`;
        const childRel = `${relDir}/${e.name}`;
        if (e.isDirectory()) {
          if (!SKIP_DIRS.has(e.name)) walk(childAbs, childRel);
        } else if (e.isFile() && YAML_EXT.test(e.name)) {
          refreshOneYaml(childRel);
        }
      }
    };
    walk(`${projNorm}/Assets`, 'Assets');
    if (fs.existsSync(`${projNorm}/Packages`)) walk(`${projNorm}/Packages`, 'Packages');
    mem.watchedSinceLoad = !!watchState?.ready;
    memYaml.set(projNorm, mem);
    writeJsonSafe(cacheFile, { version: 1, files: mem.files, dirs: mem.dirs, scenes: [...mem.scenes] });
    watchState?.dirtyYaml.clear();
    return mem;
  }

  let mutated = false;

  // Nếu fs.watch đang hoạt động từ lúc nạp mem, cập nhật các file YAML vừa báo đổi + kiểm nhanh các scene / file chứa targetGuids (~0.2 ms, tránh trễ sự kiện OS)
  if (watchState?.ready && mem.watchedSinceLoad) {
    const quickSet = new Set(watchState.dirtyYaml);
    for (const s of mem.scenes) quickSet.add(s);
    for (const g of targetGuids) {
      const set = mem.byGuid.get(g);
      if (set) for (const f of set) quickSet.add(f);
    }
    for (const rel of quickSet) {
      if (refreshOneYaml(rel)) mutated = true;
    }
    watchState.dirtyYaml.clear();
  } else {
    // Tiến trình mới mở lại từ cache trên đĩa: kiểm tra mtime các thư mục (Unity lưu scene/prefab qua đổi tên file tạm -> đổi mtime thư mục),
    // cộng thêm kiểm trực tiếp mọi file .unity và mọi file đang tham chiếu tới targetGuids (bắt cả ghi đè trực tiếp không qua đổi tên).
    const scanDirShallow = (relDir, recurseAll = false) => {
      const absDir = `${projNorm}/${relDir}`;
      let entries;
      try {
        mem.dirs[relDir] = Math.floor(fs.statSync(absDir).mtimeMs);
        entries = fs.readdirSync(absDir, { withFileTypes: true });
      } catch {
        delete mem.dirs[relDir];
        const existingInDir = mem.byDir.get(relDir);
        if (existingInDir) {
          for (const f of [...existingInDir]) {
            if (removeFileEntry(f)) mutated = true;
          }
        }
        return;
      }
      const seenHere = new Set();
      for (const e of entries) {
        if (e.name[0] === '.') continue;
        const childRel = `${relDir}/${e.name}`;
        if (e.isDirectory()) {
          if (!SKIP_DIRS.has(e.name) && (recurseAll || mem.dirs[childRel] === undefined)) {
            scanDirShallow(childRel, true);
            mutated = true;
          }
        } else if (e.isFile() && YAML_EXT.test(e.name)) {
          seenHere.add(childRel);
          if (refreshOneYaml(childRel)) mutated = true;
        }
      }
      const existingInDir = mem.byDir.get(relDir);
      if (existingInDir) {
        for (const f of [...existingInDir]) {
          if (!seenHere.has(f) && removeFileEntry(f)) mutated = true;
        }
      }
    };

    for (const [relDir, prevMtime] of Object.entries({ ...mem.dirs })) {
      let curMtime = -1;
      try { curMtime = Math.floor(fs.statSync(`${projNorm}/${relDir}`).mtimeMs); } catch (e) { debugSwallow('refcheck:stat-yaml-dir', e); }
      if (curMtime !== prevMtime) scanDirShallow(relDir);
    }

    const extraCheck = new Set(mem.scenes);
    for (const g of targetGuids) {
      const set = mem.byGuid.get(g);
      if (set) for (const f of set) extraCheck.add(f);
    }
    for (const rel of extraCheck) {
      if (refreshOneYaml(rel)) mutated = true;
    }

    if (watchState?.ready) {
      watchState.dirtyYaml.clear();
      mem.watchedSinceLoad = true;
    }
  }

  if (mutated) {
    writeJsonSafe(cacheFile, { version: 1, files: mem.files, dirs: mem.dirs, scenes: [...mem.scenes] });
  }
  return mem;
}

// ---------- Đọc YAML Unity để dựng đường dẫn GameObject đầy đủ (Canvas/Shop/Enemy) và tìm field cũ ----------

function unquoteYaml(raw) {
  const s = (raw || '').trim();
  if ((s.startsWith("'") && s.endsWith("'")) || (s.startsWith('"') && s.endsWith('"'))) return s.slice(1, -1);
  return s;
}

function parseYamlHierarchy(text) {
  const docs = text.split(/^--- !u!/m);
  const goNames = new Map();        // goFileId -> name
  const goByTransform = new Map();  // trFileId -> goFileId
  const trByGo = new Map();         // goFileId -> trFileId
  const parentTr = new Map();       // trFileId -> fatherTrFileId
  const prefabNames = new Map();    // prefabInstanceFileId -> name
  const blocks = [];                // { classId, fileId, body }

  for (let i = 1; i < docs.length; i++) {
    const d = docs[i];
    const nl = d.indexOf('\n');
    if (nl < 0) continue;
    const head = d.slice(0, nl);
    const hm = /^(\d+)\s+&(-?\d+)/.exec(head);
    if (!hm) continue;
    const classId = Number(hm[1]);
    const fileId = hm[2];
    const body = d.slice(nl + 1);
    blocks.push({ classId, fileId, body });

    if (classId === 1) {
      const nm = /^\s*m_Name:\s*(.*)$/m.exec(body);
      goNames.set(fileId, nm ? unquoteYaml(nm[1]) || '(unnamed)' : '(unnamed)');
    } else if (classId === 4 || classId === 224) {
      const gm = /^\s*m_GameObject:\s*\{fileID:\s*(-?\d+)/m.exec(body);
      const fm = /^\s*m_Father:\s*\{fileID:\s*(-?\d+)/m.exec(body);
      if (gm) {
        goByTransform.set(fileId, gm[1]);
        trByGo.set(gm[1], fileId);
      }
      if (fm && fm[1] !== '0') parentTr.set(fileId, fm[1]);
    } else if (classId === 1001) {
      const nm = /propertyPath:\s*m_Name\s*\r?\n\s*value:\s*(.*)$/m.exec(body);
      prefabNames.set(fileId, nm ? unquoteYaml(nm[1]) || 'PrefabInstance' : 'PrefabInstance');
    }
  }

  const pathOfGo = (goId) => {
    const parts = [];
    let curGo = goId;
    let guard = 0;
    while (curGo && guard++ < 32) {
      parts.unshift(goNames.get(curGo) || `#${curGo}`);
      const tr = trByGo.get(curGo);
      const father = tr ? parentTr.get(tr) : null;
      if (!father) break;
      curGo = goByTransform.get(father);
    }
    return parts.join('/');
  };

  return { blocks, pathOfGo, prefabNames };
}

function findObjectsUsingScriptGuid(yamlText, guid, fallbackAssetName, parsedCache = null) {
  if (!yamlText.includes(guid)) return [];
  const { blocks, pathOfGo, prefabNames } = parsedCache || parseYamlHierarchy(yamlText);
  const found = [];
  for (const b of blocks) {
    if (!b.body.includes(guid)) continue;
    if (b.classId === 114) {
      // MonoBehaviour trên GameObject hoặc ScriptableObject .asset / .controller / .playable
      const sm = /^\s*m_Script:\s*\{[^}]*guid:\s*([0-9a-f]{32})/m.exec(b.body);
      if (sm && sm[1] === guid) {
        const gm = /^\s*m_GameObject:\s*\{fileID:\s*(-?\d+)/m.exec(b.body);
        if (gm && gm[1] !== '0') found.push(pathOfGo(gm[1]));
        else {
          const nm = /^\s*m_Name:\s*(.*)$/m.exec(b.body);
          found.push((nm && unquoteYaml(nm[1])) || fallbackAssetName);
        }
      }
    } else if (b.classId === 1001) {
      found.push(prefabNames.get(b.fileId) || 'PrefabInstance');
    } else if (b.classId === 181963792) {
      const pm = /^\s*m_ManagedTypePPtr:\s*\{[^}]*guid:\s*([0-9a-f]{32})/m.exec(b.body);
      if (pm && pm[1] === guid) {
        const nm = /^\s*m_Name:\s*(.*)$/m.exec(b.body);
        found.push(((nm && unquoteYaml(nm[1])) || fallbackAssetName) + ' (preset)');
      }
    }
  }
  return found;
}

function escapeRegExp(s) {
  return s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}

function findObjectsStoringSerializedField(yamlText, scriptGuid, oldField, fallbackAssetName, parsedCache = null, allowedPrefabGuids = null, opts = null) {
  if (!yamlText.includes(oldField)) return [];
  const { blocks, pathOfGo, prefabNames } = parsedCache || parseYamlHierarchy(yamlText);
  const isNestedData = !!opts?.isNestedData;
  const isSerRef = !!opts?.isSerializeReferenceData;
  const ownerClassName = opts?.className || '';
  const fieldRe = isNestedData
    ? new RegExp(`^(?:  )+(?:- )?${escapeRegExp(oldField)}:`, 'm')
    : new RegExp(`^  ${escapeRegExp(oldField)}:`, 'm');
  const modPropRe = new RegExp(`^\\s*(?:-\\s+)?propertyPath:\\s*(?:[^\\r\\n]*\\.)?${escapeRegExp(oldField)}(?:\\.|\\[|\\s|$)`, 'm');
  const serRefTypeRe = isSerRef && ownerClassName
    ? new RegExp(`type:\\s*\\{[^\\n}]*class:\\s*${escapeRegExp(ownerClassName)}\\b`)
    : null;
  const found = [];

  for (const b of blocks) {
    if (b.classId === 114 && b.body.includes(scriptGuid)) {
      const sm = /^\s*m_Script:\s*\{[^}]*guid:\s*([0-9a-f]{32})/m.exec(b.body);
      if (sm && sm[1] === scriptGuid && fieldRe.test(b.body)) {
        if (serRefTypeRe && !b.body.includes('references:') && !serRefTypeRe.test(b.body)) continue;
        if (serRefTypeRe && b.body.includes('references:') && !serRefTypeRe.test(b.body)) continue;
        const gm = /^\s*m_GameObject:\s*\{fileID:\s*(-?\d+)/m.exec(b.body);
        if (gm && gm[1] !== '0') found.push(pathOfGo(gm[1]));
        else {
          const nm = /^\s*m_Name:\s*(.*)$/m.exec(b.body);
          found.push((nm && unquoteYaml(nm[1])) || fallbackAssetName);
        }
      }
    } else if (b.classId === 1001 && modPropRe.test(b.body)) {
      if (allowedPrefabGuids) {
        if (allowedPrefabGuids.size === 0) continue;
        const spm = /^\s*m_SourcePrefab:\s*\{[^}]*guid:\s*([0-9a-f]{32})/m.exec(b.body);
        if (!spm || !allowedPrefabGuids.has(spm[1])) continue;
      }
      found.push((prefabNames.get(b.fileId) || 'PrefabInstance') + ' (override)');
    } else if (b.classId === 181963792 && modPropRe.test(b.body)) {
      const pm = /^\s*m_ManagedTypePPtr:\s*\{[^}]*guid:\s*([0-9a-f]{32})/m.exec(b.body);
      if (pm && pm[1] === scriptGuid) {
        const nm = /^\s*m_Name:\s*(.*)$/m.exec(b.body);
        found.push(((nm && unquoteYaml(nm[1])) || fallbackAssetName) + ' (preset)');
      }
    }
  }
  return found;
}

// ---------- Hàm chính gọi từ compile() (1 điểm nối duy nhất trong tools/client.mjs) ----------

// Tập khóa "ns|name" của các lớp partial có ít nhất một file .cs gắn được MonoScript hợp lệ trong Unity 6000.3
export function buildAttachablePartialSet(scriptsMap, classifiedMap) {
  const attachable = new Set();
  for (const [rel, clsList] of classifiedMap.entries()) {
    const sc = scriptsMap[rel];
    const bound = boundDeclOfScript(sc);
    if (!bound || bound.kind !== 'class' || bound.isGeneric) continue;
    const match = clsList.find(
      (c) => !c.nested && c.name === bound.name && (c.ns || '') === (bound.ns || '') &&
             c.isUnityRuntime && !c.isUnityEditor && !c.isAbstract && !c.isStatic && !c.isGeneric
    );
    if (match && match.isPartial) attachable.add(`${match.ns || ''}|${match.name}`);
  }
  return attachable;
}

// Kiểm tra đúng điều kiện thực nghiệm trên Unity 6000.3.25f1: chỉ cảnh báo khi MonoScript của file .cs thực sự không gắn được
// lớp runtime MonoBehaviour / ScriptableObject (GetClass() trả null hoặc trả về struct / interface / lớp thường / abstract / static).
export function findUnattachableRuntimeIssue(rel, sc, clsList, attachablePartialKeys) {
  if (/\/Editor\//i.test(rel)) return null;
  const runtimeClasses = (clsList || []).filter(
    (c) => c.isUnityRuntime && !c.isUnityEditor && !c.isAbstract && !c.isStatic && !c.isGeneric && !(c.nested && c.isPrivate)
  );
  if (runtimeClasses.length === 0) return null;

  const bound = boundDeclOfScript(sc);
  const boundRuntime = bound && bound.kind === 'class' && !bound.isGeneric
    ? runtimeClasses.find((c) => !c.nested && c.name === bound.name && (c.ns || '') === (bound.ns || ''))
    : null;
  if (boundRuntime) return null;

  const uncovered = runtimeClasses.filter(
    (c) => !(c.isPartial && !c.nested && attachablePartialKeys.has(`${c.ns || ''}|${c.name}`))
  );
  if (uncovered.length === 0) return null;

  const badCls = uncovered[0];
  const fileName = `${sc.fileBase}.cs`;
  let reason;
  if (badCls.nested) {
    reason = `nested class ${badCls.name} cannot be bound by Unity MonoScript (move ${badCls.name} to top level)`;
  } else if (bound && bound.name === sc.fileBase) {
    const qual = bound.isStatic ? 'static ' : bound.isAbstract ? 'abstract ' : bound.isGeneric ? 'generic ' : bound.kind === 'class' ? 'non-Unity ' : '';
    reason = `${qual}${bound.kind} ${bound.name} matches ${fileName}, so Unity MonoScript cannot attach class ${badCls.name} (move ${badCls.name} to ${badCls.name}.cs)`;
  } else if (bound && bound.isGeneric) {
    reason = `generic type ${bound.name}<...> precedes class ${badCls.name} without a class matching ${fileName} (MonoScript.GetClass() is null)`;
  } else if (bound && (bound.name !== badCls.name || bound.kind !== 'class')) {
    reason = `${bound.kind} ${bound.name} precedes class ${badCls.name} without a class matching ${fileName} (MonoScript binds to ${bound.name} instead)`;
  } else {
    reason = `class ${badCls.name} does not match ${fileName} and Unity MonoScript cannot attach it`;
  }
  const msg = `${rel}: ${reason}`;
  return {
    kind: 'classFileMismatch',
    file: rel,
    className: badCls.name,
    expectedClassName: sc.fileBase,
    boundType: bound ? bound.name : null,
    message: msg,
  };
}

function formatFormerlyHint(className, oldField, addedNames) {
  const autoOld = /^<(.+)>k__BackingField$/.exec(oldField);
  if (addedNames.length === 1) {
    const newRaw = addedNames[0];
    const autoNew = /^<(.+)>k__BackingField$/.exec(newRaw);
    if (autoNew) {
      return `if property${autoOld ? ` "${autoOld[1]}"` : ''} was renamed to "${autoNew[1]}", add [field: UnityEngine.Serialization.FormerlySerializedAs("${oldField}")] on ${className}.${autoNew[1]} to preserve saved values`;
    }
    return `if renamed to "${newRaw}", add [UnityEngine.Serialization.FormerlySerializedAs("${oldField}")] on ${className}.${newRaw} to preserve saved values`;
  }
  return `add [UnityEngine.Serialization.FormerlySerializedAs("${oldField}")]${autoOld ? ' (with [field: ...] on auto-properties)' : ''} if renamed, otherwise saved values are lost`;
}

function armWatchedFlagAfterPoll(stateObj, watchState) {
  if (!watchState?.ready) {
    stateObj.watched = false;
    return;
  }
  if (stateObj.watched) return;
  setImmediate(() => {
    if (watchState.ready) stateObj.watched = true;
  }).unref?.();
}

export function seedCompileRefs(project, { dataDirFn = defaultDataDir, csDisk = null } = {}) {
  try {
    return checkCompileRefs(project, { dataDirFn, csDisk, seedOnly: true });
  } catch {
    return null;
  }
}

export function checkCompileRefs(project, { dataDirFn = defaultDataDir, csDisk = null, seedOnly = false, commitBaseline = true } = {}) {
  const t0 = performance.now();
  const projNorm = normSlash(project);
  const dDir = dataDirFn(project);
  const stateFile = path.join(dDir, 'refcheck-scripts.json');
  const watchState = ensureWatcher(projNorm);

  // 1. Nạp mốc script lần trước (ưu tiên RAM nếu file cache trên đĩa không mới hơn -> đĩa -> hotpatch-base)
  let prevState = memState.get(projNorm);
  let seededFromHotpatch = false;
  let diskStateMtime = 0;
  try { diskStateMtime = Math.floor(fs.statSync(stateFile).mtimeMs); } catch (e) { debugSwallow('refcheck:stat-state', e); }
  if (prevState && diskStateMtime > 0 && prevState._fileMtime && diskStateMtime > prevState._fileMtime) {
    // Tiến trình khác (CLI / MCP khác) vừa cập nhật refcheck-scripts.json trên đĩa -> nạp lại
    prevState = null;
  }
  if (!prevState) {
    prevState = readJsonSafe(stateFile, null);
    if (!prevState || prevState.version !== SCRIPT_CACHE_VERSION || !prevState.scripts) {
      prevState = loadHotpatchBaselineScripts(projNorm, dDir);
      seededFromHotpatch = !!prevState;
    } else {
      prevState.watched = false;
      prevState._fileMtime = diskStateMtime;
      memState.set(projNorm, prevState);
    }
  }

  // Đường tắt cực nhanh (<0.2 ms): trong tiến trình giữ sống, nếu fs.watch xác nhận không có .cs/.meta nào đổi kể từ lần kiểm trước
  if (prevState && !seededFromHotpatch && !seedOnly && watchState.ready && prevState.watched && watchState.dirtyCs.size === 0) {
    return { warnings: [], structured: [], triggered: false, ms: +(performance.now() - t0).toFixed(2) };
  }

  // 2. Lấy danh sách .cs hiện có trên đĩa (nếu compile() truyền csDisk vào thì tốn 0 lệnh đọc đĩa)
  const disk = csDisk || scanCsDiskFallback(projNorm);
  const prevScripts = prevState?.scripts || null;

  // Kiểm tra nhanh xem có thư mục script nào bị đổi mtime (chỉ cần khi chưa có fs.watch theo dõi xuyên suốt từ lần kiểm trước)
  const changedDirs = new Set();
  if (prevState?.dirStamps && !(watchState.ready && prevState.watched)) {
    for (const [d, oldM] of Object.entries(prevState.dirStamps)) {
      let curM = -1;
      try { curM = Math.floor(fs.statSync(`${projNorm}/${d}`).mtimeMs); } catch (e) { debugSwallow('refcheck:stat-script-dir', e); }
      if (curM !== oldM) changedDirs.add(d);
    }
  }

  const curScripts = {};
  const touchedPaths = new Set();
  let anyScriptMutated = false;

  for (const [rel, st] of Object.entries(disk)) {
    if (rel.startsWith('Assets/UnityLab/') || rel.startsWith('Assets/LabCode.PsdUiBridge/')) continue;
    const old = prevScripts ? prevScripts[rel] : null;
    const dirName = path.posix.dirname(rel);
    const needMetaRecheck = !old || changedDirs.has(dirName) || watchState.dirtyCs.has(rel);

    if (old && old.mtimeMs === st.mtimeMs && old.size === st.size && !needMetaRecheck) {
      curScripts[rel] = old;
      continue;
    }

    const meta = needMetaRecheck ? readMetaInfo(projNorm, rel) : { guid: old.guid, metaMtimeMs: old.metaMtimeMs, metaSize: old.metaSize };
    if (old && old.mtimeMs === st.mtimeMs && old.size === st.size && old.guid === meta.guid) {
      curScripts[rel] = old;
      continue;
    }

    let src = '';
    try { src = fs.readFileSync(`${projNorm}/${rel}`, 'utf8'); } catch { continue; }
    const fileBase = path.posix.basename(rel, '.cs');
    const parsed = parseCSharpScript(src, fileBase);
    curScripts[rel] = {
      mtimeMs: st.mtimeMs,
      size: st.size,
      guid: meta.guid,
      metaMtimeMs: meta.metaMtimeMs,
      metaSize: meta.metaSize,
      fileBase,
      classes: parsed.classes,
      topDecls: parsed.topDecls,
    };
    touchedPaths.add(rel);
    anyScriptMutated = true;
  }

  const deletedRelPaths = [];
  if (prevScripts) {
    for (const oldRel of Object.keys(prevScripts)) {
      if (!curScripts[oldRel]) {
        deletedRelPaths.push(oldRel);
        anyScriptMutated = true;
      }
    }
  } else {
    anyScriptMutated = true;
  }

  // Không có .cs hay .meta nào thay đổi -> xong ngay (< 1 ms)
  if (!anyScriptMutated && prevState && !seedOnly) {
    watchState.dirtyCs.clear();
    armWatchedFlagAfterPoll(prevState, watchState);
    return { warnings: [], structured: [], triggered: false, ms: +(performance.now() - t0).toFixed(2) };
  }

  // Đường tắt khi chỉ sửa thân hàm (không xóa/thêm file .cs, GUID giữ nguyên, cấu trúc lớp & field serialize không đổi, MonoScript gắn được):
  // tránh phân loại lại toàn bộ ~1.000 script và tránh ghi đồng bộ JSON lớn trên đường găng compile (< 1 ms).
  if (!seedOnly && prevState && !seededFromHotpatch && prevScripts && deletedRelPaths.length === 0 && touchedPaths.size > 0) {
    let structureUnchanged = true;
    for (const rel of touchedPaths) {
      const oldSc = prevScripts[rel];
      const newSc = curScripts[rel];
      if (!oldSc || oldSc.guid !== newSc.guid) { structureUnchanged = false; break; }
      const bound = boundDeclOfScript(newSc);
      const safeMonoScript =
        /\/Editor\//i.test(rel) ||
        newSc.classes.length === 0 ||
        (bound && bound.kind === 'class' && !bound.isGeneric && !bound.isAbstract && !bound.isStatic &&
          newSc.classes.every((c) => !c.nested) &&
          (newSc.classes.length === 1 || newSc.classes.some((c) => c.name === newSc.fileBase)));
      if (!safeMonoScript) { structureUnchanged = false; break; }
      if (JSON.stringify(oldSc.classes) !== JSON.stringify(newSc.classes) ||
          JSON.stringify(oldSc.topDecls) !== JSON.stringify(newSc.topDecls)) {
        structureUnchanged = false;
        break;
      }
    }
    if (structureUnchanged) {
      if (commitBaseline) {
        for (const rel of touchedPaths) prevScripts[rel] = curScripts[rel];
        watchState.dirtyCs.clear();
        armWatchedFlagAfterPoll(prevState, watchState);
        scheduleJsonSave(projNorm, stateFile, prevState);
      }
      return { warnings: [], structured: [], triggered: false, ms: +(performance.now() - t0).toFixed(2) };
    }
  }

  const curClassified = classifyProjectClasses(curScripts);
  const warnings = [];
  const structured = [];

  if (!seedOnly && touchedPaths.size > 0) {
    // Kiểm 1: Chỉ trên các file .cs mới / vừa sửa trong lượt này, báo nếu Unity 6000.3 thực sự không gắn được MonoScript
    const attachablePartials = buildAttachablePartialSet(curScripts, curClassified);
    for (const rel of touchedPaths) {
      const issue = findUnattachableRuntimeIssue(rel, curScripts[rel], curClassified.get(rel) || [], attachablePartials);
      if (issue) {
        warnings.push(issue.message);
        structured.push(issue);
      }
    }
  }

  // So với mốc trước: tìm GUID script bị xóa / mất và field serialize bị xóa / đổi tên thiếu [FormerlySerializedAs]
  const deletedGuids = [];
  const removedFields = [];

  if (!seedOnly && prevScripts) {
    const prevClassified = classifyProjectClasses(prevScripts);
    const curByGuid = new Map();
    const curAllClasses = [];
    for (const [rel, sc] of Object.entries(curScripts)) {
      if (sc.guid) curByGuid.set(sc.guid, rel);
      for (const c of curClassified.get(rel) || []) curAllClasses.push(c);
    }

    const seenClassDiffs = new Set();
    for (const [oldRel, oldSc] of Object.entries(prevScripts)) {
      if (!oldSc.guid) continue;
      const newRel = curByGuid.get(oldSc.guid);
      if (!newRel) {
        // GUID cũ biến mất hoàn toàn (xóa file .cs hoặc đổi tên làm mất .meta)
        const oldClasses = prevClassified.get(oldRel) || [];
        const mainName = (oldClasses.find((c) => c.name === oldSc.fileBase) || oldClasses[0])?.name || oldSc.fileBase;
        deletedGuids.push({ guid: oldSc.guid, oldPath: oldRel, className: mainName });
        continue;
      }

      // Cùng GUID script (hoặc cùng nhóm partial / dữ liệu struct & [SerializeReference] lồng nhau): so sánh các field serialize của lớp
      const oldClasses = (prevClassified.get(oldRel) || []).filter((c) => c.isUnityRuntime || c.isUnityEditor || c.isUnitySerializedData || c.name === oldSc.fileBase);
      const newClasses = curClassified.get(newRel) || [];
      for (const oldCls of oldClasses) {
        const diffKey = oldCls.partialGroupKey
          ? `partial:${oldCls.partialGroupKey}`
          : `file:${oldSc.guid}|${oldCls.ns || ''}|${oldCls.name}`;
        if (seenClassDiffs.has(diffKey)) continue;
        seenClassDiffs.add(diffKey);

        const newCls =
          newClasses.find((c) => c.name === oldCls.name && (c.ns || '') === (oldCls.ns || '')) ||
          newClasses.find((c) => c.name === oldCls.name) ||
          (oldCls.partialGroupKey ? curAllClasses.find((c) => c.isPartial && !c.nested && c.name === oldCls.name && (c.ns || '') === (oldCls.ns || '')) : null) ||
          newClasses.find((c) => c.name === curScripts[newRel].fileBase) ||
          (newClasses.length === 1 ? newClasses[0] : null);
        if (!newCls) continue;

        const oldF = oldCls.allFields || oldCls.fields || {};
        const newF = newCls.allFields || newCls.fields || {};
        const formerlyCovered = new Set();
        for (const nf of Object.values(newF)) {
          for (const fm of nf.formerly || []) formerlyCovered.add(fm);
        }
        const unclaimedAdded = Object.keys(newF).filter(
          (k) => !oldF[k] && !(newF[k].formerly || []).some((fm) => oldF[fm])
        );
        const ownGuids = oldCls.partialGuids?.length ? oldCls.partialGuids : [oldSc.guid];
        const isNestedData = !!(oldCls.isUnitySerializedData && !oldCls.isUnityRuntime && !oldCls.isUnityEditor);
        const checkGuids = isNestedData && oldCls.holderGuids?.length
          ? [...new Set([...oldCls.holderGuids, ...ownGuids])]
          : ownGuids;

        for (const fieldName of Object.keys(oldF)) {
          if (newF[fieldName] || formerlyCovered.has(fieldName)) continue;
          const sameTypeAdded = unclaimedAdded.filter((k) => newF[k].type === oldF[fieldName].type);
          removedFields.push({
            guids: checkGuids,
            relPath: newRel,
            className: newCls.name,
            oldField: fieldName,
            addedNames: sameTypeAdded.length === 1 ? sameTypeAdded : unclaimedAdded,
            isNestedData,
            isSerializeReferenceData: !!oldCls.isSerializeReferenceData,
          });
        }
      }
    }
  }

  let triggeredYaml = false;
  if (deletedGuids.length > 0 || removedFields.length > 0) {
    triggeredYaml = true;
    const targetGuids = [
      ...deletedGuids.map((d) => d.guid),
      ...removedFields.flatMap((r) => r.guids),
    ];
    const yamlIdx = loadOrUpdateYamlIndex(projNorm, dDir, watchState, targetGuids);
    const yamlTextCache = new Map();
    const yamlParsedCache = new Map();
    const lruGet = (cache, key) => {
      if (!cache.has(key)) return undefined;
      const val = cache.get(key);
      cache.delete(key);
      cache.set(key, val);
      return val;
    };
    const lruSet = (cache, key, val) => {
      if (cache.has(key)) cache.delete(key);
      else if (cache.size >= MAX_YAML_CACHE) cache.delete(cache.keys().next().value);
      cache.set(key, val);
    };
    const getYamlEntry = (yamlRel) => {
      const hit = lruGet(yamlTextCache, yamlRel);
      if (hit !== undefined) return hit;
      let text = null;
      try { text = fs.readFileSync(`${projNorm}/${yamlRel}`, 'utf8'); } catch (e) { debugSwallow('refcheck:read-yaml', e); text = null; }
      lruSet(yamlTextCache, yamlRel, text);
      return text;
    };
    const getYamlParsed = (yamlRel, text) => {
      let parsed = lruGet(yamlParsedCache, yamlRel);
      if (!parsed) { parsed = parseYamlHierarchy(text); lruSet(yamlParsedCache, yamlRel, parsed); }
      return parsed;
    };

    // Kiểm 2: Script bị xóa / mất GUID mà scene / prefab / asset còn gắn
    for (const del of deletedGuids) {
      const holders = [...(yamlIdx.byGuid.get(del.guid) || [])].sort();
      for (const yamlRel of holders) {
        const text = getYamlEntry(yamlRel);
        if (!text || !text.includes(del.guid)) continue;
        const objs = findObjectsUsingScriptGuid(text, del.guid, path.posix.basename(yamlRel), getYamlParsed(yamlRel, text));
        if (objs.length === 0) continue;
        const sample = objs.slice(0, 4).join(', ') + (objs.length > 4 ? `, +${objs.length - 4} more` : '');
        const msg = `${yamlRel}: ${objs.length} ${objs.length === 1 ? 'object uses' : 'objects use'} the deleted script ${path.posix.basename(del.oldPath)} (${sample})`;
        warnings.push(msg);
        structured.push({
          kind: 'deletedScript',
          file: yamlRel,
          script: del.oldPath,
          guid: del.guid,
          count: objs.length,
          objects: objs.slice(0, 10),
          message: msg,
        });
      }
    }

    // Kiểm 3: Field serialize bị xóa / đổi tên thiếu [FormerlySerializedAs] mà scene / prefab / asset còn lưu dữ liệu cũ
    for (const rf of removedFields) {
      const directFiles = new Set();
      for (const g of rf.guids) {
        for (const f of yamlIdx.byGuid.get(g) || []) directFiles.add(f);
      }
      // BFS qua Prefab & Prefab Variant nhiều tầng để bắt mọi PrefabInstance override đúng prefab chứa script này (và tránh báo nhầm sang prefab khác)
      const relatedPrefabGuids = new Set();
      const prefabQueue = [...directFiles].filter((f) => f.endsWith('.prefab'));
      const seenPrefabs = new Set(prefabQueue);
      while (prefabQueue.length > 0) {
        const pf = prefabQueue.shift();
        const pMeta = readMetaInfo(projNorm, pf);
        if (!pMeta.guid || relatedPrefabGuids.has(pMeta.guid)) continue;
        relatedPrefabGuids.add(pMeta.guid);
        for (const sf of yamlIdx.byGuid.get(pMeta.guid) || []) {
          directFiles.add(sf);
          if (sf.endsWith('.prefab') && !seenPrefabs.has(sf)) {
            seenPrefabs.add(sf);
            prefabQueue.push(sf);
          }
        }
      }

      for (const yamlRel of [...directFiles].sort()) {
        const text = getYamlEntry(yamlRel);
        if (!text || !text.includes(rf.oldField)) continue;
        const parsed = getYamlParsed(yamlRel, text);
        const objs = [];
        for (const g of rf.guids) {
          for (const o of findObjectsStoringSerializedField(text, g, rf.oldField, path.posix.basename(yamlRel), parsed, relatedPrefabGuids, rf)) {
            if (!objs.includes(o)) objs.push(o);
          }
        }
        if (objs.length === 0) continue;
        const sample = objs.slice(0, 4).join(', ') + (objs.length > 4 ? `, +${objs.length - 4} more` : '');
        const hint = formatFormerlyHint(rf.className, rf.oldField, rf.addedNames);
        const msg = `${yamlRel}: ${objs.length} ${objs.length === 1 ? 'object stores' : 'objects store'} serialized field "${rf.oldField}" removed from ${rf.className} (${sample}) — ${hint}`;
        warnings.push(msg);
        structured.push({
          kind: 'removedSerializedField',
          file: yamlRel,
          script: rf.relPath,
          className: rf.className,
          oldField: rf.oldField,
          suggestedNewField: rf.addedNames.length === 1 ? rf.addedNames[0] : null,
          count: objs.length,
          objects: objs.slice(0, 10),
          message: msg,
        });
      }
    }
  }

  if (commitBaseline) {
    const nextState = {
      version: SCRIPT_CACHE_VERSION,
      scripts: curScripts,
      dirStamps: collectScriptDirStamps(projNorm, Object.keys(curScripts)),
      watched: false,
    };
    memState.set(projNorm, nextState);
    watchState.dirtyCs.clear();
    armWatchedFlagAfterPoll(nextState, watchState);
    writeJsonSafe(stateFile, nextState);
  }

  return {
    warnings,
    structured,
    triggered: triggeredYaml || warnings.length > 0,
    ms: +(performance.now() - t0).toFixed(2),
  };
}
