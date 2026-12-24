// lab.mjs — nhiều phiên AI, một Editor ("lab"). Báo cáo: reports/Nhiều phiên AI trên một Editor.md.
//
// Mỗi phiên AI làm trong một git worktree của game (không Library, không Editor). Một Unity chạy ẩn trên một worktree riêng do UnityLab quản
// lý (lab) phục vụ mọi phiên theo lượt:
//   - code: mỗi phiên có daemon HotPatch riêng (đọc mã nguồn ở worktree của phiên, mốc lấy từ lab); bản vá đầy đủ của phiên được áp vào lab
//     khi phiên tới lượt (Unity khôi phục mọi hàm không có trong bản vá mới), ~20 ms;
//   - asset: file không phải code mà phiên đã đổi so với commit nền của lab được chép đè vào lab rồi Refresh (overlay); scene / prefab / asset
//     Unity lưu trong lượt của phiên được chép ngược về worktree của phiên; đổi sang phiên khác thì lab trả về commit nền;
//   - Play / eval / test / sửa scene: chạy trong lượt giữ lab (lease), xếp hàng FIFO giữa các tiến trình, có nhịp tim.
// Lab không bao giờ biên dịch đủ code của một phiên (đổi DLL của mọi phiên): thay đổi phải biên dịch đủ thì phiên vẫn có lỗi biên dịch ngay
// (Roslyn), còn hành vi kiểm sau khi lab lên nền mới (lab sync) hoặc trên Editor riêng.
//
// Cũng ở đây: sổ các Unity do UnityLab mở (processes.json) và ngưỡng số Editor chạy ẩn, để không có Unity nào mọc ra ngoài tầm kiểm soát.
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import crypto from 'node:crypto';
import { execFileSync, execFile, spawnSync } from 'node:child_process';
import { AsyncLocalStorage } from 'node:async_hooks';
import { call, status, waitStatus, waitStatusOrBridge } from './client/bridge-rpc.mjs';
import { sleep, readJson, norm, installDir } from './client/session-context.mjs';
import { debugSwallow } from './debug-log.mjs';
import { stopRefWatchers } from './refcheck.mjs';
import {
  stopProjectImportWorkers,
  selectImportWorkersToStop,
  removeManagedDirSync,
  stopProjectHotPatchSync,
  waitPidsExitSync,
  findOrphanWorkersUnderRoots,
  queryUnityProcesses,
  editorsForProject,
} from './orphan-workers.mjs';

export {
  stopProjectImportWorkers,
  selectImportWorkersToStop,
  removeManagedDirSync,
  queryUnityProcesses,
  editorsForProject,
};

export const HOME = unitylabHome();
const LABS = path.join(HOME, 'labs.json');
const PROCS = path.join(HOME, 'processes.json');
const CONFIG = path.join(HOME, 'lab-config.json');
const OPEN_SPARES = path.join(HOME, 'open-spares.json');

import { writeJsonAtomic, updateJson, pidAlive, unitylabHome, evictStale } from './state-file.mjs';
import { processIdentity, killVerified, hotPatchExpect, OWNER_FILE, queryProcessesByPid, verifyProcessRecord } from './orphan-workers.mjs';

export function realNorm(p) {
  const n = norm(p);
  try { return norm(fs.realpathSync.native(n)); } catch { return n; }
}

const same = (a, b) => !!a && !!b && (norm(a).toLowerCase() === norm(b).toLowerCase() || realNorm(a).toLowerCase() === realNorm(b).toLowerCase());
const slash = (p) => p.replace(/\\/g, '/');
// B3: ghi nguyên tử (file tạm riêng mỗi tiến trình); sổ dùng chung nhiều tiến trình thì đọc-sửa-ghi qua updateJson (có khóa)
const writeJson = (file, data) => writeJsonAtomic(file, data);

export function git(cwd, args, { input, maxBuffer = 256 << 20 } = {}) {
  return execFileSync('git', ['-C', cwd, ...args], { encoding: 'utf8', input, stdio: [input === undefined ? 'ignore' : 'pipe', 'pipe', 'pipe'], maxBuffer, windowsHide: true });
}

// repo của thư mục: top, git dir, common dir; linked = worktree phụ (không phải bản checkout chính)
export function gitInfo(dir) {
  try {
    const [top, gitDir, common] = git(dir, ['rev-parse', '--show-toplevel', '--git-dir', '--git-common-dir']).trim().split(/\r?\n/);
    const g = { top: norm(top), gitDir: norm(path.resolve(dir, gitDir)), common: norm(path.resolve(dir, common)) };
    g.linked = !same(g.gitDir, g.common);
    return g;
  } catch { return null; }
}

// thư mục của bản checkout chính (worktree đầu tiên của `git worktree list`)
function mainWorktree(dir) {
  const m = git(dir, ['worktree', 'list', '--porcelain']).match(/^worktree (.+)$/m);
  return m ? norm(m[1]) : null;
}

// ---------- cấu hình, sổ lab ----------

export const MIN_OPEN_SPARE_FREE_BYTES = 8 * 1024 * 1024 * 1024;

export function labConfig() {
  return { maxEditors: 2, leaseMaxSec: 120, waitSec: 600, openSpare: 'auto', ...readJson(CONFIG, {}) };
}
export function setLabConfig(patch) {
  const c = updateJson(CONFIG, (cur) => ({ ...cur, ...patch }), {});
  return labConfig();
}

// Tự bật giữ spare mở sẵn khi còn chỗ Editor chạy ẩn và máy còn >= 8 GB RAM trống (trừ khi tắt hẳn bằng openSpare: false)
export function canAutoOpenSpare({ freeRamBytes = os.freemem(), extraBusy = 0 } = {}) {
  const cfg = labConfig();
  if (cfg.openSpare === false || cfg.openSpare === 'false' || cfg.openSpare === '0') return false;
  const live = listProcesses({ ram: false });
  if (live.length + extraBusy >= cfg.maxEditors) return false;
  if (cfg.openSpare === true || cfg.openSpare === 'true' || cfg.openSpare === '1') return true;
  return freeRamBytes >= MIN_OPEN_SPARE_FREE_BYTES;
}

export const readLabs = () => readJson(LABS, {});
export function saveLab(entry) {
  updateJson(LABS, (labs) => { labs[norm(entry.main).toLowerCase()] = entry; }, {});
}
export function removeLab(main) {
  updateJson(LABS, (labs) => { delete labs[norm(main).toLowerCase()]; }, {});
}
export const labOf = (main) => readLabs()[norm(main).toLowerCase()] || null;
// project này có phải chính một lab không -> entry
export const labEntryOfLab = (project) => Object.values(readLabs()).find((e) => same(e.lab, project)) || null;

// ---------- phiên ----------

const sessions = new Map(); // project (lowercase) -> phiên | null (nhớ trong tiến trình: git rev-parse ~30 ms)
let labsStamp = '';

function syncLabsCache() {
  let stamp = '';
  try {
    const st = fs.statSync(LABS);
    stamp = `${st.mtimeMs}:${st.size}`;
  } catch { stamp = 'none'; }
  if (stamp !== labsStamp) {
    labsStamp = stamp;
    for (const s of sessions.values()) { try { s?.watcher?.close(); } catch (e) { debugSwallow('lab:close-session-watch', e); } }
    sessions.clear();
    trackedCache.clear();
  }
}

export function stopSessionWatchers() {
  for (const s of sessions.values()) {
    try { s?.watcher?.close(); } catch (e) { debugSwallow('lab:stop-session-watch', e); }
    if (s) { s.watcher = null; s.watching = false; }
  }
}

// Phiên lab của project (worktree của một game đã có lab) -> { id, root, top, lab, entry, data } | { noLab, root, main } | null (không phải phiên).
// Không phải phiên: project có bridge riêng đang chạy (Library/UnityLab/bridge.json), không phải git worktree phụ, chính là lab, hoặc
// bản checkout chính không cài UnityLab.
export function sessionFor(project) {
  if (!project) return null;
  syncLabsCache();
  const key = norm(project).toLowerCase();
  if (sessions.has(key)) return sessions.get(key);
  let s = null;
  try { s = detect(norm(project)); } catch { s = null; }
  sessions.set(key, s);
  return s;
}

