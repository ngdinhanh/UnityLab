// orphan-workers.mjs — tìm và dừng an toàn các tiến trình AssetImportWorker mồ côi của một project Unity,
// đồng thời hỗ trợ thử lại xóa / đổi tên thư mục do UnityLab quản lý mà không nuốt lỗi im lặng.
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { execFileSync, spawnSync } from 'node:child_process';
import { stopRefWatchers } from './refcheck.mjs';
import { debugSwallow } from './debug-log.mjs';

const HOTPATCH_DLL = path.resolve(path.dirname(fileURLToPath(import.meta.url)), 'hotpatch', 'bin', 'HotPatch.dll');
let cachedDotnetExe = undefined;

function findDotnetForWinProc() {
  if (cachedDotnetExe !== undefined) return cachedDotnetExe;
  if (process.platform !== 'win32' || process.env.UNITYLAB_NO_WINPROC === '1' || !fs.existsSync(HOTPATCH_DLL)) {
    return (cachedDotnetExe = null);
  }
  const pathVar = Object.entries(process.env).find(([k]) => k.toUpperCase() === 'PATH')?.[1] || '';
  for (const dir of pathVar.split(';').filter(Boolean)) {
    const f = path.join(dir.replace(/^"|"$/g, ''), 'dotnet.exe');
    try { if (fs.statSync(f).isFile()) return (cachedDotnetExe = f); } catch (e) { debugSwallow('orphan-workers:stat-dotnet', e); }
  }
  return (cachedDotnetExe = null);
}

function tryWinProcQuery(subArgs, timeoutMs = 8000) {
  const dotnet = findDotnetForWinProc();
  if (!dotnet || !fs.existsSync(HOTPATCH_DLL)) return null;
  const r = spawnSync(dotnet, [HOTPATCH_DLL, ...subArgs], {
    encoding: 'utf8',
    windowsHide: true,
    timeout: timeoutMs,
    stdio: ['ignore', 'pipe', 'ignore'],
  });
  if (r.error || r.status !== 0) return null;
  return r.stdout || '';
}

const SLEEP_BUF = new Int32Array(new SharedArrayBuffer(4));

// Ngủ đồng bộ ngắn (không tốn vòng quay CPU) để chờ nhân Windows nhả handle sau khi tiến trình thoát
export function syncSleep(ms) {
  if (ms > 0) Atomics.wait(SLEEP_BUF, 0, 0, Math.round(ms));
}

export function pidAlive(pid) {
  const n = Number(pid);
  if (!Number.isInteger(n) || n <= 0) return false;
  try {
    process.kill(n, 0);
    return true;
  } catch (e) {
    return e?.code === 'EPERM';
  }
}

export function waitPidsExitSync(pids, maxMs = 1200, stepMs = 40) {
  const list = [...new Set((pids || []).map(Number).filter((n) => Number.isInteger(n) && n > 0))];
  if (!list.length) return [];
  const deadline = Date.now() + maxMs;
  while (Date.now() < deadline) {
    if (!list.some((id) => pidAlive(id))) return [];
    syncSleep(stepMs);
  }
  return list.filter((id) => pidAlive(id));
}

// Tách dòng lệnh Windows thành mảng token đã bỏ dấu nháy bao quanh (hỗ trợ cả `-flag "val"` lẫn `"-flag" "val"`)
export function parseCmdArgs(cmd) {
  if (!cmd || typeof cmd !== 'string') return [];
  const args = [];
  let cur = '';
  let inQuote = false;
  let hasChar = false;
  for (let i = 0; i < cmd.length; i++) {
    const ch = cmd[i];
    if (ch === '"') {
      inQuote = !inQuote;
      hasChar = true;
      continue;
    }
    if (!inQuote && (ch === ' ' || ch === '\t' || ch === '\r' || ch === '\n')) {
      if (hasChar) {
        args.push(cur);
        cur = '';
        hasChar = false;
      }
      continue;
    }
    cur += ch;
    hasChar = true;
  }
  if (hasChar) args.push(cur);
  return args;
}

// Kiểm tra tiến trình có đúng là thực thi Unity Editor / Worker (loại trừ Unity Hub `resources\unity.exe serve` và tiến trình khác)
export function isUnityEditorBinary(proc) {
  if (!proc || typeof proc !== 'object') return false;
  const name = String(proc.name ?? proc.Name ?? '').trim();
  const cmd = String(proc.cmd ?? proc.CommandLine ?? '');
  const args = parseCmdArgs(cmd);
  const exe = String(proc.exe ?? proc.ExecutablePath ?? args[0] ?? '').trim();
  if (name && !/^unity(\.exe)?$/i.test(name)) return false;
  if (exe) {
    const base = path.win32.basename(exe);
    if (!/^unity(\.exe)?$/i.test(base)) return false;
    if (/[\\/]Unity Hub[\\/]resources[\\/]unity\.exe$/i.test(exe)) return false;
  } else if (!/^unity(\.exe)?$/i.test(name)) {
    return false;
  }
  if (args[0] && /[\\/]Unity Hub[\\/]resources[\\/]unity\.exe$/i.test(args[0])) return false;
  return true;
}

