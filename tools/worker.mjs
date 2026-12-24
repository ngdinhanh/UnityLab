// worker.mjs — Editor phụ (worker): bản sao nhẹ của một project để chạy test / Play / chụp / eval song song với Editor chính,
// không chiếm Editor người dùng đang làm. Mỗi worker là một thư mục project riêng:
//   %LOCALAPPDATA%\UnityLab\workers\<tên game>-<hash 8>\<tên worker>\   (đổi gốc bằng biến UNITYLAB_WORKERS)
//     Assets, Packages, ProjectSettings   junction trỏ về project gốc: sửa ở gốc là worker thấy (compile / refresh trong worker để nạp)
//     Library                             chép từ gốc (robocopy, bỏ Library/UnityLab của gốc) để khỏi import lại từ đầu
//     UnityLabWorker.json                 { source, name, createdAt, library }: client.mjs dựa vào đây để chặn lệnh ghi xuống Assets dùng chung
//     Library.copying                     có mặt trong lúc chép Library: lần chép trước bị ngắt giữa chừng (Ctrl+C, agent hết giờ) thì lần sau
//                                         bỏ Library dở và chép lại, không mở Unity trên cơ sở dữ liệu asset chép thiếu
// Cổng lệnh của bridge tính theo đường dẫn project nên worker có cổng riêng; Temp/ riêng nên Unity không báo "project đang mở".
// Unity thấy Assets là junction thì tắt directory monitoring ở worker (refresh quét cả thư mục, vẫn nhanh với project vừa).
// Chép Library lúc Editor gốc đang mở có thể chép phải cơ sở dữ liệu asset đang ghi dở: khi đó từ chối, trừ khi --import (worker import từ đầu).
import fs from 'node:fs';
import path from 'node:path';
import crypto from 'node:crypto';
import { spawnSync, spawn } from 'node:child_process';
import { norm, isUnityProject, readJson, status, unityRunning, unityUp, unityDown, workerInfo, WORKER_FILE } from './client.mjs';
import { stopRefWatchers } from './refcheck.mjs';
import { removeManagedDirSync, syncSleep } from './orphan-workers.mjs';
import { unitylabHome, pidAlive, evictStale, evictStaleAsync } from './state-file.mjs';
import { debugSwallow } from './debug-log.mjs';

const LINKS = ['Assets', 'Packages', 'ProjectSettings'];
const COPYING_MARK = 'Library.copying';

export function workersRoot(source) {
  const base = process.env.UNITYLAB_WORKERS || path.join(unitylabHome(), 'workers');
  const src = norm(source);
  const hash = crypto.createHash('sha1').update(src.toLowerCase()).digest('hex').slice(0, 8);
  return path.join(base, `${path.basename(src)}-${hash}`);
}

export function workerPath(source, name = 'w1') {
  if (!/^[A-Za-z0-9_-]{1,32}$/.test(name)) throw new Error(`invalid worker name "${name}" (letters, digits, - and _, up to 32)`);
  return path.join(workersRoot(source), name);
}

// project gốc của một đường dẫn: chính nó, hoặc gốc của worker
export function sourceOf(project) {
  return workerInfo(project)?.source ?? project;
}

export function listWorkers(source) {
  const root = workersRoot(source);
  if (!fs.existsSync(root)) return [];
  return fs.readdirSync(root, { withFileTypes: true }).filter((d) => d.isDirectory())
    .map((d) => ({ name: d.name, path: path.join(root, d.name), info: workerInfo(path.join(root, d.name)) }))
    .filter((w) => w.info);
}

// junction dir/<name> -> source/<name>; đã có thì phải đúng là junction về đó
function link(source, dir, name) {
  const target = path.join(source, name), p = path.join(dir, name);
  let st = null;
  try { st = fs.lstatSync(p); } catch (e) { debugSwallow('worker:lstat', e); }
  if (st) {
    if (!st.isSymbolicLink() || norm(fs.realpathSync(p)).toLowerCase() !== norm(fs.realpathSync(target)).toLowerCase())
      throw new Error(`${p} exists but is not a link to ${target}: remove the worker (worker rm) and create it again`);
    return;
  }
  fs.symlinkSync(target, p, 'junction');
}