function detect(project) {
  if (fs.existsSync(path.join(project, 'Library', 'UnityLab', 'bridge.json')) || labEntryOfLab(project)) return null;
  const g = gitInfo(project);
  if (!g || !g.linked) return null;
  const sub = slash(path.relative(g.top, project));
  const entry = Object.values(readLabs()).find((e) => same(e.common, g.common) && e.sub.toLowerCase() === sub.toLowerCase());
  if (!entry) {
    const top = mainWorktree(project);
    const main = top ? norm(path.join(top, sub)) : null;
    return main && installDir(main) ? { noLab: true, root: project, main } : null;
  }
  const id = 's' + crypto.createHash('sha1').update(project.toLowerCase()).digest('hex').slice(0, 8);
  const data = path.join(entry.lab, 'Library', 'UnityLab', 'lab', 'sessions', id);
  fs.mkdirSync(data, { recursive: true });
  const info = path.join(data, 'session.json');
  const prev = readJson(info, {});
  writeJson(info, { ...prev, id, root: project, top: g.top, created: prev.created || new Date().toISOString(), lastUsed: new Date().toISOString() });
  return { id, root: project, top: g.top, lab: entry.lab, entry, data, overlayDirty: true };
}

export function noLabError(s) {
  return new Error(`${s.root} is a git worktree of ${s.main}. Worktree sessions share one headless Editor ("lab") instead of one Editor each; ` +
    `create it once: node tools/unitylab.mjs lab create --game "${s.main}" (copies the game's Library, needs its Editor closed), then retry`);
}

// ---------- phiên trong tiến trình: lượt giữ lab theo lệnh (AsyncLocalStorage) ----------

const als = new AsyncLocalStorage();
export const labStore = () => als.getStore() || null;
export const currentSession = () => als.getStore()?.session || null;

// Chạy fn trong phiên s (null: chạy thẳng). Lượt giữ lab được lấy khi lệnh đầu tiên cần Unity và trả khi fn xong; file Unity lưu trong
// lượt được chép về worktree của phiên trước khi trả. -> { value, notes }
export async function withSession(s, fn) {
  if (!s) return { value: await fn(), notes: [] };
  const store = { session: s, lease: null, notes: [], timings: {} };
  return als.run(store, async () => {
    try {
      const value = await fn();
      return { value, notes: store.notes };
    } finally {
      await releaseLease(store);
    }
  });
}

// ---------- lượt giữ lab (lease) ----------
// lease.json trong <lab>/Library/UnityLab/lab: tạo độc quyền ('wx'), nhịp tim = giờ ghi file (mỗi 1 s). Hàng đợi: mỗi tiến trình chờ đặt một
// vé (queue/<giờ>-<pid>-<phiên>), chỉ vé cũ nhất mới được lấy lease: FIFO giữa các phiên. Vé / lease không có nhịp tim 10 s = tiến trình chết.

// 30 s: các bước đồng bộ (git diff / checkout, chép overlay) chặn vòng lặp sự kiện nên nhịp tim có thể trễ vài giây; beat() giữa các bước dài
const STALE_MS = 30000;
const beat = (store) => { if (store.lease) touch(store.lease.file); };
const labDir = (lab) => path.join(lab, 'Library', 'UnityLab', 'lab');
const ageMs = (f) => { try { return Date.now() - fs.statSync(f).mtimeMs; } catch { return Infinity; } };

function touch(f) { try { const t = new Date(); fs.utimesSync(f, t, t); } catch (e) { debugSwallow('lab:touch', e); } }

export function leaseInfo(lab) {
  const f = path.join(labDir(lab), 'lease.json');
  const l = readJson(f, null);
  if (!l) return null;
  const age = ageMs(f);
  const alive = !l.pid || pidAlive(l.pid);
  return { ...l, alive, heldMs: Date.now() - l.since, stale: !alive || age > STALE_MS };
}

function ticketPid(qdir, name) {
  const m = /^\d+-(\d+)-/.exec(name);
  if (m) return Number(m[1]);
  const d = readJson(path.join(qdir, name), null);
  return Number(d?.pid) || 0;
}

export function queueInfo(lab) {
  const q = path.join(labDir(lab), 'queue');
  if (!fs.existsSync(q)) return [];
  return fs.readdirSync(q).filter((n) => {
    const pid = ticketPid(q, n);
    if (pid > 0 && !pidAlive(pid)) return false;
    return ageMs(path.join(q, n)) <= STALE_MS;
  }).sort();
}

async function acquireLease(store, { tryOnly = false } = {}) {
  if (store.lease) return true;
  const s = store.session;
  const dir = labDir(s.lab);
  const qdir = path.join(dir, 'queue');
  const lockFile = path.join(dir, 'lease.json');
  const ticketName = `${String(Date.now()).padStart(15, '0')}-${process.pid}-${s.id}-${crypto.randomBytes(3).toString('hex')}`;
  const t0 = Date.now();
  let qEntries;
  try { qEntries = fs.readdirSync(qdir); } catch { fs.mkdirSync(qdir, { recursive: true }); qEntries = []; }
  // Đường nhanh không tranh chấp: hàng đợi trống -> mở độc quyền lease.json luôn, không tạo/xóa file vé
  if (qEntries.length === 0) {
    try {
      const fd = fs.openSync(lockFile, 'wx');
      fs.writeSync(fd, JSON.stringify({ session: s.id, root: s.root, pid: process.pid, ticket: ticketName, since: Date.now() }));
      fs.closeSync(fd);
      let fsSince = Date.now() - 20;
      try { fsSince = fs.statSync(lockFile).mtimeMs; } catch (e2) { debugSwallow('lab:stat-lease', e2); }
      const leaseBeat = setInterval(() => touch(lockFile), 1000);
      leaseBeat.unref?.();
      store.lease = { file: lockFile, ticket: ticketName, since: Date.now(), fsSince, beat: leaseBeat };
      activeLeases.add(store.lease);
      store.timings.leaseWaitMs = (store.timings.leaseWaitMs || 0) + (Date.now() - t0);
      return true;
    } catch (e) {
      if (e.code !== 'EEXIST') throw e;
    }
  }
  const ticket = path.join(qdir, ticketName);
  fs.writeFileSync(ticket, JSON.stringify({ pid: process.pid, session: s.id, since: Date.now() }));
  const beat = setInterval(() => touch(ticket), 1000);
  beat.unref?.();
  const cfg = labConfig();
  try {
    for (;;) {
      // vé chết (tiến trình đã thoát mà không dọn) bỏ ngay trong 1 lượt đọc thư mục (không chờ 30 s)
      const tickets = fs.readdirSync(qdir).sort();
      const live = [];
      for (const n of tickets) {
        if (n !== ticketName) {
          const tPid = ticketPid(qdir, n);
          const dead = tPid > 0 && tPid !== process.pid && !pidAlive(tPid);
          if (dead || ageMs(path.join(qdir, n)) > STALE_MS) {
            try { fs.unlinkSync(path.join(qdir, n)); } catch (e2) { debugSwallow('lab:unlink-stale-ticket', e2); }
            continue;
          }
        }
        live.push(n);
      }
      if (live[0] === ticketName) {
        try {
          const fd = fs.openSync(lockFile, 'wx');
          fs.writeSync(fd, JSON.stringify({ session: s.id, root: s.root, pid: process.pid, ticket: ticketName, since: Date.now() }));
          fs.closeSync(fd);
          let fsSince = Date.now() - 20;
          try { fsSince = fs.statSync(lockFile).mtimeMs; } catch (e2) { debugSwallow('lab:stat-lease', e2); }
          const leaseBeat = setInterval(() => touch(lockFile), 1000);
          leaseBeat.unref?.();
          store.lease = { file: lockFile, ticket: ticketName, since: Date.now(), fsSince, beat: leaseBeat };
          activeLeases.add(store.lease);
          store.timings.leaseWaitMs = (store.timings.leaseWaitMs || 0) + (Date.now() - t0);
          return true;
        } catch (e) {
          if (e.code !== 'EEXIST') throw e;
          // lease của tiến trình đã chết hoặc hết nhịp tim (ân hạn 2 s cho file vừa tạo chưa ghi xong): gỡ có xác minh nội dung (evictStale)
          let rawLock = null;
          try { rawLock = fs.readFileSync(lockFile, 'utf8'); } catch { continue; }
          let cur = null;
          try { cur = JSON.parse(rawLock); } catch (e2) { debugSwallow('lab:parse-lease', e2); }
          const age = ageMs(lockFile);
          const isStale = cur ? ((cur.pid && !pidAlive(cur.pid)) || age > STALE_MS) : age >= 2000;
          if (isStale) {
            if (evictStale(lockFile, rawLock)) continue;
          }
        }
      }
      if (tryOnly) return false;
      if (Date.now() - t0 > cfg.waitSec * 1000) {
        const l = leaseInfo(s.lab);
        throw new Error(`the lab Editor is busy: session ${l?.session ?? '?'} (${l?.root ?? '?'}) has held it for ${Math.round((l?.heldMs ?? 0) / 1000)} s, ` +
          `${live.length - 1} waiting. Try again later, or see: node tools/unitylab.mjs lab status`);
      }
      await sleep(25);
    }
  } finally {
    clearInterval(beat);
    try { fs.unlinkSync(ticket); } catch { /* */ }
  }
}

