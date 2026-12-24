// Mở một tiến trình nền sống lâu (Unity chạy ẩn, CLI server, daemon vá nóng) NGOÀI cây tiến trình / job của lệnh đang chạy.
// Vì sao: agent như Antigravity (agy) dọn mọi tiến trình con khi một lệnh shell kết thúc. Đo 20/11 trên SampleGame: agent tự gọi `up`, Unity mở xong,
// eval trong cùng lệnh chạy được, lệnh kết thúc là Unity chết ngay (log dừng giữa chừng), lệnh sau báo "Unity is no longer running".
// spawn({ detached: true }) của Node không thoát được (vẫn cùng job, vẫn là con của shell). Windows: tạo qua WMI (Win32_Process.Create),
// tiến trình mới là con của dịch vụ WMI (~0,6 s). UNITYLAB_SPAWN_DIRECT=1: luôn spawn thường.
// Chỉ quay về spawn thường khi CHẮC tiến trình chưa được tạo (PowerShell không chạy / lỗi trước bước Create / Create trả mã lỗi). Không chắc
// (hết giờ, không đọc được kết quả sau bước Create) thì báo lỗi: spawn thêm là có thể mở hai Unity cho một project.
// Đoạn PowerShell nhúng ở đây (không phải file .ps1 riêng): gói phát hành chỉ mang file .mjs, bản che mã gộp chúng thành một file.
// Đường dẫn file spec đi qua biến môi trường (không ghép vào mã PowerShell: tên user có dấu nháy, kể cả nháy cong ‘ ’, không làm vỡ cú pháp).
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import crypto from 'node:crypto';
import { fileURLToPath } from 'node:url';
import { spawn, execFile, execFileSync, spawnSync } from 'node:child_process';
import { debugSwallow } from './debug-log.mjs';

const HOTPATCH_DLL = path.resolve(path.dirname(fileURLToPath(import.meta.url)), 'hotpatch', 'bin', 'HotPatch.dll');
let winSpawnDotnet = undefined;
function findDotnetForSpawn() {
  if (winSpawnDotnet !== undefined) return winSpawnDotnet;
  if (process.platform !== 'win32' || process.env.UNITYLAB_NO_WINPROC === '1' || !fs.existsSync(HOTPATCH_DLL)) {
    return (winSpawnDotnet = null);
  }
  const pathVar = process.env.PATH || process.env.Path || '';
  for (const dir of pathVar.split(';').filter(Boolean)) {
    const f = path.join(dir.replace(/^"|"$/g, ''), 'dotnet.exe');
    try { if (fs.statSync(f).isFile()) return (winSpawnDotnet = f); } catch (e) { debugSwallow('spawn-outside:stat-dotnet', e); }
  }
  return (winSpawnDotnet = null);
}

export function interpretFastBreakawayResult(stdout, err, status = 0) {
  const timedOut = !!(err && (err.code === 'ETIMEDOUT' || err.killed || err.signal));
  if (timedOut) {
    throw new Error('could not confirm whether Windows started the process (fast breakaway timed out); ' +
      'not starting a second copy. Check the running processes, then run the command again (UNITYLAB_SPAWN_DIRECT=1 skips WMI)');
  }
  if (err && (err.code === 'ENOENT' || err.code === 'EACCES')) return 0;
  if (err || status !== 0) return 0;
  const s = String(stdout || '').trim();
  if (!s || s === 'fallback' || s === '0') return 0;
  const pid = Number(s);
  if (Number.isInteger(pid) && pid > 0) return pid;
  throw new Error('could not confirm whether Windows started the process (unreadable fast-breakaway result); ' +
    'not starting a second copy. Check the running processes, then run the command again (UNITYLAB_SPAWN_DIRECT=1 skips WMI)');
}

