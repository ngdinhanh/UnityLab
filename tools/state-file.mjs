// Ghi file trạng thái (B3): nguyên tử và có khóa.
// - writeJsonAtomic: ghi ra <file>.<pid>.<ngẫu nhiên>.tmp rồi đổi tên đè (Windows: thử lại khi file đang bị đọc / quét virus giữ).
// - updateJson: khóa <file>.lock (tạo độc quyền, ghi PID + thời điểm), đọc bản MỚI NHẤT, áp fn, ghi nguyên tử, gỡ khóa. Khóa của tiến trình đã
//   chết hoặc cũ hơn STALE_MS thì gỡ (khóa chỉ giữ vài ms). Nhiều tiến trình UnityLab (CLI, MCP, CLI server, Unity gọi CLI) cùng sửa
//   processes.json / open-spares.json / labs.json / installs.json không còn làm mất cập nhật của nhau.
// Đồng bộ (không await) để dùng được ở các hàm sổ đang đồng bộ.
// Cũng là nơi DUY NHẤT của vài hàm dùng chung không phụ thuộc gì: pidAlive (EPERM = còn sống), unitylabHome().
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { debugSwallow } from './debug-log.mjs';

// Khóa chỉ giữ vài ms, nhưng máy bận (Unity import chiếm 100% CPU, trình quét virus giữ file vừa ghi) có lúc một lượt giữ mất vài giây:
// ngưỡng ngắn (8 s / 10 s như trước) là bên kia ghi không khóa giữa chừng và mất cập nhật (đo 23/11: 2 x 1.000 lần cộng ra 1.997 / 1.999
// khi CPU 100%). Người giữ đã chết thì gỡ ngay (theo PID), không phải chờ các ngưỡng này.
const STALE_MS = 30000;
const WAIT_MS = Math.max(50, Number(process.env.UNITYLAB_LOCK_WAIT_MS) || 20000);
const SLEEP_BUF = new Int32Array(new SharedArrayBuffer(4));
const sleepSync = (ms) => { try { Atomics.wait(SLEEP_BUF, 0, 0, ms); } catch (e) { debugSwallow('state-file:sleep', e); } };
const sleepAsync = (ms) => new Promise((r) => setTimeout(r, ms));
export const SKIP_WRITE = Symbol('SKIP_WRITE');

// Tiến trình còn sống không. EPERM (tiến trình của user khác / chạy quyền admin) là CÒN sống: coi là chết thì mở thêm daemon / xóa nhầm sổ.
export function pidAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try { process.kill(pid, 0); return true; } catch (e) { return e?.code === 'EPERM'; }
}

// Thư mục dữ liệu của UnityLab trên máy: UNITYLAB_HOME, hoặc per-OS user data dir
// (Windows: %LOCALAPPDATA%\UnityLab, macOS: ~/Library/Application Support/UnityLab, Linux: $XDG_DATA_HOME/UnityLab)
export function unitylabHome() {
  const env = process.env.UNITYLAB_HOME;
  if (env && env.trim()) return path.resolve(env.trim());
  if (process.platform === 'darwin') {
    return path.join(os.homedir(), 'Library', 'Application Support', 'UnityLab');
  }
  if (process.platform !== 'win32') {
    const xdg = process.env.XDG_DATA_HOME;
    return path.join(xdg && xdg.trim() ? xdg.trim() : path.join(os.homedir(), '.local', 'share'), 'UnityLab');
  }
  return path.join(process.env.LOCALAPPDATA || path.join(os.homedir(), 'AppData', 'Local'), 'UnityLab');
}

export function readJsonFile(file, fallback) {
  try { return JSON.parse(fs.readFileSync(file, 'utf8').replace(/^﻿/, '')); } catch { return fallback; }
}