async function releaseLease(store) {
  if (!store.lease) return;
  try { await writeBack(store); } catch (e) { store.notes.push(`(could not copy files saved in the lab back to your worktree: ${e.message})`); }
  stopWatch(store);
  clearInterval(store.lease.beat);
  const held = Date.now() - store.lease.since;
  try {
    const raw = fs.readFileSync(store.lease.file, 'utf8');
    if (JSON.parse(raw)?.ticket === store.lease.ticket) evictStale(store.lease.file, raw);
  } catch (e) { debugSwallow('lab:release-lease', e); }
  activeLeases.delete(store.lease);
  store.lease = null;
  if (held > labConfig().leaseMaxSec * 1000) store.notes.push(`(held the shared lab Editor for ${Math.round(held / 1000)} s; other sessions waited meanwhile)`);
}

// thoát tiến trình giữa chừng: trả lease (không chép ngược được nữa)
const activeLeases = new Set();
export const dropLabLeases = () => {
  for (const ls of activeLeases) {
    try {
      const raw = fs.readFileSync(ls.file, 'utf8');
      if (JSON.parse(raw)?.ticket === ls.ticket) evictStale(ls.file, raw);
    } catch (e) { debugSwallow('lab:drop-lease', e); }
  }
  activeLeases.clear();
};
process.on('exit', dropLabLeases);
// Ctrl+C / bị tắt: trả lượt ngay. Nếu tiến trình (cliserve / mcp) đã đăng ký bộ tắt êm riêng cho tín hiệu này thì nhường bộ đó thoát
for (const sig of ['SIGINT', 'SIGTERM', 'SIGHUP', 'SIGBREAK']) {
  try {
    process.once(sig, () => {
      dropLabLeases();
      if (process.listenerCount(sig) === 0) process.exit(130);
    });
  } catch (e) { debugSwallow('lab:sig-register', e); }
}

// ---------- trước mỗi lệnh gửi Unity của lab (client.call) ----------

const LEASE_FREE = new Set(['status', 'note', 'hotctx', 'logs']);

// store: phiên hiện tại mà project là lab của nó (null: lệnh thường)
export function storeFor(project) {
  const st = als.getStore();
  return st && same(project, st.session.lab) ? st : null;
}

export async function beforeCall(store, cmd, opts) {
  if (opts.internal || LEASE_FREE.has(cmd)) return;
  if (cmd === 'quit') throw new Error('the lab Editor is shared by every worktree session: stop it with node tools/unitylab.mjs lab down');
  await acquireLease(store);
  await applySession(store);
}

// thử lấy lab ngay (không xếp hàng): compile áp bản vá luôn nếu lab rảnh
export async function tryApplyNow(store) {
  if (!(await acquireLease(store, { tryOnly: true }))) return false;
  store.applied = null; // trạng thái của phiên vừa đổi
  await applySession(store);
  return true;
}

// ---------- trạng thái phiên trong lab (current.json) ----------

const currentFile = (lab) => path.join(labDir(lab), 'current.json');
export const readCurrent = (lab) => readJson(currentFile(lab), {});
const writeCurrent = (lab, c) => writeJson(currentFile(lab), c);

export const stateFile = (s) => path.join(s.data, 'state.json');
export const readState = (s) => readJson(stateFile(s), {});
export const writeState = (s, st) => writeJson(stateFile(s), st);

// Đưa lab về đúng trạng thái của phiên: asset (overlay) + code (bản vá đầy đủ). Một lần mỗi lượt, trừ khi bản vá của phiên đổi giữa lượt.
export async function applySession(store) {
  const s = store.session;
  const st = readState(s);
  const good = st.good || null;
  const patchKey = good ? `${good.daemon}#${good.seq}` : 'none';
  if (store.applied === patchKey) return;
  const t0 = Date.now();
  const lab = s.lab;
  const stat = await status(lab, 10000);
  if (!stat) throw new Error('the lab Editor is not answering');
  const labDomain = stat.processId * 1000000 + stat.domain;
  let cur = readCurrent(lab);
  // Khi đổi sang phiên khác mà lab đang chạy Play của phiên cũ: dừng Play trước khi đổi overlay/bản vá để tránh ô nhiễm trạng thái
  if (cur.session && cur.session !== s.id && stat.isPlaying) {
    await call(lab, 'cmd', { body: { cmd: 'stop' }, timeoutMs: 30000, internal: true }).catch((e) => debugSwallow('lab:stop-prev-play', e));
    await waitStatus(lab, (x) => !x.isPlaying, { timeoutMs: 30000 }).catch((e) => debugSwallow('lab:wait-stop-play', e));
  }
  // asset
  const tOverlay = Date.now();
  await applyOverlay(store, cur);
  cur = readCurrent(lab);
  store.timings.overlayMs = Date.now() - tOverlay;
  // code
  const tPatch = Date.now();
  if (cur.session !== s.id || cur.patchKey !== patchKey || cur.labDomain !== labDomain) {
    const body = { patches: good?.patches || [], seq: good?.seq, daemon: good?.daemon, newTypes: good?.newTypes, session: s.id };
    const a = await call(lab, 'hotpatch', { body, timeoutMs: 120000, internal: true });
    const failed = (a.methods || []).filter((m) => !m.ok);
    if ((a.ok === false || failed.length) && /changed since the patch was compiled/.test(a.error || '') && !store.recompiling) {
      // lab vừa lên nền mới (lab sync): DLL khác lúc tính bản vá -> tính lại bản vá của phiên theo nền mới rồi áp (compile của phiên tự áp)
      store.recompiling = true;
      try { const { compile } = await import('./client.mjs'); await compile(lab); }
      finally { store.recompiling = false; }
      store.notes.push('(the lab moved to a new base since your last compile: your changes were re-patched against it)');
      return;
    }
    if (a.ok === false || failed.length) {
      // bản vá hỏng: chạy code nền của lab, báo rõ
      await call(lab, 'hotpatch', { body: { patches: [], session: s.id }, timeoutMs: 120000, internal: true }).catch((e) => debugSwallow('lab:reset-hotpatch', e));
      store.notes.push(`(your hot patch could not be applied in the lab: ${a.error || failed.map((m) => `${m.name}: ${m.error}`).join(' | ')}; ` +
        'the lab runs its base code. Run compile again)');
    } else if (stat.messageDriver) {
      await call(lab, 'hotmessages', { body: { messages: good?.messages || [] }, timeoutMs: 30000, internal: true }).catch((e) => debugSwallow('lab:hotmessages', e));
    }
    cur = { ...readCurrent(lab), session: s.id, root: s.root, patchKey, labDomain, at: Date.now() };
    writeCurrent(lab, cur);
  }
  store.timings.patchMs = Date.now() - tPatch;
  store.timings.applyMs = Date.now() - t0;
  if (st.last && st.last.status === 'fallback') {
    store.notes.push(`(the lab runs your code as of the last hot patch${good ? '' : ' (none yet: the lab base)'}; later changes need a full compile and are NOT running: ${st.last.reason})`);
  }
  store.applied = patchKey;
  startWatch(store);
}

// ---------- overlay: asset của phiên trong lab ----------

const CODE = /\.(cs|asmdef|asmref|rsp)(\.meta)?$/i;

const gitAsync = (cwd, args) => new Promise((resolve, reject) =>
  execFile('git', ['-C', cwd, ...args], { encoding: 'utf8', maxBuffer: 256 << 20, windowsHide: true }, (err, out) => (err ? reject(err) : resolve(out))));