// Hardlink các file bất biến trong Library/Artifacts (AssetDatabase v2 content-addressed) khi cùng ổ NTFS để tiết kiệm thời gian + dung lượng đĩa
function hardlinkDir(srcDir, dstDir) {
  fs.mkdirSync(dstDir, { recursive: true });
  let entries;
  try { entries = fs.readdirSync(srcDir, { withFileTypes: true }); } catch { return; }
  for (const ent of entries) {
    const s = path.join(srcDir, ent.name);
    const d = path.join(dstDir, ent.name);
    if (ent.isDirectory()) {
      hardlinkDir(s, d);
    } else if (ent.isFile()) {
      try { fs.linkSync(s, d); }
      catch { fs.copyFileSync(s, d); }
    }
  }
}

// robocopy Library gốc -> worker (đa luồng; bỏ dữ liệu của bridge gốc và các file khóa runtime; cùng ổ NTFS thì hardlink Library/Artifacts)
function copyLibrary(source, dir) {
  const from = path.join(source, 'Library'), to = path.join(dir, 'Library');
  const skip = ['UnityLab', 'PsdUiBridge'].map((n) => path.join(from, n));
  const artifactsFrom = path.join(from, 'Artifacts');
  const sameDrive = path.parse(from).root.toLowerCase() === path.parse(to).root.toLowerCase();
  const canHardlinkArtifacts = sameDrive && fs.existsSync(artifactsFrom);
  if (canHardlinkArtifacts) skip.push(artifactsFrom);
  const r = spawnSync('robocopy', [from, to, '/E', '/XD', ...skip, '/XF', 'ilpp.pid', 'SourceAssetDB-lock', 'ArtifactDB-lock', '/MT:16', '/R:1', '/W:1', '/NFL', '/NDL', '/NJH', '/NJS', '/NP'],
    { encoding: 'utf8', windowsHide: true });
  // robocopy: mã thoát < 8 là thành công (1 = có chép file)
  if (r.error || r.status === null || r.status >= 8) {
    fs.rmSync(to, { recursive: true, force: true });
    throw new Error(`copying Library failed (robocopy exit ${r.status ?? r.error?.message}): ${(r.stdout || '').trim().split(/\r?\n/).slice(-3).join(' ')}`);
  }
  if (canHardlinkArtifacts) {
    try {
      hardlinkDir(artifactsFrom, path.join(to, 'Artifacts'));
    } catch (e) {
      fs.rmSync(to, { recursive: true, force: true });
      throw new Error(`hardlinking Library/Artifacts failed: ${e.message}`);
    }
  }
}

function acquireWorkerLock(lockFile, timeoutMs = 120000) {
  fs.mkdirSync(path.dirname(lockFile), { recursive: true });
  const t0 = Date.now();
  const token = crypto.randomBytes(6).toString('hex');
  while (Date.now() - t0 < timeoutMs) {
    try {
      const fd = fs.openSync(lockFile, 'wx');
      try { fs.writeSync(fd, JSON.stringify({ pid: process.pid, at: Date.now(), token })); } finally { fs.closeSync(fd); }
      return () => {
        try {
          const raw = fs.readFileSync(lockFile, 'utf8');
          if (JSON.parse(raw)?.token === token) evictStale(lockFile, raw);
        } catch (e) { debugSwallow('worker:release-lock', e); }
      };
    } catch (e) {
      if (e?.code === 'ENOENT') {
        fs.mkdirSync(path.dirname(lockFile), { recursive: true });
        continue;
      }
      if (['EPERM', 'EBUSY', 'EACCES'].includes(e?.code)) {
        syncSleep(20);
        continue;
      }
      if (e?.code !== 'EEXIST') return () => {};
      let raw = null, info = null;
      try { raw = fs.readFileSync(lockFile, 'utf8'); } catch { continue; }
      try { info = JSON.parse(raw); } catch (e2) { debugSwallow('worker:parse-lock', e2); }
      let age = 0;
      try { age = Date.now() - fs.statSync(lockFile).mtimeMs; } catch { continue; }
      if ((info?.pid && info.pid !== process.pid && !pidAlive(info.pid)) || (!info && age > 2000) || age > 300000) {
        evictStale(lockFile, raw);
        continue;
      }
      syncSleep(100);
    }
  }
  throw new Error(`Timed out waiting for worker creation lock ${lockFile}`);
}