export function writeJsonAtomic(file, value, { compact = false } = {}) {
  fs.mkdirSync(path.dirname(file), { recursive: true });
  const text = compact ? JSON.stringify(value) : JSON.stringify(value, null, 2) + '\n';
  const tmp = `${file}.${process.pid}.${crypto.randomBytes(4).toString('hex')}.tmp`;
  fs.writeFileSync(tmp, text);
  for (let i = 0; ; i++) {
    try { fs.renameSync(tmp, file); return; } catch (e) {
      if (i >= 20 || !['EPERM', 'EACCES', 'EBUSY'].includes(e?.code)) {
        try { fs.unlinkSync(tmp); } catch (e2) { debugSwallow('state-file:unlink-tmp', e2); }
        throw e;
      }
      sleepSync(10 + i * 10);
    }
  }
}

// -> mã khóa (chuỗi) khi giữ được khóa, null khi không (làm tiếp không khóa, có báo).
// Chỉ bỏ cuộc khi MỘT người giữ đứng yên quá WAIT_MS (cùng nội dung khóa): nhiều tiến trình lần lượt giữ (khóa đổi chủ liên tục) là vẫn có
// tiến bộ, chờ tiếp tới MAX_WAIT_MS. Trước đây đếm từ lúc bắt đầu chờ: 3 tiến trình tranh nhau thì một bên chờ quá 8 s, ghi không khóa và
// làm mất cập nhật (test 3 x 400 lần cộng ra < 1.200). Ngủ ngẫu nhiên ngắn để các bên có cơ hội ngang nhau.
const MAX_WAIT_MS = Math.max(WAIT_MS, 60000);
function acquireLock(lock) {
  const t0 = Date.now();
  const token = crypto.randomBytes(6).toString('hex');
  let lastRaw = null;
  let sameSince = t0;
  const jitter = (i) => 1 + Math.floor(Math.random() * Math.min(25, 2 + i));
  for (let i = 0; ; i++) {
    try {
      const fd = fs.openSync(lock, 'wx');
      let st0 = null;
      try {
        fs.writeSync(fd, JSON.stringify({ pid: process.pid, at: Date.now(), token }));
        st0 = fs.fstatSync(fd, { bigint: true });
      } finally { fs.closeSync(fd); }
      return { token, ino: st0?.ino ?? 0n, birthtimeNs: st0?.birthtimeNs ?? 0n, size: st0?.size ?? 0n, at: Date.now() };
    } catch (e) {
      const now = Date.now();
      if (e?.code !== 'EEXIST') {
        if (e?.code === 'ENOENT') { fs.mkdirSync(path.dirname(lock), { recursive: true }); continue; }
        // Windows: file khóa vừa bị xóa trong lúc tiến trình khác còn mở để đọc -> "delete pending", tạo lại báo EPERM / EBUSY: chờ rồi thử lại
        if (['EPERM', 'EBUSY', 'EACCES'].includes(e?.code) && now - t0 < MAX_WAIT_MS) { sleepSync(jitter(i)); continue; }
        return null; // thư mục chỉ đọc / lỗi lạ kéo dài: làm tiếp không khóa còn hơn chặn lệnh
      }
      let raw;
      let holder = null;
      try { raw = fs.readFileSync(lock, 'utf8'); } catch { continue; /* vừa được gỡ */ }
      try { holder = JSON.parse(raw); } catch (e2) { debugSwallow('state-file:parse-lock', e2); }
      let age = 0;
      try { age = Date.now() - fs.statSync(lock).mtimeMs; } catch { continue; }
      const dead = holder?.pid && holder.pid !== process.pid && !pidAlive(holder.pid);
      // file khóa không đọc ra JSON quá 2 s: tiến trình bị giết giữa openSync('wx') và writeSync (ghi chỉ mất vài µs), không ai giữ thật
      const orphanEmpty = holder === null && age > 2000;
      if (dead || orphanEmpty || age > STALE_MS || (holder?.pid === process.pid && age > 1000)) {
        evictStale(lock, raw);
        continue;
      }
      if (raw !== lastRaw) { lastRaw = raw; sameSince = now; }
      if (now - sameSince > WAIT_MS || now - t0 > MAX_WAIT_MS) return null;
      sleepSync(jitter(i));
    }
  }
}