// file asset phiên đã đổi so với commit nền của lab (đường dẫn tương đối project, '/'): copy, remove; blocked = Packages / ProjectSettings.
// Hai lệnh git chạy song song (~0,25 s ở large project thay vì ~0,45 s)
export async function overlayFor(s) {
  const e = s.entry;
  const subP = e.sub ? e.sub + '/' : '';
  const strip = (p) => (subP && p.startsWith(subP) ? p.slice(subP.length) : p);
  const copy = new Map(), remove = new Set(), blocked = [];
  const [diffOut, others] = await Promise.all([
    gitAsync(s.top, ['diff', '--name-status', '--no-renames', '-z', e.base, '--', `${subP}Assets`, `${subP}Packages`, `${subP}ProjectSettings`]),
    gitAsync(s.top, ['ls-files', '--others', '--exclude-standard', '-z', '--', `${subP}Assets`]),
  ]);
  const diff = diffOut.split('\0');
  const take = (st, rel) => {
    if (!rel || rel.startsWith('Assets/UnityLab/') || rel === 'Assets/UnityLab.meta') return;
    if (rel.startsWith('Packages/') || rel.startsWith('ProjectSettings/')) { blocked.push(rel); return; }
    if (CODE.test(rel)) return;
    if (st === 'D') remove.add(rel); else copy.set(rel, true);
  };
  for (let i = 0; i + 1 < diff.length; i += 2) take(diff[i][0], strip(diff[i + 1]));
  for (const p of others.split('\0')) if (p) take('?', strip(p));
  // .meta của thư mục: chỉ khi thư mục đó có trong lab (có sẵn, hoặc có file được chép vào); không thì Unity coi là .meta mồ côi và xóa
  const copyDirs = new Set();
  for (const k of copy.keys()) {
    if (k.endsWith('.meta')) continue;
    for (let idx = k.lastIndexOf('/'); idx > 0; idx = k.lastIndexOf('/', idx - 1)) copyDirs.add(k.slice(0, idx));
  }
  for (const rel of [...copy.keys()]) {
    if (!rel.endsWith('.meta')) continue;
    const target = rel.slice(0, -5);
    const inLab = fs.existsSync(path.join(s.lab, target)) || copy.has(target) || copyDirs.has(target);
    if (!inLab) copy.delete(rel);
  }
  const files = [...copy.keys()].sort();
  const sig = files.map((rel) => { try { const st = fs.statSync(path.join(s.root, rel)); return `${rel}|${st.size}|${Math.floor(st.mtimeMs)}`; } catch { return rel + '|?'; } });
  const key = crypto.createHash('sha1').update(JSON.stringify([sig, [...remove].sort()])).digest('hex').slice(0, 16);
  return { copy: files, remove: [...remove].sort(), blocked, key };
}

// giữ lab cho việc của chính UnityLab (lab sync): chờ lượt như một phiên
export async function holdLab(e, label) {
  const store = { session: { id: label, root: e.lab, lab: e.lab, entry: e }, lease: null, notes: [], timings: {} };
  await acquireLease(store);
  return store;
}
export async function letGoLab(store) {
  writeCurrent(store.session.lab, {}); // xóa trạng thái TRƯỚC khi nhả lease để phiên kế tiếp không đọc phải current.json cũ
  await releaseLease(store);
}

// file asset trong lab khác commit nền (thay đổi của phiên trước, hoặc Unity tự ghi): trả về commit nền
export function restoreLab(e) {
  const subP = e.sub ? e.sub + '/' : '';
  const out = git(e.labTop, ['status', '--porcelain', '-z', '--untracked-files=all', '--', `${subP}Assets`]);
  const tracked = [], untracked = [];
  for (const rec of out.split('\0')) {
    if (rec.length < 4) continue;
    const code = rec.slice(0, 2), p = rec.slice(3);
    if (code === '??') untracked.push(p); else tracked.push(p);
  }
  if (tracked.length) git(e.labTop, ['checkout', e.base, '--pathspec-from-file=-', '--pathspec-file-nul'], { input: tracked.join('\0') });
  const dirs = new Set();
  for (const p of untracked) {
    const f = path.join(e.labTop, p);
    try { fs.rmSync(f, { force: true }); } catch (e) { debugSwallow('lab:rm-untracked', e); }
    for (let d = path.dirname(f); d.length > path.join(e.labTop, subP, 'Assets').length; d = path.dirname(d)) dirs.add(d);
  }
  // thư mục rỗng còn lại (Unity sẽ tạo .meta cho nó, rồi lần sau lại xóa) xóa luôn, sâu trước
  for (const d of [...dirs].sort((a, b) => b.length - a.length)) { try { if (fs.readdirSync(d).length === 0) fs.rmdirSync(d); } catch (e) { debugSwallow('lab:rmdir-empty', e); } }
  return tracked.length + untracked.length;
}

function hashOverlayFile(absPath) {
  try {
    const st = fs.statSync(absPath);
    if (st.size <= 4 * 1024 * 1024) {
      return crypto.createHash('sha1').update(fs.readFileSync(absPath)).digest('hex').slice(0, 16);
    }
    return `sz:${st.size}:${Math.floor(st.mtimeMs)}`;
  } catch {
    return null;
  }
}

function restoreLabPaths(e, relPaths) {
  if (!relPaths.length) return 0;
  const subP = e.sub ? e.sub + '/' : '';
  const gitPaths = relPaths.map((r) => `${subP}${r}`);
  const treeOut = git(e.labTop, ['ls-tree', '-z', '--name-only', e.base, '--', ...gitPaths]);
  const trackedSet = new Set(treeOut.split('\0').filter(Boolean));
  const tracked = gitPaths.filter((p) => trackedSet.has(p));
  const untracked = gitPaths.filter((p) => !trackedSet.has(p));
  if (tracked.length) git(e.labTop, ['checkout', e.base, '--pathspec-from-file=-', '--pathspec-file-nul'], { input: tracked.join('\0') });
  const dirs = new Set();
  for (const p of untracked) {
    const f = path.join(e.labTop, p);
    try { fs.rmSync(f, { force: true }); } catch (e) { debugSwallow('lab:rm-untracked', e); }
    for (let d = path.dirname(f); d.length > path.join(e.labTop, subP, 'Assets').length; d = path.dirname(d)) dirs.add(d);
  }
  for (const d of [...dirs].sort((a, b) => b.length - a.length)) { try { if (fs.readdirSync(d).length === 0) fs.rmdirSync(d); } catch (e) { debugSwallow('lab:rmdir-empty', e); } }
  return tracked.length + untracked.length;
}