// Tạo worker nếu chưa có. -> { path, created, library: 'copied' | 'kept' | 'import', libraryMs }
export function createWorker(source, name = 'w1', { importFresh = false, log } = {}) {
  source = norm(source);
  if (!isUnityProject(source)) throw new Error(`${source} is not a Unity project`);
  if (workerInfo(source)) throw new Error(`${source} is itself a worker: create workers from the main project (${workerInfo(source).source})`);
  const dir = workerPath(source, name);
  const releaseLock = acquireWorkerLock(`${dir}.lock`);
  try {
  const infoFile = path.join(dir, WORKER_FILE);
  const created = !fs.existsSync(infoFile);
  // kiểm hết trước khi tạo gì: bị từ chối thì không để lại thư mục dở
  let library = 'kept', libraryMs = 0;
  const copying = path.join(dir, COPYING_MARK);
  if (fs.existsSync(copying)) {
    // lần chép Library trước chưa xong: Library trong worker là bản dở
    if (unityRunning(dir)) throw new Error(`the Library of worker "${name}" was only partly copied, but a Unity Editor has the worker open: close it (worker down) and run worker up again`);
    log?.('the previous Library copy did not finish: copying it again');
    fs.rmSync(path.join(dir, 'Library'), { recursive: true, force: true });
  }
  if (!fs.existsSync(path.join(dir, 'Library'))) {
    library = importFresh || !fs.existsSync(path.join(source, 'Library')) ? 'import' : 'copied';
    if (library === 'copied' && unityRunning(source))
      throw new Error('a Unity Editor has the source project open: copying its Library now may copy a half-written asset database. ' +
        'Close that Editor (or `down` if it is a headless Unity), or pass --import (MCP: import: true) to let the worker import everything from scratch (slow for big projects)');
  }
  fs.mkdirSync(dir, { recursive: true });
  for (const n of LINKS) link(source, dir, n);
  // ghi trước khi chép Library: chép hỏng giữa chừng thì worker rm / worker up lại vẫn nhận ra thư mục này
  if (created) fs.writeFileSync(infoFile, JSON.stringify({ source, name, createdAt: new Date().toISOString(), library }, null, 2));
  const manifest = readJson(path.join(source, 'Packages', 'manifest.json'), {});
  const local = Object.entries(manifest.dependencies || {}).filter(([, v]) => /^file:(?![A-Za-z]:|\/)/.test(String(v)));
  if (local.length) log?.(`warning: Packages/manifest.json has relative local packages (${local.map(([k]) => k).join(', ')}): they resolve against the worker folder and may be missing there`);
  if (library === 'copied') {
    const t0 = Date.now();
    log?.(`copying Library (${source} -> ${dir})...`);
    fs.writeFileSync(copying, JSON.stringify({ pid: process.pid, at: new Date().toISOString() }));
    copyLibrary(source, dir);
    fs.rmSync(copying, { force: true });
    libraryMs = Date.now() - t0;
  } else if (fs.existsSync(copying)) {
    fs.rmSync(copying, { force: true }); // import từ đầu: không còn bản chép dở nào
  }
  return { path: dir, source, created, library, libraryMs };
  } finally {
    releaseLock();
  }
}

async function acquireWorkerLockAsync(lockFile, timeoutMs = 120000) {
  fs.mkdirSync(path.dirname(lockFile), { recursive: true });
  const t0 = Date.now();
  const token = crypto.randomBytes(6).toString('hex');
  while (Date.now() - t0 < timeoutMs) {
    try {
      const fd = fs.openSync(lockFile, 'wx');
      try { fs.writeSync(fd, JSON.stringify({ pid: process.pid, at: Date.now(), token })); } finally { fs.closeSync(fd); }
      return async () => {
        try {
          const raw = fs.readFileSync(lockFile, 'utf8');
          if (JSON.parse(raw)?.token === token) await evictStaleAsync(lockFile, raw);
        } catch (e) { debugSwallow('worker:release-lock-async', e); }
      };
    } catch (e) {
      if (e?.code === 'ENOENT') {
        fs.mkdirSync(path.dirname(lockFile), { recursive: true });
        continue;
      }
      if (['EPERM', 'EBUSY', 'EACCES'].includes(e?.code)) {
        await new Promise((r) => setTimeout(r, 20));
        continue;
      }
      if (e?.code !== 'EEXIST') return async () => {};
      let raw = null, info = null;
      try { raw = fs.readFileSync(lockFile, 'utf8'); } catch { continue; }
      try { info = JSON.parse(raw); } catch (e2) { debugSwallow('worker:parse-lock', e2); }
      let age = 0;
      try { age = Date.now() - fs.statSync(lockFile).mtimeMs; } catch { continue; }
      if ((info?.pid && info.pid !== process.pid && !pidAlive(info.pid)) || (!info && age > 2000) || age > 300000) {
        await evictStaleAsync(lockFile, raw);
        continue;
      }
      await new Promise((r) => setTimeout(r, 100));
    }
  }
  throw new Error(`Timed out waiting for worker creation lock ${lockFile}`);
}

