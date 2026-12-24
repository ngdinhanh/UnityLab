// shared.mjs — điều phối nhiều phiên AI cùng dùng chung MỘT Unity Editor (không cần git worktree):
//   1. Hàng đợi FIFO + lượt giữ (lease) gắn với PID tiến trình gọi + nhãn phiên (--as / UNITYLAB_SESSION / ppid), tự nhả <= 5 s khi tiến trình chết.
//   2. Báo ngay ai đang giữ (lệnh gì, bao lâu, ước chờ) hoặc Unity đang tự bận việc gì (import, build player, biên dịch, hộp thoại) trong vài giây; hỗ trợ --no-wait.
//   3. Cô lập lỗi biên dịch giữa các phiên: theo dõi file .cs từng phiên sửa; lỗi ở file của phiên khác được ghi rõ "not from your changes"
//      và không chặn các lệnh đọc / eval chạy trên assembly đã nạp.
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import { AsyncLocalStorage } from 'node:async_hooks';
import {
  reqCtx, callerPid, callerPpid, callerSession, callerEnv,
  isClientDisconnected, onClientDisconnect, writeErr, isStdoutReserved,
} from './reqctx.mjs';
import { currentSession } from './lab.mjs';
import { pidAlive, readJsonFile, writeJsonAtomic as writeJsonAtomicStrict, updateJson, evictStale, SKIP_WRITE } from './state-file.mjs';
import { getJournalCsFiles, getJournalAsmdefFiles } from './fs-journal.mjs';
import { debugSwallow } from './debug-log.mjs';

export { pidAlive };

// Nhịp tim mỗi 800 ms. Lượt giữ / vé hàng đợi là mồ côi khi PID người giữ không còn sống (nhả trong vài trăm ms), hoặc nhịp tim trễ RẤT
// lâu (STALE_LEASE_MS). Không dùng ngưỡng ngắn (4,2 s như trước): event loop của người giữ bị chặn vài giây (PowerShell đồng bộ hỏi tiến
// trình Unity, máy bận lúc Unity import) là nhịp tim trễ trong khi người giữ VẪN đang chạy lệnh -> phiên khác chiếm lượt, hai phiên cùng ghi.
export const HEARTBEAT_MS = 800;
export const STALE_LEASE_MS = Math.max(5000, Number(process.env.UNITYLAB_LEASE_STALE_MS) || 30000);
const LEASE_INIT_GRACE_MS = 2000;
const WAIT_POLL_MS = 120;

function staleLeaseMs() {
  const v = callerEnv('UNITYLAB_LEASE_STALE_MS');
  return v !== undefined && v !== '' ? Math.max(5000, Number(v) || 30000) : STALE_LEASE_MS;
}

const sharedTurnStore = new AsyncLocalStorage();
const activeProcessLeases = new Set();

function ageMs(file) {
  try { return Math.max(0, Date.now() - fs.statSync(file).mtimeMs); }
  catch { return Infinity; }
}

function touchFile(file) {
  try {
    const t = new Date();
    fs.utimesSync(file, t, t);
  } catch (e) { debugSwallow('shared:touch', e); }
}

const readJsonSafe = (file, fallback = null) => readJsonFile(file, fallback);

// ghi nguyên tử (tools/state-file.mjs); lỗi thì bỏ qua như trước (sổ chủ file .cs chỉ là chẩn đoán), không bao giờ ghi đè không nguyên tử
function writeJsonAtomic(file, value) {
  try { writeJsonAtomicStrict(file, value); } catch (e) { debugSwallow('shared:write-json-atomic', e); }
}

export function sharedSessionId() {
  const explicit = callerSession();
  if (explicit && String(explicit).trim()) return String(explicit).trim();
  return `ppid-${callerPpid()}`;
}

export function isExplicitSession() {
  const explicit = callerSession();
  return !!(explicit && String(explicit).trim());
}

export function isNoWait() {
  return !!(reqCtx()?.noWait || callerEnv('UNITYLAB_NO_WAIT') === '1');
}