// Thử CreateProcessW(CREATE_BREAKAWAY_FROM_JOB) qua WinProc (~25 ms thay vì PowerShell WMI ~600 ms).
// Trả pid > 0 nếu thành công, 0 nếu chắc chắn chưa tạo (an toàn rơi về WMI), ném lỗi nếu timeout/kết quả mập mờ.
function tryFastBreakawaySync(spec) {
  const dotnet = findDotnetForSpawn();
  if (!dotnet || !fs.existsSync(HOTPATCH_DLL)) return 0;
  const r = spawnSync(dotnet, [HOTPATCH_DLL, 'spawn-detached', spec], {
    encoding: 'utf8', windowsHide: true, timeout: 5000, stdio: ['ignore', 'pipe', 'ignore'],
  });
  return interpretFastBreakawayResult(r.stdout, r.error, r.status);
}

function tryFastBreakawayAsync(spec) {
  const dotnet = findDotnetForSpawn();
  if (!dotnet || !fs.existsSync(HOTPATCH_DLL)) return Promise.resolve(0);
  return new Promise((resolve, reject) => {
    execFile(dotnet, [HOTPATCH_DLL, 'spawn-detached', spec], { encoding: 'utf8', windowsHide: true, timeout: 5000 }, (err, stdout) => {
      try {
        resolve(interpretFastBreakawayResult(stdout, err, err ? (typeof err.code === 'number' ? err.code : 1) : 0));
      } catch (e) {
        reject(e);
      }
    });
  });
}

// Win32_Process.Create: khi có EnvironmentVariables thì tiến trình mới CHỈ có các biến đó (đo: 4 dòng `set`), nên truyền cả môi trường hiện tại
const PS = `$ErrorActionPreference = 'Stop'
$j = Get-Content -LiteralPath $env:UNITYLAB_SPAWN_SPEC -Raw -Encoding UTF8 | ConvertFrom-Json
Remove-Item -LiteralPath $env:UNITYLAB_SPAWN_SPEC -Force -ErrorAction SilentlyContinue
$vars = [System.Collections.Generic.List[string]]::new()
foreach ($p in $j.env.PSObject.Properties) { $vars.Add($p.Name + '=' + [string]$p.Value) }
$si = New-CimInstance -ClassName Win32_ProcessStartup -ClientOnly -Property @{ ShowWindow = [uint16]0; EnvironmentVariables = $vars.ToArray() }
$a = @{ CommandLine = [string]$j.commandLine; ProcessStartupInformation = $si }
if ($j.cwd) { $a.CurrentDirectory = [string]$j.cwd }
Write-Output 'creating'
try { $r = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments $a } catch {
  # Only errors guaranteed before Create runs (access denied, RPC down, provider/class error) allow fallback spawn; other errors are uncertain
  $hr = 0; try { $hr = [uint32]($_.Exception.HResult -band 0xFFFFFFFF) } catch { }
  $msg = ([string]$_.Exception.Message) -replace '\\s+', ' '
  if (@(0x80070005, 0x800706BA, 0x80041013, 0x80041010, 0x80041003) -contains $hr -or $msg -match 'Access is denied|RPC server is unavailable|Invalid class|Provider load failure') { Write-Output ('wmi-failed ' + $msg) }
  else { Write-Output ('wmi-uncertain ' + $msg) }
  exit 0
}
if ($r.ReturnValue -eq 0) { Write-Output $r.ProcessId } else { Write-Output ('error ' + $r.ReturnValue) }`;

const SPEC_PREFIX = 'unitylab-spawn-';
const SPEC_DIR = path.join(os.tmpdir(), 'unitylab-spawn');