async function hardlinkDirAsync(srcDir, dstDir) {
  await fs.promises.mkdir(dstDir, { recursive: true });
  let entries;
  try { entries = await fs.promises.readdir(srcDir, { withFileTypes: true }); } catch { return; }
  const CONC = 32;
  let idx = 0;
  const worker = async () => {
    while (idx < entries.length) {
      const ent = entries[idx++];
      const s = path.join(srcDir, ent.name);
      const d = path.join(dstDir, ent.name);
      if (ent.isDirectory()) {
        await hardlinkDirAsync(s, d);
      } else if (ent.isFile()) {
        try { await fs.promises.link(s, d); }
        catch { await fs.promises.copyFile(s, d); }
      }
    }
  };
  await Promise.all(Array.from({ length: Math.min(CONC, entries.length || 1) }, worker));
}

async function copyLibraryAsync(source, dir) {
  const from = path.join(source, 'Library'), to = path.join(dir, 'Library');
  const skip = ['UnityLab', 'PsdUiBridge'].map((n) => path.join(from, n));
  const artifactsFrom = path.join(from, 'Artifacts');
  const sameDrive = path.parse(from).root.toLowerCase() === path.parse(to).root.toLowerCase();
  const canHardlinkArtifacts = sameDrive && fs.existsSync(artifactsFrom);
  if (canHardlinkArtifacts) skip.push(artifactsFrom);
  const rcArgs = [from, to, '/E', '/XD', ...skip, '/XF', 'ilpp.pid', 'SourceAssetDB-lock', 'ArtifactDB-lock', '/MT:16', '/R:1', '/W:1', '/NFL', '/NDL', '/NJH', '/NJS', '/NP'];
  const r = await new Promise((resolve) => {
    const child = spawn('robocopy', rcArgs, { windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] });
    let stdout = '';
    child.stdout?.on('data', (c) => { stdout += String(c); });
    child.on('error', (error) => resolve({ error, status: null, stdout }));
    child.on('close', (code) => resolve({ error: null, status: code, stdout }));
  });
  if (r.error || r.status === null || r.status >= 8) {
    fs.rmSync(to, { recursive: true, force: true });
    throw new Error(`copying Library failed (robocopy exit ${r.status ?? r.error?.message}): ${(r.stdout || '').trim().split(/\r?\n/).slice(-3).join(' ')}`);
  }
  if (canHardlinkArtifacts) {
    try {
      await hardlinkDirAsync(artifactsFrom, path.join(to, 'Artifacts'));
    } catch (e) {
      fs.rmSync(to, { recursive: true, force: true });
      throw new Error(`hardlinking Library/Artifacts failed: ${e.message}`);
    }
  }
}

export async function createWorkerAsync(source, name = 'w1', { importFresh = false, log } = {}) {
  source = norm(source);
  if (!isUnityProject(source)) throw new Error(`${source} is not a Unity project`);
  if (workerInfo(source)) throw new Error(`${source} is itself a worker: create workers from the main project (${workerInfo(source).source})`);
  const dir = workerPath(source, name);
  const releaseLock = await acquireWorkerLockAsync(`${dir}.lock`);
  try {
    const infoFile = path.join(dir, WORKER_FILE);
    const created = !fs.existsSync(infoFile);
    let library = 'kept', libraryMs = 0;
    const copying = path.join(dir, COPYING_MARK);
    if (fs.existsSync(copying)) {
      if (unityRunning(dir)) throw new Error(`the Library of worker "${name}" was only partly copied, but a Unity Editor has the worker open: close it (worker down) and run worker up again`);
      log?.('the previous Library copy did not finish: copying it again');
      fs.rmSync(path.join(dir, 'Library'), { recursive: true, force: true });
    }
    if (!fs.existsSync(path.join(dir, 'Library'))) {
      library = importFresh || !fs.existsSync(path.join(source, 'Library')) ? 'import' : 'copied';
      if (library === 'copied' && unityRunning(source))
        throw new Error('a Unity Editor has the source project open: copying its Library now may copy a half-written asset database. ' +
          'Close that Editor (or `down` if it is a headless Unity), or pass --import (MCP: import: true) to let the worker import everything from scratch (slow for big projects)');
    }
    fs.mkdirSync(dir, { recursive: true });
    for (const n of LINKS) link(source, dir, n);
    if (created) fs.writeFileSync(infoFile, JSON.stringify({ source, name, createdAt: new Date().toISOString(), library }, null, 2));
    const manifest = readJson(path.join(source, 'Packages', 'manifest.json'), {});
    const local = Object.entries(manifest.dependencies || {}).filter(([, v]) => /^file:(?![A-Za-z]:|\/)/.test(String(v)));
    if (local.length) log?.(`warning: Packages/manifest.json has relative local packages (${local.map(([k]) => k).join(', ')}): they resolve against the worker folder and may be missing there`);
    if (library === 'copied') {
      const t0 = Date.now();
      log?.(`copying Library (${source} -> ${dir})...`);
      fs.writeFileSync(copying, JSON.stringify({ pid: process.pid, at: new Date().toISOString() }));
      await copyLibraryAsync(source, dir);
      fs.rmSync(copying, { force: true });
      libraryMs = Date.now() - t0;
    } else if (fs.existsSync(copying)) {
      fs.rmSync(copying, { force: true });
    }
    return { path: dir, source, created, library, libraryMs };
  } finally {
    await releaseLock();
  }
}