// Trả về tên worker `AssetImportWorker<N>` nếu đúng là worker import của Unity, ngược lại trả null
export function extractWorkerName(proc) {
  if (!isUnityEditorBinary(proc)) return null;
  const args = parseCmdArgs(proc.cmd ?? proc.CommandLine ?? '');
  for (let i = 0; i < args.length; i++) {
    if (/^-name$/i.test(args[i]) && /^AssetImportWorker\d+$/i.test(args[i + 1] || '')) {
      return args[i + 1];
    }
    const eq = /^-name=(AssetImportWorker\d+)$/i.exec(args[i]);
    if (eq) return eq[1];
  }
  return null;
}

export function isAssetImportWorker(proc) {
  return Boolean(extractWorkerName(proc));
}

export function isBatchModeUnity(proc) {
  if (!isUnityEditorBinary(proc)) return false;
  const args = parseCmdArgs(proc.cmd ?? proc.CommandLine ?? '');
  return args.some((a) => /^-batchmode$/i.test(a));
}

export function extractProjectPath(cmdOrProc) {
  const cmd = typeof cmdOrProc === 'string' ? cmdOrProc : String(cmdOrProc?.cmd ?? cmdOrProc?.CommandLine ?? '');
  const args = parseCmdArgs(cmd);
  for (let i = 0; i < args.length; i++) {
    if (/^-projectpath$/i.test(args[i])) {
      return args[i + 1] !== undefined ? args[i + 1] : null;
    }
    const eq = /^-projectpath=(.+)$/i.exec(args[i]);
    if (eq) return eq[1];
  }
  return null;
}

