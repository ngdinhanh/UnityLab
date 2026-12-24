// fs-journal.mjs — một bộ theo dõi thư mục (fs.watch recursive) cho mỗi project trong tiến trình sống lâu (cliserve / mcp),
// giữ bảng mtime + kích thước file .cs / .asmdef / .asmref / .rsp trong bộ nhớ để bỏ quét đệ quy hàng nghìn thư mục ở mỗi lệnh.
import fs from 'node:fs';
import path from 'node:path';
import { canWatchRefProject, onStopWatchers } from './refcheck.mjs';
import { debugSwallow } from './debug-log.mjs';

const SKIP_WALK_DIRS = new Set(['Library', 'Temp', 'Logs', 'obj', '.git']);
const SKIP_CS_DIRS = new Set(['UnityLab', 'LabCode.PsdUiBridge', 'Library', 'Temp', 'Logs', 'obj', '.git']);
const SOURCE_RE = /\.(cs|asmdef|asmref|rsp)$/i;
const CS_RE = /\.cs$/i;
const ASMDEF_RE = /\.asmdef$/i;
const KNOWN_NON_DIR_EXT_RE = /\.(meta|tmp|bak|png|jpe?g|tga|psd|bmp|gif|webp|wav|mp3|ogg|fbx|obj|mat|anim|controller|shader|cginc|hlsl|shadergraph|shadersubgraph|vfx|json|txt|xml|yaml|yml|bytes|dll|pdb|so|aar|jar|ttf|otf|prefab|unity|asset|lighting|physicmaterial|physicsmaterial2d|rendertexture|spriteatlas|spriteatlasv2|uxml|uss)$/i;

let enabled = false;
const journals = new Map(); // normProjectLower -> { root, realRoot, files: Map<rel, { mtimeMs, size }>, watchers: FSWatcher[], dirty: boolean, needsReattach: boolean, reattachAttempts: number, nextReattachAt: number, pendingDeletes: Map, lastUsed: number }

export function enableFsJournal(on = true) {
  enabled = !!on;
  if (!enabled) stopFsJournals();
}

function closeJournal(j) {
  for (const w of j.watchers) {
    try { w.close(); } catch (e) { debugSwallow('fs-journal:close-watcher', e); }
  }
  j.watchers.length = 0;
  if (j.pendingDeletes) {
    for (const entry of j.pendingDeletes.values()) {
      clearTimeout(entry.timer);
    }
    j.pendingDeletes.clear();
  }
}

export function stopFsJournal(project) {
  if (!project) { stopFsJournals(); return; }
  const target = keyOf(project);
  let targetReal = target;
  try { targetReal = fs.realpathSync.native(project).replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase(); } catch (e) { debugSwallow('fs-journal:realpath-stop', e); }
  for (const [k, j] of journals.entries()) {
    const kNorm = k.replace(/\\/g, '/').replace(/\/+$/, '');
    const tNorm = target.replace(/\\/g, '/').replace(/\/+$/, '');
    if (
      kNorm === tNorm || kNorm.startsWith(tNorm + '/') || tNorm.startsWith(kNorm + '/') ||
      kNorm === targetReal || kNorm.startsWith(targetReal + '/')
    ) {
      closeJournal(j);
      journals.delete(k);
    }
  }
}

export function stopFsJournals() {
  for (const j of journals.values()) closeJournal(j);
  journals.clear();
}

// Tự động đóng handle fs-journal tại mọi điểm gọi stopRefWatchers(project) (unityDown, workerRemove, finalizeJunction, uninstall...)
onStopWatchers(stopFsJournal);

function keyOf(project) {
  return path.resolve(project).toLowerCase();
}

function hasIgnoredSegment(rel) {
  const parts = rel.split('/');
  for (let i = 0; i < parts.length; i++) {
    const seg = parts[i];
    if (!seg || seg.startsWith('.') || seg.endsWith('~')) return true;
  }
  return false;
}

function isSkippedForCsScan(rel) {
  const parts = rel.split('/');
  for (let i = 1; i < parts.length - 1; i++) {
    if (SKIP_CS_DIRS.has(parts[i])) return true;
  }
  return false;
}

function walkRoot(project, sub, files) {
  const start = path.join(project, sub);
  const walk = (absDir, relPrefix) => {
    let entries;
    try { entries = fs.readdirSync(absDir, { withFileTypes: true }); } catch { return; }
    for (const e of entries) {
      const n = e.name;
      if (n.startsWith('.') || n.endsWith('~')) continue;
      const full = path.join(absDir, n);
      const rel = `${relPrefix}/${n}`;
      if (e.isDirectory()) {
        if (SKIP_WALK_DIRS.has(n)) continue;
        walk(full, rel);
      } else if (e.isFile() && SOURCE_RE.test(n)) {
        try {
          const st = fs.statSync(full);
          files.set(rel, { mtimeMs: Math.floor(st.mtimeMs), size: st.size });
        } catch (err) { debugSwallow('fs-journal:walk-stat', err); }
      }
    }
  };
  walk(start, sub);
}