async function applyOverlay(store, cur) {
  const s = store.session;
  // không đổi gì từ lần trước của chính phiên này (tiến trình có theo dõi worktree: MCP; CLI thì luôn tính lại)
  if (cur.session === s.id && cur.overlay && !cur.dirty && s.watching && !s.overlayDirty) return;
  // có theo dõi worktree mà không có gì đổi từ lần tính trước: dùng lại, khỏi git diff (~0,25 s) mỗi lần đổi sang phiên này
  const want = s.watching && !s.overlayDirty && s.lastOverlay ? s.lastOverlay : await overlayFor(s);
  beat(store);
  if (s.watching) { s.overlayDirty = false; s.lastOverlay = want; }
  if (want.blocked.length) store.notes.push(`(Packages / ProjectSettings changes are not loaded into the shared lab: ${want.blocked.slice(0, 5).join(', ')}; they need their own Editor)`);
  const curKey = cur.overlay?.key ?? 'empty';
  const wantKey = want.copy.length || want.remove.length ? want.key : 'empty';
  if (cur.session === s.id && curKey === wantKey && !cur.dirty) return;
  if (curKey === 'empty' && wantKey === 'empty' && !cur.dirty) { writeCurrent(s.lab, { ...cur, overlay: { key: 'empty', files: 0, hashes: {}, removed: [] } }); return; }
  const t0 = Date.now();
  // đánh dấu dirty TRƯỚC khi chạm đĩa: nếu lỗi giữa chừng (chép dở / mất kết nối), phiên sau biết chắc cần restoreLab về nền sạch
  writeCurrent(s.lab, { ...cur, dirty: true });
  const prevHashes = !cur.dirty && cur.overlay && cur.overlay.hashes ? cur.overlay.hashes : null;
  const prevRemoved = !cur.dirty && cur.overlay && Array.isArray(cur.overlay.removed) ? cur.overlay.removed : null;
  const wantCopySet = new Set(want.copy);
  const wantRemoveSet = new Set(want.remove);
  let restored = 0;
  let usedDelta = false;
  if (prevHashes && prevRemoved) {
    try {
      const toRestore = [
        ...Object.keys(prevHashes).filter((r) => !wantCopySet.has(r) && !wantRemoveSet.has(r)),
        ...prevRemoved.filter((r) => !wantRemoveSet.has(r)),
      ];
      restored = restoreLabPaths(s.entry, toRestore);
      usedDelta = true;
    } catch {
      restored = restoreLab(s.entry);
      usedDelta = false;
    }
  } else {
    restored = curKey === 'empty' && !cur.dirty ? 0 : restoreLab(s.entry);
  }
  beat(store);
  const nextHashes = {};
  let copiedCount = 0;
  for (const [i, rel] of want.copy.entries()) {
    const src = path.join(s.root, rel);
    const dst = path.join(s.lab, rel);
    const h = hashOverlayFile(src);
    if (h) nextHashes[rel] = h;
    if (usedDelta && h && prevHashes[rel] === h && fs.existsSync(dst)) continue;
    fs.mkdirSync(path.dirname(dst), { recursive: true });
    fs.copyFileSync(src, dst);
    copiedCount++;
    if (i % 200 === 199) beat(store);
  }
  let removedCount = 0;
  for (const rel of want.remove) {
    const dst = path.join(s.lab, rel);
    if (fs.existsSync(dst)) {
      try { fs.rmSync(dst, { force: true }); removedCount++; } catch (e) { debugSwallow('lab:rm-overlay', e); }
    }
  }
  if (restored > 0 || copiedCount > 0 || removedCount > 0 || !usedDelta) {
    await call(s.lab, 'refresh', { body: {}, timeoutMs: 600000, internal: true });
    await waitStatusOrBridge(s.lab, { wantIdle: true }, (x) => !x.isCompiling && !x.isUpdating, { timeoutMs: 600000 });
  }
  // asset mới chép vào mà phiên chưa có .meta: Unity vừa tạo -> chép về phiên, không thì mỗi lượt một GUID mới
  for (const rel of want.copy) {
    if (rel.endsWith('.meta')) continue;
    const meta = rel + '.meta';
    if (!fs.existsSync(path.join(s.root, meta)) && fs.existsSync(path.join(s.lab, meta))) fs.copyFileSync(path.join(s.lab, meta), path.join(s.root, meta));
  }
  writeCurrent(s.lab, { ...readCurrent(s.lab), session: s.id, overlay: { key: wantKey, files: want.copy.length + want.remove.length, hashes: nextHashes, removed: want.remove }, dirty: false });
  store.timings.overlaySwapMs = Date.now() - t0;
  store.notes.push(`(lab: loaded ${copiedCount}/${want.copy.length + want.remove.length} changed asset file(s) of this worktree${restored ? `, restored ${restored} of the previous session` : ''}, ${Date.now() - t0} ms)`);
}

// ---------- chép ngược: file Unity ghi trong lab lúc phiên giữ lượt ----------

function scanLabAssetsSince(labDirPath, sinceMs, outSet) {
  const assets = path.join(labDirPath, 'Assets');
  const walk = (dir, relDir) => {
    let entries;
    try { entries = fs.readdirSync(dir, { withFileTypes: true }); } catch { return; }
    for (const ent of entries) {
      const rel = relDir ? `${relDir}/${ent.name}` : `Assets/${ent.name}`;
      if (rel === 'Assets/UnityLab' || rel.startsWith('Assets/UnityLab/') || rel === 'Assets/UnityLab.meta' || /~$|\.tmp$/i.test(rel)) continue;
      const full = path.join(dir, ent.name);
      let st = null;
      try { st = fs.statSync(full); } catch { continue; }
      if (st.isDirectory()) walk(full, rel);
      else if (st.isFile() && st.mtimeMs >= sinceMs) outSet.add(rel);
    }
  };
  walk(assets, '');
}

export function startWatch(store) {
  if (store.watch) return;
  const s = store.session;
  const assets = path.join(s.lab, 'Assets');
  store.changed = new Set();
  store.overflow = false;
  store.watchSince = store.lease?.fsSince ?? (store.lease?.since !== undefined ? store.lease.since - 20 : Date.now() - 20);
  try {
    let w = null;
    const closeStoreWatch = () => {
      try { w?.close(); } catch (e) { debugSwallow('lab:close-store-watch', e); }
      if (store.watch === w) store.watch = null;
    };
    w = fs.watch(assets, { recursive: true }, (ev, name) => {
      if (ev === 'rename' && !fs.existsSync(assets)) { closeStoreWatch(); return; }
      if (!name) { store.overflow = true; return; }
      const rel = 'Assets/' + slash(name);
      if (rel.startsWith('Assets/UnityLab/') || rel === 'Assets/UnityLab.meta' || /~$|\.tmp$/i.test(rel)) return;
      store.changed.add(rel);
      store.lastWatchEventAt = Date.now();
    });
    w.on('error', closeStoreWatch);
    w.unref?.();
    store.watch = w;
  } catch { store.watch = null; }
}

export function stopWatch(store) {
  try { store.watch?.close(); } catch (e) { debugSwallow('lab:stop-watch', e); }
  store.watch = null;
}

function filesEqualSync(a, b, size) {
  try {
    const stB = fs.statSync(b);
    if (stB.size !== size) return false;
    if (size <= 1024 * 1024) return fs.readFileSync(a).equals(fs.readFileSync(b));
    const CHUNK = 65536;
    const bufA = Buffer.allocUnsafe(CHUNK);
    const bufB = Buffer.allocUnsafe(CHUNK);
    const fdA = fs.openSync(a, 'r');
    const fdB = fs.openSync(b, 'r');
    try {
      let off = 0;
      while (off < size) {
        const nA = fs.readSync(fdA, bufA, 0, CHUNK, off);
        const nB = fs.readSync(fdB, bufB, 0, CHUNK, off);
        if (nA !== nB) return false;
        if (nA === 0) break;
        if (bufA.compare(bufB, 0, nB, 0, nA) !== 0) return false;
        off += nA;
      }
      return true;
    } finally {
      try { fs.closeSync(fdA); } catch { /* */ }
      try { fs.closeSync(fdB); } catch { /* */ }
    }
  } catch {
    return false;
  }
}

export async function writeBack(store) {
  if (!store.changed?.size && !store.overflow) return;
  const sinceEvt = Date.now() - (store.lastWatchEventAt || 0);
  if (sinceEvt < 25) await sleep(25 - sinceEvt); // chờ ngắn gọn cho sự kiện ghi cuối ổn định
  const hadOverflow = !!store.overflow;
  store.overflow = false;
  const s = store.session;
  if (hadOverflow) {
    const since = store.lease?.fsSince ?? (store.lease?.since !== undefined ? store.lease.since - 20 : (store.watchSince ?? 0));
    store.changed ??= new Set();
    scanLabAssetsSince(s.lab, since, store.changed);
    store.notes.push('(lab fs.watch buffer overflowed: scanned Assets/ by mtime; files deleted in the lab during the burst may not be reflected in your worktree)');
  }
  if (!store.changed?.size) return;
  let baseTracked = null;
  if (s.entry?.labTop) {
    try { baseTracked = trackedIn(s.entry); } catch { baseTracked = null; }
  }
  const copied = [], removed = [];
  for (const rel of [...store.changed].sort()) {
    const src = path.join(s.lab, rel), dst = path.join(s.root, rel);
    let st = null;
    try { st = fs.statSync(src); } catch { st = null; }
    if (st?.isDirectory()) continue;
    if (st) {
      const same0 = filesEqualSync(src, dst, st.size);
      if (!same0) { fs.mkdirSync(path.dirname(dst), { recursive: true }); fs.copyFileSync(src, dst); copied.push(rel); }
      // code ghi vào lab (eval tạo script tạm): đã chép về phiên; chỉ bỏ khỏi lab nếu KHÔNG thuộc nhánh nền base (tránh xóa file .cs gốc)
      if (CODE.test(rel)) {
        const isBaseCode = !!baseTracked?.has(rel.toLowerCase());
        if (!isBaseCode) {
          try { fs.rmSync(src, { force: true }); } catch (e) { debugSwallow('lab:rm-temp-code', e); }
        } else if (!same0 && s.entry?.labTop && s.entry?.base) {
          const subP = s.entry.sub ? s.entry.sub + '/' : '';
          try { git(s.entry.labTop, ['checkout', s.entry.base, '--', `${subP}${rel}`]); } catch (e) { debugSwallow('lab:restore-base-code', e); }
        }
      }
    } else if (fs.existsSync(dst) && fs.statSync(dst).isFile()) {
      fs.rmSync(dst, { force: true });
      removed.push(rel);
    }
  }
  store.changed.clear();
  if (!copied.length && !removed.length) return;
  // lab giờ khớp worktree ở các file này: ghi lại dấu overlay kèm hashes & removed để lượt sau không bị ép restore toàn bộ
  const cur = readCurrent(s.lab);
  if (cur.session === s.id) {
    const want = await overlayFor(s);
    const prevHashes = cur.overlay?.hashes && typeof cur.overlay.hashes === 'object' ? cur.overlay.hashes : {};
    const wantCopySet = new Set(want.copy);
    const copiedSet = new Set(copied);
    const nextHashes = {};
    for (const rel of want.copy) {
      if (!copiedSet.has(rel) && prevHashes[rel]) {
        nextHashes[rel] = prevHashes[rel];
      } else {
        const h = hashOverlayFile(path.join(s.root, rel));
        if (h) nextHashes[rel] = h;
      }
    }
    writeCurrent(s.lab, {
      ...cur,
      overlay: {
        key: want.copy.length || want.remove.length ? want.key : 'empty',
        files: want.copy.length + want.remove.length,
        hashes: nextHashes,
        removed: want.remove,
      },
      dirty: !!cur.dirty,
    });
  }
  store.notes.push(`(saved in the lab and copied to your worktree: ${[...copied, ...removed.map((r) => r + ' (deleted)')].slice(0, 12).join(', ')}` +
    `${copied.length + removed.length > 12 ? ` … +${copied.length + removed.length - 12}` : ''})`);
}