export function cleanWinPath(p) {
  if (!p || typeof p !== 'string') return '';
  const trimmed = p.trim().replace(/^"+|"+$/g, '').trim();
  if (!trimmed) return '';
  const resolved = path.win32.resolve(trimmed.replace(/\//g, '\\'));
  const root = path.win32.parse(resolved).root;
  return resolved.length > root.length ? resolved.replace(/\\+$/, '') : resolved;
}

export function normalizeWinPath(p) {
  const c = cleanWinPath(p);
  return c ? c.toLowerCase() : '';
}

export function defaultRealPath(p) {
  const c = cleanWinPath(p);
  if (!c) return null;
  try {
    return fs.realpathSync.native(c);
  } catch {
    return null;
  }
}

export function canonicalPathKeys(p, resolveRealPath = defaultRealPath) {
  const keys = new Set();
  const c = cleanWinPath(p);
  if (!c) return keys;
  keys.add(c.toLowerCase());
  if (typeof resolveRealPath === 'function') {
    try {
      const r = resolveRealPath(c);
      const rc = cleanWinPath(r);
      if (rc) keys.add(rc.toLowerCase());
    } catch (e) { debugSwallow('orphan-workers:realpath-key', e); }
  }
  return keys;
}

// Đổi mốc thời gian tạo tiến trình (số ms, Date, `/Date(...)/`, chuỗi DMTF của WMI, ISO) sang epoch ms
export function parseCreationMs(val) {
  if (val === null || val === undefined || val === '') return null;
  if (typeof val === 'number') return Number.isFinite(val) && val > 0 ? val : null;
  if (val instanceof Date) {
    const t = val.getTime();
    return Number.isFinite(t) ? t : null;
  }
  const s = String(val).trim();
  if (!s || s === '0') return null;
  if (/^\d+$/.test(s)) {
    const n = Number(s);
    return Number.isFinite(n) && n > 0 ? n : null;
  }
  const mJson = /\/Date\((-?\d+)\)\//.exec(s);
  if (mJson) return Number(mJson[1]);
  const mDmtf = /^(\d{4})(\d{2})(\d{2})(\d{2})(\d{2})(\d{2})\.(\d{3})\d*([+-]\d{3})$/.exec(s);
  if (mDmtf) {
    const [, yr, mo, dy, hr, mi, sc, ms, off] = mDmtf;
    const utc = Date.UTC(Number(yr), Number(mo) - 1, Number(dy), Number(hr), Number(mi), Number(sc), Number(ms));
    return utc - Number(off) * 60 * 1000;
  }
  const parsed = Date.parse(s);
  return Number.isNaN(parsed) ? null : parsed;
}

function normalizeProcessRecord(p) {
  const pid = Number(p?.pid ?? p?.ProcessId ?? 0);
  const ppid = Number(p?.ppid ?? p?.parentPid ?? p?.ParentProcessId ?? 0);
  const createdMs = parseCreationMs(p?.createdMs ?? p?.creationDate ?? p?.CreationDate);
  const cmd = String(p?.cmd ?? p?.CommandLine ?? '');
  const name = String(p?.name ?? p?.Name ?? '');
  const exe = String(p?.exe ?? p?.ExecutablePath ?? '');
  return { pid, ppid, createdMs, cmd, name, exe };
}

// Hàm thuần chọn danh sách AssetImportWorker được phép dừng của MỘT project theo đúng 3 luật an toàn:
// 1) Là Unity.exe và có `-name AssetImportWorker<N>`.
// 2) `-projectPath` sau chuẩn hóa (bỏ nháy, `/` vs `\`, hoa/thường, realpath qua junction) khớp project hoặc thư mục thật.
// 3) Cha là chính Editor chạy ẩn vừa tắt, HOẶC cha đã chết, HOẶC PID cha bị dùng lại (không phải Unity.exe hoặc tạo sau worker).
// Tuyệt đối không chọn Editor có giao diện và không chọn worker của một Editor còn sống mà lệnh không chủ động tắt.
export function selectImportWorkersToStop(processes, {
  project,
  realPath = null,
  stoppedEditorPids = [],
  isPidAlive = null,
  resolveRealPath = defaultRealPath,
  unityOnlySnapshot = false,
} = {}) {
  const targetKeys = new Set([
    ...canonicalPathKeys(project, resolveRealPath),
    ...canonicalPathKeys(realPath, resolveRealPath),
  ]);
  if (targetKeys.size === 0 || !Array.isArray(processes) || processes.length === 0) return [];

  const stoppedSet = new Set((stoppedEditorPids || []).map(Number).filter((n) => Number.isInteger(n) && n > 0));
  const list = processes.map(normalizeProcessRecord).filter((p) => Number.isInteger(p.pid) && p.pid > 0);
  const byPid = new Map();
  for (const p of list) byPid.set(p.pid, p);

  const hasCustomAlive = typeof isPidAlive === 'function';
  const selected = [];

  for (const w of list) {
    const workerName = extractWorkerName(w);
    if (!workerName) continue;

    const rawProj = extractProjectPath(w);
    if (!rawProj) continue;
    const wKeys = canonicalPathKeys(rawProj, resolveRealPath);
    let matchesProject = false;
    for (const k of wKeys) {
      if (targetKeys.has(k)) {
        matchesProject = true;
        break;
      }
    }
    if (!matchesProject) continue;

    const ppid = w.ppid;
    const parent = ppid > 0 ? (byPid.get(ppid) || null) : null;
    const parentAlive = ppid > 0 && (hasCustomAlive ? Boolean(isPidAlive(ppid)) : Boolean(parent));

    let reason = null;
    if (!parentAlive) {
      reason = 'parent-dead';
    } else if (!parent) {
      // Tiến trình mang ppid còn sống nhưng không nằm trong danh sách Unity.exe (hoặc danh sách tiến trình đã biết) -> PID cha đã bị dùng lại
      if (unityOnlySnapshot || hasCustomAlive) reason = 'parent-pid-reused';
    } else if (!isUnityEditorBinary(parent)) {
      reason = 'parent-pid-reused';
    } else if (parent.createdMs !== null && w.createdMs !== null && parent.createdMs > w.createdMs) {
      reason = 'parent-pid-reused';
    } else {
      // Cha là Unity.exe được tạo trước/cùng worker và vẫn còn sống:
      // Tuyệt đối không bao giờ đụng tới Editor có giao diện (không có -batchmode)
      if (!isBatchModeUnity(parent)) continue;
      if (isAssetImportWorker(parent)) continue;
      if (stoppedSet.has(ppid)) {
        reason = 'parent-stopped';
      }
    }

    if (reason) {
      selected.push({
        pid: w.pid,
        ppid: w.ppid,
        createdMs: w.createdMs,
        workerName,
        project: cleanWinPath(rawProj),
        cmd: w.cmd,
        reason,
      });
    }
  }

  return selected;
}

let processQueryCount = 0;
export function getProcessQueryCount() {
  return processQueryCount;
}

// Hỏi một lần danh sách mọi tiến trình `Unity.exe` trên máy (dùng chung cho cả dò Editor lẫn tìm AssetImportWorker)
export function queryUnityProcesses() {
  processQueryCount++;
  let out = tryWinProcQuery(['query-unity'], 8000);
  if (out === null) {
    const ps = `Get-CimInstance Win32_Process -Filter "Name='Unity.exe'" | ForEach-Object { ` +
      `$ms = if ($_.CreationDate) { ([DateTimeOffset]$_.CreationDate).ToUnixTimeMilliseconds() } else { 0 }; ` +
      `"$($_.ProcessId)\`t$($_.ParentProcessId)\`t$ms\`t$($_.ExecutablePath)\`t$($_.Name)\`t$($_.CommandLine)" }`;
    try {
      out = execFileSync('powershell', ['-NoProfile', '-Command', ps], {
        encoding: 'utf8',
        stdio: ['ignore', 'pipe', 'ignore'],
        windowsHide: true,
        timeout: 15000,
      });
    } catch {
      return null; // fail-closed: lỗi hỏi WMI/CIM không được coi là "0 Unity đang chạy"
    }
  }
  return out.split(/\r?\n/).filter(Boolean).map((line) => {
    const [pidStr, ppidStr, msStr, exe, name, ...cmdParts] = line.split('\t');
    return {
      pid: Number(pidStr),
      ppid: Number(ppidStr),
      createdMs: Number(msStr) > 0 ? Number(msStr) : null,
      exe: exe || '',
      name: name || 'Unity.exe',
      cmd: cmdParts.join('\t'),
    };
  }).filter((p) => Number.isInteger(p.pid) && p.pid > 0);
}

// ---------- B2: nhận diện tiến trình trước khi dừng ----------
// Sổ (processes.json, hotpatch.json...) chỉ có PID; sau khi khởi động lại máy, PID đó có thể là trình duyệt / IDE của người dùng.
// Mọi chỗ dừng tiến trình theo PID trong sổ đi qua killVerified: một lần hỏi CIM cho cả danh sách, chỉ dừng khi tên exe đúng, thời điểm tạo
// khớp bản ghi (nếu có) và dòng lệnh nhắc đúng project / thư mục dữ liệu.
let processByPidQueryHook = null;
export function setProcessQueryHook(fn) { processByPidQueryHook = fn; } // test thay bảng tiến trình giả
export function queryProcessesByPid(pids) {
  const ids = [...new Set((pids || []).map(Number).filter((n) => Number.isInteger(n) && n > 0))];
  if (!ids.length) return [];
  if (processByPidQueryHook) return processByPidQueryHook(ids);
  processQueryCount++;
  let out = tryWinProcQuery(['query-pids', ...ids.map(String)], 8000);
  if (out === null) {
    const filter = ids.map((id) => 'ProcessId=' + id).join(' OR ');
    const ps = `Get-CimInstance Win32_Process -Filter "${filter}" | ForEach-Object { ` +
      `$ms = if ($_.CreationDate) { ([DateTimeOffset]$_.CreationDate).ToUnixTimeMilliseconds() } else { 0 }; ` +
      `"$($_.ProcessId)\`t$($_.ParentProcessId)\`t$ms\`t$($_.ExecutablePath)\`t$($_.Name)\`t$($_.CommandLine)" }`;
    try {
      out = execFileSync('powershell', ['-NoProfile', '-Command', ps], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'], windowsHide: true, timeout: 20000 });
    } catch { return null; } // không hỏi được: null (người gọi KHÔNG dừng gì)
  }
  return out.split(/\r?\n/).filter(Boolean).map((line) => {
    const [pidStr, ppidStr, msStr, exe, name, ...cmdParts] = line.split('\t');
    return { pid: Number(pidStr), ppid: Number(ppidStr), createdMs: Number(msStr) > 0 ? Number(msStr) : null, exe: exe || '', name: name || '', cmd: cmdParts.join('\t') };
  }).filter((p) => Number.isInteger(p.pid) && p.pid > 0);
}

// thông tin nhận diện lưu cùng bản ghi tiến trình: { startTimeMs, exe } (rỗng khi không hỏi được)
export function processIdentity(pid) {
  const p = (queryProcessesByPid([pid]) || [])[0];
  return p ? { startTimeMs: p.createdMs || undefined, exe: p.exe || undefined } : {};
}

const lowSlash = (s) => String(s || '').replace(/\\/g, '/').toLowerCase();
// expect: { name: 'Unity.exe' | 'dotnet.exe', project?: <thư mục project mà dòng lệnh Unity phải mở>, cmdIncludes?: [chuỗi phải có trong dòng lệnh] }
export function verifyProcessRecord(rec, expect, procs) {
  const p = (procs || []).find((x) => x.pid === Number(rec?.pid));
  if (!p) return { ok: false, reason: 'not running' };
  const name = lowSlash(path.basename(p.exe || p.name));
  if (expect?.name && name !== lowSlash(expect.name)) return { ok: false, reason: `PID ${p.pid} is now ${p.name || name}, not ${expect.name}` };
  if (rec?.startTimeMs && p.createdMs && Math.abs(Number(rec.startTimeMs) - p.createdMs) > 3000) return { ok: false, reason: `PID ${p.pid} was reused by a newer process` };
  if (rec?.exe && p.exe && lowSlash(rec.exe) !== lowSlash(p.exe)) return { ok: false, reason: `PID ${p.pid} runs a different executable` };
  if (expect?.project) {
    const raw = extractProjectPath(p);
    const want = new Set(canonicalPathKeys(expect.project));
    if (!raw || ![...canonicalPathKeys(raw)].some((k) => want.has(k))) return { ok: false, reason: `PID ${p.pid} is not the Editor of ${expect.project}` };
  }
  for (const s of expect?.cmdIncludes || []) {
    if (!lowSlash(p.cmd).includes(lowSlash(s))) return { ok: false, reason: `PID ${p.pid} command line does not match` };
  }
  return { ok: true, proc: p };
}

// dừng (cả cây) các PID đã xác minh; trả { killed, skipped: [{ pid, reason }] }. Không hỏi được bảng tiến trình thì không dừng gì.
export function killVerified(recs, expect, { tree = true } = {}) {
  const list = (Array.isArray(recs) ? recs : [recs]).filter((r) => r?.pid);
  const procs = queryProcessesByPid(list.map((r) => r.pid));
  if (procs === null) return { killed: [], skipped: list.map((r) => ({ pid: r.pid, reason: 'could not read the process table' })) };
  const killed = [];
  const skipped = [];
  for (const r of list) {
    const v = verifyProcessRecord(r, typeof expect === 'function' ? expect(r) : expect, procs);
    if (!v.ok) { skipped.push({ pid: r.pid, reason: v.reason }); continue; }
    if (tree) killPidsTreeSync([r.pid]);
    else { try { process.kill(r.pid); } catch (e) { debugSwallow('orphan-workers:kill-pid', e); } }
    killed.push(r.pid);
  }
  return { killed, skipped };
}

// daemon HotPatch ghi ở <dataDir>/hotpatch.json: dòng lệnh là "dotnet <HotPatch>.dll serve --project <p> --data <dataDir>"
export function hotPatchExpect(dataDir) {
  return { name: 'dotnet.exe', cmdIncludes: [' serve', dataDir] };
}

// Lọc các tiến trình Editor chính (không phải AssetImportWorker) đang mở đúng project từ snapshot có sẵn (hoặc hỏi mới nếu chưa có)
export function editorsForProject(project, { realPath = null, snapshot = null, resolveRealPath = defaultRealPath, allowNull = false } = {}) {
  const targetKeys = new Set([
    ...canonicalPathKeys(project, resolveRealPath),
    ...canonicalPathKeys(realPath, resolveRealPath),
  ]);
  if (targetKeys.size === 0) return [];
  const list = Array.isArray(snapshot) ? snapshot : queryUnityProcesses();
  if (list === null) return allowNull ? null : [];
  return list.filter((p) => {
    if (!isUnityEditorBinary(p) || isAssetImportWorker(p)) return false;
    const rawProj = extractProjectPath(p);
    if (!rawProj) return false;
    for (const k of canonicalPathKeys(rawProj, resolveRealPath)) {
      if (targetKeys.has(k)) return true;
    }
    return false;
  });
}

// Liệt kê mọi AssetImportWorker mồ côi có `-projectPath` nằm dưới các thư mục gốc do UnityLab quản lý (spares, workers, labs)
export function findOrphanWorkersUnderRoots(roots, {
  snapshot = null,
  isPidAlive = pidAlive,
  resolveRealPath = defaultRealPath,
} = {}) {
  const rootPrefixes = [];
  for (const r of roots || []) {
    for (const k of canonicalPathKeys(r, resolveRealPath)) {
      rootPrefixes.push(k);
    }
  }
  if (!rootPrefixes.length) return [];
  const list = Array.isArray(snapshot) ? snapshot : queryUnityProcesses();
  if (list === null) return [];
  const underManaged = (pKey) => rootPrefixes.some((rk) => pKey === rk || pKey.startsWith(rk.endsWith('\\') ? rk : rk + '\\'));

  const results = [];
  const seen = new Set();
  for (const p of list) {
    if (!isAssetImportWorker(p)) continue;
    const rawProj = extractProjectPath(p);
    if (!rawProj) continue;
    const pKeys = canonicalPathKeys(rawProj, resolveRealPath);
    if (![...pKeys].some(underManaged)) continue;
    const matches = selectImportWorkersToStop(list, {
      project: rawProj,
      isPidAlive,
      resolveRealPath,
      unityOnlySnapshot: true,
    });
    for (const m of matches) {
      if (m.pid === p.pid && !seen.has(m.pid)) {
        seen.add(m.pid);
        results.push(m);
      }
    }
  }
  return results;
}

function killPidTreeSync(pid) {
  killPidsTreeSync([pid]);
}

function killPidsTreeSync(pids) {
  const alive = [...new Set((pids || []).map(Number).filter((id) => pidAlive(id)))];
  if (!alive.length) return;
  try {
    const args = ['/F', '/T'];
    for (const id of alive) args.push('/PID', String(id));
    execFileSync('taskkill', args, { stdio: 'ignore', windowsHide: true, timeout: 10000 });
  } catch {
    for (const id of alive) {
      if (pidAlive(id)) {
        try { process.kill(id); } catch (e) { debugSwallow('orphan-workers:kill-fallback', e); }
      }
    }
  }
}

// Hàm dùng chung duy nhất để tìm và dừng các AssetImportWorker của MỘT project
export function stopProjectImportWorkers(project, {
  realPath = null,
  stoppedEditorPids = [],
  snapshot = null,
  waitMs = 1500,
} = {}) {
  const snap = Array.isArray(snapshot) ? snapshot : queryUnityProcesses();
  if (snap === null) {
    return { stopped: [], stillAlive: [], workers: [], queryFailed: true };
  }
  const toStop = selectImportWorkersToStop(snap, {
    project,
    realPath,
    stoppedEditorPids,
    isPidAlive: pidAlive,
    unityOnlySnapshot: true,
  });
  if (!toStop.length) {
    return { stopped: [], stillAlive: [], workers: [] };
  }
  const pids = toStop.map((w) => w.pid);
  killPidsTreeSync(pids);
  const stillAlive = waitMs > 0 ? waitPidsExitSync(pids, waitMs, 40) : pids.filter(pidAlive);
  return {
    stopped: pids.filter((id) => !stillAlive.includes(id)),
    stillAlive,
    workers: toStop,
  };
}

// Dừng daemon HotPatch của project (đọc từ hotpatch.json trước khi xóa file để không mất dấu PID giữ khóa hotpatch.lock)
export function stopProjectHotPatchSync(dir, maxWaitMs = 1000) {
  if (!dir) return [];
  const dataDir = path.join(dir, 'Library', 'UnityLab');
  const hpFile = path.join(dataDir, 'hotpatch.json');
  let hp = null;
  try { hp = JSON.parse(fs.readFileSync(hpFile, 'utf8')); } catch { hp = null; }
  if (!hp?.pid || !pidAlive(hp.pid)) return [];
  // B2: chỉ dừng khi PID đúng là daemon HotPatch của thư mục này
  if (!killVerified([hp], hotPatchExpect(dataDir), { tree: false }).killed.length) return [];
  let left = waitPidsExitSync([hp.pid], maxWaitMs, 40);
  if (left.length) {
    killPidTreeSync(hp.pid);
    left = waitPidsExitSync([hp.pid], 400, 40);
  }
  if (!left.length) {
    // Wait briefly until Windows kernel/AV releases the exclusive handle on hotpatch.lock so immediate rmSync never hits EPERM.
    const lockFile = path.join(dataDir, 'hotpatch.lock');
    const deadline = Date.now() + Math.max(250, Math.min(maxWaitMs, 1500));
    while (Date.now() < deadline && fs.existsSync(lockFile)) {
      try {
        fs.unlinkSync(lockFile);
        break;
      } catch (e) {
        if (e?.code === 'ENOENT') break;
        syncSleep(25);
      }
    }
  }
  return left;
}

// Chỉ gọi khi xóa / đổi tên vẫn thất bại sau các lần thử: tìm các tiến trình còn nhắc tới đường dẫn thư mục để báo rõ PID giữ khóa
// (đồng thời dọn nốt daemon HotPatch.dll mồ côi nếu hotpatch.json đã bị xóa từ lượt trước)
export function findProcessesReferencingDir(dir, { realPath = null, stopOrphanHotPatch = false } = {}) {
  const targetKeys = [...new Set([
    ...canonicalPathKeys(dir),
    ...canonicalPathKeys(realPath),
  ])];
  if (!targetKeys.length) return [];
  processQueryCount++;

  const ps = `Get-CimInstance Win32_Process | Where-Object { $_.CommandLine } | ForEach-Object { ` +
    `"$($_.ProcessId)\`t$($_.ParentProcessId)\`t$($_.Name)\`t$($_.CommandLine)" }`;
  let out = '';
  try {
    out = execFileSync('powershell', ['-NoProfile', '-Command', ps], {
      encoding: 'utf8',
      stdio: ['ignore', 'pipe', 'ignore'],
      windowsHide: true,
      timeout: 15000,
    });
  } catch {
    return null; // fail-closed: lỗi hỏi WMI/CIM không được coi là "0 Unity đang chạy"
  }

  const matches = [];
  for (const line of out.split(/\r?\n/)) {
    if (!line) continue;
    const [pidStr, ppidStr, name, ...cmdParts] = line.split('\t');
    const pid = Number(pidStr);
    if (!Number.isInteger(pid) || pid <= 0 || pid === process.pid) continue;
    const cmd = cmdParts.join('\t');
    const cmdNorm = cmd.replace(/\//g, '\\').toLowerCase();
    const hit = targetKeys.some((k) => {
      const idx = cmdNorm.indexOf(k);
      if (idx < 0) return false;
      const after = cmdNorm[idx + k.length];
      return !after || after === '\\' || after === '"' || after === '\'' || /\s/.test(after);
    });
    if (!hit) continue;
    matches.push({ pid, ppid: Number(ppidStr) || 0, name: name || 'unknown', cmd });
  }

  if (stopOrphanHotPatch && matches.length) {
    const hpDaemons = matches.filter((m) => /^dotnet(\.exe)?$/i.test(m.name) && /HotPatch\.dll/i.test(m.cmd));
    for (const d of hpDaemons) killPidTreeSync(d.pid);
    if (hpDaemons.length) {
      waitPidsExitSync(hpDaemons.map((d) => d.pid), 600, 40);
      return matches.filter((m) => pidAlive(m.pid));
    }
  }
  return matches.filter((m) => pidAlive(m.pid));
}

export function formatHoldingPids(holding) {
  if (!holding || !holding.length) return 'unknown process (kernel handle still closing)';
  return holding.map((h) => `PID ${h.pid} (${h.name})`).join(', ');
}

// Xóa thư mục project do UnityLab quản lý (open-*, staging, worker sau khi đã gỡ junction Assets/Packages/ProjectSettings):
// dừng HotPatch + refcheck + AssetImportWorker, thử lại rmSync cho tới khi nhả khóa; nếu vẫn không xóa được thì trả lỗi rõ kèm PID đang giữ.
// B1: thư mục spare mở sẵn mà new đã giao cho một project (junction) mang file đánh dấu này. Thư mục đã giao KHÔNG BAO GIỜ bị tự xóa (sổ
// open-spares.json mất, thư mục game bị đổi tên trước down...): removeManagedDirSync từ chối, lab ps báo để người dùng tự xử lý.
export const OWNER_FILE = '.unitylab-owner.json';
export function readOwnerMark(dir) {
  try { return JSON.parse(fs.readFileSync(path.join(dir, OWNER_FILE), 'utf8')); } catch { return null; }
}
export function writeOwnerMark(dir, mark) {
  try { fs.writeFileSync(path.join(dir, OWNER_FILE), JSON.stringify({ ...mark, at: new Date().toISOString() }, null, 2) + '\n'); return true; } catch { return false; }
}
export const isClaimedDir = (dir) => readOwnerMark(dir)?.state === 'claimed';

// B1: thư mục spare đã giao cho project mà project đó không còn trỏ tới (đổi tên / xóa junction / sổ mất): để lab ps báo, người dùng tự xử lý
export function strandedClaimedSpares(sparesDir) {
  const out = [];
  let entries = [];
  try { entries = fs.readdirSync(sparesDir, { withFileTypes: true }); } catch { return out; }
  for (const e of entries) {
    if (!e.isDirectory() || !e.name.toLowerCase().startsWith('open-')) continue;
    const dir = path.join(sparesDir, e.name);
    const m = readOwnerMark(dir);
    if (m?.state !== 'claimed') continue;
    let linked = false;
    try { linked = !!m.project && fs.lstatSync(m.project).isSymbolicLink() && fs.realpathSync.native(m.project).toLowerCase() === fs.realpathSync.native(dir).toLowerCase(); } catch { linked = false; }
    if (!linked) out.push({ dir, project: m.project || null, at: m.at || null });
  }
  return out;
}

export function removeManagedDirSync(dir, {
  realPath = null,
  stoppedEditorPids = [],
  snapshot = null,
  maxRetries = 15,
  retryDelayMs = 80,
  allowClaimed = false,
} = {}) {
  const target = cleanWinPath(dir);
  if (!target || !fs.existsSync(target)) {
    return { ok: true, dir: target, stoppedWorkers: [], holdingPids: [], holding: [] };
  }
  if (!allowClaimed && isClaimedDir(target)) {
    const m = readOwnerMark(target);
    return { ok: false, kept: true, dir: target, stoppedWorkers: [], holdingPids: [], holding: [],
      error: `kept ${target}: it was handed to the project ${m?.project || '?'} (${m?.at || '?'}); UnityLab never deletes it by itself. If that project no longer needs it, delete the folder by hand` };
  }

  stopRefWatchers(target);
  if (realPath) stopRefWatchers(realPath);
  stopProjectHotPatchSync(target);
  if (realPath && cleanWinPath(realPath) !== target) stopProjectHotPatchSync(realPath);
  if (stoppedEditorPids?.length) waitPidsExitSync(stoppedEditorPids, 1000, 40);

  const stoppedWorkers = new Set();
  const w0 = stopProjectImportWorkers(target, { realPath, stoppedEditorPids, snapshot });
  for (const id of w0.stopped) stoppedWorkers.add(id);

  let lastErr = null;
  for (let attempt = 0; attempt < maxRetries; attempt++) {
    try {
      fs.rmSync(target, { recursive: true, force: true });
      if (!fs.existsSync(target)) {
        return { ok: true, dir: target, stoppedWorkers: [...stoppedWorkers], holdingPids: [], holding: [] };
      }
    } catch (e) {
      lastErr = e;
    }

    // Nếu lần xóa đầu vướng khóa (vd. worker vừa mới kịp spawn lúc Editor cha bị taskkill, hoặc còn HotPatch mồ côi mất hotpatch.json),
    // quét lại tiến trình để dừng dứt điểm trước khi thử tiếp
    if (attempt === 2 || attempt === 7) {
      const wn = stopProjectImportWorkers(target, { realPath, stoppedEditorPids });
      for (const id of wn.stopped) stoppedWorkers.add(id);
      if (attempt === 7) {
        findProcessesReferencingDir(target, { realPath, stopOrphanHotPatch: true });
      }
    }
    syncSleep(retryDelayMs);
  }

  if (!fs.existsSync(target)) {
    return { ok: true, dir: target, stoppedWorkers: [...stoppedWorkers], holdingPids: [], holding: [] };
  }

  const holding = findProcessesReferencingDir(target, { realPath, stopOrphanHotPatch: false });
  const code = lastErr?.code ? ` (${lastErr.code})` : '';
  const error = `could not remove folder ${target}${code}: held by ${formatHoldingPids(holding)}`;
  return {
    ok: false,
    dir: target,
    stoppedWorkers: [...stoppedWorkers],
    holdingPids: Array.isArray(holding) ? holding.map((h) => h.pid) : [],
    holding: holding || [],
    error,
  };
}

// ---------- Kiểm tra ranh giới đường dẫn dòng lệnh cho HotPatch daemon và tiến trình `unitylab.mjs watch` ----------

function containsNormalizedProjectArg(normCmd, normProj) {
  let idx = 0;
  while (idx < normCmd.length) {
    const hit = normCmd.indexOf(normProj, idx);
    if (hit < 0) return false;
    const after = hit + normProj.length;
    const ch = normCmd[after];
    const ch2 = normCmd[after + 1];
    const boundaryOk = after === normCmd.length
      || ch === '"' || ch === '\'' || /\s/.test(ch)
      || (ch === '/' && (after + 1 === normCmd.length || ch2 === '"' || ch2 === '\'' || /\s/.test(ch2)));
    if (boundaryOk) return true;
    idx = hit + 1;
  }
  return false;
}

export function isVerifiedProjectHotPatchCmdLine(cmdLine, projectPath) {
  if (!cmdLine || !projectPath) return false;
  const normCmd = String(cmdLine).replace(/\\/g, '/').toLowerCase();
  const normProj = path.resolve(projectPath).replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase();
  return normCmd.includes('hotpatch.dll') && containsNormalizedProjectArg(normCmd, normProj);
}

export function isVerifiedProjectWatchCmdLine(cmdLine, projectPath) {
  if (!cmdLine || !projectPath) return false;
  const normCmd = String(cmdLine).replace(/\\/g, '/').toLowerCase();
  const normProj = path.resolve(projectPath).replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase();
  return (normCmd.includes('unitylab.mjs') || normCmd.includes('unitylab.exe')) && /(?:^|[\s"'])watch(?:$|[\s"'])/.test(normCmd) && containsNormalizedProjectArg(normCmd, normProj);
}

// Xác minh một PID trong watch.json còn sống VÀ dòng lệnh thực sự là `unitylab.mjs watch` của đúng project (tránh kẹt R3 khi PID bị node.exe khác dùng lại).
export function isLiveProjectWatchProcess(pid, projectPath) {
  const n = Number(pid);
  if (!Number.isInteger(n) || n <= 0 || !projectPath || !pidAlive(n)) return false;
  if (process.platform === 'win32') {
    try {
      const r = spawnSync('powershell.exe', [
        '-NoProfile', '-NonInteractive', '-Command',
        `(Get-CimInstance Win32_Process -Filter 'ProcessId = ${n}' | Select-Object -ExpandProperty CommandLine)`,
      ], { encoding: 'utf8', timeout: 5000, windowsHide: true });
      if (r.error || r.status !== 0) return false;
      return isVerifiedProjectWatchCmdLine(String(r.stdout || '').trim(), projectPath);
    } catch {
      return false;
    }
  }
  try {
    if (process.platform === 'linux' && fs.existsSync(`/proc/${n}/cmdline`)) {
      const raw = fs.readFileSync(`/proc/${n}/cmdline`, 'utf8').replace(/\0+/g, ' ').trim();
      return isVerifiedProjectWatchCmdLine(raw, projectPath);
    }
    const r = spawnSync('ps', ['-p', String(n), '-o', 'args='], { encoding: 'utf8', timeout: 3000 });
    if (r.error || r.status !== 0) return false;
    return isVerifiedProjectWatchCmdLine(String(r.stdout || '').trim(), projectPath);
  } catch {
    return false;
  }
}