// Tạo (nếu cần) rồi mở Unity chạy ẩn cho worker, chờ bridge sẵn sàng. -> { path, created, library, libraryMs, started, status, ms }
export async function workerUp(source, name = 'w1', { importFresh = false, timeoutMs = 600000, log } = {}) {
  const t0 = Date.now();
  const w = await createWorkerAsync(source, name, { importFresh, log });
  const u = await unityUp(w.path, { timeoutMs, log });
  return { ...w, started: u.started, status: u.status, ms: Date.now() - t0 };
}

export async function workerDown(source, name = 'w1') {
  const dir = workerPath(source, name);
  if (!workerInfo(dir)) return { ok: true, note: `no worker "${name}"` };
  stopRefWatchers(dir);
  return unityDown(dir);
}

// Gỡ junction trước (chỉ xóa liên kết, không đụng file của game), kiểm lại rồi mới xóa phần còn lại của thư mục worker
export async function workerRemove(source, name = 'w1') {
  const dir = workerPath(source, name);
  if (!fs.existsSync(dir)) return { ok: true, note: `no worker "${name}"` };
  if (!workerInfo(dir)) throw new Error(`${dir} has no ${WORKER_FILE}: not removing a folder UnityLab did not create`);
  stopRefWatchers(dir);
  const d = await unityDown(dir);
  if (!d.ok) return { ok: false, note: `worker still open, not removed: ${d.note}` };
  stopRefWatchers(dir);
  for (const e of fs.readdirSync(dir)) {
    const p = path.join(dir, e);
    if (fs.lstatSync(p).isSymbolicLink()) fs.unlinkSync(p);
  }
  for (const n of LINKS) if (fs.existsSync(path.join(dir, n))) throw new Error(`could not unlink ${path.join(dir, n)}: remove it by hand (only the link, not its contents)`);
  const rm = removeManagedDirSync(dir);
  if (!fs.existsSync(path.join(source, 'Assets'))) throw new Error('the source Assets folder is missing after removing the worker: check the project!');
  if (!rm.ok) {
    return { ok: false, dir: rm.dir, holdingPids: rm.holdingPids, note: `worker "${name}" stopped, but ${rm.error}` };
  }
  return { ok: true, note: `removed worker "${name}" (${dir})` };
}

// -> [{ name, path, running, status? }]
export async function workerList(source) {
  return Promise.all(listWorkers(source).map(async (w) => {
    const s = await status(w.path, 1500);
    return { name: w.name, path: w.path, library: w.info.library, createdAt: w.info.createdAt, running: !!s, status: s || undefined };
  }));
}

export function workerSummary(r) {
  if (r.workers) {
    if (!r.workers.length) return [`no workers for ${r.source} (worker up creates one)`];
    return [`${r.workers.length} worker(s) of ${r.source}:`,
      ...r.workers.map((w) => `  ${w.name} · ${w.running ? `running (bridge ${w.status.codeVersion}${w.status.isPlaying ? ', in Play' : ''})` : 'stopped'} · ${w.path}`)];
  }
  if (r.note) return [r.note];
  const lib = r.library === 'copied' ? `Library copied in ${(r.libraryMs / 1000).toFixed(1)} s` : r.library === 'import' ? 'Library imported from scratch' : 'existing Library';
  return [`worker ${r.created ? 'created' : 'ready'} · ${r.started ? 'started' : 'already running'} in ${Math.round(r.ms / 1000)} s · ${lib}`,
    `  path: ${r.path}`,
    `  use it by passing this path as the project (MCP: project, CLI: --game). It shares Assets with ${r.source}: edit files in the main project, then compile in the worker to load them.`,
    `  read-only: set / edit / asset changes that would write files are refused here (save: false or changes during Play are fine).`];
}