// Gỡ khóa cũ chống ABA: giữ khóa ngắn hạn <lock>.evict (wx), đọc lại nội dung <lock> TRƯỚC khi đụng vào —
// nếu đã khác rawSeen (tiến trình khác đã gỡ khóa cũ và tạo khóa mới) thì thả .evict và trả false mà KHÔNG chạm vào khóa mới.
export function evictStale(lock, rawSeen) {
  if (typeof rawSeen !== 'string') return false;
  const evictGuard = `${lock}.evict`;
  let guardFd = -1;
  for (let i = 0; i < 16; i++) {
    try {
      guardFd = fs.openSync(evictGuard, 'wx');
      try { fs.writeSync(guardFd, JSON.stringify({ pid: process.pid, at: Date.now() })); }
      finally { fs.closeSync(guardFd); }
      break;
    } catch (e) {
      guardFd = -1;
      if (e?.code === 'ENOENT') return false;
      if (e?.code === 'EEXIST') {
        let gAge = 0;
        let gHolder = null;
        try { gHolder = JSON.parse(fs.readFileSync(evictGuard, 'utf8')); } catch (e2) { debugSwallow('state-file:parse-evict', e2); }
        try { gAge = Date.now() - fs.statSync(evictGuard).mtimeMs; } catch { continue; }
        const deadGuard = gHolder?.pid && gHolder.pid !== process.pid && !pidAlive(gHolder.pid) && gAge > 50;
        if (deadGuard || gAge > 2000) {
          try { fs.unlinkSync(evictGuard); } catch (e2) { debugSwallow('state-file:unlink-stale-evict', e2); }
          continue;
        }
        if (i === 15) return false;
        sleepSync(2 + i * 2);
        continue;
      }
      if (!['EPERM', 'EBUSY', 'EACCES'].includes(e?.code) || i === 15) return false;
      sleepSync(2 + i * 2);
    }
  }
  if (guardFd === -1) return false;
  try {
    let curRaw;
    try { curRaw = fs.readFileSync(lock, 'utf8'); } catch { return false; }
    if (curRaw !== rawSeen) return false;
    for (let j = 0; j < 6; j++) {
      try {
        fs.unlinkSync(lock);
        return true;
      } catch (e) {
        if (e?.code === 'ENOENT') return false;
        if (!['EPERM', 'EBUSY', 'EACCES'].includes(e?.code) || j === 5) return false;
        sleepSync(2 + j * 3);
      }
    }
    return false;
  } finally {
    try { fs.unlinkSync(evictGuard); } catch { /* */ }
  }
}

export async function evictStaleAsync(lock, rawSeen) {
  if (typeof rawSeen !== 'string') return false;
  const evictGuard = `${lock}.evict`;
  let acquired = false;
  for (let i = 0; i < 16; i++) {
    try {
      const fd = fs.openSync(evictGuard, 'wx');
      try { fs.writeSync(fd, JSON.stringify({ pid: process.pid, at: Date.now() })); }
      finally { fs.closeSync(fd); }
      acquired = true;
      break;
    } catch (e) {
      if (e?.code === 'ENOENT') return false;
      if (e?.code === 'EEXIST') {
        let gAge = 0;
        let gHolder = null;
        try { gHolder = JSON.parse(fs.readFileSync(evictGuard, 'utf8')); } catch (e2) { debugSwallow('state-file:parse-evict', e2); }
        try { gAge = Date.now() - fs.statSync(evictGuard).mtimeMs; } catch { continue; }
        const deadGuard = gHolder?.pid && gHolder.pid !== process.pid && !pidAlive(gHolder.pid) && gAge > 50;
        if (deadGuard || gAge > 2000) {
          try { fs.unlinkSync(evictGuard); } catch (e2) { debugSwallow('state-file:unlink-stale-evict', e2); }
          continue;
        }
        if (i === 15) return false;
        await sleepAsync(2 + i * 2);
        continue;
      }
      if (!['EPERM', 'EBUSY', 'EACCES'].includes(e?.code) || i === 15) return false;
      await sleepAsync(2 + i * 2);
    }
  }
  if (!acquired) return false;
  try {
    let curRaw;
    try { curRaw = fs.readFileSync(lock, 'utf8'); } catch { return false; }
    if (curRaw !== rawSeen) return false;
    for (let j = 0; j < 6; j++) {
      try {
        fs.unlinkSync(lock);
        return true;
      } catch (e) {
        if (e?.code === 'ENOENT') return false;
        if (!['EPERM', 'EBUSY', 'EACCES'].includes(e?.code) || j === 5) return false;
        await sleepAsync(2 + j * 3);
      }
    }
    return false;
  } finally {
    try { fs.unlinkSync(evictGuard); } catch { /* */ }
  }
}