// dòng lệnh Windows: trích dẫn theo luật CommandLineToArgvW (dấu " và \ đứng trước ")
export function winQuote(a) {
  const s = String(a);
  if (s && !/[\s"]/.test(s)) return s;
  return '"' + s.replace(/(\\*)"/g, '$1$1\\"').replace(/(\\+)$/, '$1$1') + '"';
}

// Win32_Process.Create tìm exe theo PATH của dịch vụ WMI (PATH hệ thống), không phải PATH của user: tên trần (dotnet) thì tìm sẵn ở đây
export function resolveExe(exe, env = process.env) {
  if (process.platform !== 'win32' || path.isAbsolute(exe) || /[\\/]/.test(exe)) return exe;
  const pathVar = env.PATH ?? env.Path ?? Object.entries(env).find(([k]) => k.toUpperCase() === 'PATH')?.[1] ?? '';
  const exts = path.extname(exe) ? [''] : String(env.PATHEXT || '.COM;.EXE;.BAT;.CMD').split(';').filter(Boolean);
  for (const dir of String(pathVar).split(';').filter(Boolean)) {
    for (const ext of exts) {
      const f = path.join(dir.replace(/^"|"$/g, ''), exe + ext);
      try { if (fs.statSync(f).isFile()) return f; } catch (e) { debugSwallow('spawn-outside:stat-exe', e); }
    }
  }
  return exe;
}

// Gộp biến môi trường không phân biệt hoa-thường cho PowerShell 5.1 (tránh lỗi ConvertFrom-Json trùng Path vs PATH)
export function dedupeEnv(env) {
  const byLower = new Map();
  for (const [k, v] of Object.entries(env || {})) {
    if (!k || k.startsWith('=') || v === undefined || v === null) continue;
    byLower.set(k.toLowerCase(), [k, String(v)]);
  }
  return Object.fromEntries(byLower.values());
}

// file spec (chứa cả môi trường) còn sót khi tiến trình trước bị giết giữa chừng: xóa cái cũ hơn 2 phút
function sweepOldSpecs() {
  try {
    if (!fs.existsSync(SPEC_DIR)) return;
    for (const n of fs.readdirSync(SPEC_DIR)) {
      if (!n.startsWith(SPEC_PREFIX) || !n.endsWith('.json')) continue;
      const f = path.join(SPEC_DIR, n);
      try { if (Date.now() - fs.statSync(f).mtimeMs > 120000) fs.rmSync(f, { force: true }); } catch (e) { debugSwallow('spawn-outside:sweep-spec', e); }
    }
  } catch (e) { debugSwallow('spawn-outside:sweep-dir', e); }
}

function writeSpec(exe, args, cwd, env) {
  fs.mkdirSync(SPEC_DIR, { recursive: true });
  sweepOldSpecs();
  const spec = path.join(SPEC_DIR, `${SPEC_PREFIX}${process.pid}-${crypto.randomBytes(4).toString('hex')}.json`);
  const clean = dedupeEnv(env);
  const commandLine = [resolveExe(exe, env), ...args].map(winQuote).join(' ');
  fs.writeFileSync(spec, JSON.stringify({ commandLine, cwd: cwd || process.cwd(), env: clean }), { encoding: 'utf8', mode: 0o600 });
  return spec;
}

const psArgs = () => ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-EncodedCommand', Buffer.from(PS, 'utf16le').toString('base64')];

// kết quả PowerShell -> { pid } | { fallback: true } (chắc chưa tạo) | throw (không chắc)
export function interpretWmiResult(stdout, err) {
  const lines = String(stdout || '').trim().split(/\r?\n/).map((l) => l.trim()).filter(Boolean);
  const last = lines[lines.length - 1] || '';
  const pid = Number(last);
  if (Number.isInteger(pid) && pid > 0) return { pid }; // đã tạo (kể cả khi PowerShell thoát với mã lỗi sau đó)
  if (/^error \d+$/.test(last)) return { fallback: true }; // Create trả mã lỗi: chưa tạo gì
  if (/^wmi-failed\b/.test(last)) return { fallback: true }; // gọi WMI bị chặn (access denied, RPC không chạy): Create không chạy
  const reached = lines.includes('creating');
  if (err && (err.code === 'ENOENT' || err.code === 'EACCES')) return { fallback: true }; // không chạy được PowerShell
  const timedOut = !!(err && (err.code === 'ETIMEDOUT' || err.killed || err.signal));
  if (!reached && !timedOut) return { fallback: true }; // lỗi trước bước Create (WMI bị chặn...)
  throw new Error(`could not confirm whether Windows started ${timedOut ? '(WMI did not answer within 30 s)' : '(unreadable WMI result)'}; ` +
    'not starting a second copy. Check the running processes, then run the command again (UNITYLAB_SPAWN_DIRECT=1 skips WMI)');
}

function spawnDirect(exe, args, cwd, env) {
  const child = spawn(exe, args, { cwd, env, detached: true, stdio: 'ignore', windowsHide: true });
  child.on('error', (e) => { debugSwallow('spawn-outside:direct-child', e); });
  child.unref();
  return { pid: child.pid || 0, outside: false, child };
}

const useWmi = () => process.platform === 'win32' && process.env.UNITYLAB_SPAWN_DIRECT !== '1';

// -> { pid, outside: true } | { pid, outside: false, child } (spawn thường). Ném lỗi khi không chắc tiến trình đã được tạo hay chưa.
export function spawnOutside(exe, args, { cwd, env = process.env } = {}) {
  if (useWmi()) {
    let spec = null;
    try {
      spec = writeSpec(exe, args, cwd, env);
      const fastPid = tryFastBreakawaySync(spec);
      if (fastPid > 0) return { pid: fastPid, outside: true };
      let out = '', err = null;
      try {
        out = execFileSync('powershell', psArgs(), { encoding: 'utf8', windowsHide: true, timeout: 30000, stdio: ['ignore', 'pipe', 'pipe'],
          env: dedupeEnv({ ...process.env, UNITYLAB_SPAWN_SPEC: spec }) });
      } catch (e) { err = e; out = e?.stdout || ''; }
      const r = interpretWmiResult(out, err);
      if (r.pid) return { pid: r.pid, outside: true };
    } catch (e) {
      if (/could not confirm/.test(e?.message || '')) throw e;
      debugSwallow('spawn-outside:wmi-fallback', e);
    } finally { if (spec) { try { fs.rmSync(spec, { force: true }); } catch { /* */ } } }
  }
  return spawnDirect(exe, args, cwd, env);
}

// Như spawnOutside nhưng không chặn event loop (~0,6 s của PowerShell): dùng ở chỗ đang có lệnh khác chạy (CLI mỏng mở lại server)
export function spawnOutsideAsync(exe, args, { cwd, env = process.env } = {}) {
  if (!useWmi()) return Promise.resolve(spawnDirect(exe, args, cwd, env));
  let spec;
  try { spec = writeSpec(exe, args, cwd, env); } catch (e) { debugSwallow('spawn-outside:write-spec', e); return Promise.resolve(spawnDirect(exe, args, cwd, env)); }
  return tryFastBreakawayAsync(spec).then((fastPid) => {
    if (fastPid > 0) {
      try { fs.rmSync(spec, { force: true }); } catch (e) { debugSwallow('spawn-outside:rm-spec', e); }
      return { pid: fastPid, outside: true };
    }
    return new Promise((resolve, reject) => {
      const ps = execFile('powershell', psArgs(), { encoding: 'utf8', windowsHide: true, timeout: 30000, env: dedupeEnv({ ...process.env, UNITYLAB_SPAWN_SPEC: spec }) }, (err, stdout) => {
        try { fs.rmSync(spec, { force: true }); } catch (e) { debugSwallow('spawn-outside:rm-spec-ps', e); }
        try {
          const r = interpretWmiResult(stdout, err);
          resolve(r.pid ? { pid: r.pid, outside: true } : spawnDirect(exe, args, cwd, env));
        } catch (e) { reject(e); }
      });
      void ps;
    });
  }, (e) => {
    try { fs.rmSync(spec, { force: true }); } catch (err) { debugSwallow('spawn-outside:rm-spec-err', err); }
    throw e;
  });
}