// Tiến trình sống lâu (MCP): theo dõi asset của worktree phiên, khỏi git diff mỗi lệnh khi không có gì đổi
export function watchSession(s) {
  if (s.watching || s.noLab) return;
  const assetsDir = path.join(s.root, 'Assets');
  try {
    let w = null;
    const closeSessWatch = () => {
      try { w?.close(); } catch (e) { debugSwallow('lab:close-sess-watch', e); }
      if (s.watcher === w) s.watcher = null;
      s.watching = false;
      s.overlayDirty = true;
    };
    w = fs.watch(assetsDir, { recursive: true }, (ev, name) => {
      if (ev === 'rename' && !fs.existsSync(assetsDir)) { closeSessWatch(); return; }
      if (!name || !/\.cs$/i.test(name)) s.overlayDirty = true;
    });
    w.on('error', closeSessWatch);
    w.unref?.();
    s.watcher = w;
    s.watching = true;
  } catch { s.watching = false; }
}

// ---------- ctx của lab -> ctx của phiên (đường dẫn mã nguồn trong worktree của phiên) ----------

// file git theo dõi trong project của lab (đường dẫn tương đối, chữ thường): file lab có mà git không theo dõi (bridge Assets/UnityLab, file bị
// .gitignore) không có trong worktree phiên -> giữ đường dẫn lab cho nó, không thì daemon tưởng phiên đã xóa file
const trackedCache = new Map();
function trackedIn(e) {
  if (!trackedCache.has(e.lab)) {
    const out = git(e.labTop, ['ls-files', '-z', '--', e.sub || '.']);
    const subP = e.sub ? e.sub + '/' : '';
    trackedCache.set(e.lab, new Set(out.split('\0').filter(Boolean).map((p) => (subP && p.startsWith(subP) ? p.slice(subP.length) : p).toLowerCase())));
  }
  return trackedCache.get(e.lab);
}