function releaseLock(lock, tok) {
  const token = typeof tok === 'string' ? tok : tok?.token;
  if (!token) return;
  if (tok && typeof tok === 'object' && tok.ino > 0n && tok.birthtimeNs > 0n && Date.now() - tok.at < 3000) {
    for (let i = 0; i < 5; i++) {
      try {
        const st1 = fs.statSync(lock, { bigint: true });
        if (st1.ino === tok.ino && st1.birthtimeNs === tok.birthtimeNs && st1.size === tok.size) {
          fs.unlinkSync(lock);
          return;
        }
        break;
      } catch (e) {
        if (e?.code === 'ENOENT') return;
        if (['EPERM', 'EBUSY', 'EACCES'].includes(e?.code) && i < 4) { sleepSync(2 + i * 3); continue; }
        break;
      }
    }
  }
  let raw;
  try {
    raw = fs.readFileSync(lock, 'utf8');
    const holder = JSON.parse(raw);
    if (holder?.token !== token) return; // khóa của mình đã bị gỡ (quá cũ), người khác đang giữ khóa mới: không xóa của họ
  } catch { return; /* không đọc được: không chắc là của mình */ }
  evictStale(lock, raw);
}

export async function releaseLockAsync(lock, tok) {
  const token = typeof tok === 'string' ? tok : tok?.token;
  if (!token) return;
  if (tok && typeof tok === 'object' && tok.ino > 0n && tok.birthtimeNs > 0n && Date.now() - tok.at < 3000) {
    for (let i = 0; i < 5; i++) {
      try {
        const st1 = fs.statSync(lock, { bigint: true });
        if (st1.ino === tok.ino && st1.birthtimeNs === tok.birthtimeNs && st1.size === tok.size) {
          fs.unlinkSync(lock);
          return;
        }
        break;
      } catch (e) {
        if (e?.code === 'ENOENT') return;
        if (['EPERM', 'EBUSY', 'EACCES'].includes(e?.code) && i < 4) { await sleepAsync(2 + i * 3); continue; }
        break;
      }
    }
  }
  let raw;
  try {
    raw = fs.readFileSync(lock, 'utf8');
    const holder = JSON.parse(raw);
    if (holder?.token !== token) return;
  } catch { return; }
  await evictStaleAsync(lock, raw);
}