function updateJournalFile(j, normRel, full, eventType, st) {
  let keyRel = normRel;
  // Trên NTFS (không phân biệt hoa thường), đổi tên chỉ đổi chữ hoa/thường vẫn statSync được tên cũ -> lấy casing thật trên đĩa và xóa bản trùng cũ
  if (eventType === 'rename' && process.platform === 'win32') {
    try {
      const realFull = fs.realpathSync.native(full);
      const relFromReal = path.relative(j.realRoot, realFull).replace(/\\/g, '/');
      if (relFromReal && !relFromReal.startsWith('..') && !path.isAbsolute(relFromReal)) {
        keyRel = relFromReal;
      } else {
        const dirPart = path.posix.dirname(normRel);
        keyRel = dirPart === '.' ? path.basename(realFull) : `${dirPart}/${path.basename(realFull)}`;
      }
    } catch (e) { debugSwallow('fs-journal:realpath-rename', e); }
    const lower = keyRel.toLowerCase();
    for (const k of j.files.keys()) {
      if (k !== keyRel && k.toLowerCase() === lower) j.files.delete(k);
    }
  }
  j.files.set(keyRel, { mtimeMs: Math.floor(st.mtimeMs), size: st.size });
}

function deleteJournalFile(j, normRel) {
  if (!j.files.delete(normRel) && process.platform === 'win32') {
    const lower = normRel.toLowerCase();
    for (const k of j.files.keys()) {
      if (k.toLowerCase() === lower) { j.files.delete(k); break; }
    }
  }
}

function verifyPendingDelete(j, normRel, full) {
  try {
    const st = fs.statSync(full);
    if (st.isFile()) {
      updateJournalFile(j, normRel, full, 'rename', st);
    } else {
      deleteJournalFile(j, normRel);
    }
  } catch (err) {
    if (err?.code === 'ENOENT' || err?.code === 'ENOTDIR') {
      deleteJournalFile(j, normRel);
    } else {
      j.dirty = true;
      debugSwallow('fs-journal:verify-delete', err);
    }
  }
}

function scheduleWatcherBackoff(j) {
  closeJournal(j);
  j.dirty = true;
  j.needsReattach = true;
  j.reattachAttempts = Math.min((j.reattachAttempts || 0) + 1, 6);
  j.nextReattachAt = Date.now() + Math.min(30000, 250 * (2 ** (j.reattachAttempts - 1)));
}

function attachWatchers(j) {
  closeJournal(j);
  for (const sub of ['Assets', 'Packages']) {
    const dir = path.join(j.root, sub);
    if (!fs.existsSync(dir)) continue;
    try {
      const w = fs.watch(dir, { recursive: true }, (eventType, filename) => {
        if (!filename) { j.dirty = true; return; }
        const normRel = `${sub}/${String(filename).replace(/\\/g, '/')}`;
        if (hasIgnoredSegment(normRel)) return;
        const normParts = normRel.split('/');
        for (let i = 1; i < normParts.length - 1; i++) {
          if (SKIP_WALK_DIRS.has(normParts[i])) return;
        }
        if (SOURCE_RE.test(normRel)) {
          const full = path.join(j.root, normRel);
          const delKey = normRel.toLowerCase();
          const prevPending = j.pendingDeletes.get(delKey);
          if (prevPending) {
            clearTimeout(prevPending.timer);
            j.pendingDeletes.delete(delKey);
          }
          try {
            const st = fs.statSync(full);
            if (st.isFile()) {
              updateJournalFile(j, normRel, full, eventType, st);
            } else {
              deleteJournalFile(j, normRel);
            }
          } catch (err) {
            if (['ENOENT', 'EPERM', 'EBUSY', 'EACCES'].includes(err?.code)) {
              const timer = setTimeout(() => {
                j.pendingDeletes.delete(delKey);
                verifyPendingDelete(j, normRel, full);
              }, 40);
              timer.unref?.();
              j.pendingDeletes.set(delKey, { timer, normRel, full });
            } else {
              debugSwallow('fs-journal:stat', err);
              deleteJournalFile(j, normRel);
            }
          }
        } else if (eventType === 'rename' && !KNOWN_NON_DIR_EXT_RE.test(normRel)) {
          // Chỉ đánh dấu bẩn khi có thể là thư mục được đổi tên / chuyển vào / xóa (bỏ qua mọi file .tmp/.meta/.png... bị xóa)
          const full = path.join(j.root, normRel);
          try {
            if (!fs.existsSync(full)) {
              // Chỉ đánh bẩn nếu có ít nhất 1 file source cũ nằm dưới tiền tố này (chính là thư mục chứa source vừa bị xóa/di chuyển)
              const prefix = normRel.toLowerCase() + '/';
              for (const k of j.files.keys()) {
                if (k.toLowerCase().startsWith(prefix)) { j.dirty = true; break; }
              }
            } else if (fs.statSync(full).isDirectory()) {
              j.dirty = true;
            }
          } catch (err) { debugSwallow('fs-journal:dir-check', err); }
        }
      });
      w.on('error', (err) => {
        debugSwallow('fs-journal:watch-error', err);
        scheduleWatcherBackoff(j);
      });
      w.unref?.();
      j.watchers.push(w);
    } catch (err) {
      debugSwallow('fs-journal:attach-error', err);
      scheduleWatcherBackoff(j);
      return false;
    }
  }
  j.needsReattach = false;
  j.reattachAttempts = 0;
  j.nextReattachAt = 0;
  return true;
}