export function remapCtx(ctx, s) {
  if (!ctx || ctx.ok === false) return ctx;
  const from = slash(norm(s.lab)).toLowerCase() + '/';
  const to = slash(norm(s.root)) + '/';
  const tracked = trackedIn(s.entry);
  const map = (p) => {
    if (typeof p !== 'string' || !p.toLowerCase().startsWith(from) || /\/Library\//i.test(p)) return p;
    const rel = p.slice(from.length);
    return tracked.has(rel.toLowerCase()) || fs.existsSync(to + rel) ? to + rel : p;
  };
  return {
    ...ctx,
    project: slash(norm(s.root)),
    assemblies: (ctx.assemblies || []).map((a) => ({
      ...a,
      sources: (a.sources || []).map(map),
      asmDef: a.asmDef ? map(a.asmDef) : a.asmDef,
      responseFiles: a.responseFiles ? a.responseFiles.map(map) : a.responseFiles,
    })),
  };
}

// daemon HotPatch của phiên: mã nguồn ở worktree, dữ liệu trong lab, mốc từ lab, tên assembly theo phiên
export function sessionDaemonSpec(s) {
  return {
    key: 'session:' + s.id,
    stateFile: path.join(s.data, 'hotpatch.json'),
    args: ['--project', s.root, '--data', s.data, '--base', s.lab, '--tag', s.id + '_', '--session'],
  };
}

// ---------- báo cáo (lab status, MCP unity_lab) ----------

export function labSessions(e) {
  const dir = path.join(labDir(e.lab), 'sessions');
  if (!fs.existsSync(dir)) return [];
  return fs.readdirSync(dir).map((id) => {
    const info = readJson(path.join(dir, id, 'session.json'), null);
    if (!info) return null;
    const st = readJson(path.join(dir, id, 'state.json'), {});
    return { ...info, exists: fs.existsSync(info.root), last: st.last?.status, reason: st.last?.status === 'fallback' ? st.last.reason : undefined, patched: !!st.good };
  }).filter(Boolean).sort((a, b) => String(b.lastUsed).localeCompare(String(a.lastUsed)));
}

export async function labReport() {
  const lines = [];
  const labs = Object.values(readLabs());
  if (!labs.length) lines.push('no lab yet: node tools/unitylab.mjs lab create --game <main project>');
  for (const e of labs) {
    const s = await status(e.lab, 2000);
    const l = leaseInfo(e.lab), q = queueInfo(e.lab), cur = readCurrent(e.lab);
    let mainHead = '';
    try { mainHead = git(e.main, ['rev-parse', 'HEAD']).trim(); } catch (e) { debugSwallow('lab:git-head', e); }
    lines.push(`${e.main}`);
    lines.push(`  lab ${e.lab} · base ${e.base.slice(0, 9)}${mainHead && mainHead !== e.base ? ` (main checkout is at ${mainHead.slice(0, 9)}: lab sync to follow)` : ''} · ` +
      `Editor ${s ? `open (PID ${s.processId}, bridge ${s.codeVersion}${s.isPlaying ? ', in Play' : ''})` : 'closed'}`);
    lines.push(`  turn: ${l && !l.stale ? `held by ${l.session} (${l.root}) for ${Math.round(l.heldMs / 1000)} s` : 'free'} · ${q.length} waiting · ` +
      `loaded: ${cur.session ? `${cur.session} (${cur.root ?? '?'}), ${cur.overlay?.files ?? 0} asset file(s)` : 'base only'}`);
    for (const x of labSessions(e).slice(0, 12)) {
      lines.push(`  session ${x.id} · ${x.root}${x.exists ? '' : ' (worktree gone)'} · last compile: ${x.last ?? '-'}${x.reason ? ` (needs full compile: ${x.reason.slice(0, 120)})` : ''} · used ${x.lastUsed}`);
    }
  }
  const procs = listProcesses();
  lines.push(`headless Unity started by UnityLab: ${procs.length}/${labConfig().maxEditors}` +
    (procs.length ? ' · ' + procs.map((p) => `PID ${p.pid} ${p.role} ${p.mb ?? '?'} MB`).join(' · ') : ''));
  return lines;
}

// ---------- sổ tiến trình Unity do UnityLab mở ----------


export function registerProcess(rec) {
  const ident = processIdentity(rec.pid);
  updateJson(PROCS, (cur) => {
    const list = (Array.isArray(cur) ? cur : []).filter((p) => pidAlive(p.pid) && p.pid !== rec.pid);
    list.push({ ...rec, ...ident, started: new Date().toISOString() });
    return list;
  }, []);
}

// Chuyển bản ghi của spare mở sẵn sang project vừa nhận thông qua junction (role: 'editor')
export function claimProcess(pid, project) {
  updateJson(PROCS, (cur) => {
    const list = (Array.isArray(cur) ? cur : []).filter((p) => pidAlive(p.pid));
    const idx = list.findIndex((p) => p.pid === pid);
    const old = idx >= 0 ? list[idx] : null;
    const rec = { ...(old || processIdentity(pid)), pid, project: norm(project), role: 'editor', started: old ? old.started : new Date().toISOString() };
    if (idx >= 0) list[idx] = rec; else list.push(rec);
    return list;
  }, []);
}

// Unity do UnityLab mở còn sống (kèm RAM) -> [{ pid, project, role, session?, started, mb }]
export function listProcesses({ ram = true } = {}) {
  // đọc thuần; chỉ ghi lại (có khóa) khi thật sự có bản ghi của tiến trình đã chết
  const raw = readJson(PROCS, []);
  let list = (Array.isArray(raw) ? raw : []).filter((p) => pidAlive(p.pid));
  if (list.length !== (Array.isArray(raw) ? raw.length : 0)) list = updateJson(PROCS, (cur) => (Array.isArray(cur) ? cur : []).filter((p) => pidAlive(p.pid)), []);
  if (!ram || !list.length) return list;
  try {
    const out = execFileSync('powershell', ['-NoProfile', '-Command',
      `Get-Process -Id ${list.map((p) => p.pid).join(',')} -ErrorAction SilentlyContinue | ForEach-Object { "$($_.Id)\`t$($_.ProcessName)\`t$([math]::Round($_.WorkingSet64/1MB))" }`],
    { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'], windowsHide: true });
    const info = new Map(out.split(/\r?\n/).filter(Boolean).map((l) => { const [pid, name, mb] = l.split('\t'); return [Number(pid), { name, mb: Number(mb) }]; }));
    // PID dùng lại cho tiến trình khác: không còn là Unity
    return list.filter((p) => /^Unity$/i.test(info.get(p.pid)?.name || '')).map((p) => ({ ...p, mb: info.get(p.pid)?.mb }));
  } catch { return list; }
}

// Thư mục gốc do UnityLab quản lý (spares, workers, labs) để rà tiến trình AssetImportWorker mồ côi
export function managedUnityLabRoots() {
  const roots = new Set([
    norm(path.join(HOME, 'spares')),
    norm(path.join(HOME, 'workers')),
  ]);
  if (process.env.UNITYLAB_WORKERS) roots.add(norm(process.env.UNITYLAB_WORKERS));
  const localApp = process.env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local');
  roots.add(norm(path.join(localApp, 'UnityLab', 'spares')));
  roots.add(norm(path.join(localApp, 'UnityLab', 'workers')));
  for (const e of Object.values(readLabs())) {
    if (e?.lab) roots.add(norm(e.lab));
    if (e?.labTop) roots.add(norm(e.labTop));
  }
  return [...roots];
}

// Liệt kê các AssetImportWorker mồ côi nằm dưới thư mục do UnityLab quản lý (spares, workers, labs)
export function listOrphanManagedImportWorkers({ ram = true, snapshot = null } = {}) {
  const orphans = findOrphanWorkersUnderRoots(managedUnityLabRoots(), { snapshot }).map((w) => ({
    ...w,
    role: 'orphan-import-worker',
  }));
  if (!ram || !orphans.length) return orphans;
  try {
    const out = execFileSync('powershell', ['-NoProfile', '-Command',
      `Get-Process -Id ${orphans.map((w) => w.pid).join(',')} -ErrorAction SilentlyContinue | ForEach-Object { "$($_.Id)\`t$([math]::Round($_.WorkingSet64/1MB))" }`],
    { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'], windowsHide: true });
    const mbByPid = new Map(out.split(/\r?\n/).filter(Boolean).map((l) => {
      const [id, mb] = l.split('\t');
      return [Number(id), Number(mb)];
    }));
    return orphans.map((w) => ({ ...w, mb: mbByPid.get(w.pid) }));
  } catch {
    return orphans;
  }
}

// trước khi mở thêm một Unity chạy ẩn: quá ngưỡng thì báo, không mở. Bản dự phòng (spare) đang làm ấm / mở sẵn ở nền thì nhường chỗ ngay.
export function checkEditorLimit(project, { log } = {}) {
  const cfg = labConfig();
  const warnings = [];
  let live = listProcesses({ ram: false }).filter((p) => !same(p.project, project));
  // tới ngưỡng: chỉ đếm bản ghi còn đúng là Unity đó (tên exe + thời điểm tạo). PID trong sổ có thể đã được Windows cấp lại cho tiến trình khác
  // (Editor cũ thoát mà bản ghi chưa bị xóa): bản ghi đó bị bỏ khỏi sổ, không chặn mở Editor mới
  if (live.length >= cfg.maxEditors) {
    const procs = queryProcessesByPid(live.map((p) => p.pid));
    if (procs) {
      const stale = live.filter((p) => !verifyProcessRecord(p, { name: 'Unity.exe' }, procs).ok);
      if (stale.length) {
        updateJson(PROCS, (cur) => (Array.isArray(cur) ? cur : []).filter((p) => !stale.some((s) => s.pid === p.pid && s.started === p.started)), []);
        live = live.filter((p) => !stale.includes(p));
      }
    }
  }
  if (live.length >= cfg.maxEditors) {
    const spares = live.filter((p) => p.role === 'spare');
    for (const sp of spares) {
      stopRefWatchers(sp.project);
      try { fs.rmSync(path.join(sp.project, 'Library', 'UnityLab', 'spare-warming.flag'), { force: true }); } catch (e) { debugSwallow('lab:rm-spare-flag', e); }
      stopProjectHotPatchSync(sp.project);
      // B2: bản ghi spare chỉ có PID: dừng khi đúng là Unity đang mở thư mục spare đó (PID có thể đã bị dùng lại sau khi khởi động lại máy)
      killVerified([sp], { name: 'Unity.exe', project: sp.project });
      waitPidsExitSync([sp.pid], 1000, 40);
      if (path.basename(sp.project).toLowerCase().startsWith('open-')) {
        const rm = removeManagedDirSync(sp.project, { stoppedEditorPids: [sp.pid] });
        if (!rm.ok) {
          warnings.push(rm.error);
          if (log) log(`warning: ${rm.error}`);
          else process.stderr.write(`warning: ${rm.error}\n`);
        }
      } else {
        stopProjectImportWorkers(sp.project, { stoppedEditorPids: [sp.pid] });
      }
    }
    if (spares.length) {
      const kept = updateJson(PROCS, (cur) => (Array.isArray(cur) ? cur : []).filter((p) => pidAlive(p.pid) && !spares.some((sp) => sp.pid === p.pid)), []);
      updateOpenSpares((st) => {
        for (const [ver, info] of Object.entries(st.idle)) {
          if (spares.some((sp) => sp.pid === info?.pid || same(sp.project, info?.realPath))) delete st.idle[ver];
        }
      });
      live = kept.filter((p) => !same(p.project, project) && p.role !== 'spare');
    }
  }
  if (live.length < cfg.maxEditors) return { warnings };
  throw new Error(`UnityLab already runs ${live.length} headless Editor(s), the limit is ${cfg.maxEditors}: ` +
    live.map((p) => `${p.role} ${p.project} (PID ${p.pid})`).join(' · ') +
    '. Stop one (node tools/unitylab.mjs lab ps / lab kill <pid>, or down --game <project>), or raise the limit (lab config --max N)');
}

export function roleOf(project) {
  if (labEntryOfLab(project)) return 'lab';
  if (fs.existsSync(path.join(project, 'UnityLabWorker.json'))) return 'worker';
  if (fs.existsSync(path.join(project, 'Library', 'UnityLab', 'spare-warming.flag'))) return 'spare';
  return 'editor';
}

// ---------- sổ spare mở sẵn và junction chờ chốt khi Editor tắt ----------

const FINALIZE_RUNTIME_FILES = ['port.json', 'bridge.json', 'token.txt', 'hotpatch.json', 'hotpatch.lock', 'hotpatch.log', 'watch.json', 'unity-batch.log', 'spare-warming.flag', 'project-path.txt', 'bg-compile.json'];
const FINALIZE_RUNTIME_DIRS = ['hotpatch-base'];

export function readOpenSpares() {
  const d = readJson(OPEN_SPARES, {});
  return {
    idle: d?.idle && typeof d.idle === 'object' ? d.idle : {},
    junctions: d?.junctions && typeof d.junctions === 'object' ? d.junctions : {},
  };
}

export function writeOpenSpares(data) {
  updateJson(OPEN_SPARES, () => data, {});
}

// đọc-sửa-ghi open-spares.json có khóa: fn sửa tại chỗ bản mới nhất { idle, junctions }
export function updateOpenSpares(fn) {
  return updateJson(OPEN_SPARES, (d) => {
    const st = {
      idle: d?.idle && typeof d.idle === 'object' ? d.idle : {},
      junctions: d?.junctions && typeof d.junctions === 'object' ? d.junctions : {},
    };
    fn(st);
    return st;
  }, {});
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
      const spRoot = norm(path.join(HOME, 'spares')).toLowerCase() + path.sep;
      if (real.toLowerCase().startsWith(spRoot)) return { project: dest, realPath: real };
    }
  } catch (e) { debugSwallow('lab:junction-entry', e); }
  return null;
}

// B1: bản chép (finalize khác ổ / không đổi tên được) phải khớp nguồn trước khi xóa nguồn: cùng danh sách file và cỡ trong Assets,
// ProjectSettings, Packages; nội dung (băm) của ProjectSettings/* và Packages/manifest.json. Library dựng lại được nên không so.
export function copyMismatch(src, dst) {
  const hash = (f) => crypto.createHash('sha1').update(fs.readFileSync(f)).digest('hex');
  for (const top of ['Assets', 'ProjectSettings', 'Packages']) {
    const walk = (rel) => {
      const sdir = path.join(src, rel);
      let entries;
      try { entries = fs.readdirSync(sdir, { withFileTypes: true }); } catch { return null; }
      for (const e of entries) {
        const r = path.join(rel, e.name);
        if (e.isDirectory()) { const bad = walk(r); if (bad) return bad; continue; }
        if (!e.isFile()) continue;
        const sf = path.join(src, r), df = path.join(dst, r);
        let ss, ds;
        try { ss = fs.statSync(sf); } catch { continue; }
        try { ds = fs.statSync(df); } catch { return r + ' missing in the copy'; }
        if (ss.size !== ds.size) return r + ' has a different size in the copy';
        if ((top === 'ProjectSettings' || r === path.join('Packages', 'manifest.json')) && hash(sf) !== hash(df)) return r + ' differs in the copy';
      }
      return null;
    };
    if (fs.existsSync(path.join(src, top))) { const bad = walk(top); if (bad) return bad; }
  }
  return null;
}

function cleanMaterializedProject(project) {
  fs.rmSync(path.join(project, OWNER_FILE), { force: true });
  for (const f of FINALIZE_RUNTIME_FILES) fs.rmSync(path.join(project, 'Library', 'UnityLab', f), { force: true });
  for (const d of FINALIZE_RUNTIME_DIRS) fs.rmSync(path.join(project, 'Library', 'UnityLab', d), { recursive: true, force: true });
  fs.rmSync(path.join(project, 'Library', 'ilpp.pid'), { force: true });
  fs.rmSync(path.join(project, 'Library', 'SourceAssetDB-lock'), { force: true });
  fs.rmSync(path.join(project, 'Library', 'ArtifactDB-lock'), { force: true });
  fs.rmSync(path.join(project, 'Temp'), { recursive: true, force: true });
  fs.rmSync(path.join(project, 'Logs'), { recursive: true, force: true });
}

// "Chốt" project vừa tắt Editor: gỡ riêng junction <dest> (tuyệt đối không xóa đệ quy!) rồi đổi tên thư mục thật về <dest>
export async function finalizeJunction(project, { stoppedEditorPids = [], snapshot = null } = {}) {
  const entry = junctionEntry(project);
  if (!entry) return null;
  const dest = norm(project);
  const realPath = norm(entry.realPath);
  const key = dest.toLowerCase();
  const dropRecord = () => {
    if (readOpenSpares().junctions[key]) updateOpenSpares((st) => { delete st.junctions[key]; });
  };
  let isJunc = false;
  try { isJunc = fs.lstatSync(dest).isSymbolicLink(); } catch { isJunc = false; }
  if (!isJunc) { dropRecord(); return null; }
  if (!fs.existsSync(realPath)) throw new Error(`Cannot finalize ${dest}: target spare folder missing (${realPath})`);

  const t0 = Date.now();
  // Chờ daemon HotPatch thoát hẳn để nhả khóa hotpatch.lock và FileSystemWatcher trên thư mục thật
  const hp = readJson(path.join(realPath, 'Library', 'UnityLab', 'hotpatch.json'), null);
  if (hp?.pid && pidAlive(hp.pid)) {
    for (let i = 0; i < 40 && pidAlive(hp.pid); i++) await sleep(50);
    if (pidAlive(hp.pid)) {
      killVerified([hp], hotPatchExpect(path.join(realPath, 'Library', 'UnityLab')), { tree: false });
      for (let i = 0; i < 20 && pidAlive(hp.pid); i++) await sleep(50);
    }
  }

  stopRefWatchers(dest);
  stopRefWatchers(realPath);
  // Dừng mọi AssetImportWorker của project / thư mục thật trước khi gỡ junction và đổi tên
  stopProjectImportWorkers(dest, { realPath, stoppedEditorPids, snapshot });

  try { fs.unlinkSync(dest); } catch { fs.rmdirSync(dest); }
  const sameDrive = path.parse(realPath).root.toLowerCase() === path.parse(dest).root.toLowerCase();
  let moved = false;
  let cleanupError = null;
  let holdingPids = [];
  if (sameDrive) {
    for (let i = 0; i < 30; i++) {
      try { fs.renameSync(realPath, dest); moved = true; break; }
      catch (e) {
        if (!['EPERM', 'EBUSY', 'EACCES'].includes(e?.code) || i === 29) break;
        if (i === 2 || i === 10) {
          stopProjectImportWorkers(dest, { realPath, stoppedEditorPids });
          stopProjectHotPatchSync(realPath, 400);
        }
        await sleep(100);
      }
    }
  }
  if (!moved) {
    fs.mkdirSync(dest, { recursive: true });
    const skipTopDirs = ['Temp', 'Logs', 'Library', 'obj', '.git'];
    const xd = skipTopDirs.map((d) => path.join(realPath, d));
    const xf = [...FINALIZE_RUNTIME_FILES, 'ilpp.pid', 'SourceAssetDB-lock', 'ArtifactDB-lock'];
    const r = spawnSync('robocopy', [realPath, dest, '/E', '/MT:16', '/R:1', '/W:1', '/NFL', '/NDL', '/NJH', '/NJS', '/NC', '/NS', '/NP', '/XD', ...xd, '/XF', ...xf], {
      stdio: 'ignore', windowsHide: true,
    });
    if (r.error || (typeof r.status === 'number' && r.status >= 8)) {
      const skipAbs = new Set(xd.map((p) => norm(p).toLowerCase()));
      const skipFiles = new Set(xf.map((f) => f.toLowerCase()));
      try {
        fs.cpSync(realPath, dest, {
          recursive: true,
          filter: (s) => {
            const ns = norm(s).toLowerCase();
            if (skipAbs.has(ns)) return false;
            if (skipFiles.has(path.basename(ns))) return false;
            return true;
          },
        });
      } catch (e) { debugSwallow('lab:cp-fallback', e); }
    }
    if (!fs.existsSync(path.join(dest, 'ProjectSettings', 'ProjectVersion.txt'))) {
      try { fs.rmSync(dest, { recursive: true, force: true }); } catch (e) { debugSwallow('lab:rm-partial-dest', e); }
      if (!fs.existsSync(dest) && fs.existsSync(realPath)) {
        try { fs.symlinkSync(realPath, dest, 'junction'); } catch (e) { debugSwallow('lab:restore-junction', e); }
      }
      throw new Error(`Failed to move or copy ${realPath} to ${dest}`);
    }
    // B1: chỉ xóa nguồn khi bản chép khớp; không khớp thì giữ cả hai và báo rõ (không bao giờ mất bản duy nhất)
    const bad = copyMismatch(realPath, dest);
    if (bad) {
      cleanMaterializedProject(dest);
      dropRecord();
      return {
        finalized: true,
        ms: Date.now() - t0,
        realPath,
        cleanupError: `copied ${realPath} to ${dest}, but the copy does not match (${bad}); kept the original folder ${realPath}: compare the two and delete the one you do not need by hand`,
        holdingPids: [],
      };
    }
    const rmReal = removeManagedDirSync(realPath, { stoppedEditorPids, allowClaimed: true });
    if (!rmReal.ok) {
      cleanupError = rmReal.error;
      holdingPids = rmReal.holdingPids;
    }
  }
  cleanMaterializedProject(dest);
  dropRecord();
  return {
    finalized: true,
    ms: Date.now() - t0,
    realPath,
    ...(cleanupError ? { cleanupError, holdingPids } : {}),
  };
}