export async function acquireLockAsync(lock) {
  const t0 = Date.now();
  const token = crypto.randomBytes(6).toString('hex');
  let lastRaw = null;
  let sameSince = t0;
  const jitter = (i) => 1 + Math.floor(Math.random() * Math.min(25, 2 + i));
  for (let i = 0; ; i++) {
    try {
      const fd = fs.openSync(lock, 'wx');
      let st0 = null;
      try {
        fs.writeSync(fd, JSON.stringify({ pid: process.pid, at: Date.now(), token }));
        st0 = fs.fstatSync(fd, { bigint: true });
      } finally { fs.closeSync(fd); }
      return { token, ino: st0?.ino ?? 0n, birthtimeNs: st0?.birthtimeNs ?? 0n, size: st0?.size ?? 0n, at: Date.now() };
    } catch (e) {
      const now = Date.now();
      if (e?.code !== 'EEXIST') {
        if (e?.code === 'ENOENT') { fs.mkdirSync(path.dirname(lock), { recursive: true }); continue; }
        if (['EPERM', 'EBUSY', 'EACCES'].includes(e?.code) && now - t0 < MAX_WAIT_MS) { await sleepAsync(jitter(i)); continue; }
        return null;
      }
      let raw;
      let holder = null;
      try { raw = fs.readFileSync(lock, 'utf8'); } catch { continue; }
      try { holder = JSON.parse(raw); } catch (e2) { debugSwallow('state-file:parse-lock', e2); }
      let age = 0;
      try { age = Date.now() - fs.statSync(lock).mtimeMs; } catch { continue; }
      const dead = holder?.pid && holder.pid !== process.pid && !pidAlive(holder.pid);
      const orphanEmpty = holder === null && age > 2000;
      if (dead || orphanEmpty || age > STALE_MS) {
        await evictStaleAsync(lock, raw);
        continue;
      }
      if (raw !== lastRaw) { lastRaw = raw; sameSince = now; }
      if (now - sameSince > WAIT_MS || now - t0 > MAX_WAIT_MS) return null;
      await sleepAsync(jitter(i));
    }
  }
}

export async function writeJsonAtomicAsync(file, value, { compact = false } = {}) {
  await fs.promises.mkdir(path.dirname(file), { recursive: true });
  const text = compact ? JSON.stringify(value) : JSON.stringify(value, null, 2) + '\n';
  const tmp = `${file}.${process.pid}.${crypto.randomBytes(4).toString('hex')}.tmp`;
  await fs.promises.writeFile(tmp, text);
  for (let i = 0; ; i++) {
    try { await fs.promises.rename(tmp, file); return; } catch (e) {
      if (i >= 20 || !['EPERM', 'EACCES', 'EBUSY'].includes(e?.code)) {
        try { await fs.promises.unlink(tmp); } catch (e2) { debugSwallow('state-file:unlink-tmp-async', e2); }
        throw e;
      }
      await sleepAsync(10 + i * 10);
    }
  }
}

const warnedNoLock = new Set();
function warnNoLock(file) {
  if (warnedNoLock.has(file)) return;
  warnedNoLock.add(file);
  try {
    process.stderr.write(`UnityLab: warning: could not lock ${file} within ${Math.round(WAIT_MS / 100) / 10} s; ` +
      'updating it without the lock (a concurrent update may be lost)\n');
  } catch (e) { debugSwallow('state-file:warn-stderr', e); }
}

// fn(bản hiện tại) -> bản mới (hoặc trả undefined khi đã sửa tại chỗ). Trả về bản đã ghi.
export function updateJson(file, fn, fallback = {}, opts = {}) {
  const lock = file + '.lock';
  const token = acquireLock(lock);
  if (!token) warnNoLock(file);
  try {
    const cur = readJsonFile(file, structuredClone(fallback));
    const out = fn(cur);
    if (out === SKIP_WRITE) return cur;
    const next = out === undefined ? cur : out;
    writeJsonAtomic(file, next, opts);
    return next;
  } finally {
    if (token) releaseLock(lock, token);
  }
}

export async function updateJsonAsync(file, fn, fallback = {}, opts = {}) {
  const lock = file + '.lock';
  const token = await acquireLockAsync(lock);
  if (!token) warnNoLock(file);
  try {
    const cur = readJsonFile(file, structuredClone(fallback));
    const out = await fn(cur);
    if (out === SKIP_WRITE) return cur;
    const next = out === undefined ? cur : out;
    await writeJsonAtomicAsync(file, next, opts);
    return next;
  } finally {
    if (token) await releaseLockAsync(lock, token);
  }
}