function evictOldestJournal() {
  let oldestKey = null;
  let oldestAt = Infinity;
  for (const [k, j] of journals.entries()) {
    if (j.lastUsed < oldestAt) { oldestAt = j.lastUsed; oldestKey = k; }
  }
  if (oldestKey !== null) {
    closeJournal(journals.get(oldestKey));
    journals.delete(oldestKey);
  }
}

function getOrBuildJournal(project) {
  if (!enabled || process.platform !== 'win32') return null;
  if (!canWatchRefProject(project)) return null;
  const key = keyOf(project);
  let j = journals.get(key);
  if (!j) {
    if (journals.size >= 8) evictOldestJournal();
    const absRoot = path.resolve(project);
    let realRoot = absRoot;
    try { realRoot = fs.realpathSync.native(absRoot); } catch (e) { debugSwallow('fs-journal:realpath-root', e); }
    j = {
      root: absRoot,
      realRoot,
      files: new Map(),
      watchers: [],
      dirty: true,
      needsReattach: false,
      reattachAttempts: 0,
      nextReattachAt: 0,
      pendingDeletes: new Map(),
      lastUsed: Date.now(),
    };
    journals.set(key, j);
    if (!attachWatchers(j)) return null;
  } else if (j.needsReattach) {
    if (Date.now() < j.nextReattachAt) return null;
    if (!attachWatchers(j)) return null;
  }
  j.lastUsed = Date.now();
  if (j.pendingDeletes.size > 0) {
    for (const [delKey, entry] of [...j.pendingDeletes.entries()]) {
      clearTimeout(entry.timer);
      j.pendingDeletes.delete(delKey);
      verifyPendingDelete(j, entry.normRel, entry.full);
    }
  }
  if (j.dirty) {
    j.files.clear();
    walkRoot(j.root, 'Assets', j.files);
    walkRoot(j.root, 'Packages', j.files);
    j.dirty = false;
  }
  return j;
}

// Khớp từng file với scanCsFiles trong shared.mjs (bỏ thư mục UnityLab / LabCode.PsdUiBridge...)
export function getJournalCsFiles(project) {
  const j = getOrBuildJournal(project);
  if (!j) return null;
  const out = {};
  for (const [rel, meta] of j.files) {
    if (CS_RE.test(rel) && !isSkippedForCsScan(rel)) out[rel] = { mtimeMs: meta.mtimeMs, size: meta.size };
  }
  return out;
}

// Danh sách file .asmdef đang được theo dõi bởi fs-journal (tránh walk toàn bộ Assets/ + Packages/ ở mỗi lệnh compile)
export function getJournalAsmdefFiles(project) {
  const j = getOrBuildJournal(project);
  if (!j) return null;
  const out = [];
  for (const [rel, meta] of j.files) {
    if (ASMDEF_RE.test(rel) && !isSkippedForCsScan(rel)) {
      out.push({ rel, full: path.join(j.root, rel), mtimeMs: meta.mtimeMs, size: meta.size });
    }
  }
  return out;
}

// Khớp từng byte với quickSourceSig trong client.mjs (Assets/ + Packages/ gồm .cs/.asmdef/.asmref/.rsp + Packages/manifest.json, nối bằng '\n')
export function getJournalSourceSig(project) {
  const j = getOrBuildJournal(project);
  if (!j) return null;
  const parts = [];
  for (const [rel, meta] of j.files) {
    parts.push(`${rel}:${meta.size}:${meta.mtimeMs}`);
  }
  const mf = path.join(j.root, 'Packages', 'manifest.json');
  try {
    const st = fs.statSync(mf);
    parts.push(`Packages/manifest.json:${st.size}:${Math.floor(st.mtimeMs)}`);
  } catch (e) { debugSwallow('fs-journal:stat-manifest', e); }
  parts.sort();
  return parts.join('\n');
}