export function emitSharedNotice(line) {
  const ctx = reqCtx();
  if (ctx?.mcp) {
    const clean = String(line).trim();
    if (typeof ctx.onNotice === 'function') {
      try { ctx.onNotice(clean); } catch (e) { debugSwallow('shared:notice-cb', e); }
    }
    if (Array.isArray(ctx.notices)) ctx.notices.push(clean);
    return;
  }
  // MCP (stdout chỉ cho JSON-RPC) hoặc --raw / --quiet: sang stderr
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

function sharedDir(dataDirFn, project) {
  return path.join(dataDirFn(project), 'shared');
}

function leaseFileOf(dataDirFn, project) {
  return path.join(sharedDir(dataDirFn, project), 'lease.json');
}

function leaseMetaFileOf(dataDirFn, project) {
  return path.join(sharedDir(dataDirFn, project), 'lease-meta.json');
}

function queueDirOf(dataDirFn, project) {
  return path.join(sharedDir(dataDirFn, project), 'queue');
}

function ownersFileOf(dataDirFn, project) {
  return path.join(sharedDir(dataDirFn, project), 'cs-mtimes.json');
}

const TYPICAL_CMD_SEC = {
  test: 10,
  scenario: 8,
  compile: 5,
  edit: 3,
  set: 2,
  input: 3,
  time: 2,
  trace: 5,
  profile: 6,
  cmd: 5,
};

function typicalSecFor(cmd) {
  const base = String(cmd || '').split(/[:\s]/)[0];
  return TYPICAL_CMD_SEC[base] || 6;
}

export function estimateWaitSec(holder, aheadTickets = 0) {
  let sec = 0;
  if (holder && !holder.stale) {
    const typ = typicalSecFor(holder.cmd);
    const elapsed = Math.floor((holder.heldMs || 0) / 1000);
    sec += Math.max(1, typ - elapsed);
  }
  if (aheadTickets > 0) sec += aheadTickets * 5;
  return Math.max(1, sec);
}

export function readSharedLease(dataDirFn, project) {
  const file = leaseFileOf(dataDirFn, project);
  const raw = readJsonSafe(file, null);
  if (!raw) return null;
  const meta = readJsonSafe(leaseMetaFileOf(dataDirFn, project), null);
  const merged = meta && meta.ticket === raw.ticket
    ? { ...raw, detail: meta.detail ?? raw.detail, enteredPlay: !!(meta.enteredPlay || raw.enteredPlay) }
    : raw;
  const beatAgeMs = ageMs(file);
  const alive = pidAlive(merged.pid);
  const stale = !alive || beatAgeMs > staleLeaseMs();
  return {
    ...merged,
    file,
    alive,
    beatAgeMs: Number.isFinite(beatAgeMs) ? Math.round(beatAgeMs) : null,
    heldMs: Math.max(0, Date.now() - (merged.since || Date.now())),
    stale,
  };
}

export function readSharedQueue(dataDirFn, project) {
  const qdir = queueDirOf(dataDirFn, project);
  if (!fs.existsSync(qdir)) return [];
  let names = [];
  try { names = fs.readdirSync(qdir).filter((n) => n.endsWith('.json')).sort(); } catch { return []; }
  const maxStale = staleLeaseMs();
  const out = [];
  for (const name of names) {
    const file = path.join(qdir, name);
    const info = readJsonSafe(file, null);
    if (!info) continue;
    const beatAgeMs = ageMs(file);
    const alive = pidAlive(info.pid);
    const stale = !alive || beatAgeMs > maxStale;
    out.push({
      ...info,
      ticket: name,
      file,
      alive,
      beatAgeMs: Number.isFinite(beatAgeMs) ? Math.round(beatAgeMs) : null,
      waitMs: Math.max(0, Date.now() - (info.since || Date.now())),
      stale,
    });
  }
  return out;
}

export function releaseStaleShared(dataDirFn, project, { force = false } = {}) {
  const leaseFile = leaseFileOf(dataDirFn, project);
  let rawLease = null;
  try { rawLease = fs.readFileSync(leaseFile, 'utf8'); } catch (e) { debugSwallow('shared:read-lease', e); }
  const cur = readSharedLease(dataDirFn, project);
  let releasedLease = null;
  if (cur && (force || cur.stale)) {
    const evicted = force
      ? (() => {
          const dead = `${leaseFile}.rel-${process.pid}-${Date.now()}`;
          try { fs.renameSync(leaseFile, dead); fs.unlinkSync(dead); return true; } catch { return false; }
        })()
      : (rawLease !== null && evictStale(leaseFile, rawLease));
    if (evicted) {
      releasedLease = {
        session: cur.session,
        pid: cur.pid,
        cmd: cur.cmd,
        detail: cur.detail || null,
        heldMs: cur.heldMs,
        enteredPlay: !!cur.enteredPlay,
        reason: force ? (cur.stale ? 'stale' : 'forced') : (!cur.alive ? 'holder process exited' : 'heartbeat timed out'),
      };
    }
  }
  const q = readSharedQueue(dataDirFn, project);
  const prunedTickets = [];
  for (const item of q) {
    if (force || item.stale) {
      try {
        fs.unlinkSync(item.file);
        prunedTickets.push({ session: item.session, pid: item.pid, cmd: item.cmd });
      } catch (e) { debugSwallow('shared:prune-ticket', e); }
    }
  }
  return {
    ok: true,
    releasedLease,
    prunedTickets,
    activeHolder: readSharedLease(dataDirFn, project),
    queue: readSharedQueue(dataDirFn, project).filter((x) => !x.stale),
  };
}

function formatHolderDesc(h) {
  if (!h) return 'another session';
  const heldSec = ((h.heldMs || 0) / 1000).toFixed(1);
  const what = h.detail ? `${h.cmd} [${h.detail}]` : h.cmd;
  return `${h.session} (PID ${h.pid}, ${what} for ${heldSec}s)`;
}

export function formatBusyTurnError(holder, aheadTickets = 0) {
  const est = estimateWaitSec(holder, aheadTickets);
  const queuePart = aheadTickets > 0 ? `, ${aheadTickets} ahead in queue` : '';
  return `Editor turn is busy (--no-wait): held by ${formatHolderDesc(holder)}${queuePart}, est. ~${est}s`;
}

export function currentTurnFor(project) {
  const map = sharedTurnStore.getStore();
  if (!map) return null;
  return map.get(String(project).toLowerCase()) || null;
}

function hasQueuedWaiters(dataDirFn, project) {
  try {
    const items = fs.readdirSync(queueDirOf(dataDirFn, project));
    return items.some((n) => n.endsWith('.json'));
  } catch {
    return false;
  }
}

export function updateSharedTurnDetail(dataDirFn, project, detail) {
  const turn = currentTurnFor(project);
  if (!turn) return;
  const next = detail || null;
  if (turn.detail === next) return;
  turn.detail = next;
  // Không có agent nào đang chờ trong hàng đợi và chưa từng ghi meta -> bỏ qua ghi lease-meta.json (tiết kiệm 1 lượt ghi đĩa mỗi bước scenario)
  if (!turn.wroteMeta && !hasQueuedWaiters(dataDirFn, project)) return;
  turn.wroteMeta = true;
  // Ghi vào file phụ lease-meta.json (không chạm lease.json nên không bao giờ tạo cửa sổ rỗng làm mất lease;
  // ghi trực tiếp tránh tạo/đổi tên .tmp mỗi bước scenario gây trễ quét Defender ~4 ms/bước)
  try {
    fs.writeFileSync(leaseMetaFileOf(dataDirFn, project), JSON.stringify({
      ticket: turn.ticket,
      detail: turn.detail,
      enteredPlay: !!turn.enteredPlay,
    }));
  } catch (e) { debugSwallow('shared:write-lease-meta', e); }
}

export function markSharedTurnEnteredPlay(dataDirFn, project) {
  const turn = currentTurnFor(project);
  if (!turn || turn.enteredPlay) return;
  turn.enteredPlay = true;
  turn.wroteMeta = true;
  try {
    fs.writeFileSync(leaseMetaFileOf(dataDirFn, project), JSON.stringify({
      ticket: turn.ticket,
      detail: turn.detail,
      enteredPlay: true,
    }));
  } catch (e) { debugSwallow('shared:write-lease-play', e); }
}

export async function withSharedTurn(
  { dataDirFn, project, cmd, detail = null, noWait = undefined, waitMaxMs = 600000, onReclaimPlay = null },
  fn
) {
  // Phiên git worktree đã có cơ chế lease riêng trong tools/lab.mjs
  if (currentSession()) return fn();

  const projKey = String(project).toLowerCase();
  const existingMap = sharedTurnStore.getStore();
  const existing = existingMap?.get(projKey);
  if (existing) {
    const prevDetail = existing.detail;
    if (detail && detail !== prevDetail) updateSharedTurnDetail(dataDirFn, project, detail);
    try {
      return await fn();
    } finally {
      if (detail && detail !== prevDetail) updateSharedTurnDetail(dataDirFn, project, prevDetail);
    }
  }

  const wantNoWait = noWait !== undefined ? !!noWait : isNoWait();
  const session = sharedSessionId();
  const pid = callerPid();
  const ppid = callerPpid();
  const sDir = sharedDir(dataDirFn, project);
  const qDir = queueDirOf(dataDirFn, project);
  const leaseFile = leaseFileOf(dataDirFn, project);
  let qEntries;
  try { qEntries = fs.readdirSync(qDir); } catch {
    fs.mkdirSync(qDir, { recursive: true });
    qEntries = [];
  }

  const safeSess = session.replace(/[^A-Za-z0-9_.-]/g, '_').slice(0, 28);
  const ticketName = `${String(Date.now()).padStart(15, '0')}-${pid}-${safeSess}-${crypto.randomBytes(3).toString('hex')}.json`;
  const t0 = Date.now();
  let reclaimedPlay = false;
  let acquiredTurn = null;

  // Đường nhanh không tranh chấp: queue/ trống thì tạo độc quyền lease.json ngay (wx), bỏ tạo/đọc/xóa file vé queue thừa
  if (!qEntries.some((n) => n.endsWith('.json'))) {
    try {
      const fd = fs.openSync(leaseFile, 'wx');
      const payload = {
        session,
        pid,
        ppid,
        cmd,
        detail,
        ticket: ticketName,
        since: Date.now(),
        enteredPlay: false,
      };
      let st0 = null;
      try {
        fs.writeSync(fd, JSON.stringify(payload));
        st0 = fs.fstatSync(fd, { bigint: true });
      } finally { fs.closeSync(fd); }
      acquiredTurn = {
        project,
        file: leaseFile,
        ticket: ticketName,
        session,
        pid,
        cmd,
        detail,
        since: payload.since,
        ino: st0?.ino ?? 0n,
        birthtimeNs: st0?.birthtimeNs ?? 0n,
        size: st0?.size ?? 0n,
        enteredPlay: false,
        wroteMeta: false,
        waitedMs: 0,
        beat: null,
      };
    } catch (e) {
      // Windows NTFS: direct unlinkSync of a lease while a reader holds a handle leaves DELETE PENDING (EPERM/EBUSY/EACCES) briefly -> fall through to queue retry loop
      if (e?.code !== 'EEXIST' && !['EPERM', 'EBUSY', 'EACCES'].includes(e?.code)) throw e;
    }
  }

  if (!acquiredTurn) {
    // Kiểm nhanh --no-wait trước khi tạo vé hàng đợi nếu đã có người giữ còn sống
    if (wantNoWait) {
      const cur = readSharedLease(dataDirFn, project);
      if (cur && !cur.stale) {
        const liveQ = readSharedQueue(dataDirFn, project).filter((x) => !x.stale);
        throw Object.assign(new Error(formatBusyTurnError(cur, liveQ.length)), { busy: true, holder: cur });
      }
    }

    const ticketFile = path.join(qDir, ticketName);
    fs.writeFileSync(ticketFile, JSON.stringify({ session, pid, ppid, cmd, detail, since: Date.now() }));
    const ticketBeat = setInterval(() => touchFile(ticketFile), HEARTBEAT_MS);
    if (ticketBeat.unref) ticketBeat.unref();

    let lastAnnouncedHolderKey = '';

    try {
      while (!acquiredTurn) {
        if (isClientDisconnected()) throw new Error('CLI client disconnected while waiting for Editor turn');

        // Dọn vé hàng đợi mồ côi
        const allTickets = readSharedQueue(dataDirFn, project);
        const liveTickets = [];
        for (const tk of allTickets) {
          if (tk.ticket !== ticketName && tk.stale) {
            try { fs.unlinkSync(tk.file); } catch (e) { debugSwallow('shared:unlink-stale-ticket', e); }
          } else {
            liveTickets.push(tk);
          }
        }

        const myIdx = liveTickets.findIndex((t) => t.ticket === ticketName);
        if (myIdx <= 0) {
          try {
            const fd = fs.openSync(leaseFile, 'wx');
            const payload = {
              session,
              pid,
              ppid,
              cmd,
              detail,
              ticket: ticketName,
              since: Date.now(),
              enteredPlay: false,
            };
            let st0 = null;
            try {
              fs.writeSync(fd, JSON.stringify(payload));
              st0 = fs.fstatSync(fd, { bigint: true });
            } finally { fs.closeSync(fd); }
            acquiredTurn = {
              project,
              file: leaseFile,
              ticket: ticketName,
              session,
              pid,
              cmd,
              detail,
              since: payload.since,
              ino: st0?.ino ?? 0n,
              birthtimeNs: st0?.birthtimeNs ?? 0n,
              size: st0?.size ?? 0n,
              enteredPlay: false,
              wroteMeta: false,
              waitedMs: Date.now() - t0,
              beat: null,
            };
            break;
          } catch (e) {
            if (['EPERM', 'EBUSY', 'EACCES'].includes(e?.code)) {
              // Windows DELETE PENDING window while another reader closes lease.json: sleep briefly and retry
              await sleepClientAware(15);
              continue;
            }
            if (e?.code !== 'EEXIST') throw e;
            let rawLease = null;
            try { rawLease = fs.readFileSync(leaseFile, 'utf8'); } catch { continue; }
            const cur = readSharedLease(dataDirFn, project);
            // File lease vừa tạo chưa ghi xong nội dung JSON: đợi cửa sổ ân hạn 2 s thay vì cướp lượt ngay
            if (!cur && ageMs(leaseFile) < LEASE_INIT_GRACE_MS) {
              // đang khởi tạo, chờ vòng lặp tiếp theo
            } else if (!cur || cur.stale) {
              if (evictStale(leaseFile, rawLease)) {
                if (cur?.enteredPlay) reclaimedPlay = true;
                continue;
              }
            }
          }
        }

        const rawCur = readSharedLease(dataDirFn, project);
        const liveCur = rawCur && !rawCur.stale ? rawCur : null;
        const nextHead = !liveCur && myIdx > 0 && liveTickets[0] ? { ...liveTickets[0], heldMs: liveTickets[0].waitMs } : null;
        const cur = liveCur || nextHead;
        const ahead = liveCur ? Math.max(0, myIdx) : Math.max(0, myIdx - 1);
        if (wantNoWait) {
          throw Object.assign(new Error(formatBusyTurnError(cur, ahead)), { busy: true, holder: cur });
        }
        if (Date.now() - t0 > waitMaxMs) {
          throw Object.assign(
            new Error(`Timed out after ${Math.round((Date.now() - t0) / 1000)}s waiting for Editor turn: held by ${formatHolderDesc(cur)}`),
            { busy: true, holder: cur }
          );
        }
        if (liveCur) {
          const holderKey = `${liveCur.ticket || liveCur.pid}:${liveCur.session}`;
          if (holderKey !== lastAnnouncedHolderKey) {
            lastAnnouncedHolderKey = holderKey;
            const est = estimateWaitSec(liveCur, ahead);
            const qText = ahead > 0 ? `${ahead} ahead in queue` : 'next in line';
            emitSharedNotice(`  waiting for Editor turn: held by ${formatHolderDesc(liveCur)} · ${qText}, est. ~${est}s`);
          }
        }
        await sleepClientAware(WAIT_POLL_MS);
      }
    } finally {
      clearInterval(ticketBeat);
      try { fs.unlinkSync(ticketFile); } catch { /* */ }
    }
  }

  acquiredTurn.beat = setInterval(() => {
    if (isClientDisconnected()) return;
    touchFile(leaseFile);
  }, HEARTBEAT_MS);
  if (acquiredTurn.beat.unref) acquiredTurn.beat.unref();
  activeProcessLeases.add(acquiredTurn);

  const nextMap = new Map(existingMap || []);
  nextMap.set(projKey, acquiredTurn);

  try {
    if (reclaimedPlay && typeof onReclaimPlay === 'function') {
      await onReclaimPlay().catch((e) => debugSwallow('shared:reclaim-play', e));
    }
    return await sharedTurnStore.run(nextMap, fn);
  } finally {
    clearInterval(acquiredTurn.beat);
    activeProcessLeases.delete(acquiredTurn);
    let fastUnlinked = false;
    if (acquiredTurn.ino > 0n && acquiredTurn.birthtimeNs > 0n && !acquiredTurn.wroteMeta && Date.now() - acquiredTurn.since < 2000) {
      try {
        const st1 = fs.statSync(leaseFile, { bigint: true });
        if (st1.ino === acquiredTurn.ino && st1.birthtimeNs === acquiredTurn.birthtimeNs && st1.size === acquiredTurn.size) {
          fs.unlinkSync(leaseFile);
          fastUnlinked = true;
        }
      } catch (e) {
        if (e?.code === 'ENOENT') fastUnlinked = true;
      }
    }
    if (!fastUnlinked) {
      let rawLease = null;
      try { rawLease = fs.readFileSync(leaseFile, 'utf8'); } catch { /* */ }
      let cur = null;
      if (rawLease) { try { cur = JSON.parse(rawLease); } catch { /* */ } }
      if (cur?.ticket === acquiredTurn.ticket) {
        evictStale(leaseFile, rawLease);
        if (acquiredTurn.wroteMeta) {
          try {
            const metaFile = leaseMetaFileOf(dataDirFn, project);
            const rawMeta = fs.readFileSync(metaFile, 'utf8');
            const meta = JSON.parse(rawMeta);
            if (meta?.ticket === acquiredTurn.ticket) evictStale(metaFile, rawMeta);
          } catch { /* */ }
        }
      }
    }
  }
}

const dropProcessLeases = () => {
  for (const ls of activeProcessLeases) {
    try {
      const raw = fs.readFileSync(ls.file, 'utf8');
      const cur = JSON.parse(raw);
      if (cur?.ticket === ls.ticket) evictStale(ls.file, raw);
    } catch (e) { debugSwallow('shared:drop-process-lease', e); }
  }
  activeProcessLeases.clear();
};
process.on('exit', dropProcessLeases);

// Những hành động trong scenario cần giữ lượt độc quyền trên Editor dùng chung
const EXCLUSIVE_SCENARIO_ACTIONS = new Set([
  'play', 'stop', 'compile', 'reload', 'write', 'replace', 'test', 'edit', 'set', 'click', 'tap', 'drag', 'swipe',
  'scroll', 'pointer', 'pinch', 'type', 'inputaction', 'gamepad', 'key', 'safearea', 'time', 'gamesize', 'menu', 'cmd', 'shot', 'trace', 'profile',
  'watch', 'assetsync', 'playshot',
]);

export function scenarioNeedsExclusiveTurn(steps, opts = {}) {
  if (opts?.from !== undefined && opts?.from !== null && opts?.from !== false && opts?.from !== '') return true;
  if (!Array.isArray(steps)) return false;
  for (const raw of steps) {
    if (typeof raw === 'string') {
      if (EXCLUSIVE_SCENARIO_ACTIONS.has(raw)) return true;
    } else if (raw && typeof raw === 'object') {
      for (const k of Object.keys(raw)) {
        if (EXCLUSIVE_SCENARIO_ACTIONS.has(k)) return true;
      }
    }
  }
  return false;
}

export function callNeedsExclusiveTurn(cmd, opts = {}) {
  const body = opts?.body;
  if (cmd === 'edit' || cmd === 'set') return true;
  if (cmd === 'recorder') return !!body?.clear;
  if (cmd === 'settings') return !!(body && (body.addTag || body.removeTag || body.setLayer || body.addSortingLayer || body.collision || body.buildScenes || body.render || body.quality || body.graphics || body.time || body.player));
  if (cmd === 'editor') return true;
  if (cmd === 'input' || cmd === 'fakeinput' || cmd === 'time' || cmd === 'shot') return true;
  if (cmd === 'profile') return !body?.read && !body?.cancel;
  if (cmd === 'watch') return !body?.cancel && !body?.read;
  if (cmd === 'trace') {
    const a = String(body?.action || '').toLowerCase();
    return a !== 'stop' && a !== 'read';
  }
  if (cmd === 'assetsync') return !body?.status;
  if (cmd === 'test') return !body?.cancel;
  if (cmd === 'verify') {
    if (body?.cancel) return false;
    const m = String(body?.mode || 'sanity').toLowerCase();
    if (m === 'recorder') return !!body?.clear;
    return (m === 'fuzz' && !body?.read && !body?.cancel) || m === 'preflight' || m === 'ui_sweep';
  }
  if (cmd === 'cmd' && body?.cmd) {
    return ['play', 'stop', 'restart-play', 'playshot', 'import', 'bind', 'tmp', 'shotscene', 'menu', 'open', 'click', 'gamesize', 'overlay', 'overlay-off'].includes(body.cmd);
  }
  return false;
}

// ---------- chẩn đoán nhanh khi chính Unity đang bận (import, build player, biên dịch, hộp thoại) ----------

export async function describeUnityBusy(project, { peekUnity, unityLogTail, listDialogs, dialogText, unityProcesses, peek = null }) {
  const pk = peek || await peekUnity(project, 800);
  const st = pk.lastStatus || null;
  const tail = unityLogTail(project, typeof st?.batchMode === 'boolean' ? st.batchMode : null, 6);
  const lastLine = tail.length ? tail[tail.length - 1] : '';

  // Kiểm hộp thoại modal khi không phải batchmode
  if (st?.batchMode !== true && (pk.mainThreadLagMs >= 1200 || pk.portState === 'http-timeout' || pk.portState === 'busy')) {
    try {
      const pids = pk.processId ? [pk.processId] : unityProcesses(project).map((p) => p.pid);
      const ds = pids.length ? (await listDialogs(pids)).map(dialogText) : [];
      if (ds.length) {
        return { busy: true, kind: 'dialog', summary: `showing modal dialog (${ds.join(' · ')})`, peek: pk, logTail: tail };
      }
    } catch (e) { debugSwallow('shared:list-dialogs', e); }
  }

  const buildLine = [...tail].reverse().find((l) => /Building Player|BuildPlayer|BuildPipeline|Compiling shader variants|Stripping assemblies|Packaging assets/i.test(l));
  if (buildLine && (pk.mainThreadLagMs >= 800 || pk.portState !== 'answering' || st?.isUpdating)) {
    return { busy: true, kind: 'build-player', summary: `building player (${buildLine.slice(0, 120)})`, peek: pk, logTail: tail };
  }

  const impLine = [...tail].reverse().find((l) => /Start importing |Importing |Refresh|AssetDatabase/i.test(l));
  const recentImport = typeof pk.importActivityAgoMs === 'number' && pk.importActivityAgoMs >= 0 && pk.importActivityAgoMs < 15000;
  if (st?.isUpdating || pk.isUpdating || recentImport || (impLine && (pk.mainThreadLagMs >= 800 || pk.portState !== 'answering'))) {
    return {
      busy: true,
      kind: 'asset-import',
      summary: `importing assets${impLine ? ` (${impLine.slice(0, 120)})` : ''}`,
      peek: pk,
      logTail: tail,
    };
  }

  if (st?.isCompiling) {
    const compLine = [...tail].reverse().find((l) => /Compiling |BeeDriver|ScriptCompilation/i.test(l));
    return {
      busy: true,
      kind: 'compiling',
      summary: st.isPlaying && st.compileDeferred
        ? 'in Play mode (script compilation deferred until Play stops)'
        : `compiling scripts${compLine ? ` (${compLine.slice(0, 120)})` : ''}`,
      peek: pk,
      logTail: tail,
    };
  }

  if (pk.portState === 'refused') {
    const impLine = [...tail].reverse().find((l) => /Start importing |Building Player|Domain Reload|Reloading assemblies/i.test(l));
    return {
      busy: true,
      kind: 'domain-reload',
      summary: `reloading domain or starting up${impLine ? ` (${impLine.slice(0, 120)})` : ''}`,
      peek: pk,
      logTail: tail,
    };
  }

  if (st?.willChangePlaymode) {
    return { busy: true, kind: 'playmode-transition', summary: 'entering or exiting Play mode', peek: pk, logTail: tail };
  }

  if (pk.currentCommand && (pk.mainThreadLagMs >= 1000 || pk.pendingCommands > 0)) {
    return {
      busy: true,
      kind: 'command',
      summary: `running command "${pk.currentCommand}"${pk.mainThreadLagMs >= 1000 ? ` (${(pk.mainThreadLagMs / 1000).toFixed(1)}s)` : ''}`,
      peek: pk,
      logTail: tail,
    };
  }

  if (pk.mainThreadLagMs >= 1500 || pk.portState === 'http-timeout' || pk.portState === 'busy') {
    const lagText = pk.mainThreadLagMs >= 0 ? ` for ${(pk.mainThreadLagMs / 1000).toFixed(1)}s` : '';
    const hint = lastLine ? ` (${lastLine.slice(0, 120)})` : '';
    return { busy: true, kind: 'main-thread-busy', summary: `Unity main thread busy${lagText}${hint}`, peek: pk, logTail: tail };
  }

  return { busy: false, kind: 'idle', summary: st?.isPlaying ? 'in Play mode (idle)' : 'idle', peek: pk, logTail: tail };
}

// ---------- theo dõi chủ sở hữu file .cs & cô lập lỗi biên dịch giữa các phiên ----------

const SKIP_SCAN_DIRS = new Set(['UnityLab', 'LabCode.PsdUiBridge', 'Library', 'Temp', 'Logs', 'obj', '.git']);

function scanCsFiles(project) {
  const cached = getJournalCsFiles(project);
  if (cached) return cached;
  const out = {};
  const walk = (absDir, relPrefix) => {
    let entries;
    try { entries = fs.readdirSync(absDir, { withFileTypes: true }); } catch { return; }
    for (const e of entries) {
      if (e.name.startsWith('.')) continue;
      if (e.isDirectory()) {
        if (SKIP_SCAN_DIRS.has(e.name)) continue;
        walk(path.join(absDir, e.name), `${relPrefix}/${e.name}`);
      } else if (e.isFile() && e.name.endsWith('.cs')) {
        const full = path.join(absDir, e.name);
        try {
          const st = fs.statSync(full);
          out[`${relPrefix}/${e.name}`] = { mtimeMs: Math.floor(st.mtimeMs), size: st.size };
        } catch (err) { debugSwallow('shared:stat-cs', err); }
      }
    }
  };
  walk(path.join(project, 'Assets'), 'Assets');
  walk(path.join(project, 'Packages'), 'Packages');
  return out;
}

const asmdefNameCache = new Map(); // fullPath -> { mtimeMs, size, dll }

function asmdefDllName(full, fileName, mtimeMs, size) {
  const hit = asmdefNameCache.get(full);
  if (hit && hit.mtimeMs === mtimeMs && hit.size === size) return hit.dll;
  const parsed = readJsonSafe(full, null);
  const asmName = (parsed && typeof parsed.name === 'string' && parsed.name.trim())
    ? parsed.name.trim()
    : path.basename(fileName, '.asmdef');
  const dll = asmName ? `${asmName}.dll` : null;
  if (asmdefNameCache.size >= 512) asmdefNameCache.clear();
  asmdefNameCache.set(full, { mtimeMs, size, dll });
  return dll;
}

function collectProjectAssemblyDlls(project) {
  const dlls = new Set([
    'Assembly-CSharp.dll',
    'Assembly-CSharp-firstpass.dll',
    'Assembly-CSharp-Editor.dll',
    'Assembly-CSharp-Editor-firstpass.dll',
    'Game.dll',
  ]);
  const journalAsmdefs = getJournalAsmdefFiles(project);
  if (journalAsmdefs) {
    for (const entry of journalAsmdefs) {
      const dll = asmdefDllName(entry.full, path.basename(entry.rel), entry.mtimeMs, entry.size);
      if (dll) dlls.add(dll);
    }
    return dlls;
  }
  const walkAsmdef = (absDir) => {
    let entries;
    try { entries = fs.readdirSync(absDir, { withFileTypes: true }); } catch { return; }
    for (const e of entries) {
      if (e.name.startsWith('.')) continue;
      if (e.isDirectory()) {
        if (SKIP_SCAN_DIRS.has(e.name)) continue;
        walkAsmdef(path.join(absDir, e.name));
      } else if (e.isFile() && e.name.toLowerCase().endsWith('.asmdef')) {
        const full = path.join(absDir, e.name);
        try {
          const st = fs.statSync(full);
          const dll = asmdefDllName(full, e.name, Math.floor(st.mtimeMs), st.size);
          if (dll) dlls.add(dll);
        } catch (err) { debugSwallow('shared:stat-asmdef', err); }
      }
    }
  };
  walkAsmdef(path.join(project, 'Assets'));
  const pkgsDir = path.join(project, 'Packages');
  if (fs.existsSync(pkgsDir)) walkAsmdef(pkgsDir);
  return dlls;
}

function newestScriptAssemblyMtime(project) {
  const asmDir = path.join(project, 'Library', 'ScriptAssemblies');
  if (!fs.existsSync(asmDir)) return 0;
  let best = 0;
  try {
    const projectDlls = collectProjectAssemblyDlls(project);
    for (const name of projectDlls) {
      const f = path.join(asmDir, name);
      if (fs.existsSync(f)) best = Math.max(best, Math.floor(fs.statSync(f).mtimeMs));
    }
    if (best === 0) {
      for (const ent of fs.readdirSync(asmDir, { withFileTypes: true })) {
        if (!ent.isFile() || !ent.name.toLowerCase().endsWith('.dll')) continue;
        if (/^(Unity\.|UnityEngine\.|UnityEditor\.|UnityLab\.)/i.test(ent.name)) continue;
        best = Math.max(best, Math.floor(fs.statSync(path.join(asmDir, ent.name)).mtimeMs));
      }
    }
  } catch (e) { debugSwallow('shared:asm-mtime', e); }
  return best;
}

const ownersCache = new Map(); // file -> { mtimeMs, size, data }

function readOwnersCached(file) {
  try {
    const st = fs.statSync(file);
    const hit = ownersCache.get(file);
    if (hit && hit.mtimeMs === st.mtimeMs && hit.size === st.size) return hit.data;
    const data = readJsonSafe(file, null);
    if (ownersCache.size >= 16) ownersCache.clear();
    ownersCache.set(file, { mtimeMs: st.mtimeMs, size: st.size, data });
    return data;
  } catch {
    ownersCache.delete(file);
    return null;
  }
}

function updateOwnersCache(file, data) {
  try {
    const st = fs.statSync(file);
    if (ownersCache.size >= 16) ownersCache.clear();
    ownersCache.set(file, { mtimeMs: st.mtimeMs, size: st.size, data });
  } catch {
    ownersCache.delete(file);
  }
}

function writeOwnersState(file, project, mutateFn, fallback = null) {
  let wrote = false;
  let written = null;
  updateJson(file, (prev) => {
    const next = mutateFn(prev);
    if (next === null || next === undefined) return SKIP_WRITE;
    wrote = true;
    written = next;
    return next;
  }, fallback, { compact: true });
  if (wrote) updateOwnersCache(file, written);
}

// Ghi nhận các file .cs thay đổi cho phiên hiện tại khi phiên gọi compile / scenario / test (claimChanges: true).
// touchedFiles: khi đã biết danh sách file .cs vừa chạm (vd. auto-apply / write / replace), chỉ stat đúng những file đó nếu sổ đã tồn tại.
export function recordSessionSources(dataDirFn, project, { session = sharedSessionId(), claimChanges = false, touchedFiles = null, deferWrite = false } = {}) {
  if (currentSession()) return { session, claimed: [], dirtyForSession: [], flush: () => {} };
  const file = ownersFileOf(dataDirFn, project);
  const existing = readOwnersCached(file);
  const fastPartial = Array.isArray(touchedFiles) && touchedFiles.length > 0 && existing?.files && typeof existing.files === 'object';
  let disk = null;
  const touchedStats = new Map();
  if (fastPartial) {
    for (const raw of touchedFiles) {
      const rel = String(raw || '').replace(/\\/g, '/').replace(/^\/+/, '');
      if (!rel.endsWith('.cs')) continue;
      try {
        const st = fs.statSync(path.join(project, rel));
        touchedStats.set(rel, { mtimeMs: Math.floor(st.mtimeMs), size: st.size });
      } catch {
        touchedStats.set(rel, null);
      }
    }
  } else {
    disk = scanCsFiles(project);
  }
  const claimed = [];
  const removed = [];
  const dirtyForSession = [];

  // Đường nhanh không đổi: không file .cs nào thêm/xóa/sửa so với sổ hiện tại -> không khóa, không ghi lại đĩa
  if (existing?.files && typeof existing.files === 'object') {
    let anyChange = false;
    if (fastPartial) {
      for (const [rel, cur] of touchedStats) {
        const old = existing.files[rel];
        if (!cur) { if (old) { anyChange = true; break; } continue; }
        if (!old || (claimChanges && (old.mtimeMs !== cur.mtimeMs || old.size !== cur.size))) { anyChange = true; break; }
      }
    } else {
      const diskKeys = Object.keys(disk);
      const oldKeys = Object.keys(existing.files);
      if (diskKeys.length !== oldKeys.length) {
        anyChange = true;
      } else {
        for (const rel of diskKeys) {
          const old = existing.files[rel];
          const cur = disk[rel];
          if (!old || (claimChanges && (old.mtimeMs !== cur.mtimeMs || old.size !== cur.size))) { anyChange = true; break; }
        }
      }
    }
    if (!anyChange) {
      for (const [rel, entry] of Object.entries(existing.files)) {
        if (entry?.owner === session && entry.mtimeMs > (entry.compiledMtimeMs || 0)) dirtyForSession.push(rel);
      }
      return { session, claimed, removed, dirtyForSession, disk, flush: () => {} };
    }
  }

  let cachedDllStamp = null;
  const getDllStamp = () => cachedDllStamp ?? (cachedDllStamp = newestScriptAssemblyMtime(project));
  const doWrite = () => {
    try {
      writeOwnersState(file, project, (prev) => {
        claimed.length = 0;
        dirtyForSession.length = 0;
        const now = Date.now();
        if (fastPartial && prev?.files && typeof prev.files === 'object') {
          let mutated = false;
          for (const [rel, cur] of touchedStats) {
            if (!cur) {
              if (rel in prev.files) { delete prev.files[rel]; mutated = true; }
              continue;
            }
            const old = prev.files[rel];
            const changed = !old || old.mtimeMs !== cur.mtimeMs || old.size !== cur.size;
            if (changed && claimChanges) {
              prev.files[rel] = {
                mtimeMs: cur.mtimeMs,
                size: cur.size,
                compiledMtimeMs: old?.compiledMtimeMs ?? getDllStamp(),
                owner: session,
                at: now,
              };
              claimed.push(rel);
              mutated = true;
            } else if (!old) {
              prev.files[rel] = {
                mtimeMs: cur.mtimeMs,
                size: cur.size,
                compiledMtimeMs: getDllStamp(),
                owner: null,
                at: now,
              };
              mutated = true;
            }
          }
          for (const [rel, entry] of Object.entries(prev.files)) {
            if (entry?.owner === session && entry.mtimeMs > (entry.compiledMtimeMs || 0)) dirtyForSession.push(rel);
          }
          if (!mutated) return null;
          prev.updatedAt = now;
          return prev;
        }

        if (!disk) disk = scanCsFiles(project);
        if (!prev || !prev.files || typeof prev.files !== 'object') {
          const dllStamp = getDllStamp();
          const files = {};
          for (const [rel, cur] of Object.entries(disk)) {
            const recentlyEdited = claimChanges && dllStamp > 0 && cur.mtimeMs > dllStamp + 50;
            files[rel] = {
              mtimeMs: cur.mtimeMs,
              size: cur.size,
              compiledMtimeMs: recentlyEdited ? dllStamp : cur.mtimeMs,
              owner: recentlyEdited ? session : null,
              at: recentlyEdited ? now : 0,
            };
            if (recentlyEdited) {
              claimed.push(rel);
              dirtyForSession.push(rel);
            }
          }
          return { version: 1, updatedAt: now, files };
        }

        const nextFiles = {};
        for (const [rel, cur] of Object.entries(disk)) {
          const old = prev.files[rel];
          const changed = !old || old.mtimeMs !== cur.mtimeMs || old.size !== cur.size;
          if (changed && claimChanges) {
            nextFiles[rel] = {
              mtimeMs: cur.mtimeMs,
              size: cur.size,
              compiledMtimeMs: old?.compiledMtimeMs ?? getDllStamp(),
              owner: session,
              at: now,
            };
            claimed.push(rel);
          } else if (old) {
            nextFiles[rel] = old;
          } else {
            // File mới xuất hiện trên đĩa nhưng lệnh hiện tại chỉ đọc / eval: chưa gán nhầm cho phiên đọc
            nextFiles[rel] = {
              mtimeMs: cur.mtimeMs,
              size: cur.size,
              compiledMtimeMs: getDllStamp(),
              owner: null,
              at: now,
            };
          }
          const entry = nextFiles[rel];
          if (entry.owner === session && entry.mtimeMs > (entry.compiledMtimeMs || 0)) {
            dirtyForSession.push(rel);
          }
        }
        return { version: 1, updatedAt: now, files: nextFiles, lastErrors: prev.lastErrors || null };
      }, null);
    } catch (e) { debugSwallow('shared:record-sources', e); }
  };

  if (deferWrite) {
    if (fastPartial && existing?.files) {
      for (const [rel, cur] of touchedStats) {
        if (!cur) { if (rel in existing.files) removed.push(rel); continue; }
        const old = existing.files[rel];
        if ((!old || old.mtimeMs !== cur.mtimeMs || old.size !== cur.size) && claimChanges) {
          claimed.push(rel);
          dirtyForSession.push(rel);
        }
      }
      for (const [rel, entry] of Object.entries(existing.files)) {
        if (entry?.owner === session && entry.mtimeMs > (entry.compiledMtimeMs || 0) && !dirtyForSession.includes(rel)) dirtyForSession.push(rel);
      }
    } else {
      if (!disk) disk = scanCsFiles(project);
      if (!existing?.files) {
        const dllStamp = claimChanges ? getDllStamp() : 0;
        for (const [rel, cur] of Object.entries(disk)) {
          if (claimChanges && dllStamp > 0 && cur.mtimeMs > dllStamp + 50) {
            claimed.push(rel);
            dirtyForSession.push(rel);
          }
        }
      } else {
        for (const [rel, cur] of Object.entries(disk)) {
          const old = existing.files[rel];
          const changed = !old || old.mtimeMs !== cur.mtimeMs || old.size !== cur.size;
          if (changed && claimChanges) {
            claimed.push(rel);
            dirtyForSession.push(rel);
          } else if (old && old.owner === session && old.mtimeMs > (old.compiledMtimeMs || 0)) {
            dirtyForSession.push(rel);
          }
        }
        for (const rel of Object.keys(existing.files)) {
          if (!(rel in disk)) removed.push(rel);
        }
      }
    }
    let flushed = false;
    return { session, claimed, removed, dirtyForSession, disk, flush: () => { if (!flushed) { flushed = true; doWrite(); } } };
  }

  doWrite();
  return { session, claimed, removed, dirtyForSession, disk, flush: () => {} };
}

export function markCompiledClean(dataDirFn, project, { knownDisk = null, touchedFiles = null, claimSession = null, claimFiles = null } = {}) {
  if (currentSession()) return;
  const file = ownersFileOf(dataDirFn, project);
  const existing = readOwnersCached(file);
  const claimSet = claimSession && Array.isArray(claimFiles) && claimFiles.length ? new Set(claimFiles) : null;
  if (!existing?.files && !claimSet) return;
  const fastPartial = !knownDisk && Array.isArray(touchedFiles) && touchedFiles.length > 0 && !!existing?.files;
  if (fastPartial) {
    const touchedStats = new Map();
    for (const raw of touchedFiles) {
      const rel = String(raw || '').replace(/\\/g, '/').replace(/^\/+/, '');
      if (!rel.endsWith('.cs')) continue;
      try {
        const st = fs.statSync(path.join(project, rel));
        touchedStats.set(rel, { mtimeMs: Math.floor(st.mtimeMs), size: st.size });
      } catch {
        touchedStats.set(rel, null);
      }
    }
    if (!existing.lastErrors && !claimSet) {
      let dirty = false;
      for (const [rel, cur] of touchedStats) {
        const old = existing.files[rel];
        if (!cur) { if (old) { dirty = true; break; } continue; }
        if (!old || old.mtimeMs !== cur.mtimeMs || old.size !== cur.size || old.compiledMtimeMs !== cur.mtimeMs) { dirty = true; break; }
      }
      if (!dirty) return;
    }
    try {
      const now = Date.now();
      writeOwnersState(file, project, (prev) => {
        if (!prev?.files) return null;
        for (const [rel, cur] of touchedStats) {
          if (!cur) { delete prev.files[rel]; continue; }
          const old = prev.files[rel];
          const claimedHere = claimSet?.has(rel);
          prev.files[rel] = {
            mtimeMs: cur.mtimeMs,
            size: cur.size,
            compiledMtimeMs: cur.mtimeMs,
            owner: claimedHere ? claimSession : (old?.owner ?? null),
            at: claimedHere ? now : (old?.at ?? 0),
          };
        }
        prev.lastErrors = null;
        prev.updatedAt = now;
        return prev;
      }, null);
    } catch (e) { debugSwallow('shared:mark-clean-partial', e); }
    return;
  }
  const disk = knownDisk || scanCsFiles(project);
  // Đường nhanh không đổi: mọi file đã có compiledMtimeMs khớp và không có lastErrors -> không ghi lại đĩa
  if (existing?.files && !existing.lastErrors && !claimSet) {
    const diskKeys = Object.keys(disk);
    const oldKeys = Object.keys(existing.files);
    if (diskKeys.length === oldKeys.length) {
      let dirty = false;
      for (const rel of diskKeys) {
        const old = existing.files[rel];
        const cur = disk[rel];
        if (!old || old.mtimeMs !== cur.mtimeMs || old.size !== cur.size || old.compiledMtimeMs !== cur.mtimeMs) {
          dirty = true;
          break;
        }
      }
      if (!dirty) return;
    }
  }
  try {
    const now = Date.now();
    writeOwnersState(file, project, (prev) => {
      const prevFiles = prev?.files && typeof prev.files === 'object' ? prev.files : {};
      const nextFiles = {};
      for (const [rel, cur] of Object.entries(disk)) {
        const old = prevFiles[rel];
        const claimedHere = claimSet?.has(rel);
        nextFiles[rel] = {
          mtimeMs: cur.mtimeMs,
          size: cur.size,
          compiledMtimeMs: cur.mtimeMs,
          owner: claimedHere ? claimSession : (old?.owner ?? null),
          at: claimedHere ? now : (old?.at ?? 0),
        };
      }
      return { version: 1, updatedAt: now, files: nextFiles, lastErrors: null };
    }, null);
  } catch (e) { debugSwallow('shared:mark-clean', e); }
}

// Lưu lỗi biên dịch gần nhất kèm dấu mtime/size của các file lỗi (cả khi HotPatch bắt lỗi kiểm nhanh trước khi Unity biên dịch đủ).
export function saveCompileErrorsState(dataDirFn, project, errors = []) {
  if (currentSession()) return;
  const list = Array.isArray(errors) ? errors.filter(Boolean) : [];
  if (!list.length) return;
  const file = ownersFileOf(dataDirFn, project);
  const stamps = {};
  for (const err of list) {
    const rel = extractErrorFile(err, project);
    if (!rel || stamps[rel]) continue;
    try {
      const st = fs.statSync(path.join(project, rel));
      stamps[rel] = { mtimeMs: Math.floor(st.mtimeMs), size: st.size };
    } catch (e) { debugSwallow('shared:stat-err-file', e); }
  }
  try {
    const next = updateJson(file, (prev) => {
      const base = prev && typeof prev === 'object' ? prev : { version: 1, updatedAt: Date.now(), files: {} };
      base.lastErrors = { at: Date.now(), errors: list.slice(0, 30), stamps };
      base.updatedAt = Date.now();
      return base;
    }, { version: 1, updatedAt: Date.now(), files: {} }, { compact: true });
    updateOwnersCache(file, next);
  } catch (e) { debugSwallow('shared:save-compile-errors', e); }
}

// Lỗi biên dịch đang còn hiệu lực của project (từ Unity status hoặc từ lần kiểm nhanh gần nhất nếu các file lỗi chưa đổi trên đĩa).
export function activeCompileErrors(dataDirFn, project, unityStatus = null) {
  if (currentSession()) return [];
  if (unityStatus?.hasCompileErrors && Array.isArray(unityStatus.compileErrors) && unityStatus.compileErrors.length) {
    return unityStatus.compileErrors;
  }
  const prev = readOwnersCached(ownersFileOf(dataDirFn, project));
  const le = prev?.lastErrors;
  if (!le?.errors?.length) return [];
  const stamps = le.stamps || {};
  const rels = Object.keys(stamps);
  if (!rels.length) return [];
  for (const rel of rels) {
    try {
      const st = fs.statSync(path.join(project, rel));
      if (Math.floor(st.mtimeMs) !== stamps[rel].mtimeMs || st.size !== stamps[rel].size) return [];
    } catch {
      return [];
    }
  }
  return le.errors;
}

export function extractErrorFile(errLine, project = null) {
  if (typeof errLine !== 'string') return null;
  const normLine = errLine.trim().replace(/\\/g, '/');
  if (project) {
    const projNorm = path.resolve(project).replace(/\\/g, '/').replace(/\/+$/, '') + '/';
    const idx = process.platform === 'win32'
      ? normLine.toLowerCase().indexOf(projNorm.toLowerCase())
      : normLine.indexOf(projNorm);
    if (idx >= 0) {
      const afterProj = normLine.slice(idx + projNorm.length);
      const pm = /^((?:Assets|Packages)\/[^:(\r\n]+?\.cs)\s*(?:\(|:)/i.exec(afterProj);
      if (pm) return pm[1];
    }
  }
  const m = /(?:^|\s|["'(]|(?:[A-Za-z]:)?[^:\r\n]*\/)((?:Assets|Packages)\/[^:(\r\n]+?\.cs)\s*(?:\(|:)/i.exec(normLine);
  return m ? m[1] : null;
}

function isLiveForeignOwner(owner, currentSession, explicitNow) {
  if (!owner || owner === currentSession) return false;
  const m = /^ppid-(\d+)$/.exec(owner);
  if (!m) return true;
  if (explicitNow) return true;
  const pid = Number(m[1]);
  return Number.isInteger(pid) && pid > 0 && pidAlive(pid);
}

export function classifyCompileErrors(dataDirFn, project, errors = [], session = sharedSessionId()) {
  const list = Array.isArray(errors) ? errors.filter(Boolean) : [];
  if (!list.length || currentSession()) {
    return { anyForeign: false, allForeign: false, foreignItems: [], ownErrors: list, annotatedErrors: list, summaryNote: null };
  }
  const state = readOwnersCached(ownersFileOf(dataDirFn, project));
  const filesMap = state?.files || {};
  const lowerFilesMap = process.platform === 'win32'
    ? new Map(Object.entries(filesMap).map(([k, v]) => [k.replace(/\\/g, '/').toLowerCase(), v]))
    : null;
  const explicitNow = isExplicitSession() || (typeof session === 'string' && session.length > 0 && !/^ppid-\d+$/.test(session));
  const liveForeignSessions = new Set(
    Object.values(filesMap)
      .map((x) => x?.owner)
      .filter((o) => isLiveForeignOwner(o, session, explicitNow))
  );
  const multiSessionContext = explicitNow || liveForeignSessions.size > 0;

  const foreignItems = [];
  const ownErrors = [];
  const annotatedErrors = [];
  let fileErrorCount = 0;

  for (const err of list) {
    const rel = extractErrorFile(err, project);
    if (!rel) {
      ownErrors.push(err);
      annotatedErrors.push(err);
      continue;
    }
    fileErrorCount++;
    const rec = filesMap[rel] || lowerFilesMap?.get(rel.replace(/\\/g, '/').toLowerCase());
    const owner = rec?.owner || null;
    const isForeign = owner ? isLiveForeignOwner(owner, session, explicitNow) : multiSessionContext;
    if (isForeign) {
      const tag = owner ? `session ${owner}, not from your changes` : 'another session, not from your changes';
      foreignItems.push({ file: rel, owner, error: err });
      annotatedErrors.push(`${err}  [${tag}]`);
    } else {
      ownErrors.push(err);
      annotatedErrors.push(err);
    }
  }

  const anyForeign = foreignItems.length > 0;
  const allForeign = anyForeign && fileErrorCount > 0 && ownErrors.length === 0;
  let summaryNote = null;
  if (anyForeign) {
    const uniqueFiles = [...new Map(foreignItems.map((x) => [x.file, x])).values()];
    const fileDesc = uniqueFiles
      .slice(0, 3)
      .map((x) => `${x.file}${x.owner ? ` (session ${x.owner})` : ''}`)
      .join(', ');
    const firstMsg = foreignItems[0].error.replace(/\s+/g, ' ').slice(0, 160);
    summaryNote = `Compile error in ${fileDesc} — not from your changes (${firstMsg})`;
  }
  return {
    anyForeign,
    allForeign,
    foreignItems,
    ownErrors,
    annotatedErrors,
    summaryNote,
  };
}

export function formatQueueReport({ project, holder, queue, unityBusy, foreignCompile }) {
  const lines = [];
  if (holder && !holder.stale) {
    lines.push(`Holder: ${formatHolderDesc(holder)}`);
  } else if (holder && holder.stale) {
    lines.push(`Holder: STALE ${formatHolderDesc(holder)} (${!holder.alive ? 'process exited' : 'heartbeat timed out'} — run 'release --stale' or next command auto-reclaims)`);
  } else {
    lines.push('Holder: none (Editor turn is free)');
  }
  const liveQ = (queue || []).filter((q) => !q.stale);
  const staleQ = (queue || []).filter((q) => q.stale);
  if (liveQ.length) {
    lines.push(`Queue (${liveQ.length} waiting):`);
    liveQ.forEach((q, idx) => {
      const wSec = ((q.waitMs || 0) / 1000).toFixed(1);
      lines.push(`  ${idx + 1}. ${q.session} (PID ${q.pid}, ${q.cmd}${q.detail ? ' · ' + q.detail : ''}, waiting ${wSec}s)`);
    });
  } else {
    lines.push('Queue: empty');
  }
  if (staleQ.length) {
    lines.push(`Stale tickets: ${staleQ.length} (run 'release --stale' to clean)`);
  }
  if (unityBusy) {
    lines.push(`Unity Editor (${project}): ${unityBusy.summary}`);
  }
  if (foreignCompile?.summaryNote) {
    lines.push(`Note: ${foreignCompile.summaryNote}`);
  }
  return lines;
}
